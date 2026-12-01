using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace RemoteHub
{
    /// <summary>
    /// One window per Linux host. The interactive SSH terminal and the remote
    /// file list are visible at the same time - no tab / view switching:
    ///
    ///   default   [ terminal over Linux files ] (files along the bottom)
    ///   toggled   [ Linux files | terminal ]    (files on the left)
    ///
    /// The file rail defaults to the bottom: a full-width row fits the three
    /// columns (name / size / modified) without squeezing them, and the terminal
    /// keeps the full window width for long command output. The splitter is
    /// draggable, so the operator decides how much room the file rail gets.
    /// Both halves share one ConnectionInfo, so no second login and no second
    /// window is ever needed.
    /// </summary>
    internal sealed class SshWorkbench : Form
    {
        private readonly ConnectionInfo _c;
        private readonly VtTerminal _term;
        private readonly SshFileManager _files;
        private readonly SplitContainer _split;
        private readonly Panel _header;
        private readonly Label _status;
        private readonly RhButton _btnLayout, _btnReconnect, _btnFontUp, _btnFontDown, _btnMore;
        private bool _layingOut;
        private bool _sideBySide;
        // An embedded Form never raises Shown, so the shell is launched through
        // StartSession() which the tab host calls once the page has been laid out.
        private bool _started;
        private bool _waitingHandle;

        public SshWorkbench(ConnectionInfo c)
        {
            _c = c.Clone();

            Text = "SSH 工作台 — " + _c.SshTarget;
            Font = Ui.NewF(9F);
            BackColor = Ui.CardAlt;
            ForeColor = Ui.Text;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(1120, 680);
            MinimumSize = new Size(900, 520);
            ShowInTaskbar = false;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }

            // ---- header -------------------------------------------------
            // 44px 会话头：终端徽标 + user@host :port + 两个标签 + 右侧操作。
            // 与设计稿 .ssh-h 一致；不再是「SSH 工作台 · 用户@主机 · 端口 22」一行长文。
            _header = new Panel();
            Panel header = _header;
            header.Dock = DockStyle.Top;
            header.Height = 44;
            header.BackColor = Ui.Panel;
            header.Paint += Header_Paint;

            _btnLayout = MakeHeaderButton("上下布局", UiIcon.Square, 92);
            _btnReconnect = MakeHeaderButton("重连", UiIcon.Refresh, 74);
            _btnFontUp = MakeHeaderButton("A+", UiIcon.None, 40);
            _btnFontDown = MakeHeaderButton("A-", UiIcon.None, 40);
            _btnMore = new RhButton { Text = "", Icon = UiIcon.More, Kind = RhButtonKind.Icon, Size = new Size(26, 26) };

            header.Controls.Add(_btnFontDown);
            header.Controls.Add(_btnFontUp);
            header.Controls.Add(_btnMore);
            header.Controls.Add(_btnReconnect);
            header.Controls.Add(_btnLayout);
            LayoutHeader();
            header.Resize += delegate { LayoutHeader(); };
            header.Layout += delegate { LayoutHeader(); };

            _btnLayout.Click += delegate { ToggleLayout(); };
            _btnReconnect.Click += delegate { ReconnectSession(); };
            _btnMore.Click += delegate { ShowMoreMenu(); };
            _btnFontUp.Click += delegate { _term.SetFontSize(_term.FontSize + 1F); _term.Focus(); };
            _btnFontDown.Click += delegate { _term.SetFontSize(_term.FontSize - 1F); _term.Focus(); };

            // ---- terminal -----------------------------------------------
            _term = new VtTerminal { Dock = DockStyle.Fill, Visible = true };
            _term.StatusChanged += delegate(string s)
            {
                try { SetStatus(s); }
                catch { }
            };

            // ---- always-visible Linux file rail -------------------------
            _files = new SshFileManager(_c, true);
            _files.TerminalRequested = delegate { _term.Focus(); };
            _files.StatusChanged = delegate(string s)
            {
                try { SetStatus(s); }
                catch { }
            };
            _files.TopLevel = false;
            _files.FormBorderStyle = FormBorderStyle.None;
            _files.Dock = DockStyle.Fill;
            _files.Visible = true;

            _split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterWidth = 6,
                BackColor = Ui.Border
            };
            _split.Panel1.BackColor = Ui.CardAlt;
            _split.Panel2.BackColor = Ui.CardAlt;
            _split.Panel1.Controls.Add(_files);
            _split.Panel2.Controls.Add(_term);

            // ---- footer -------------------------------------------------
            Panel footer = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 30,
                BackColor = Ui.StatusBar
            };
            _status = new Label
            {
                Dock = DockStyle.Fill,
                Text = "准备连接…",
                Font = Ui.NewF(8.5F),
                ForeColor = Ui.TextMuted,
                BackColor = Color.Transparent,
                Padding = new Padding(12, 0, 12, 0),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            footer.Controls.Add(_status);

            Controls.Add(_split);
            Controls.Add(header);
            Controls.Add(footer);

            Ui.ApplyTheme(this);
            // ApplyTheme touches every control including the embedded form; restore
            // the terminal canvas which owns its own dark palette.
            _term.BackColor = Color.FromArgb(22, 24, 31);
            _split.BackColor = Ui.Border;
            _split.Panel1.BackColor = Ui.CardAlt;
            _split.Panel2.BackColor = Ui.CardAlt;

            Shown += delegate { StartSession(); };
            FormClosing += delegate { try { _term.Stop(); } catch { } };
        }

        // ==================================================================
        // Session lifecycle (works both as a window and as an embedded tab)
        // ==================================================================

        /// <summary>True while the ssh.exe shell inside the terminal is alive.</summary>
        public bool IsAlive { get { return DemoScreen != null || (_term != null && _term.Running); } }

        /// <summary>
        /// Preview only. When set, the shell is never spawned: this exact text is
        /// painted into the terminal instead, so a screenshot can show a realistic
        /// session without exposing a real host's prompt or command history.
        /// </summary>
        public string DemoScreen { get; set; }

        /// <summary>Canned transcript for the demo/screenshot modes. Addresses come
        /// from RFC 5737 TEST-NET-1, account and host names are invented.</summary>
        public static string BuildDemoTranscript(string user, string hostName)
        {
            if (string.IsNullOrEmpty(user)) user = "ops";
            if (string.IsNullOrEmpty(hostName)) hostName = "build-01";
            return
                "Welcome to Ubuntu 24.04.1 LTS (GNU/Linux 6.8.0-45-generic x86_64)\r\n" +
                "\r\n" +
                " * Documentation:  https://help.ubuntu.com\r\n" +
                " * Support:        https://ubuntu.com/pro\r\n" +
                "\r\n" +
                "  System information as of Mon Dec  1 09:12:04 CST 2026\r\n" +
                "\r\n" +
                "  System load:  0.08               Processes:              182\r\n" +
                "  Usage of /:   38.4% of 78.12GB   Users logged in:        1\r\n" +
                "  Memory usage: 21%                IPv4 address for eth0: 192.0.2.40\r\n" +
                "  Swap usage:   0%\r\n" +
                "\r\n" +
                "Last login: Mon Dec  1 09:11:37 2026 from 192.0.2.3\r\n" +
                user + "@" + hostName + ":~$ ls -la\r\n" +
                "total 48\r\n" +
                "drwxr-x--- 12 " + user + " " + user + " 4096 Dec  1 09:02 .\r\n" +
                "drwxr-xr-x  3 root root 4096 Nov 12 10:20 ..\r\n" +
                "drwxr-xr-x  2 " + user + " " + user + " 4096 Nov 20 14:05 文档\r\n" +
                "drwxr-xr-x  5 " + user + " " + user + " 4096 Nov 28 16:41 项目\r\n" +
                "-rw-r--r--  1 " + user + " " + user + " 2311 Nov 30 11:08 README.md\r\n" +
                "drwxr-xr-x  3 " + user + " " + user + " 4096 Nov 30 18:22 logs\r\n" +
                user + "@" + hostName + ":~$ ";
        }

        /// <summary>
        /// Launch the shell and the first directory listing. Idempotent, and safe
        /// to call before the handle exists: the listing is deferred until the
        /// terminal has a real size.
        /// </summary>
        public void StartSession()
        {
            if (_started || IsDisposed) return;
            // Only launch the shell once the terminal really exists on screen:
            // a ConPTY started against a not-yet-created control loses its first
            // output burst (blank terminal, no password prompt).
            if (!IsHandleCreated)
            {
                if (_waitingHandle) return;
                _waitingHandle = true;
                HandleCreated += delegate { StartSession(); };
                return;
            }
            _started = true;
            LayoutHeader();
            ApplySplitLayout();
            if (!_term.IsHandleCreated) { try { _term.CreateControl(); } catch { } }
            SetStatus("终端与 Linux 文件列表同屏  ·  文件拖入列表=上传，拖出=下载  ·  拖动分隔条可调大小");
            if (DemoScreen != null)
            {
                // Demo mode: never spawn ssh.exe, just paint the canned screen.
                _term.ShowStaticText(DemoScreen);
            }
            else
            {
                _term.Start(_c);
            }
            _term.Focus();
            if (IsHandleCreated) BeginInvoke(new MethodInvoker(LoadFilesOnce));
            else HandleCreated += delegate { BeginInvoke(new MethodInvoker(LoadFilesOnce)); };
        }

        private void LoadFilesOnce()
        {
            // Queue the first listing until the window has painted. The SFTP
            // handshake is synchronous; doing it inline would freeze the whole
            // window (terminal included) until it finishes. A failure now only
            // updates the status bar, never a modal box.
            try { _files.EnsureRemoteLoaded(); }
            catch (Exception ex) { SetStatus("文件列表加载异常：" + ex.Message); }
        }

        /// <summary>Close the shell and drop the long-lived sftp session.</summary>
        public void StopSession()
        {
            try { _term.Stop(); } catch { }
            try { _files.DropConnection(); } catch { }
        }

        /// <summary>Hand keyboard focus to the terminal (used when its tab is selected).</summary>
        public void FocusTerminal()
        {
            if (_term == null || _term.IsDisposed) return;
            try { _term.Focus(); } catch { }
        }

        private RhButton MakeHeaderButton(string text, UiIcon icon, int width)
        {
            RhButton b = Dlg.Button(text, icon, RhButtonKind.Tool, width);
            b.Size = new Size(width, 26);
            // LayoutHeader() owns the position; an Anchor=Right here would fight
            // it as soon as the docked header changes width.
            b.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            return b;
        }

        private void LayoutHeader()
        {
            if (_header == null || _layingOut) return;
            _layingOut = true;
            try
            {
                int right = _header.Width - 12;
                if (_btnMore != null) { _btnMore.Location = new Point(right - 26, 9); right -= 30; }
                if (_btnReconnect != null) { _btnReconnect.Size = new Size(74, 26); _btnReconnect.Location = new Point(right - 74, 9); right -= 76; }
                if (_btnLayout != null) { _btnLayout.Size = new Size(92, 26); _btnLayout.Location = new Point(right - 92, 9); right -= 94; }
                // 字号按钮收进「更多」菜单（设计稿的会话头只有三个操作）。
                if (_btnFontUp != null) _btnFontUp.Visible = false;
                if (_btnFontDown != null) _btnFontDown.Visible = false;
                _header.Invalidate();
            }
            finally { _layingOut = false; }
        }

        /// <summary>会话头：终端徽标 · user@host :port · 协议与认证标签。</summary>
        private void Header_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (SolidBrush bg = new SolidBrush(Ui.Panel)) g.FillRectangle(bg, _header.ClientRectangle);

            Rectangle av = new Rectangle(12, (_header.Height - 24) / 2, 24, 24);
            using (SolidBrush b = new SolidBrush(Ui.SshSoft)) Ui.FillRound(g, b, av, 6);
            Ui.DrawIcon(g, UiIcon.Terminal, new Rectangle(av.Left + 6, av.Top + 6, 12, 12), Ui.Ssh, 1.7f);

            string user = string.IsNullOrEmpty(_c.UserName) ? "root" : _c.UserName;
            string title = user + "@" + _c.Host;
            Font tf = Ui.PxBold(11.5F);
            int x = av.Right + 8;
            int tw = TextRenderer.MeasureText(title, tf).Width;
            TextRenderer.DrawText(g, title, tf,
                new Rectangle(x, 0, tw + 4, _header.Height), Ui.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            x += tw + 2;
            string port = ":" + _c.Port;
            int pw = TextRenderer.MeasureText(port, Ui.PxMono(10.5F)).Width;
            TextRenderer.DrawText(g, port, Ui.PxMono(10.5F),
                new Rectangle(x, 0, pw + 3, _header.Height), Ui.Text3,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            x += pw + 10;

            int limit = (_btnLayout != null ? _btnLayout.Left : _header.Width) - 10;
            DrawTag(g, ref x, limit, "SSH", false);
            DrawTag(g, ref x, limit, string.IsNullOrEmpty(_c.KeyFile) ? "密码认证" : "密钥认证", true);

            using (Pen p = new Pen(Ui.Line))
                g.DrawLine(p, 0, _header.Height - 1, _header.Width, _header.Height - 1);
        }

        /// <summary>标签胶囊：中性标签只有描边，强调标签用青绿底。</summary>
        private static void DrawTag(Graphics g, ref int x, int limit, string text, bool accent)
        {
            Font f = Ui.Px(9.5F);
            int w = TextRenderer.MeasureText(text, f).Width + 12;
            if (x + w > limit) return;
            Rectangle r = new Rectangle(x, 12, w, 16);
            if (accent)
            {
                using (SolidBrush b = new SolidBrush(Ui.SshSoft)) Ui.FillRound(g, b, r, 4);
                using (Pen p = new Pen(Color.FromArgb(80, Ui.Ssh))) Ui.DrawRound(g, p, r, 4);
            }
            else
            {
                using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, r, 4);
            }
            TextRenderer.DrawText(g, text, f, r, accent ? Ui.Ssh : Ui.Text3,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            x = r.Right + 6;
        }

        private void ShowMoreMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip { Renderer = new UiToolStripRenderer(), Font = Ui.NewF(9F) };
            m.Items.Add("右终端 / 左文件", null, delegate { if (!_sideBySide) ToggleLayout(); });
            m.Items.Add("上终端 / 下文件", null, delegate { if (_sideBySide) ToggleLayout(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("放大字号", null, delegate { _term.SetFontSize(_term.FontSize + 1F); _term.Focus(); });
            m.Items.Add("缩小字号", null, delegate { _term.SetFontSize(_term.FontSize - 1F); _term.Focus(); });
            m.Items.Add("重置字号", null, delegate { _term.SetFontSize(10F); _term.Focus(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("清屏", null, delegate { try { _term.ClearScreen(); } catch { } });
            m.Show(_btnMore, new Point(0, _btnMore.Height + 4));
        }

        private void ToggleLayout()
        {
            _sideBySide = !_sideBySide;
            ApplySplitLayout();
            _term.Focus();
            SetStatus(_sideBySide
                ? "文件列表已移到右侧一栏  ·  拖动分隔条可调宽度"
                : "文件列表已移到下方一栏  ·  拖动分隔条可调高度");
        }

        private void ApplySplitLayout()
        {
            // SplitContainer validates SplitterDistance against Width/Height, so
            // min sizes can only be applied once the docked control has its real
            // size. At construction time it is still ~150px wide and setting a
            // 300px Panel2MinSize throws InvalidOperationException.
            Orientation ori = _sideBySide ? Orientation.Vertical : Orientation.Horizontal;
            int min1 = _sideBySide ? 220 : 180;
            int min2 = _sideBySide ? 300 : 150;

            // Park the splitter on the current lower bound first: a 300px width
            // may be illegal as a height when the orientation flips.
            try { _split.SplitterDistance = _split.Panel1MinSize; }
            catch { }
            if (_split.Orientation != ori)
            {
                try { _split.Orientation = ori; }
                catch { }
            }
            try { _split.Panel1MinSize = min1; }
            catch { }
            try { _split.Panel2MinSize = min2; }
            catch { }
            try { _split.FixedPanel = _sideBySide ? FixedPanel.Panel1 : FixedPanel.Panel2; }
            catch { }

            // 默认：终端在上、文件在下（设计稿 03 屏）。
            Put(_split.Panel1, _sideBySide ? (Control)_files : (Control)_term);
            Put(_split.Panel2, _sideBySide ? (Control)_term : (Control)_files);

            int span = _sideBySide ? _split.Width : _split.Height;
            int wanted;
            if (_sideBySide)
            {
                wanted = 300;                     // fixed left rail
            }
            else
            {
                // Bottom rail: 42% of the height, never below ~5 file rows.
                int rail = Math.Max(240, Math.Min(460, (int)(span * 0.48)));
                wanted = span - _split.SplitterWidth - rail;
            }
            int max = span - _split.SplitterWidth - _split.Panel2MinSize;
            if (max < _split.Panel1MinSize) max = _split.Panel1MinSize;
            wanted = Math.Max(_split.Panel1MinSize, Math.Min(wanted, max));
            try { _split.SplitterDistance = wanted; }
            catch { }
        }

        private static void Put(SplitterPanel panel, Control c)
        {
            if (c.Parent != panel)
            {
                if (c.Parent != null) c.Parent.Controls.Remove(c);
                panel.Controls.Add(c);
            }
            c.Dock = DockStyle.Fill;
            c.Visible = true;
        }

        /// <summary>Restart shell + file session (toolbar button and tab 「重连」).</summary>
        public void ReconnectSession()
        {
            _term.Stop();
            _term.ClearScreen();
            _term.Start(_c);
            _term.Focus();
            // The SFTP session may have died with the shell; rebuild it so the
            // file rail does not keep talking to a dead child process.
            try { _files.ReconnectRemote(); } catch { }
            _started = true;
            SetStatus("正在重新连接 " + _c.SshTarget);
        }

        private void SetStatus(string text)
        {
            if (_status != null && !_status.IsDisposed) _status.Text = text;
        }

        // ==================================================================
        // Compatibility hooks (screenshot self-tests / main window menu)
        // ==================================================================

        /// <summary>Show the file rail along the bottom (used by --shotsshfiles).</summary>
        public void ShowFilesView()
        {
            if (_sideBySide) { _sideBySide = false; ApplySplitLayout(); }
            _files.Focus();
        }

        /// <summary>Restore the default layout (files below) and focus the shell.</summary>
        public void ShowTerminalView()
        {
            if (_sideBySide) { _sideBySide = false; ApplySplitLayout(); }
            _term.Focus();
        }

        /// <summary>
        /// Screenshot-only: fill the file rail with sample rows instead of
        /// connecting to an SFTP server. Real connections are unaffected.
        /// </summary>
        public void UseDemoFiles() { _files.SetDemoMode(true); }
    }
}
