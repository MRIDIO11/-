using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LvbaGuardian
{
    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll")]
        static extern uint GetDpiForWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        static extern int GetDeviceCaps(IntPtr hdc, int nIndex);

        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int X, int Y, int cx, int cy, uint uFlags);

        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;

        /// <summary>直接用 SetWindowPos 设物理像素尺寸，绕开 WinForms 的 DPI 自动缩放</summary>
        public static void SetPhysicalSize(Form f, int w, int h)
        {
            if (f == null || !f.IsHandleCreated) return;
            try { SetWindowPos(f.Handle, IntPtr.Zero, 0, 0, w, h, SWP_NOZORDER | SWP_NOACTIVATE | 0x0002 /*SWP_NOMOVE*/); }
            catch { }
        }

        [DllImport("kernel32.dll")]
        static extern IntPtr GetConsoleWindow();

        // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (HANDLE)-4
        static readonly IntPtr DPI_PER_MONITOR_V2 = new IntPtr(-4);

        /// <summary>
        /// 取真实 DPI。窗口句柄未创建时 CreateGraphics().DpiX 会返回 96，
        /// 那是错的，所以优先用 GetDpiForWindow，再退到屏幕 DC。
        /// </summary>
        public static float RealDpi(Form f)
        {
            // 1. 有句柄就用 GetDpiForWindow（Per-Monitor V2 下最准）
            if (f != null && f.IsHandleCreated)
            {
                try
                {
                    uint d = GetDpiForWindow(f.Handle);
                    if (d >= 72) return d;
                }
                catch { }
            }

            // 2. 退到 CreateGraphics
            if (f != null)
            {
                try
                {
                    using (var g = f.CreateGraphics())
                    {
                        if (g.DpiX >= 72) return g.DpiX;
                    }
                }
                catch { }
            }

            // 3. 最后用桌面 DC
            try
            {
                IntPtr dc = GetDC(IntPtr.Zero);
                if (dc != IntPtr.Zero)
                {
                    int d = GetDeviceCaps(dc, 88); // LOGPIXELSX
                    ReleaseDC(IntPtr.Zero, dc);
                    if (d >= 72) return d;
                }
            }
            catch { }

            return 96f;
        }

        const string AppTitle = "绿坝娘";
        const int DefaultPort = 7801;

        static int Port = DefaultPort;
        static Process ServerProc = null;
        static Process WatchdogProc = null;
        static bool OwnedServer = false;

        [STAThread]
        static void Main(string[] args)
        {
            // 优先 Per-Monitor v2，失败退回 system-aware
            try
            {
                if (!SetProcessDpiAwarenessContext(DPI_PER_MONITOR_V2))
                {
                    SetProcessDPIAware();
                }
            }
            catch { try { SetProcessDPIAware(); } catch { } }

            try { HideConsole(); } catch { }

            try { Port = int.Parse(Environment.GetEnvironmentVariable("LVBA_PORT") ?? DefaultPort.ToString()); }
            catch { Port = DefaultPort; }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            if (!IsLvbaAlive(Port) && !IsPortFree(Port))
            {
                for (int p = DefaultPort + 1; p < DefaultPort + 20; p++)
                {
                    if (IsPortFree(p)) { Port = p; break; }
                }
            }

            if (!IsLvbaAlive(Port))
            {
                StartServer();
            }

            Application.Run(new MainForm());
        }

        static void HideConsole()
        {
            IntPtr h = GetConsoleWindow();
            if (h != IntPtr.Zero) ShowWindow(h, SW_HIDE);
        }

        const int SW_HIDE = 0;

        public static string BaseDir()
        {
            return Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
        }

        static string NodePath()
        {
            string local = Path.Combine(BaseDir(), "runtime", "node.exe");
            return File.Exists(local) ? local : "node.exe";
        }

        static void StartServer()
        {
            try
            {
                string dir = BaseDir();
                var psi = new ProcessStartInfo
                {
                    FileName = NodePath(),
                    Arguments = "server.js",
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.EnvironmentVariables["LVBA_NO_WINDOW"] = "1";
                psi.EnvironmentVariables["LVBA_PORT"] = Port.ToString();

                var p = new Process { StartInfo = psi };
                p.OutputDataReceived += (s, e) => { };
                p.ErrorDataReceived += (s, e) => { };
                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                ServerProc = p;
                OwnedServer = true;

                for (int i = 0; i < 100; i++)
                {
                    Thread.Sleep(100);
                    if (IsLvbaAlive(Port)) break;
                    if (p.HasExited) break;
                }

                // 服务起来后，启动独立看门狗。
                // 它和主进程完全分离：主进程被强杀/崩溃，它仍能把系统代理还原，防止断网。
                StartWatchdog();
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动服务失败：\n" + ex.Message, AppTitle,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        /// <summary>独立看门狗：监看代理端口，代理挂了就还原系统代理</summary>
        static void StartWatchdog()
        {
            try
            {
                string dir = BaseDir();
                string wd = Path.Combine(dir, "src", "watchdog.js");
                if (!File.Exists(wd)) return;

                var psi = new ProcessStartInfo
                {
                    FileName = NodePath(),
                    Arguments = "\"" + wd + "\"",
                    WorkingDirectory = dir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.EnvironmentVariables["LVBA_NO_WINDOW"] = "1";

                var w = new Process { StartInfo = psi };
                w.OutputDataReceived += (s, e) => { };
                w.ErrorDataReceived += (s, e) => { };
                w.Start();
                w.BeginOutputReadLine();
                w.BeginErrorReadLine();
                WatchdogProc = w;
            }
            catch { }
        }

        static bool IsLvbaAlive(int port)
        {
            try
            {
                using (var c = new HttpClient())
                {
                    c.Timeout = TimeSpan.FromMilliseconds(1200);
                    var s = c.GetStringAsync("http://127.0.0.1:" + port + "/api/health").Result;
                    return s.Contains("\"ok\":true");
                }
            }
            catch { return false; }
        }

        static bool IsPortFree(int port)
        {
            try
            {
                var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                l.Start(); l.Stop();
                return true;
            }
            catch { return false; }
        }

        public static void StopOwnedServer()
        {
            try
            {
                if (OwnedServer && ServerProc != null && !ServerProc.HasExited)
                {
                    // 先正常关闭，让它有机会还原系统代理
                    try
                    {
                        using (var c = new HttpClient())
                        {
                            c.Timeout = TimeSpan.FromMilliseconds(800);
                            var body = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                            c.PostAsync("http://127.0.0.1:" + Port + "/api/net/cleanup", body).Wait(900);
                        }
                    }
                    catch { }

                    ServerProc.Kill();
                    ServerProc.WaitForExit(3000);
                }
            }
            catch { }

            // 主服务停了，看门狗也停（它已经没意义了）
            try
            {
                if (WatchdogProc != null && !WatchdogProc.HasExited)
                {
                    WatchdogProc.Kill();
                    WatchdogProc.WaitForExit(1500);
                }
            }
            catch { }
        }

        public static int CurrentPort { get { return Port; } }
        public static string Title { get { return AppTitle; } }
    }

    /// <summary>窗口几何状态持久化</summary>
    static class WinState
    {
        static string PathFile()
        {
            return Path.Combine(Program.BaseDir(), "data", "window.json");
        }

        public class Geo
        {
            public int X = int.MinValue;
            public int Y = int.MinValue;
            public int W = 0;   // 0 表示未设置，用默认值
            public int H = 0;
            public bool Max = false;
        }

        public static Geo Load()
        {
            var g = new Geo();
            try
            {
                string p = PathFile();
                if (!File.Exists(p)) return g;
                string s = File.ReadAllText(p, Encoding.UTF8);
                g.X = Pick(s, "x", int.MinValue);
                g.Y = Pick(s, "y", int.MinValue);
                g.W = Pick(s, "w", 0);
                g.H = Pick(s, "h", 0);
                g.Max = s.Contains("\"max\":true");
            }
            catch { }
            return g;
        }

        static int Pick(string s, string key, int def)
        {
            try
            {
                string k = "\"" + key + "\":";
                int i = s.IndexOf(k);
                if (i < 0) return def;
                i += k.Length;
                // 跳过冒号后的空白和换行
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
                int j = i;
                while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '-')) j++;
                if (j == i) return def;
                return int.Parse(s.Substring(i, j - i));
            }
            catch { return def; }
        }

        public static void Save(Form f)
        {
            try
            {
                bool max = f.WindowState == FormWindowState.Maximized;
                Rectangle r = max ? f.RestoreBounds : f.Bounds;

                // 物理像素 → 逻辑像素（DPI 无关），下次启动再按当时 DPI 放大
                float dpi = Program.RealDpi(f);
                float sx = dpi / 96f;

                int lx = (int)Math.Round(r.X / sx);
                int ly = (int)Math.Round(r.Y / sx);
                int lw = (int)Math.Round(r.Width / sx);
                int lh = (int)Math.Round(r.Height / sx);

                string dir = Path.Combine(Program.BaseDir(), "data");
                Directory.CreateDirectory(dir);
                string json = "{\n"
                    + "  \"x\": " + lx + ",\n"
                    + "  \"y\": " + ly + ",\n"
                    + "  \"w\": " + lw + ",\n"
                    + "  \"h\": " + lh + ",\n"
                    + "  \"max\": " + (max ? "true" : "false") + "\n"
                    + "}";
                File.WriteAllText(PathFile(), json, new UTF8Encoding(false));
            }
            catch { }
        }
    }

    class MainForm : Form
    {
        WebView2 web = null;
        NotifyIcon tray = null;
        bool exiting = false;
        bool loadedGeo = false;
        int wantW = 0;
        int wantH = 0;

        public MainForm()
        {
            Text = Program.Title;

            // 尺寸全部手动按 DPI 换算，关掉 WinForms 自动缩放，
            // 否则它会把 1680 再乘 96/144 缩回 1120。
            AutoScaleMode = AutoScaleMode.None;

            // 关键：构造函数里句柄还没创建，CreateGraphics().DpiX 和桌面 DC 都返回 96。
            // 先强制创建句柄，才能拿到真实 DPI（这台机器是 144）。
            try { IntPtr _ = this.Handle; } catch { }

            // 当前窗口 DPI 缩放（Per-Monitor 下每个屏幕可能不同）
            float dpi = Program.RealDpi(this);
            float sx = dpi / 96f;

            // 逻辑尺寸（DPI 无关），默认 1120x820
            int baseW = 1120;
            int baseH = 820;

            var saved = WinState.Load();
            int w = (saved.W > 0 ? saved.W : baseW);
            int h = (saved.H > 0 ? saved.H : baseH);

            // 转成物理像素
            w = (int)Math.Round(w * sx);
            h = (int)Math.Round(h * sx);

            // 最小尺寸保持逻辑值，避免在高 DPI 下反而超过默认尺寸
            int minW = (int)Math.Round(760 * sx);
            int minH = (int)Math.Round(620 * sx);

            var area = Screen.PrimaryScreen.WorkingArea;

            // 先夹到屏幕内，再确保不小于最小尺寸
            int capW = area.Width - 40;
            int capH = area.Height - 40;
            if (w > capW) w = capW;
            if (h > capH) h = capH;
            // 只有当最小值本身放得下时才抬高，否则以屏幕为准
            int loW = Math.Min(minW, capW);
            int loH = Math.Min(minH, capH);
            if (w < loW) w = loW;
            if (h < loH) h = loH;

            Width = w;
            Height = h;
            MinimumSize = new Size(minW, minH);
            StartPosition = FormStartPosition.Manual;

            // 记下目标尺寸，Load 时再强制一次（Form 会在句柄创建/显示时重新缩放）
            wantW = w;
            wantH = h;

            // 位置校验：超出屏幕就居中（位置也按缩放换算）
            bool off = saved.X == int.MinValue || saved.Y == int.MinValue
                || saved.X < area.Left - 80 || saved.Y < area.Top - 80
                || saved.X > area.Right - 200 || saved.Y > area.Bottom - 150;
            if (off)
            {
                Left = area.Left + (area.Width - w) / 2;
                Top = area.Top + (area.Height - h) / 2;
            }
            else
            {
                Left = (int)Math.Round(saved.X * sx);
                Top = (int)Math.Round(saved.Y * sx);
            }

            BackColor = Color.FromArgb(242, 244, 239);
            try
            {
                string ico = Path.Combine(Program.BaseDir(), "ui", "favicon.ico");
                if (File.Exists(ico)) Icon = new Icon(ico);
            }
            catch { }

            BuildTray();
            InitWebView();

            Load += (s, e) =>
            {
                // Form 在显示时会按 96/144 重新缩放，用 SetWindowPos 强制物理尺寸
                if (wantW > 0)
                {
                    Program.SetPhysicalSize(this, wantW, wantH);
                }
                if (!loadedGeo && saved.Max) { WindowState = FormWindowState.Maximized; }
                loadedGeo = true;
            };

            FormClosing += (s, e) =>
            {
                WinState.Save(this);
                if (!exiting)
                {
                    e.Cancel = true;
                    Hide();
                    if (tray != null) tray.Visible = true;
                }
            };

            Resize += (s, e) =>
            {
                if (WindowState == FormWindowState.Minimized) { WinState.Save(this); Hide(); }
            };
        }

        void BuildTray()
        {
            tray = new NotifyIcon();
            tray.Text = Program.Title;
            try
            {
                string ico = Path.Combine(Program.BaseDir(), "ui", "favicon.ico");
                tray.Icon = File.Exists(ico) ? new Icon(ico) : SystemIcons.Application;
            }
            catch { tray.Icon = SystemIcons.Application; }

            var menu = new ContextMenuStrip();
            menu.Items.Add("打开", null, (s, e) => ShowWindowFix());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("退出", null, (s, e) =>
            {
                exiting = true;
                WinState.Save(this);
                tray.Visible = false;
                Program.StopOwnedServer();
                Application.Exit();
            });
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += (s, e) => ShowWindowFix();
            tray.Visible = true;
        }

        void ShowWindowFix()
        {
            Show();
            WindowState = FormWindowState.Normal;
            Activate();
            BringToFront();
        }

        async void InitWebView()
        {
            web = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(web);

            try
            {
                string dataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "LvbaGuardian", "WebView2");
                Directory.CreateDirectory(dataDir);

                var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
                await web.EnsureCoreWebView2Async(env);

                var s = web.CoreWebView2.Settings;
                s.AreDefaultContextMenusEnabled = false;
                s.IsStatusBarEnabled = false;
                s.AreDevToolsEnabled = false;
                s.IsZoomControlEnabled = false;

                web.CoreWebView2.NewWindowRequested += (sender, e) =>
                {
                    e.Handled = true;
                    try { Process.Start(e.Uri); } catch { }
                };

                web.Source = new Uri("http://127.0.0.1:" + Program.CurrentPort + "/");
            }
            catch (Exception ex)
            {
                var lbl = new Label
                {
                    Dock = DockStyle.Fill,
                    TextAlign = ContentAlignment.MiddleCenter,
                    Text = "WebView2 初始化失败\n\n" + ex.Message +
                           "\n\n请安装 Microsoft Edge WebView2 Runtime",
                    ForeColor = Color.FromArgb(160, 60, 80),
                    Font = new Font("Microsoft YaHei UI", 10f),
                };
                Controls.Add(lbl);
                lbl.BringToFront();
            }
        }
    }
}
