// Taku65KeyDisplayPlugin - 仿 Taku 65 屏幕的桌面按键显示小应用
// 只在屏幕上显示当前按下的键，不记录、不保存、不联网。
// 兼容 Windows 自带的 C# 5 编译器 (csc.exe, .NET Framework 4.x)。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Taku65KeyDisplayPlugin
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            bool createdNew;
            using (var mutex = new System.Threading.Mutex(true, "Taku65KeyDisplayPlugin_SingleInstance", out createdNew))
            {
                if (!createdNew) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new DisplayForm());
            }
        }
    }

    class DisplayForm : Form
    {
        // ---------- 常量 ----------
        const string AppName = "Taku65KeyDisplayPlugin";
        const int DisplaySize = 128;   // 固定 128×128，与固件图标原始尺寸一致
        const int EdgeMargin = 24;     // 默认位置离屏幕右下角的距离

        // ---------- Win32 ----------
        const int WH_KEYBOARD_LL = 13;
        const int WM_KEYDOWN = 0x0100;
        const int WM_SYSKEYDOWN = 0x0104;
        const int LLKHF_EXTENDED = 0x01;
        const int WS_EX_TOOLWINDOW = 0x80;
        const int WS_EX_NOACTIVATE = 0x08000000;
        const int WS_EX_TOPMOST = 0x8;
        const int WM_NCLBUTTONDOWN = 0xA1;
        const int HTCAPTION = 0x2;

        delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UnhookWindowsHookEx(IntPtr hhk);
        [DllImport("user32.dll")]
        static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)]
        static extern IntPtr GetModuleHandle(string lpModuleName);
        [DllImport("user32.dll")]
        static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);
        [DllImport("winmm.dll")]
        static extern uint timeBeginPeriod(uint uMilliseconds);
        [DllImport("winmm.dll")]
        static extern uint timeEndPeriod(uint uMilliseconds);

        // ---------- 状态 ----------
        readonly LowLevelKeyboardProc hookProc; // 必须保持引用，防止被 GC 回收
        IntPtr hookHandle = IntPtr.Zero;

        readonly string baseDir;
        readonly string iconDir;
        readonly string settingsPath;

        readonly Dictionary<string, Image> iconCache = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
        Image logo;
        Image current;
        bool showingIdle = true;

        // 待机动画：预先解码并缩放好的帧 + 每帧的累计时间点
        readonly List<Bitmap> gifFrames = new List<Bitmap>();
        int[] gifFrameEnds;      // 每帧结束时刻（毫秒，累计）
        int gifTotalMs;
        int gifFrameIndex = -1;
        double animBaseMs = 0;   // 上次重新计时时的播放进度
        readonly Stopwatch gifClock = new Stopwatch();
        readonly Timer animTimer = new Timer();
        bool timerPeriodRaised = false;

        int idleSeconds = 5;
        bool idleAnimation = true;
        bool topMost = true;
        double animSpeed = 0.75;   // 默认 0.75×
        Color bgColor = Color.FromArgb(18, 18, 18);

        // 键值静默（密码保护）
        bool silent = false;
        DateTime silentUntil;
        readonly Timer silentTimer = new Timer();

        readonly Timer idleTimer = new Timer();
        ContextMenuStrip menu;
        NotifyIcon tray;

        public DisplayForm()
        {
            baseDir = AppDomain.CurrentDomain.BaseDirectory;
            iconDir = Path.Combine(baseDir, "icons");
            settingsPath = Path.Combine(baseDir, "settings.ini");

            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = bgColor;
            DoubleBuffered = true;
            Text = AppName;

            LoadSettings();
            LoadImages();

            ClientSize = new Size(DisplaySize, DisplaySize);
            MinimumSize = MaximumSize = Size;  // 固定尺寸
            TopMost = topMost;

            BuildMenu();
            BuildTray();

            idleTimer.Tick += delegate { idleTimer.Stop(); EnterIdle(); };
            animTimer.Interval = 5;
            animTimer.Tick += delegate { AnimTick(); };
            silentTimer.Interval = 250;
            silentTimer.Tick += delegate { SilentTick(); };

            hookProc = HookCallback;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            Load += delegate { InstallHook(); EnterIdle(); };
            FormClosing += delegate { Cleanup(); };

            MouseDown += OnMouseDownDrag;
        }

        // 不抢焦点、不出现在 Alt+Tab
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                if (topMost) cp.ExStyle |= WS_EX_TOPMOST;
                return cp;
            }
        }

        // ---------- 图片加载 ----------
        Image LoadPng(string fileName)
        {
            string p = Path.Combine(iconDir, fileName);
            if (!File.Exists(p)) return null;
            byte[] bytes = File.ReadAllBytes(p);
            using (var ms = new MemoryStream(bytes))
            using (var img = Image.FromStream(ms))
            {
                return new Bitmap(img); // 复制一份，避免锁文件
            }
        }

        void LoadImages()
        {
            if (!Directory.Exists(iconDir))
            {
                MessageBox.Show("找不到 icons 文件夹：\n" + iconDir + "\n\n请把 icons 文件夹放在 exe 旁边。",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            logo = LoadPng("logo.png");
            LoadGifFrames(Path.Combine(iconDir, "bkg.gif"));
        }

        // 把 GIF 的每一帧解码出来并预先缩放到 128×128，播放时不再做任何缩放运算。
        // 同时读取每帧的真实延迟（GIF 里是 1/100 秒为单位）。
        void LoadGifFrames(string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                using (var ms = new MemoryStream(File.ReadAllBytes(path)))
                using (var gif = Image.FromStream(ms))
                {
                    var dim = new FrameDimension(gif.FrameDimensionsList[0]);
                    int count = gif.GetFrameCount(dim);
                    int[] delays = new int[count];
                    try
                    {
                        PropertyItem pi = gif.GetPropertyItem(0x5100); // FrameDelay
                        for (int i = 0; i < count; i++)
                        {
                            int d = BitConverter.ToInt32(pi.Value, i * 4) * 10;
                            delays[i] = d < 10 ? 20 : d; // 没写延迟的帧按 20ms 处理
                        }
                    }
                    catch
                    {
                        for (int i = 0; i < count; i++) delays[i] = 20;
                    }

                    gifFrameEnds = new int[count];
                    int acc = 0;
                    for (int i = 0; i < count; i++)
                    {
                        gif.SelectActiveFrame(dim, i);
                        var bmp = new Bitmap(DisplaySize, DisplaySize, PixelFormat.Format32bppPArgb);
                        using (Graphics g = Graphics.FromImage(bmp))
                        {
                            g.Clear(bgColor);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.DrawImage(gif, new Rectangle(0, 0, DisplaySize, DisplaySize));
                        }
                        gifFrames.Add(bmp);
                        acc += delays[i];
                        gifFrameEnds[i] = acc;
                    }
                    gifTotalMs = acc;
                }
            }
            catch
            {
                gifFrames.Clear();
                gifFrameEnds = null;
            }
        }

        Image GetIcon(string kcName)
        {
            Image img;
            if (iconCache.TryGetValue(kcName, out img)) return img;
            img = LoadPng(kcName + ".png");
            iconCache[kcName] = img; // 缺失的也缓存为 null
            return img;
        }

        // ---------- 键码映射 (Windows VK -> 固件里的 KC_ 名称) ----------
        static readonly Dictionary<uint, string> VkMap = BuildVkMap();

        static Dictionary<uint, string> BuildVkMap()
        {
            var m = new Dictionary<uint, string>();
            for (uint c = 0x41; c <= 0x5A; c++) m[c] = "KC_" + (char)c;            // A-Z
            for (uint c = 0x30; c <= 0x39; c++) m[c] = "KC_" + (char)c;            // 0-9
            for (uint i = 0; i < 12; i++) m[0x70u + i] = "KC_F" + (i + 1);         // F1-F12
            for (uint i = 0; i < 10; i++) m[0x60u + i] = "KC_P" + i;               // 小键盘 0-9

            m[0x1B] = "KC_ESC";  m[0x08] = "KC_BSPC"; m[0x09] = "KC_TAB";
            m[0x0D] = "KC_ENT";  m[0x20] = "KC_SPC";  m[0x14] = "KC_CLCK";
            m[0xA0] = "KC_LSFT"; m[0xA1] = "KC_RSFT"; m[0x10] = "KC_LSFT";
            m[0xA2] = "KC_LCTL"; m[0xA3] = "KC_LCTL"; m[0x11] = "KC_LCTL";         // 固件里没有 RCTL 图标
            m[0xA4] = "KC_LALT"; m[0xA5] = "KC_RALT"; m[0x12] = "KC_LALT";
            m[0x5B] = "KC_LGUI"; m[0x5C] = "KC_LGUI";
            m[0x25] = "KC_LEFT"; m[0x26] = "KC_UP";   m[0x27] = "KC_RGHT"; m[0x28] = "KC_DOWN";
            m[0x2D] = "KC_INS";  m[0x2E] = "KC_DEL";  m[0x24] = "KC_HOME"; m[0x23] = "KC_END";
            m[0x21] = "KC_PGUP"; m[0x22] = "KC_PGDN";
            m[0x2C] = "KC_PSCR"; m[0x91] = "KC_SLCK"; m[0x13] = "KC_PAUS"; m[0x90] = "KC_NLCK";
            m[0x6A] = "KC_PAST"; m[0x6B] = "KC_PPLS"; m[0x6D] = "KC_PMNS";
            m[0x6E] = "KC_PDOT"; m[0x6F] = "KC_PSLS";
            m[0xBA] = "KC_SCLN"; m[0xBB] = "KC_EQL";  m[0xBC] = "KC_COMM"; m[0xBD] = "KC_MINS";
            m[0xBE] = "KC_DOT";  m[0xBF] = "KC_SLSH"; m[0xC0] = "KC_GRV";
            m[0xDB] = "KC_LBRC"; m[0xDC] = "KC_BSLS"; m[0xDD] = "KC_RBRC"; m[0xDE] = "KC_QUOT";
            m[0xE2] = "KC_BSLS"; // 部分布局的额外反斜杠键
            m[0xAD] = "KC_MUTE"; m[0xAE] = "KC_VOLD"; m[0xAF] = "KC_VOLU";
            m[0xB0] = "KC_MNXT"; m[0xB1] = "KC_MPRV"; m[0xB3] = "KC_MPLY";
            m[0x5D] = "KC_FN";   // 菜单键 -> 用 FN 图标
            return m;
        }

        static string MapKey(uint vk, uint flags)
        {
            // 小键盘回车 = 带扩展标志的 VK_RETURN
            if (vk == 0x0D && (flags & LLKHF_EXTENDED) != 0) return "KC_PENT";
            string name;
            return VkMap.TryGetValue(vk, out name) ? name : null;
        }

        // ---------- 键盘钩子 ----------
        void InstallHook()
        {
            if (hookHandle != IntPtr.Zero) return;
            using (Process p = Process.GetCurrentProcess())
            using (ProcessModule mod = p.MainModule)
            {
                hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, hookProc, GetModuleHandle(mod.ModuleName), 0);
            }
            if (hookHandle == IntPtr.Zero)
            {
                MessageBox.Show("无法安装键盘监听（错误码 " + Marshal.GetLastWin32Error() + "）。",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        void RemoveHook()
        {
            if (hookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(hookHandle);
                hookHandle = IntPtr.Zero;
            }
        }

        IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !silent)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    var kb = (KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(KBDLLHOOKSTRUCT));
                    string name = MapKey(kb.vkCode, kb.flags);
                    if (name != null)
                    {
                        Image img = GetIcon(name);
                        if (img != null) ShowKey(img);
                    }
                }
            }
            return CallNextHookEx(hookHandle, nCode, wParam, lParam);
        }

        // ---------- 显示 ----------
        void ShowKey(Image img)
        {
            StopAnimation();
            showingIdle = false;
            current = img;
            Invalidate();
            idleTimer.Stop();
            if (idleSeconds > 0)
            {
                idleTimer.Interval = idleSeconds * 1000;
                idleTimer.Start();
            }
        }

        void EnterIdle()
        {
            showingIdle = true;
            current = null;
            if (idleAnimation && !silent && gifFrames.Count > 0) StartAnimation();
            else StopAnimation();
            Invalidate();
        }

        // ---------- 高精度动画 ----------
        // 不使用 WinForms 自带的 ImageAnimator：它每 50ms 才换一帧（约 20fps），
        // 会把这个 20ms/帧（50fps）的 GIF 拖慢 2.5 倍。
        // 这里按真实流逝时间计算当前应显示的帧，再乘以速度倍率。
        void StartAnimation()
        {
            if (animTimer.Enabled) return;
            if (!timerPeriodRaised) { timeBeginPeriod(1); timerPeriodRaised = true; }
            gifFrameIndex = -1;
            animBaseMs = 0;
            gifClock.Restart();
            animTimer.Start();
            AnimTick();
        }

        void StopAnimation()
        {
            animTimer.Stop();
            gifClock.Stop();
            if (timerPeriodRaised) { timeEndPeriod(1); timerPeriodRaised = false; }
        }

        void AnimTick()
        {
            if (gifFrames.Count == 0 || gifTotalMs <= 0) return;
            int t = (int)CurrentAnimPos();
            int idx = Array.BinarySearch(gifFrameEnds, t + 1);
            if (idx < 0) idx = ~idx;
            if (idx >= gifFrames.Count) idx = gifFrames.Count - 1;
            if (idx != gifFrameIndex)
            {
                gifFrameIndex = idx;
                Invalidate();
            }
        }

        double CurrentAnimPos()
        {
            if (gifTotalMs <= 0) return 0;
            return (animBaseMs + gifClock.Elapsed.TotalMilliseconds * animSpeed) % gifTotalMs;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(bgColor);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.SmoothingMode = SmoothingMode.HighQuality;
            Rectangle r = new Rectangle(0, 0, DisplaySize, DisplaySize);

            if (silent)
            {
                DrawSilent(g);
            }
            else if (!showingIdle && current != null)
            {
                g.DrawImage(current, r);
            }
            else if (idleAnimation && gifFrames.Count > 0 && gifFrameIndex >= 0)
            {
                g.InterpolationMode = InterpolationMode.NearestNeighbor; // 帧已预缩放，直接 1:1 绘制
                g.DrawImageUnscaled(gifFrames[gifFrameIndex], 0, 0);
            }
            else if (logo != null)
            {
                int pad = DisplaySize / 8;
                g.DrawImage(logo, new Rectangle(pad, pad, DisplaySize - 2 * pad, DisplaySize - 2 * pad));
            }
        }

        void DrawSilent(Graphics g)
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            if (logo != null)
            {
                // 半透明 logo 作为背景
                var cm = new ColorMatrix();
                cm.Matrix33 = 0.25f;
                using (var ia = new ImageAttributes())
                {
                    ia.SetColorMatrix(cm);
                    int pad = 20;
                    g.DrawImage(logo, new Rectangle(pad, pad, DisplaySize - 2 * pad, DisplaySize - 2 * pad),
                        0, 0, logo.Width, logo.Height, GraphicsUnit.Pixel, ia);
                }
            }
            int remain = Math.Max(0, (int)Math.Ceiling((silentUntil - DateTime.Now).TotalSeconds));
            string big = remain >= 60 ? (remain / 60) + ":" + (remain % 60).ToString("00") : remain + "s";
            using (var orange = new SolidBrush(Color.FromArgb(232, 110, 20)))
            using (var gray = new SolidBrush(Color.FromArgb(200, 200, 200)))
            using (var fBig = new Font("Segoe UI", 26f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var fSmall = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Center;
                sf.LineAlignment = StringAlignment.Center;
                g.DrawString("静默中", fSmall, gray, new RectangleF(0, 22, DisplaySize, 24), sf);
                g.DrawString(big, fBig, orange, new RectangleF(0, 46, DisplaySize, 40), sf);
                g.DrawString("按键不显示", fSmall, gray, new RectangleF(0, 88, DisplaySize, 24), sf);
            }
        }

        // ---------- 键值静默（密码保护） ----------
        // 静默期间直接卸载键盘钩子：程序在这段时间里完全收不到任何按键。
        void StartSilent(int seconds)
        {
            silent = true;
            silentUntil = DateTime.Now.AddSeconds(seconds);
            RemoveHook();
            idleTimer.Stop();
            StopAnimation();
            current = null;
            showingIdle = true;
            silentTimer.Start();
            UpdateTrayText();
            Invalidate();
        }

        void EndSilent()
        {
            silentTimer.Stop();
            silent = false;
            InstallHook();
            UpdateTrayText();
            EnterIdle();
        }

        void SilentTick()
        {
            if (DateTime.Now >= silentUntil) EndSilent();
            else { Invalidate(); UpdateTrayText(); }
        }

        void UpdateTrayText()
        {
            if (tray == null) return;
            if (silent)
            {
                int remain = Math.Max(0, (int)Math.Ceiling((silentUntil - DateTime.Now).TotalSeconds));
                tray.Text = AppName + "（静默中，剩余 " + remain + " 秒）";
            }
            else tray.Text = AppName;
        }

        // ---------- 拖动 ----------
        void OnMouseDownDrag(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
                SaveSettings();
            }
        }

        // ---------- 菜单 / 托盘 ----------
        void BuildMenu()
        {
            menu = new ContextMenuStrip();
            menu.ShowItemToolTips = true;

            // 键值静默快捷选项（放在最上面，方便输入密码前快速点）
            var silentHeader = new ToolStripMenuItem("键值静默（输入密码前使用）");
            silentHeader.Enabled = false;
            menu.Items.Add(silentHeader);
            var s10 = new ToolStripMenuItem("    静默 10 秒");
            var s15 = new ToolStripMenuItem("    静默 15 秒");
            var s60 = new ToolStripMenuItem("    静默 1 分钟");
            var sEnd = new ToolStripMenuItem("    立即恢复显示");
            s10.Click += delegate { StartSilent(10); };
            s15.Click += delegate { StartSilent(15); };
            s60.Click += delegate { StartSilent(60); };
            sEnd.Click += delegate { EndSilent(); };
            menu.Items.Add(s10);
            menu.Items.Add(s15);
            menu.Items.Add(s60);
            menu.Items.Add(sEnd);
            menu.Items.Add(new ToolStripSeparator());

            var idleMenu = new ToolStripMenuItem("空闲后返回待机画面");
            foreach (int s in new int[] { 0, 2, 5, 10, 30 })
            {
                int sec = s;
                var item = new ToolStripMenuItem(sec == 0 ? "从不（保持最后一个键）" : sec + " 秒");
                item.Tag = sec;
                item.Click += delegate { idleSeconds = sec; SaveSettings(); };
                idleMenu.DropDownItems.Add(item);
            }
            idleMenu.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem it in idleMenu.DropDownItems)
                    it.Checked = (int)it.Tag == idleSeconds;
            };
            menu.Items.Add(idleMenu);

            var speedMenu = new ToolStripMenuItem("待机动画速度");
            double[] speeds = AllowedSpeeds;
            string[] labels = new string[] {
                "0.5×（约 5.9 秒一轮）",
                "0.75×（默认，约 3.9 秒一轮）",
                "1.0×（GIF 原始 50fps，约 2.9 秒一轮）",
                "1.5×（约 2.0 秒一轮）" };
            for (int i = 0; i < speeds.Length; i++)
            {
                double sp = speeds[i];
                var item = new ToolStripMenuItem(labels[i]);
                item.Tag = sp;
                item.Click += delegate { SetSpeed(sp); };
                speedMenu.DropDownItems.Add(item);
            }
            speedMenu.DropDownOpening += delegate
            {
                foreach (ToolStripMenuItem it in speedMenu.DropDownItems)
                    it.Checked = Math.Abs((double)it.Tag - animSpeed) < 0.001;
            };
            menu.Items.Add(speedMenu);

            var animItem = new ToolStripMenuItem("待机播放 TAKU 动画");
            animItem.Click += delegate
            {
                idleAnimation = !idleAnimation;
                if (showingIdle) EnterIdle();
                SaveSettings();
            };
            var topItem = new ToolStripMenuItem("窗口置顶");
            topItem.Click += delegate { topMost = !topMost; TopMost = topMost; SaveSettings(); };
            var monitorMenu = new ToolStripMenuItem("显示在哪个显示器");
            monitorMenu.DropDownItems.Add(new ToolStripMenuItem("（读取中…）")); // 占位，打开时再生成
            monitorMenu.DropDownOpening += delegate { FillMonitorMenu(monitorMenu); };
            var resetPos = new ToolStripMenuItem("回到当前显示器右下角");
            resetPos.Click += delegate { MoveToScreen(CurrentScreen()); };
            menu.Opening += delegate
            {
                animItem.Checked = idleAnimation;
                topItem.Checked = topMost;
                sEnd.Enabled = silent;
            };
            menu.Items.Add(animItem);
            menu.Items.Add(topItem);
            menu.Items.Add(monitorMenu);
            menu.Items.Add(resetPos);

            // 开机自启（默认关闭）
            var autoMenu = new ToolStripMenuItem("开机自启");
            var autoOff = new ToolStripMenuItem("关闭（默认）");
            var autoUser = new ToolStripMenuItem("开机自启（普通权限）");
            var autoAdmin = new ToolStripMenuItem("以管理员权限开机自启…");
            autoAdmin.ToolTipText = "需要在 Windows 弹出的管理员确认框中点「是」。\n开机后在以管理员身份运行的窗口里打字，也能显示按键。";
            autoOff.Click += delegate { SetAutostart(AutoOff); };
            autoUser.Click += delegate { SetAutostart(AutoUser); };
            autoAdmin.Click += delegate { SetAutostart(AutoAdmin); };
            autoMenu.DropDownItems.Add(autoOff);
            autoMenu.DropDownItems.Add(autoUser);
            autoMenu.DropDownItems.Add(autoAdmin);
            autoMenu.DropDownOpening += delegate
            {
                int mode = Autostart.GetMode();
                autoOff.Checked = mode == AutoOff;
                autoUser.Checked = mode == AutoUser;
                autoAdmin.Checked = mode == AutoAdmin;
            };
            menu.Items.Add(autoMenu);

            menu.Items.Add(new ToolStripSeparator());
            var openFolder = new ToolStripMenuItem("打开图标文件夹");
            openFolder.Click += delegate { try { Process.Start("explorer.exe", "\"" + iconDir + "\""); } catch { } };
            menu.Items.Add(openFolder);
            var about = new ToolStripMenuItem("开发与安全声明…");
            about.Click += delegate { ShowStatement(); };
            menu.Items.Add(about);
            var exitItem = new ToolStripMenuItem("退出");
            exitItem.Click += delegate { Close(); };
            menu.Items.Add(exitItem);

            ContextMenuStrip = menu;
        }

        static readonly double[] AllowedSpeeds = new double[] { 0.5, 0.75, 1.0, 1.5 };

        // 设置文件里如果是旧版本的倍速（如 1.25×、2.0×），换成最接近的可选倍速
        static double SnapSpeed(double d)
        {
            double best = 1.0;
            foreach (double a in AllowedSpeeds)
                if (Math.Abs(a - d) < Math.Abs(best - d)) best = a;
            return best;
        }

        void SetSpeed(double sp)
        {
            // 记住当前播放进度再换速度，画面不会跳帧
            animBaseMs = CurrentAnimPos();
            gifClock.Restart();
            animSpeed = sp;
            SaveSettings();
        }

        // 每次打开子菜单时重新列出显示器，这样插拔显示器后也能立即看到
        void FillMonitorMenu(ToolStripMenuItem parent)
        {
            parent.DropDownItems.Clear();
            Dictionary<string, string> names = MonitorNames.Get();
            Screen cur = CurrentScreen();
            Screen[] screens = Screen.AllScreens;
            for (int i = 0; i < screens.Length; i++)
            {
                Screen sc = screens[i];
                string friendly;
                if (!names.TryGetValue(sc.DeviceName, out friendly) || string.IsNullOrEmpty(friendly))
                    friendly = "显示器";
                string label = (i + 1) + ". " + friendly
                    + "  " + sc.Bounds.Width + "×" + sc.Bounds.Height
                    + (sc.Primary ? "（主显示器）" : "");
                var item = new ToolStripMenuItem(label);
                item.Checked = sc.DeviceName == cur.DeviceName;
                Screen target = sc;
                item.Click += delegate { MoveToScreen(target); };
                parent.DropDownItems.Add(item);
            }
        }

        // ---------- 开机自启 ----------
        const int AutoOff = 0, AutoUser = 1, AutoAdmin = 2;

        void SetAutostart(int target)
        {
            int cur = Autostart.GetMode();
            if (target == cur) return;

            // 等待管理员确认框期间界面线程会被占住，先暂停键盘监听，避免系统认为钩子超时
            RemoveHook();
            string error = null;
            try
            {
                if (target == AutoAdmin)
                {
                    error = Autostart.CreateAdminTask(Application.ExecutablePath);
                    if (error == null) Autostart.SetUserRun(null);
                }
                else
                {
                    if (cur == AutoAdmin) error = Autostart.DeleteAdminTask();
                    if (error == null)
                        Autostart.SetUserRun(target == AutoUser ? Application.ExecutablePath : null);
                }
            }
            catch (Exception ex) { error = ex.Message; }
            finally
            {
                if (!silent) InstallHook();
            }

            if (error != null)
            {
                MessageBox.Show("开机自启设置没有完成：\n" + error, AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (target == AutoAdmin)
            {
                MessageBox.Show("已设置为以管理员权限开机自启。\n\n" +
                    "下次登录 Windows 时程序会自动以管理员权限运行，" +
                    "在以管理员身份运行的窗口里打字也能显示按键。\n\n" +
                    "注意：如果移动了程序文件夹，请重新设置一次开机自启。",
                    AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        void ShowStatement()
        {
            string text =
                "开发与安全声明\n\n" +
                "一、关于设计与版权\n" +
                "本项目中的键值图标、TAKU 动画与 logo 均提取自 Taku 65 键盘固件，" +
                "其设计版权归原作者所有。我们尊重原作者的设计与劳动成果。\n\n" +
                "二、关于项目性质\n" +
                "本项目完全开源、免费，不以盈利为目的，仅供键盘爱好者学习与交流使用。" +
                "如原作者认为有任何不妥，请联系我们，我们会及时处理。\n\n" +
                "三、关于安全\n" +
                "本程序只在屏幕上显示当前按下的键：不记录、不保存、不上传任何按键内容，" +
                "也不进行任何网络连接，完整源代码随项目公开，可自行审阅。\n" +
                "使用“键值静默”时，程序会在静默期间完全停止监听键盘。\n" +
                "开机自启默认关闭；开启后只会写入当前用户的启动项，或创建一个同名的登录计划任务，" +
                "关闭时会一并删除。\n\n" +
                "四、请注意保护您的密码\n" +
                "屏幕上显示的按键可能被身边的人或录屏、直播画面看到。" +
                "输入密码等敏感信息前，请先使用“键值静默”，或暂时退出本程序。";
            MessageBox.Show(text, AppName + " - 开发与安全声明", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        void BuildTray()
        {
            tray = new NotifyIcon();
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { tray.Icon = SystemIcons.Application; }
            tray.Text = AppName;
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += delegate { Show(); TopMost = true; TopMost = topMost; };
        }

        // ---------- 位置与设置 ----------
        string savedMonitor = null;   // 上次选择的显示器（如 \\.\DISPLAY2）

        Point DefaultLocation()
        {
            return DefaultLocation(Screen.PrimaryScreen);
        }

        // 指定显示器的右下角（工作区，不含任务栏）
        Point DefaultLocation(Screen sc)
        {
            Rectangle wa = sc.WorkingArea;
            return new Point(wa.Right - DisplaySize - EdgeMargin, wa.Bottom - DisplaySize - EdgeMargin);
        }

        Screen CurrentScreen()
        {
            return Screen.FromRectangle(new Rectangle(Location, new Size(DisplaySize, DisplaySize)));
        }

        Screen FindScreen(string deviceName)
        {
            if (string.IsNullOrEmpty(deviceName)) return null;
            foreach (Screen sc in Screen.AllScreens)
                if (string.Equals(sc.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase)) return sc;
            return null;
        }

        bool IsFullyVisible(Point p)
        {
            Rectangle r = new Rectangle(p, new Size(DisplaySize, DisplaySize));
            foreach (Screen sc in Screen.AllScreens)
                if (sc.WorkingArea.Contains(r)) return true;
            return false;
        }

        void MoveToScreen(Screen sc)
        {
            savedMonitor = sc.DeviceName;
            Location = DefaultLocation(sc);
            SaveSettings();
        }

        // 显示器插拔或分辨率变化后，如果窗口跑到了屏幕外面，就放回合适的显示器右下角
        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;
            BeginInvoke((MethodInvoker)delegate
            {
                if (IsFullyVisible(Location)) return;
                Screen sc = FindScreen(savedMonitor);
                if (sc == null) sc = Screen.PrimaryScreen;
                Location = DefaultLocation(sc);
            });
        }

        void LoadSettings()
        {
            int x = int.MinValue, y = int.MinValue;
            try
            {
                if (File.Exists(settingsPath))
                {
                    foreach (string line in File.ReadAllLines(settingsPath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim();
                        string v = line.Substring(eq + 1).Trim();
                        int n;
                        double d;
                        if (k == "idleSeconds" && int.TryParse(v, out n) && n >= 0) idleSeconds = n;
                        else if (k == "idleAnimation") idleAnimation = v == "1";
                        else if (k == "topMost") topMost = v == "1";
                        else if (k == "animSpeed" && double.TryParse(v, System.Globalization.NumberStyles.Float,
                                 System.Globalization.CultureInfo.InvariantCulture, out d) && d > 0) animSpeed = SnapSpeed(d);
                        else if (k == "monitor" && v.Length > 0) savedMonitor = v;
                        else if (k == "x" && int.TryParse(v, out n)) x = n;
                        else if (k == "y" && int.TryParse(v, out n)) y = n;
                    }
                }
            }
            catch { }

            // 优先使用上次的精确位置；如果那个位置已经不在任何屏幕上
            // （例如副屏被拔掉），就放到上次选择的显示器右下角，再不行就放主显示器右下角。
            Point pos;
            Point savedPos = new Point(x, y);
            Screen monitor = FindScreen(savedMonitor);
            if (x != int.MinValue && y != int.MinValue && IsFullyVisible(savedPos)) pos = savedPos;
            else if (monitor != null) pos = DefaultLocation(monitor);
            else pos = DefaultLocation();
            Location = pos;
        }

        void SaveSettings()
        {
            try
            {
                // 记录窗口当前所在的显示器（拖到别的屏幕也会自动更新）
                savedMonitor = CurrentScreen().DeviceName;
                File.WriteAllLines(settingsPath, new string[] {
                    "idleSeconds=" + idleSeconds,
                    "idleAnimation=" + (idleAnimation ? "1" : "0"),
                    "topMost=" + (topMost ? "1" : "0"),
                    "animSpeed=" + animSpeed.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "monitor=" + savedMonitor,
                    "x=" + Location.X,
                    "y=" + Location.Y
                });
            }
            catch { }
        }

        void Cleanup()
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SaveSettings();
            RemoveHook();
            StopAnimation();
            silentTimer.Stop();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
        }
    }

    // 读取显示器的真实型号名称（例如 "H27P22S"），读不到时返回空，菜单里会显示"显示器"。
    static class MonitorNames
    {
        const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
        const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
        const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;

        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public uint LowPart; public int HighPart; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId; public uint id; public uint modeInfoIdx;
            public uint outputTechnology; public uint rotation; public uint scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public uint scanLineOrdering; public int targetAvailable; public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        // 64 字节；后面的联合体内容这里用不到，用 6 个 ulong 占位
        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_MODE_INFO
        {
            public uint infoType; public uint id; public LUID adapterId;
            public ulong u0, u1, u2, u3, u4, u5;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct DISPLAYCONFIG_DEVICE_INFO_HEADER
        {
            public uint type; public uint size; public LUID adapterId; public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint flags; public uint outputTechnology;
            public ushort edidManufactureId; public ushort edidProductCodeId;
            public uint connectorInstance;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string monitorFriendlyDeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string monitorDevicePath;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string viewGdiDeviceName;
        }

        [DllImport("user32.dll")]
        static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);
        [DllImport("user32.dll")]
        static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);
        [DllImport("user32.dll")]
        static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME deviceName);
        [DllImport("user32.dll")]
        static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME deviceName);

        // 返回：GDI 设备名（\\.\DISPLAY1）-> 显示器型号
        public static Dictionary<string, string> Get()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                uint numPath, numMode;
                if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out numPath, out numMode) != 0) return result;
                var paths = new DISPLAYCONFIG_PATH_INFO[numPath];
                var modes = new DISPLAYCONFIG_MODE_INFO[numMode];
                if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref numPath, paths, ref numMode, modes, IntPtr.Zero) != 0) return result;

                for (int i = 0; i < numPath; i++)
                {
                    var src = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    src.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    src.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_SOURCE_DEVICE_NAME));
                    src.header.adapterId = paths[i].sourceInfo.adapterId;
                    src.header.id = paths[i].sourceInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref src) != 0) continue;

                    var tgt = new DISPLAYCONFIG_TARGET_DEVICE_NAME();
                    tgt.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME;
                    tgt.header.size = (uint)Marshal.SizeOf(typeof(DISPLAYCONFIG_TARGET_DEVICE_NAME));
                    tgt.header.adapterId = paths[i].targetInfo.adapterId;
                    tgt.header.id = paths[i].targetInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref tgt) != 0) continue;

                    string name = tgt.monitorFriendlyDeviceName;
                    if (string.IsNullOrEmpty(name) && tgt.outputTechnology == 0x80000000) name = "内置屏幕"; // 笔记本自带屏
                    if (!string.IsNullOrEmpty(src.viewGdiDeviceName) && !result.ContainsKey(src.viewGdiDeviceName))
                        result[src.viewGdiDeviceName] = name;
                }
            }
            catch { }
            return result;
        }
    }

    // 开机自启：
    //  普通模式 —— 写入 HKCU\Software\Microsoft\Windows\CurrentVersion\Run（不需要管理员权限）
    //  管理员模式 —— 创建一个“登录时以最高权限运行”的计划任务（创建和删除时会弹出 UAC 确认）
    static class Autostart
    {
        const string TaskName = "Taku65KeyDisplayPlugin";
        const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunValueName = "Taku65KeyDisplayPlugin";

        public static int GetMode()
        {
            if (TaskExists()) return 2;
            if (UserRunExists()) return 1;
            return 0;
        }

        static bool UserRunExists()
        {
            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                    return key != null && key.GetValue(RunValueName) != null;
            }
            catch { return false; }
        }

        // exePath 为 null 表示删除启动项
        public static void SetUserRun(string exePath)
        {
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath))
            {
                if (exePath == null) key.DeleteValue(RunValueName, false);
                else key.SetValue(RunValueName, "\"" + exePath + "\"");
            }
        }

        static bool TaskExists()
        {
            try
            {
                var psi = new ProcessStartInfo("schtasks.exe", "/query /tn \"" + TaskName + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    p.StandardOutput.ReadToEnd();
                    p.StandardError.ReadToEnd();
                    if (!p.WaitForExit(5000)) return false;
                    return p.ExitCode == 0;
                }
            }
            catch { return false; }
        }

        // 返回 null 表示成功，否则返回错误说明
        public static string CreateAdminTask(string exePath)
        {
            string user = Environment.UserDomainName + "\\" + Environment.UserName;
            string dir = Path.GetDirectoryName(exePath);
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n" +
                "<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n" +
                "  <RegistrationInfo><Description>Taku65KeyDisplayPlugin 开机自启（管理员权限）</Description></RegistrationInfo>\r\n" +
                "  <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>" + X(user) + "</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>\r\n" +
                "  <Principals><Principal id=\"Author\"><UserId>" + X(user) + "</UserId>" +
                "<LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>\r\n" +
                "  <Settings>" +
                "<MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>" +
                "<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>" +
                "<StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>" +
                "<AllowHardTerminate>true</AllowHardTerminate>" +
                "<StartWhenAvailable>false</StartWhenAvailable>" +
                "<RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>" +
                "<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>" +
                "<AllowStartOnDemand>true</AllowStartOnDemand>" +
                "<Enabled>true</Enabled>" +
                "<Hidden>false</Hidden>" +
                "<RunOnlyIfIdle>false</RunOnlyIfIdle>" +
                "<WakeToRun>false</WakeToRun>" +
                "<ExecutionTimeLimit>PT0S</ExecutionTimeLimit>" +   // 不限运行时长（默认 3 天后会被结束）
                "<Priority>7</Priority>" +
                "</Settings>\r\n" +
                "  <Actions Context=\"Author\"><Exec><Command>" + X(exePath) + "</Command>" +
                "<WorkingDirectory>" + X(dir) + "</WorkingDirectory></Exec></Actions>\r\n" +
                "</Task>\r\n";

            string tmp = Path.Combine(Path.GetTempPath(), "Taku65KeyDisplayPlugin_task.xml");
            try
            {
                File.WriteAllText(tmp, xml, System.Text.Encoding.Unicode);
                return RunElevated("schtasks.exe", "/create /tn \"" + TaskName + "\" /xml \"" + tmp + "\" /f");
            }
            finally
            {
                try { File.Delete(tmp); } catch { }
            }
        }

        public static string DeleteAdminTask()
        {
            return RunElevated("schtasks.exe", "/delete /tn \"" + TaskName + "\" /f");
        }

        static string X(string v)
        {
            return System.Security.SecurityElement.Escape(v);
        }

        // 通过 UAC 以管理员身份运行一个命令；返回 null 表示成功
        static string RunElevated(string file, string args)
        {
            var psi = new ProcessStartInfo(file, args);
            psi.Verb = "runas";
            psi.UseShellExecute = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;
            try
            {
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return "无法启动 " + file + "。";
                    p.WaitForExit();
                    return p.ExitCode == 0 ? null : file + " 返回错误码 " + p.ExitCode + "。";
                }
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                if (ex.NativeErrorCode == 1223) return "你在管理员确认框中选择了「否」，设置没有改变。";
                return ex.Message;
            }
        }
    }
}
