using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace H3Studio
{
    static class SelfTest
    {
        public static int Run(Action<string> log)
        {
            int fail = 0;
            Action<bool, string> check = delegate(bool ok, string name)
            {
                if (ok) { if (log != null) log("PASS  " + name); }
                else { fail++; if (log != null) log("FAIL  " + name); }
            };

            // 1) T2VA 基本参数拼装
            H3Job j = new H3Job();
            j.Mode = "t2va";
            j.Prompt = "a red teapot";
            j.Width = 384; j.Height = 256; j.Frames = 56;
            j.Output = @"E:\out\a.webm";
            string line = Core.BuildArgumentLine(j);
            check(line.StartsWith("-t t2va -p "), "T2VA：以 -t t2va -p 开头");
            check(line.Contains("-s 384,256"), "T2VA：分辨率拼成 384,256");
            check(line.Contains("-f 56"), "T2VA：帧数");
            check(line.Contains("-l 50"), "T2VA：默认步数 50");
            check(line.Contains("-r 42"), "T2VA：默认种子 42");
            check(line.Contains("--vram-budget 14336"), "T2VA：默认显存预算 14336");
            check(line.EndsWith("-o E:\\out\\a.webm") || line.EndsWith("-o \"E:\\out\\a.webm\""), "T2VA：输出在末尾");

            // 2) 提示词带空格要加引号
            j.Prompt = "a red teapot rotates";
            line = Core.BuildArgumentLine(j);
            check(line.Contains("\"a red teapot rotates\""), "提示词含空格时加引号");

            // 2b) MP4：h3 实际写临时 webm，最终文件仍是 mp4
            H3Job mp4 = new H3Job();
            mp4.Mode = "t2va"; mp4.Prompt = "x";
            mp4.Output = @"E:\out\a.mp4";
            mp4.EncodePath = @"E:\out\a.encode.webm";
            mp4.Format = "mp4"; mp4.Mp4 = true;
            string mp4Line = Core.BuildArgumentLine(mp4);
            check(mp4Line.EndsWith("-o E:\\out\\a.encode.webm") || mp4Line.EndsWith("-o \"E:\\out\\a.encode.webm\""),
                  "MP4：h3 命令行写临时 webm");
            check(!mp4Line.Contains(".mp4"), "MP4：命令行里不出现 mp4");

            // 2c) 秒数 ↔ 帧数（h3 固定 24 fps）            check(Core.SecondsToFrames(2.33) == 56, "秒数：2.33 秒 = 56 帧");
            check(Core.SecondsToFrames(5.17) == 124, "秒数：5.17 秒 = 124 帧");
            check(Core.SecondsToFrames(0.01) == 1, "秒数：极小值至少 1 帧");
            check(Math.Abs(Core.FramesToSeconds(56) - 2.33) < 0.01, "秒数：56 帧 ≈ 2.33 秒");
            List<int> segSec = Core.ParseSecondsList("2.33, 2.5");
            check(segSec.Count == 2 && segSec[0] == 56 && segSec[1] == 60, "秒数：每段秒数列表 → 帧数");

            // 2d) 进程名比较：本工具 h3-ncnn-Studio 不能被当成 h3-ncnn-vulkan
            check(!Core.IsSameProcessName("h3-ncnn-Studio", "h3-ncnn-vulkan"), "进程：h3-ncnn-Studio ≠ h3-ncnn-vulkan");
            check(Core.IsSameProcessName("h3-ncnn-vulkan.exe", "h3-ncnn-vulkan"), "进程：忽略 .exe 与大小写");

            // 2e) 宽高自动对齐 32
            check(Core.Snap32(400) == 416, "对齐：400 → 416");
            check(Core.Snap32(250) == 256, "对齐：250 → 256");
            check(Core.Snap32(384) == 384, "对齐：384 不变");
            check(Core.Snap32(10) == 32, "对齐：太小取 32");

            // 3) FL2VA：3 张关键帧 → 2 段
            H3Job f = new H3Job();
            f.Mode = "fl2va";
            f.Prompt = "turn it blue";
            f.Width = 384; f.Height = 256;
            f.Output = @"E:\out\f.webm";
            f.Images.Add(@"C:\a.png"); f.Images.Add(@"C:\b.png"); f.Images.Add(@"C:\c.png");
            f.SegFrames.Add(56); f.SegFrames.Add(64);
            f.SegPrompts.Add("seg one"); f.SegPrompts.Add("seg two");
            string fl = Core.BuildArgumentLine(f);
            check(f.SegCount == 2, "FL2VA：3 张关键帧 = 2 段");
            check(CountOf(fl, "-i ") == 3, "FL2VA：3 个 -i");
            check(CountOf(fl, "-f ") == 2 && fl.Contains("-f 56") && fl.Contains("-f 64"), "FL2VA：每段一个 -f");
            check(CountOf(fl, "-p ") == 3, "FL2VA：共享提示词 + 2 段提示词");

            // 4) FL2VA 帧数留空 → 用默认帧数补齐
            H3Job f2 = new H3Job();
            f2.Mode = "fl2va"; f2.Prompt = "x"; f2.Output = @"E:\out\f2.webm";
            f2.Images.Add(@"C:\a.png"); f2.Images.Add(@"C:\b.png");
            List<int> rf = Core.ResolveSegFrames(f2);
            check(rf.Count == 1 && rf[0] == f2.Frames, "FL2VA：段帧数留空时用默认帧数");

            // 5) 校验：分辨率必须是 32 的倍数
            H3Job bad = new H3Job();
            bad.Prompt = "x"; bad.Output = @"E:\out\x.webm"; bad.Width = 400; bad.Height = 250;
            check(Core.Validate(bad) != null, "校验：400×250 被拦下（非 32 倍数）");
            bad.Width = 384; bad.Height = 256;
            check(Core.Validate(bad) == null, "校验：384×256 通过");

            // 6) 校验：FL2VA 只有 1 张关键帧要报错
            H3Job one = new H3Job();
            one.Mode = "fl2va"; one.Prompt = "x"; one.Output = @"E:\out\x.webm";
            one.Images.Add(@"C:\a.png");
            check(Core.Validate(one) != null, "校验：FL2VA 只有 1 张关键帧被拦下");

            // 7) 校验：段帧数个数不对要报错
            H3Job seg = new H3Job();
            seg.Mode = "fl2va"; seg.Prompt = "x"; seg.Output = @"E:\out\x.webm";
            seg.Images.Add(@"C:\a.png"); seg.Images.Add(@"C:\b.png"); seg.Images.Add(@"C:\c.png");
            seg.SegFrames.Add(56);
            check(Core.Validate(seg) != null, "校验：段帧数个数不对被拦下");

            // 8) 校验：Ref2VA 没有任何参考要报错
            H3Job r = new H3Job();
            r.Mode = "ref2va"; r.Prompt = "x"; r.Output = @"E:\out\x.webm";
            check(Core.Validate(r) != null, "校验：Ref2VA 无参考被拦下");

            // 9) 进度解析
            int pct; string lbl;
            check(Core.TryParseProgress("DiT 1/2 3.29 s", out pct, out lbl) && pct == 50, "进度：DiT 1/2 → 50%");
            check(Core.TryParseProgress("video VAE 2/3", out pct, out lbl) && pct == 66, "进度：video VAE 2/3 → 66%");
            check(Core.TryParseProgress("step 5/50", out pct, out lbl) && pct == 10, "进度：step 5/50 → 10%");
            check(Core.TryParseProgress("frame 12/24", out pct, out lbl) && pct == 50, "进度：frame 12/24 → 50%");
            check(Core.TryParseProgress("  37% done", out pct, out lbl) && pct == 37, "进度：37% → 37%");
            check(!Core.TryParseProgress("loading models", out pct, out lbl), "进度：无关行不误判");

            // 10) 参数引号
            check(Core.Quote("plain") == "plain", "引号：普通串不加引号");
            check(Core.Quote("a b").StartsWith("\""), "引号：含空格加引号");

            // 11) 高级参数
            H3Job adv = new H3Job();
            adv.Prompt = "x"; adv.Output = @"E:\o\a.webm";
            adv.RoughMode = 2; adv.Bake = "both"; adv.KvCacheMiB = 2048;
            adv.RamBudget = 16384; adv.VramBudget = 10240; adv.Device = 0;
            adv.LoRas.Add(@"C:\l1.safetensors"); adv.LoRas.Add(@"C:\l2.safetensors");
            adv.LoRaScales.Add(0.8); adv.LoRaScales.Add(1.2);
            string a = Core.BuildArgumentLine(adv);
            check(a.Contains("--rough-mode 2"), "高级：rough-mode");
            check(a.Contains("--bake-modulations both"), "高级：bake-modulations");
            check(a.Contains("--kv-cache-mib 2048"), "高级：kv-cache");
            check(a.Contains("--ram-budget 16384"), "高级：ram-budget");
            check(a.Contains("--vram-budget 10240"), "高级：vram-budget");
            check(a.Contains("-g 0"), "高级：显卡序号");
            check(CountOf(a, "--lora ") == 2, "高级：两个 --lora");
            check(a.Contains("--lora-scale 0.8") && !a.Contains("0.8,1.2"), "高级：多个 lora 只传一个强度（h3 不收逗号列表）");

            // 11b) 输出文件名：自动名每次换新，不覆盖旧成品
            check(MainForm.IsAutoOutputName(@"E:\out\20261204_1414\h3_ref2va_141450.mp4"), "输出名：自动生成的默认名能识别");
            check(!MainForm.IsAutoOutputName(@"E:\out\我的成片.mp4"), "输出名：手写的名字不当默认名");

            // 12) estimate 开关
            H3Job est = new H3Job();
            est.Prompt = "x"; est.Output = @"E:\o\a.webm"; est.Estimate = true;
            check(Core.BuildArgumentLine(est).Contains("--estimate-memory"), "高级：--estimate-memory");

            // 13) 模型清单解析（魔塔 / HF 两种 JSON）
            JavaScriptSerializerHelper js = new JavaScriptSerializerHelper();
            string msJson = "{\"Data\":{\"Files\":[{\"Path\":\"h3/LICENSE\",\"Size\":17210,\"Type\":\"blob\"},{\"Path\":\"h3\",\"Size\":0,\"Type\":\"tree\"},{\"Path\":\"config.json\",\"Size\":412,\"Type\":\"blob\"}]}}";
            List<RepoFile> msFiles = js.ParseMsFiles(msJson);
            check(msFiles.Count == 2, "清单：魔塔只取 blob（tree 跳过）");
            check(msFiles[0].Path == "h3/LICENSE" && msFiles[0].Size == 17210, "清单：魔塔路径与大小");
            string hfJson = "[{\"type\":\"file\",\"path\":\"h3/LICENSE\",\"size\":17210},{\"type\":\"directory\",\"path\":\"h3/vae\"}]";
            List<RepoFile> hfFiles = js.ParseHfFiles(hfJson);
            check(hfFiles.Count == 1 && hfFiles[0].Path == "h3/LICENSE", "清单：HF 只取 file");
            check(js.ParseMsFiles("{\"Data\":{\"Files\":[{\"Path\":\"x\",\"Size\":5,\"Type\":\"blob\"}]}}").Count == 1, "清单：网络返回小样本也能解析");

            // 14) 输出默认目录规则
            check(AppInfo.DefaultOutputRoot.EndsWith("output"), "默认输出根目录在 output");
            check(AppInfo.DefaultModelDir.EndsWith("h3"), "默认模型目录以 h3 结尾");

            // 15) 窗口拉伸：横向按增量铺满，纵向只给日志框加高
            System.Drawing.Rectangle log0 = new System.Drawing.Rectangle(12, 702, 996, 186);
            System.Drawing.Rectangle logW = MainForm.StretchRect(log0, MainForm.StretchMode.W, 400, 200);
            check(logW.Width == 1396 && logW.Height == 186, "拉伸：拉宽只加宽，日志框高度不变");
            System.Drawing.Rectangle logWH = MainForm.StretchRect(log0, MainForm.StretchMode.WH, 400, 200);
            check(logWH.Width == 1396 && logWH.Height == 386, "拉伸：拉宽拉高，日志框宽高一起长");
            System.Drawing.Rectangle btn0 = new System.Drawing.Rectangle(896, 4, 56, 25);
            System.Drawing.Rectangle btnX = MainForm.StretchRect(btn0, MainForm.StretchMode.MoveX, 400, 0);
            check(btnX.X == 1296 && btnX.Width == 56, "拉伸：右侧按钮只右移不变宽");
            System.Drawing.Rectangle narrow = MainForm.StretchRect(log0, MainForm.StretchMode.W, -2000, 0);
            check(narrow.Width == 40, "拉伸：窗口被压小时宽度有下限保护");

            // 16) 提示词换行必须折成单行：换行会把 cmd 命令行切断，末尾的日志重定向跟着丢失
            check(Core.FlattenPrompt("a\r\n\r\nb") == "a b", "提示词：空行折叠成单空格");
            check(Core.FlattenPrompt("  a  \n  b  ") == "a b", "提示词：行首尾空白去掉");
            check(Core.FlattenPrompt("a b") == "a b", "提示词：单行原样返回");
            H3Job mlJob = new H3Job();
            mlJob.Mode = "t2va"; mlJob.Prompt = "line1\nline2";
            mlJob.Width = 384; mlJob.Height = 256; mlJob.Frames = 56;
            mlJob.Output = @"E:\o\a.webm";
            string mlLine = Core.BuildArgumentLine(mlJob);
            check(mlLine.IndexOf('\n') < 0 && mlLine.IndexOf('\r') < 0, "提示词：拼出的命令行里没有换行");
            check(mlLine.Contains("line1 line2"), "提示词：多行合并成一段");

            // 17) 命令行编码：GBK 系统上中文参数会不会被系统破坏（后端把 argv 当 UTF-8）
            check(Core.IsGbkSafe("plain ascii path"), "编码：纯英文路径安全");
            check(Core.IsGbkSafe(@"E:\resource\测试\美女\微信图片_20261202164016_44841_43.png"), "编码：常见中文路径安全");
            check(Core.IsGbkSafe(@"E:\out\文件夹\"), "编码：文件夹+反斜杠安全（反斜杠能吸收落单字节）");
            check(!Core.IsGbkSafe(@"E:\out\文件夹.png"), "编码：文件夹.png 不安全（落单首字节 + 点号）");
            int pads;
            string p1 = Core.PadPromptForGbk("图1中的女人在街上走", out pads);
            check(pads == 1 && Core.IsGbkSafe(p1), "编码：图1… 补 1 处后安全");
            string p2 = Core.PadPromptForGbk("女孩跳", out pads);
            check(pads == 1 && p2.EndsWith("\u3000") && Core.IsGbkSafe(p2), "编码：句末中文补 1 处");
            string p3 = Core.PadPromptForGbk("a red teapot", out pads);
            check(pads == 0 && p3 == "a red teapot", "编码：纯英文提示词不动");
            string p4 = Core.PadPromptForGbk("图A", out pads);
            check(pads == 0 && p4 == "图A", "编码：中文后面跟字母不用补");
            H3Job enc = new H3Job();
            enc.Mode = "ref2va";
            enc.Prompt = "图1中的女人在街上走";
            enc.Output = @"E:\o\a.webm";
            enc.Images.Add(@"E:\resource\测试\美女\微信图片_20261202164016_44841_43.png");
            int encPads;
            string encLine = Core.BuildArgumentLine(enc, true, out encPads);
            check(encPads == 1 && Core.IsGbkSafeBytes(Encoding.UTF8.GetBytes(encLine)), "编码：整条命令行往返无损");
            check(!Core.BuildArgumentLine(enc).Contains("\u3000"), "编码：复制命令行用不补的版本");

            if (log != null) log("---- 自检结束：失败 " + fail + " 项 ----");
            return fail;
        }

        static int CountOf(string s, string token)
        {
            int n = 0, i = 0;
            while ((i = s.IndexOf(token, i, StringComparison.Ordinal)) >= 0) { n++; i += token.Length; }
            return n;
        }
    }
}
