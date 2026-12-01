using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace RemoteHub
{
    /// <summary>
    /// SSH file manager. Two modes:
    ///
    ///  * standalone  - dual pane (left local / right Linux), its own header+footer
    ///  * compact     - one pane only (Linux), docked into SshWorkbench beside the
    ///                  terminal so the remote file list is always visible
    ///
    /// Files can be dragged in both directions:
    ///
    ///   local pane  ->  remote pane     upload
    ///   remote pane ->  local pane      download into the left pane's folder
    ///   Explorer    ->  remote pane     upload
    ///   remote pane ->  Explorer        download to the left pane, then shell copy
    ///   Explorer    ->  local pane      copy into the left pane's folder
    ///
    /// WinForms exposes CF_HDROP to Explorer natively, so no shell COM interfaces
    /// are needed. Remote files are downloaded before the drag starts so the
    /// drop target always receives real local paths.
    /// </summary>
    internal sealed class SshFileManager : Form
    {
        private sealed class RowInfo
        {
            public string Name = "";
            public bool IsDirectory;
            public string LocalPath = "";
            public string RemotePath = "";
        }

        private const string FmtSshInternal = "RemoteHub/SshInternal";
        private const string FmtLocalInternal = "RemoteHub/LocalInternal";

        private readonly ConnectionInfo _c;
        private readonly SshBackend _ssh;
        private readonly bool _compact;
        private string _localDir;
        private string _remoteDir;
        private ListView _localList, _remoteList;
        private TextBox _localPath, _remotePath;
        private Label _status;
        private bool _busy;
        private bool _remoteLoaded;
        private bool _demoMode;
        /// <summary>Folder asked for while a listing was still running. The load
        /// is replayed as soon as the running one finishes, so a double click
        /// during a slow listing is never silently dropped.</summary>
        private string _pendingDir;
        private bool _pendingShowDialog;

        private SplitContainer _split;
        private Panel _compactTitle;
        private RhButton _compactRefresh, _compactUp, _compactMore;
        private Panel _fileFoot;
        private readonly List<Rectangle> _crumbRects = new List<Rectangle>();
        private readonly List<string> _crumbPaths = new List<string>();
        private int _crumbHover = -1;
        private readonly List<RhButton> _compactTools = new List<RhButton>();

        /// <summary>When embedded in SshWorkbench, switch to its terminal view instead
        /// of launching an external console window.</summary>
        public Action TerminalRequested;

        /// <summary>Compact mode has no footer; mirror status text to the workbench.</summary>
        public Action<string> StatusChanged;

        public SshFileManager(ConnectionInfo c) : this(c, false) { }

        public SshFileManager(ConnectionInfo c, bool compact)
        {
            _compact = compact;
            _c = c;
            _ssh = new SshBackend(c);
            _localDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(_localDir) || !Directory.Exists(_localDir))
                _localDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _remoteDir = string.IsNullOrEmpty(c.RemotePath) ? "." : c.RemotePath;

            Text = "SSH 文件管理 — " + c.SshTarget;
            Font = Ui.NewF(9F);
            BackColor = Ui.CardAlt;
            ForeColor = Ui.Text;
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(980, 620);
            // As a docked child of the workbench this form must be free to shrink
            // to the width of the file rail; a 780px minimum would fight docking.
            MinimumSize = _compact ? new Size(0, 0) : new Size(780, 460);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }

            BuildUi();
            Ui.ApplyTheme(this);
            // ApplyTheme does not know about owner-drawn ListViews; keep our palette.
            _localList.BackColor = Ui.Surface;
            _remoteList.BackColor = Ui.Surface;
            _localList.ForeColor = Ui.Text;
            _remoteList.ForeColor = Ui.Text;

            LoadLocal();
            // When embedded in the SSH workbench this form is a child control and
            // its Shown event never fires, so the workbench calls EnsureRemoteLoaded
            // explicitly on startup.
            Shown += delegate { EnsureRemoteLoaded(); };
            // Always tear down the long-lived sftp session with the window,
            // otherwise the child process would outlive the workbench.
            Disposed += delegate { try { _ssh.DropSession(); } catch { } };
        }

        /// <summary>Load the remote listing once, whether shown standalone or embedded.</summary>
        public void EnsureRemoteLoaded()
        {
            if (_remoteLoaded) return;
            if (_demoMode) { LoadDemo(); return; }
            _remoteLoaded = true;
            if (!SshBackend.IsAvailable)
            {
                ShowLoadHint("（系统 OpenSSH 不可用，点「刷新」重试）");
                SetStatus(SshBackend.MissingMessage.Replace("\r\n", " "));
                return;
            }
            // First load is silent on purpose: a failed connection must never
            // put a modal dialog in front of the terminal, which stays usable.
            LoadRemote(false);
        }

        /// <summary>Leave a grey, non-actionable hint in the list (Tag stays null,
        /// so drag / selection helpers simply skip it).</summary>
        private void ShowLoadHint(string text)
        {
            _remoteList.BeginUpdate();
            _remoteList.Items.Clear();
            ListViewItem it = new ListViewItem(text);
            it.ForeColor = Ui.TextMuted;
            it.Tag = null;
            _remoteList.Items.Add(it);
            _remoteList.EndUpdate();
        }

        /// <summary>Reload the current remote directory (used by the workbench toolbar).</summary>
        public void RefreshRemote()
        {
            if (_demoMode) LoadDemo();
            else LoadRemote();
        }

        /// <summary>
        /// Close the long-lived sftp child process. Called when the tab is closed
        /// or the host is disconnected, so no sftp.exe outlives the window.
        /// </summary>
        public void DropConnection()
        {
            try { _ssh.DropSession(); } catch { }
            _remoteLoaded = false;
            _pendingDir = null;
        }

        /// <summary>
        /// Rebuild the session from scratch and list the same directory again.
        /// Used by 「重连」: the old sftp process usually died with the shell.
        /// </summary>
        public void ReconnectRemote()
        {
            DropConnection();
            _remoteLoaded = true;
            if (_demoMode) { LoadDemo(); return; }
            LoadRemote(false);
        }

        /// <summary>
        /// Enter a folder - by double click, by the parent button or by typing
        /// a path. A relative path is taken from the folder that is open now,
        /// "~/..." still means the login folder. Failures are reported in the
        /// status bar only: a modal box would cover the terminal, which stays
        /// perfectly usable.
        /// </summary>
        private void NavigateRemote(string target)
        {
            string t = (target ?? "").Trim();
            if (t.Length == 0) return;
            if (!t.StartsWith("/") && !t.StartsWith("~"))
                t = SshBackend.CombineRemote(_remoteDir, t);
            _remoteDir = t;
            if (_demoMode) { LoadDemo(); return; }
            LoadRemote(false);
        }

        /// <summary>
        /// Screenshot-only: fill the list with deterministic sample rows instead of
        /// connecting to an SFTP server. The real transport is untouched.
        /// </summary>
        public void SetDemoMode(bool on)
        {
            _demoMode = on;
            _remoteLoaded = false;
            if (on) LoadDemo();
        }

        private void LoadDemo()
        {
            _remoteLoaded = true;
            _remoteDir = "/home/" + (string.IsNullOrEmpty(_c.UserName) ? "ops" : _c.UserName);
            _remotePath.Text = _remoteDir;
            _remoteList.BeginUpdate();
            _remoteList.Items.Clear();
            AddRemoteRow("..", true, SshBackend.ParentRemote(_remoteDir), 0, "");
            AddRemoteRow("logs", true, SshBackend.CombineRemote(_remoteDir, "logs"), 0, "11-30 10:18");
            AddRemoteRow("backup", true, SshBackend.CombineRemote(_remoteDir, "backup"), 0, "11-27 22:04");
            AddRemoteRow("deploy.sh", false, SshBackend.CombineRemote(_remoteDir, "deploy.sh"), 1204, "11-30 10:19");
            AddRemoteRow("report.txt", false, SshBackend.CombineRemote(_remoteDir, "report.txt"), 8420, "11-29 16:03");
            AddRemoteRow("nginx.conf", false, SshBackend.CombineRemote(_remoteDir, "nginx.conf"), 2316, "11-25 09:42");
            AddRemoteRow("access.log", false, SshBackend.CombineRemote(_remoteDir, "access.log"), 158734, "11-30 11:58");
            AddRemoteRow(".bashrc", false, SshBackend.CombineRemote(_remoteDir, ".bashrc"), 3771, "11-28 09:12");
            _remoteList.EndUpdate();
            SetStatus("已连接 " + _c.SshTarget + "  ·  " + _remoteDir +
                      "  ·  拖文件到列表上传，拖出列表下载（演示目录）");
        }

        // ==================================================================
        // UI construction
        // ==================================================================

        private void BuildUi()
        {
            if (_compact) { BuildCompactUi(); return; }
            BuildStandaloneUi();
        }

        /// <summary>
        /// One Linux-only pane. The local pane is still constructed but collapsed,
        /// so every drag/drop and transfer path keeps working unchanged: downloads
        /// land on the desktop, uploads come from Explorer or an OpenFileDialog.
        /// </summary>
        private void BuildCompactUi()
        {
            // 38px 文件区头：图标 + 标题 + 面包屑 + 右侧图标按钮（设计稿 .fh）。
            _compactTitle = new Panel
            {
                Dock = DockStyle.Top,
                Height = 38,
                BackColor = Ui.Panel
            };
            _compactTitle.Paint += CompactHeader_Paint;
            _compactTitle.MouseDown += CompactHeader_MouseDown;
            _compactTitle.MouseMove += CompactHeader_MouseMove;
            _compactTitle.MouseLeave += delegate { _crumbHover = -1; _compactTitle.Invalidate(); };

            _compactRefresh = new RhButton { Text = "", Icon = UiIcon.Refresh, Kind = RhButtonKind.Icon, Size = new Size(26, 26) };
            _compactMore = new RhButton { Text = "", Icon = UiIcon.More, Kind = RhButtonKind.Icon, Size = new Size(26, 26) };
            _compactUp = new RhButton { Text = "", Icon = UiIcon.ArrowUp, Kind = RhButtonKind.Icon, Size = new Size(26, 26) };

            _compactRefresh.Click += delegate { RefreshRemote(); };
            _compactUp.Click += delegate { NavigateRemote(ParentRemote()); };
            _compactMore.Click += delegate { ShowFileMenu(); };

            _compactTitle.Controls.Add(_compactRefresh);
            _compactTitle.Controls.Add(_compactUp);
            _compactTitle.Controls.Add(_compactMore);
            LayoutCompactTitle();
            _compactTitle.Resize += delegate { LayoutCompactTitle(); };

            _split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                SplitterWidth = 4,
                BackColor = Ui.Line,
                Panel1MinSize = 0,
                Panel2MinSize = 0
            };
            _split.Panel1.BackColor = Ui.Bg;
            _split.Panel2.BackColor = Ui.Bg;
            BuildPane(_split.Panel1, false);
            BuildPane(_split.Panel2, true);
            _split.Panel1Collapsed = true;

            // 34px 底部操作条：上传 / 下载 / 新建 / 删除 + 右侧提示（设计稿 .ffoot）。
            _fileFoot = new Panel { Dock = DockStyle.Bottom, Height = 34, BackColor = Ui.Panel2 };
            _fileFoot.Paint += delegate(object s2, PaintEventArgs e2)
            {
                Graphics g2 = e2.Graphics;
                g2.SmoothingMode = SmoothingMode.AntiAlias;
                g2.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                using (Pen p = new Pen(Ui.Line)) g2.DrawLine(p, 0, 0, _fileFoot.Width, 0);
                // 设计稿 .ffoot 右端的一行说明：拖拽是最省事的上传方式，写在按钮旁边。
                TextRenderer.DrawText(g2, "可直接从资源管理器拖入上传", Ui.Px(10F),
                    new Rectangle(_fileFoot.Width - 200, 0, 190, _fileFoot.Height), Ui.Text3,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            };
            _fileFoot.Controls.Add(FootButton("上传", UiIcon.Upload, delegate { UploadSelected(); }));
            _fileFoot.Controls.Add(FootButton("下载", UiIcon.Download, delegate { DownloadSelected(); }));
            _fileFoot.Controls.Add(FootButton("新建", UiIcon.Plus, delegate { RemoteMkdir(); }));
            _fileFoot.Controls.Add(FootButton("删除", UiIcon.Trash, delegate { RemoteDelete(); }));
            _fileFoot.Resize += delegate
            {
                int x = 6;
                foreach (Control c in _fileFoot.Controls)
                {
                    c.Location = new Point(x, 4);
                    x += c.Width + 2;
                }
            };

            Controls.Add(_split);
            Controls.Add(_fileFoot);
            Controls.Add(_compactTitle);
        }

        private RhButton FootButton(string text, UiIcon icon, EventHandler h)
        {
            int tw = TextRenderer.MeasureText(text, Ui.Px(11.5F)).Width;
            RhButton b = new RhButton
            {
                Text = text,
                Icon = icon,
                Kind = RhButtonKind.Tool,
                Size = new Size(tw + 40, 26)
            };
            b.Click += h;
            return b;
        }

        /// <summary>面包屑：root › home › admin，点任一级即跳转。</summary>
        private List<KeyValuePair<string, string>> Crumbs()
        {
            List<KeyValuePair<string, string>> list = new List<KeyValuePair<string, string>>();
            string dir = _remoteDir ?? ".";
            if (dir == "." || dir == "" || dir == "~")
            {
                list.Add(new KeyValuePair<string, string>("~", "."));
                return list;
            }
            string[] parts = dir.Trim('/').Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (dir.StartsWith("/"))
            {
                list.Add(new KeyValuePair<string, string>("root", "/"));
                string acc = "";
                foreach (string part in parts)
                {
                    acc += "/" + part;
                    list.Add(new KeyValuePair<string, string>(part, acc));
                }
            }
            else
            {
                list.Add(new KeyValuePair<string, string>("~", "."));
                string acc = "";
                foreach (string part in parts)
                {
                    acc = acc.Length == 0 ? part : acc + "/" + part;
                    list.Add(new KeyValuePair<string, string>(part, acc));
                }
            }
            return list;
        }

        private string ParentRemote()
        {
            string dir = _remoteDir ?? ".";
            if (dir == "." || dir == "/" || dir == "") return ".";
            int cut = dir.TrimEnd('/').LastIndexOf('/');
            if (cut <= 0) return "/";
            return dir.Substring(0, cut);
        }

        private void CompactHeader_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (SolidBrush bg = new SolidBrush(Ui.Panel)) g.FillRectangle(bg, _compactTitle.ClientRectangle);

            Ui.DrawIcon(g, UiIcon.Folder, new Rectangle(12, 12, 14, 14), Ui.Text2, 1.6f);
            TextRenderer.DrawText(g, "远程文件", Ui.PxBold(10.5F),
                new Rectangle(32, 0, 70, _compactTitle.Height), Ui.Text2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            // 面包屑容器：一条内凹的浅底槽，宽度贴合内容（设计稿 .crumbs 不拉伸）。
            int avail = _compactRefresh.Left - 8 - 100;
            List<KeyValuePair<string, string>> crumbs = Crumbs();
            Font cf = Ui.PxMono(10.5F);
            int contentW = 8;
            for (int i = 0; i < crumbs.Count; i++)
            {
                contentW += TextRenderer.MeasureText(crumbs[i].Key, cf).Width + 10;
                if (i < crumbs.Count - 1) contentW += 13;
            }
            Rectangle bar = new Rectangle(100, 7, Math.Max(60, Math.Min(avail, contentW)), 24);
            using (SolidBrush b = new SolidBrush(Ui.Panel2)) Ui.FillRound(g, b, bar, 6);
            using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, bar, 6);

            _crumbRects.Clear();
            _crumbPaths.Clear();
            int cx = bar.Left + 4;
            for (int i = 0; i < crumbs.Count; i++)
            {
                int tw = TextRenderer.MeasureText(crumbs[i].Key, cf).Width;
                bool cur = i == crumbs.Count - 1;
                Rectangle cell = new Rectangle(cx, bar.Top + 2, tw + 10, 20);
                if (cell.Right > bar.Right - 2) break;
                if (cur)
                {
                    using (SolidBrush b = new SolidBrush(Ui.Panel)) Ui.FillRound(g, b, cell, 4);
                    using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, cell, 4);
                }
                else if (i == _crumbHover)
                {
                    using (SolidBrush b = new SolidBrush(Ui.Hover)) Ui.FillRound(g, b, cell, 4);
                }
                TextRenderer.DrawText(g, crumbs[i].Key, cf, cell, cur ? Ui.Text : Ui.Text2,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                _crumbRects.Add(cell);
                _crumbPaths.Add(crumbs[i].Value);
                cx = cell.Right;
                if (i < crumbs.Count - 1)
                {
                    Ui.DrawIcon(g, UiIcon.ChevRight, new Rectangle(cx + 1, bar.Top + 8, 10, 10), Ui.Text3, 1.6f);
                    cx += 13;
                }
            }

            using (Pen p = new Pen(Ui.Line))
                g.DrawLine(p, 0, _compactTitle.Height - 1, _compactTitle.Width, _compactTitle.Height - 1);
        }

        private void CompactHeader_MouseMove(object sender, MouseEventArgs e)
        {
            int hit = -1;
            for (int i = 0; i < _crumbRects.Count; i++)
                if (_crumbRects[i].Contains(e.Location)) hit = i;
            if (hit != _crumbHover)
            {
                _crumbHover = hit;
                _compactTitle.Cursor = hit >= 0 ? Cursors.Hand : Cursors.Default;
                _compactTitle.Invalidate();
            }
        }

        private void CompactHeader_MouseDown(object sender, MouseEventArgs e)
        {
            for (int i = 0; i < _crumbRects.Count; i++)
            {
                if (!_crumbRects[i].Contains(e.Location)) continue;
                if (i == _crumbRects.Count - 1) return;      // 当前目录，不重复加载
                NavigateRemote(_crumbPaths[i]);
                return;
            }
        }

        private void ShowFileMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip { Renderer = new UiToolStripRenderer(), Font = Ui.NewF(9F) };
            m.Items.Add("上传文件…", null, delegate { UploadSelected(); });
            m.Items.Add("下载选中项…", null, delegate { DownloadSelected(); });
            m.Items.Add("新建文件夹…", null, delegate { RemoteMkdir(); });
            m.Items.Add("删除选中项", null, delegate { RemoteDelete(); });
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add("刷新", null, delegate { RefreshRemote(); });
            m.Items.Add("认证帮助", null, delegate { ShowAuthHelp(); });
            m.Show(_compactMore, new Point(0, _compactMore.Height + 4));
        }

        private void LayoutCompactTitle()
        {
            if (_compactTitle == null || _compactRefresh == null) return;
            int right = _compactTitle.Width - 8;
            if (_compactMore != null) { _compactMore.Location = new Point(right - 26, 6); right -= 28; }
            if (_compactUp != null) { _compactUp.Location = new Point(right - 26, 6); right -= 28; }
            if (_compactRefresh != null) _compactRefresh.Location = new Point(right - 26, 6);
        }

        private void BuildStandaloneUi()
        {
            Panel header = new Panel();
            header.SetBounds(0, 0, ClientSize.Width, 46);
            header.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            header.BackColor = Ui.Card;
            header.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(Ui.Border))
                    e.Graphics.DrawLine(p, 0, header.Height - 1, header.Width, header.Height - 1);
            };
            Label title = new Label
            {
                Text = "SSH 文件管理  ·  " + _c.SshTarget + "  ·  " + (_c.IsSsh ? "端口 " + _c.Port : ""),
                Location = new Point(16, 12),
                Size = new Size(560, 24),
                Font = Ui.NewF(10F, FontStyle.Bold),
                ForeColor = Ui.Text,
                BackColor = Color.Transparent,
                AutoEllipsis = true
            };
            RhButton terminal = Dlg.Button("SSH 终端", UiIcon.Bolt, RhButtonKind.Ghost, 96);
            RhButton help = Dlg.Button("认证帮助", UiIcon.Help, RhButtonKind.Ghost, 96);
            RhButton refresh = Dlg.Button("刷新", UiIcon.Refresh, RhButtonKind.Ghost, 80);
            terminal.Size = new Size(96, 30);
            help.Size = new Size(96, 30);
            refresh.Size = new Size(80, 30);
            terminal.Location = new Point(ClientSize.Width - 16 - 96, 8);
            help.Location = new Point(ClientSize.Width - 16 - 96 - 8 - 96, 8);
            refresh.Location = new Point(ClientSize.Width - 16 - 96 - 8 - 96 - 8 - 80, 8);
            terminal.Anchor = help.Anchor = refresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            terminal.Click += delegate
            {
                if (TerminalRequested != null) { TerminalRequested(); return; }
                if (!_ssh.OpenTerminal())
                    MessageBox.Show(this, SshBackend.MissingMessage, "RemoteHub",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
            help.Click += delegate { ShowAuthHelp(); };
            refresh.Click += delegate { LoadRemote(); };
            header.Controls.AddRange(new Control[] { title, terminal, help, refresh });

            Panel footer = new Panel();
            footer.SetBounds(0, ClientSize.Height - 30, ClientSize.Width, 30);
            footer.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            footer.BackColor = Ui.StatusBar;
            _status = new Label
            {
                Dock = DockStyle.Fill,
                Text = "准备就绪",
                Font = Ui.NewF(8.5F),
                ForeColor = Ui.TextMuted,
                BackColor = Color.Transparent,
                Padding = new Padding(12, 0, 12, 0),
                TextAlign = ContentAlignment.MiddleLeft,
                AutoEllipsis = true
            };
            footer.Controls.Add(_status);

            SplitContainer split = new SplitContainer();
            split.SetBounds(0, 46, ClientSize.Width, ClientSize.Height - 46 - 30);
            split.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            split.Orientation = Orientation.Vertical;
            split.Panel1MinSize = 280;
            split.Panel2MinSize = 280;
            split.BackColor = Ui.CardAlt;
            split.Panel1.BackColor = Ui.CardAlt;
            split.Panel2.BackColor = Ui.CardAlt;

            BuildPane(split.Panel1, false);
            BuildPane(split.Panel2, true);

            Controls.Add(split);
            Controls.Add(header);
            Controls.Add(footer);
            split.SplitterDistance = (split.Width - split.SplitterWidth) / 2;
        }

        private void BuildPane(SplitterPanel pane, bool remote)
        {
            Panel pathBar = new Panel { BackColor = Ui.CardAlt };
            pathBar.SetBounds(0, 0, pane.Width, 38);
            pathBar.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            TextBox path = new TextBox();
            path.Font = Ui.NewF(9F);
            Panel pathWrap = Dlg.Wrap(path, 28);
            // Both captions are 2-3 Chinese characters plus an icon. The old
            // 64/52px widths made RhButton ellipsize them into "上..." / "转...".
            int upW = _compact ? 56 : 86;
            int goW = _compact ? 56 : 64;
            RhButton up = Dlg.Button(_compact ? "上级" : "上一级",
                _compact ? UiIcon.None : UiIcon.Chevron, RhButtonKind.Chip, upW);
            up.Size = new Size(upW, 28);
            RhButton go = Dlg.Button("转到",
                _compact ? UiIcon.None : UiIcon.Play, RhButtonKind.Chip, goW);
            go.Size = new Size(goW, 28);

            Panel tools = new Panel { BackColor = Ui.CardAlt };
            tools.SetBounds(0, pane.Height - 40, pane.Width, 40);
            tools.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            ListView list = MakeList();

            Action layout = delegate
            {
                int wrapW = Math.Max(80, Math.Min(_compact ? 420 : int.MaxValue,
                    pathBar.Width - 8 - upW - goW - 22));
                pathWrap.SetBounds(8, 5, wrapW, 28);
                up.SetBounds(8 + wrapW + 6, 5, upW, 28);
                go.SetBounds(8 + wrapW + 6 + upW + 6, 5, goW, 28);
                up.Anchor = go.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                tools.SetBounds(0, pane.Height - 40, pane.Width, 40);
                list.SetBounds(0, 38, pane.Width, Math.Max(60, pane.Height - 38 - 40));
                if (_compact && remote)
                {
                    // 紧凑模式已有自己的面包屑头与底部操作条，pane 内的路径栏
                    // 和工具条必须让位，否则同一窗口会出现两套控件。
                    pathBar.Visible = false;
                    tools.Visible = false;
                    list.SetBounds(0, 0, pane.Width, Math.Max(60, pane.Height));
                }
                if (_compact && remote)
                {
                    // A narrow rail must fit all three columns without a
                    // horizontal scrollbar. Leave 24px for borders and for the
                    // vertical scrollbar that appears once the list is long.
                    LayoutCompactTools(tools);
                    int cols = Math.Max(160, pane.Width - 6);
                    int sizeW = 84, timeW = 108;
                    int nameW = Math.Max(120, cols - sizeW - timeW - 24);
                    list.Columns[0].Width = nameW;
                    list.Columns[1].Width = sizeW;
                    list.Columns[2].Width = timeW;
                }
            };

            pane.Resize += delegate { layout(); };
            pane.Controls.Add(list);
            pane.Controls.Add(pathBar);
            pane.Controls.Add(tools);
            layout();

            pathBar.Controls.Add(pathWrap);
            pathBar.Controls.Add(up);
            pathBar.Controls.Add(go);

            if (remote)
            {
                _remotePath = path;
                _remoteList = list;
                if (!_compact)
                {
                    Label cap = new Label
                    {
                        Text = "Linux 主机文件",
                        Location = new Point(10, 10),
                        Size = new Size(120, 20),
                        Font = Ui.NewF(9F, FontStyle.Bold),
                        ForeColor = Ui.TextMuted,
                        BackColor = Color.Transparent
                    };
                    tools.Controls.Add(cap);
                }
                AddToolButtons(tools, true);
                path.KeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.KeyCode == Keys.Enter) { NavigateRemote(path.Text.Trim()); e.Handled = true; }
                };
                up.Click += delegate { NavigateRemote(SshBackend.ParentRemote(_remoteDir)); };
                go.Click += delegate { NavigateRemote(path.Text.Trim()); };
                WireRemoteDrag();
                list.DoubleClick += delegate
                {
                    RowInfo ri = SelectedRow(list);
                    if (ri != null && ri.IsDirectory) NavigateRemote(ri.RemotePath);
                };
            }
            else
            {
                _localPath = path;
                _localList = list;
                Label cap = new Label
                {
                    Text = "本机文件",
                    Location = new Point(10, 10),
                    Size = new Size(90, 20),
                    Font = Ui.NewF(9F, FontStyle.Bold),
                    ForeColor = Ui.TextMuted,
                    BackColor = Color.Transparent
                };
                tools.Controls.Add(cap);
                AddToolButtons(tools, false);
                path.KeyDown += delegate(object s, KeyEventArgs e)
                {
                    if (e.KeyCode == Keys.Enter) { ChangeLocalDir(path.Text.Trim()); e.Handled = true; }
                };
                up.Click += delegate
                {
                    DirectoryInfo di = new DirectoryInfo(_localDir);
                    if (di.Parent != null) ChangeLocalDir(di.Parent.FullName);
                };
                go.Click += delegate { ChangeLocalDir(path.Text.Trim()); };
                WireLocalDrag();
                list.DoubleClick += delegate
                {
                    RowInfo ri = SelectedRow(list);
                    if (ri != null && ri.IsDirectory) ChangeLocalDir(ri.LocalPath);
                };
            }
        }

        private void AddToolButtons(Panel tools, bool remote)
        {
            if (_compact && remote) { AddCompactTools(tools); return; }

            int x = remote ? 130 : 96;
            RhButton transfer = Dlg.Button(remote ? "下载选中" : "上传选中",
                remote ? UiIcon.Export : UiIcon.Import, RhButtonKind.Outline, 92);
            RhButton mkdir = Dlg.Button("新建文件夹", UiIcon.Folder, RhButtonKind.Ghost, 100);
            RhButton del = Dlg.Button("删除", UiIcon.Trash, RhButtonKind.Ghost, 68);
            foreach (RhButton b in new RhButton[] { transfer, mkdir, del })
            {
                b.Size = new Size(b.Width, 28);
                b.Location = new Point(x, 6);
                b.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                tools.Controls.Add(b);
                x += b.Width + 8;
            }
            transfer.Click += delegate { if (remote) DownloadSelected(); else UploadSelected(); };
            mkdir.Click += delegate { if (remote) RemoteMkdir(); else LocalMkdir(); };
            del.Click += delegate { if (remote) RemoteDelete(); else LocalDelete(); };
        }

        /// <summary>
        /// Four short actions that fit inside a ~240px side rail. Widths are
        /// recomputed on resize so dragging the splitter never clips a button.
        /// </summary>
        private void AddCompactTools(Panel tools)
        {
            string[] labels = { "上传", "下载", "新建", "删除" };
            Action[] acts =
            {
                delegate { UploadFromDialog(); },
                delegate { DownloadSelected(); },
                delegate { RemoteMkdir(); },
                delegate { RemoteDelete(); }
            };
            for (int i = 0; i < labels.Length; i++)
            {
                RhButton b = Dlg.Button(labels[i], UiIcon.None, RhButtonKind.Chip, 56);
                b.Size = new Size(56, 28);
                b.Anchor = AnchorStyles.Top | AnchorStyles.Left;
                Action a = acts[i];
                b.Click += delegate { a(); };
                tools.Controls.Add(b);
                _compactTools.Add(b);
            }
            LayoutCompactTools(tools);
            tools.Resize += delegate { LayoutCompactTools(tools); };
        }

        private void LayoutCompactTools(Panel tools)
        {
            if (_compactTools.Count == 0) return;
            int gap = 6;
            int w = Math.Max(46, Math.Min(62, (tools.Width - 16 - gap * 3) / 4));
            int x = 8;
            foreach (RhButton b in _compactTools)
            {
                Size s = new Size(w, 28);
                Point p = new Point(x, 6);
                if (b.Size != s) b.Size = s;
                if (b.Location != p) b.Location = p;
                x += w + gap;
            }
        }

        private void UploadFromDialog()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "选择要上传到 Linux 的本机文件";
                d.Multiselect = true;
                d.CheckFileExists = true;
                Form owner = FindForm();
                DialogResult r = owner != null ? d.ShowDialog(owner) : d.ShowDialog();
                if (r != DialogResult.OK || d.FileNames.Length == 0) return;
                UploadFiles(d.FileNames);
            }
        }

        private ListView MakeList()
        {
            ListView lv = new ListView();
            lv.View = View.Details;
            lv.FullRowSelect = true;
            lv.MultiSelect = true;
            lv.AllowDrop = true;
            lv.OwnerDraw = true;
            lv.HideSelection = false;
            lv.BorderStyle = BorderStyle.None;
            lv.BackColor = Ui.Surface;
            lv.ForeColor = Ui.Text;
            lv.Font = Ui.NewF(9F);
            lv.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            lv.Columns.Add("名称", _compact ? 260 : 250);
            lv.Columns.Add("大小", _compact ? 84 : 88);
            lv.Columns.Add("修改时间", _compact ? 108 : 140);
            if (_compact)
            {
                // Details 模式没有 RowHeight，用一个小图标位把行撑到 29px。
                lv.SmallImageList = new ImageList { ImageSize = new Size(1, 25) };
                lv.Font = Ui.NewF(8.625F);
                lv.BackColor = Ui.Panel;
            }
            lv.DrawColumnHeader += DrawHeader;
            lv.DrawItem += DrawRow;
            lv.DrawSubItem += DrawCell;
            return lv;
        }

        private static void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(Ui.Panel2))
                e.Graphics.FillRectangle(b, e.Bounds);
            using (Pen p = new Pen(Ui.Line))
                e.Graphics.DrawLine(p, e.Bounds.Left, e.Bounds.Bottom - 1,
                                    e.Bounds.Right, e.Bounds.Bottom - 1);
            bool right = e.ColumnIndex > 0;
            TextRenderer.DrawText(e.Graphics, e.Header.Text, Ui.Px(10F),
                new Rectangle(e.Bounds.Left + (right ? 0 : 8), e.Bounds.Top,
                              e.Bounds.Width - 8, e.Bounds.Height),
                Ui.Text3,
                (right ? TextFormatFlags.Right : TextFormatFlags.Left) |
                TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }

        /// <summary>
        /// Paint the WHOLE row here, every column. In owner-draw Details mode
        /// WinForms fires only DrawItem (not DrawSubItem) when an item is hot /
        /// hovered: a DrawItem that merely fills the background then wipes the
        /// "修改时间" text until a click forces a full repaint. Drawing all
        /// cells in this one event keeps hover and selection identical.
        /// </summary>
        private static void DrawRow(object sender, DrawListViewItemEventArgs e)
        {
            e.DrawDefault = false;
            ListView lv = sender as ListView;
            if (lv == null) return;
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (SolidBrush b = new SolidBrush(e.Item.Selected ? Ui.AccentSoft : Ui.Panel))
                g.FillRectangle(b, e.Bounds);

            int x = e.Bounds.Left;
            int n = Math.Min(lv.Columns.Count, e.Item.SubItems.Count);
            for (int i = 0; i < n; i++)
            {
                int w = lv.Columns[i].Width;
                if (w <= 0) break;
                if (i == 0)
                {
                    RowInfo ri = e.Item.Tag as RowInfo;
                    bool dir = ri != null && ri.IsDirectory;
                    Rectangle icon = new Rectangle(x + 13, e.Bounds.Top + (e.Bounds.Height - 15) / 2, 15, 15);
                    Ui.DrawIcon(g, dir ? UiIcon.Folder : UiIcon.Link, icon,
                        dir ? Ui.Accent : Ui.Text3, 1.6f);
                    TextRenderer.DrawText(g, e.Item.SubItems[0].Text, Ui.Px(11.5F),
                        new Rectangle(x + 34, e.Bounds.Top, Math.Max(8, w - 40), e.Bounds.Height), Ui.Text,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                }
                else
                {
                    // 大小 / 修改时间：右对齐、等宽字体、次要色 —— 与设计稿 .frow .r 一致。
                    TextRenderer.DrawText(g, e.Item.SubItems[i].Text, Ui.PxMono(10F),
                        new Rectangle(x, e.Bounds.Top, Math.Max(8, w - 13), e.Bounds.Height), Ui.Text3,
                        TextFormatFlags.Right | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
                }
                x += w;
            }
        }

        /// <summary>DrawRow already painted every column; do nothing here so a
        /// stray subitem repaint can never clear the text again.</summary>
        private static void DrawCell(object sender, DrawListViewSubItemEventArgs e)
        {
            e.DrawDefault = false;
        }

        // ==================================================================
        // Drag and drop
        // ==================================================================

        private void WireLocalDrag()
        {
            _localList.ItemDrag += delegate(object s, ItemDragEventArgs e)
            {
                if (_busy) return;
                string[] files = SelectedLocalFiles();
                if (files.Length == 0) return;
                DataObject d = new DataObject();
                d.SetData(DataFormats.FileDrop, files);
                d.SetData(FmtLocalInternal, "1");
                _localList.DoDragDrop(d, DragDropEffects.Copy);
            };
            _localList.DragEnter += AllowFiles;
            _localList.DragDrop += delegate(object s, DragEventArgs e)
            {
                if (e.Data.GetDataPresent(FmtSshInternal)) { LoadLocal(); return; }
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0) CopyIntoLocal(files);
            };
        }

        private void WireRemoteDrag()
        {
            _remoteList.ItemDrag += delegate(object s, ItemDragEventArgs e)
            {
                if (_busy) return;
                string[] paths = SelectedRemoteFiles();
                if (paths.Length == 0) return;
                // Download first so any drop target (including Explorer) receives
                // real local paths. Files land in the left pane's current folder.
                if (_demoMode) { SetStatus("演示目录：真实文件请用 SSH 工作台连接 Linux 主机"); return; }
                if (!DownloadFiles(paths, _localDir)) return;
                List<string> landed = new List<string>();
                foreach (string p in paths)
                    landed.Add(Path.Combine(_localDir, SshBackend.RemoteNameFor(p)));
                string[] existing = landed.FindAll(delegate(string p) { return File.Exists(p); }).ToArray();
                if (existing.Length == 0) return;
                DataObject d = new DataObject();
                d.SetData(DataFormats.FileDrop, existing);
                d.SetData(FmtSshInternal, "1");
                _remoteList.DoDragDrop(d, DragDropEffects.Copy);
            };
            _remoteList.DragEnter += AllowFiles;
            _remoteList.DragDrop += delegate(object s, DragEventArgs e)
            {
                if (e.Data.GetDataPresent(FmtSshInternal)) return;
                string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null && files.Length > 0)
                {
                    if (_demoMode) { SetStatus("演示目录：真实上传请连接 Linux 主机后拖入文件"); return; }
                    UploadFiles(files);
                }
            };
        }

        private static void AllowFiles(object sender, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy : DragDropEffects.None;
        }

        // ==================================================================
        // List loading
        // ==================================================================

        private void LoadLocal()
        {
            _localPath.Text = _localDir;
            _localList.BeginUpdate();
            _localList.Items.Clear();
            try
            {
                DirectoryInfo di = new DirectoryInfo(_localDir);
                if (di.Parent != null) AddLocalRow("..", true, di.Parent.FullName, 0, "");
                foreach (DirectoryInfo d in di.GetDirectories())
                    AddLocalRow(d.Name, true, d.FullName, 0, d.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
                foreach (FileInfo f in di.GetFiles())
                    AddLocalRow(f.Name, false, f.FullName, f.Length,
                                f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
            }
            catch (Exception ex)
            {
                SetStatus("本机目录读取失败：" + ex.Message);
            }
            _localList.EndUpdate();
            if (!_compact)
                SetStatus("本机：" + _localDir + "  ·  把文件拖到右侧即可上传");
        }

        private void AddLocalRow(string name, bool dir, string full, long size, string time)
        {
            RowInfo ri = new RowInfo { Name = name, IsDirectory = dir, LocalPath = full };
            ListViewItem it = new ListViewItem(name);
            it.Tag = ri;
            it.SubItems.Add(dir ? "" : FormatSize(size));
            it.SubItems.Add(time);
            _localList.Items.Add(it);
        }

        private void LoadRemote() { LoadRemote(true); }

        /// <summary>
        /// Connect (once) and read a directory WITHOUT blocking the UI thread.
        /// The first call establishes a long-lived sftp session; every later
        /// call - double-clicking a folder, refresh, path jump - reuses it, so
        /// there is no new handshake, no password prompt and no "正在连接" pause.
        /// showDialog=false is used for the automatic first load, so a bad
        /// credential never blocks the terminal with a modal message box.
        /// </summary>
        private void LoadRemote(bool showDialog) { LoadRemote(_remoteDir, showDialog); }

        private void LoadRemote(string dir, bool showDialog)
        {
            if (_busy)
            {
                // A listing is still running. Remember the request instead of
                // dropping it - otherwise a double click during the first
                // (slow) listing looked like "the folder does not open".
                // The folder is remembered as it was asked for: the running
                // listing will move _remoteDir somewhere else when it lands,
                // and the queued request has to win.
                _pendingDir = dir;
                _pendingShowDialog = showDialog;
                return;
            }
            _busy = true;
            bool live = _ssh.HasSession;
            SetStatus(live
                ? "正在读取目录 " + dir + " …"
                : "正在连接 " + _c.SshTarget + "（首次登录）…");

            try
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    SshResult r;
                    try
                    {
                        // No-op while the session is alive; rebuilds it if the
                        // server restarted or the network dropped.
                        _ssh.EnsureSession();
                        r = _ssh.List(dir);
                    }
                    catch (Exception ex)
                    {
                        r = new SshResult();
                        r.Error = ex.Message;
                    }
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                            BeginInvoke(new MethodInvoker(delegate
                            {
                                ApplyRemoteResult(r, showDialog);
                            }));
                        else
                            _busy = false;
                    }
                    catch { _busy = false; }
                });
            }
            catch { _busy = false; }
        }

        private void ApplyRemoteResult(SshResult r, bool showDialog)
        {
            _busy = false;
            try
            {
                ApplyRemoteResultCore(r, showDialog);
            }
            finally
            {
                // Replay a listing that was requested while this one was running.
                string pending = _pendingDir;
                _pendingDir = null;
                if (!string.IsNullOrEmpty(pending) && !IsDisposed)
                {
                    // The queued folder wins over the folder this listing just
                    // finished with - that is the one the user asked for.
                    _remoteDir = pending;
                    LoadRemote(pending, _pendingShowDialog);
                }
            }
        }

        private void ApplyRemoteResultCore(SshResult r, bool showDialog)
        {
            if (IsDisposed) return;
            if (!r.Ok)
            {
                string msg = string.IsNullOrEmpty(_ssh.LastError) ? r.Error : _ssh.LastError;
                string oneLine = (msg ?? "").Replace("\r\n", " ").Replace("\n", " ").Trim();
                if (oneLine.Length > 180) oneLine = oneLine.Substring(0, 180) + " ...";
                SetStatus("文件列表读取失败：" + oneLine +
                          "  ·  终端仍可用，修好后点「刷新」重试");
                if (!showDialog)
                {
                    ShowLoadHint("（连接失败，点「刷新」重试；终端仍可用）");
                    return;
                }
                Form owner = FindForm();
                MessageBox.Show(owner != null ? (IWin32Window)owner : (IWin32Window)this,
                    msg, "SSH 连接失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!string.IsNullOrEmpty(r.CurrentPath)) _remoteDir = r.CurrentPath;
            _remotePath.Text = _remoteDir;
            _remoteList.BeginUpdate();
            _remoteList.Items.Clear();
            AddRemoteRow("..", true, SshBackend.ParentRemote(_remoteDir), 0, "");
            foreach (SshEntry e in r.Entries)
                AddRemoteRow(e.Name, e.IsDirectory,
                    SshBackend.CombineRemote(_remoteDir, e.Name), e.Size, e.TimeText);
            _remoteList.EndUpdate();
            SetStatus("已连接 " + _c.SshTarget + "  ·  " + _remoteDir +
                      "  ·  " + r.Entries.Count + " 项  ·  拖拽文件可双向传输");
        }

        private void AddRemoteRow(string name, bool dir, string full, long size, string time)
        {
            RowInfo ri = new RowInfo { Name = name, IsDirectory = dir, RemotePath = full };
            ListViewItem it = new ListViewItem(name);
            it.Tag = ri;
            it.SubItems.Add(dir ? "" : FormatSize(size));
            it.SubItems.Add(CompactTime(time));
            _remoteList.Items.Add(it);
        }

        private static readonly string[] MonthAbbr = {
            "Jan", "Feb", "Mar", "Apr", "May", "Jun",
            "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"
        };

        /// <summary>sftp's "ls -l" prints "Nov 30 14:12" or "30 Nov 14:12"
        /// depending on the server locale. Both are too wide for the compact
        /// rail, so normalise them to "11-30 14:12". Older entries carrying a
        /// year instead of a clock time are left untouched.</summary>
        private static string CompactTime(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            string[] p = s.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length != 3 || p[2].IndexOf(':') < 0) return s;
            int day, month = 0;
            if (int.TryParse(p[1], out day)) month = MonthNumber(p[0]);
            else if (int.TryParse(p[0], out day)) month = MonthNumber(p[1]);
            if (month <= 0 || day <= 0 || day > 31) return s;
            return month.ToString("00") + "-" + day.ToString("00") + " " + p[2];
        }

        private static int MonthNumber(string s)
        {
            for (int i = 0; i < MonthAbbr.Length; i++)
                if (string.Equals(s, MonthAbbr[i], StringComparison.OrdinalIgnoreCase))
                    return i + 1;
            return 0;
        }

        // ==================================================================
        // Transfers
        // ==================================================================

        private void UploadSelected()
        {
            string[] files = SelectedLocalFiles();
            if (files.Length == 0) { SetStatus("请先在本机左侧选择文件。"); return; }
            UploadFiles(files);
        }

        private void UploadFiles(string[] files)
        {
            Busy("正在上传 " + files.Length + " 项到 " + _remoteDir + " ...", delegate
            {
                SshResult r = _ssh.Upload(files, _remoteDir);
                if (!r.Ok)
                {
                    SetStatus("上传失败：" + _ssh.LastError);
                    MessageBox.Show(this, _ssh.LastError, "上传失败",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                SetStatus("已上传 " + files.Length + " 项");
            }, delegate
            {
                // Refresh after the busy flag is cleared, otherwise the new
                // listing is dropped and the file never shows up.
                RefreshRemote();
            });
        }

        private void DownloadSelected()
        {
            string[] paths = SelectedRemoteFiles();
            if (paths.Length == 0) { SetStatus("请先在 Linux 文件列表中选择文件。"); return; }
            if (_demoMode) { SetStatus("演示目录：连接真实 Linux 主机后即可下载"); return; }
            DownloadFiles(paths, _localDir);
        }

        private bool DownloadFiles(string[] remotePaths, string targetDir)
        {
            bool ok = false;
            Busy("正在下载 " + remotePaths.Length + " 个文件到 " + targetDir + " ...", delegate
            {
                SshResult r = _ssh.Download(remotePaths, targetDir);
                if (!r.Ok)
                {
                    SetStatus("下载失败：" + _ssh.LastError);
                    MessageBox.Show(this, _ssh.LastError, "下载失败",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                ok = true;
                LoadLocal();
                SetStatus("已下载 " + remotePaths.Length + " 个文件到 " + targetDir);
            });
            return ok;
        }

        private void CopyIntoLocal(string[] files)
        {
            int copied = 0;
            foreach (string f in files)
            {
                if (!File.Exists(f)) continue;
                string dest = Path.Combine(_localDir, Path.GetFileName(f));
                if (string.Equals(f, dest, StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Copy(f, dest, true); copied++; }
                catch { }
            }
            LoadLocal();
            SetStatus("已复制 " + copied + " 个文件到本机当前目录");
        }

        // ==================================================================
        // Folder operations
        // ==================================================================

        private void LocalMkdir()
        {
            string name = Prompt("新建本机文件夹", "文件夹名称", "新建文件夹");
            if (string.IsNullOrEmpty(name)) return;
            try { Directory.CreateDirectory(Path.Combine(_localDir, name)); LoadLocal(); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "RemoteHub"); }
        }

        private void RemoteMkdir()
        {
            string name = Prompt("新建远程文件夹", "文件夹名称", "new-folder");
            if (string.IsNullOrEmpty(name)) return;
            if (_demoMode) { SetStatus("演示目录：连接真实 Linux 主机后即可新建文件夹"); return; }
            Busy("正在创建远程文件夹 ...", delegate
            {
                SshResult r = _ssh.MakeDir(SshBackend.CombineRemote(_remoteDir, name));
                if (!r.Ok) { SetStatus("创建失败：" + _ssh.LastError); return; }
            }, delegate { RefreshRemote(); });
        }

        private void LocalDelete()
        {
            string[] files = SelectedLocalFiles();
            if (files.Length == 0) return;
            if (MessageBox.Show(this, "确定删除本机选中的 " + files.Length + " 个文件？",
                "RemoteHub", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (string f in files) { try { File.Delete(f); } catch { } }
            LoadLocal();
        }

        private void RemoteDelete()
        {
            List<string> names = new List<string>();
            foreach (ListViewItem it in _remoteList.SelectedItems)
            {
                RowInfo ri = it.Tag as RowInfo;
                if (ri == null || ri.Name == "..") continue;
                names.Add(ri.Name + (ri.IsDirectory ? "/" : ""));
            }
            if (names.Count == 0) return;
            if (_demoMode) { SetStatus("演示目录：连接真实 Linux 主机后即可删除"); return; }
            if (MessageBox.Show(this, "确定删除 Linux 上选中的 " + names.Count + " 项？",
                "RemoteHub", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            Busy("正在删除远程文件 ...", delegate
            {
                SshResult r = _ssh.DeleteRemote(names.ToArray(), _remoteDir);
                if (!r.Ok) { SetStatus("删除失败：" + _ssh.LastError); return; }
            }, delegate { RefreshRemote(); });
        }

        // ==================================================================
        // Helpers
        // ==================================================================

        private void ShowAuthHelp()
        {
            string pub = "";
            if (!string.IsNullOrEmpty(_c.KeyFile))
            {
                try
                {
                    string p = _c.KeyFile + ".pub";
                    if (File.Exists(p)) pub = File.ReadAllText(p).Trim();
                }
                catch { }
            }
            string text =
                "SSH 连接使用 Windows 自带的 OpenSSH 客户端，Linux 主机只需运行 sshd。\r\n\r\n" +
                "内置终端（SSH 工作台右侧 / 上方）\r\n" +
                "通过 Windows ConPTY 承载系统 ssh.exe，等同于一个真实终端：\r\n" +
                "密码提示、vim/top、颜色、Ctrl+C、方向与功能键都可直接用。\r\n" +
                "首次连接会自动接受主机密钥并写入 %USERPROFILE%\\.ssh\\known_hosts。\r\n\r\n" +
                "文件列表（本栏）\r\n" +
                "台账里填了密码时，会在 ConPTY 里启动交互式 sftp 并自动填入密码，\r\n" +
                "因此旧版 OpenSSH（含 Windows 10 自带的 8.1p1）也能直接用密码；\r\n" +
                "填了私钥（或留空用 ssh-agent）时走 sftp -b 批处理。密码只写进\r\n" +
                "控制台输入管道，不落盘、也不进进程环境变量。\r\n\r\n" +
                "想免密：在「编辑连接」里点「生成密钥对」，把部署命令粘贴到\r\n" +
                "终端执行一次，再把私钥路径填回台账即可。\r\n\r\n" +
                "私钥留空时使用系统默认密钥或 ssh-agent。";

            if (!string.IsNullOrEmpty(pub))
            {
                string deploy = "mkdir -p ~/.ssh && echo '" + pub +
                    "' >> ~/.ssh/authorized_keys && chmod 600 ~/.ssh/authorized_keys";
                DialogResult d = MessageBox.Show(this,
                    text + "\r\n\r\n点「是」把这台主机的公钥部署命令复制到剪贴板。",
                    "SSH 认证帮助", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (d == DialogResult.Yes)
                {
                    try { Clipboard.SetText(deploy); SetStatus("公钥部署命令已复制到剪贴板"); }
                    catch { }
                }
            }
            else
            {
                MessageBox.Show(this, text, "SSH 认证帮助",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private string Prompt(string caption, string label, string def)
        {
            using (Form f = new Form())
            {
                f.Text = caption;
                f.FormBorderStyle = FormBorderStyle.FixedDialog;
                f.StartPosition = FormStartPosition.CenterParent;
                f.ClientSize = new Size(340, 110);
                f.Font = Ui.NewF(9F);
                f.BackColor = Ui.CardAlt;
                f.ShowInTaskbar = false;
                Label l = new Label { Text = label, Location = new Point(14, 16), Size = new Size(90, 20), ForeColor = Ui.TextMuted };
                TextBox t = new TextBox { Text = def, Location = new Point(14, 40), Size = new Size(312, 24) };
                RhButton ok = Dlg.Button("确定", UiIcon.Check, RhButtonKind.Primary, 80);
                ok.Location = new Point(246, 72);
                ok.DialogResult = DialogResult.OK;
                f.Controls.AddRange(new Control[] { l, t, ok });
                f.AcceptButton = ok;
                return f.ShowDialog(this) == DialogResult.OK ? t.Text.Trim() : "";
            }
        }

        private void Busy(string text, Action work) { Busy(text, work, null); }

        /// <summary>
        /// Run a blocking remote operation. "after" is executed once the busy
        /// flag has been cleared, so a refresh scheduled there is really
        /// performed instead of being swallowed by the busy state.
        /// </summary>
        private void Busy(string text, Action work, Action after)
        {
            if (_busy)
            {
                // A directory listing is still running. Say so instead of
                // dropping the operation without a word.
                SetStatus("正在读取远程目录，请稍候再试 …");
                return;
            }
            _busy = true;
            Cursor previous = Cursor;
            SetStatus(text);
            Application.DoEvents();
            Cursor = Cursors.WaitCursor;
            try { work(); }
            finally { _busy = false; Cursor = previous; }
            if (after != null)
            {
                try { after(); }
                catch { }
            }
        }

        private void SetStatus(string s)
        {
            if (_status != null) { _status.Text = s; _status.Invalidate(); }
            if (StatusChanged != null)
            {
                try { StatusChanged(s); }
                catch { }
            }
        }

        private void ChangeLocalDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            _localDir = dir;
            LoadLocal();
        }

        private static RowInfo SelectedRow(ListView lv)
        {
            return lv.SelectedItems.Count > 0 ? lv.SelectedItems[0].Tag as RowInfo : null;
        }

        private string[] SelectedLocalFiles()
        {
            List<string> list = new List<string>();
            foreach (ListViewItem it in _localList.SelectedItems)
            {
                RowInfo ri = it.Tag as RowInfo;
                if (ri != null && File.Exists(ri.LocalPath)) list.Add(ri.LocalPath);
            }
            return list.ToArray();
        }

        private string[] SelectedRemoteFiles()
        {
            List<string> list = new List<string>();
            foreach (ListViewItem it in _remoteList.SelectedItems)
            {
                RowInfo ri = it.Tag as RowInfo;
                if (ri == null || ri.Name == "..") continue;
                if (ri.IsDirectory)
                {
                    SetStatus("暂不支持直接拖拽整个目录，请双击进入后选择文件。");
                    continue;
                }
                list.Add(ri.RemotePath);
            }
            return list.ToArray();
        }

        private static string FormatSize(long n)
        {
            if (n < 1024) return n + " B";
            if (n < 1024 * 1024) return (n / 1024.0).ToString("0.#") + " KB";
            if (n < 1024L * 1024L * 1024L) return (n / (1024.0 * 1024.0)).ToString("0.#") + " MB";
            return (n / (1024.0 * 1024.0 * 1024.0)).ToString("0.##") + " GB";
        }
    }
}
