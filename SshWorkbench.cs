using System;
using System.Drawing;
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
        private readonly Label _title;
        private readonly Label _status;
        private readonly RhButton _btnLayout, _btnReconnect, _btnFontUp, _btnFontDown;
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
            _header = new Panel();
            Panel header = _header;
            header.Dock = DockStyle.Top;
            header.Height = 46;
            header.BackColor = Ui.Card;
            header.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(Ui.Border))
                    e.Graphics.DrawLine(p, 0, header.Height - 1, header.Width, header.Height - 1);
            };

            _title = new Label
            {
                Text = "SSH 工作台  ·  " + _c.SshTarget + "  ·  端口 " + _c.Port,
                Location = new Point(16, 12),
                Size = new Size(500, 24),
                Font = Ui.NewF(10F, FontStyle.Bold),
                ForeColor = Ui.Text,
                BackColor = Color.Transparent,
                AutoEllipsis = true
            };
            header.Controls.Add(_title);

            _btnLayout = MakeHeaderButton("切换布局", UiIcon.Grid, 96);
            _btnReconnect = MakeHeaderButton("重连", UiIcon.Refresh, 64);
            _btnFontUp = MakeHeaderButton("A+", UiIcon.None, 40);
            _btnFontDown = MakeHeaderButton("A-", UiIcon.None, 40);

            header.Controls.Add(_btnFontDown);
            header.Controls.Add(_btnFontUp);
            header.Controls.Add(_btnReconnect);
            header.Controls.Add(_btnLayout);
            LayoutHeader();
            header.Resize += delegate { LayoutHeader(); };
            header.Layout += delegate { LayoutHeader(); };

            _btnLayout.Click += delegate { ToggleLayout(); };
            _btnReconnect.Click += delegate { ReconnectSession(); };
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
        public bool IsAlive { get { return _term != null && _term.Running; } }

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
            _term.Start(_c);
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
            RhButton b = Dlg.Button(text, icon, RhButtonKind.Ghost, width);
            b.Size = new Size(width, 30);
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
                RhButton[] order = { _btnFontUp, _btnFontDown, _btnReconnect, _btnLayout };
                int right = _header.Width - 14;
                for (int i = 0; i < order.Length; i++)
                {
                    RhButton b = order[i];
                    if (b == null) continue;
                    if (i == 2) right -= 6;
                    Point p = new Point(right - b.Width, 8);
                    if (b.Location != p) b.Location = p;
                    right -= b.Width + 6;
                }
                int titleWidth = Math.Max(180, right - 16);
                if (_title != null && _title.Width != titleWidth)
                    _title.Width = titleWidth;
            }
            finally { _layingOut = false; }
        }

        // ==================================================================
        // Split layout
        // ==================================================================

        /// <summary>Default: files below. Toggled: files on the left.</summary>
        private void ToggleLayout()
        {
            _sideBySide = !_sideBySide;
            ApplySplitLayout();
            _term.Focus();
            SetStatus(_sideBySide
                ? "文件列表已移到左侧一栏  ·  拖动分隔条可调宽度"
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
                // Bottom rail: roughly 42% of the height, never below ~5 rows of
                // files (the rail carries a title row, an address bar and a
                // toolbar, so ~130px is chrome) and never so tall that the
                // terminal is squeezed.
                int rail = Math.Max(240, Math.Min(460, (int)(span * 0.42)));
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
