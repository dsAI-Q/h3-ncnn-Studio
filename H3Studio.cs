using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("大圣Ai · h3-ncnn-Studio")]
[assembly: System.Reflection.AssemblyDescription("h3-ncnn-vulkan 桌面封装")]
[assembly: System.Reflection.AssemblyVersion("0.4.5.0")]
[assembly: System.Reflection.AssemblyFileVersion("0.4.5.0")]

namespace H3Studio
{
    static class AppInfo
    {
        public const string Version = "0.4.8";
        public const string DefaultH3Exe = @"E:\h3-ncnn-vulkan\h3-ncnn-vulkan.exe";
        public static string AppDir { get { return AppDomain.CurrentDomain.BaseDirectory; } }
        public static string DataDir
        {
            get
            {
                string d = Path.Combine(AppDir, "data");
                try { Directory.CreateDirectory(d); } catch { }
                return d;
            }
        }
        public static string ConfigPath { get { return Path.Combine(DataDir, "settings.json"); } }
        public static string HistoryPath { get { return Path.Combine(DataDir, "history.jsonl"); } }
        public static string DefaultModelDir { get { return @"E:\h3-ncnn-vulkan\models\h3"; } }
        public static string DefaultOutputRoot { get { return @"E:\h3-ncnn-vulkan\output"; } }
    }

    class H3Job
    {
        public string Mode = "t2va";
        public string Prompt = "";
        public string Output = "";
        public int Width = 384;
        public int Height = 256;
        public int Frames = 56;
        public int Steps = 50;
        public int Seed = 42;
        public int Device = -1;
        public string ModelDir = AppInfo.DefaultModelDir;
        public int RoughMode = 0;
        public int KvCacheMiB = 6144;
        public int RamBudget = 0;
        public int VramBudget = 14336;
        public string Bake = "";
        public bool Estimate = false;
        public string Format = "webm";
        public bool Mp4 = false;          // 生成 .webm 后用 ffmpeg 转 .mp4
        public string EncodePath = "";    // mp4 模式下 h3 实际写出的临时 webm

        public List<string> Images = new List<string>();
        public string LastImage = "";
        public List<int> SegFrames = new List<int>();
        public List<string> SegPrompts = new List<string>();
        public string RefVideo = "";
        public string RefAudio = "";
        public int RefShortEdge = 512;
        public int RefVideoShortEdge = 768;
        public List<string> LoRas = new List<string>();
        public List<double> LoRaScales = new List<double>();
        public string Extra = "";

        public string ModeLabel
        {
            get
            {
                if (Mode == "t2va") return "文生视频（T2VA）";
                if (Mode == "fl2va") return "首尾帧（FL2VA）";
                if (Mode == "ref2va") return "多模态参考（Ref2VA）";
                return Mode;
            }
        }

        // FL2VA：关键帧两两之间为一段；末尾帧算作最后一帧
        public int SegCount
        {
            get
            {
                int n = Images.Count + (string.IsNullOrEmpty(LastImage) ? 0 : 1);
                return Math.Max(1, n - 1);
            }
        }
    }

    static class Core
    {
        static Regex[] progressRules = new Regex[]
        {
            // 真实输出格式（实测）：DiT 1/2 3.29 s、video VAE 2/3
            new Regex(@"DiT\s+(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase),
            new Regex(@"video VAE\s+(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase),
            new Regex(@"(?:step|步)\s*(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase),
            new Regex(@"(\d+)\s*/\s*(\d+)\s*(?:steps?|步)", RegexOptions.IgnoreCase),
            new Regex(@"frame\s*(\d+)\s*/\s*(\d+)", RegexOptions.IgnoreCase),
            new Regex(@"(\d+(?:\.\d+)?)\s*%")
        };

        // 提示词不能带换行：整条命令行是交给 cmd.exe 执行的，换行会把命令行切断，
        // 末尾的 1>run-*.log 重定向就丢了 —— 表现是 h3 零输出、日志文件根本不生成。
        // h3 的 -p 本来就是一段文本，换行没有语义，这里把行间折成单个空格。
        public static string FlattenPrompt(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string[] lines = s.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            StringBuilder sb = new StringBuilder(s.Length);
            foreach (string ln in lines)
            {
                string t = ln.Trim();
                if (t.Length == 0) continue;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append(t);
            }
            return sb.ToString();
        }

        public static string Quote(string s)

        {
            if (s == null) s = "";
            if (s.Length > 0 && s.IndexOfAny(new char[] { ' ', '\t', '"' }) < 0) return s;
            return "\"" + s.Replace("\"", "\\\"") + "\"";
        }

        public static string BuildArgumentLine(H3Job j)
        {
            List<string> a = new List<string>();
            a.Add("-t"); a.Add(j.Mode);
            a.Add("-p"); a.Add(Quote(FlattenPrompt(j.Prompt)));
            a.Add("-s"); a.Add(j.Width + "," + j.Height);

            if (j.Mode == "fl2va")
            {
                foreach (string img in j.Images) { a.Add("-i"); a.Add(Quote(img)); }
                if (!string.IsNullOrEmpty(j.LastImage)) { a.Add("--last-image"); a.Add(Quote(j.LastImage)); }
                List<int> frames = ResolveSegFrames(j);
                foreach (int f in frames) { a.Add("-f"); a.Add(f.ToString()); }
                foreach (string p in j.SegPrompts)
                {
                    if (p == null) continue;
                    a.Add("-p"); a.Add(Quote(FlattenPrompt(p)));
                }
            }
            else
            {
                a.Add("-f"); a.Add(j.Frames.ToString());
                if (j.Mode == "ref2va")
                {
                    foreach (string img in j.Images) { a.Add("-i"); a.Add(Quote(img)); }
                    if (!string.IsNullOrEmpty(j.RefVideo)) { a.Add("--reference-video"); a.Add(Quote(j.RefVideo)); }
                    if (!string.IsNullOrEmpty(j.RefAudio)) { a.Add("--reference-audio"); a.Add(Quote(j.RefAudio)); }
                    a.Add("--reference-short-edge"); a.Add(j.RefShortEdge.ToString());
                    a.Add("--reference-video-short-edge"); a.Add(j.RefVideoShortEdge.ToString());
                }
            }

            a.Add("-l"); a.Add(j.Steps.ToString());
            a.Add("-r"); a.Add(j.Seed.ToString());
            if (!string.IsNullOrEmpty(j.ModelDir)) { a.Add("-m"); a.Add(Quote(j.ModelDir)); }
            if (j.Device >= 0) { a.Add("-g"); a.Add(j.Device.ToString()); }
            if (!string.IsNullOrEmpty(j.Bake)) { a.Add("--bake-modulations"); a.Add(j.Bake); }
            if (j.RoughMode > 0) { a.Add("--rough-mode"); a.Add(j.RoughMode.ToString()); }
            a.Add("--kv-cache-mib"); a.Add(j.KvCacheMiB.ToString());
            a.Add("--ram-budget"); a.Add(j.RamBudget.ToString());
            a.Add("--vram-budget"); a.Add(j.VramBudget.ToString());
            for (int i = 0; i < j.LoRas.Count; i++)
            {
                a.Add("--lora"); a.Add(Quote(j.LoRas[i]));
            }
            if (j.LoRas.Count > 0)
            {
                List<string> sc = new List<string>();
                for (int i = 0; i < j.LoRas.Count; i++)
                    sc.Add((i < j.LoRaScales.Count ? j.LoRaScales[i] : 1.0).ToString("0.###", CultureInfo.InvariantCulture));
                a.Add("--lora-scale"); a.Add(string.Join(",", sc.ToArray()));
            }
            if (j.Estimate) a.Add("--estimate-memory");
            if (!string.IsNullOrEmpty(j.Extra)) a.Add(j.Extra);
            a.Add("-o"); a.Add(Quote(string.IsNullOrEmpty(j.EncodePath) ? j.Output : j.EncodePath));
            return string.Join(" ", a.ToArray());
        }

        // 输出根目录：默认 E:\h3-ncnn-vulkan\output；建不出来就退到程序目录\output
        public static string SafeOutputRoot()
        {
            try
            {
                Directory.CreateDirectory(AppInfo.DefaultOutputRoot);
                return AppInfo.DefaultOutputRoot;
            }
            catch { }
            try
            {
                string d = Path.Combine(AppInfo.AppDir, "output");
                Directory.CreateDirectory(d);
                return d;
            }
            catch { }
            return Path.GetTempPath();
        }

        // ffmpeg：先查 PATH，再查几个常见位置（ComfyUI 自带 / 便携包）
        public static string FindFfmpeg()
        {
            try
            {
                string path = Environment.GetEnvironmentVariable("PATH") ?? "";
                foreach (string d in path.Split(';'))
                {
                    if (d.Trim().Length == 0) continue;
                    string exe = Path.Combine(d.Trim(), "ffmpeg.exe");
                    if (File.Exists(exe)) return exe;
                }
            }
            catch { }
            string[] guesses = new string[]
            {
                @"D:\ProgramData\ffmpeg-9.0.1-full_build\bin\ffmpeg.exe",
                @"C:\ffmpeg\bin\ffmpeg.exe",
                @"E:\ComfyUI\Comfyui-xiaozhuAI\python\ffmpeg.exe",
                Path.Combine(AppInfo.AppDir, "ffmpeg.exe")
            };
            foreach (string g in guesses) if (File.Exists(g)) return g;
            return null;
        }

        // 界面按秒输入；h3 只认帧数，固定 24 fps
        public static int SecondsToFrames(double sec)
        {
            if (sec <= 0) return 1;
            int f = (int)Math.Round(sec * 24.0, MidpointRounding.AwayFromZero);
            return f < 1 ? 1 : f;
        }

        // 宽高必须是 32 的倍数：取最近的 32 倍数（至少 32）
        public static int Snap32(int v)
        {
            if (v <= 32) return 32;
            int n = (int)Math.Round(v / 32.0, MidpointRounding.AwayFromZero) * 32;
            return n < 32 ? 32 : n;
        }

        // 给系统留的内存红线：低于它就拒绝开始 / 自动停止
        public const long MinFreeRamMB = 2048;

        [StructLayout(LayoutKind.Sequential)]
        struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        static MEMORYSTATUSEX GetMem()
        {
            MEMORYSTATUSEX m = new MEMORYSTATUSEX();
            m.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            try { GlobalMemoryStatusEx(ref m); } catch { }
            return m;
        }

        public static long AvailPhysMB()
        {
            try
            {
                MEMORYSTATUSEX m = GetMem();
                if (m.ullAvailPhys == 0) return -1;
                return (long)(m.ullAvailPhys / 1024 / 1024);
            }
            catch { return -1; }
        }

        public static long TotalPhysMB()
        {
            try
            {
                MEMORYSTATUSEX m = GetMem();
                if (m.ullTotalPhys == 0) return -1;
                return (long)(m.ullTotalPhys / 1024 / 1024);
            }
            catch { return -1; }
        }

        // PNG 里的文本块总量（ComfyUI 会把整段 prompt/workflow 塞进 tEXt，h3 解码会崩）
        public static long PngTextBytes(string path)
        {
            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext != ".png") return 0;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    byte[] sig = new byte[8];
                    if (fs.Read(sig, 0, 8) != 8) return 0;
                    byte[] hdr = new byte[8];
                    long total = 0;
                    while (fs.Position + 8 <= fs.Length)
                    {
                        if (fs.Read(hdr, 0, 8) != 8) break;
                        int len = (hdr[0] << 24) | (hdr[1] << 16) | (hdr[2] << 8) | hdr[3];
                        string type = Encoding.ASCII.GetString(hdr, 4, 4);
                        if (len < 0 || fs.Position + len + 4 > fs.Length) break;
                        if (type == "tEXt" || type == "iTXt" || type == "zTXt") total += len;
                        fs.Seek(len + 4, SeekOrigin.Current);
                        if (type == "IEND") break;
                        if (total > 4L * 1024 * 1024) break;
                    }
                    return total;
                }
            }
            catch { return 0; }
        }

        // 带 alpha 或 16 位的 PNG：h3 的解码路径会崩（实测 RGBA → 0xC0000409）
        public static bool PngNeedsRepack(string path)
        {
            try
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext != ".png") return false;
                byte[] b = new byte[26];
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    if (fs.Read(b, 0, 26) != 26) return false;
                int depth = b[24];
                int ctype = b[25];
                if (depth == 16) return true;          // 16 位
                if (ctype == 4 || ctype == 6) return true; // 灰度+alpha / RGBA
            }
            catch { }
            return false;
        }

        // 超过 64 KiB 文本块、或带 alpha/16 位的 PNG 先做成干净副本再用
        public static bool NeedsSanitize(string path)
        {
            return PngTextBytes(path) > 64 * 1024 || PngNeedsRepack(path);
        }

        public static string Sha1(string s)
        {
            try
            {
                using (System.Security.Cryptography.SHA1 sha = System.Security.Cryptography.SHA1.Create())
                {
                    byte[] h = sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""));
                    StringBuilder sb = new StringBuilder();
                    foreach (byte b in h) sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return Guid.NewGuid().ToString("N"); }
        }

        // 参考图里 ComfyUI 写的 tEXt 元数据会让 h3 直接崩（0xC0000409）：
        // 复制一份去掉元数据的 PNG 给 h3 用，原文件不动。返回新路径；不需要处理时返回 null
        public static string SanitizeImage(string path, string outDir, out string note)
        {
            note = null;
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                if (!NeedsSanitize(path)) return null;
                Directory.CreateDirectory(outDir);
                FileInfo fi = new FileInfo(path);
                string key = Sha1(path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks);
                string dst = Path.Combine(outDir, key.Substring(0, 16) + ".png");
                if (!File.Exists(dst))
                {
                    using (Image im = Image.FromFile(path))
                    using (Bitmap b = new Bitmap(im.Width, im.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb))
                    {
                        using (Graphics g = Graphics.FromImage(b))
                        {
                            g.Clear(Color.White);          // 透明区域铺白，避免变黑
                            g.DrawImage(im, 0, 0, im.Width, im.Height);
                        }
                        b.Save(dst, System.Drawing.Imaging.ImageFormat.Png);
                    }
                }
                string why = "";
                if (PngTextBytes(path) > 64 * 1024) why = "含大段元数据";
                if (PngNeedsRepack(path)) why = (why.Length > 0 ? why + "、" : "") + "带透明通道/16 位";
                note = "参考图" + why + "，h3 解这种图会崩；已改用 24 位 RGB 副本：" + dst;
                return dst;
            }
            catch (Exception ex)
            {
                note = "参考图去元数据失败（" + ex.Message + "），仍用原图";
                return null;
            }
        }

        // 从运行日志头部判断选中的显卡是不是 AMD（核显跑 h3 会崩，日志里有设备表）
        public static bool LogSelectsAmd(string logPath, int device)
        {
            try
            {
                if (string.IsNullOrEmpty(logPath) || !File.Exists(logPath) || device < 0) return false;
                using (StreamReader sr = new StreamReader(logPath, Encoding.UTF8, true))
                {
                    for (int i = 0; i < 80; i++)
                    {
                        string line = sr.ReadLine();
                        if (line == null) break;
                        string low = line.ToLowerInvariant();
                        if (low.StartsWith("[" + device + " ") && low.Contains("amd")) return true;
                    }
                }
            }
            catch { }
            return false;
        }

        public static double FramesToSeconds(int frames)
        {
            return Math.Round(frames / 24.0, 2);
        }

        // "2.33, 2.5" → 56, 60 帧
        public static List<int> ParseSecondsList(string text)
        {
            List<int> outp = new List<int>();
            if (text == null) return outp;
            foreach (string s in text.Split(new char[] { ',', '，', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                double sec;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out sec) && sec > 0)
                    outp.Add(SecondsToFrames(sec));
            }
            return outp;
        }

        public static List<int> ResolveSegFrames(H3Job j)
        {
            int segs = Math.Max(1, j.SegCount);
            if (j.SegFrames.Count == 0)
            {
                List<int> fallback = new List<int>();
                for (int i = 0; i < segs; i++) fallback.Add(j.Frames);
                return fallback;
            }
            return j.SegFrames;
        }

        public static string Validate(H3Job j)
        {
            if (string.IsNullOrWhiteSpace(j.Prompt)) return "提示词不能为空。";
            if (j.Output == null || j.Output.Trim().Length == 0) return "请先设置输出文件路径。";
            if (j.Width <= 0 || j.Height <= 0) return "宽高必须大于 0。";
            if (j.Width % 32 != 0 || j.Height % 32 != 0) return "宽高必须是 32 的倍数（例如 384×256、640×352）。";
            if (j.Frames <= 0) return "时长必须大于 0。";
            if (j.Steps < 1) return "采样步数至少 1。";
            if (j.KvCacheMiB < 0 || j.RamBudget < 0 || j.VramBudget < 0) return "内存/显存预算不能是负数。";
            if (j.Mode == "fl2va")
            {
                int n = j.Images.Count + (string.IsNullOrEmpty(j.LastImage) ? 0 : 1);
                if (n < 2) return "FL2VA 至少需要 2 张关键帧（或 1 张 + 末尾帧）。";
                int segs = n - 1;
                if (j.SegFrames.Count > 0 && j.SegFrames.Count != segs)
                    return "每段时长要写 " + segs + " 个（" + n + " 张关键帧 = " + segs + " 段），现在写了 " + j.SegFrames.Count + " 个。";
                if (j.SegPrompts.Count > 0 && j.SegPrompts.Count != segs)
                    return "每段提示词要写 " + segs + " 行（留空则整行用共享提示词），现在写了 " + j.SegPrompts.Count + " 行。";
                foreach (string f in j.Images) if (!File.Exists(f)) return "关键帧不存在：" + f;
                if (!string.IsNullOrEmpty(j.LastImage) && !File.Exists(j.LastImage)) return "末尾帧不存在：" + j.LastImage;
            }
            if (j.Mode == "ref2va")
            {
                if (j.Images.Count == 0 && string.IsNullOrEmpty(j.RefVideo) && string.IsNullOrEmpty(j.RefAudio))
                    return "Ref2VA 至少要给一张参考图、一段参考视频或一段参考音频。";
                foreach (string f in j.Images) if (!File.Exists(f)) return "参考图不存在：" + f;
                if (!string.IsNullOrEmpty(j.RefVideo) && !File.Exists(j.RefVideo)) return "参考视频不存在：" + j.RefVideo;
                if (!string.IsNullOrEmpty(j.RefAudio) && !File.Exists(j.RefAudio)) return "参考音频不存在：" + j.RefAudio;
            }
            foreach (string l in j.LoRas) if (!File.Exists(l)) return "LoRA 文件不存在：" + l;
            if (!string.IsNullOrEmpty(j.ModelDir) && !Directory.Exists(j.ModelDir)) return "模型目录不存在：" + j.ModelDir;
            return null;
        }

        public static bool TryParseProgress(string line, out int percent, out string label)
        {
            percent = -1; label = null;
            if (string.IsNullOrEmpty(line)) return false;
            for (int i = 0; i < progressRules.Length; i++)
            {
                Match m = progressRules[i].Match(line);
                if (!m.Success) continue;
                if (i == progressRules.Length - 1)
                {
                    double v;
                    if (double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    {
                        percent = (int)Math.Max(0, Math.Min(100, v));
                        label = line.Trim();
                        return true;
                    }
                    continue;
                }
                int cur, total;
                if (int.TryParse(m.Groups[1].Value, out cur) && int.TryParse(m.Groups[2].Value, out total) && total > 0)
                {
                    percent = (int)Math.Max(0, Math.Min(100, 100.0 * cur / total));
                    label = line.Trim();
                    return true;
                }
            }
            return false;
        }

        // 进程名比较：去掉 .exe、忽略大小写，必须完全相同
        // （旧实现用 IndexOf("h3-ncnn") 会把本工具 h3-ncnn-Studio 自己也算进去）
        public static bool IsSameProcessName(string a, string b)
        {
            if (a == null || b == null) return false;
            a = a.Trim().ToLowerInvariant();
            b = b.Trim().ToLowerInvariant();
            if (a.EndsWith(".exe")) a = a.Substring(0, a.Length - 4);
            if (b.EndsWith(".exe")) b = b.Substring(0, b.Length - 4);
            return a.Length > 0 && a == b;
        }

        public static int CountH3Processes(string exePath)
        {
            string want = "h3-ncnn-vulkan";
            try
            {
                if (!string.IsNullOrEmpty(exePath))
                {
                    string fn = Path.GetFileNameWithoutExtension(exePath);
                    if (!string.IsNullOrEmpty(fn)) want = fn;
                }
            }
            catch { }
            // 用 tasklist 按镜像名精确过滤：能看到所有会话里的进程，
            // 也不会把本工具 h3-ncnn-Studio 算成 h3-ncnn-vulkan
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("tasklist.exe",
                    "/FO CSV /NH /FI \"IMAGENAME eq " + want + ".exe\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    try { p.WaitForExit(6000); } catch { }
                    int n = 0;
                    string needle = "\"" + want.ToLowerInvariant() + ".exe\"";
                    foreach (string line in output.Split('\n'))
                        if (line.ToLowerInvariant().Contains(needle)) n++;
                    return n;
                }
            }
            catch { }
            // 兜底：.NET 枚举（同会话内一定够用）
            int cnt = 0;
            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    try { if (IsSameProcessName(p.ProcessName, want)) cnt++; }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
            return cnt;
        }

        public static void KillTree(int pid)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("taskkill", "/PID " + pid + " /T /F");
                psi.CreateNoWindow = true; psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi)) { try { p.WaitForExit(8000); } catch { } }
            }
            catch { }
        }

        public static string SuggestFor(string tail)
        {
            if (string.IsNullOrEmpty(tail)) return null;
            string t = tail.ToLowerInvariant();
            if (t.IndexOf("maxstoragebufferrange") >= 0 || t.IndexOf("attention scores requires") >= 0)
                return "参考图/视频太大：把「图像短边」降到 512 左右（16 GB 卡 2048 会超过 Vulkan 单缓冲上限），或降低分辨率。";
            if (t.IndexOf("available vram fell below") >= 0)
                return "可用显存不够：关掉占显存的程序（游戏/浏览器硬解），或点「检测显存」按实际可用值调低「显存预算」再试。";
            if (t.IndexOf("vkallocatememory") >= 0 || t.IndexOf("out of device memory") >= 0)
                return "显存不足：把「显存预算」调低（如 12000/10240），或降低分辨率/帧数，然后重试。";
            if (t.IndexOf("h3_weight_tmpdir") >= 0 || t.IndexOf("disk") >= 0 && t.IndexOf("space") >= 0)
                return "磁盘空间或权重分页目录有问题：确认系统盘/E 盘有几十 GB 空闲，必要时设置环境变量 H3_WEIGHT_TMPDIR 指向大容量盘。";
            if (t.IndexOf("vulkan") >= 0 && (t.IndexOf("device") >= 0 || t.IndexOf("driver") >= 0))
                return "Vulkan 设备异常：更新显卡驱动；多显卡机器可以在「显卡序号」里显式指定（0/1）。";
            if (t.IndexOf("model") >= 0 && (t.IndexOf("not found") >= 0 || t.IndexOf("missing") >= 0))
                return "模型文件缺失：检查模型目录是否指向 models\\h3（41 个文件 / 191.9 GB）。";
            return null;
        }

        public static void SaveConfig(Dictionary<string, object> cfg)
        {
            try
            {
                JavaScriptSerializer ser = new JavaScriptSerializer();
                string tmp = AppInfo.ConfigPath + ".tmp";
                File.WriteAllText(tmp, ser.Serialize(cfg), new UTF8Encoding(false));
                if (File.Exists(AppInfo.ConfigPath)) File.Replace(tmp, AppInfo.ConfigPath, null);
                else File.Move(tmp, AppInfo.ConfigPath);
            }
            catch { }
        }

        public static Dictionary<string, object> LoadConfig()
        {
            try
            {
                if (!File.Exists(AppInfo.ConfigPath)) return new Dictionary<string, object>();
                JavaScriptSerializer ser = new JavaScriptSerializer();
                Dictionary<string, object> d = ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(AppInfo.ConfigPath, Encoding.UTF8));
                return d ?? new Dictionary<string, object>();
            }
            catch { return new Dictionary<string, object>(); }
        }

        public static string GetStr(Dictionary<string, object> d, string k, string def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return Convert.ToString(v);
            return def;
        }

        public static int GetInt(Dictionary<string, object> d, string k, int def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                int n;
                if (int.TryParse(Convert.ToString(v), out n)) return n;
            }
            return def;
        }

        public static double GetDouble(Dictionary<string, object> d, string k, double def)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                double n;
                if (double.TryParse(Convert.ToString(v), NumberStyles.Float, CultureInfo.InvariantCulture, out n)) return n;
            }
            return def;
        }

        public static void AppendHistory(string line)
        {
            try
            {
                string l = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + line + Environment.NewLine;
                File.AppendAllText(AppInfo.HistoryPath, l, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    static class Program
    {
        public static bool ShotMode = false;
        public static string ShotPath = null;
        public static string CheckImagePath = null;

        // --run 自动跑：把界面控件按参数填好，再走与点「开始生成」完全相同的路径
        public static bool AutoMode = false;
        public static Dictionary<string, string> RunOptions = new Dictionary<string, string>();
        public static List<string> RunImages = new List<string>();
        public static string AutoLogPath = null;
        public static int AutoExitCode = 0;
        public static string FetchModelsMode = null;
        public static string ShotModelsPath = null;

        [STAThread]
        static void Main(string[] args)
        {
            // .NET Framework 4 默认不启用 TLS 1.2；魔塔/HF 的 HTTPS 必须显式开
            try
            {
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | (SecurityProtocolType)768;
                ServicePointManager.Expect100Continue = false;
            }
            catch { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            // 从计划任务/服务/WMI 启动时 CWD 可能是 C:\Windows\System32（不可写），
            // h3 会用 CWD 落临时权重文件，必须固定到程序目录
            try { Directory.SetCurrentDirectory(AppDomain.CurrentDomain.BaseDirectory); } catch { }

            bool shot = false, selftest = false, help = false, noMutex = false, checkFf = false, checkH3 = false;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if (a == "--shot") { shot = true; if (i + 1 < args.Length && !args[i + 1].StartsWith("-")) ShotPath = args[++i]; }
                else if (a == "--selftest") selftest = true;
                else if (a == "--run") { AutoMode = true; }
                else if (a == "--prompt" && i + 1 < args.Length) RunOptions["prompt"] = args[++i];
                else if (a == "--out" && i + 1 < args.Length) RunOptions["out"] = args[++i];
                else if (a == "--mode" && i + 1 < args.Length) RunOptions["mode"] = args[++i];
                else if (a == "--steps" && i + 1 < args.Length) RunOptions["steps"] = args[++i];
                else if (a == "--vram" && i + 1 < args.Length) RunOptions["vram"] = args[++i];
                else if (a == "--frames" && i + 1 < args.Length) RunOptions["frames"] = args[++i];
                else if (a == "--w" && i + 1 < args.Length) RunOptions["w"] = args[++i];
                else if (a == "--h" && i + 1 < args.Length) RunOptions["h"] = args[++i];
                else if (a == "--seed" && i + 1 < args.Length) RunOptions["seed"] = args[++i];
                else if (a == "--images" && i + 1 < args.Length)
                {
                    foreach (string f in args[++i].Split(';')) if (f.Trim().Length > 0) RunImages.Add(f.Trim());
                }
                else if (a == "--auto-log" && i + 1 < args.Length) AutoLogPath = args[++i];
                else if (a == "--fetch-models" && i + 1 < args.Length) FetchModelsMode = args[++i];
                else if (a == "--shot-models" && i + 1 < args.Length) ShotModelsPath = args[++i];
                else if (a.StartsWith("--fetch-models=")) FetchModelsMode = a.Substring("--fetch-models=".Length);
                else if (a == "--help" || a == "-h") help = true;
                else if (a == "--no-mutex") noMutex = true;
                else if (a == "--check-ffmpeg") checkFf = true;
                else if (a == "--check-h3") checkH3 = true;
                else if (a == "--check-image" && i + 1 < args.Length) CheckImagePath = args[++i];
            }
            if (!string.IsNullOrEmpty(CheckImagePath))
            {
                StringBuilder sb3 = new StringBuilder();
                string note = null;
                string dst = Core.SanitizeImage(CheckImagePath, Path.Combine(AppInfo.DataDir, "refs"), out note);
                sb3.AppendLine("image=" + CheckImagePath);
                sb3.AppendLine("png_text_bytes=" + Core.PngTextBytes(CheckImagePath));
                sb3.AppendLine("needs_sanitize=" + Core.NeedsSanitize(CheckImagePath));
                sb3.AppendLine("sanitized=" + (dst ?? "(no)"));
                if (note != null) sb3.AppendLine("note=" + note);
                try { Console.WriteLine(sb3.ToString()); } catch { }
                try { File.WriteAllText(Path.Combine(AppInfo.DataDir, "image-check.txt"), sb3.ToString(), new UTF8Encoding(false)); } catch { }
                Environment.Exit(0);
                return;
            }
            if (checkH3)
            {
                StringBuilder sb2 = new StringBuilder();
                int n = Core.CountH3Processes(AppInfo.DefaultH3Exe);
                sb2.AppendLine("h3=" + n + " (exe=" + AppInfo.DefaultH3Exe + ")");
                sb2.AppendLine("ram_total_mb=" + Core.TotalPhysMB());
                sb2.AppendLine("ram_avail_mb=" + Core.AvailPhysMB());
                sb2.AppendLine("min_free_ram_mb=" + Core.MinFreeRamMB);
                try
                {
                    foreach (Process p in Process.GetProcesses())
                    {
                        try
                        {
                            string nm = p.ProcessName;
                            if (nm.ToLowerInvariant().Contains("h3"))
                                sb2.AppendLine("  pid=" + p.Id + " name=" + nm +
                                    " same=" + Core.IsSameProcessName(nm, "h3-ncnn-vulkan"));
                        }
                        catch { }
                        finally { try { p.Dispose(); } catch { } }
                    }
                }
                catch { }
                try { Console.WriteLine(sb2.ToString()); } catch { }
                try { File.WriteAllText(Path.Combine(AppInfo.DataDir, "h3-check.txt"), sb2.ToString(), new UTF8Encoding(false)); } catch { }
                Environment.Exit(0);
                return;
            }
            if (checkFf)
            {
                string ff = Core.FindFfmpeg();
                string line = ff == null ? "ffmpeg=NOT FOUND" : "ffmpeg=" + ff;
                try { Console.WriteLine(line); } catch { }
                try { File.WriteAllText(Path.Combine(AppInfo.DataDir, "ffmpeg-check.txt"), line, new UTF8Encoding(false)); } catch { }
                Environment.Exit(ff == null ? 1 : 0);
                return;
            }
            if (help)
            {
                MessageBox.Show("大圣Ai · h3-ncnn-Studio " + AppInfo.Version + "\r\n\r\n" +
                    "把 h3-ncnn-vulkan 的 CLI 封装成桌面工具。\r\n" +
                    "命令行参数：\r\n  --selftest   跑内置自检\r\n  --shot [路径] 截图\r\n  --help       本说明",
                    "关于", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!string.IsNullOrEmpty(ShotModelsPath))
            {
                ShotModelDialog();
                return;
            }
            if (!string.IsNullOrEmpty(FetchModelsMode))
            {
                int rc = FetchModels();
                Environment.Exit(rc);
            }
            if (selftest)
            {
                int fail = SelfTest.Run(Console.WriteLine);
                Console.WriteLine(fail == 0 ? "SELFTEST OK" : "SELFTEST FAIL " + fail);
                Environment.ExitCode = fail == 0 ? 0 : 1;
                return;
            }

            bool created;
            using (Mutex m = new Mutex(true, "h3-ncnn-Studio_SingleInstance_v1", out created))
            {
                if (!created && !noMutex)
                {
                    MessageBox.Show("程序已经在运行了。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                Program.ShotMode = shot;
                Application.Run(new MainForm());
            }
        }

        static void ShotModelDialog()
        {
            ModelDownloadForm f = new ModelDownloadForm();
            f.Show();
            Application.DoEvents();
            try { f.TestFetch(); } catch { }
            Application.DoEvents();
            for (int i = 0; i < 10; i++) { Application.DoEvents(); System.Threading.Thread.Sleep(150); }
            try
            {
                using (Bitmap bmp = new Bitmap(f.ClientSize.Width, f.ClientSize.Height))
                {
                    f.DrawToBitmap(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height));
                    bmp.Save(ShotModelsPath, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            catch { }
            f.Close();
        }

        // 只拉清单，验证网络与解析（不下模型）
        static int FetchModels()
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                JavaScriptSerializerHelper js = new JavaScriptSerializerHelper();
                string mode = (FetchModelsMode ?? "").ToLowerInvariant();
                List<RepoFile> files;
                string label;
                if (mode == "hf")
                {
                    string body = ModelDownloadForm.HttpGetPublic("https://hf-mirror.com/api/models/nihui-szyl/h3-ncnn/tree/main?recursive=true");
                    files = js.ParseHfFiles(body);
                    label = "HuggingFace 镜像 nihui-szyl/h3-ncnn";
                }
                else
                {
                    string body = ModelDownloadForm.HttpGetPublic("https://modelscope.cn/api/v1/models/nihuisyzl/h3-ncnn/repo/files?Revision=master&Recursive=true");
                    files = js.ParseMsFiles(body);
                    label = "魔塔 nihuisyzl/h3-ncnn";
                }
                long total = 0;
                foreach (RepoFile f in files) total += f.Size;
                sb.AppendLine("source=" + label);
                sb.AppendLine("files=" + files.Count);
                sb.AppendLine("total_bytes=" + total);
                sb.AppendLine("total_gb=" + (total / 1024.0 / 1024.0 / 1024.0).ToString("0.0"));
                foreach (RepoFile f in files)
                    if (f.Size > 100L * 1024 * 1024)
                        sb.AppendLine("  " + f.Path + "  " + (f.Size / 1024.0 / 1024.0 / 1024.0).ToString("0.00") + " GB");
                try { Console.WriteLine(sb.ToString()); } catch { }
                try { File.WriteAllText(Path.Combine(AppInfo.DataDir, "fetch.txt"), sb.ToString(), new UTF8Encoding(false)); } catch { }
                return 0;
            }
            catch (Exception ex)
            {
                sb.AppendLine("ERROR " + ex.Message);
                try { Console.WriteLine(sb.ToString()); } catch { }
                try { File.WriteAllText(Path.Combine(AppInfo.DataDir, "fetch.txt"), sb.ToString(), new UTF8Encoding(false)); } catch { }
                return 1;
            }
        }

        public static void SaveShot(Form f)
        {
            try
            {
                string path = ShotPath;
                if (string.IsNullOrEmpty(path)) path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "shot.png");
                Rectangle r = new Rectangle(0, 0, f.ClientSize.Width, f.ClientSize.Height);
                using (Bitmap bmp = new Bitmap(Math.Max(1, r.Width), Math.Max(1, r.Height)))
                {
                    // 只画自己的窗体，不抓屏（不把用户桌面上别的内容拍进去）
                    f.DrawToBitmap(bmp, r);
                    bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
                }
            }
            catch { }
            Application.Exit();
        }
    }
}
