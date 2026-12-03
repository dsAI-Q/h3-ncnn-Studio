using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace H3Studio
{
    class RepoFile
    {
        public string Path;
        public long Size;
        public override string ToString() { return Path; }
    }

    static class Aria2
    {
        public const string InstallUrl = "https://github.com/aria2/aria2/releases/download/release-1.37.0/aria2-1.37.0-win-64bit-build1.zip";
        public const string InstallSha256 = "BE2099C214F63A3CB4954B09A0BECD6E2E34660B886D4C898D260FEBFE9D70C2";

        public static string Find()
        {
            string[] cands = new string[]
            {
                System.IO.Path.Combine(AppInfo.AppDir, "aria2c.exe"),
                Environment.GetEnvironmentVariable("LOCMODEL_ARIA2"),
                @"C:\Users\ASUS\tools\aria2\aria2-1.37.0-win-64bit-build1\aria2c.exe"
            };
            foreach (string c in cands)
            {
                if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c;
            }
            // PATH 里找
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in path.Split(';'))
            {
                try
                {
                    if (dir.Trim().Length == 0) continue;
                    string p = System.IO.Path.Combine(dir.Trim(), "aria2c.exe");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        public static string Sha256(string path)
        {
            using (FileStream fs = File.OpenRead(path))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] h = sha.ComputeHash(fs);
                StringBuilder sb = new StringBuilder();
                foreach (byte b in h) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        // 下载官方 zip → 校验 → 解出 aria2c.exe 到程序目录
        public static string Install(IWin32Window owner, Action<string> log)
        {
            string tmp = System.IO.Path.Combine(AppInfo.DataDir, "aria2.zip");
            try
            {
                if (log != null) log("正在下载 aria2（约 2.4 MB，来自 aria2 官方 GitHub 发布包）…");
                using (WebClient wc = new WebClient())
                {
                    wc.Headers.Add("User-Agent", "h3-ncnn-Studio/" + AppInfo.Version);
                    wc.DownloadFile(InstallUrl, tmp);
                }
                string h = Sha256(tmp);
                if (!string.Equals(h, InstallSha256, StringComparison.OrdinalIgnoreCase))
                {
                    if (log != null) log("aria2 校验失败：期望 " + InstallSha256.Substring(0, 16) + "…，实际 " + h.Substring(0, 16) + "…");
                    try { File.Delete(tmp); } catch { }
                    return null;
                }
                string outExe = System.IO.Path.Combine(AppInfo.AppDir, "aria2c.exe");
                using (ZipArchive za = ZipFile.OpenRead(tmp))
                {
                    foreach (ZipArchiveEntry e in za.Entries)
                    {
                        if (e.FullName.EndsWith("/aria2c.exe", StringComparison.OrdinalIgnoreCase)
                            || e.FullName.Equals("aria2c.exe", StringComparison.OrdinalIgnoreCase))
                        {
                            string tmpExe = outExe + ".new";
                            e.ExtractToFile(tmpExe, true);
                            if (File.Exists(outExe)) File.Delete(outExe);
                            File.Move(tmpExe, outExe);
                            break;
                        }
                    }
                }
                try { File.Delete(tmp); } catch { }
                if (File.Exists(outExe))
                {
                    if (log != null) log("aria2 已安装：" + outExe);
                    return outExe;
                }
            }
            catch (Exception ex)
            {
                if (log != null) log("aria2 安装失败：" + ex.Message);
            }
            return null;
        }
    }

    class ModelDownloadForm : Form
    {
        ComboBox cboSource;
        TextBox txtDest;
        Button btnPickDest, btnFetch, btnStart, btnStop, btnClose;
        ListView list;
        Label lblSummary;
        ProgressBar bar;
        TextBox log;
        List<RepoFile> files = new List<RepoFile>();
        bool busy, cancel;
        long totalBytes, doneBytes;
        public string DownloadedModelDir = null;

        public void SetDest(string d)
        {
            if (!string.IsNullOrEmpty(d)) txtDest.Text = d;
        }

        public void TestFetch()
        {
            FetchList();
        }

        public static string HttpGetPublic(string url)
        {
            return HttpGet(url, 60000);
        }

        const string MsRepo = "nihuisyzl/h3-ncnn";
        const string HfRepo = "nihui-szyl/h3-ncnn";

        public ModelDownloadForm()
        {
            Text = "下载全套模型（h3-ncnn）";
            ClientSize = new Size(880, 600);
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Microsoft YaHei UI", 9f);
            MinimumSize = new Size(880, 600);

            Label l1 = new Label();
            l1.Text = "来源";
            l1.SetBounds(12, 14, 40, 20);
            Controls.Add(l1);

            cboSource = new ComboBox();
            cboSource.DropDownStyle = ComboBoxStyle.DropDownList;
            cboSource.SetBounds(56, 12, 300, 24);
            cboSource.Items.Add("魔塔 ModelScope（国内快，推荐）");
            cboSource.Items.Add("HuggingFace 镜像 hf-mirror");
            cboSource.Items.Add("自动：先魔塔，失败再 HF");
            cboSource.SelectedIndex = 0;
            Controls.Add(cboSource);

            Label l2 = new Label();
            l2.Text = "保存到";
            l2.SetBounds(372, 14, 50, 20);
            Controls.Add(l2);

            txtDest = new TextBox();
            txtDest.SetBounds(426, 12, 350, 24);
            txtDest.Text = @"E:\h3-ncnn-vulkan\models";
            Controls.Add(txtDest);

            btnPickDest = new Button();
            btnPickDest.Text = "浏览…";
            btnPickDest.SetBounds(782, 11, 84, 26);
            btnPickDest.Click += delegate
            {
                FolderBrowserDialog d = new FolderBrowserDialog();
                if (Directory.Exists(txtDest.Text)) d.SelectedPath = txtDest.Text;
                if (d.ShowDialog(this) == DialogResult.OK) txtDest.Text = d.SelectedPath;
            };
            Controls.Add(btnPickDest);

            btnFetch = new Button();
            btnFetch.Text = "获取文件清单";
            btnFetch.SetBounds(12, 46, 120, 28);
            btnFetch.Click += delegate { FetchList(); };
            Controls.Add(btnFetch);

            btnStart = new Button();
            btnStart.Text = "开始下载";
            btnStart.SetBounds(142, 46, 110, 28);
            btnStart.Enabled = false;
            btnStart.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnStart.Click += delegate { StartDownload(); };
            Controls.Add(btnStart);

            btnStop = new Button();
            btnStop.Text = "暂停";
            btnStop.SetBounds(258, 46, 80, 28);
            btnStop.Enabled = false;
            btnStop.Click += delegate { cancel = true; lblSummary.Text = "正在暂停（断点会保留）…"; };
            Controls.Add(btnStop);

            btnClose = new Button();
            btnClose.Text = "关闭";
            btnClose.SetBounds(792, 46, 74, 28);
            btnClose.Click += delegate { if (busy) { MessageBox.Show(this, "正在下载，先点「暂停」。", "提示"); return; } Close(); };
            Controls.Add(btnClose);

            list = new ListView();
            list.SetBounds(12, 82, 854, 300);
            list.View = View.Details;
            list.FullRowSelect = true;
            list.Columns.Add("文件", 560);
            list.Columns.Add("大小", 120);
            list.Columns.Add("状态", 150);
            Controls.Add(list);

            lblSummary = new Label();
            lblSummary.SetBounds(12, 390, 854, 20);
            lblSummary.Text = "点「获取文件清单」开始";
            Controls.Add(lblSummary);

            bar = new ProgressBar();
            bar.SetBounds(12, 412, 854, 16);
            bar.Minimum = 0; bar.Maximum = 100;
            Controls.Add(bar);

            log = new TextBox();
            log.SetBounds(12, 436, 854, 150);
            log.Multiline = true;
            log.ReadOnly = true;
            log.ScrollBars = ScrollBars.Vertical;
            log.Font = new Font("Consolas", 8.5f);
            log.Text = "模型仓库：魔塔 nihuisyzl/h3-ncnn 或 HF nihui-szyl/h3-ncnn（两边都是 191.9 GB / 四十多个文件）。\r\n" +
                       "下载到 <保存目录>\\h3\\...，完成之后主界面的「模型目录」应指向 <保存目录>\\h3。\r\n" +
                       "已完整（大小一致）的文件会自动跳过；中断后重新点「开始下载」会续传。\r\n";
            Controls.Add(log);
        }

        void Append(string s)
        {
            try
            {
                if (IsDisposed) return;
                if (InvokeRequired) { BeginInvoke(new Action<string>(Append), s); return; }
                log.AppendText(s + "\r\n");
            }
            catch { }
        }

        static string Fmt(long b)
        {
            if (b <= 0) return "0";
            string[] u = new string[] { "B", "KB", "MB", "GB", "TB" };
            double v = b; int i = 0;
            while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
            return v.ToString(i == 0 ? "0" : "0.0") + u[i];
        }

        // ---------- 清单 ----------
        void FetchList()
        {
            if (busy) return;
            files.Clear();
            list.Items.Clear();
            lblSummary.Text = "正在获取文件清单…";
            Application.DoEvents();
            try
            {
                int src = cboSource.SelectedIndex;
                List<RepoFile> got = null;
                string used = null;
                if (src != 1)
                {
                    try { got = FetchMs(); used = "魔塔 ModelScope"; }
                    catch (Exception ex) { Append("魔塔获取失败：" + ex.Message); }
                }
                if (got == null && src != 0)
                {
                    got = FetchHf();
                    used = "HuggingFace 镜像";
                }
                if (got == null) got = FetchMs();
                files = got;
                totalBytes = 0;
                foreach (RepoFile f in files) totalBytes += f.Size;
                foreach (RepoFile f in files)
                {
                    ListViewItem it = new ListViewItem(f.Path);
                    it.SubItems.Add(Fmt(f.Size));
                    it.SubItems.Add("");
                    list.Items.Add(it);
                }
                string dest = txtDest.Text.Trim();
                long free = -1;
                try
                {
                    string root = System.IO.Path.GetPathRoot(dest);
                    if (!string.IsNullOrEmpty(root)) free = new DriveInfo(root).AvailableFreeSpace;
                }
                catch { }
                lblSummary.Text = "共 " + files.Count + " 个文件 / " + Fmt(totalBytes) +
                    (free >= 0 ? "　目标盘剩余 " + Fmt(free) : "") +
                    (free >= 0 && free < totalBytes ? "　空间不够！" : "　来源：" + used);
                Append("清单已获取：" + files.Count + " 个文件 / " + Fmt(totalBytes) + "（" + used + "）");
                btnStart.Enabled = files.Count > 0;
            }
            catch (Exception ex)
            {
                lblSummary.Text = "获取失败";
                Append("获取失败：" + ex.Message);
            }
        }

        List<RepoFile> FetchMs()
        {
            string url = "https://modelscope.cn/api/v1/models/" + MsRepo + "/repo/files?Revision=master&Recursive=true";
            string body = HttpGet(url, 60000);
            JavaScriptSerializerHelper h = new JavaScriptSerializerHelper();
            return h.ParseMsFiles(body);
        }

        List<RepoFile> FetchHf()
        {
            string url = "https://hf-mirror.com/api/models/" + HfRepo + "/tree/main?recursive=true";
            string body;
            try { body = HttpGet(url, 60000); }
            catch
            {
                body = HttpGet("https://huggingface.co/api/models/" + HfRepo + "/tree/main?recursive=true", 60000);
            }
            JavaScriptSerializerHelper h = new JavaScriptSerializerHelper();
            return h.ParseHfFiles(body);
        }

        static string HttpGet(string url, int timeoutMs)
        {
            for (int hop = 0; hop < 6; hop++)
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.UserAgent = "Mozilla/5.0 h3-ncnn-Studio/" + AppInfo.Version;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.AllowAutoRedirect = false;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                {
                    int code = (int)resp.StatusCode;
                    if (code >= 300 && code < 400)
                    {
                        string loc = resp.Headers["Location"];
                        if (string.IsNullOrEmpty(loc)) throw new Exception("HTTP " + code + " 没有 Location");
                        if (loc.StartsWith("/"))
                        {
                            Uri b = new Uri(url);
                            loc = b.Scheme + "://" + b.Host + loc;
                        }
                        url = loc;
                        continue;
                    }
                    using (StreamReader sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        return sr.ReadToEnd();
                }
            }
            throw new Exception("重定向次数过多");
        }

        string UrlFor(string path)
        {
            bool ms = cboSource.SelectedIndex != 1;
            if (ms) return "https://modelscope.cn/models/" + MsRepo + "/resolve/master/" + EscapePath(path);
            return "https://hf-mirror.com/" + HfRepo + "/resolve/main/" + EscapePath(path);
        }

        static string EscapePath(string p)
        {
            string[] seg = p.Split('/');
            for (int i = 0; i < seg.Length; i++) seg[i] = Uri.EscapeDataString(seg[i]);
            return string.Join("/", seg);
        }

        // ---------- 下载 ----------
        async void StartDownload()
        {
            if (busy || files.Count == 0) return;
            string aria = Aria2.Find();
            if (aria == null)
            {
                DialogResult r = MessageBox.Show(this,
                    "没有找到 aria2c.exe。\r\n\r\n要现在自动下载安装吗？约 2.4 MB，来自 aria2 官方发布包，装好后会校验 SHA256。",
                    "缺少下载引擎", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return;
                aria = Aria2.Install(this, Append);
                if (aria == null)
                {
                    MessageBox.Show(this, "aria2 安装失败，可以手动把 aria2c.exe 放到程序目录。", "提示");
                    return;
                }
            }

            string dest = txtDest.Text.Trim();
            if (string.IsNullOrEmpty(dest))
            {
                MessageBox.Show(this, "先选保存目录。", "提示");
                return;
            }
            Directory.CreateDirectory(dest);

            long need = 0;
            foreach (RepoFile f in files)
            {
                string full = System.IO.Path.Combine(dest, f.Path.Replace('/', '\\'));
                long have = 0;
                try { if (File.Exists(full)) have = new FileInfo(full).Length; } catch { }
                if (have != f.Size) need += Math.Max(0, f.Size - have);
            }
            long free = -1;
            try { free = new DriveInfo(System.IO.Path.GetPathRoot(dest)).AvailableFreeSpace; } catch { }
            if (free >= 0 && free < need)
            {
                MessageBox.Show(this, "磁盘空间不够。\r\n\r\n还需要：" + Fmt(need) + "\r\n剩余：" + Fmt(free), "空间不足", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            busy = true; cancel = false;
            btnFetch.Enabled = false; btnStart.Enabled = false; btnStop.Enabled = true; btnClose.Enabled = false;
            doneBytes = 0;
            bar.Value = 0;

            int ok = 0, skip = 0, fail = 0;
            for (int i = 0; i < files.Count; i++)
            {
                if (cancel) break;
                RepoFile f = files[i];
                string full = System.IO.Path.Combine(dest, f.Path.Replace('/', '\\'));
                string dir = System.IO.Path.GetDirectoryName(full);
                Directory.CreateDirectory(dir);
                ListViewItem it = list.Items[i];
                it.SubItems[2].Text = "检查中";
                Application.DoEvents();

                long have = 0;
                try { if (File.Exists(full)) have = new FileInfo(full).Length; } catch { }
                if (have == f.Size && f.Size > 0)
                {
                    skip++; doneBytes += f.Size;
                    it.SubItems[2].Text = "已存在";
                    it.ForeColor = Color.Gray;
                    UpdateOverall(i);
                    continue;
                }

                it.SubItems[2].Text = "下载中";
                it.ForeColor = Color.Black;
                lblSummary.Text = "(" + (i + 1) + "/" + files.Count + ") " + f.Path + "　" + Fmt(f.Size);
                Append(">>> " + f.Path + "  " + Fmt(f.Size));

                string url = UrlFor(f.Path);
                int rc = await System.Threading.Tasks.Task.Run(() =>
                {
                    return RunAria(aria, url, dir, System.IO.Path.GetFileName(full), f.Size, i, it);
                });
                if (rc == 0)
                {
                    ok++; doneBytes += f.Size;
                    it.SubItems[2].Text = "完成";
                    it.ForeColor = Color.FromArgb(20, 120, 60);
                }
                else if (rc == -2)
                {
                    it.SubItems[2].Text = "已暂停";
                    break;
                }
                else
                {
                    fail++;
                    it.SubItems[2].Text = "失败 " + rc;
                    it.ForeColor = Color.Firebrick;
                    Append("!!! 失败：" + f.Path + "（退出码 " + rc + "）");
                }
                UpdateOverall(i);
            }

            busy = false;
            btnFetch.Enabled = true; btnStart.Enabled = true; btnStop.Enabled = false; btnClose.Enabled = true;
            lblSummary.Text = "结束：完成 " + ok + "，跳过 " + skip + "，失败 " + fail + (cancel ? "，已暂停" : "");
            Append("=== " + lblSummary.Text);

            string modelDir = System.IO.Path.Combine(dest, "h3");
            if (Directory.Exists(modelDir))
            {
                DownloadedModelDir = modelDir;
                if (fail == 0 && !cancel)
                {
                    if (MessageBox.Show(this, "下载完成。\r\n\r\n要把主界面的「模型目录」切到 " + modelDir + " 吗？",
                        "完成", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
                    {
                        Close();
                    }
                }
            }
        }

        void UpdateOverall(int index)
        {
            long total = 0, done = 0;
            for (int i = 0; i < list.Items.Count; i++)
            {
                string st = list.Items[i].SubItems[2].Text;
                long sz = files[i].Size;
                total += sz;
                if (st == "完成" || st == "已存在") done += sz;
            }
            int pct = total > 0 ? (int)(100.0 * done / total) : 0;
            if (pct >= 0 && pct <= 100) bar.Value = pct;
        }

        int RunAria(string aria, string url, string dir, string outName, long size, int fileIndex, ListViewItem it)
        {
            ProcessStartInfo psi = new ProcessStartInfo(aria);
            int cx = 16;
            psi.Arguments = "\"" + url + "\" -x" + cx + " -s" + cx + " -k 1M -d \"" + dir + "\" -o \"" + outName + "\""
                + " --continue=true --file-allocation=none --max-connection-per-server=" + cx
                + " --min-split-size=1M --retry-wait=3 --max-tries=5 --timeout=30 --auto-save-interval=1"
                + " --summary-interval=1 --console-log-level=warn";
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Encoding.UTF8;
            psi.StandardErrorEncoding = Encoding.UTF8;

            using (Process p = new Process())
            {
                p.StartInfo = psi;
                Action<string> sink = delegate(string line)
                {
                    if (line == null) return;
                    Match m = Regex.Match(line, @"\[#\w+\s+([0-9.]+[KMG]iB)/([0-9.]+[KMG]iB)\((\d+)%\)");
                    if (m.Success)
                    {
                        try
                        {
                            BeginInvoke(new Action(delegate
                            {
                                if (IsDisposed) return;
                                it.SubItems[2].Text = "下载中 " + m.Groups[3].Value + "%";
                                int filePct = int.Parse(m.Groups[3].Value);
                                // 整体进度：已完成 + 当前文件按比例
                                long totalAll = 0, doneAll = 0;
                                for (int i = 0; i < files.Count; i++)
                                {
                                    totalAll += files[i].Size;
                                    string st = list.Items[i].SubItems[2].Text;
                                    if (i < fileIndex && (st == "完成" || st == "已存在")) doneAll += files[i].Size;
                                    else if (i < fileIndex && st.StartsWith("失败")) { }
                                }
                                long cur = (long)(files[fileIndex].Size * filePct / 100.0);
                                int pctAll = totalAll > 0 ? (int)(100.0 * (doneAll + cur) / totalAll) : 0;
                                if (pctAll >= 0 && pctAll <= 100) bar.Value = pctAll;
                            }));
                        }
                        catch { }
                    }
                };
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) sink(e.Data); };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) sink(e.Data); };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                while (!p.HasExited)
                {
                    if (cancel)
                    {
                        try { p.Kill(); } catch { }
                        try { p.WaitForExit(3000); } catch { }
                        return -2;
                    }
                    Thread.Sleep(300);
                }
                p.WaitForExit();
                return p.ExitCode;
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (busy)
            {
                cancel = true;
                e.Cancel = true;
                lblSummary.Text = "正在暂停，稍等再关…";
                return;
            }
            base.OnFormClosing(e);
        }
    }

    // 轻量 JSON 解析：只认 ModelScope / HF 两种清单结构，避免引第三方库
    class JavaScriptSerializerHelper
    {
        public List<RepoFile> ParseMsFiles(string body)
        {
            List<RepoFile> l = new List<RepoFile>();
            // {"Data":{"Files":[{"Path":"h3/...","Size":123,"Type":"blob"},...]}}
            int idx = body.IndexOf("\"Files\"");
            if (idx < 0) throw new Exception("返回里没有 Files 字段");
            int arr = body.IndexOf('[', idx);
            int end = MatchBracket(body, arr, '[', ']');
            string inner = body.Substring(arr + 1, end - arr - 1);
            foreach (string obj in SplitObjects(inner))
            {
                string path = GetStr(obj, "Path");
                long size = GetLong(obj, "Size");
                string type = GetStr(obj, "Type");
                if (type == "blob" && !string.IsNullOrEmpty(path)) l.Add(new RepoFile { Path = path, Size = size });
            }
            return l;
        }

        public List<RepoFile> ParseHfFiles(string body)
        {
            List<RepoFile> l = new List<RepoFile>();
            // [{"type":"file","path":"h3/...","size":123},...]
            foreach (string obj in SplitObjects(body))
            {
                if (GetStr(obj, "type") != "file") continue;
                string path = GetStr(obj, "path");
                long size = GetLong(obj, "size");
                if (!string.IsNullOrEmpty(path)) l.Add(new RepoFile { Path = path, Size = size });
            }
            return l;
        }

        static IEnumerable<string> SplitObjects(string s)
        {
            int depth = 0, start = -1;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '{') { if (depth == 0) start = i; depth++; }
                else if (c == '}') { depth--; if (depth == 0 && start >= 0) { yield return s.Substring(start, i - start + 1); start = -1; } }
            }
        }

        static int MatchBracket(string s, int start, char open, char close)
        {
            int depth = 0;
            for (int i = start; i < s.Length; i++)
            {
                if (s[i] == open) depth++;
                else if (s[i] == close) { depth--; if (depth == 0) return i; }
            }
            return s.Length - 1;
        }

        static string GetStr(string obj, string key)
        {
            string pat = "\"" + key + "\"";
            int i = obj.IndexOf(pat, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return null;
            int colon = obj.IndexOf(':', i + pat.Length);
            if (colon < 0) return null;
            int q1 = obj.IndexOf('"', colon + 1);
            if (q1 < 0) return null;
            int q2 = q1 + 1;
            while (q2 < obj.Length)
            {
                if (obj[q2] == '"' && obj[q2 - 1] != '\\') break;
                q2++;
            }
            if (q2 >= obj.Length) return null;
            return obj.Substring(q1 + 1, q2 - q1 - 1);
        }

        static long GetLong(string obj, string key)
        {
            string pat = "\"" + key + "\"";
            int i = obj.IndexOf(pat, StringComparison.OrdinalIgnoreCase);
            if (i < 0) return 0;
            int colon = obj.IndexOf(':', i + pat.Length);
            if (colon < 0) return 0;
            int j = colon + 1;
            while (j < obj.Length && (obj[j] == ' ' || obj[j] == '\t')) j++;
            int k = j;
            while (k < obj.Length && (char.IsDigit(obj[k]) || obj[k] == '-')) k++;
            long v;
            if (long.TryParse(obj.Substring(j, k - j), out v)) return v;
            return 0;
        }
    }
}
