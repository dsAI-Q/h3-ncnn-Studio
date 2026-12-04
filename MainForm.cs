using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace H3Studio
{
    class MainForm : Form
    {
        // 窗口拉伸时各控件的伸缩方式（原先全是写死坐标，拉大只多白边）
        internal enum StretchMode { W, WH, MoveX, MoveXW }

        // 头部
        TextBox txtExe;
        Button btnPickExe;
        Label lblExeState;

        // 三个页签
        TabControl tabs;
        TabPage tabT2, tabFL, tabRef;

        TextBox txtPromptT2, txtPromptFL, txtPromptRef;
        bool syncingPrompt;

        ListBox lstKeys, lstRefs;
        Button btnKeyAdd, btnKeyUp, btnKeyDown, btnKeyDel;
        TextBox txtSegFrames, txtSegPrompts, txtLastImage;
        Button btnPickLast;
        TextBox txtRefVideo, txtRefAudio;
        Button btnPickRefVideo, btnPickRefAudio;
        NumericUpDown numRefShort, numRefVidShort;
        Label lblRefVidEdge;
        CheckBox chkAspectFL, chkAspectRef;
        bool loadingConfig;

        // 高级参数
        NumericUpDown numW, numH, numSeconds, numSteps, numSeed, numDevice;
        NumericUpDown numKv, numRam, numVram;
        ComboBox cboRough, cboBake, cboFormat;
        TextBox txtModelDir, txtExtra, txtLora, txtTmp;
        Button btnPickModel, btnLora, btnLoraClear;

        // 底部
        TextBox txtOutput;
        Button btnPickOutput, btnStart, btnCancel, btnEstimate, btnCopyCmd, btnHelp, btnOpenOut;
        Label lblStatus;
        Label lblFps, lblVramFree, lblHwInfo;
        System.Windows.Forms.Timer hwTimer;
        int lastVramTotal, lastVramFree;
        float uiScale = 1f;

        // 布局基准：FitToScreen 之后记下每个控件的原始矩形，窗口尺寸变化时按增量重排
        Dictionary<Control, Rectangle> layBase = new Dictionary<Control, Rectangle>();
        Dictionary<Control, StretchMode> layMode = new Dictionary<Control, StretchMode>();
        bool layReady;
        Size layAnchor;
        int wantWinW, wantWinH;      // 上次关闭时的窗口尺寸（settings.json）
        ToolTip tip;
        ProgressBar bar;
        RichTextBox txtLog;
        PictureBox picQr1, picQr2;
        Font logFont;
        bool showingAd = true;

        // 运行态
        H3Process proc;
        int procPid = -1;
        volatile bool cancelFlag;
        DateTime startedAt;
        string lastTail = "";
        string runLogPath;
        long runLogOffset;
        StringBuilder runLogBuf = new StringBuilder();
        System.Windows.Forms.Timer tailTimer;
        int lastPercent = -1;
        int lowMemTicks;
        bool lowMemWarned;
        System.Windows.Forms.Timer tickTimer;

        public MainForm()
        {
            Text = "大圣Ai · h3-ncnn-Studio " + AppInfo.Version;
            ClientSize = new Size(1020, 900);
            MinimumSize = new Size(1020, 900);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9f);
            BackColor = Color.FromArgb(246, 249, 249);
            AllowDrop = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildHeader();
            BuildTabs();
            BuildAdvanced();
            BuildBottom();
            LoadConfig();
            RefreshExeState();
            if (Program.AutoMode) ApplyRunOptions();
            tickTimer = new System.Windows.Forms.Timer();
            tickTimer.Interval = 1000;
            tickTimer.Tick += delegate
            {
                if (proc == null || proc.HasExited) { tickTimer.Stop(); return; }
                double s = (DateTime.Now - startedAt).TotalSeconds;
                if (lastPercent < 0)
                    lblStatus.Text = "运行中 " + FmtSecs(s) + "（加载权重 / 显存规划阶段）";
                CheckFreeRam();
            };
            ShowAdCard();
            lblStatus.Text = "就绪";
            RefreshHwInfo(true);
            hwTimer = new System.Windows.Forms.Timer();
            hwTimer.Interval = 3000;
            hwTimer.Tick += delegate { RefreshHwInfo(false); };
            hwTimer.Start();
        }

        // 实时显示可用/总内存 + 显存空闲/总量（定时器每 3 秒刷一次内存）
        void RefreshHwInfo(bool withVram)
        {
            try
            {
                long avail = Core.AvailPhysMB();
                long total = Core.TotalPhysMB();
                string ram = avail > 0 && total > 0
                    ? "内存 " + (avail / 1024.0).ToString("0.0") + "/" + (total / 1024.0).ToString("0.0") + " GB"
                    : "内存 -";
                if (withVram)
                {
                    int t, f;
                    if (QueryVram(out t, out f))
                    {
                        lastVramTotal = t; lastVramFree = f;
                    }
                }
                string vram = lastVramTotal > 0
                    ? "　显存 " + lastVramFree + "/" + lastVramTotal + " MiB"
                    : "";
                if (lblHwInfo != null) lblHwInfo.Text = ram + vram;
                if (lblVramFree != null && lastVramTotal > 0)
                    lblVramFree.Text = "空闲 " + lastVramFree;
            }
            catch { }
        }

        // 读 nvidia-smi，拿到总显存/空闲显存（多卡时按「显卡序号」挑，-1/越界就用第 0 张）
        bool QueryVram(out int total, out int free)
        {
            total = 0; free = 0;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("nvidia-smi",
                    "--query-gpu=index,memory.total,memory.free --format=csv,noheader,nounits");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string outp = p.StandardOutput.ReadToEnd();
                    try { p.WaitForExit(6000); } catch { }
                    if (outp.Trim().Length == 0) return false;
                    int want = numDevice == null ? 0 : (int)numDevice.Value;
                    int firstT = -1, firstF = -1;
                    foreach (string line in outp.Split('\n'))
                    {
                        string ln = line.Trim();
                        if (ln.Length == 0) continue;
                        string[] a = ln.Split(',');
                        int idx, t, f;
                        if (a.Length < 3) continue;
                        if (!int.TryParse(a[0].Trim(), out idx)) continue;
                        if (!int.TryParse(a[1].Trim(), out t)) continue;
                        if (!int.TryParse(a[2].Trim(), out f)) continue;
                        if (firstT < 0) { firstT = t; firstF = f; }
                        if (idx == want) { total = t; free = f; return true; }
                    }
                    if (firstT > 0) { total = firstT; free = firstF; return true; }
                }
            }
            catch { }
            return false;
        }

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            FitToScreen();
            // 记下缩放后的基准尺寸：之后窗口拉宽/拉高都按相对基准的增量重排
            foreach (KeyValuePair<Control, StretchMode> kv in layMode)
            {
                try { layBase[kv.Key] = kv.Key.Bounds; } catch { }
            }
            layReady = true;
            ApplyStretch();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            ApplyStretch();
        }

        // 注册一个跟随窗口伸缩的控件（宽 +dx；WH 再加上高 +dy；MoveX 只右移；MoveXW 右移且加宽）
        void AddStretch(Control c, StretchMode m)
        {
            if (c == null) return;
            layMode[c] = m;
        }

        void ApplyStretch()
        {
            if (!layReady) return;
            int dx = ClientSize.Width - layAnchor.Width;
            int dy = ClientSize.Height - layAnchor.Height;
            if (dx == 0 && dy == 0) return;
            SuspendLayout();
            try
            {
                foreach (KeyValuePair<Control, StretchMode> kv in layMode)
                {
                    Control c = kv.Key;
                    Rectangle b;
                    if (c == null || !layBase.TryGetValue(c, out b)) continue;
                    try
                    {
                        c.Bounds = StretchRect(b, kv.Value, dx, dy);
                    }
                    catch { }
                }
            }
            finally { ResumeLayout(true); }
        }

        // 纯计算：按伸缩方式算出控件新矩形（自检直接测这个，不依赖真窗口）
        internal static Rectangle StretchRect(Rectangle b, StretchMode m, int dx, int dy)
        {
            switch (m)
            {
                case StretchMode.W: return new Rectangle(b.X, b.Y, Math.Max(40, b.Width + dx), b.Height);
                case StretchMode.WH: return new Rectangle(b.X, b.Y, Math.Max(40, b.Width + dx), Math.Max(40, b.Height + dy));
                case StretchMode.MoveX: return new Rectangle(b.X + dx, b.Y, b.Width, b.Height);
                case StretchMode.MoveXW: return new Rectangle(b.X + dx, b.Y, Math.Max(20, b.Width + dx), b.Height);
            }
            return b;
        }

        // 1) 屏幕装不下就整体缩小（1080p 笔记本常见 125% 缩放），保证底部日志框完整可见
        // 2) 然后恢复上次关窗时的窗口尺寸（限定在工作区内，且不小于当前最小尺寸）
        void FitToScreen()
        {
            try
            {
                float force = 0f;
                string env = Environment.GetEnvironmentVariable("H3_TEST_FIT");
                if (!string.IsNullOrEmpty(env)) float.TryParse(env, NumberStyles.Float, CultureInfo.InvariantCulture, out force);
                Rectangle wa = Screen.FromControl(this).WorkingArea;
                float f = 1f;
                if (force > 0f) f = force;
                else if (Height + 16 > wa.Height || Width + 16 > wa.Width)
                    f = Math.Min(1f, Math.Min((float)(wa.Height - 16) / Height, (float)(wa.Width - 16) / Width));
                if (f < 0.99f)
                {
                    if (f < 0.6f) f = 0.6f;
                    uiScale = f;
                    Scale(new SizeF(f, f));
                    ClientSize = new Size((int)(1020 * f), (int)(900 * f));
                    MinimumSize = new Size((int)(1020 * f), (int)(900 * f));
                    ShowAdCard();   // 名片字体跟着缩放，别让底部日志框截掉
                }
                // 设计基准尺寸：控件坐标都是按这个尺寸摆的，窗口比它大多少就铺多宽
                layAnchor = new Size((int)(1020 * f), (int)(900 * f));

                if (wantWinW > 0 && wantWinH > 0)
                {
                    int w = Math.Max(ClientSize.Width, Math.Min(wantWinW, wa.Width - 24));
                    int h = Math.Max(ClientSize.Height, Math.Min(wantWinH, wa.Height - 24));
                    if (w != ClientSize.Width || h != ClientSize.Height) ClientSize = new Size(w, h);
                }
            }
            catch { }
        }

        // 运行中每秒看一次可用内存：只提示，不停止。
        // h3 加载时会把几十 GB 权重映射进内存，可用内存天然只剩几百 MB，这是正常现象，
        // 系统有页面文件顶着，不会卡死；按"低于 2 GB 就杀"会误杀正常加载。
        void CheckFreeRam()
        {
            if (proc == null || proc.HasExited) { lowMemTicks = 0; return; }
            long avail = Core.AvailPhysMB();
            if (avail < 0) return;
            if (avail < 512)
            {
                lowMemTicks++;
                if (lowMemTicks == 3 && !lowMemWarned)
                {
                    lowMemWarned = true;
                    Append("=== 提示：可用内存只剩 " + avail + " MB。h3 正在把权重映射进内存，这属于正常；"
                         + "系统会用页面文件顶住，程序不会因此停止。如果电脑明显卡住，可以自己点「取消」。");
                }
            }
            else
            {
                lowMemTicks = 0;
                lowMemWarned = false;
            }
        }

        void BuildHeader()
        {
            Panel head = new Panel();
            head.SetBounds(0, 0, 1020, 62);
            head.BackColor = Color.FromArgb(12, 74, 78);
            Controls.Add(head);

            Label title = new Label();
            title.Text = "大圣Ai · h3-ncnn-Studio";
            title.ForeColor = Color.White;
            title.Font = new Font("Microsoft YaHei UI", 15f, FontStyle.Bold);
            title.SetBounds(14, 6, 480, 30);
            head.Controls.Add(title);

            Label sub = new Label();
            sub.Text = "h3-ncnn-vulkan　文生 / 首尾帧 / 多模态参考";
            sub.ForeColor = Color.FromArgb(178, 226, 226);
            sub.SetBounds(14, 36, 460, 20);
            head.Controls.Add(sub);

            Label l = new Label();
            l.Text = "程序路径";
            l.ForeColor = Color.FromArgb(200, 235, 235);
            l.SetBounds(496, 8, 62, 20);
            head.Controls.Add(l);

            txtExe = new TextBox();
            txtExe.SetBounds(560, 5, 330, 24);
            txtExe.Text = AppInfo.DefaultH3Exe;
            txtExe.TextChanged += delegate { RefreshExeState(); };
            // 点进来就全选，直接粘贴新路径即可替换
            txtExe.Enter += delegate { txtExe.SelectAll(); };
            // 把 exe 或它所在的文件夹直接拖进来
            txtExe.AllowDrop = true;
            txtExe.DragEnter += delegate(object s, DragEventArgs e)
            {
                e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            };
            txtExe.DragDrop += delegate(object s, DragEventArgs e)
            {
                string[] fs = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (fs == null || fs.Length == 0) return;
                AcceptExePath(fs[0]);
            };
            // 离开时如果是文件夹，自动补上 exe 文件名
            txtExe.LostFocus += delegate { AcceptExePath(txtExe.Text); };
            head.Controls.Add(txtExe);

            btnPickExe = new Button();
            btnPickExe.Text = "选择";
            btnPickExe.SetBounds(896, 4, 56, 25);
            btnPickExe.Click += delegate { PickExe(); };
            head.Controls.Add(btnPickExe);

            lblExeState = new Label();
            lblExeState.SetBounds(520, 34, 480, 20);
            lblExeState.Text = "检查中…";
            lblExeState.ForeColor = Color.FromArgb(255, 226, 150);
            head.Controls.Add(lblExeState);

            // 拉宽时：头部铺满，程序路径框变长，「选择」按钮跟着右移
            AddStretch(head, StretchMode.W);
            AddStretch(txtExe, StretchMode.W);
            AddStretch(btnPickExe, StretchMode.MoveX);
            AddStretch(lblExeState, StretchMode.W);
        }

        void BuildTabs()
        {
            tabs = new TabControl();
            tabs.SetBounds(12, 70, 996, 312);
            tabs.SelectedIndexChanged += delegate { SyncPrompt(); };
            Controls.Add(tabs);

            // ---------- T2VA ----------
            tabT2 = new TabPage("文生视频 T2VA");
            tabT2.BackColor = Color.White;
            tabs.TabPages.Add(tabT2);
            Label l1 = new Label();
            l1.Text = "提示词（英文效果更稳，中文也能用）";
            l1.SetBounds(12, 10, 500, 20);
            tabT2.Controls.Add(l1);
            txtPromptT2 = MakePrompt();
            txtPromptT2.Name = "prompt";
            txtPromptT2.SetBounds(12, 32, 960, 190);
            tabT2.Controls.Add(txtPromptT2);
            Label hint = new Label();
            hint.ForeColor = Color.FromArgb(110, 120, 120);
            hint.Text = "分辨率、帧数、步数、种子在下方「生成参数」里设置；建议先用 384×256 / 56 帧试跑。";
            hint.SetBounds(12, 230, 900, 20);
            tabT2.Controls.Add(hint);

            // ---------- FL2VA ----------
            tabFL = new TabPage("首尾帧 FL2VA");
            tabFL.BackColor = Color.White;
            tabs.TabPages.Add(tabFL);

            Label l2 = new Label();
            l2.Text = "共享提示词（每段提示词留空时用这条）";
            l2.SetBounds(12, 8, 500, 20);
            tabFL.Controls.Add(l2);
            txtPromptFL = MakePrompt();
            txtPromptFL.SetBounds(12, 28, 960, 62);
            tabFL.Controls.Add(txtPromptFL);

            Label l3 = new Label();
            l3.Text = "关键帧（1 张＝只要首帧、尾帧自由；2 张＝首尾；多张＝中间关键帧）";
            l3.SetBounds(12, 96, 520, 20);
            tabFL.Controls.Add(l3);

            lstKeys = new ListBox();
            lstKeys.SetBounds(12, 116, 400, 130);
            lstKeys.HorizontalScrollbar = true;
            lstKeys.AllowDrop = true;
            lstKeys.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            lstKeys.DragDrop += delegate(object s, DragEventArgs e) { AddFiles(lstKeys, e.Data); };
            tabFL.Controls.Add(lstKeys);

            btnKeyAdd = new Button(); btnKeyAdd.Text = "添加…"; btnKeyAdd.SetBounds(420, 116, 84, 26);
            btnKeyAdd.Click += delegate { AddKeys(); };
            tabFL.Controls.Add(btnKeyAdd);
            btnKeyUp = new Button(); btnKeyUp.Text = "上移"; btnKeyUp.SetBounds(420, 146, 84, 26);
            btnKeyUp.Click += delegate { MoveItem(lstKeys, -1); };
            tabFL.Controls.Add(btnKeyUp);
            btnKeyDown = new Button(); btnKeyDown.Text = "下移"; btnKeyDown.SetBounds(420, 176, 84, 26);
            btnKeyDown.Click += delegate { MoveItem(lstKeys, 1); };
            tabFL.Controls.Add(btnKeyDown);
            btnKeyDel = new Button(); btnKeyDel.Text = "删除"; btnKeyDel.SetBounds(420, 206, 84, 26);
            btnKeyDel.Click += delegate { RemoveItem(lstKeys); };
            tabFL.Controls.Add(btnKeyDel);

            Label l4 = new Label();
            l4.Text = "每段时长（秒，段数＝关键帧数-1，逗号分隔；留空＝全部用上面的「时长」）";
            l4.SetBounds(516, 96, 460, 20);
            tabFL.Controls.Add(l4);
            txtSegFrames = new TextBox();
            txtSegFrames.SetBounds(516, 116, 456, 24);
            tabFL.Controls.Add(txtSegFrames);

            Label l5 = new Label();
            l5.Text = "每段提示词（每行一段；行留空＝用共享提示词）";
            l5.SetBounds(516, 146, 460, 20);
            tabFL.Controls.Add(l5);
            txtSegPrompts = new TextBox();
            txtSegPrompts.Multiline = true;
            txtSegPrompts.ScrollBars = ScrollBars.Vertical;
            txtSegPrompts.SetBounds(516, 166, 456, 56);
            tabFL.Controls.Add(txtSegPrompts);

            // 按第一张关键帧的宽高比生成
            chkAspectFL = new CheckBox();
            chkAspectFL.Text = "按第一张关键帧的比例（保持总像素量，宽高对齐 32）";
            chkAspectFL.SetBounds(516, 228, 456, 22);
            chkAspectFL.CheckedChanged += delegate
            {
                if (chkAspectFL.Checked && !loadingConfig) ApplyAspectFromFirstImage(FirstOf(lstKeys), true);
            };
            tabFL.Controls.Add(chkAspectFL);

            Label l6 = new Label();
            l6.Text = "末尾帧（可选，--last-image）";
            l6.SetBounds(12, 254, 220, 20);
            tabFL.Controls.Add(l6);
            txtLastImage = new TextBox();
            txtLastImage.SetBounds(232, 252, 620, 24);
            txtLastImage.AllowDrop = true;
            txtLastImage.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            txtLastImage.DragDrop += delegate(object s, DragEventArgs e) { SetFromDrop(txtLastImage, e.Data); };
            tabFL.Controls.Add(txtLastImage);
            btnPickLast = new Button(); btnPickLast.Text = "选择…"; btnPickLast.SetBounds(858, 251, 84, 26);
            btnPickLast.Click += delegate { SetFromDialog(txtLastImage, "图片|*.png;*.jpg;*.jpeg;*.webp;*.bmp"); };
            tabFL.Controls.Add(btnPickLast);

            // ---------- Ref2VA ----------
            tabRef = new TabPage("多模态参考 Ref2VA");
            tabRef.BackColor = Color.White;
            tabs.TabPages.Add(tabRef);

            Label r1 = new Label();
            r1.Text = "提示词（用 <Picture 1>、<Audio 1> 指代参考素材）";
            r1.SetBounds(12, 8, 600, 20);
            tabRef.Controls.Add(r1);
            txtPromptRef = MakePrompt();
            txtPromptRef.SetBounds(12, 28, 960, 84);
            tabRef.Controls.Add(txtPromptRef);

            Label r2 = new Label();
            r2.Text = "参考图（可多张）";
            r2.SetBounds(12, 118, 300, 20);
            tabRef.Controls.Add(r2);
            lstRefs = new ListBox();
            lstRefs.SetBounds(12, 138, 400, 96);
            lstRefs.HorizontalScrollbar = true;
            lstRefs.AllowDrop = true;
            lstRefs.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            lstRefs.DragDrop += delegate(object s, DragEventArgs e) { AddFiles(lstRefs, e.Data); };
            tabRef.Controls.Add(lstRefs);
            Button refAdd = new Button(); refAdd.Text = "添加…"; refAdd.SetBounds(420, 138, 84, 26);
            refAdd.Click += delegate { AddTo(lstRefs, "图片|*.png;*.jpg;*.jpeg;*.webp;*.bmp"); };
            tabRef.Controls.Add(refAdd);
            Button refDel = new Button(); refDel.Text = "删除"; refDel.SetBounds(420, 168, 84, 26);
            refDel.Click += delegate { RemoveItem(lstRefs); };
            tabRef.Controls.Add(refDel);

            Label r3 = new Label();
            r3.Text = "参考视频（WebM/MKV，含音轨，可选）";
            r3.SetBounds(516, 118, 460, 20);
            tabRef.Controls.Add(r3);
            txtRefVideo = new TextBox();
            txtRefVideo.SetBounds(516, 138, 360, 24);
            txtRefVideo.TextChanged += delegate { UpdateRefVidEdgeState(); };
            txtRefVideo.AllowDrop = true;
            txtRefVideo.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            txtRefVideo.DragDrop += delegate(object s, DragEventArgs e) { SetFromDrop(txtRefVideo, e.Data); };
            tabRef.Controls.Add(txtRefVideo);
            btnPickRefVideo = new Button(); btnPickRefVideo.Text = "选择…"; btnPickRefVideo.SetBounds(882, 137, 90, 26);
            btnPickRefVideo.Click += delegate { SetFromDialog(txtRefVideo, "视频|*.webm;*.mkv;*.mp4"); };
            tabRef.Controls.Add(btnPickRefVideo);

            Label r4 = new Label();
            r4.Text = "参考音频（WAV 或 WebM/MKV，可选）";
            r4.SetBounds(516, 168, 460, 20);
            tabRef.Controls.Add(r4);
            txtRefAudio = new TextBox();
            txtRefAudio.SetBounds(516, 188, 360, 24);
            txtRefAudio.AllowDrop = true;
            txtRefAudio.DragEnter += delegate(object s, DragEventArgs e) { if (e.Data.GetDataPresent(DataFormats.FileDrop)) e.Effect = DragDropEffects.Copy; };
            txtRefAudio.DragDrop += delegate(object s, DragEventArgs e) { SetFromDrop(txtRefAudio, e.Data); };
            tabRef.Controls.Add(txtRefAudio);
            btnPickRefAudio = new Button(); btnPickRefAudio.Text = "选择…"; btnPickRefAudio.SetBounds(882, 187, 90, 26);
            btnPickRefAudio.Click += delegate { SetFromDialog(txtRefAudio, "音频或视频|*.wav;*.webm;*.mkv;*.mp3;*.flac"); };
            tabRef.Controls.Add(btnPickRefAudio);

            Label r5 = new Label();
            r5.Text = "图像短边";
            r5.SetBounds(516, 222, 60, 20);
            tabRef.Controls.Add(r5);
            numRefShort = new NumericUpDown();
            numRefShort.SetBounds(578, 220, 84, 24);
            numRefShort.Minimum = 128; numRefShort.Maximum = 4096; numRefShort.Increment = 32; numRefShort.Value = 512;
            tabRef.Controls.Add(numRefShort);

            Label r6 = new Label();
            lblRefVidEdge = r6;
            r6.Text = "视频短边";
            r6.SetBounds(676, 222, 60, 20);
            tabRef.Controls.Add(r6);
            numRefVidShort = new NumericUpDown();
            numRefVidShort.SetBounds(738, 220, 84, 24);
            numRefVidShort.Minimum = 128; numRefVidShort.Maximum = 2048; numRefVidShort.Increment = 32; numRefVidShort.Value = 768;
            tabRef.Controls.Add(numRefVidShort);

            Label r7 = new Label();
            r7.ForeColor = Color.FromArgb(110, 120, 120);
            r7.Text = "参考图/视频越大越慢；视频短边只对参考视频生效。";
            r7.SetBounds(12, 240, 480, 20);
            tabRef.Controls.Add(r7);

            // 按第一张参考图的宽高比生成（保持总像素量，宽高各自对齐 32）
            chkAspectRef = new CheckBox();
            chkAspectRef.Text = "按首图比例";
            chkAspectRef.SetBounds(830, 221, 130, 22);
            chkAspectRef.CheckedChanged += delegate
            {
                if (chkAspectRef.Checked && !loadingConfig) ApplyAspectFromFirstImage(FirstOf(lstRefs), true);
            };
            tabRef.Controls.Add(chkAspectRef);
            UpdateRefVidEdgeState();

            // 拉宽时：页签铺满，提示词框 / 列表右侧那列输入框跟着变宽，右侧按钮跟着右移
            AddStretch(tabs, StretchMode.W);
            AddStretch(txtPromptT2, StretchMode.W);
            AddStretch(hint, StretchMode.W);
            AddStretch(txtPromptFL, StretchMode.W);
            AddStretch(txtSegFrames, StretchMode.W);
            AddStretch(txtSegPrompts, StretchMode.W);
            AddStretch(chkAspectFL, StretchMode.W);
            AddStretch(txtLastImage, StretchMode.W);
            AddStretch(btnPickLast, StretchMode.MoveX);
            AddStretch(txtPromptRef, StretchMode.W);
            AddStretch(txtRefVideo, StretchMode.W);
            AddStretch(btnPickRefVideo, StretchMode.MoveX);
            AddStretch(txtRefAudio, StretchMode.W);
            AddStretch(btnPickRefAudio, StretchMode.MoveX);
            AddStretch(chkAspectRef, StretchMode.MoveX);
        }

        TextBox MakePrompt()
        {
            TextBox t = new TextBox();
            t.Multiline = true;
            t.ScrollBars = ScrollBars.Vertical;
            t.AcceptsReturn = true;
            t.TextChanged += delegate(object s, EventArgs e) { SyncPromptFrom((TextBox)s); };
            return t;
        }

        void SyncPromptFrom(TextBox src)
        {
            if (syncingPrompt) return;
            syncingPrompt = true;
            try
            {
                if (src != txtPromptT2) txtPromptT2.Text = src.Text;
                if (src != txtPromptFL) txtPromptFL.Text = src.Text;
                if (src != txtPromptRef) txtPromptRef.Text = src.Text;
            }
            finally { syncingPrompt = false; }
        }

        void SyncPrompt()
        {
            if (syncingPrompt) return;
            string p = txtPromptT2.Text;
            if (tabs.SelectedTab == tabFL && txtPromptFL.Text != p) p = txtPromptFL.Text;
            if (tabs.SelectedTab == tabRef && txtPromptRef.Text != p) p = txtPromptRef.Text;
            syncingPrompt = true;
            try
            {
                txtPromptT2.Text = p;
                txtPromptFL.Text = p;
                txtPromptRef.Text = p;
            }
            finally { syncingPrompt = false; }
        }

        string CurrentPrompt()
        {
            if (tabs.SelectedTab == tabFL) return txtPromptFL.Text;
            if (tabs.SelectedTab == tabRef) return txtPromptRef.Text;
            return txtPromptT2.Text;
        }

        void BuildAdvanced()
        {
            GroupBox g = new GroupBox();
            g.Text = "生成参数";
            g.SetBounds(12, 388, 996, 190);
            Controls.Add(g);

            g.Controls.Add(MkLabel("宽 × 高", 12, 24));
            numW = MkNum(70, 22, 80, 32, 1920, 32, 832); g.Controls.Add(numW);
            Label x = MkLabel("×", 156, 24); g.Controls.Add(x);
            numH = MkNum(174, 22, 80, 32, 1088, 32, 480); g.Controls.Add(numH);
            // 随手输入的非 32 倍数，离开输入框就自动对齐
            numW.Leave += delegate { SnapResolution(); };
            numH.Leave += delegate { SnapResolution(); };

            g.Controls.Add(MkLabel("时长(秒)", 262, 24));
            numSeconds = new NumericUpDown();
            numSeconds.SetBounds(326, 22, 64, 24);
            numSeconds.DecimalPlaces = 2;
            numSeconds.Increment = 0.25m;
            numSeconds.Minimum = 0.1m;
            numSeconds.Maximum = 41.67m;          // 1000 帧
            numSeconds.Value = 5.17m;             // 124 帧
            numSeconds.Name = "seconds"; g.Controls.Add(numSeconds);
            numSeconds.ValueChanged += delegate { RefreshFpsHint(); };

            g.Controls.Add(MkLabel("步数", 396, 24));
            numSteps = MkNum(440, 22, 64, 1, 200, 1, 50);
            numSteps.Name = "steps"; g.Controls.Add(numSteps);

            g.Controls.Add(MkLabel("种子", 518, 24));
            numSeed = MkNum(558, 22, 80, 0, 99999999, 1, 42); g.Controls.Add(numSeed);

            g.Controls.Add(MkLabel("显卡序号", 652, 24));
            numDevice = MkNum(722, 22, 70, -1, 15, 1, -1); g.Controls.Add(numDevice);
            numDevice.ValueChanged += delegate { RefreshDeviceHint(); };
            Label devHint = MkLabel("（-1=自动）", 796, 24); devHint.ForeColor = Color.Gray; g.Controls.Add(devHint);

            g.Controls.Add(MkLabel("KV 缓存 MiB", 12, 62));
            numKv = MkNum(116, 60, 80, 0, 65536, 256, 6144); g.Controls.Add(numKv);

            g.Controls.Add(MkLabel("RAM 预算", 210, 62));
            numRam = MkNum(286, 60, 80, 0, 262144, 512, 0); g.Controls.Add(numRam);

            g.Controls.Add(MkLabel("显存预算", 380, 62));
            numVram = MkNum(450, 60, 90, 0, 131072, 256, 14336);
            numVram.Name = "vram"; g.Controls.Add(numVram);
            lblVramFree = MkLabel("", 548, 62);
            lblVramFree.ForeColor = Color.Firebrick; g.Controls.Add(lblVramFree);

            g.Controls.Add(MkLabel("rough", 700, 62));
            cboRough = new ComboBox();
            cboRough.DropDownStyle = ComboBoxStyle.DropDownList;
            cboRough.SetBounds(746, 60, 100, 24);
            cboRough.Items.AddRange(new object[] { "0 精确", "1 交替文本", "2 交替全量", "3 冻结全量" });
            cboRough.SelectedIndex = 0;
            g.Controls.Add(cboRough);

            g.Controls.Add(MkLabel("输出格式", 858, 62));
            cboFormat = new ComboBox();
            cboFormat.DropDownStyle = ComboBoxStyle.DropDownList;
            cboFormat.SetBounds(914, 60, 82, 24);
            cboFormat.Items.AddRange(new object[] { ".webm", ".mkv", ".mp4 转码" });
            cboFormat.SelectedIndex = 0;
            cboFormat.SelectedIndexChanged += delegate { RefreshFormatHint(); };
            g.Controls.Add(cboFormat);

            g.Controls.Add(MkLabel("模型目录", 12, 100));
            txtModelDir = new TextBox();
            txtModelDir.SetBounds(84, 98, 520, 24);
            txtModelDir.Text = AppInfo.DefaultModelDir;
            g.Controls.Add(txtModelDir);
            btnPickModel = new Button(); btnPickModel.Text = "选择…"; btnPickModel.SetBounds(610, 97, 70, 26);
            btnPickModel.Click += delegate { PickFolder(txtModelDir); };
            g.Controls.Add(btnPickModel);

            g.Controls.Add(MkLabel("bake", 700, 100));
            cboBake = new ComboBox();
            cboBake.DropDownStyle = ComboBoxStyle.DropDownList;
            cboBake.SetBounds(746, 98, 100, 24);
            cboBake.Items.AddRange(new object[] { "不构建", "video", "audio", "both" });
            cboBake.SelectedIndex = 0;
            g.Controls.Add(cboBake);

            lblFps = new Label();
            lblFps.AutoSize = true;
            lblFps.Location = new Point(852, 100);
            lblFps.ForeColor = Color.Gray;
            lblFps.Font = new Font("Microsoft YaHei UI", 8f);
            g.Controls.Add(lblFps);
            RefreshFpsHint();
            tip = new ToolTip();
            tip.SetToolTip(cboFormat, "h3 原生只会 .webm（有损）/ .mkv（无损）；MP4 是跑完再用 ffmpeg 转码");

            g.Controls.Add(MkLabel("LoRA", 12, 138));
            txtLora = new TextBox();
            txtLora.SetBounds(84, 136, 600, 24);
            txtLora.ReadOnly = true;
            g.Controls.Add(txtLora);
            btnLora = new Button(); btnLora.Text = "选择…"; btnLora.SetBounds(690, 135, 70, 26);
            btnLora.Click += delegate { AddLora(); };
            g.Controls.Add(btnLora);
            btnLoraClear = new Button(); btnLoraClear.Text = "清空"; btnLoraClear.SetBounds(766, 135, 60, 26);
            btnLoraClear.Click += delegate { txtLora.Text = ""; };
            g.Controls.Add(btnLoraClear);

            g.Controls.Add(MkLabel("额外参数", 840, 138));
            txtExtra = new TextBox();
            txtExtra.SetBounds(908, 136, 76, 24);
            g.Controls.Add(txtExtra);

            g.Controls.Add(MkLabel("分页目录", 12, 166));
            txtTmp = new TextBox();
            txtTmp.SetBounds(84, 164, 560, 24);
            txtTmp.Name = "tmpdir";
            g.Controls.Add(txtTmp);
            Button btnPickTmp = new Button();
            btnPickTmp.Text = "选择…";
            btnPickTmp.SetBounds(650, 163, 70, 26);
            btnPickTmp.Click += delegate { PickFolder(txtTmp); };
            g.Controls.Add(btnPickTmp);
            Label tmpHint = new Label();
            tmpHint.Text = "H3_WEIGHT_TMPDIR（留空=自动用程序目录 tmp）";
            tmpHint.ForeColor = Color.Gray;
            tmpHint.SetBounds(726, 166, 260, 20);
            g.Controls.Add(tmpHint);

            // 拉宽时：参数区铺满，「额外参数」输入框跟着变长（其余输入框右边都紧挨按钮，不再加宽）
            AddStretch(g, StretchMode.W);
            AddStretch(txtExtra, StretchMode.W);
        }

        // 标签必须按文字自适应宽度：固定宽度会盖住右边紧挨着的输入框（z-order 在前）
        Label MkLabel(string t, int x, int y)
        {
            Label l = new Label();
            l.Text = t;
            l.AutoSize = true;
            l.Location = new Point(x, y);
            return l;
        }

        NumericUpDown MkNum(int x, int y, int w, int min, int max, int step, int val)
        {
            NumericUpDown n = new NumericUpDown();
            n.SetBounds(x, y, w, 24);
            n.Minimum = min; n.Maximum = max; n.Increment = step; n.Value = val;
            return n;
        }

        void HintLabel(Control parent, string text, int x, int y, int w)
        {
            Label l = new Label();
            l.Text = text;
            l.ForeColor = Color.Gray;
            l.SetBounds(x, y, w, 20);
            parent.Controls.Add(l);
        }

        // 界面输入秒数，h3 只认帧数（固定 24 fps）
        void RefreshFpsHint()
        {
            if (lblFps == null || numSeconds == null) return;
            int frames = Core.SecondsToFrames((double)numSeconds.Value);
            lblFps.Text = "= " + frames + " 帧 · " + Core.FramesToSeconds(frames).ToString("0.00") + " 秒";
        }

        void RefreshFormatHint()
        {
            if (cboFormat == null) return;
            bool mp4 = cboFormat.SelectedIndex == 2;
            if (mp4 && lblStatus != null)
            {
                string ff = Core.FindFfmpeg();
                if (ff != null)
                {
                    lblStatus.Text = "MP4：已找到 ffmpeg（" + ff + "），跑完自动转码";
                    lblStatus.ForeColor = Color.FromArgb(20, 110, 60);
                }
                else
                {
                    lblStatus.Text = "MP4：没找到 ffmpeg.exe（放 PATH 或程序目录），只能出 webm";
                    lblStatus.ForeColor = Color.Firebrick;
                }
            }
            SyncOutputExtension();
        }

        // 切格式时把输出文件名的扩展名一起改掉（.webm/.mkv/.mp4 之间）
        void SyncOutputExtension()
        {
            if (cboFormat == null || txtOutput == null) return;
            string p = txtOutput.Text.Trim();
            if (p.Length == 0) return;
            string want = CurrentFormatExt();
            string cur = "";
            try { cur = Path.GetExtension(p).ToLowerInvariant(); } catch { }
            if (cur == ".webm" || cur == ".mkv" || cur == ".mp4")
            {
                string np = Path.ChangeExtension(p, want);
                if (np != p) txtOutput.Text = np;
            }
        }

        string CurrentFormatExt()
        {
            return cboFormat.SelectedIndex == 1 ? ".mkv" : (cboFormat.SelectedIndex == 2 ? ".mp4" : ".webm");
        }

        void BuildBottom()
        {
            txtOutput = new TextBox();
            txtOutput.Name = "output";
            txtOutput.SetBounds(84, 590, 800, 24);
            Controls.Add(txtOutput);
            Label lo = new Label();
            lo.Text = "输出文件";
            lo.SetBounds(12, 592, 70, 20);
            Controls.Add(lo);
            btnPickOutput = new Button(); btnPickOutput.Text = "另存…"; btnPickOutput.SetBounds(890, 589, 76, 26);
            btnPickOutput.Click += delegate { PickOutput(); };
            Controls.Add(btnPickOutput);

            btnStart = new Button(); btnStart.Name = "start"; btnStart.Text = "开始生成"; btnStart.SetBounds(12, 622, 110, 30);
            btnStart.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            btnStart.Click += delegate { StartJob(false); };
            Controls.Add(btnStart);

            btnEstimate = new Button(); btnEstimate.Text = "预估显存"; btnEstimate.SetBounds(128, 622, 96, 30);
            btnEstimate.Click += delegate { StartJob(true); };
            Controls.Add(btnEstimate);

            Button btnModels = new Button(); btnModels.Text = "下载全套模型"; btnModels.SetBounds(736, 622, 116, 30);
            btnModels.Click += delegate { OpenModelDownload(); };
            Controls.Add(btnModels);

            Button btnGpu = new Button(); btnGpu.Text = "检测显存"; btnGpu.SetBounds(630, 622, 96, 30);
            btnGpu.Click += delegate { DetectVram(); };
            Controls.Add(btnGpu);

            Button btnPreset = new Button(); btnPreset.Text = "推荐参数"; btnPreset.SetBounds(860, 622, 96, 30);
            btnPreset.Click += delegate { ApplyRecommendedPreset(); };
            Controls.Add(btnPreset);

            btnCancel = new Button(); btnCancel.Text = "取消"; btnCancel.SetBounds(230, 622, 76, 30);
            btnCancel.Enabled = false;
            btnCancel.Click += delegate { CancelJob(); };
            Controls.Add(btnCancel);

            btnCopyCmd = new Button(); btnCopyCmd.Text = "复制命令行"; btnCopyCmd.SetBounds(312, 622, 100, 30);
            btnCopyCmd.Click += delegate { CopyCommand(); };
            Controls.Add(btnCopyCmd);

            btnHelp = new Button(); btnHelp.Text = "参数说明"; btnHelp.SetBounds(418, 622, 90, 30);
            btnHelp.Click += delegate { ShowHelp(); };
            Controls.Add(btnHelp);

            btnOpenOut = new Button(); btnOpenOut.Text = "打开输出目录"; btnOpenOut.SetBounds(514, 622, 110, 30);
            btnOpenOut.Click += delegate { OpenOutputDir(); };
            Controls.Add(btnOpenOut);

            lblStatus = new Label();
            lblStatus.Name = "status";
            lblStatus.SetBounds(12, 660, 600, 20);
            lblHwInfo = new Label();
            lblHwInfo.SetBounds(620, 681, 388, 18);
            lblHwInfo.TextAlign = ContentAlignment.MiddleRight;
            lblHwInfo.ForeColor = Color.Gray;
            lblHwInfo.Font = new Font("Microsoft YaHei UI", 8f);
            Controls.Add(lblHwInfo);
            lblStatus.Text = "就绪";
            lblStatus.ForeColor = Color.FromArgb(20, 90, 160);
            Controls.Add(lblStatus);

            bar = new ProgressBar();
            bar.SetBounds(12, 682, 600, 14);
            bar.Minimum = 0; bar.Maximum = 100;
            Controls.Add(bar);

            // 日志框：空闲时显示品牌名片（可复制、链接可点），开始生成后由日志覆盖
            txtLog = new RichTextBox();
            txtLog.Name = "log";
            txtLog.SetBounds(12, 702, 996, 186);
            txtLog.ReadOnly = true;
            txtLog.BorderStyle = BorderStyle.FixedSingle;
            txtLog.ScrollBars = RichTextBoxScrollBars.Vertical;
            txtLog.BackColor = Color.White;
            txtLog.DetectUrls = false;
            txtLog.WordWrap = true;
            logFont = new Font("Consolas", 8.5f);
            txtLog.Font = logFont;
            txtLog.MouseMove += delegate(object s, MouseEventArgs e)
            {
                try { txtLog.Cursor = UrlAt(e.Location) == null ? Cursors.IBeam : Cursors.Hand; }
                catch { }
            };
            txtLog.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                try
                {
                    string url = UrlAt(e.Location);
                    if (url != null) Process.Start(url);
                }
                catch { }
            };
            // 双击：名片 ⇄ 最近一次运行日志
            txtLog.DoubleClick += delegate
            {
                try { if (showingAd) ShowRunLog(); else ShowAdCard(); } catch { }
            };
            Controls.Add(txtLog);

            // 两张二维码并排在名片右侧（不单独加框，直接压在日志框白底上）
            picQr1 = MakeQrPicture("qr_group.png", "qr_group.png", 517, 712, 145, 148);
            picQr2 = MakeQrPicture("qr_comfy.png", "qr_comfy.png", 676, 716, 140, 140);

            // 拉宽时：输出框变长，「另存」和右侧按钮跟着右移，硬件信息贴右边
            // 拉高时：只有日志框变高（上半部分参数区不动，日志是主要看的地方）
            AddStretch(txtOutput, StretchMode.W);
            AddStretch(btnPickOutput, StretchMode.MoveX);
            AddStretch(btnGpu, StretchMode.MoveX);
            AddStretch(btnModels, StretchMode.MoveX);
            AddStretch(btnPreset, StretchMode.MoveX);
            AddStretch(lblHwInfo, StretchMode.MoveX);
            AddStretch(txtLog, StretchMode.WH);
        }

        PictureBox MakeQrPicture(string resName, string fileName, int x, int y, int w, int h)
        {
            PictureBox p = new PictureBox();
            p.SetBounds(x, y, w, h);
            p.SizeMode = PictureBoxSizeMode.Zoom;
            p.BackColor = Color.White;
            p.BorderStyle = BorderStyle.None;
            p.Image = LoadResImage(resName, fileName);
            Controls.Add(p);
            p.BringToFront();
            return p;
        }

        // ---------------- 文件选择 ----------------
        /// <summary>接受一个文件或文件夹路径：是文件夹就自动找里面的 h3-ncnn-vulkan.exe。</summary>
        void AcceptExePath(string raw)
        {
            if (txtExe == null) return;
            string p = (raw ?? "").Trim().Trim('"');
            if (p.Length == 0) return;
            if (Directory.Exists(p))
            {
                string exe = Path.Combine(p, "h3-ncnn-vulkan.exe");
                if (File.Exists(exe)) p = exe;
                else
                {
                    // 文件夹里没有同名程序：把完整的候选路径填进去，让状态行报「找不到」
                    p = exe;
                }
            }
            if (p != txtExe.Text) txtExe.Text = p;
            RefreshExeState();
        }

        void PickExe()
        {
            // 「选择」按钮给两个入口：选 exe 文件，或直接选程序所在文件夹
            ContextMenuStrip m = new ContextMenuStrip();
            m.ShowImageMargin = false;
            ToolStripMenuItem itFile = new ToolStripMenuItem("选择 h3-ncnn-vulkan.exe 文件…");
            itFile.Click += delegate { PickExeFile(); };
            ToolStripMenuItem itDir = new ToolStripMenuItem("选择程序所在文件夹…");
            itDir.Click += delegate { PickExeFolder(); };
            m.Items.Add(itFile);
            m.Items.Add(itDir);
            m.Show(btnPickExe, new Point(0, btnPickExe.Height));
        }

        void PickExeFile()
        {
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = "h3 程序|h3-ncnn-vulkan.exe|可执行文件|*.exe";
            d.Title = "选择 h3-ncnn-vulkan.exe";
            try { d.InitialDirectory = Path.GetDirectoryName(txtExe.Text); } catch { }
            if (d.ShowDialog(this) == DialogResult.OK) { txtExe.Text = d.FileName; RefreshExeState(); }
        }

        void PickExeFolder()
        {
            FolderBrowserDialog d = new FolderBrowserDialog();
            d.Description = "选择 h3-ncnn-vulkan.exe 所在的文件夹，会自动找里面的程序";
            d.ShowNewFolderButton = false;
            try { d.SelectedPath = Path.GetDirectoryName(txtExe.Text.Trim()); } catch { }
            if (d.ShowDialog(this) != DialogResult.OK) return;
            string exe = Path.Combine(d.SelectedPath, "h3-ncnn-vulkan.exe");
            txtExe.Text = exe;
            RefreshExeState();
            if (!File.Exists(exe))
                MessageBox.Show(this, "这个文件夹里没有 h3-ncnn-vulkan.exe：\r\n" + d.SelectedPath
                    + "\r\n\r\n请确认选的是程序所在的那一层文件夹。", "没找到程序");
        }

        void RefreshExeState()
        {
            if (lblExeState == null) return;
            string exe = (txtExe.Text ?? "").Trim().Trim('"');
            if (Directory.Exists(exe))
            {
                lblExeState.Text = "这是文件夹，要指到里面的 h3-ncnn-vulkan.exe；可直接粘贴完整路径，或点「选择」→ 选程序所在文件夹";
                lblExeState.ForeColor = Color.FromArgb(255, 210, 120);
                return;
            }
            if (!File.Exists(exe))
            {
                lblExeState.Text = "程序不存在，请重新选择（也可以直接粘贴路径，或把 exe 拖进框里）";
                lblExeState.ForeColor = Color.FromArgb(255, 190, 190);
                return;
            }
            string md = txtModelDir == null ? "" : txtModelDir.Text.Trim();
            string[] need = new string[] { "transformer", "text_encoder", "vae", "audio_vae", "processor", "vision" };
            int have = 0;
            foreach (string n in need) if (Directory.Exists(Path.Combine(md, n))) have++;
            lblExeState.Text = "程序就绪　模型目录 " + have + "/6 子目录" + (have == 6 ? "（完整）" : "（不完整）");
            lblExeState.ForeColor = have == 6 ? Color.FromArgb(170, 255, 210) : Color.FromArgb(255, 210, 120);
        }

        void AddKeys()
        {
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = "图片|*.png;*.jpg;*.jpeg;*.webp;*.bmp";
            d.Multiselect = true;
            d.Title = "按顺序选择关键帧（首帧在前）";
            if (d.ShowDialog(this) == DialogResult.OK) foreach (string f in d.FileNames) lstKeys.Items.Add(f);
        }

        void AddTo(ListBox box, string filter)
        {
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = filter;
            d.Multiselect = true;
            if (d.ShowDialog(this) == DialogResult.OK) foreach (string f in d.FileNames) box.Items.Add(f);
        }

        void AddFiles(ListBox box, IDataObject data)
        {
            if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = (string[])data.GetData(DataFormats.FileDrop);
            if (files == null) return;
            foreach (string f in files) if (File.Exists(f)) box.Items.Add(f);
        }

        void SetFromDialog(TextBox t, string filter)
        {
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = filter;
            if (d.ShowDialog(this) == DialogResult.OK) t.Text = d.FileName;
        }

        void SetFromDrop(TextBox t, IDataObject data)
        {
            if (data == null || !data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = (string[])data.GetData(DataFormats.FileDrop);
            if (files != null && files.Length > 0) t.Text = files[0];
        }

        void MoveItem(ListBox box, int dir)
        {
            int i = box.SelectedIndex;
            int j = i + dir;
            if (i < 0 || j < 0 || j >= box.Items.Count) return;
            object o = box.Items[i];
            box.Items.RemoveAt(i);
            box.Items.Insert(j, o);
            box.SelectedIndex = j;
        }

        void RemoveItem(ListBox box)
        {
            if (box.SelectedIndex >= 0) box.Items.RemoveAt(box.SelectedIndex);
        }

        void PickFolder(TextBox t)
        {
            FolderBrowserDialog d = new FolderBrowserDialog();
            if (Directory.Exists(t.Text)) d.SelectedPath = t.Text;
            if (d.ShowDialog(this) == DialogResult.OK) t.Text = d.SelectedPath;
        }

        // 另存为：输出框为空时也要给一个可用文件名，否则「保存」按钮是灰的
        void PickOutput()
        {
            string cur = txtOutput.Text.Trim();
            string dir = null;
            try { dir = Path.GetDirectoryName(cur); } catch { }
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) dir = Core.SafeOutputRoot();
            try { Directory.CreateDirectory(dir); } catch { }

            string ext = cboFormat.SelectedIndex == 1 ? ".mkv" : (cboFormat.SelectedIndex == 2 ? ".mp4" : ".webm");
            string name = "";
            try { name = Path.GetFileName(cur); } catch { }
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                name = "h3_" + CurrentModeName() + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ext;

            SaveFileDialog d = new SaveFileDialog();
            d.Title = "选择输出文件";
            d.Filter = "WebM 视频|*.webm|MKV 视频|*.mkv|MP4 视频|*.mp4|所有文件|*.*";
            d.FilterIndex = cboFormat.SelectedIndex == 1 ? 2 : (cboFormat.SelectedIndex == 2 ? 3 : 1);
            d.DefaultExt = ext.TrimStart('.');
            d.AddExtension = true;
            d.OverwritePrompt = true;
            d.FileName = name;
            d.InitialDirectory = dir;
            if (d.ShowDialog(this) != DialogResult.OK) return;

            string chosen = d.FileName;
            txtOutput.Text = chosen;
            // 扩展名要和格式一致，不然 h3 写出 webm 却叫 .mp4
            string ce = Path.GetExtension(chosen).ToLowerInvariant();
            if (ce == ".mkv") cboFormat.SelectedIndex = 1;
            else if (ce == ".mp4") cboFormat.SelectedIndex = 2;
            else if (ce == ".webm") cboFormat.SelectedIndex = 0;
            else txtOutput.Text = chosen + ext;
        }

        // LoRA 目录：<h3 exe 目录>\loras。和程序放一起，换电脑整目录拷走就能用；
        // 名字必须是纯英文——h3 走 ANSI 接口读文件，路径里有中文就报 cannot read safetensors file。
        string LoraDir()
        {
            string dir = Path.Combine(Path.GetDirectoryName(txtExe.Text.Trim()) ?? AppInfo.AppDir, "loras");
            try { Directory.CreateDirectory(dir); } catch { }
            return dir;
        }

        void AddLora()
        {
            OpenFileDialog d = new OpenFileDialog();
            d.Filter = "LoRA|*.safetensors";
            d.Multiselect = true;
            d.Title = "选择 LoRA（会替换当前选择；要叠加多个请一次多选）";
            string dir = LoraDir();
            try { if (Directory.Exists(dir)) d.InitialDirectory = dir; } catch { }
            if (d.ShowDialog(this) != DialogResult.OK) return;
            // 替换而不是追加：选什么就是什么（要挂多个就在对话框里多选）。
            // 旧版是追加，用户"换一个 LoRA"时旧的一直留着，结果变成两个 LoRA 一起挂。
            List<string> cur = new List<string>();
            foreach (string f in d.FileNames) cur.Add(LoraUsablePath(f, dir));
            txtLora.Text = string.Join(" | ", cur.ToArray());
            AutoFillStepsForLora(d.FileNames);
        }

        // 中文路径的 LoRA 复制到 loras 目录，返回能用的路径
        string LoraUsablePath(string src, string loraDir)
        {
            try
            {
                if (!Core.HasNonAscii(src)) return src;
                string copy = Path.Combine(loraDir, Path.GetFileName(src));
                long srcLen = new FileInfo(src).Length;
                if (!File.Exists(copy) || new FileInfo(copy).Length != srcLen) File.Copy(src, copy, true);
                lblStatus.Text = "LoRA 路径含中文，已复制到 " + copy;
                lblStatus.ForeColor = Color.FromArgb(20, 110, 60);
                return copy;
            }
            catch (Exception ex)
            {
                lblStatus.Text = "LoRA 复制失败：" + ex.Message + "　请手动把文件放进 loras 目录";
                lblStatus.ForeColor = Color.Firebrick;
                return src;
            }
        }

        // 按加速 LoRA 的文件名把步数填好：pika=4 forwards、8step=8、4step=4、2step=2
        void AutoFillStepsForLora(string[] files)
        {
            try
            {
                foreach (string f in files)
                {
                    string n = Path.GetFileName(f).ToLowerInvariant();
                    int steps = 0;
                    if (n.Contains("pika")) steps = 5;
                    else if (n.Contains("8step")) steps = 9;
                    else if (n.Contains("4step")) steps = 5;
                    else if (n.Contains("2step")) steps = 3;
                    if (steps <= 0) continue;
                    if ((int)numSteps.Value == steps) return;
                    numSteps.Value = steps;
                    lblStatus.Text = "已按加速 LoRA 把步数设为 " + steps + "（=" + (steps - 1) + " 次 forward，可手动改回）";
                    lblStatus.ForeColor = Color.FromArgb(20, 110, 60);
                    return;
                }
            }
            catch { }
        }

        // 旧配置里存的是中文路径时，启动前自动转存到 loras 目录
        void EnsureAsciiLora(H3Job j)
        {
            if (j.LoRas == null || j.LoRas.Count == 0) return;
            string dir = null;
            for (int i = 0; i < j.LoRas.Count; i++)
            {
                string p = j.LoRas[i];
                if (!Core.HasNonAscii(p)) continue;
                if (dir == null) dir = LoraDir();
                j.LoRas[i] = LoraUsablePath(p, dir);
            }
        }

        static List<string> ParseLora(string s)
        {
            List<string> l = new List<string>();
            if (string.IsNullOrEmpty(s)) return l;
            foreach (string p in s.Split('|'))
            {
                string t = p.Trim();
                if (t.Length > 0) l.Add(t);
            }
            return l;
        }

        // ---------------- 任务 ----------------
        // 多显卡机器：0 通常是独显，1 往往是核显；核显跑 h3 会崩
        void RefreshDeviceHint()
        {
            if (numDevice == null || lblStatus == null) return;
            int d = (int)numDevice.Value;
            if (d <= 0) return;
            lblStatus.Text = "显卡序号 " + d + "：0 号通常是独显；核显（AMD/Intel）跑 h3 容易崩，建议改 0";
            lblStatus.ForeColor = Color.FromArgb(120, 80, 20);
        }

        // 参考图里 ComfyUI 写的 tEXt 元数据会让 h3 直接崩（0xC0000409）：
        // 复制一份去掉元数据的 PNG 给 h3 用，原文件不动
        string SanitizeOneImage(string path, List<string> notes)
        {
            string note;
            string dst = Core.SanitizeImage(path, Path.Combine(AppInfo.DataDir, "refs"), out note);
            if (note != null) notes.Add(note);
            return dst;
        }

        void SanitizeInputImages(H3Job j, List<string> notes)
        {
            for (int i = 0; i < j.Images.Count; i++)
            {
                string s = SanitizeOneImage(j.Images[i], notes);
                if (s != null) j.Images[i] = s;
            }
            if (!string.IsNullOrEmpty(j.LastImage))
            {
                string s = SanitizeOneImage(j.LastImage, notes);
                if (s != null) j.LastImage = s;
            }
        }

        // 把这次任务里会进命令行的路径换成 GBK 往返安全的形态（必要时 8.3 短名或复制一份）。
        // 返回 null 表示都处理好了；否则返回要弹给用户的原因
        string MakeArgsEncodable(H3Job j, string exePath, List<string> notes, out string exeSafe)
        {
            string note;
            exeSafe = Core.ShortenIfUnsafe(exePath, out note);
            if (exeSafe == null)
                return "h3 程序路径含中文，而且这个盘没有 8.3 短名，命令行里会被破坏：\r\n" + exePath
                     + "\r\n\r\n请把 h3-ncnn-vulkan.exe 放到纯英文目录再试。";
            if (note != null) notes.Add(note);

            if (!string.IsNullOrEmpty(j.ModelDir))
            {
                string m = Core.ShortenIfUnsafe(j.ModelDir, out note);
                if (m == null)
                    return "模型目录含中文，而且这个盘没有 8.3 短名，命令行里会被破坏：\r\n" + j.ModelDir
                         + "\r\n\r\n请把模型目录改到纯英文目录（或给这个盘启用 8.3 短名）再试。";
                if (note != null) notes.Add(note);
                j.ModelDir = m;
            }

            for (int i = 0; i < j.Images.Count; i++)
            {
                string s = Core.MakePathSafe(j.Images[i], out note);
                if (s == null) return InputPathError("图片", j.Images[i]);
                if (note != null) notes.Add(note);
                j.Images[i] = s;
            }
            if (!string.IsNullOrEmpty(j.LastImage))
            {
                string s = Core.MakePathSafe(j.LastImage, out note);
                if (s == null) return InputPathError("末尾帧", j.LastImage);
                if (note != null) notes.Add(note);
                j.LastImage = s;
            }
            if (!string.IsNullOrEmpty(j.RefVideo))
            {
                string s = Core.MakePathSafe(j.RefVideo, out note);
                if (s == null) return InputPathError("参考视频", j.RefVideo);
                if (note != null) notes.Add(note);
                j.RefVideo = s;
            }
            if (!string.IsNullOrEmpty(j.RefAudio))
            {
                string s = Core.MakePathSafe(j.RefAudio, out note);
                if (s == null) return InputPathError("参考音频", j.RefAudio);
                if (note != null) notes.Add(note);
                j.RefAudio = s;
            }
            for (int i = 0; i < j.LoRas.Count; i++)
            {
                string s = Core.MakePathSafe(j.LoRas[i], out note);
                if (s == null) return InputPathError("LoRA", j.LoRas[i]);
                if (note != null) notes.Add(note);
                j.LoRas[i] = s;
            }

            // 成片：h3 只能写到编码安全的路径，不安全就先写临时文件，跑完再搬
            string outPath = string.IsNullOrEmpty(j.EncodePath) ? j.Output : j.EncodePath;
            if (!string.IsNullOrEmpty(outPath) && !Core.IsGbkSafe(outPath))
            {
                string ext = ".webm";
                if (!j.Mp4)
                {
                    try { ext = Path.GetExtension(j.Output); } catch { }
                    if (string.IsNullOrEmpty(ext)) ext = ".webm";
                }
                string tmp = null;
                try { tmp = Core.SafeTempFile(Path.GetDirectoryName(j.Output), ext); } catch { }
                if (tmp == null)
                    return "输出路径含中文，而且找不到编码安全的临时目录，命令行里会被破坏：\r\n" + j.Output
                         + "\r\n\r\n请把输出目录改成纯英文，或先输出到默认目录再手动改名。";
                j.EncodePath = tmp;
                j.RelocateOutput = !j.Mp4;
                notes.Add("输出路径在 GBK 命令行里会被破坏：h3 先写到 " + tmp + "，跑完再搬到 " + j.Output);
            }
            return null;
        }

        static string InputPathError(string what, string path)
        {
            return what + "路径含中文，而且这个盘没有 8.3 短名、复制一份也没成功，命令行里会被破坏：\r\n" + path
                 + "\r\n\r\n请把这个文件改到纯英文目录（或给这个盘启用 8.3 短名）再试。";
        }

        // 视频短边只在填了参考视频时生效，没填就置灰
        void UpdateRefVidEdgeState()
        {
            bool has = txtRefVideo != null && txtRefVideo.Text.Trim().Length > 0;
            if (numRefVidShort != null) numRefVidShort.Enabled = has;
            if (lblRefVidEdge != null) lblRefVidEdge.ForeColor = has ? SystemColors.ControlText : Color.Gray;
        }

        static string FirstOf(ListBox box)
        {
            if (box == null || box.Items.Count == 0) return null;
            return Convert.ToString(box.Items[0]);
        }

        void StatusWarn(string msg)
        {
            if (lblStatus == null) return;
            lblStatus.Text = msg;
            lblStatus.ForeColor = Color.FromArgb(120, 80, 20);
        }

        // 按图的比例算输出分辨率：保持总像素量，宽高各自对齐 32
        void ApplyAspectFromFirstImage(string img, bool warn)
        {
            if (string.IsNullOrEmpty(img) || !File.Exists(img))
            {
                if (warn) StatusWarn("按首图比例：这一页还没有图，先加一张");
                return;
            }
            try
            {
                using (Image im = Image.FromFile(img))
                {
                    double ratio = (double)im.Width / im.Height;
                    double area = (double)numW.Value * (double)numH.Value;
                    double h2 = Math.Sqrt(area / ratio);
                    double w2 = h2 * ratio;
                    int nw = Core.Snap32((int)Math.Round(w2));
                    int nh = Core.Snap32((int)Math.Round(h2));
                    nw = (int)Math.Min((double)numW.Maximum, Math.Max((double)numW.Minimum, nw));
                    nh = (int)Math.Min((double)numH.Maximum, Math.Max((double)numH.Minimum, nh));
                    numW.Value = nw;
                    numH.Value = nh;
                    StatusWarn("按首张图 " + im.Width + "×" + im.Height + " 调整画面：" + nw + "×" + nh + "（面积不变，边对齐 32）");
                }
            }
            catch (Exception ex)
            {
                if (warn) StatusWarn("按比例失败：" + ex.Message);
            }
        }

        void HintAspectOverride()
        {
            bool on = (tabs.SelectedTab == tabFL && chkAspectFL.Checked) || (tabs.SelectedTab == tabRef && chkAspectRef.Checked);
            if (on) StatusWarn("已勾选「按首图比例」：宽高只决定总像素量，比例跟图走；点开始生成会按图重算（想手动定比例请取消勾选）");
        }

        // h3 官方基准档：832×480 / 5.17 秒(124 帧) / 50 步（模型自带 50 步调制 bank）
        void ApplyRecommendedPreset()
        {
            numW.Value = 832;
            numH.Value = 480;
            numSeconds.Value = 5.17m;
            numSteps.Value = 50;
            cboRough.SelectedIndex = 0;
            numKv.Value = 6144;
            numVram.Value = 12288;
            if (tabs.SelectedTab == tabFL && chkAspectFL.Checked) ApplyAspectFromFirstImage(FirstOf(lstKeys), false);
            else if (tabs.SelectedTab == tabRef && chkAspectRef.Checked) ApplyAspectFromFirstImage(FirstOf(lstRefs), false);
            StatusWarn("已套用推荐参数：832×480 / 5.17 秒 / 50 步 / rough 0 / 显存 12288（h3 官方基准档）");
        }

        // 把宽高对齐到 32 的倍数，变了就在状态栏说一声
        void SnapResolution()
        {
            if (numW == null || numH == null) return;
            int w = (int)numW.Value, h = (int)numH.Value;
            int sw = Core.Snap32(w), sh = Core.Snap32(h);
            bool changed = false;
            if (sw != w)
            {
                numW.Value = Math.Min(numW.Maximum, Math.Max(numW.Minimum, (decimal)sw));
                changed = true;
            }
            if (sh != h)
            {
                numH.Value = Math.Min(numH.Maximum, Math.Max(numH.Minimum, (decimal)sh));
                changed = true;
            }
            if (changed && lblStatus != null)
            {
                lblStatus.Text = "分辨率已按 32 对齐：" + w + "×" + h + " → " + (int)numW.Value + "×" + (int)numH.Value;
                lblStatus.ForeColor = Color.FromArgb(120, 80, 20);
            }
        }

        string CurrentModeName()
        {
            return tabs.SelectedTab == tabT2 ? "t2va" : (tabs.SelectedTab == tabFL ? "fl2va" : "ref2va");
        }

        H3Job BuildJob(bool estimate)
        {
            H3Job j = new H3Job();
            j.Mode = CurrentModeName();
            j.Prompt = CurrentPrompt().Trim();
            j.Output = txtOutput.Text.Trim();
            j.Width = (int)numW.Value;
            j.Height = (int)numH.Value;
            j.Frames = Core.SecondsToFrames((double)numSeconds.Value);
            j.Steps = (int)numSteps.Value;
            j.Seed = (int)numSeed.Value;
            j.Device = (int)numDevice.Value;
            j.ModelDir = txtModelDir.Text.Trim();
            j.RoughMode = cboRough.SelectedIndex;
            j.KvCacheMiB = (int)numKv.Value;
            j.RamBudget = (int)numRam.Value;
            j.VramBudget = (int)numVram.Value;
            j.Bake = cboBake.SelectedIndex <= 0 ? "" : (string)cboBake.SelectedItem;
            j.Estimate = estimate;
            j.Format = cboFormat.SelectedIndex == 1 ? "mkv" : (cboFormat.SelectedIndex == 2 ? "mp4" : "webm");
            j.Mp4 = cboFormat.SelectedIndex == 2;
            j.Extra = txtExtra.Text.Trim();

            foreach (object o in lstKeys.Items) j.Images.Add(Convert.ToString(o));
            j.LastImage = txtLastImage.Text.Trim();
            foreach (int f in Core.ParseSecondsList(txtSegFrames.Text)) j.SegFrames.Add(f);            foreach (string line in txtSegPrompts.Lines)
            {
                if (line.Trim().Length == 0) j.SegPrompts.Add(null);
                else j.SegPrompts.Add(line.Trim());
            }
            while (j.SegPrompts.Count > 0 && j.SegPrompts[j.SegPrompts.Count - 1] == null && j.SegPrompts.Count > j.SegCount) j.SegPrompts.RemoveAt(j.SegPrompts.Count - 1);

            foreach (object o in lstRefs.Items) j.Images.Add(Convert.ToString(o));
            j.RefVideo = txtRefVideo.Text.Trim();
            j.RefAudio = txtRefAudio.Text.Trim();
            j.RefShortEdge = (int)numRefShort.Value;
            j.RefVideoShortEdge = (int)numRefVidShort.Value;

            j.LoRas = ParseLora(txtLora.Text);
            for (int i = 0; i < j.LoRas.Count; i++) j.LoRaScales.Add(1.0);
            return j;
        }

        // 自动跑模式下任何前置失败都写日志并退出，绝不弹框挂住
        bool AutoFail(string msg)
        {
            if (!Program.AutoMode) return false;
            try
            {
                Append("=== " + msg);
                string body = "rc=2 " + msg + "\r\n----- log -----\r\n" + runLogBuf.ToString();
                if (!string.IsNullOrEmpty(Program.AutoLogPath)) File.WriteAllText(Program.AutoLogPath, body, new UTF8Encoding(false));
            }
            catch { }
            Program.AutoExitCode = 2;
            BeginInvoke(new Action(delegate { Close(); }));
            return true;
        }

        void StartJob(bool estimate)
        {
            if (proc != null && !proc.HasExited)
            {
                if (AutoFail("正在生成，先等它结束或点取消。")) return;
                MessageBox.Show(this, "正在生成，先等它结束或点取消。", "提示");
                return;
            }
            if (!File.Exists(txtExe.Text.Trim()))
            {
                if (AutoFail("找不到 h3-ncnn-vulkan.exe，请先在右上角选择程序。")) return;
                MessageBox.Show(this, "找不到 h3-ncnn-vulkan.exe，请先在右上角选择程序。", "提示");
                return;
            }
            if (Core.CountH3Processes(txtExe.Text.Trim()) > 0)
            {
                if (AutoFail("检测到 h3-ncnn-vulkan 正在别处运行，等它结束再开始。")) return;
                lblStatus.Text = "检测到 h3-ncnn-vulkan 正在别处运行，等它结束再开始（避免两个进程抢显存）。";
                lblStatus.ForeColor = Color.Firebrick;
                return;
            }

            // 内存红线：可用物理内存不到 2 GB 就不许开跑（h3 一跑就是几十 GB 的分页量，容易把整机拖死）
            long availRam = Core.AvailPhysMB();
            if (availRam >= 0 && availRam < Core.MinFreeRamMB)
            {
                string msg = "可用内存只剩 " + availRam + " MB，低于 2 GB 红线。\r\n\r\n先关掉一些程序再开始，避免整机卡死。";
                if (AutoFail(msg)) return;
                MessageBox.Show(this, msg, "内存不足", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // 环境自证：不同启动方式（双击 / 计划任务 / 服务）继承的 TEMP、用户目录可能不同
            string envLine = "";
            try
            {
                envLine = "=== 环境：CWD=" + Directory.GetCurrentDirectory() +
                       "  USER=" + Environment.UserName +
                       "  TEMP=" + (Environment.GetEnvironmentVariable("TEMP") ?? "") +
                       "  USERPROFILE=" + (Environment.GetEnvironmentVariable("USERPROFILE") ?? "") +
                       "  LOCALAPPDATA=" + (Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "");
            }
            catch { }

            // 勾了「按首图比例」就先按第一张图算画面尺寸（FL2VA 用关键帧、Ref2VA 用参考图）
            if (tabs.SelectedTab == tabFL && chkAspectFL.Checked)
                ApplyAspectFromFirstImage(FirstOf(lstKeys), true);
            else if (tabs.SelectedTab == tabRef && chkAspectRef.Checked)
                ApplyAspectFromFirstImage(FirstOf(lstRefs), true);

            SnapResolution();
            // 显存预算不能超过当前空闲：h3 按预算去分配，超了会直接 abort（0xC0000409，3~4 秒就退）
            List<string> preNotes = new List<string>();
            try
            {
                int vt, vf;
                if (QueryVram(out vt, out vf) && vf > 0)
                {
                    int want = (int)numVram.Value;
                    int limit = Math.Max(1024, vf - 512);
                    if (want > limit)
                    {
                        numVram.Value = Math.Min((int)numVram.Maximum, limit);
                        preNotes.Add("显存预算 " + want + " → " + limit + " MiB（当前空闲 " + vf + " MiB，自动留 512 MiB 余量）");
                    }
                }
            }
            catch { }
            H3Job j = BuildJob(estimate);
            EnsureAsciiLora(j);
            // RAM 预算填 0 = 自动：按当前可用内存留 4 GB 给系统，剩下的才给 h3（它会按这个数走磁盘分页）。
            // 直接把 0 交给 h3 会让它把可用内存吃干净，系统只剩 1~2 GB。
            if (j.RamBudget <= 0)
            {
                long availMb = Core.AvailPhysMB();
                int autoRam = (int)Math.Max(4096, Math.Min(262144, availMb - 4096));
                j.RamBudget = autoRam;
                preNotes.Add("RAM 预算：自动 → " + autoRam + " MiB（当前可用 " + availMb + " MB，预留 4096 MB 给系统，余下的走磁盘分页）");
            }
            SetDefaultOutput(j);
            // 输出扩展名必须和当前格式一致，否则会出“webm 里装 mp4”或名字对不上的问题
            string wantExt = j.Mp4 ? ".mp4" : "." + j.Format;
            string haveExt = "";
            try { haveExt = Path.GetExtension(j.Output).ToLowerInvariant(); } catch { }
            if (haveExt.Length == 0 || haveExt == ".webm" || haveExt == ".mkv" || haveExt == ".mp4")
            {
                if (haveExt != wantExt) j.Output = Path.ChangeExtension(j.Output, wantExt);
            }
            string err = Core.Validate(j);
            if (err != null && !estimate)
            {
                if (AutoFail("参数有问题：" + err)) return;
                MessageBox.Show(this, err, "参数有问题", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (err != null && estimate && string.IsNullOrEmpty(j.Prompt))
            {
                j.Prompt = "estimate";
            }

            // MP4：h3 本身只会 .webm/.mkv，先写 webm，跑完用 ffmpeg 转 H.264/AAC
            if (j.Mp4 && !estimate)
            {
                if (Core.FindFfmpeg() == null)
                {
                    if (AutoFail("输出选了 MP4，但没找到 ffmpeg.exe。")) return;
                    MessageBox.Show(this, "输出选了 MP4，但没找到 ffmpeg.exe。\r\n\r\n把 ffmpeg 放进 PATH（或程序目录）再试，或者把输出格式改回 .webm / .mkv。", "缺少 ffmpeg", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                string odir = Path.GetDirectoryName(j.Output) ?? Core.SafeOutputRoot();
                directoryEnsure(odir);
                j.EncodePath = Path.Combine(odir, Path.GetFileNameWithoutExtension(j.Output) + ".encode.webm");
            }

            // 参考图/关键帧：PNG 里带大量 ComfyUI 元数据会让 h3 崩，先换成干净副本
            List<string> refNotes = new List<string>();
            refNotes.AddRange(preNotes);
            SanitizeInputImages(j, refNotes);

            // 命令行编码：GBK 系统上中文参数不处理就会变成乱码，后端开参考图失败后直接 abort（0xC0000409）
            string exeSafe;
            string encErr = MakeArgsEncodable(j, txtExe.Text.Trim(), refNotes, out exeSafe);
            if (encErr != null)
            {
                if (AutoFail(encErr)) return;
                MessageBox.Show(this, encErr, "参数编码有问题", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            txtOutput.Text = j.Output;
            int pads;
            string line = Core.BuildArgumentLine(j, true, out pads);
            if (pads > 0)
                refNotes.Add("提示词里有中文：为避免命令行编码被破坏，已在 " + pads + " 处补了全角空格（后端看到的提示词会多几个空格）");
            if (!Core.IsGbkSafeBytes(Encoding.UTF8.GetBytes(Core.Quote(exeSafe) + " " + line)))
            {
                string msg = "拼出来的命令行在 GBK 系统上会被破坏（编码自检没过），已取消启动。\r\n\r\n"
                    + "多半是「额外参数」里手写了中文，请改成英文，或把相关路径改到纯英文目录。";
                if (AutoFail(msg)) return;
                MessageBox.Show(this, msg, "参数编码有问题", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            BeginRunLog();
            if (envLine.Length > 0) Append(envLine);
            if (j.Mp4) Append("=== 输出：MP4（h3 先生成 webm，完成后 ffmpeg 转码）");
            foreach (string n in refNotes) Append("=== " + n);
            // 提示词里的换行在拼命令行前已经折成单行（h3 的 -p 只认一段文本），这里告诉用户一声
            if (j.Prompt != null && j.Prompt.IndexOfAny(new char[] { '\r', '\n' }) >= 0)
                Append("=== 提示词里有换行，已合并成一段（h3 的 -p 只认一段文本）");
            Append(" ");
            Append("=== " + (estimate ? "预估显存（不跑推理）" : "开始生成") + "　" + j.ModeLabel);
            Append("=== " + txtExe.Text.Trim() + " " + line);

            startedAt = DateTime.Now;
            lastTail = "";
            lastPercent = -1;
            bar.Value = 0;
            cancelFlag = false;
            lowMemTicks = 0;
            lowMemWarned = false;
            if (tickTimer != null) tickTimer.Start();
            SetBusy(true, estimate);
            lblStatus.Text = estimate ? "正在计算显存规划…" : "正在启动…";
            lblStatus.ForeColor = Color.FromArgb(20, 90, 160);

            string args = line;
            string workDir = Path.GetDirectoryName(exeSafe);
            Append("=== 子进程工作目录：" + workDir + "　H3_WEIGHT_TMPDIR=" + (txtTmp == null || txtTmp.Text.Trim().Length == 0 ? "(自动)" : txtTmp.Text.Trim()));
            runLogPath = Path.Combine(AppInfo.DataDir, "run-" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log");
            runLogOffset = 0;
            runLogBuf.Length = 0;
            // 启动方式：默认直接拉起 h3（CreateProcessA + UTF-8 字节命令行），stdout/stderr 落进 run 日志。
            // 设 H3_USE_CMD=1 可以退回旧的 cmd 批处理方式（排障用；那条路中文参数会乱码）。
            bool useCmd = Environment.GetEnvironmentVariable("H3_USE_CMD") == "1";
            if (useCmd && !Core.IsGbkSafeBytes(Encoding.UTF8.GetBytes(args)))
                Append("=== H3_USE_CMD=1 走的是旧启动方式：命令行里有中文，后端会拿到乱码并崩溃；请去掉这个环境变量");
            // 显式指定权重分页目录：不同启动方式（服务/计划任务/受限令牌）下默认临时目录可能不可写，
            // h3 会报 create weight file failed / cannot create temporary modulation bank
            string tmpRoot = txtTmp == null ? "" : txtTmp.Text.Trim();
            if (tmpRoot.Length == 0)
            {
                // 默认放在模型根目录旁边（磁盘大）：E:\h3-ncnn-vulkan\tmp
                try
                {
                    string md = txtModelDir.Text.Trim().TrimEnd('\\');
                    string up1 = Path.GetDirectoryName(md);
                    string up2 = up1 == null ? null : Path.GetDirectoryName(up1);
                    if (!string.IsNullOrEmpty(up2) && Directory.Exists(up2)) tmpRoot = Path.Combine(up2, "tmp");
                }
                catch { }
                if (string.IsNullOrEmpty(tmpRoot)) tmpRoot = Path.Combine(AppInfo.AppDir, "tmp");
            }
            try { Directory.CreateDirectory(tmpRoot); } catch { }

            // 启动前的现场快照（排障用）：h3 在 GUI 下崩、在脚本里不崩时，靠它对比环境差异
            try
            {
                StringBuilder dbg = new StringBuilder();
                dbg.AppendLine("file=" + exeSafe);
                dbg.AppendLine("args_len=" + args.Length);
                dbg.AppendLine("args=" + args);
                dbg.AppendLine("cwd=" + workDir);
                dbg.AppendLine("useCmd=" + useCmd);
                dbg.AppendLine("PATH=" + (Environment.GetEnvironmentVariable("PATH") ?? ""));
                dbg.AppendLine("TEMP=" + tmpRoot);
                dbg.AppendLine("H3_WEIGHT_TMPDIR=" + tmpRoot);
                dbg.AppendLine("ram_avail_mb=" + Core.AvailPhysMB());
                int _vt = 0, _vf = 0;
                dbg.AppendLine("vram_free=" + (QueryVram(out _vt, out _vf) ? _vf.ToString() : "?"));
                File.WriteAllText(Path.Combine(AppInfo.DataDir, "launch-debug.txt"), dbg.ToString(), new UTF8Encoding(false));
            }
            catch { }

            string launchErr = null;
            if (useCmd)
            {
                // 旧退路：整条命令写进 .cmd 让 cmd.exe 从文件执行，日志由批处理自己重定向
                string batPath = Path.ChangeExtension(runLogPath, ".cmd");
                try
                {
                    StringBuilder b = new StringBuilder();
                    b.Append("@echo off\r\n");
                    b.Append("\"").Append(exeSafe).Append("\" ").Append(args)
                     .Append(" 1>").Append(Core.Quote(runLogPath)).Append(" 2>&1\r\n");
                    File.WriteAllText(batPath, b.ToString(), Encoding.Default);
                    string pT = Environment.GetEnvironmentVariable("TEMP");
                    string pT2 = Environment.GetEnvironmentVariable("TMP");
                    string pW = Environment.GetEnvironmentVariable("H3_WEIGHT_TMPDIR");
                    Environment.SetEnvironmentVariable("TEMP", tmpRoot);
                    Environment.SetEnvironmentVariable("TMP", tmpRoot);
                    Environment.SetEnvironmentVariable("H3_WEIGHT_TMPDIR", tmpRoot);
                    try { proc = H3Launcher.StartCmd(batPath, workDir, out launchErr); }
                    finally
                    {
                        Environment.SetEnvironmentVariable("TEMP", pT);
                        Environment.SetEnvironmentVariable("TMP", pT2);
                        Environment.SetEnvironmentVariable("H3_WEIGHT_TMPDIR", pW);
                    }
                }
                catch (Exception ex) { launchErr = "写不了批处理 " + batPath + "：" + ex.Message; }
            }
            else
            {
                // 直接拉起：先把权重分页目录设进本进程环境（子进程继承），启动完再还原
                string pT = Environment.GetEnvironmentVariable("TEMP");
                string pT2 = Environment.GetEnvironmentVariable("TMP");
                string pW = Environment.GetEnvironmentVariable("H3_WEIGHT_TMPDIR");
                try
                {
                    Environment.SetEnvironmentVariable("TEMP", tmpRoot);
                    Environment.SetEnvironmentVariable("TMP", tmpRoot);
                    Environment.SetEnvironmentVariable("H3_WEIGHT_TMPDIR", tmpRoot);
                    proc = H3Launcher.Start(exeSafe, args, workDir, runLogPath, out launchErr);
                }
                finally
                {
                    Environment.SetEnvironmentVariable("TEMP", pT);
                    Environment.SetEnvironmentVariable("TMP", pT2);
                    Environment.SetEnvironmentVariable("H3_WEIGHT_TMPDIR", pW);
                }
            }
            if (proc == null)
            {
                Append("=== 启动失败：" + launchErr);
                SetBusy(false, estimate);
                lblStatus.Text = "启动失败：" + launchErr;
                lblStatus.ForeColor = Color.Firebrick;
                return;
            }
            procPid = proc.Id;
            StartTail();

            Thread t = new Thread(delegate()
            {
                string tail = "";
                try
                {
                    StringBuilder sb = new StringBuilder();
                    while (!proc.HasExited)
                    {
                        if (cancelFlag && procPid > 0) { Core.KillTree(procPid); break; }
                        Thread.Sleep(200);
                    }
                    try { proc.WaitForExit(); } catch { }
                    sb.Append(lastTail);
                    tail = sb.ToString();
                }
                catch { }
                int rc = -1;
                try { rc = proc.ExitCode; } catch { }
                if (rc == 0 && j.Mp4 && !estimate) rc = TranscodeMp4(j);
                else if (rc == 0 && j.RelocateOutput && !estimate) RelocateOutput(j);
                FinishJob(rc, estimate, j);
            });
            t.IsBackground = true;
            t.Start();
        }

        void SetDefaultOutput(H3Job j)
        {
            // 已有输出路径：如果它是我们自己生成的默认名（h3_<模式>_HHmmss.ext），
            // 每次开始都换成新时间戳 + 新目录，避免把上一次的成品覆盖掉；
            // 用户手动改过的名字保持不动。最后再兜一层：文件已存在就自动加 _2、_3。
            if (!string.IsNullOrEmpty(j.Output) && !IsAutoOutputName(j.Output))
            {
                j.Output = AvoidOverwrite(j.Output);
                return;
            }
            string dir = Path.Combine(Core.SafeOutputRoot(), DateTime.Now.ToString("yyyyMMdd_HHmm"));
            string ext = j.Mp4 ? ".mp4" : "." + j.Format;
            directoryEnsure(dir);
            j.Output = AvoidOverwrite(Path.Combine(dir, "h3_" + j.Mode + "_" + DateTime.Now.ToString("HHmmss") + ext));
        }

        // 形状像 "h3_ref2va_141450" 的就是自动生成的默认名
        internal static bool IsAutoOutputName(string path)
        {
            try
            {
                string n = Path.GetFileNameWithoutExtension(path);
                return Regex.IsMatch(n, @"^h3_(t2va|fl2va|ref2va)_\d{6}$");
            }
            catch { return false; }
        }

        // 目标文件已存在时自动加 _2、_3…，宁可多个文件也不覆盖
        internal static string AvoidOverwrite(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return path;
                string dir = Path.GetDirectoryName(path);
                string name = Path.GetFileNameWithoutExtension(path);
                string ext = Path.GetExtension(path);
                for (int i = 2; i < 1000; i++)
                {
                    string cand = Path.Combine(dir, name + "_" + i + ext);
                    if (!File.Exists(cand)) return cand;
                }
            }
            catch { }
            return path;
        }

        static void directoryEnsure(string d)
        {
            try { Directory.CreateDirectory(d); } catch { }
        }

        void StartTail()
        {
            if (tailTimer != null) { tailTimer.Stop(); tailTimer.Dispose(); }
            tailTimer = new System.Windows.Forms.Timer();
            tailTimer.Interval = 300;
            tailTimer.Tick += delegate { DrainTail(); };
            tailTimer.Start();
        }

        // 从 run-*.log 增量读取，按行喂给 OnLine；\r 原地刷新也能拆
        void DrainTail()
        {
            if (string.IsNullOrEmpty(runLogPath)) return;
            try
            {
                if (!File.Exists(runLogPath)) return;
                using (FileStream fs = new FileStream(runLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length <= runLogOffset) return;
                    fs.Seek(runLogOffset, SeekOrigin.Begin);
                    byte[] buf = new byte[Math.Min(1 << 20, fs.Length - runLogOffset)];
                    int n = fs.Read(buf, 0, buf.Length);
                    runLogOffset += n;
                    runLogBuf.Append(Encoding.UTF8.GetString(buf, 0, n));
                }
                string all = runLogBuf.ToString();
                int cut = Math.Max(all.LastIndexOf('\n'), all.LastIndexOf('\r'));
                if (cut < 0) return;
                string ready = all.Substring(0, cut + 1);
                runLogBuf.Remove(0, cut + 1);
                foreach (string raw in ready.Split(new char[] { '\n', '\r' }))
                {
                    string line = raw.TrimEnd();
                    if (line.Length > 0) OnLine(line);
                }
            }
            catch { }
        }

        void OnLine(string line)
        {
            if (line == null || IsDisposed) return;
            try
            {
                if (InvokeRequired) { BeginInvoke(new Action<string>(OnLine), line); return; }
            }
            catch { return; }
            // CLI 可能用 \r 原地刷新进度：按 \r 拆开逐段处理
            if (line.IndexOf('\r') >= 0)
            {
                string[] parts = line.Split('\r');
                foreach (string p in parts) if (p.Trim().Length > 0) OnLine(p);
                return;
            }
            if (line.Trim().Length == 0) return;
            Append(line);
            lastTail = (lastTail + line + "\n");
            if (lastTail.Length > 8000) lastTail = lastTail.Substring(lastTail.Length - 8000);
            int pct;
            string label;
            if (Core.TryParseProgress(line, out pct, out label))
            {
                if (pct >= 0 && pct <= 100) bar.Value = pct;
                lastPercent = pct;
                lblStatus.Text = "生成中 " + pct + "%　" + Shorten(label, 90);
            }
            else if (line.IndexOf("loading", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                lblStatus.Text = "加载模型权重…（首次跑要几十秒到几分钟）　" + Shorten(line, 70);
            }
            else if (line.IndexOf("conditioning", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                lblStatus.Text = "文本编码阶段完成　" + Shorten(line, 60);
            }
            else if (line.IndexOf("modulation bank", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                lblStatus.Text = "调制缓存就绪　" + Shorten(line, 60);
            }
            else if (line.IndexOf("DiT load", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                lblStatus.Text = "DiT 加载完成，开始采样　" + Shorten(line, 60);
            }
            else if (line.IndexOf("VAE and media output", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                lblStatus.Text = "封装视频中…　" + Shorten(line, 60);
            }
        }

        void Append(string s)
        {
            try
            {
                runLogBuf.Append(s).Append("\r\n");
                if (runLogBuf.Length > 40000) runLogBuf.Remove(0, runLogBuf.Length - 30000);
                if (showingAd) return;   // 空闲时日志框是品牌名片，不往里写
                txtLog.AppendText(s + "\r\n");
                if (txtLog.TextLength > 80000)
                {
                    string t = txtLog.Text;
                    int cut = t.IndexOf('\n', Math.Max(0, t.Length - 40000));
                    if (cut > 0) txtLog.Text = t.Substring(cut + 1);
                }
            }
            catch { }
        }

        // 日志里是否出现过某段关键字（用来判断 h3 崩溃发生在哪个阶段）
        static bool LogHasPhrase(string path, string phrase)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
                return File.ReadAllText(path).IndexOf(phrase, StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }

        // 开始生成：清空名片，切到实时日志
        void BeginRunLog()
        {
            showingAd = false;
            runLogBuf.Length = 0;
            try
            {
                if (picQr1 != null) picQr1.Visible = false;
                if (picQr2 != null) picQr2.Visible = false;
                txtLog.Clear();
                txtLog.SelectAll();
                txtLog.SelectionFont = logFont;
                txtLog.SelectionColor = Color.FromArgb(32, 32, 32);
                txtLog.SelectionBackColor = Color.White;
                txtLog.SelectionLength = 0;
            }
            catch { }
        }

        static string Shorten(string s, int n)
        {
            if (s == null) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length <= n ? s : s.Substring(0, n) + "…";
        }

        // 后台线程里安全刷界面
        void UiPost(Action a)
        {
            try
            {
                if (InvokeRequired) BeginInvoke(a);
                else a();
            }
            catch { }
        }

        // 输出路径在命令行里编码不安全时，h3 写的是临时文件：跑完搬到用户指定的位置
        void RelocateOutput(H3Job j)
        {
            try
            {
                if (string.IsNullOrEmpty(j.EncodePath) || !File.Exists(j.EncodePath)) return;
                string dir = Path.GetDirectoryName(j.Output);
                if (!string.IsNullOrEmpty(dir)) directoryEnsure(dir);
                if (File.Exists(j.Output)) File.Delete(j.Output);
                try { File.Move(j.EncodePath, j.Output); }
                catch { File.Copy(j.EncodePath, j.Output, true); File.Delete(j.EncodePath); }
                UiPost(delegate { Append("=== 成片已搬到：" + j.Output); });
            }
            catch (Exception ex)
            {
                UiPost(delegate { Append("=== 搬到 " + j.Output + " 失败：" + ex.Message + "（成片仍在 " + j.EncodePath + "）"); });
                j.Output = j.EncodePath;
            }
        }

        // h3 只会 .webm/.mkv；MP4 = 跑完用 ffmpeg 转 H.264/AAC。返回 0 表示整条任务可以算成功
        int TranscodeMp4(H3Job j)
        {
            string ff = Core.FindFfmpeg();
            if (ff == null)
            {
                UiPost(delegate { Append("=== 找不到 ffmpeg，保留 webm：" + j.EncodePath); });
                j.Output = j.EncodePath;
                return 0;
            }
            string logPath = Path.Combine(AppInfo.DataDir, "ffmpeg-" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log");
            UiPost(delegate
            {
                lblStatus.Text = "转码 MP4 中…（h3 推理已完成）";
                lblStatus.ForeColor = Color.DarkOrange;
                Append("=== 转码 MP4：" + Path.GetFileName(j.Output));
            });

            string cmd = "/c " + Core.Quote(ff) +
                " -y -hide_banner -i " + Core.Quote(j.EncodePath) +
                " -c:v libx264 -preset medium -crf 18 -pix_fmt yuv420p -c:a aac -b:a 192k -movflags +faststart " +
                Core.Quote(j.Output) + " 1>" + Core.Quote(logPath) + " 2>&1";
            int rc = -1;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", cmd);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WorkingDirectory = Path.GetDirectoryName(j.Output) ?? AppInfo.AppDir;
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit();
                    rc = p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                UiPost(delegate { Append("=== 转码启动失败：" + ex.Message); });
            }

            if (rc == 0 && File.Exists(j.Output))
            {
                try { File.Delete(j.EncodePath); } catch { }
                string size = "";
                try { size = (new FileInfo(j.Output).Length / 1024.0 / 1024.0).ToString("0.00") + " MB"; } catch { }
                UiPost(delegate { Append("=== MP4 转码完成：" + j.Output + "　" + size); });
                return 0;
            }

            string tail = "";
            try
            {
                string[] all = File.ReadAllLines(logPath);
                StringBuilder sb = new StringBuilder();
                for (int i = Math.Max(0, all.Length - 12); i < all.Length; i++) sb.AppendLine(all[i]);
                tail = sb.ToString();
            }
            catch { }
            UiPost(delegate
            {
                Append("=== MP4 转码失败，已保留 webm：" + j.EncodePath);
                if (tail.Length > 0) Append(tail.TrimEnd());
            });
            j.Output = j.EncodePath;   // 至少给用户一条能播放的 webm
            return 0;
        }

        void FinishJob(int rc, bool estimate, H3Job j)
        {
            if (IsDisposed) return;
            try
            {
                if (InvokeRequired) { BeginInvoke(new Action<int, bool, H3Job>(FinishJob), rc, estimate, j); return; }
            }
            catch { return; }

            double secs = (DateTime.Now - startedAt).TotalSeconds;
            try { if (tailTimer != null) tailTimer.Stop(); DrainTail(); } catch { }
            SetBusy(false, estimate);
            if (tickTimer != null) tickTimer.Stop();
            bool canceled = cancelFlag;
            if (proc != null) { try { proc.Close(); } catch { } }
            proc = null; procPid = -1; cancelFlag = false;

            string result;
            if (estimate)
            {
                result = rc == 0 ? "显存规划已输出到日志（未跑推理）" : "预估失败（退出码 " + rc + "）";
                lblStatus.Text = result;
                lblStatus.ForeColor = rc == 0 ? Color.FromArgb(20, 120, 60) : Color.Firebrick;
            }
            else if (canceled || rc == -1)
            {
                result = "已取消";
                lblStatus.Text = "已取消（断点/半成品可能留在输出目录）";
                lblStatus.ForeColor = Color.DarkOrange;
            }
            else if (rc == 0)
            {
                result = "完成";
                if (bar.Value < 100) bar.Value = 100;
                lblStatus.Text = "完成，用时 " + FmtSecs(secs) + "： " + j.Output + "（双击日志框可切回名片）";
                lblStatus.ForeColor = Color.FromArgb(20, 120, 60);
                Append("=== 完成（" + FmtSecs(secs) + "）：" + j.Output);
                if (!estimate && !Program.AutoMode) Process.Start("explorer.exe", "/select,\"" + j.Output + "\"");
            }
            else
            {
                result = "失败（退出码 " + rc + "）";
                string tip = Core.SuggestFor(lastTail);
                string hint = CrashHint(rc);
                if (hint != null) tip = (tip == null ? "" : tip + "　") + hint;
                // 崩溃且选的是 AMD 核显：直接点名
                if (rc != 0 && Core.LogSelectsAmd(runLogPath, j.Device))
                {
                    tip = (tip == null ? "" : tip + "　") +
                          "你用的是 " + j.Device + " 号 AMD 核显，h3 在核显上跑 bf16 会崩；把「显卡序号」改成 0（独显）再试";
                }
                lblStatus.Text = result + (tip != null ? "　" + tip : "") + "　（日志已保留）";
                lblStatus.ForeColor = Color.Firebrick;
                Append("=== " + result + (tip != null ? "　" + tip : ""));
                Append("=== 本次日志已保留在界面上；双击日志框可切回名片。完整日志：" + runLogPath);
                // h3 一个字都没吐出来，且日志文件也没生成 → 命令行根本没执行成功（cmd 解析失败）
                bool noOut = true;
                try { noOut = !File.Exists(runLogPath) || new FileInfo(runLogPath).Length == 0; }
                catch { }
                if (noOut)
                    Append("=== 没收到 h3 的任何输出：它连第一行日志都没打出来就退了。"
                         + "先看上面的完整命令行和日志文件 " + runLogPath + "；"
                         + "如果命令行里有中文路径/提示词，多半是编码问题（把路径改到纯英文目录再试）。");
                // 连模型都没开始加载就崩：h3 在读参数、开参考图阶段直接 abort
                if (rc == -1073740791 && !LogHasPhrase(runLogPath, "loading"))
                    Append("=== 这次在加载模型之前就崩了（0xC0000409）："
                         + "最常见的是命令行里的中文路径/提示词被系统按 GBK 传给后端（h3 打开参考图失败就 abort）；"
                         + "纯英文参数下才考虑内存/显存不够 —— 先关掉占内存的程序，或把分辨率/时长调小、显存预算调低再试。");
            }

            if (Program.AutoMode)
            {
                try
                {
                    string body = "mode=" + j.Mode + " rc=" + rc + " secs=" + Math.Round(secs, 1) +
                        " out=" + j.Output + " result=" + result + "\r\n----- log -----\r\n" + runLogBuf.ToString();
                    if (!string.IsNullOrEmpty(Program.AutoLogPath)) File.WriteAllText(Program.AutoLogPath, body, new UTF8Encoding(false));
                }
                catch { }
                Program.AutoExitCode = rc;
                Close();
                return;
            }

            Core.AppendHistory("mode=" + j.Mode + " rc=" + rc + " secs=" + Math.Round(secs, 1) +
                " size=" + j.Width + "x" + j.Height + " frames=" + j.Frames + " steps=" + j.Steps +
                " out=" + j.Output + " result=" + result);

            // 跑完不切回名片：成功要看成片路径、失败要看原因；双击日志框可手动切
        }

        // Windows 常见崩溃码翻成人话
        static string CrashHint(int rc)
        {
            if (rc == -1073740791) return "h3 进程崩溃 0xC0000409：命令行里有中文路径/提示词时最常见（被系统按 GBK 传给后端）；纯英文参数下才考虑显卡序号/显存预算、驱动或 LoRA 兼容性";
            if (rc == -1073741819) return "h3 进程崩溃 0xC0000005（访问冲突）：多为驱动/显存问题";
            if (rc == -1073741515) return "缺少运行库 DLL（0xC0000135）";
            if (rc == -1073741571) return "h3 爆栈（0xC00000FD）";
            return null;
        }

        static string FmtSecs(double s)
        {
            if (s < 60) return ((int)s) + " 秒";
            return ((int)(s / 60)) + " 分 " + ((int)(s % 60)) + " 秒";
        }

        void SetBusy(bool busy, bool estimate)
        {
            btnStart.Enabled = !busy;
            btnEstimate.Enabled = !busy;
            btnCancel.Enabled = busy;
            tabs.Enabled = !busy;
            btnPickExe.Enabled = !busy;
            btnCopyCmd.Enabled = !busy;
        }

        void CancelJob()
        {
            if (proc == null || proc.HasExited) return;
            cancelFlag = true;
            lblStatus.Text = "正在取消（结束进程树）…";
            lblStatus.ForeColor = Color.DarkOrange;
            if (procPid > 0) Core.KillTree(procPid);
        }

        void CopyCommand()
        {
            try
            {
                SnapResolution();
                H3Job j = BuildJob(false);
                SetDefaultOutput(j);
                if (j.Mp4)
                {
                    string odir = Path.GetDirectoryName(j.Output) ?? Core.SafeOutputRoot();
                    j.EncodePath = Path.Combine(odir, Path.GetFileNameWithoutExtension(j.Output) + ".encode.webm");
                }
                string line = Core.BuildArgumentLine(j);
                Clipboard.SetText("\"" + txtExe.Text.Trim() + "\" " + line);
                lblStatus.Text = "命令行已复制到剪贴板";
                lblStatus.ForeColor = Color.FromArgb(20, 90, 160);
            }
            catch (Exception ex)
            {
                lblStatus.Text = "复制失败：" + ex.Message;
            }
        }

        void OpenOutputDir()
        {
            string f = txtOutput.Text.Trim();
            string dir = null;
            try { dir = Path.GetDirectoryName(f); } catch { }
            if (dir == null || !Directory.Exists(dir)) dir = Core.SafeOutputRoot();
            try { Directory.CreateDirectory(dir); } catch { }
            try { Process.Start("explorer.exe", "\"" + dir + "\""); } catch { }
        }

        // ---------------- 日志框里的品牌名片 ----------------

        // 资源里取图，取不到再找程序目录同名文件
        static Bitmap LoadResImage(string resName, string fileName)
        {
            try
            {
                System.Reflection.Assembly asm = System.Reflection.Assembly.GetExecutingAssembly();
                using (Stream s = asm.GetManifestResourceStream(resName))
                    if (s != null) return new Bitmap(s);
            }
            catch { }
            try
            {
                string fp = Path.Combine(AppInfo.AppDir, fileName);
                if (File.Exists(fp)) return new Bitmap(fp);
            }
            catch { }
            return null;
        }

        // 名片直接写进日志框：文字可复制，URL 蓝字下划线、可点开
        // uiScale<1 时（屏幕小、整体缩放过）字号和行距一起缩小，保证整张名片都在框里
        string BuildAdRtf()
        {
            StringBuilder sb = new StringBuilder();
            int fs = Math.Max(10, (int)Math.Round(16 * uiScale));
            int fsT = Math.Max(12, (int)Math.Round(18 * uiScale));
            int fsB = Math.Max(13, (int)Math.Round(20 * uiScale));
            int sl = Math.Max(150, (int)Math.Round(230 * uiScale));
            string sls = @"\sl-" + sl + @"\slmult0";
            sb.Append(@"{\rtf1\ansi\ansicpg936\deff0");
            sb.Append(@"{\fonttbl{\f0\fnil\fcharset134 Microsoft YaHei UI;}}");
            sb.Append(@"{\colortbl;\red38\green52\blue60;\red0\green90\blue186;\red176\green32\blue32;\red110\green120\blue120;}");
            sb.Append(@"\viewkind4\uc1\pard\f0\fs" + fsT + " ");
            sb.Append(@"\b\fs" + fsB + @" 大圣Ai学习基地\b0\fs" + fsT + @"\cf1  · 大圣Ai自习室\cf0\par ");
            AddAdLinkLine(sb, "大圣Ai-BLOG：", "https://dashengai.pages.dev/", fs, sls);
            AddAdLinkLine(sb, "油管频道：", "https://youtu.be/p0uEXwDDAeI", fs, sls);
            AddAdLinkLine(sb, "UP主B站：", "https://space.bilibili.com/2083795366", fs, sls);
            AddAdLinkLine(sb, "电报Telegram：", "https://t.me/xiaozcomfyui", fs, sls);
            AddAdLinkLine(sb, "X推特：", "https://x.com/dashengai_comfy", fs, sls);
            sb.Append(@"\pard\f0\fs" + fs + sls + @"\cf1 公众号：大时代Ai　QQ学习群：1051067251\cf0\par ");
            AddAdLinkLine(sb, "更多工作流：", "https://docs.qq.com/doc/p/425ff71f35534e92d83b857d6a2b576f147a3215", fs, sls);
            sb.Append(@"\pard\f0\fs" + fs + sls + @"\cf3 商务微信：qrock168　（右侧扫码：QQ群 / ComfyUI 招生）\cf0\par }");
            return sb.ToString();
        }

        static void AddAdLinkLine(StringBuilder sb, string label, string url, int fs, string sls)
        {
            sb.Append(@"\pard\f0\fs" + fs + sls + @"\cf1 ");
            sb.Append(RtfText(label));
            sb.Append(@"{\cf2\ul ").Append(RtfText(url)).Append(@"}\ul0\cf0\par ");
        }

        static string RtfText(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("{", "\\{").Replace("}", "\\}")
                    .Replace("\r", "").Replace("\n", " ");
        }

        void ShowAdCard()
        {
            showingAd = true;            try
            {
                txtLog.Rtf = BuildAdRtf();
                txtLog.Select(0, 0);
                txtLog.ScrollToCaret();
                if (picQr1 != null) picQr1.Visible = picQr1.Image != null;
                if (picQr2 != null) picQr2.Visible = picQr2.Image != null;
            }
            catch
            {
                try { txtLog.Text = "大圣Ai自习室　https://dashengai.pages.dev/"; } catch { }
            }
        }

        // 切回最近一次运行日志（双击日志框在名片/日志之间切）
        void ShowRunLog()
        {
            showingAd = false;
            try
            {
                if (picQr1 != null) picQr1.Visible = false;
                if (picQr2 != null) picQr2.Visible = false;
                txtLog.Clear();
                txtLog.Font = logFont;
                txtLog.Text = runLogBuf.ToString();
                txtLog.Select(Math.Max(0, txtLog.TextLength - 1), 0);
                txtLog.ScrollToCaret();
            }
            catch { }
        }

        static readonly Regex AdUrlRx = new Regex(@"https?://[^\s\u4e00-\u9fff]+", RegexOptions.Compiled);

        string UrlAt(Point p)
        {
            try
            {
                int idx = txtLog.GetCharIndexFromPosition(p);
                string text = txtLog.Text;
                if (idx < 0 || idx >= text.Length) return null;
                foreach (Match m in AdUrlRx.Matches(text))
                {
                    if (idx >= m.Index && idx < m.Index + m.Length)
                        return m.Value.TrimEnd('.', ',', ')', ';', '。', '，');
                }
            }
            catch { }
            return null;
        }

        void OpenModelDownload()
        {
            using (ModelDownloadForm dlg = new ModelDownloadForm())
            {
                string guess = null;
                try
                {
                    string md = txtModelDir.Text.Trim().TrimEnd('\\');
                    guess = Path.GetDirectoryName(md);
                }
                catch { }
                if (!string.IsNullOrEmpty(guess) && Directory.Exists(guess)) dlg.SetDest(guess);
                dlg.ShowDialog(this);
                if (!string.IsNullOrEmpty(dlg.DownloadedModelDir) && Directory.Exists(dlg.DownloadedModelDir))
                {
                    txtModelDir.Text = dlg.DownloadedModelDir;
                    RefreshExeState();
                    Append("=== 模型目录已切换：" + dlg.DownloadedModelDir);
                }
            }
        }

        void DetectVram()
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("nvidia-smi",
                    "--query-gpu=memory.total,memory.used,memory.free --format=csv,noheader,nounits");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string outp = p.StandardOutput.ReadToEnd();
                    try { p.WaitForExit(6000); } catch { }
                    string first = null;
                    string[] lines = outp.Split('\n');
                    foreach (string ln in lines) if (ln.Trim().Length > 0) { first = ln.Trim(); break; }
                    if (first == null)
                    {
                        lblStatus.Text = "nvidia-smi 没有返回数据";
                        return;
                    }
                    string[] parts = first.Split(',');
                    int total, used, free;
                    if (parts.Length >= 3
                        && int.TryParse(parts[0].Trim(), out total)
                        && int.TryParse(parts[1].Trim(), out used)
                        && int.TryParse(parts[2].Trim(), out free))
                    {
                        int suggest = ((free - 512) / 256) * 256;
                        if (suggest < 2048) suggest = 2048;
                        if (suggest <= (int)numVram.Maximum) numVram.Value = suggest;
                        lblStatus.Text = "显存 总 " + total + " / 已用 " + used + " / 空闲 " + free + " MiB，预算设为 " + suggest;
                        lblStatus.ForeColor = Color.FromArgb(20, 90, 160);
                        Append("=== 显存检测：总 " + total + " MiB，已用 " + used + " MiB，空闲 " + free + " MiB，预算设为 " + suggest + " MiB");
                        return;
                    }
                    lblStatus.Text = "显卡信息解析失败：" + first;
                }
            }
            catch (Exception ex)
            {
                lblStatus.Text = "没有 nvidia-smi（可手动填显存预算）：" + ex.Message;
            }
        }

        void ShowHelp()
        {
            string[] lines = new string[]
            {
                "h3-ncnn-vulkan 参数对照（界面都已覆盖）：",
                "",
                "-p  提示词（FL2VA 可每段一条，界面上是「每段提示词」）",
                "-o  输出文件：.webm 有损 / .mkv 无损",
                "-i  关键帧或参考图，可重复（界面上用列表管理顺序）",
                "-s  分辨率，必须是 32 的倍数（界面填非 32 倍数会自动对齐）",
                "「按首图比例」：勾上后比例跟第一张图走，宽高只决定总像素量（面积），开始生成时重算",
                "-f  帧数（h3 固定 24 fps；界面上按「时长(秒)」输入，自动换算成帧数）",
                "-l  采样步数（含 0），默认 50",
                "-r  随机种子，默认 42",
                "-m  模型目录（默认 models/h3，建议填绝对路径）",
                "-g  显卡序号，-1 为自动",
                "-t  模式：t2va / fl2va / ref2va（由页签决定）",
                "",
                "--last-image   FL2VA 末尾帧",
                "--reference-video / --reference-audio   Ref2VA 的视频/音频参考",
                "--reference-short-edge / --reference-video-short-edge",
                "--lora / --lora-scale   LoRA 文件与强度（界面里点「添加」按顺序叠加）",
                "--bake-modulations  只构建调制 bank：video / audio / both",
                "--rough-mode  0 精确 / 1 交替文本 / 2 交替全量 / 3 冻结全量",
                "--kv-cache-mib / --ram-budget / --vram-budget  内存预算",
                "--estimate-memory  只算规划不跑推理（界面上的「预估显存」）",
                "",
                "16 GB 显卡建议：显存预算 14336；384×256 / 56 帧 / 50 步约 6 分钟。",
                "失败时把日志框最后几行发给作者，能直接定位。"
            };
            MessageBox.Show(this, string.Join("\r\n", lines), "参数说明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        // ---------------- 配置 ----------------
        void LoadConfig()
        {
            Dictionary<string, object> c = Core.LoadConfig();
            loadingConfig = true;
            try
            {
                txtExe.Text = Core.GetStr(c, "exe", AppInfo.DefaultH3Exe);
                txtModelDir.Text = Core.GetStr(c, "model", AppInfo.DefaultModelDir);
                numW.Value = Clamp(numW, Core.GetInt(c, "w", 832));
                numH.Value = Clamp(numH, Core.GetInt(c, "h", 480));
                double sec = Core.GetDouble(c, "sec", 0);
                if (sec <= 0) sec = Core.FramesToSeconds(Core.GetInt(c, "frames", 124));
                numSeconds.Value = ClampSeconds(sec);
                numSteps.Value = Clamp(numSteps, Core.GetInt(c, "steps", 50));
                numSeed.Value = Clamp(numSeed, Core.GetInt(c, "seed", 42));
                numDevice.Value = Clamp(numDevice, Core.GetInt(c, "device", -1));
                numKv.Value = Clamp(numKv, Core.GetInt(c, "kv", 6144));
                numRam.Value = Clamp(numRam, Core.GetInt(c, "ram", 0));
                numVram.Value = Clamp(numVram, Core.GetInt(c, "vram", 14336));
                numRefShort.Value = Clamp(numRefShort, Core.GetInt(c, "refshort", 512));
                numRefVidShort.Value = Clamp(numRefVidShort, Core.GetInt(c, "refvshort", 768));
                cboRough.SelectedIndex = Math.Max(0, Math.Min(3, Core.GetInt(c, "rough", 0)));
                cboBake.SelectedIndex = Math.Max(0, Math.Min(3, Core.GetInt(c, "bake", 0)));
                cboFormat.SelectedIndex = Math.Max(0, Math.Min(2, Core.GetInt(c, "format", 0)));
                string p = Core.GetStr(c, "prompt", "");
                if (p.Length > 0) { txtPromptT2.Text = p; SyncPromptFrom(txtPromptT2); }
                txtExtra.Text = Core.GetStr(c, "extra", "");
                txtLora.Text = Core.GetStr(c, "lora", "");
                txtOutput.Text = Core.GetStr(c, "output", "");
                if (txtTmp != null) txtTmp.Text = Core.GetStr(c, "tmpdir", "");
                // 配置里的输出名可能还是旧格式的扩展名，按当前格式改一次
                SyncOutputExtension();
                chkAspectFL.Checked = Core.GetInt(c, "aspectFL", 0) != 0;
                chkAspectRef.Checked = Core.GetInt(c, "aspectRef", 0) != 0;
                wantWinW = Core.GetInt(c, "winw", 0);
                wantWinH = Core.GetInt(c, "winh", 0);
            }
            catch { }
            finally { loadingConfig = false; }
        }

        static decimal Clamp(NumericUpDown n, int v)
        {
            if (v < n.Minimum) v = (int)n.Minimum;
            if (v > n.Maximum) v = (int)n.Maximum;
            return v;
        }

        static decimal ClampSeconds(double sec)
        {
            if (sec < 0.1) sec = 0.1;
            if (sec > 41.67) sec = 41.67;
            return (decimal)Math.Round(sec, 2);
        }

        void ApplyRunOptions()
        {
            string v;
            if (Program.RunOptions.TryGetValue("prompt", out v) && v.Length > 0)
            {
                txtPromptT2.Text = v;
                SyncPromptFrom(txtPromptT2);
            }
            if (Program.RunOptions.TryGetValue("out", out v)) txtOutput.Text = v;
            if (Program.RunOptions.TryGetValue("steps", out v)) { int n; if (int.TryParse(v, out n)) numSteps.Value = Clamp(numSteps, n); }
            if (Program.RunOptions.TryGetValue("frames", out v)) { int n; if (int.TryParse(v, out n)) numSeconds.Value = ClampSeconds(n / 24.0); }
            if (Program.RunOptions.TryGetValue("w", out v)) { int n; if (int.TryParse(v, out n)) numW.Value = Clamp(numW, n); }
            if (Program.RunOptions.TryGetValue("h", out v)) { int n; if (int.TryParse(v, out n)) numH.Value = Clamp(numH, n); }
            if (Program.RunOptions.TryGetValue("seed", out v)) { int n; if (int.TryParse(v, out n)) numSeed.Value = Clamp(numSeed, n); }
            if (Program.RunOptions.TryGetValue("vram", out v)) { int n; if (int.TryParse(v, out n)) numVram.Value = Clamp(numVram, n); }
            if (Program.RunOptions.TryGetValue("ram", out v)) { int n; if (int.TryParse(v, out n)) numRam.Value = Clamp(numRam, n); }

            string mode = "t2va";
            Program.RunOptions.TryGetValue("mode", out mode);
            if (mode == "fl2va") tabs.SelectedTab = tabFL;
            else if (mode == "ref2va") tabs.SelectedTab = tabRef;
            else tabs.SelectedTab = tabT2;

            foreach (string f in Program.RunImages)
            {
                if (mode == "ref2va") lstRefs.Items.Add(f);
                else lstKeys.Items.Add(f);
            }
        }

        void SaveConfig()
        {
            Dictionary<string, object> c = new Dictionary<string, object>();
            c["exe"] = txtExe.Text.Trim();
            c["model"] = txtModelDir.Text.Trim();
            c["w"] = (int)numW.Value;
            c["h"] = (int)numH.Value;
            c["sec"] = (double)numSeconds.Value;
            c["steps"] = (int)numSteps.Value;
            c["seed"] = (int)numSeed.Value;
            c["device"] = (int)numDevice.Value;
            c["kv"] = (int)numKv.Value;
            c["ram"] = (int)numRam.Value;
            c["vram"] = (int)numVram.Value;
            c["refshort"] = (int)numRefShort.Value;
            c["refvshort"] = (int)numRefVidShort.Value;
            c["rough"] = cboRough.SelectedIndex;
            c["bake"] = cboBake.SelectedIndex;
            c["format"] = cboFormat.SelectedIndex;
            c["prompt"] = CurrentPrompt();
            c["extra"] = txtExtra.Text.Trim();
            c["lora"] = txtLora.Text;
            c["tmpdir"] = txtTmp == null ? "" : txtTmp.Text.Trim();
            c["output"] = txtOutput.Text.Trim();
            c["aspectFL"] = chkAspectFL.Checked ? 1 : 0;
            c["aspectRef"] = chkAspectRef.Checked ? 1 : 0;
            c["winw"] = ClientSize.Width;
            c["winh"] = ClientSize.Height;
            Core.SaveConfig(c);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (proc != null && !proc.HasExited)
            {
                if (MessageBox.Show(this, "正在生成，退出会中断任务（已生成的部分会保留）。确定退出吗？",
                    "确认退出", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                cancelFlag = true;
                if (procPid > 0) Core.KillTree(procPid);
                for (int i = 0; i < 20; i++)
                {
                    Application.DoEvents();
                    Thread.Sleep(100);
                    if (proc == null || proc.HasExited) break;
                }
            }
            SaveConfig();
            try
            {
                if (tailTimer != null) { tailTimer.Stop(); tailTimer.Dispose(); tailTimer = null; }
            }
            catch { }
            base.OnFormClosing(e);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (Program.AutoMode)
            {
                Append("=== 自动跑模式（--run）：与点「开始生成」同一条路径");
                BeginInvoke(new Action(delegate { StartJob(Program.RunEstimate); }));
                return;
            }
            if (Program.ShotMode)
            {
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
                t.Interval = 900;
                t.Tick += delegate { t.Stop(); Program.SaveShot(this); };
                t.Start();
            }
        }
    }
}
