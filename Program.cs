using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace RemoteHub
{
    internal static class Program
    {
        // Test modes capture UI-thread exceptions into the self-test report instead of
        // blocking on a modal error dialog.
        private static bool s_quietErrors;
        private static StringBuilder s_testErrors;

        /// <summary>
        /// Tells the theme what the display DPI really is.
        ///
        /// Every measurement in the design is a CSS pixel, but WinForms hands font sizes to
        /// GDI, which scales them by the display DPI. Neither GetDpiForSystem nor
        /// GetDeviceCaps reports the truth before a window exists, so create a throwaway
        /// handle and ask it — otherwise 11.5px glyphs render at 14.4px and every
        /// text-sized box in the UI comes out a quarter too wide.
        /// </summary>
        private static void ProbeDpi()
        {
            try
            {
                using (Form probe = new Form())
                {
                    probe.FormBorderStyle = FormBorderStyle.None;
                    probe.ShowInTaskbar = false;
                    probe.StartPosition = FormStartPosition.Manual;
                    probe.Bounds = new Rectangle(-4000, -4000, 8, 8);
                    IntPtr h = probe.Handle;
                    uint dpi = GetDpiForWindow(h);
                    Ui.ConfigureDpi((int)(dpi > 0 ? dpi : 96));
                }
            }
            catch { Ui.ConfigureDpi(96); }
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        // Form.Bounds includes DWM's invisible resize border and drop shadow.
        // CopyFromScreen on that rectangle picks up desktop content behind those
        // translucent pixels, so screenshots use the visible frame bounds instead.
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute,
            out RECT pvAttribute, int cbAttribute);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        private const uint MouseLeftDown = 0x0002, MouseLeftUp = 0x0004;

        [STAThread]
        private static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            ProbeDpi();   // after SetCompatibleTextRenderingDefault: it must run before any window exists

            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                Log("UI", e.Exception);
                if (s_testErrors != null) s_testErrors.AppendLine("UI-EX: " + e.Exception);
                if (!s_quietErrors)
                    MessageBox.Show("发生未处理的错误：\r\n" + e.Exception.Message,
                        "RemoteHub", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                Log("FATAL", e.ExceptionObject as Exception);
            };

            bool selfTest = false;
            bool smoke = false;
            bool layoutTest = false;
            string shotPath = null;
            string paletteShotPath = null;
            bool shotDialog = false;
            bool shotOpen = false;
            bool shotTransfer = false;
            bool shotHistory = false;
            bool shotScan = false;
            bool shotLock = false;
            bool shotGrid = false;
            bool sshTest = false;
            bool dialogTest = false;
            bool sshTermTest = false;
            bool sshUiTest = false;
            bool unifiedTest = false;
            string sshShotPath = null;
            string sshTermShotPath = null;
            string sshFilesShotPath = null;
            int shotWidth = 0;
            int shotHeight = 0;
            if (args != null)
            {
                foreach (string a in args)
                {
                    if (string.Equals(a, "--selftest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/selftest", StringComparison.OrdinalIgnoreCase))
                        selfTest = true;
                    if (string.Equals(a, "--layouttest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/layouttest", StringComparison.OrdinalIgnoreCase))
                        layoutTest = true;
                    if (string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/smoke", StringComparison.OrdinalIgnoreCase))
                        smoke = true;
                    if (string.Equals(a, "--sshtest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/sshtest", StringComparison.OrdinalIgnoreCase))
                        sshTest = true;
                    if (string.Equals(a, "--dialogtest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/dialogtest", StringComparison.OrdinalIgnoreCase))
                        dialogTest = true;
                    if (string.Equals(a, "--sshtermtest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/sshtermtest", StringComparison.OrdinalIgnoreCase))
                        sshTermTest = true;
                    if (string.Equals(a, "--sshuitest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/sshuitest", StringComparison.OrdinalIgnoreCase))
                        sshUiTest = true;
                    if (string.Equals(a, "--unifiedtest", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(a, "/unifiedtest", StringComparison.OrdinalIgnoreCase))
                        unifiedTest = true;
                    if (a.StartsWith("--shotssh=", StringComparison.OrdinalIgnoreCase))
                        sshShotPath = a.Substring(10);
                    if (a.StartsWith("--shotsshterm=", StringComparison.OrdinalIgnoreCase))
                        sshTermShotPath = a.Substring("--shotsshterm=".Length);
                    if (a.StartsWith("--shotsshfiles=", StringComparison.OrdinalIgnoreCase))
                        sshFilesShotPath = a.Substring("--shotsshfiles=".Length);
                    if (a.StartsWith("--shotw=", StringComparison.OrdinalIgnoreCase))
                    {
                        int tmp;
                        if (int.TryParse(a.Substring(8), out tmp) && tmp > 400) shotWidth = tmp;
                    }
                    if (a.StartsWith("--shoth=", StringComparison.OrdinalIgnoreCase))
                    {
                        int tmp;
                        if (int.TryParse(a.Substring(8), out tmp) && tmp > 300) shotHeight = tmp;
                    }
                    if (a.StartsWith("--shotscan=", StringComparison.OrdinalIgnoreCase))
                    {
                        shotPath = a.Substring(11);
                        shotScan = true;
                        shotDialog = false; shotOpen = false;
                        shotTransfer = false; shotHistory = false;
                    }
                    else if (a.StartsWith("--shotlock=", StringComparison.OrdinalIgnoreCase))
                    {
                        shotPath = a.Substring(11);
                        shotLock = true;
                        shotDialog = false; shotOpen = false;
                        shotTransfer = false; shotHistory = false;
                        Environment.SetEnvironmentVariable("RH_FORCE_LOCK", "1");
                    }
                    else if (a.StartsWith("--shotgrid=", StringComparison.OrdinalIgnoreCase))
                    {
                        shotPath = a.Substring(11);
                        shotGrid = true;
                        shotDialog = false; shotOpen = false;
                        shotTransfer = false; shotHistory = false;
                        Environment.SetEnvironmentVariable("RH_PREVIEW_TABS", "2");
                    }
                    else if (a.StartsWith("--shottransfer=", StringComparison.OrdinalIgnoreCase))
                    {
                        shotPath = a.Substring(15);
                        shotTransfer = true;
                        shotDialog = false;
                        shotOpen = false;
                    }
                    else if (a.StartsWith("--shothistory=", StringComparison.OrdinalIgnoreCase))
                    {
                        shotPath = a.Substring(14);
                        shotHistory = true;
                        shotDialog = false;
                        shotOpen = false;
                        shotTransfer = false;
                    }
                    else if (a.StartsWith("--shotdialog=", StringComparison.OrdinalIgnoreCase))
                    {
                        shotPath = a.Substring(13);
                        shotDialog = true;
                    }
                    else if (a.StartsWith("--shotopen=", StringComparison.OrdinalIgnoreCase))
                    {
                        shotPath = a.Substring(11);
                        shotDialog = false;
                        shotOpen = true;
                    }
                    else if (a.StartsWith("--shotpalette=", StringComparison.OrdinalIgnoreCase))
                    {
                        paletteShotPath = a.Substring(14);
                    }
                    else if (a.StartsWith("--shot=", StringComparison.OrdinalIgnoreCase))
                    {
                        shotPath = a.Substring(7);
                        shotDialog = false;
                        shotOpen = false;
                    }
                }
            }

            // Preview / test modes must never show the vault lock on startup.
            if (selfTest || smoke || layoutTest || sshTest || sshTermTest || dialogTest ||
                sshUiTest || unifiedTest ||
                sshShotPath != null || sshTermShotPath != null || shotPath != null)
                Environment.SetEnvironmentVariable("RH_PREVIEW", "1");

            if (unifiedTest)
            {
                RunUnifiedTabTest();
                return;
            }

            if (sshUiTest)
            {
                RunSshUiTest();
                return;
            }

            if (sshTermTest)
            {
                string report;
                bool ok = false;
                try { ok = ConPtySelfTest.Run(out report); }
                catch (Exception ex) { report = "ConPTY 自检异常：" + ex; }
                string termLog = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sshtermtest.log");
                try { File.WriteAllText(termLog, report, Encoding.UTF8); } catch { }
                if (!ok) Environment.ExitCode = 1;
                return;
            }

            if (dialogTest)
            {
                RunDialogTest();
                return;
            }

            if (selfTest)
            {
                string report;
                try { report = Diagnostics.Run(); }
                catch (Exception ex) { report = "自检过程异常：" + ex; }
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "selftest.log");
                try { File.WriteAllText(path, report, System.Text.Encoding.UTF8); } catch { }
                return;
            }

            if (sshTest)
            {
                string report;
                bool ok = false;
                try { ok = SshSelfTest.Run(out report); }
                catch (Exception ex) { report = "SSH 自检异常：" + ex; }
                string sshLog = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sshtest.log");
                try { File.WriteAllText(sshLog, report, Encoding.UTF8); } catch { }
                if (!ok) Environment.ExitCode = 1;
                return;
            }

            if (smoke)
            {
                try { SmokeTest.Run(); }
                catch (Exception ex) { Program.Log("SMOKE-FATAL", ex); }
                return;
            }

            if (layoutTest)
            {
                int rc = 1;
                try { rc = RunLayoutTest(); }
                catch (Exception ex) { Program.Log("LAYOUT-FATAL", ex); }
                Environment.Exit(rc);
            }

            if (!string.IsNullOrEmpty(paletteShotPath))
            {
                try { RunPaletteShot(paletteShotPath); }
                catch (Exception ex) { Log("SHOTPALETTE", ex); }
                return;
            }

            if (!string.IsNullOrEmpty(sshFilesShotPath))
            {
                try { RunSshFilesShot(sshFilesShotPath); }
                catch (Exception ex) { Log("SHOTSSHFILES", ex); }
                return;
            }

            if (!string.IsNullOrEmpty(sshTermShotPath))
            {
                try { RunSshTermShot(sshTermShotPath); }
                catch (Exception ex) { Log("SHOTSSHTERM", ex); }
                return;
            }

            if (!string.IsNullOrEmpty(sshShotPath))
            {
                try { RunSshShot(sshShotPath); }
                catch (Exception ex) { Log("SHOTSSH", ex); }
                return;
            }

            if (shotPath != null)
            {
                try
                {
                    if (shotScan) RunScanShot(shotPath);
                    else if (shotLock || shotGrid) RunMainShot(shotPath, shotGrid);
                    else if (shotTransfer) RunTransferShot(shotPath);
                    else if (shotHistory) RunHistoryShot(shotPath);
                    else RunScreenshot(shotPath, shotDialog, shotOpen, shotWidth, shotHeight);
                }
                catch (Exception ex) { Log("SHOT", ex); }
                return;
            }

            Application.Run(new MainForm());
        }

        /// <summary>
        /// Render the SSH file manager against a test host and capture it, so the new
        /// dual-pane UI can be eyeballed without launching the whole main window.
        /// Uses the same RH_SSH_* environment variables as --sshtest.
        /// </summary>
        private static void RunSshShot(string path)
        {
            ConnectionInfo c = new ConnectionInfo();
            c.Protocol = "SSH";
            c.Host = Environment.GetEnvironmentVariable("RH_SSH_HOST") ?? "127.0.0.1";
            int p;
            c.Port = int.TryParse(Environment.GetEnvironmentVariable("RH_SSH_PORT"), out p) && p > 0 ? p : 22;
            c.UserName = Environment.GetEnvironmentVariable("RH_SSH_USER") ?? "ops";
            c.KeyFile = Environment.GetEnvironmentVariable("RH_SSH_KEY") ?? "";
            c.Password = Environment.GetEnvironmentVariable("RH_SSH_PASSWORD") ?? "";
            c.RemotePath = Environment.GetEnvironmentVariable("RH_SSH_REMOTE") ?? "";
            c.Name = c.Host;

            SshFileManager f = new SshFileManager(c);
            f.Shown += delegate
            {
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 2200 };
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    try
                    {
                        using (Bitmap bmp = new Bitmap(f.Width, f.Height))
                        {
                            using (Graphics g = Graphics.FromImage(bmp))
                                g.CopyFromScreen(f.Location, Point.Empty, f.Size);
                            bmp.Save(path, ImageFormat.Png);
                        }
                    }
                    catch (Exception ex) { Log("SHOTSSH-CAP", ex); }
                    f.Close();
                };
                t.Start();
            };
            Application.Run(f);
        }

        /// <summary>
        /// Render the SSH workbench against the RH_SSH_* test host, inject a command
        /// so the terminal shows real ANSI output, and capture the window.
        /// Set RH_SSH_LIVE_FILES=1 to load the file rail from a real SFTP server
        /// instead of deterministic sample rows.
        /// </summary>
        private static void RunSshTermShot(string path)
        {
            string full = Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            ConnectionInfo c = new ConnectionInfo();
            c.Protocol = "SSH";
            c.Host = Environment.GetEnvironmentVariable("RH_SSH_HOST") ?? "127.0.0.1";
            int p;
            c.Port = int.TryParse(Environment.GetEnvironmentVariable("RH_SSH_PORT"), out p) && p > 0 ? p : 22;
            c.UserName = Environment.GetEnvironmentVariable("RH_SSH_USER") ?? "ops";
            c.Password = Environment.GetEnvironmentVariable("RH_SSH_PASSWORD") ?? "";
            c.KeyFile = Environment.GetEnvironmentVariable("RH_SSH_KEY") ?? "";
            c.Name = c.Host;

            SshWorkbench f = new SshWorkbench(c);
            // By default feed sample rows so the shot is deterministic even when
            // no SFTP server is running. RH_SSH_LIVE_FILES=1 exercises the real
            // ConPTY sftp path (including password auth on old OpenSSH builds).
            if (Environment.GetEnvironmentVariable("RH_SSH_LIVE_FILES") != "1")
                f.UseDemoFiles();
            if (DemoMode)
            {
                // No shell at all: canned transcript, invented account/hostname.
                f.UseDemoFiles();
                f.DemoScreen = SshWorkbench.BuildDemoTranscript(c.UserName, "build-01");
            }
            f.Shown += delegate
            {
                System.Windows.Forms.Timer inject = new System.Windows.Forms.Timer { Interval = 2600 };
                inject.Tick += delegate
                {
                    inject.Stop();
                    inject.Dispose();
                    VtTerminal term = (VtTerminal)GetField(f, "_term");
                    if (term != null && f.DemoScreen == null) term.SendCommand("ls -la");
                };
                inject.Start();

                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 6500 };
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    // Reproduce the reported defect: leave the mouse resting on a
                    // file row. Owner-draw ListViews repaint only DrawItem on
                    // hover, which used to wipe the 修改时间 column until a click.
                    try { HoverFileRow(f); }
                    catch (Exception ex) { Log("SHOTSSHTERM-HOVER", ex); }

                    System.Windows.Forms.Timer cap = new System.Windows.Forms.Timer { Interval = 500 };
                    cap.Tick += delegate
                    {
                        cap.Stop();
                        cap.Dispose();
                        try { CaptureWindow(full, f); }
                        catch (Exception ex) { Log("SHOTSSHTERM-CAP", ex); }
                        f.Close();
                    };
                    cap.Start();
                };
                t.Start();
            };
            Application.Run(f);
        }

        /// <summary>Move the real mouse cursor onto a file row so the screenshot
        /// captures the hover repaint path (regression check for the vanished
        /// 修改时间 column). Does nothing when the list is not ready yet.</summary>
        private static void HoverFileRow(Form f)
        {
            object files = GetField(f, "_files");
            if (files == null) return;
            ListView list = GetField(files, "_remoteList") as ListView;
            if (list == null || list.Items.Count < 3 || !list.IsHandleCreated) return;
            Rectangle row = list.GetItemRect(2, ItemBoundsPortion.Entire);
            Point screen = list.PointToScreen(new Point(row.Left + 30,
                                                       row.Top + row.Height / 2));
            // Only move the cursor; do not change foreground activation (that
            // can raise unrelated system flyouts over the window).
            SetCursorPos(screen.X, screen.Y);
        }

        /// <summary>
        /// Capture the workbench with the file rail moved to the bottom, so both
        /// split orientations are covered by a screenshot. The test host only
        /// simulates a shell, so the file rail gets deterministic sample rows.
        /// </summary>
        private static void RunSshFilesShot(string path)
        {
            string full = Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            ConnectionInfo c = new ConnectionInfo();
            c.Protocol = "SSH";
            c.Host = Environment.GetEnvironmentVariable("RH_SSH_HOST") ?? "127.0.0.1";
            int p;
            c.Port = int.TryParse(Environment.GetEnvironmentVariable("RH_SSH_PORT"), out p) && p > 0 ? p : 22;
            c.UserName = Environment.GetEnvironmentVariable("RH_SSH_USER") ?? "ops";
            c.Password = Environment.GetEnvironmentVariable("RH_SSH_PASSWORD") ?? "";
            c.KeyFile = Environment.GetEnvironmentVariable("RH_SSH_KEY") ?? "";
            c.Name = c.Host;

            SshWorkbench f = new SshWorkbench(c);
            if (Environment.GetEnvironmentVariable("RH_SSH_LIVE_FILES") != "1")
                f.UseDemoFiles();
            if (DemoMode)
            {
                f.UseDemoFiles();
                f.DemoScreen = SshWorkbench.BuildDemoTranscript(c.UserName, "build-01");
            }
            f.Shown += delegate
            {
                // Give the shell a command so the top half shows real ANSI output.
                System.Windows.Forms.Timer inject = new System.Windows.Forms.Timer { Interval = 1800 };
                inject.Tick += delegate
                {
                    inject.Stop();
                    inject.Dispose();
                    VtTerminal term = (VtTerminal)GetField(f, "_term");
                    if (term != null && f.DemoScreen == null) term.SendCommand("ls -la");
                };
                inject.Start();

                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 3600 };
                t.Tick += delegate
                {
                    t.Stop();
                    t.Dispose();
                    try { f.ShowFilesView(); }
                    catch (Exception ex) { Log("SHOTSSHFILES-VIEW", ex); }
                    // No hover simulation here: the file rail sits at the bottom
                    // of the window, and moving the real cursor onto it can raise
                    // a system flyout that CopyFromScreen would capture. The
                    // default (left-rail) shot already covers the hover repaint.

                    // A real SFTP server needs a moment to answer; capture only
                    // once the listing is on screen, otherwise the shot shows an
                    // empty file rail.
                    object filesObj = GetField(f, "_files");
                    ListView rail = filesObj == null ? null : GetField(filesObj, "_remoteList") as ListView;
                    if (rail != null)
                        WaitFor(delegate { return rail.Items.Count > 1; }, 30000);

                    System.Windows.Forms.Timer cap = new System.Windows.Forms.Timer { Interval = 1800 };
                    cap.Tick += delegate
                    {
                        cap.Stop();
                        cap.Dispose();
                        try { CaptureWindow(full, f); }
                        catch (Exception ex) { Log("SHOTSSHFILES-CAP", ex); }
                        f.Close();
                    };
                    cap.Start();
                };
                t.Start();            };
            Application.Run(f);
        }

        /// <summary>
        /// Layout regression check: the caption buttons (close / maximize / minimize) are
        /// placed by hand, so they have to re-anchor whenever the window width changes.
        /// This walks the real window through several widths - growing, shrinking and
        /// shrinking back - and checks that they stay glued to the right edge.
        /// Returns 0 when every width passes, 1 otherwise.
        /// </summary>
        private static int RunLayoutTest()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("RemoteHub 标题栏布局自检  " + DateTime.Now.ToString("s"));
            sb.AppendLine();

            int[] widths = { 1040, 1280, 1600, 1920, 1100, 1040 };
            int failures = 0;
            int checks = 0;
            StringBuilder detail = new StringBuilder();

            MainForm form = new MainForm();
            form.Shown += delegate
            {
                object header = GetField(form, "_header");
                object close = GetField(form, "_btnClose");
                object max = GetField(form, "_btnMax");
                object min = GetField(form, "_btnMin");
                if (header == null || close == null || max == null || min == null)
                {
                    detail.AppendLine("  [FAIL] 无法读取标题栏控件");
                    failures++;
                }
                else
                {
                    // (label, header width, close-button right edge, minimize right edge)
                    Action<string, int> check = delegate(string label, int expect)
                    {
                        form.PerformLayout();
                        Application.DoEvents();
                        form.PerformLayout();

                        int hw = GetInt(header, "Width");
                        int cRight = GetInt(close, "Left") + GetInt(close, "Width");
                        int mRight = GetInt(max, "Left") + GetInt(max, "Width");
                        int nRight = GetInt(min, "Left") + GetInt(min, "Width");

                        bool flush = cRight == hw;
                        bool chained = mRight == GetInt(close, "Left") && nRight == GetInt(max, "Left");
                        bool onScreen = GetInt(close, "Left") >= 0 && cRight <= hw;
                        checks++;

                        string mark = (flush && chained && onScreen) ? "OK  " : "FAIL";
                        if (!(flush && chained && onScreen)) failures++;

                        detail.AppendLine(string.Format("  [{0}] {1,-22} 标题栏宽 {2,4}  关闭键右缘 {3,4}  差 {4,4}  {5}",
                            mark, label, hw, cRight, hw - cRight,
                            (flush && chained && onScreen) ? "贴住右缘" : "错位"));
                    };

                    foreach (int w in widths)
                    {
                        form.Size = new Size(w, 800);
                        check("宽度 " + w, w);
                    }

                    // Maximising switches the frame padding off, which changes the header
                    // width by a couple of pixels; restoring must not leave the buttons
                    // stranded at the old position either.
                    try
                    {
                        form.WindowState = FormWindowState.Maximized;
                        Application.DoEvents();
                        check("最大化", 0);
                        form.WindowState = FormWindowState.Normal;
                        Application.DoEvents();
                        check("还原", 0);
                    }
                    catch (Exception ex)
                    {
                        detail.AppendLine("  [SKIP] 最大化检查跳过: " + ex.Message);
                    }
                }
                form.Close();
            };

            Application.Run(form);

            sb.Append(detail);
            sb.AppendLine();
            sb.AppendLine("失败项 : " + failures + " / " + checks);
            sb.AppendLine(failures == 0 ? "结果   : 全部通过" : "结果   : 存在错位");

            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "layouttest.log");
            try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch { }
            Console.Write(sb.ToString());
            return failures == 0 ? 0 : 1;
        }

        /// <summary>
        /// Regression check for the add/edit connection dialog. Switching the protocol
        /// dropdown is the exact path a user takes when adding a Linux host; it swaps
        /// three overlapping cards, so a bad index or a null field used to throw.
        /// Also verifies the initial RDP card set and the SSH save path.
        /// </summary>
        private static void RunDialogTest()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("RemoteHub 连接对话框协议切换自检  " + DateTime.Now.ToString("s"));
            sb.AppendLine();
            s_quietErrors = true;
            s_testErrors = sb;
            int failures = 0;
            try
            {
                ConnectionInfo c = new ConnectionInfo();
                ConnectionDialog d = new ConnectionDialog(c, new List<string>(), true);
                sb.AppendLine("[OK  ] 构造新建连接对话框");

                object sel = GetField(d, "_protocol");
                object display = GetField(d, "_displayCard");
                object advanced = GetField(d, "_advancedCard");
                object ssh = GetField(d, "_sshCard");
                object port = GetField(d, "_port");
                object host = GetField(d, "_host");
                if (sel == null || display == null || advanced == null || ssh == null || port == null || host == null)
                    throw new Exception("无法读取对话框字段");
                PropertyInfo idx = sel.GetType().GetProperty("SelectedIndex");
                Func<object, bool> vis = delegate(object o)
                {
                    return (bool)o.GetType().GetProperty("Visible").GetValue(o, null);
                };

                d.Show();
                d.Activate();
                Application.DoEvents();
                sb.AppendLine("[OK  ] 显示对话框");

                sb.AppendLine("初始: 协议=" + idx.GetValue(sel, null) +
                    " 显示卡=" + vis(display) + " 高级卡=" + vis(advanced) + " SSH卡=" + vis(ssh));
                if (vis(ssh) || !vis(display) || !vis(advanced))
                { failures++; sb.AppendLine("[FAIL] 新建 RDP 连接初始卡片状态错误"); }

                idx.SetValue(sel, 1, null);   // 选择 SSH / Linux
                Application.DoEvents();
                sb.AppendLine("选 SSH: 显示卡=" + vis(display) + " 高级卡=" + vis(advanced) +
                    " SSH卡=" + vis(ssh) + " 端口=" + GetInt(port, "Value"));
                if (!vis(ssh) || vis(display) || vis(advanced))
                { failures++; sb.AppendLine("[FAIL] 选 SSH 后卡片未正确切换"); }

                idx.SetValue(sel, 0, null);   // 切回 RDP
                Application.DoEvents();
                sb.AppendLine("回 RDP: 显示卡=" + vis(display) + " 高级卡=" + vis(advanced) +
                    " SSH卡=" + vis(ssh) + " 端口=" + GetInt(port, "Value"));
                if (vis(ssh) || !vis(display) || !vis(advanced))
                { failures++; sb.AppendLine("[FAIL] 切回 RDP 后卡片未正确切换"); }

                // Real mouse path: open the drop-down through the control's own
                // ShowPopup(), then click the SSH item with a genuine mouse event.
                // This exercises ToolStripDropDown.OnMouseUp -> HandleItemClick ->
                // OnItemClicked -> SetVisibleCore, exactly the path that used to
                // throw ObjectDisposedException when the menu disposed itself.
                typeof(RhSelect).GetMethod("ShowPopup",
                    BindingFlags.Instance | BindingFlags.NonPublic).Invoke(sel, null);
                Application.DoEvents();
                object menuObj = sel.GetType().GetField("_menu",
                    BindingFlags.Instance | BindingFlags.NonPublic).GetValue(sel);
                ContextMenuStrip menu = menuObj as ContextMenuStrip;
                if (menu == null || menu.Items.Count < 2)
                {
                    failures++;
                    sb.AppendLine("[FAIL] 下拉菜单未打开");
                }
                else
                {
                    menu.PerformLayout();
                    Application.DoEvents();
                    Rectangle itemBounds = menu.Items[1].Bounds;
                    Point screen = menu.PointToScreen(new Point(
                        itemBounds.Left + Math.Max(4, itemBounds.Width / 2),
                        itemBounds.Top + Math.Max(4, itemBounds.Height / 2)));
                    SetCursorPos(screen.X, screen.Y);
                    mouse_event(MouseLeftDown, 0, 0, 0, UIntPtr.Zero);
                    mouse_event(MouseLeftUp, 0, 0, 0, UIntPtr.Zero);
                    Application.DoEvents();
                    Application.DoEvents();
                    Application.DoEvents();
                }
                sb.AppendLine("鼠标选 SSH: 协议=" + idx.GetValue(sel, null) +
                    " SSH卡=" + vis(ssh) + " 端口=" + GetInt(port, "Value"));
                if ((int)idx.GetValue(sel, null) != 1 || !vis(ssh))
                { failures++; sb.AppendLine("[FAIL] 下拉菜单选择 SSH 未生效"); }

                // Save path in SSH mode (ValidateAndFill must not throw either).
                idx.SetValue(sel, 1, null);
                Application.DoEvents();
                host.GetType().GetProperty("Text").SetValue(host, "192.168.1.10", null);
                typeof(ConnectionDialog)
                    .GetMethod("ValidateAndFill", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(d, null);
                ConnectionInfo result = (ConnectionInfo)typeof(ConnectionDialog)
                    .GetProperty("Result").GetValue(d, null);
                sb.AppendLine("保存: Protocol=" + result.Protocol + " Port=" + result.Port +
                    " Host=" + result.Host);
                if (!result.IsSsh || result.Port != 22)
                { failures++; sb.AppendLine("[FAIL] SSH 保存结果不正确"); }

                d.Close();
                d.Dispose();
                sb.AppendLine("[OK  ] 协议双向切换与保存完成");
            }
            catch (Exception ex)
            {
                failures++;
                sb.AppendLine("[FAIL] 异常：" + ex);
            }
            if (sb.ToString().IndexOf("UI-EX:", StringComparison.Ordinal) >= 0)
            { failures++; sb.AppendLine("[FAIL] UI 线程出现未处理异常（见上方 UI-EX）"); }
            sb.AppendLine();
            sb.AppendLine("失败项 : " + failures);
            sb.AppendLine(failures == 0 ? "结果   : 全部通过" : "结果   : 存在失败");
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "dialogtest.log");
            try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch { }
            Console.Write(sb.ToString());
            Environment.ExitCode = failures == 0 ? 0 : 1;
        }

        private static object GetField(object target, string name)
        {
            FieldInfo fi = target.GetType().GetField(name,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            return fi == null ? null : fi.GetValue(target);
        }

        /// <summary>
        /// UI level regression check for the Linux file rail. It drives the real
        /// widget: the listing is loaded from a real SFTP server, folders are
        /// opened the way a double click does it, and every step has to keep
        /// the address bar - and therefore the upload target - on the folder
        /// that is really open.
        /// Same RH_SSH_* environment variables as --sshtest.
        /// </summary>
        private static void RunSshUiTest()
        {
            StringBuilder sb = new StringBuilder();
            bool ok = true;
            sb.AppendLine("RemoteHub SSH 文件列表 UI 自检");
            sb.AppendLine("时间   : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

            ConnectionInfo c = new ConnectionInfo();
            c.Protocol = "SSH";
            c.Host = Environment.GetEnvironmentVariable("RH_SSH_HOST") ?? "127.0.0.1";
            int port;
            c.Port = int.TryParse(Environment.GetEnvironmentVariable("RH_SSH_PORT"), out port) && port > 0
                ? port : 22;
            c.UserName = Environment.GetEnvironmentVariable("RH_SSH_USER") ?? "ops";
            c.Password = Environment.GetEnvironmentVariable("RH_SSH_PASSWORD") ?? "";
            c.KeyFile = Environment.GetEnvironmentVariable("RH_SSH_KEY") ?? "";
            c.Name = c.Host;
            sb.AppendLine("目标   : " + c.UserName + "@" + c.Host + ":" + c.Port);
            sb.AppendLine();

            SshFileManager fm = null;
            try
            {
                fm = new SshFileManager(c, true);
                fm.TopLevel = true;
                fm.Show();
                Application.DoEvents();
                fm.EnsureRemoteLoaded();

                ListView lv = GetField(fm, "_remoteList") as ListView;
                if (lv == null)
                {
                    sb.AppendLine("失败：找不到远程文件列表控件");
                    ok = false;
                }
                else
                {
                    if (!WaitFor(delegate { return lv.Items.Count > 1; }, 40000))
                    {
                        sb.AppendLine("失败：首次列目录超时，列表项 " + lv.Items.Count);
                        ok = false;
                    }
                    else
                    {
                        string root = CurrentRemoteDir(fm);
                        sb.AppendLine("[1] 首次列目录 = " + root + "  ·  " + lv.Items.Count + " 项");
                        ok = CheckRowPaths(lv, root, sb) && ok;

                        // Open two folder levels, exactly like a double click.
                        for (int level = 1; level <= 2; level++)
                        {
                            int idx = FirstFolderRow(lv);
                            if (idx < 0)
                            {
                                sb.AppendLine("  第 " + level + " 层没有子目录，跳过");
                                break;
                            }
                            string before = CurrentRemoteDir(fm);
                            if (!DoubleClickRow(lv, idx))
                            {
                                sb.AppendLine("  第 " + level + " 层无法触发双击");
                                ok = false;
                                break;
                            }
                            WaitFor(delegate { return CurrentRemoteDir(fm) != before; }, 20000);
                            string after = CurrentRemoteDir(fm);
                            bool moved = after != before && after.StartsWith(before, StringComparison.Ordinal);
                            sb.AppendLine("[" + (level + 1) + "] 双击进入第 " + level + " 层: " +
                                          before + " -> " + after +
                                          (moved ? "  OK" : "  失败：路径没有跟随"));
                            if (!moved) { ok = false; break; }
                            // The listing is rebuilt asynchronously - wait for it
                            // before the next double click reads a stale row.
                            WaitFor(delegate { return AllRowsUnder(lv, after); }, 20000);
                            ok = CheckRowPaths(lv, after, sb) && ok;
                        }

                        // A request that arrives while a listing is running must
                        // not be dropped: it has to be replayed afterwards.
                        string queued = "..";
                        MethodInfo load = typeof(SshFileManager).GetMethod("LoadRemote",
                            BindingFlags.Instance | BindingFlags.NonPublic, null,
                            new Type[] { typeof(string), typeof(bool) }, null);
                        if (load != null && root != queued)
                        {
                            load.Invoke(fm, new object[] { root, false });
                            load.Invoke(fm, new object[] { queued, false });
                            bool replayed = WaitFor(delegate
                            {
                                return CurrentRemoteDir(fm) == queued;
                            }, 20000);
                            sb.AppendLine("[4] 列目录进行中再请求（应排队补跑）: 目标 " + queued +
                                          "  " + (replayed ? "OK" : "失败：请求被丢弃"));
                            if (!replayed) ok = false;
                            WaitFor(delegate { return AllRowsUnder(lv, queued); }, 20000);
                        }
                        else
                        {
                            sb.AppendLine("[4] 跳过排队验证");
                        }

                        // The upload target is the folder that is open now.
                        string now = CurrentRemoteDir(fm);
                        sb.AppendLine("[5] 当前上传目标 = " + now);
                        if (string.IsNullOrEmpty(now) || !now.StartsWith("/", StringComparison.Ordinal))
                        {
                            sb.AppendLine("  失败：上传目标不是绝对路径");
                            ok = false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("UI 自检异常：" + ex);
                ok = false;
            }
            finally
            {
                if (fm != null)
                {
                    try { fm.Close(); }
                    catch { }
                    try { fm.Dispose(); }
                    catch { }
                }
            }

            sb.AppendLine();
            sb.AppendLine("结果: " + (ok ? "全部通过" : "存在失败项"));
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sshuitest.log");
            try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch { }
            Console.WriteLine(sb.ToString());
            if (!ok) Environment.ExitCode = 1;
        }

        /// <summary>
        /// UI level check for the merged shell: a Linux host has to open as a TAB of
        /// the main window (terminal + file rail inside that tab), never as a second
        /// window, re-opening the same host must reuse the tab, and closing the tab
        /// has to tear the shell down. Same RH_SSH_* variables as --sshtest.
        /// </summary>
        private static void RunUnifiedTabTest()
        {
            StringBuilder sb = new StringBuilder();
            bool ok = true;
            sb.AppendLine("RemoteHub 统一标签页自检（Windows 远程 + SSH 同一窗口）");
            sb.AppendLine("时间   : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

            ConnectionInfo c = new ConnectionInfo();
            c.Protocol = "SSH";
            c.Host = Environment.GetEnvironmentVariable("RH_SSH_HOST") ?? "127.0.0.1";
            int port;
            c.Port = int.TryParse(Environment.GetEnvironmentVariable("RH_SSH_PORT"), out port) && port > 0
                ? port : 22;
            c.UserName = Environment.GetEnvironmentVariable("RH_SSH_USER") ?? "ops";
            c.Password = Environment.GetEnvironmentVariable("RH_SSH_PASSWORD") ?? "";
            c.KeyFile = Environment.GetEnvironmentVariable("RH_SSH_KEY") ?? "";
            c.Name = c.Host;
            sb.AppendLine("目标   : " + c.UserName + "@" + c.Host + ":" + c.Port);
            sb.AppendLine();

            MainForm form = null;
            SshWorkbench wb = null;
            try
            {
                form = new MainForm();
                form.Show();
                WaitFor(delegate { return form.Visible; }, 5000);
                for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(40); }

                MethodInfo open = typeof(MainForm).GetMethod("OpenSshManager",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (open == null)
                {
                    sb.AppendLine("失败：找不到 OpenSshManager");
                    ok = false;
                }
                else
                {
                    open.Invoke(form, new object[] { c });
                    for (int i = 0; i < 40; i++) { Application.DoEvents(); Thread.Sleep(40); }

                    TabControl tabs = GetField(form, "_tabs") as TabControl;
                    int tabCount = tabs == null ? -1 : tabs.TabPages.Count;
                    sb.AppendLine("[1] 打开 SSH 主机后主窗口标签数 = " + tabCount +
                                  (tabCount == 1 ? "  OK" : "  失败：期望 1"));
                    if (tabCount != 1) ok = false;

                    int topLevel = 0;
                    foreach (Form f in Application.OpenForms)
                    {
                        // Application.OpenForms also lists embedded (TopLevel=false)
                        // forms, so count only genuine windows: no parent control.
                        if (!(f is SshWorkbench)) continue;
                        if (f.TopLevel && f.Parent == null && f.Visible) topLevel++;
                    }
                    sb.AppendLine("[2] 独立的 SSH 窗口数量 = " + topLevel +
                                  (topLevel == 0 ? "  OK（已并入主窗口标签）" : "  失败：仍在另开窗口"));
                    if (topLevel != 0) ok = false;

                    if (tabs != null && tabs.TabPages.Count > 0)
                    {
                        TabPage page = tabs.TabPages[0];
                        foreach (Control ctl in page.Controls)
                            if (ctl is SshWorkbench) { wb = (SshWorkbench)ctl; break; }
                        bool embedded = wb != null && wb.Parent == page && wb.Visible && wb.Width > 300;
                        sb.AppendLine("[3] SSH 工作台嵌入标签页 = " + embedded +
                                      (wb == null ? "" : "（" + wb.Width + "×" + wb.Height + "）") +
                                      (embedded ? "  OK" : "  失败：没有嵌进标签页"));
                        if (!embedded) ok = false;

                        // Default layout must put the Linux file rail BELOW the
                        // terminal, and 「切换布局」 must still flip both ways
                        // without blowing up SplitterDistance.
                        SplitContainer sp = wb == null ? null : (SplitContainer)GetField(wb, "_split");
                        bool below = sp != null && sp.Orientation == Orientation.Horizontal;
                        sb.AppendLine("[3b] 默认布局 = " +
                                      (sp == null ? "找不到分栏"
                                       : (below ? "终端在上 / 文件在下" : "左右并排")) +
                                      (below ? "  OK" : "  失败：默认应把文件放下方"));
                        if (!below) ok = false;
                        if (wb != null && sp != null)
                        {
                            bool flipped = false;
                            try
                            {
                                MethodInfo tg = typeof(SshWorkbench).GetMethod("ToggleLayout",
                                    BindingFlags.Instance | BindingFlags.NonPublic);
                                tg.Invoke(wb, null);
                                Application.DoEvents();
                                bool left = sp.Orientation == Orientation.Vertical;
                                tg.Invoke(wb, null);
                                Application.DoEvents();
                                bool back = sp.Orientation == Orientation.Horizontal;
                                flipped = left && back;
                                sb.AppendLine("[3c] 切换布局 文件在左 = " + left +
                                              " · 切回下方 = " + back +
                                              (flipped ? "  OK" : "  失败"));
                            }
                            catch (Exception ex)
                            {
                                sb.AppendLine("[3c] 切换布局异常：" + ex.Message);
                            }
                            if (!flipped) ok = false;
                        }
                    }

                    bool alive = wb != null && WaitFor(delegate { return wb.IsAlive; }, 30000);
                    sb.AppendLine("[4] 标签内终端已启动 = " + alive + (alive ? "  OK" : "  失败"));
                    if (!alive) ok = false;

                    // Reading the screen grid proves the shell really painted, not
                    // just that the child process is alive.
                    VtTerminal term = wb == null ? null : (VtTerminal)GetField(wb, "_term");
                    int glyphs = 0;
                    bool painted = term != null && WaitFor(delegate
                    {
                        glyphs = TerminalGlyphCount(term);
                        return glyphs > 0;
                    }, 25000);
                    sb.AppendLine("[5] 终端屏幕字符数 = " + glyphs +
                                  (painted ? "  OK" : "  失败：终端空白（输出没被渲染）"));
                    if (!painted) ok = false;

                    ListView lv = null;
                    object files = wb == null ? null : GetField(wb, "_files");
                    if (files != null) lv = GetField(files, "_remoteList") as ListView;
                    bool listed = lv != null && WaitFor(delegate { return lv.Items.Count > 1; }, 40000);
                    sb.AppendLine("[6] 标签内 Linux 文件列表 = " +
                                  (lv == null ? "找不到控件" : lv.Items.Count + " 项") +
                                  (listed ? "  OK" : "  失败"));
                    if (!listed) ok = false;

                    // Wait for the shell itself: the auto-typed password has to be
                    // accepted and the prompt has to appear on screen.
                    bool loggedIn = term != null && WaitFor(delegate
                    {
                        glyphs = TerminalGlyphCount(term);
                        object sent = GetField(term, "_autoPasswordSent");
                        return glyphs > 40 || (sent is bool && (bool)sent && glyphs > 30);
                    }, 25000);
                    bool autoPwd = term != null && GetField(term, "_autoPasswordSent") is bool &&
                                   (bool)GetField(term, "_autoPasswordSent");
                    sb.AppendLine("[7] 自动填入密码 = " + autoPwd + "  ·  屏幕字符数 = " + glyphs +
                                  (loggedIn ? "  OK" : "  失败：停在密码提示"));
                    if (!loggedIn) ok = false;

                    // Visual proof for the operator: whole main window, one tab strip.
                    for (int i = 0; i < 25; i++) { Application.DoEvents(); Thread.Sleep(40); }
                    try
                    {
                        CaptureWindow(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                            "unified-tab.png"), form);
                    }
                    catch (Exception ex) { Log("UNIFIED-SHOT", ex); }

                    open.Invoke(form, new object[] { c });
                    for (int i = 0; i < 15; i++) { Application.DoEvents(); Thread.Sleep(40); }
                    int again = tabs == null ? -1 : tabs.TabPages.Count;
                    sb.AppendLine("[8] 再次打开同一主机 标签数 = " + again +
                                  (again == 1 ? "  OK（复用原标签）" : "  失败：重复开了标签"));
                    if (again != 1) ok = false;

                    MethodInfo close = typeof(MainForm).GetMethod("CloseCurrentTab",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    if (close != null) close.Invoke(form, null);
                    for (int i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(40); }
                    int after = tabs == null ? -1 : tabs.TabPages.Count;
                    bool stopped = wb == null || !wb.IsAlive;
                    sb.AppendLine("[9] 关闭标签后 标签数 = " + after + "  ·  终端已停止 = " + stopped +
                                  ((after == 0 && stopped) ? "  OK" : "  失败：会话未回收"));
                    if (after != 0 || !stopped) ok = false;

                    // The whole point of the merge: one strip, both kinds of tab.
                    // The RDP tab points at this machine, so the handshake fails
                    // quickly; only the structure (tab + ActiveX control) matters.
                    ConnectionInfo rdp = new ConnectionInfo();
                    rdp.Protocol = "RDP";
                    rdp.Host = "127.0.0.1";
                    rdp.Port = 3389;
                    rdp.Name = "Windows 服务器";
                    MethodInfo openConn = typeof(MainForm).GetMethod("OpenConnection",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    openConn.Invoke(form, new object[] { rdp });
                    for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(40); }
                    open.Invoke(form, new object[] { c });
                    for (int i = 0; i < 30; i++) { Application.DoEvents(); Thread.Sleep(40); }

                    bool hasSsh = false, hasRdp = false;
                    int mixed = tabs == null ? -1 : tabs.TabPages.Count;
                    if (tabs != null)
                        foreach (TabPage p in tabs.TabPages)
                            foreach (Control ctl in p.Controls)
                            {
                                if (ctl is SshWorkbench) hasSsh = true;
                                if (ctl is RdpHost) hasRdp = true;
                            }
                    bool coexist = mixed == 2 && hasSsh && hasRdp;
                    sb.AppendLine("[10] 同一标签栏并存 标签数 = " + mixed +
                                  "  ·  SSH 标签 = " + hasSsh + "  ·  RDP 标签 = " + hasRdp +
                                  (coexist ? "  OK" : "  失败：两类会话没有并到一排标签里"));
                    if (!coexist) ok = false;

                    // Let the freshly re-opened shell finish logging in so the
                    // proof screenshot shows a usable terminal, not a blank one.
                    SshWorkbench wb2 = null;
                    if (tabs != null)
                        foreach (TabPage p in tabs.TabPages)
                            foreach (Control ctl in p.Controls)
                                if (ctl is SshWorkbench) wb2 = (SshWorkbench)ctl;
                    VtTerminal term2 = wb2 == null ? null : (VtTerminal)GetField(wb2, "_term");
                    if (term2 != null)
                        WaitFor(delegate { return TerminalGlyphCount(term2) > 40; }, 25000);

                    try
                    {
                        CaptureWindow(Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                            "unified-mixed.png"), form);
                    }
                    catch (Exception ex) { Log("UNIFIED-SHOT", ex); }

                    MethodInfo closeAll = typeof(MainForm).GetMethod("CloseAllTabs",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    if (closeAll != null) closeAll.Invoke(form, null);
                    for (int i = 0; i < 25; i++) { Application.DoEvents(); Thread.Sleep(40); }
                    int none = tabs == null ? -1 : tabs.TabPages.Count;
                    sb.AppendLine("[11] 关闭全部标签后 标签数 = " + none +
                                  (none == 0 ? "  OK" : "  失败"));
                    if (none != 0) ok = false;

                    // Let the sftp child finish exiting so the check is not flaky.
                    Thread.Sleep(800);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("自检异常：" + ex);
                ok = false;
            }
            finally
            {
                if (form != null)
                {
                    try { form.Close(); } catch { }
                    try { form.Dispose(); } catch { }
                }
            }

            sb.AppendLine();
            sb.AppendLine("结果: " + (ok ? "全部通过" : "存在失败项"));
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "unifiedtest.log");
            try { File.WriteAllText(path, sb.ToString(), Encoding.UTF8); } catch { }
            Console.WriteLine(sb.ToString());
            if (!ok) Environment.ExitCode = 1;
        }

        /// <summary>Number of non-blank glyphs in the terminal screen grid.</summary>
        private static int TerminalGlyphCount(VtTerminal term)
        {
            Array screen = GetField(term, "_screen") as Array;
            if (screen == null) return 0;
            int n = 0;
            foreach (object row in screen)
            {
                Array cells = row as Array;
                if (cells == null) continue;
                foreach (object cell in cells)
                {
                    if (cell == null) continue;
                    FieldInfo ch = cell.GetType().GetField("Ch");
                    if (ch == null) continue;
                    char c = (char)ch.GetValue(cell);
                    if (c != ' ' && c != '\0') n++;
                }
            }
            return n;
        }

        private static string CurrentRemoteDir(SshFileManager fm)
        {
            object v = GetField(fm, "_remoteDir");
            return v == null ? "" : v.ToString();
        }

        /// <summary>Index of the first folder row (the ".." row does not count).</summary>
        private static int FirstFolderRow(ListView lv)
        {
            for (int i = 0; i < lv.Items.Count; i++)
            {
                object tag = lv.Items[i].Tag;
                if (tag == null) continue;
                FieldInfo fi = tag.GetType().GetField("IsDirectory",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                FieldInfo nf = tag.GetType().GetField("Name",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (fi == null || nf == null) continue;
                bool dir = fi.GetValue(tag) is bool && (bool)fi.GetValue(tag);
                string name = nf.GetValue(tag) as string;
                if (dir && name != "..") return i;
            }
            return -1;
        }

        /// <summary>Fire the real DoubleClick handler of the list.</summary>
        private static bool DoubleClickRow(ListView lv, int index)
        {
            try
            {
                lv.Items[index].Selected = true;
                lv.Items[index].Focused = true;
                lv.FocusedItem = lv.Items[index];
            }
            catch { }
            MethodInfo m = typeof(ListView).GetMethod("OnDoubleClick",
                BindingFlags.Instance | BindingFlags.NonPublic);
            if (m == null) return false;
            m.Invoke(lv, new object[] { EventArgs.Empty });
            return true;
        }

        /// <summary>Every row must carry an absolute path inside the open folder.</summary>
        private static bool CheckRowPaths(ListView lv, string current, StringBuilder sb)
        {
            bool ok = true;
            int checkedRows = 0;
            for (int i = 0; i < lv.Items.Count; i++)
            {
                object tag = lv.Items[i].Tag;
                if (tag == null) continue;
                FieldInfo rf = tag.GetType().GetField("RemotePath",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                FieldInfo nf = tag.GetType().GetField("Name",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (rf == null) continue;
                string rp = rf.GetValue(tag) as string;
                string name = nf == null ? "" : nf.GetValue(tag) as string;
                if (string.IsNullOrEmpty(rp)) continue;
                // The ".." row points at the parent folder by design.
                if (name == "..") continue;
                checkedRows++;
                if (!rp.StartsWith(current, StringComparison.Ordinal))
                {
                    sb.AppendLine("  失败：条目路径 " + rp + " 不在当前目录 " + current + " 下");
                    ok = false;
                }
            }
            sb.AppendLine("  条目路径校验: " + checkedRows + " 项  " + (ok ? "OK" : "失败"));
            return ok;
        }

        /// <summary>True when the visible listing already belongs to that folder.</summary>
        private static bool AllRowsUnder(ListView lv, string current)
        {
            if (lv == null || string.IsNullOrEmpty(current)) return false;
            int rows = 0;
            for (int i = 0; i < lv.Items.Count; i++)
            {
                object tag = lv.Items[i].Tag;
                if (tag == null) continue;
                FieldInfo rf = tag.GetType().GetField("RemotePath",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                FieldInfo nf = tag.GetType().GetField("Name",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (rf == null) continue;
                string rp = rf.GetValue(tag) as string;
                string name = nf == null ? "" : nf.GetValue(tag) as string;
                if (string.IsNullOrEmpty(rp) || name == "..") continue;
                rows++;
                if (!rp.StartsWith(current, StringComparison.Ordinal)) return false;
            }
            return rows > 0;
        }

        /// <summary>Pump the message loop until the condition is true.</summary>
        private static bool WaitFor(Func<bool> condition, int timeoutMs)
        {
            DateTime until = DateTime.Now.AddMilliseconds(timeoutMs);
            while (DateTime.Now < until)
            {
                Application.DoEvents();
                if (condition()) return true;
                System.Threading.Thread.Sleep(40);
            }
            Application.DoEvents();
            return condition();
        }

        private static int GetInt(object target, string property)
        {
            PropertyInfo pi = target.GetType().GetProperty(property,
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (pi == null) return -1;
            object v = pi.GetValue(target, null);
            return v is int ? (int)v : -1;
        }

        /// <summary>
        /// Hidden preview mode: open the real UI, optionally a dialog, capture the window
        /// to a PNG and exit. Used to verify the visual design on the target machine.
        /// </summary>
        /// <summary>Preview-only: render the command palette so it can be eyeballed in a PNG.</summary>
        private static void RunPaletteShot(string path)
        {
            string full = Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            MainForm owner = new MainForm();
            owner.Shown += delegate
            {
                CommandPalette p = owner.BuildPalette();
                // 截图期间窗口可能被抢焦点，这里必须关掉「失活即收起」，否则会截到空图。
                p.CloseOnDeactivate = false;
                p.Show(owner);
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 900 };
                t.Tick += delegate
                {
                    t.Stop();
                    CaptureWindow(full, p);
                    p.Close();
                    owner.Close();
                };
                t.Start();
            };
            Application.Run(owner);
        }

        private static void RunScreenshot(string path, bool withDialog, bool openFirst, int width, int height)
        {
            string full = Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            if (withDialog)
            {
                // Show the add-connection dialog modally and capture the dialog itself.
                MainForm owner = new MainForm();
                owner.Shown += delegate
                {
                    ConnectionDialog d = new ConnectionDialog(new ConnectionInfo(), new List<string>(), true);
                    d.Shown += delegate
                    {
                        System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 1200 };
                        t.Tick += delegate
                        {
                            t.Stop();
                            CaptureWindow(full, d);
                            d.Close();
                        };
                        t.Start();
                    };
                    d.ShowDialog(owner);
                    owner.Close();
                };
                Application.Run(owner);
            }
            else
            {
                MainForm f = new MainForm();
                f.Shown += delegate
                {
                    if (openFirst) f.PreviewOpenFirstHost();
                    System.Windows.Forms.Timer t = new System.Windows.Forms.Timer
                    {
                        Interval = openFirst ? 3400 : 1100
                    };
                    t.Tick += delegate
                    {
                        t.Stop();
                        CaptureWindow(full, f);
                        f.Close();
                    };
                    t.Start();
                    // Resize after the window is already up, so the caption buttons have
                    // to re-anchor the way they do while the user drags the window edge.
                    if (width > 0 || height > 0)
                    {
                        System.Windows.Forms.Timer rt = new System.Windows.Forms.Timer { Interval = 500 };
                        rt.Tick += delegate
                        {
                            rt.Stop();
                            f.Size = new Size(width > 0 ? width : f.Size.Width,
                                              height > 0 ? height : f.Size.Height);
                        };
                        rt.Start();
                    }
                };
                Application.Run(f);
            }
        }

        /// <summary>Main window preview, optionally with the grid wall or the lock overlay.</summary>
        private static void RunMainShot(string path, bool grid)
        {
            string full = Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            MainForm f = new MainForm();
            f.Shown += delegate
            {
                if (grid) f.PreviewShowGrid();
                System.Windows.Forms.Timer t = new System.Windows.Forms.Timer
                {
                    Interval = grid ? 5000 : 1500
                };
                t.Tick += delegate { t.Stop(); CaptureWindow(full, f); f.Close(); };
                t.Start();
            };
            Application.Run(f);
        }

        /// <summary>Preview mode for the LAN scan dialog, filled with sample rows.</summary>
        private static void RunScanShot(string path)
        {
            string full = Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            MainForm owner = new MainForm();
            owner.Shown += delegate
            {
                LanScanDialog d = new LanScanDialog();
                d.UseSamples();
                d.Shown += delegate
                {
                    System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 1200 };
                    t.Tick += delegate { t.Stop(); CaptureWindow(full, d); d.Close(); };
                    t.Start();
                };
                d.ShowDialog(owner);
                owner.Close();
            };
            Application.Run(owner);
        }

        /// <summary>Preview mode for the file-sharing dialog.</summary>
        private static void RunTransferShot(string path)
        {
            string full = Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            MainForm owner = new MainForm();
            owner.Shown += delegate
            {
                FileTransferDialog d = new FileTransferDialog(null,
                    ConnectionStore.DefaultTransferFolder, "磁盘映射=开 / 剪贴板=开");
                d.Shown += delegate
                {
                    System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 1200 };
                    t.Tick += delegate { t.Stop(); CaptureWindow(full, d); d.Close(); };
                    t.Start();
                };
                d.ShowDialog(owner);
                owner.Close();
            };
            Application.Run(owner);
        }

        /// <summary>Preview mode for the session-history dialog, filled with sample rows.</summary>
        private static void RunHistoryShot(string path)
        {
            string full = Path.IsPathRooted(path)
                ? path
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, path);
            MainForm owner = new MainForm();
            owner.Shown += delegate
            {
                SessionHistoryDialog d = new SessionHistoryDialog();
                d.UseSamples();
                d.Shown += delegate
                {
                    System.Windows.Forms.Timer t = new System.Windows.Forms.Timer { Interval = 1000 };
                    t.Tick += delegate { t.Stop(); CaptureWindow(full, d); d.Close(); };
                    t.Start();
                };
                d.ShowDialog(owner);
                owner.Close();
            };
            Application.Run(owner);
        }

        private static void CaptureWindow(string path, Form f)
        {
            Rectangle r = f.Bounds;
            // Form.Bounds contains DWM's translucent resize border / shadow, so
            // CopyFromScreen would also capture desktop icons and the taskbar
            // behind it as stray slivers of text along the right/bottom edges.
            try
            {
                RECT ext;
                if (DwmGetWindowAttribute(f.Handle, DWMWA_EXTENDED_FRAME_BOUNDS,
                        out ext, Marshal.SizeOf(typeof(RECT))) == 0)
                {
                    Rectangle visible = new Rectangle(ext.Left, ext.Top,
                        ext.Right - ext.Left, ext.Bottom - ext.Top);
                    if (visible.Width >= 200 && visible.Height >= 150) r = visible;
                }
            }
            catch { }
            using (Bitmap bmp = new Bitmap(r.Width, r.Height))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                    g.CopyFromScreen(r.Location, Point.Empty, r.Size);
                bmp.Save(path, ImageFormat.Png);
            }
        }

        /// <summary>
        /// RH_DEMO=1 swaps every screenshot input for fabricated data: the host
        /// list comes from ConnectionStore.CreateDemo(), RDP tabs never dial, and
        /// the SSH terminal shows a canned transcript. Published images therefore
        /// never carry a real address, account or host name.
        /// </summary>
        internal static bool DemoMode
        {
            get { return Environment.GetEnvironmentVariable("RH_DEMO") == "1"; }
        }

        internal static void Log(string tag, Exception ex)
        {
            try
            {
                string path = Path.Combine(Path.GetTempPath(), "RemoteHub-error.log");
                File.AppendAllText(path, DateTime.Now.ToString("s") + " [" + tag + "] " +
                    (ex == null ? "(no exception)" : ex.ToString()) + Environment.NewLine,
                    System.Text.Encoding.UTF8);
            }
            catch { }
        }
    }
}
