using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace RemoteHub
{
    internal sealed class MainForm : Form
    {
        private sealed class Session
        {
            public ConnectionInfo Info;
            public RdpHost Host;
            // Non-null for Linux tabs: the same window hosts RDP desktops and
            // SSH workbenches (terminal + file rail) side by side in one tab strip.
            public SshWorkbench Ssh;
            public bool IsSsh { get { return Ssh != null; } }
            public Panel Banner;
            public Panel Veil;
            public bool Notified;
            public bool FitApplied;
            public DateTime Started;
            public DateTime? ConnectedAt;      // first moment the session was actually online
            public bool HistoryWritten;
            public bool ManualDisconnect;
            public bool FullScreenAtTick;     // tracks mstscax's own fullscreen transitions
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);
        private const int EM_SETCUEBANNER = 0x1501;

        private ConnectionStore _store;
        // RH_DEMO=1: screenshot / demo runs use a fabricated host list (RFC 5737
        // TEST-NET addresses) and never dial out, so published images cannot leak
        // a real host name, address or account.
        private readonly bool _demo;
        private readonly Dictionary<TabPage, Session> _sessions = new Dictionary<TabPage, Session>();

        private Panel _header, _toolBar, _menuBar;
        private readonly List<string> _menuTitles = new List<string>();        private readonly List<ContextMenuStrip> _menuPopups = new List<ContextMenuStrip>();
        private int _menuHover = -1;
        private int _menuOpen = -1;
        private bool _menuArmed = true;
        private ToolTip _tip;
        private RhButton _btnTheme, _btnMore;
        private Panel _cmdWrap, _livePill;
        private CapButton _btnMin, _btnMax, _btnClose;
        private ContextMenuStrip _moreMenu;
        private readonly List<RhButton> _toolButtons = new List<RhButton>();
        private readonly List<bool> _sepFlags = new List<bool>();
        private readonly List<int> _seps = new List<int>();
        private int _onlineCount;

        // ---- 1.3.0: quick connect, reachability probes, grid, screenshot, vault ----
        private Panel _quickWrap;
        private TextBox _quick;
        private RhButton _btnQuick;
        private readonly Dictionary<string, ProbeState> _probe =
            new Dictionary<string, ProbeState>(StringComparer.OrdinalIgnoreCase);
        private Timer _probeTimer, _idleTimer, _moreHoverTimer, _menuSwitchTimer;
        private int _probeGeneration, _probeOnline;
        private SessionGrid _grid;
        private bool _gridMode;
        private readonly List<TabPage> _gridPages = new List<TabPage>();
        private VaultConfig _vault;
        private VaultLock _lock;

        private Panel _sideHead, _sideFoot, _searchWrap, _searchBox, _segBar;
        private Label _sideCount;
        private RhButton _btnSideImport, _btnSideNew;
        private int _segIndex;                 // 0 全部 · 1 在线 · 2 SSH
        private int _hoverSeg = -1;
        private TreeView _tree;
        private Label _treeEmpty;
        private TextBox _search;
        private TreeNode _hoverNode;

        private RhTabControl _tabs;
        private Panel _strip;           // 空态（0 个标签）时自己托管的标签带
        private Panel _welcome;
        private readonly Dictionary<string, DateTime> _lastUse = new Dictionary<string, DateTime>();
        private int _hoverTab = -1;     // pill whose "×" is under the cursor
        private int _hoverBody = -1;    // pill body under the cursor
        private bool _hoverAdd;         // the "+" button under the cursor
        private int _hoverTabsBtn;      // 0 none · 1 宫格 · 2 更多

        private Panel _statusBar;
        private Label _lblMsg;
        // The four status counters, drawn as separate panes on the right of the bar.
        private readonly string[] _statusPanes = new string[4];
        private Color _statusDot;

        private Timer _timer;
        private Timer _fitTimer;
        private ContextMenuStrip _treeMenu, _tabMenu;
        private ToolStripMenuItem _mFullScreen, _mFit;
        private bool _secureKeyHintShown;

        public MainForm()
        {
            this.Text = "RemoteHub - 内嵌远程桌面工作台";
            this.StartPosition = FormStartPosition.CenterScreen;
            this.Size = new Size(1280, 800);
            this.MinimumSize = new Size(1040, 640);
            this.Font = Ui.NewF(9F);

            // Frameless shell: the title bar is painted by us, so the window can be rounded
            // and the chrome can match the palette exactly. No 1px insets and no window
            // BackColor border — the design has neither, and a square ring around a rounded
            // frame is exactly what made the shell look wrong next to the mock.
            this.FormBorderStyle = FormBorderStyle.None;
            this.Padding = new Padding(0);
            this.BackColor = Ui.Bg;
            this.DoubleBuffered = true;
            try { this.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { }

            BuildUi();
            ApplyWindowShape();

            // Full-window lock overlay (opaque, brought to front only while locked).
            _vault = VaultConfig.Load();
            _lock = new VaultLock(_vault);
            _lock.Visible = false;
            _lock.Unlocked += delegate { SetStatus("台账已解锁。"); };
            Controls.Add(_lock);
            _lock.SetBounds(0, 0, ClientSize.Width, ClientSize.Height);
            _lock.BringToFront();

            _demo = Environment.GetEnvironmentVariable("RH_DEMO") == "1";
            _store = _demo ? ConnectionStore.CreateDemo() : ConnectionStore.Load();
            BuildTree("");
            // Preselect the first host so the toolbar has a target on launch.
            if (_tree.Nodes.Count > 0)
            {
                TreeNode g0 = _tree.Nodes[0];
                _tree.SelectedNode = g0.Nodes.Count > 0 ? g0.Nodes[0] : g0;
            }
            if (!string.IsNullOrEmpty(_store.LastError)) SetStatus(_store.LastError);

            string picked = RdpHost.PickProgId();
            if (picked == null)
                MessageBox.Show("未检测到远程桌面 ActiveX 控件，无法建立连接。\r\n请使用「帮助 → 环境自检」查看详细信息。",
                    "RemoteHub", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            Ui.ThemeChanged += Ui_ThemeChanged;
            ApplyThemeNow();
            UpdateWelcome();
            SetStatusPanes(0, 0, _store.Items.Count, 0, _store.Items.Count);

            _timer = new Timer { Interval = 1500 };
            _timer.Tick += Timer_Tick;
            _timer.Start();

            // Debounced resize: only re-lay out the remote desktop after the user
            // stops dragging the window / splitter.
            _fitTimer = new Timer { Interval = 260 };
            _fitTimer.Tick += delegate { _fitTimer.Stop(); ApplyFitToCurrent(); };

            SyncFitUi();
            SetStatus("就绪 · 台账已加载");

            // Reachability probes run off the UI thread; the tree just repaints on results.
            _probeTimer = new Timer { Interval = 30000 };
            _probeTimer.Tick += delegate { StartProbe(false); };
            _probeTimer.Start();
            StartProbe(false);

            _idleTimer = new Timer { Interval = 15000 };
            _idleTimer.Tick += IdleTimer_Tick;
            _idleTimer.Start();

            // A shown ContextMenuStrip captures the mouse, so _menuBar no longer
            // receives MouseMove. Poll the cursor while a menu is open to support
            // sliding between titles, the way a native menu bar switches menus.
            _menuSwitchTimer = new Timer { Interval = 80 };
            _menuSwitchTimer.Tick += MenuSwitchTimer_Tick;

            bool preview = Environment.GetEnvironmentVariable("RH_PREVIEW") == "1";
            bool forceLock = Environment.GetEnvironmentVariable("RH_FORCE_LOCK") == "1";
            if ((_vault.Enabled && !preview) || forceLock)
                this.Shown += delegate { _lock.ShowLock(); };
        }

        // ==================== UI construction ====================

        private void BuildUi()
        {
            BuildHeader();
            BuildSidebar();
            BuildWorkspace();
            BuildStatusBar();

            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.BackColor = Ui.Border;
            split.SplitterWidth = 1;
            // The design has a fixed 250px navigation column. Without a FixedPanel the
            // SplitContainer redistributes proportionally on every resize, so shrinking the
            // window from 1280 to 1120 quietly squeezed the sidebar to 218px and shifted
            // every row, the search field and the empty-state card out of place.
            split.FixedPanel = FixedPanel.Panel1;
            split.IsSplitterFixed = true;
            split.Panel1.MinimumSize = new Size(SideWidth, 0);
            split.Panel1.BackColor = Ui.Sidebar;
            split.Panel1.Tag = "sidepanel";
            split.Panel2.BackColor = Ui.Surface;
            split.Panel2.Paint += delegate(object s, PaintEventArgs e)
            {
                using (Pen p = new Pen(Ui.Border)) e.Graphics.DrawLine(p, 0, 0, 0, split.Panel2.Height);
            };

            // Dock order: Fill first (bottom of z-order), then edge-docked controls.
            split.Panel1.Controls.Add(_tree);                 // Fill
            split.Panel1.Controls.Add(_treeEmpty);            // Fill overlay
            split.Panel1.Controls.Add(_sideFoot);            // Bottom
            split.Panel1.Controls.Add(_searchWrap);          // Top
            split.Panel1.Controls.Add(_segBar);              // Top（全部 / 在线 / SSH）
            split.Panel1.Controls.Add(_sideHead);            // Top (outermost)
            // The mock's status bar spans only the workspace column — the navigation
            // column runs all the way to the bottom edge, so its own footer sits level
            // with the status bar instead of stacking on top of it.
            //
            // 停靠顺序必须「Fill 先加、边缘后加」：WinForms 是从 z 序最后面往前排布的，
            // 先加的 Fill 才会最后排布、自动让开 Bottom/Top。这里原来把状态栏加在最前，
            // 于是 Fill 的 TabControl 抢走了整个 704px，一路伸到窗口底边、被状态栏盖住
            // 28px —— 远程桌面会话又正好按 host.ClientSize 建分辨率，底部（任务栏）就
            // 被状态栏压住了。
            split.Panel2.Controls.Add(_tabs);                // Fill
            split.Panel2.Controls.Add(_welcome);             // Fill overlay
            split.Panel2.Controls.Add(_grid);                // Fill, hidden unless grid mode
            split.Panel2.Controls.Add(_statusBar);           // Bottom
            split.Panel2.Controls.Add(_strip);               // Top（空态标签带）
            split.Panel2.Resize += delegate { LayoutWelcome(); };

            this.Controls.Add(split);        // Fill
            this.Controls.Add(_toolBar);     // Top（第二行：命令）
            this.Controls.Add(_header);      // Top（第一行：品牌 / 命令条 / 状态 / 窗口按钮）

            this.Shown += delegate
            {
                // Navigation column matches the design spec: 220px gives two-line
                // host rows and the search field comfortable breathing room.
                try { split.SplitterDistance = SideWidth; } catch { }
                LayoutHeader();
                LayoutSidebar();
                LayoutWelcome();
            };
        }

        private void BuildHeader()
        {
            _header = new Panel { Dock = DockStyle.Top, Height = ChromeHeight, BackColor = Ui.Panel, Tag = "panel" };
            _header.Paint += TitleBar_Paint;
            _header.MouseDown += TitleBar_MouseDown;
            _header.DoubleClick += delegate { ToggleMaximize(); };

            // 顶栏只有三块：品牌（左）· 命令条（中）· 在线状态 + 窗口按钮（右）。
            // 命令条整块是一个点击区，点开命令面板（Ctrl K）。这里刻意不放 TextBox：
            // 设计稿这一行没有光标，输入全部发生在面板里，出现两个焦点就是错的。
            _cmdWrap = new Panel
            {
                Size = new Size(400, 31),
                BackColor = Ui.Panel2,
                Cursor = Cursors.Hand,
                Tag = "cmdwrap"
            };
            _cmdWrap.Paint += CmdWrap_Paint;
            _cmdWrap.Click += delegate { ShowCommandPalette(); };
            _header.Controls.Add(_cmdWrap);

            // 在线状态胶囊：有会话时显示协议与在线数，没有会话时显示「未连接」。
            _livePill = new Panel
            {
                Size = new Size(104, 24),
                BackColor = Ui.Panel2,
                Cursor = Cursors.Default,
                Tag = "pill"
            };
            _livePill.Paint += LivePill_Paint;
            _header.Controls.Add(_livePill);

            _btnTheme = new RhButton
            {
                Text = "",
                Icon = Ui.Dark ? UiIcon.Sun : UiIcon.Moon,
                Kind = RhButtonKind.Icon,
                Size = new Size(30, 30)
            };
            _btnTheme.Click += delegate { ToggleTheme(); };

            _btnMin = new CapButton(CapGlyph.Minimize);
            _btnMax = new CapButton(CapGlyph.Maximize);
            _btnClose = new CapButton(CapGlyph.Close);
            _btnMin.Click += delegate { this.WindowState = FormWindowState.Minimized; };
            _btnMax.Click += delegate { ToggleMaximize(); };
            _btnClose.Click += delegate { this.Close(); };
            _header.Controls.AddRange(new Control[] { _btnTheme, _btnMin, _btnMax, _btnClose });
            _header.Resize += delegate { LayoutHeader(); };

            // 第二行：工具条。设计稿把「新建连接」放在最左并实心填充，其余是带文字的
            // 次要命令，右侧是快速连接与溢出菜单。只放图标的那一版认不出命令，已废弃。
            _toolBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = ToolStripHeight,
                BackColor = Ui.Panel,
                Tag = "panel"
            };
            _toolBar.Paint += ToolBar_Paint;
            BuildToolBar();
            _toolBar.Resize += delegate { LayoutToolbar(); };

            BuildMenuBar();
            _menuBar.Visible = false;
            _menuBar.Height = 0;
        }

        private void BuildToolBar()
        {
            _tip = new ToolTip { InitialDelay = 400, ReshowDelay = 100, AutoPopDelay = 6000 };

            AddToolButton("新建连接", UiIcon.Plus, RhButtonKind.ToolPrimary, delegate { NewConnection(); }, false);
            AddToolButton("编辑", UiIcon.Edit, RhButtonKind.Tool, delegate { EditSelected(); }, true);
            AddToolButton("探测", UiIcon.Refresh, RhButtonKind.Tool, delegate { StartProbe(true); }, false);
            AddToolButton("扫描网段", UiIcon.Wifi, RhButtonKind.Tool, delegate { ShowLanScan(); }, false);
            AddToolButton("保险库", UiIcon.Shield, RhButtonKind.Tool, delegate { ShowVaultSettings(); }, true);
            AddToolButton("历史", UiIcon.History, RhButtonKind.Tool, delegate { ShowHistory(); }, false);

            // ---- 右侧：快速连接 ----
            _quickWrap = new Panel { Size = new Size(212, 30), Tag = "fieldwrap", BackColor = Ui.Panel2 };
            _quickWrap.Paint += QuickWrap_Paint;
            _quick = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Ui.Panel2,
                ForeColor = Ui.Text,
                Font = Ui.NewF(8.25F),
                Location = new Point(28, 7),
                Size = new Size(170, 17),
                Tag = "field"
            };
            _quick.HandleCreated += delegate
            {
                try { SendMessage(_quick.Handle, EM_SETCUEBANNER, (IntPtr)1, "快速连接：IP / 名称"); }
                catch { }
            };
            _quick.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter)
                {
                    e.Handled = true;
                    e.SuppressKeyPress = true;
                    QuickConnect();
                }
            };
            _quickWrap.Controls.Add(_quick);
            _quickWrap.Resize += delegate
            {
                _quick.SetBounds(28, 7, Math.Max(40, _quickWrap.Width - 34), 17);
                Ui.RoundRegion(_quickWrap, 7);
            };

            _btnQuick = new RhButton
            {
                Text = "连接",
                Icon = UiIcon.None,
                Kind = RhButtonKind.ToolPrimary,
                Size = new Size(58, 30),
                TabStop = false
            };
            _btnQuick.Click += delegate { QuickConnect(); };

            _btnMore = new RhButton
            {
                Text = "",
                Icon = UiIcon.More,
                Kind = RhButtonKind.Icon,
                Size = new Size(30, 30),
                TabStop = false
            };
            _btnMore.Click += delegate { ShowOverflowMenu(); };

            _toolBar.Controls.Add(_quickWrap);
            _toolBar.Controls.Add(_btnQuick);
            _toolBar.Controls.Add(_btnMore);
            Ui.RoundRegion(_quickWrap, 7);
        }

        /// <summary>工具条上的带文字命令。宽度按「图标 + 6 + 文字 + 20 内边距」算。</summary>
        private void AddToolButton(string text, UiIcon icon, RhButtonKind kind, EventHandler handler, bool separatorBefore)
        {
            int tw = Ui.TextW(text, Ui.Px(11.5F));
            RhButton b = new RhButton
            {
                Text = text,
                Icon = icon,
                Kind = kind,
                Size = new Size(tw + 40, 30),
                TabStop = false
            };
            b.Click += handler;
            if (_tip != null) _tip.SetToolTip(b, text);
            _toolButtons.Add(b);
            _sepFlags.Add(separatorBefore);
            _toolBar.Controls.Add(b);
        }

        /// <summary>「更多命令」：设计稿里没有第三行，次要命令全部收在这里。</summary>
        private void ShowOverflowMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip { Renderer = new UiToolStripRenderer(), Font = Ui.NewF(9F) };
            AddItem(m, "连接", delegate { ConnectSelected(); });
            AddItem(m, "断开", delegate { DisconnectCurrent(); });
            AddItem(m, "重连", delegate { ReconnectCurrent(); });
            AddItem(m, "删除连接", delegate { DeleteSelected(); });
            AddSep(m);
            AddItem(m, "全屏 (F11)", delegate { ToggleFullScreen(); });
            AddItem(m, "文件共享", delegate { ShowFileTransfer(); });
            AddItem(m, "会话截图", delegate { CaptureSession(); });
            AddItem(m, "多画面宫格", delegate { ToggleGrid(); });
            AddSep(m);
            AddItem(m, "批量导入主机...", delegate { ImportHosts(); });
            AddItem(m, "导出台账 CSV...", delegate { ExportCsv(); });
            AddSep(m);
            AddItem(m, "快捷键说明", delegate { ShowShortcuts(); });
            AddItem(m, "关于 RemoteHub", delegate { ShowAbout(); });
            m.Show(_btnMore, new Point(0, _btnMore.Height + 4));
        }

        // ==================== menu bar ====================

        private static ContextMenuStrip NewMenu()
        {
            return new ContextMenuStrip { Renderer = new UiToolStripRenderer(), Font = Ui.NewF(9F) };
        }

        private static void AddItem(ToolStripItemCollection items, string text, EventHandler h)
        {
            ToolStripMenuItem it = new ToolStripMenuItem(text);
            it.Click += h;
            items.Add(it);
        }

        private static void AddItem(ContextMenuStrip menu, string text, EventHandler h)
        {
            AddItem(menu.Items, text, h);
        }

        private static void AddSep(ContextMenuStrip menu)
        {
            menu.Items.Add(new ToolStripSeparator());
        }

        /// <summary>
        /// A real menu bar, the way a desktop tool exposes its commands. Everything the
        /// toolbar can do is reachable here too, plus the rarely used items.
        /// </summary>
        private void BuildMenuBar()
        {
            _menuBar = new Panel { Dock = DockStyle.Top, Height = 26, BackColor = Ui.Card, Tag = "card" };
            _menuBar.Paint += MenuBar_Paint;
            _menuBar.MouseMove += MenuBar_MouseMove;
            _menuBar.MouseLeave += MenuBar_MouseLeave;
            _menuBar.MouseDown += MenuBar_MouseDown;

            ContextMenuStrip file = NewMenu();
            AddItem(file, "新建连接", delegate { NewConnection(); });
            AddItem(file, "编辑连接", delegate { EditSelected(); });
            AddItem(file, "删除连接", delegate { DeleteSelected(); });
            AddSep(file);
            AddItem(file, "批量导入主机...", delegate { ImportHosts(); });
            AddItem(file, "导出台账 CSV...", delegate { ExportCsv(); });
            AddSep(file);
            AddItem(file, "退出", delegate { this.Close(); });

            ContextMenuStrip edit = NewMenu();
            AddItem(edit, "复制一份", delegate { DuplicateSelected(); });
            AddSep(edit);
            AddItem(edit, "搜索主机", delegate { _search.Focus(); _search.SelectAll(); });
            AddSep(edit);
            AddItem(edit, "锁定台账", delegate { LockNow(); });
            AddItem(edit, "主密码 / 自动锁定...", delegate { ShowVaultSettings(); });

            ContextMenuStrip view = NewMenu();
            _mFit = new ToolStripMenuItem("远程画面跟随窗口大小");
            _mFit.Click += delegate { ToggleFit(); };
            _mFit.Checked = Ui.FitToWindow;
            view.Items.Add(_mFit);
            AddItem(view, "深色 / 浅色主题", delegate { ToggleTheme(); });
            AddSep(view);
            AddItem(view, "多画面宫格", delegate { ToggleGrid(); });
            AddItem(view, "会话截图", delegate { CaptureSession(); });
            _mFullScreen = new ToolStripMenuItem("切换全屏");
            _mFullScreen.Click += delegate { ToggleFullScreen(); };
            view.Items.Add(_mFullScreen);
            AddSep(view);
            AddItem(view, "关闭当前标签", delegate { CloseCurrentTab(); });
            AddItem(view, "关闭所有标签", delegate { CloseAllTabs(); });

            ContextMenuStrip tools = NewMenu();
            AddItem(tools, "局域网扫描 / 发现主机...", delegate { ShowLanScan(); });
            AddItem(tools, "立即重新探测在线状态", delegate { StartProbe(true); });
            AddSep(tools);
            AddItem(tools, "文件共享 / 传输", delegate { ShowFileTransfer(); });
            AddItem(tools, "SSH 标签（终端 + 文件同屏）...", delegate { OpenSshPicker(); });
            AddItem(tools, "发送 Ctrl+Alt+Del（安全键）", delegate { SendSecureKey(); });
            AddSep(tools);
            AddItem(tools, "批量连接整个分组", delegate { BatchConnectGroup(); });
            AddItem(tools, "将当前会话保存到台账", delegate { SaveCurrentToBook(); });
            AddSep(tools);
            AddItem(tools, "刷新列表", delegate { BuildTree(CleanFilter()); });

            ContextMenuStrip help = NewMenu();
            AddItem(help, "连接历史", delegate { ShowHistory(); });
            AddItem(help, "清空连接历史", delegate { ClearHistory(); });
            AddSep(help);
            AddItem(help, "环境自检", delegate { ShowDiagnostics(); });
            AddItem(help, "快捷键说明", delegate { ShowShortcuts(); });
            AddItem(help, "关于 RemoteHub", delegate { ShowAbout(); });

            _menuTitles.Add("文件"); _menuPopups.Add(file);
            _menuTitles.Add("编辑"); _menuPopups.Add(edit);
            _menuTitles.Add("视图"); _menuPopups.Add(view);
            _menuTitles.Add("工具"); _menuPopups.Add(tools);
            _menuTitles.Add("帮助"); _menuPopups.Add(help);
            // Reset the open/hover state whenever a popup closes (item picked, Esc,
            // or a click elsewhere) so hover behaviour starts clean next time.
            foreach (ContextMenuStrip m in _menuPopups) m.Closed += MenuPopup_Closed;
        }

        private void MenuPopup_Closed(object sender, EventArgs e)
        {
            _menuOpen = -1;
            _menuSwitchTimer.Stop();
            _menuArmed = false;   // require the pointer to leave before re-opening
            _menuHover = -1;
            _menuBar.Invalidate();
        }

        private void MenuSwitchTimer_Tick(object sender, EventArgs e)
        {
            if (_menuOpen < 0) { _menuSwitchTimer.Stop(); return; }
            Point local = _menuBar.PointToClient(Cursor.Position);
            // Only switch while the pointer is back on the menu-bar strip itself.
            // Down inside the popup it belongs to the dropdown, so leave it alone.
            if (local.Y < 0 || local.Y >= _menuBar.Height) return;
            int hovered = MenuIndexAt(local.X);
            if (hovered < 0 || hovered == _menuOpen) return;
            try { _menuPopups[_menuOpen].Close(); } catch { }
            _menuOpen = -1;
            OpenMenu(hovered);
        }

        private void MenuBar_MouseLeave(object sender, EventArgs e)
        {
            _menuArmed = true;    // re-arm only after the pointer has left the bar
            // Keep the active title highlighted while its menu is open: the pointer
            // has only moved down into the popup, the command is still pending.
            if (_menuOpen < 0) { _menuHover = -1; _menuBar.Invalidate(); }
        }

        private int MenuTitleWidth(int i)
        {
            // TextRenderer's measurement already contains the internal padding of the
            // glyph run, so only a small amount is added on top. Adding a generous
            // constant here is what used to push the menu items far apart.
            int w = TextRenderer.MeasureText(_menuTitles[i], Ui.F(9F)).Width;
            return w + 4;
        }

        private int MenuTitleStart(int i)
        {
            int x = 4;
            for (int k = 0; k < i; k++) x += MenuTitleWidth(k);
            return x;
        }

        private int MenuIndexAt(int x)
        {
            for (int i = 0; i < _menuTitles.Count; i++)
            {
                int s = MenuTitleStart(i);
                if (x >= s && x < s + MenuTitleWidth(i)) return i;
            }
            return -1;
        }

        private void MenuBar_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (SolidBrush bg = new SolidBrush(Ui.Card)) g.FillRectangle(bg, _menuBar.ClientRectangle);
            for (int i = 0; i < _menuTitles.Count; i++)
            {
                int s = MenuTitleStart(i);
                int w = MenuTitleWidth(i);
                bool hot = i == _menuHover;
                if (hot)
                    using (SolidBrush b = new SolidBrush(Ui.AccentSoft))
                        g.FillRectangle(b, s, 0, w, _menuBar.Height);
                // GDI drawing (TextRenderer) matches the measurement used for the hit
                // areas; GDI+ DrawString measured differently and drifted under DPI scaling.
                TextRenderer.DrawText(g, _menuTitles[i], Ui.F(9F),
                    new Rectangle(s + 2, 0, w - 4, _menuBar.Height),
                    hot ? Ui.Accent : Ui.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
            using (Pen p = new Pen(Ui.Border))
                g.DrawLine(p, 0, _menuBar.Height - 1, _menuBar.Width, _menuBar.Height - 1);
        }

        private void MenuBar_MouseMove(object sender, MouseEventArgs e)
        {
            int idx = MenuIndexAt(e.Location.X);
            if (idx != _menuHover) { _menuHover = idx; _menuBar.Invalidate(); }
            // When a menu is open it captures the mouse; switching between titles is
            // handled by _menuSwitchTimer polling the cursor instead.
            if (idx < 0 || _menuOpen >= 0 || !_menuArmed) return;
            OpenMenu(idx);
        }

        private void MenuBar_MouseDown(object sender, MouseEventArgs e)
        {
            int idx = MenuIndexAt(e.Location.X);
            if (idx < 0) return;
            if (_menuOpen == idx)
            {
                // Clicking the open title toggles it shut.
                try { _menuPopups[idx].Close(); } catch { }
                return;
            }
            if (_menuOpen >= 0) { try { _menuPopups[_menuOpen].Close(); } catch { } _menuOpen = -1; }
            OpenMenu(idx);
        }

        /// <summary>Opens a menu anchored under its title, tracking it for hover switching.</summary>
        private void OpenMenu(int idx)
        {
            if (idx < 0 || idx >= _menuPopups.Count) return;
            _menuOpen = idx;
            _menuHover = idx;
            _menuArmed = false;   // don't re-open until the pointer leaves the bar
            _menuBar.Invalidate();
            _menuPopups[idx].Show(_menuBar, new Point(MenuTitleStart(idx), _menuBar.Height));
            _menuSwitchTimer.Start();
        }

        /// <summary>Overflow button: recent sessions, one click to reconnect.</summary>
        private void ShowRecentMenuNow()
        {
            if (_moreMenu != null && _moreMenu.Visible)
            {
                try { _moreMenu.Close(); } catch { }
                return;
            }
            if (_moreMenu != null) { try { _moreMenu.Dispose(); } catch { } }
            _moreMenu = NewMenu();
            _moreMenu.Closed += delegate
            {
                // 悬停定时器按需创建，可能尚未存在：这里必须判空，否则菜单关闭即空引用。
                if (_moreHoverTimer != null)
                {
                    try { _moreHoverTimer.Stop(); _moreHoverTimer.Dispose(); } catch { }
                    _moreHoverTimer = null;
                }
                if (_moreMenu != null) { try { _moreMenu.Dispose(); } catch { } }
                _moreMenu = null;
            };
            List<SessionRecord> rows = RecentRows(8);
            if (rows.Count == 0)
            {
                ToolStripMenuItem none = new ToolStripMenuItem("（暂无记录）");
                none.Enabled = false;
                _moreMenu.Items.Add(none);
            }
            else
            {
                foreach (SessionRecord r in rows)
                {
                    SessionRecord rec = r;
                    string label = (string.IsNullOrEmpty(r.Name) ? r.Address : r.Name) +
                                   "    " + r.Address;
                    ToolStripMenuItem it = new ToolStripMenuItem(label);
                    it.Click += delegate { ConnectRecent(rec); };
                    _moreMenu.Items.Add(it);
                }
                _moreMenu.Items.Add(new ToolStripSeparator());
                ToolStripMenuItem more = new ToolStripMenuItem("连接历史...");
                more.Click += delegate { ShowHistory(); };
                _moreMenu.Items.Add(more);
            }
            _moreMenu.Show(_btnMore, new Point(-190, _btnMore.Height + 2));
        }

        private void ConnectRecent(SessionRecord r)
        {
            string addr = r.Address ?? "";
            string host = addr;
            int port = 3389;
            int colon = addr.LastIndexOf(':');
            if (colon > 0)
            {
                int p;
                if (int.TryParse(addr.Substring(colon + 1), out p) && p > 0 && p <= 65535)
                {
                    host = addr.Substring(0, colon);
                    port = p;
                }
            }

            foreach (ConnectionInfo c in _store.Items)
                if (string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase) &&
                    c.Port == port)
                {
                    OpenConnection(c.Clone());
                    return;
                }

            ConnectionInfo temp = new ConnectionInfo();
            temp.Name = string.IsNullOrEmpty(r.Name) ? host : r.Name;
            temp.Host = host;
            temp.Port = port;
            temp.UserName = r.UserName ?? "";
            temp.Group = "临时连接";
            temp.ShareDrives = true;
            temp.ShareClipboard = true;
            OpenConnection(temp);
        }

        private void AddTool(string text, UiIcon icon, RhButtonKind kind, int width,
                             EventHandler handler, bool separatorAfter)
        {
            RhButton b = new RhButton
            {
                Text = "",                      // icon only, the name lives in the tooltip
                Icon = icon,
                Kind = kind,
                Size = new Size(width, 26),
                TabStop = false
            };
            b.Click += handler;
            if (_tip != null) _tip.SetToolTip(b, text);
            _toolButtons.Add(b);
            _sepFlags.Add(separatorAfter);
            _toolBar.Controls.Add(b);
        }

        // ==================== frameless window plumbing ====================

        private const int WM_NCHITTEST = 0x84;
        private const int WM_NCLBUTTONDOWN = 0xA1;
        private const int HTCAPTION = 2;
        private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13,
                          HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
        private const int RESIZE_GRIP = 6;

        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                // No CS_DROPSHADOW: Windows draws that shadow around the window *rectangle*,
                // so a rounded (Region-clipped) frame would still cast four square corners.
                return cp;
            }
        }

        /// <summary>Rounds the window corners while floating; maximised windows stay square.</summary>
        private void ApplyWindowShape()
        {
            if (WindowState == FormWindowState.Maximized)
            {
                this.Padding = new Padding(0);
                Ui.RoundWindow(this, 0);
                return;
            }
            this.Padding = new Padding(0);
            Ui.RoundWindow(this, Ui.WindowRadius);
            _btnMax.Glyph = CapGlyph.Maximize;
            _btnMax.Invalidate();
        }

        private void ToggleMaximize()
        {
            if (WindowState == FormWindowState.Maximized)
            {
                WindowState = FormWindowState.Normal;
                _btnMax.Glyph = CapGlyph.Maximize;
            }
            else
            {
                // Without MaximizedBounds a borderless window covers the taskbar.
                MaximizedBounds = Screen.FromControl(this).WorkingArea;
                WindowState = FormWindowState.Maximized;
                _btnMax.Glyph = CapGlyph.Restore;
            }
            ApplyWindowShape();
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_header == null) return;
            bool max = WindowState == FormWindowState.Maximized;
            Ui.RoundWindow(this, max ? 0 : Ui.WindowRadius);
            int want = 0;
            if (Padding.Left != want) Padding = new Padding(want);
            if (_lock != null) _lock.SetBounds(0, 0, ClientSize.Width, ClientSize.Height);
        }

        private void TitleBar_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (e.Clicks == 2) { ToggleMaximize(); return; }
            ReleaseCapture();
            SendMessage(this.Handle, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_NCHITTEST && WindowState == FormWindowState.Normal)
            {
                base.WndProc(ref m);
                if ((int)m.Result != 1) return;   // not HTCLIENT: let children handle it
                int screenX = (short)(m.LParam.ToInt32() & 0xFFFF);
                int screenY = (short)((m.LParam.ToInt32() >> 16) & 0xFFFF);
                Point p = PointToClient(new Point(screenX, screenY));
                int g = RESIZE_GRIP;
                bool left = p.X <= g, right = p.X >= ClientSize.Width - g - 1;
                bool top = p.Y <= g, bottom = p.Y >= ClientSize.Height - g - 1;
                if (top && left) m.Result = (IntPtr)HTTOPLEFT;
                else if (top && right) m.Result = (IntPtr)HTTOPRIGHT;
                else if (bottom && left) m.Result = (IntPtr)HTBOTTOMLEFT;
                else if (bottom && right) m.Result = (IntPtr)HTBOTTOMRIGHT;
                else if (left) m.Result = (IntPtr)HTLEFT;
                else if (right) m.Result = (IntPtr)HTRIGHT;
                else if (top) m.Result = (IntPtr)HTTOP;
                else if (bottom) m.Result = (IntPtr)HTBOTTOM;
                return;
            }
            base.WndProc(ref m);
        }

        private enum CapGlyph { Minimize, Maximize, Restore, Close }

        /// <summary>Flat caption button: 36x36 hover surface, glyph drawn with pen strokes.</summary>
        private sealed class CapButton : Control
        {
            private bool _hover;
            private CapGlyph _glyph;

            public CapGlyph Glyph { get { return _glyph; } set { _glyph = value; Invalidate(); } }

            public CapButton(CapGlyph glyph)
            {
                _glyph = glyph;
                SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                         ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
                Size = new Size(36, 36);
                Cursor = Cursors.Default;
            }

            protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

            protected override void OnPaint(PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Ui.Header);

                bool close = _glyph == CapGlyph.Close;
                if (_hover)
                    using (SolidBrush b = new SolidBrush(close ? Ui.Danger : Ui.SidebarHover))
                        g.FillRectangle(b, ClientRectangle);

                Color ink = close && _hover ? Color.White : (Ui.Dark ? Color.FromArgb(200, 205, 215) : Color.FromArgb(90, 98, 112));
                using (Pen p = new Pen(ink, 1.1f))
                {
                    int cx = Width / 2, cy = Height / 2;
                    switch (_glyph)
                    {
                        case CapGlyph.Minimize:
                            g.DrawLine(p, cx - 5, cy + 1, cx + 5, cy + 1);
                            break;
                        case CapGlyph.Maximize:
                            g.DrawRectangle(p, cx - 5, cy - 5, 10, 10);
                            break;
                        case CapGlyph.Restore:
                            g.DrawRectangle(p, cx - 5, cy - 4, 8, 8);
                            g.DrawLine(p, cx - 2, cy - 6, cx + 5, cy - 6);
                            g.DrawLine(p, cx + 5, cy - 6, cx + 5, cy + 1);
                            break;
                        case CapGlyph.Close:
                            g.DrawLine(p, cx - 4, cy - 4, cx + 5, cy + 5);
                            g.DrawLine(p, cx + 5, cy - 4, cx - 4, cy + 5);
                            break;
                    }
                }
            }
        }

        private void BuildSidebar()
        {
            // 台账头：标题 + 主机计数 + 新建（设计稿 .side-h 42px）。
            _sideHead = new Panel { Dock = DockStyle.Top, Height = 42, Tag = "sidepanel", BackColor = Ui.Sidebar };
            _sideHead.Paint += SideHead_Paint;
            _btnSideNew = new RhButton
            {
                Text = "", Icon = UiIcon.Plus, Kind = RhButtonKind.Icon,
                Size = new Size(24, 24), TabStop = false
            };
            _btnSideNew.Click += delegate { NewConnection(); };
            _sideHead.Controls.Add(_btnSideNew);
            _sideHead.Resize += delegate { _btnSideNew.Location = new Point(_sideHead.Width - 34, 9); };

            // 分段筛选：全部 / 在线 / SSH（设计稿 .seg）。计数直接画在标签后面。
            _segBar = new Panel { Dock = DockStyle.Top, Height = 32, Tag = "sidepanel", BackColor = Ui.Sidebar };
            _segBar.Paint += SegBar_Paint;
            _segBar.MouseMove += SegBar_MouseMove;
            _segBar.MouseLeave += delegate { _hoverSeg = -1; _segBar.Invalidate(); };
            _segBar.MouseDown += SegBar_MouseDown;

            // 搜索框 30px，右侧有一个「/」键帽提示。
            // 40 = 30px field + the 10px gap the design leaves under it; the tree then
            // starts at exactly 210px, as in the mock.
            _searchWrap = new Panel { Dock = DockStyle.Top, Height = 40, Tag = "sidepanel", BackColor = Ui.Sidebar };
            _searchBox = new Panel { Tag = "plain", BackColor = Ui.Sidebar };
            _searchBox.Paint += SearchBox_Paint;
            _search = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Ui.Panel,
                ForeColor = Ui.Text,
                Font = Ui.NewF(8.25F),
                Location = new Point(30, 8),
                Size = new Size(180, 17),
                Tag = "sidefield"
            };
            _search.TextChanged += SearchTextChanged;
            _search.HandleCreated += delegate
            {
                try { SendMessage(_search.Handle, EM_SETCUEBANNER, (IntPtr)1, "搜索名称 / IP / 备注"); }
                catch { }
            };
            _searchBox.Controls.Add(_search);
            _searchWrap.Controls.Add(_searchBox);
            _searchWrap.Resize += delegate { LayoutSidebar(); };

            // 台账底部：新建主机 + 「N 台 · M 分组」。
            _sideFoot = new Panel { Dock = DockStyle.Bottom, Height = 44, Tag = "sidefoot", BackColor = Ui.Sidebar };
            _sideFoot.Paint += SideFoot_Paint;
            _btnSideImport = new RhButton
            {
                Text = "新建主机",
                Icon = UiIcon.Plus,
                Kind = RhButtonKind.Tool,
                Size = new Size(112, 26),
                Location = new Point(8, 9)
            };
            _btnSideImport.Click += delegate { NewConnection(); };
            _sideCount = new Label
            {
                Text = "0 台 · 0 分组",
                Size = new Size(120, 18),
                Font = Ui.NewF(6.9F),
                ForeColor = Ui.Text3,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleRight,
                Tag = "sidemuted"
            };
            _sideFoot.Controls.Add(_btnSideImport);
            _sideFoot.Controls.Add(_sideCount);
            _sideFoot.Resize += delegate
            {
                _sideCount.Location = new Point(Math.Max(0, _sideFoot.Width - 128), 13);
            };

            _tree = new TreeView
            {
                Dock = DockStyle.Fill,
                BackColor = Ui.Sidebar,
                ForeColor = Ui.Text,
                BorderStyle = BorderStyle.None,
                DrawMode = TreeViewDrawMode.OwnerDrawAll,
                ShowLines = false,
                ShowPlusMinus = false,
                HideSelection = false,
                FullRowSelect = true,
                Indent = 0,
                ItemHeight = 45,     // 设计稿主机行 45px（卡片 40 + 上下 5）
                Font = Ui.NewF(8.25F),
                ShowNodeToolTips = true,
                Tag = "tree"
            };
            _tree.DrawNode += Tree_DrawNode;
            _tree.DoubleClick += delegate { ConnectSelected(); };
            _tree.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { ConnectSelected(); e.Handled = true; }
                if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
            };
            _tree.MouseMove += delegate(object s, MouseEventArgs e)
            {
                TreeNode n = _tree.GetNodeAt(e.Location);
                if (n != _hoverNode) { _hoverNode = n; _tree.Invalidate(); }
            };
            _tree.MouseLeave += delegate { _hoverNode = null; _tree.Invalidate(); };
            _tree.MouseDown += delegate(object s, MouseEventArgs e)
            {
                TreeNode n = _tree.GetNodeAt(e.Location);
                if (n == null || n.Nodes.Count == 0 || e.Button != MouseButtons.Left) return;
                // 折叠箭头画在左边 14px，点它才折叠；点行体是选中。
                if (e.X >= 8 && e.X <= 26) { n.Toggle(); _tree.Invalidate(); }
            };

            _treeMenu = new ContextMenuStrip { Renderer = new UiToolStripRenderer(), Font = Ui.NewF(9F) };
            _treeMenu.Items.Add("连接", null, delegate { ConnectSelected(); });
            _treeMenu.Items.Add("批量连接本组", null, delegate { BatchConnectGroup(); });
            _treeMenu.Items.Add(new ToolStripSeparator());
            _treeMenu.Items.Add("编辑", null, delegate { EditSelected(); });
            _treeMenu.Items.Add("复制一份", null, delegate { DuplicateSelected(); });
            _treeMenu.Items.Add("删除", null, delegate { DeleteSelected(); });
            _treeMenu.Items.Add(new ToolStripSeparator());
            _treeMenu.Items.Add("在此分组新建", null, delegate { NewConnection(); });
            _tree.ContextMenuStrip = _treeMenu;

            _treeEmpty = new Label
            {
                Dock = DockStyle.Fill,
                Text = "没有主机\r\n\r\n点下方「新建主机」添加",
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Ui.Text3,
                BackColor = Ui.Sidebar,
                Font = Ui.NewF(8.25F),
                Tag = "sidebar"
            };
        }

        private void LayoutSidebar()
        {
            if (_searchWrap != null && _searchBox != null)
            {
                _searchBox.SetBounds(12, 0, Math.Max(80, _searchWrap.Width - 24), 30);
                _search.SetBounds(30, 7, Math.Max(40, _searchBox.Width - 58), 17);
                Ui.RoundRegion(_searchBox, 7);
            }
            if (_sideFoot != null && _btnSideImport != null)
                _btnSideImport.SetBounds(8, 9, 112, 26);
            if (_sideFoot != null && _sideCount != null)
                _sideCount.Location = new Point(Math.Max(0, _sideFoot.Width - 128), 13);
            if (_sideHead != null && _btnSideNew != null)
                _btnSideNew.Location = new Point(_sideHead.Width - 34, 9);
        }

        private void BuildWorkspace()
        {
            _tabs = new RhTabControl
            {
                Dock = DockStyle.Fill,
                Appearance = TabAppearance.Normal,
                DrawMode = TabDrawMode.OwnerDrawFixed,
                SizeMode = TabSizeMode.Fixed,
                ItemSize = new Size(186, 42),
                Padding = new Point(9, 0),
                Font = Ui.NewF(8.625F),
                BackColor = Ui.Panel,
                Tag = "panel"
            };
            _tabs.PaintStrip = Tabs_PaintStrip;
            _tabs.SelectedIndexChanged += delegate
            {
                SyncUi();
                ScheduleFit();
                InvalidateStrip();
                // Switching to a Linux tab should put the caret in its shell,
                // otherwise the first keystrokes go nowhere.
                Session cur = CurrentSession();
                if (cur != null && cur.Ssh != null) cur.Ssh.FocusTerminal();
            };
            _tabs.Resize += delegate { ScheduleFit(); InvalidateStrip(); };
            _tabs.MouseDown += Tabs_MouseDown;
            _tabs.MouseMove += Tabs_MouseMove;
            _tabs.MouseLeave += Tabs_MouseLeave;

            // 一个 TabPage 都没有时，原生 TabControl 的标签带高度塌成 0，
            // 于是空态窗口顶部就少了一条 42px 的标签带（设计稿里它一直都在）。
            // 这里用一条同高的小面板顶上，几何、配色、鼠标行为与有会话时完全一致。
            _strip = new Panel { Dock = DockStyle.Top, Height = TabStripHeight, BackColor = Ui.Panel, Tag = "panel" };
            _strip.Paint += Strip_Paint;
            _strip.MouseDown += Tabs_MouseDown;
            _strip.MouseMove += Tabs_MouseMove;
            _strip.MouseLeave += Tabs_MouseLeave;
            _strip.Resize += delegate { InvalidateStrip(); };

            _tabMenu = new ContextMenuStrip { Renderer = new UiToolStripRenderer(), Font = Ui.NewF(9F) };
            _tabMenu.Items.Add("重连", null, delegate { ReconnectCurrent(); });
            _tabMenu.Items.Add("断开", null, delegate { DisconnectCurrent(); });
            _tabMenu.Items.Add("全屏", null, delegate { ToggleFullScreen(); });
            _tabMenu.Items.Add("发送 Ctrl+Alt+Del（安全键）", null, delegate { SendSecureKey(); });
            _tabMenu.Items.Add("文件共享 / 传输", null, delegate { ShowFileTransfer(); });
            _tabMenu.Items.Add("会话截图", null, delegate { CaptureSession(); });
            _tabMenu.Items.Add("多画面宫格", null, delegate { ToggleGrid(); });
            _tabMenu.Items.Add(new ToolStripSeparator());
            _tabMenu.Items.Add("关闭当前标签", null, delegate { CloseCurrentTab(); });
            _tabMenu.Items.Add("关闭其他标签", null, delegate { CloseOtherTabs(); });
            _tabMenu.Items.Add("关闭所有标签", null, delegate { CloseAllTabs(); });

            _grid = new SessionGrid { Dock = DockStyle.Fill, Visible = false };
            _grid.Activate += Grid_Activate;

            // 空态页自己算边界（不参与 Dock）：它必须落在标签带下面，
            // 而标签带在空态时是 _strip、有会话时是 TabControl 自带的条，两者高度都是 42。
            _welcome = new Panel { Tag = "welcome", BackColor = Ui.Surface };
            _welcome.Paint += Welcome_Paint;
            _welcome.Resize += delegate { LayoutWelcome(); };
        }

        private void BuildStatusBar()
        {
            _statusBar = new Panel { Dock = DockStyle.Bottom, Height = 28, Tag = "status", BackColor = Ui.StatusBar };
            _statusBar.Paint += StatusBar_Paint;
            _lblMsg = new Label
            {
                Text = "就绪 · 台账已加载",
                Location = new Point(24, 2),
                Size = new Size(600, 24),
                Font = Ui.NewF(7.9F),
                ForeColor = Ui.Text2,
                BackColor = Color.Transparent,
                TextAlign = ContentAlignment.MiddleLeft,
                Tag = "sub"
            };
            _statusBar.Controls.Add(_lblMsg);
            // 初始就必须有内容：状态栏右侧的四格是常驻读数，不是「有会话才出现」。
            _statusPanes[0] = "在线 0";
            _statusPanes[1] = "标签 0";
            _statusPanes[2] = "主机 0";
            _statusPanes[3] = "可达 0/0";
            _statusBar.Resize += delegate
            {
                _lblMsg.Width = Math.Max(150, _statusBar.Width - 240);
            };
            _statusDot = Ui.Ok;
        }

        // ==================== layout ====================

        /// <summary>顶栏高度与品牌块宽度，布局与绘制共用同一组常量。</summary>
        // 设计稿尺寸（1120×648 画布 1:1）：顶栏 50 · 工具条 46 · 台账 250 · 标签条 42。
        private const int ChromeHeight = 50;
        private const int ToolStripHeight = 46;
        private const int SideWidth = 250;
        private const int BrandWidth = 152;

        private void LayoutHeader()
        {
            if (_header == null) return;
            int w = _header.Width;
            int h = _header.Height;
            if (h <= 0) h = ChromeHeight;

            // 窗口按钮占满顶栏高度（设计稿 .win button 40x50），依次贴右缘。
            _btnClose.Size = new Size(40, h);
            _btnMax.Size = new Size(40, h);
            _btnMin.Size = new Size(40, h);
            _btnClose.Location = new Point(w - 40, 0);
            _btnMax.Location = new Point(w - 80, 0);
            _btnMin.Location = new Point(w - 120, 0);

            _btnTheme.Location = new Point(_btnMin.Left - 34, (h - 30) / 2);

            if (_livePill != null)
            {
                int pw = LivePillWidth();
                _livePill.Size = new Size(pw, 24);
                _livePill.Location = new Point(_btnTheme.Left - pw - 6, (h - 24) / 2);
                // Pill, not a rectangle: without the region the panel's square BackColor
                // peeks out behind the painted capsule.
                Ui.RoundRegion(_livePill, 12);
            }

            // 命令条居中；两端都要让位，别的控件压上来就是错的。
            if (_cmdWrap != null)
            {
                int left = BrandWidth + 14;
                int right = (_livePill != null && _livePill.Visible ? _livePill.Left : _btnTheme.Left) - 14;
                int avail = Math.Max(160, right - left);
                int cw = Math.Min(400, avail);
                _cmdWrap.Size = new Size(cw, 31);
                _cmdWrap.Location = new Point(left + (avail - cw) / 2, (h - 31) / 2);
                Ui.RoundRegion(_cmdWrap, 8);
            }
            _header.Invalidate();
            LayoutToolbar();
        }

        private void LayoutToolbar()
        {
            if (_toolBar == null) return;
            int h = _toolBar.Height > 0 ? _toolBar.Height : ToolStripHeight;
            int y = (h - 30) / 2;

            // 右侧先定位：快速连接 212 + 连接 58 + 更多 30，间隔 6/4。
            int right = _toolBar.Width - 10;
            if (_btnMore != null) { _btnMore.Location = new Point(right - 30, y); right -= 34; }
            if (_btnQuick != null) { _btnQuick.Location = new Point(right - 58, y); right -= 64; }
            if (_quickWrap != null)
            {
                _quickWrap.SetBounds(right - 212, y, Math.Max(120, 212), 30);
                _quickWrap.Visible = right - 212 > 240;
            }
            if (_btnQuick != null) _btnQuick.Visible = _quickWrap == null || _quickWrap.Visible;
            if (_btnMore != null) _btnMore.Visible = true;

            int limit = right - 12;
            int x = 10;
            _seps.Clear();
            // Re-measure the labels on the toolbar's own DC: a desktop DC answers in 96 DPI
            // while the window paints at the display DPI, so measuring once in BuildHeader
            // made the buttons narrower than the text they have to hold.
            Graphics tg = _toolBar.IsHandleCreated ? _toolBar.CreateGraphics() : null;
            try
            {
                for (int i = 0; i < _toolButtons.Count; i++)
                {
                    RhButton b = _toolButtons[i];
                    int tw = Ui.MeasureGdi(b.Text, Ui.Px(11.5F));
                    if (tw > 0 && b.Width != tw + 40) b.Width = tw + 40;
                    if (_sepFlags[i]) { _seps.Add(x + 3); x += 13; }
                    bool fit = x + b.Width <= limit;
                    b.Visible = fit;
                    if (!fit) continue;
                    b.Location = new Point(x, y);
                    x += b.Width + 3;
                }
            }
            finally
            {
                if (tg != null) tg.Dispose();
            }
            _toolBar.Invalidate();
        }
        private void LayoutWelcome()
        {
            if (_welcome == null) return;
            Control host = _welcome.Parent;
            if (host != null)
            {
                int top = (_strip != null && _strip.Visible) ? _strip.Height : TabStripHeight;
                int bottom = _statusBar != null ? _statusBar.Height : 0;
                Rectangle r = new Rectangle(0, top, host.ClientSize.Width,
                    Math.Max(0, host.ClientSize.Height - top - bottom));
                if (_welcome.Bounds != r) _welcome.Bounds = r;
            }
            _welcome.Invalidate();
        }

        // ==================== painting ====================

        private void TitleBar_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (SolidBrush bg = new SolidBrush(Ui.Panel)) g.FillRectangle(bg, _header.ClientRectangle);

            // 品牌：25px 渐变方块 + 名称 + 版本胶囊（设计稿 .brand / .mark / .ver）。
            Rectangle mark = new Rectangle(13, (_header.Height - 25) / 2, 25, 25);
            using (LinearGradientBrush lg = new LinearGradientBrush(
                new Rectangle(mark.X, mark.Y, mark.Width, mark.Height),
                Ui.Accent, Ui.AccentHover, 145f))
                Ui.FillRound(g, lg, mark, 7);
            Ui.DrawLogoMark(g, new Rectangle(mark.X + 5, mark.Y + 5, 15, 15), Color.White);

            Font brandFont = Ui.PxBold(12.5F);
            Size brandSize = TextRenderer.MeasureText("RemoteHub", brandFont);
            Rectangle textArea = new Rectangle(mark.Right + 8, 0, brandSize.Width + 4, _header.Height);
            TextRenderer.DrawText(g, "RemoteHub", brandFont, textArea,
                Ui.Text, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            string ver = ShortVersion();
            Rectangle verRect = new Rectangle(textArea.Right + 3, (_header.Height - 15) / 2,
                TextRenderer.MeasureText(ver, Ui.Px(9.5F)).Width + 10, 15);
            using (Pen vp = new Pen(Ui.Line)) Ui.DrawRound(g, vp, verRect, 4);
            TextRenderer.DrawText(g, ver, Ui.Px(9.5F), verRect, Ui.Text3,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            using (Pen p = new Pen(Ui.Line))
                g.DrawLine(p, 0, _header.Height - 1, _header.Width, _header.Height - 1);
        }

        private static string ShortVersion()
        {
            try
            {
                Version v = new Version(Application.ProductVersion);
                return v.Major + "." + v.Minor;
            }
            catch { return "1.11"; }
        }

        /// <summary>顶栏命令条：搜索图标 + 提示语 + Ctrl K 键帽。整块点开命令面板。</summary>
        private void CmdWrap_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            Rectangle r = new Rectangle(0, 0, _cmdWrap.Width - 1, _cmdWrap.Height - 1);
            using (SolidBrush b = new SolidBrush(Ui.Panel2)) Ui.FillRound(g, b, r, 8);
            using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, r, 8);

            Ui.DrawIcon(g, UiIcon.Search, new Rectangle(10, (r.Height - 13) / 2, 13, 13), Ui.Text3, 1.7f);

            // 键帽先量，文字区域在它左边截断，避免长提示语压到键帽上。
            string kbd = "Ctrl K";
            int kw = TextRenderer.MeasureText(kbd, Ui.Px(9.5F)).Width + 10;
            Rectangle kb = new Rectangle(r.Right - kw - 8, (r.Height - 16) / 2, kw, 16);
            TextRenderer.DrawText(g, "搜索主机，或输入 IP 直接连接…", Ui.Px(11.5F),
                new Rectangle(31, 0, Math.Max(40, kb.Left - 38), r.Height), Ui.Text3,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

            using (SolidBrush b = new SolidBrush(Ui.Panel)) Ui.FillRound(g, b, kb, 4);
            using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, kb, 4);
            TextRenderer.DrawText(g, kbd, Ui.Px(9.5F), kb, Ui.Text3,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        private string LivePillText(out Color dot)
        {
            Session cur = CurrentSession();
            dot = Ui.Text3;
            if (cur == null) return "未连接";
            if (cur.Ssh != null)
            {
                dot = cur.Ssh.IsAlive ? Ui.Ssh : Color.FromArgb(90, Ui.Ssh);
                return cur.Ssh.IsAlive ? "SSH 已连接" : "SSH 断开";
            }
            bool on = cur.Host != null && !cur.Host.IsDisposed && cur.Host.IsOnline;
            dot = on ? Ui.Ok : Ui.Text3;
            return on ? "RDP 已连接" : "RDP 未连接";
        }

        private int LivePillWidth()
        {
            Color dot;
            string t = LivePillText(out dot);
            return TextRenderer.MeasureText(t, Ui.Px(10.5F)).Width + 32;
        }

        private void LivePill_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            Color dot;
            string text = LivePillText(out dot);
            Rectangle r = new Rectangle(0, 0, _livePill.Width - 1, _livePill.Height - 1);
            using (SolidBrush b = new SolidBrush(Ui.Panel2)) Ui.FillRound(g, b, r, r.Height / 2);
            using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, r, r.Height / 2);
            using (SolidBrush db = new SolidBrush(dot)) g.FillEllipse(db, 9, r.Height / 2 - 3, 6, 6);
            TextRenderer.DrawText(g, text, Ui.Px(10.5F),
                new Rectangle(21, 0, r.Width - 26, r.Height), Ui.Text2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        private void ToolBar_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (SolidBrush bg = new SolidBrush(Ui.Panel)) g.FillRectangle(bg, _toolBar.ClientRectangle);
            using (Pen p = new Pen(Ui.Line))
            {
                int y = _toolBar.Height;
                foreach (int sx in _seps) g.DrawLine(p, sx, (y - 18) / 2, sx, (y + 18) / 2);
                g.DrawLine(p, 0, y - 1, _toolBar.Width, y - 1);
            }
        }

        private void SearchBox_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, _searchBox.Width - 1, _searchBox.Height - 1);
            using (SolidBrush b = new SolidBrush(Ui.Panel)) Ui.FillRound(g, b, r, 7);
            using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, r, 7);
            Ui.DrawIcon(g, UiIcon.Search, new Rectangle(9, (r.Height - 13) / 2, 13, 13), Ui.Text3, 1.7f);

            // 「/」键帽：和顶栏的 Ctrl K 同一套画法，暗示这栏也能用键盘直达。
            string kbd = "/";
            Rectangle kb = new Rectangle(r.Right - 21, (r.Height - 16) / 2, 14, 16);
            if (string.IsNullOrEmpty(_search.Text))
            {
                using (SolidBrush b = new SolidBrush(Ui.Panel2)) Ui.FillRound(g, b, kb, 4);
                using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, kb, 4);
                TextRenderer.DrawText(g, kbd, Ui.Px(9.5F), kb, Ui.Text3,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }

        private void SideHead_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (SolidBrush b = new SolidBrush(Ui.Sidebar)) g.FillRectangle(b, _sideHead.ClientRectangle);
            TextRenderer.DrawText(g, "主机台账", Ui.PxBold(11.5F),
                new Rectangle(14, 0, 90, _sideHead.Height), Ui.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            string n = _store == null ? "0" : _store.Items.Count.ToString();
            // 用 MeasureOn 而不是 MeasureText：后者会给字符串多算 ~6px，实测把标题和
            // 计数的间距放大到 15px，看着像两截。
            int w = Ui.MeasureOn(g, "主机台账", Ui.PxBold(11.5F));
            TextRenderer.DrawText(g, n, Ui.Px(10F),
                new Rectangle(14 + w + 6, 0, 40, _sideHead.Height), Ui.Text3,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }

        /// <summary>三段筛选（全部 / 在线 / SSH）的矩形，绘制与命中测试共用。</summary>
        private Rectangle SegRect(int i)
        {
            int x = 12;
            for (int k = 0; k < i; k++) x += SegWidth(k) + SegSpaceX;
            // 条高 32、胶囊高 23：居中在 y=4.5，写死 y=2 会让胶囊贴上沿、下沿空出一截。
            int h = _segBar == null ? 32 : _segBar.Height;
            int y = Math.Max(0, (h - SegHt) / 2);
            return new Rectangle(x, y, SegWidth(i), SegHt);
        }

        // 胶囊尺寸必须按内容现算。原来宽度恒为「文字宽 + 22」、文字又从 +8 起画、
        // 计数再从 +8+文字宽+4 起画，右侧只剩 3px —— 实测左内边距 10、右内边距 1，
        // 计数被挤到贴边，整块看着往左歪。改成左右等距 + 收紧字间距。
        private const int SegPadX = 9;     // 胶囊左右内边距（对称）
        private const int SegGap = 6;      // 文字与计数的间距
        private const int SegSpaceX = 4;   // 相邻胶囊之间的间隔
        private const int SegHt = 23;      // 胶囊高度
        private static readonly string[] SegLabels = { "全部", "在线", "SSH" };
        private readonly int[] _segW = new int[3];    // 胶囊宽度（含两侧内边距）
        private readonly int[] _segTW = new int[3];   // 标签文字宽，数字据此定位

        /// <summary>量字/画字都要 NoPadding，否则 TextRenderer 自带的 ~3px 左右留白会把对称算坏。</summary>
        private const TextFormatFlags SegFlags =
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;

        private int SegCount(int i)
        {
            return i == 0 ? AllCount() : i == 1 ? OnlineCount() : SshCount();
        }

        private static int SegTextWidth(Graphics g, string text, Font f)
        {
            // TextRenderer.MeasureText 即使 NoPadding 也会给字符串加 ~6px，用它算内边距必然偏。
            return Ui.MeasureOn(g, text, f);
        }

        /// <summary>按内容算三个胶囊的宽度，缓存下来供绘制与命中测试共用（两者必须完全一致）。</summary>
        private void MeasureSegs(Graphics g)
        {
            for (int i = 0; i < 3; i++)
            {
                // 标签按粗体量：选中态是粗体，按粗体定宽，切换选中时胶囊不会忽宽忽窄。
                _segTW[i] = SegTextWidth(g, SegLabels[i], Ui.PxBold(10.5F));
                int nw = SegTextWidth(g, SegCount(i).ToString(), Ui.Px(9.5F));
                _segW[i] = SegPadX + _segTW[i] + SegGap + nw + SegPadX;
            }
        }

        private int SegWidth(int i)
        {
            if (_segW[0] == 0) MeasureSegs(null);   // 首次 Paint 之前点上来也能算
            return _segW[i];
        }

        private void SegBar_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (SolidBrush b = new SolidBrush(Ui.Sidebar)) g.FillRectangle(b, _segBar.ClientRectangle);
            MeasureSegs(g);

            for (int i = 0; i < 3; i++)
            {
                Rectangle r = SegRect(i);
                bool on = i == _segIndex;
                if (on)
                {
                    using (SolidBrush b = new SolidBrush(Ui.Panel)) Ui.FillRound(g, b, r, 6);
                    using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, r, 6);
                }
                else if (i == _hoverSeg)
                {
                    using (SolidBrush b = new SolidBrush(Ui.Hover)) Ui.FillRound(g, b, r, 6);
                }
                Font f = on ? Ui.PxBold(10.5F) : Ui.Px(10.5F);
                TextRenderer.DrawText(g, SegLabels[i], f,
                    new Rectangle(r.Left + SegPadX, r.Top, r.Width, r.Height),
                    on ? Ui.Text : Ui.Text2, SegFlags);
                // 数字按「粗体标签宽」定位，而非当前字体宽 —— 点选切换时数字不会左右跳。
                TextRenderer.DrawText(g, SegCount(i).ToString(), Ui.Px(9.5F),
                    new Rectangle(r.Left + SegPadX + _segTW[i] + SegGap, r.Top, r.Width, r.Height), Ui.Text3, SegFlags);
            }
        }

        private void SegBar_MouseMove(object sender, MouseEventArgs e)
        {
            int hit = -1;
            for (int i = 0; i < 3; i++) if (SegRect(i).Contains(e.Location)) hit = i;
            if (hit != _hoverSeg) { _hoverSeg = hit; _segBar.Invalidate(); }
        }

        private void SegBar_MouseDown(object sender, MouseEventArgs e)
        {
            for (int i = 0; i < 3; i++)
            {
                if (!SegRect(i).Contains(e.Location)) continue;
                _segIndex = i;
                _segBar.Invalidate();
                BuildTree(CleanFilter());
                return;
            }
        }

        private int AllCount()
        {
            return _store == null ? 0 : _store.Items.Count;
        }

        private int OnlineCount()
        {
            if (_store == null) return 0;
            int n = 0;
            foreach (ConnectionInfo c in _store.Items)
                if (ProbeStateOf(c) == ProbeState.Online) n++;
            return n;
        }

        private int SshCount()
        {
            if (_store == null) return 0;
            int n = 0;
            foreach (ConnectionInfo c in _store.Items) if (c.IsSsh) n++;
            return n;
        }

        private void QuickWrap_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            Rectangle r = new Rectangle(0, 0, _quickWrap.Width - 1, _quickWrap.Height - 1);
            using (SolidBrush b = new SolidBrush(Ui.Panel2)) Ui.FillRound(g, b, r, 7);
            using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, r, 7);
            Ui.DrawIcon(g, UiIcon.Bolt, new Rectangle(10, (r.Height - 13) / 2, 13, 13), Ui.Text3, 1.6f);
        }

        private void SideFoot_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (Pen p = new Pen(Ui.Line)) g.DrawLine(p, 0, 0, _sideFoot.Width, 0);
        }

        private void StatusBar_Paint(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            using (Pen p = new Pen(Ui.Line)) g.DrawLine(p, 0, 0, _statusBar.Width, 0);
            using (SolidBrush d = new SolidBrush(_statusDot))
                g.FillEllipse(d, 12, _statusBar.Height / 2 - 3, 6, 6);

            // 右侧计数拆成带竖分隔的几个格子（设计稿 .st-r）。空格子直接跳过——
            // 之前把空串也算进去，导致最后一项被窗口右缘切掉。
            List<string> panes = new List<string>();
            foreach (string t in _statusPanes) if (!string.IsNullOrEmpty(t)) panes.Add(t);
            if (panes.Count == 0) return;

            // 从右往左排：最后一项的天花板就是窗口右缘，永远不会被裁掉。
            Font f = Ui.Px(10F);
            int x = _statusBar.Width - 8;
            for (int i = panes.Count - 1; i >= 0; i--)
            {
                int w = TextRenderer.MeasureText(panes[i], f).Width + 20;
                if (x - w < 200) break;
                Rectangle pane = new Rectangle(x - w + 6, 0, w - 12, _statusBar.Height);
                TextRenderer.DrawText(g, panes[i], f, pane, Ui.Text2,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                x -= w;
                if (i > 0)
                    using (Pen sep = new Pen(Ui.Line))
                        g.DrawLine(sep, x + 4, 6, x + 4, _statusBar.Height - 7);
            }
        }

        private void Tree_DrawNode(object sender, DrawTreeNodeEventArgs e)
        {
            if (e.Node == null) return;
            e.DrawDefault = false;
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int w = _tree.ClientSize.Width;
            bool selected = (e.State & TreeNodeStates.Selected) != 0;
            bool hovered = (_hoverNode == e.Node) && !selected;
            ConnectionInfo c = e.Node.Tag as ConnectionInfo;

            // 分组行：26px 高的小标题（设计稿 .grp），整行高度是统一的 42px，
            // 内容贴顶排，剩下的空白就是分组之间的呼吸。
            if (c == null)
            {
                int top = e.Bounds.Top + (e.Bounds.Height - 26) / 2;
                Rectangle row = new Rectangle(0, top, w, 26);
                PointF[] tri = e.Node.IsExpanded
                    ? new PointF[] { new PointF(14, top + 11), new PointF(23, top + 11), new PointF(18.5f, top + 16) }
                    : new PointF[] { new PointF(15.5f, top + 9), new PointF(15.5f, top + 18), new PointF(20.5f, top + 13.5f) };
                using (SolidBrush tb = new SolidBrush(Ui.Text3)) g.FillPolygon(tb, tri);

                string name = e.Node.Text;
                int cut = name.LastIndexOf("   (");
                if (cut > 0) name = name.Substring(0, cut);
                TextRenderer.DrawText(g, name, Ui.PxBold(10F),
                    new Rectangle(29, row.Top, Math.Max(40, w - 60), row.Height), Ui.Text3,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                TextRenderer.DrawText(g, e.Node.Nodes.Count.ToString(), Ui.Px(10F),
                    new Rectangle(w - 40, row.Top, 26, row.Height), Ui.Text3,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                return;
            }

            // 主机行：8px 外边距内是一张 40px 高的可选中卡片。
            Rectangle card = new Rectangle(8, e.Bounds.Top + 2, Math.Max(40, w - 16), 40);
            if (selected || hovered)
            {
                using (SolidBrush b = new SolidBrush(selected ? Ui.AccentSoft : Ui.Hover))
                    Ui.FillRound(g, b, card, 8);
                if (selected)
                {
                    // 选中标记贴在面板左缘，不是贴在卡片里（设计稿 .host.on:before：
                    // left:-8px, top/bottom:9px, width:2.5px, 只有右侧两个角是圆的）。
                    using (SolidBrush a = new SolidBrush(Ui.Accent))
                        Ui.FillRoundRight(g, a, new Rectangle(0, card.Top + 9, 3, card.Height - 18), 2);
                }
            }

            ProbeState live = ProbeStateOf(c);
            bool ssh = c.IsSsh;

            // 26px 协议徽标（RDP 靛蓝 / SSH 青绿），第一眼先分清桌面还是终端。
            Rectangle badge = new Rectangle(16, card.Top + (card.Height - 26) / 2, 26, 26);
            using (SolidBrush bb = new SolidBrush(ssh ? Ui.SshSoft : Ui.RdpSoft)) Ui.FillRound(g, bb, badge, 7);
            TextRenderer.DrawText(g, ssh ? "SSH" : "RDP", Ui.PxBold(8.5F), badge,
                ssh ? Ui.Ssh : Ui.AccentInk,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            // 右侧状态：点 + 文字。没有 RTT 采样，就写状态，不编造毫秒数。
            Color dot = live == ProbeState.Online ? (ssh ? Ui.Ssh : Ui.Ok)
                : live == ProbeState.Reachable ? Ui.Warn
                : live == ProbeState.Checking || live == ProbeState.Unknown ? Ui.Text3
                : Ui.LineStrong;
            string meta = live == ProbeState.Online ? "在线"
                : live == ProbeState.Reachable ? "超时"
                : live == ProbeState.Checking ? "检测中"
                : live == ProbeState.Unknown ? "未探测"
                : "离线";
            Font metaFont = Ui.PxMono(9.5F);
            int metaW = TextRenderer.MeasureText(meta, metaFont).Width;
            int metaRight = card.Right - 9;
            int dotX = metaRight - metaW - 13;          // 圆点在文字左侧，留 5px 间隙
            TextRenderer.DrawText(g, meta, metaFont,
                new Rectangle(metaRight - metaW - 1, card.Top, metaW + 1, card.Height), Ui.Text3,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            using (SolidBrush db = new SolidBrush(dot))
                g.FillEllipse(db, dotX, card.Top + card.Height / 2 - 3, 6, 6);

            int textX = badge.Right + 9;
            int textW = Math.Max(20, dotX - 10 - textX);
            // 两行文字按 6px 上下内边距平分 40px 卡片（6 + 15 + 14 + 5），
            // 之前是 5/18/15/2，地址行整个往下坠，看起来像没居中。
            TextRenderer.DrawText(g, c.Name, Ui.PxBold(11.5F),
                new Rectangle(textX, card.Top + 6, textW, 15),
                selected ? Ui.Text : Ui.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

            string sub = c.Address + (string.IsNullOrEmpty(c.UserName) ? "" : " · " + c.UserName);
            TextRenderer.DrawText(g, sub, Ui.PxMono(10F),
                new Rectangle(textX, card.Top + 20, textW, 14), Ui.Text3,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }

        private ProbeState ProbeStateOf(ConnectionInfo c)
        {
            if (c == null) return ProbeState.Unknown;
            foreach (Session s in _sessions.Values)
            {
                if (s.Info == null || s.Info.Address != c.Address) continue;
                // A live SSH shell is just as "online" as a connected RDP session.
                if (s.Ssh != null && s.Ssh.IsAlive) return ProbeState.Online;
                if (s.Host != null && !s.Host.IsDisposed && s.Host.IsOnline) return ProbeState.Online;
            }
            ProbeState st;
            lock (_probe)
                if (!_probe.TryGetValue(c.Address, out st)) st = ProbeState.Unknown;
            return st;
        }

        private bool IsHostOnline(ConnectionInfo c)
        {
            return ProbeStateOf(c) == ProbeState.Online;
        }

        /// <summary>All pills share one width, sized to hug the longest title.</summary>
        /// <summary>所有标签同宽，按最长标题算，上下限 126–190。</summary>
        private void SyncTabWidth()
        {
            if (_tabs == null) return;
            int maxW = 0;
            foreach (TabPage p in _tabs.TabPages)
                maxW = Math.Max(maxW, TextRenderer.MeasureText(p.Text, Ui.PxBold(11.5F)).Width);
            int w = Math.Max(126, Math.Min(190, maxW + 52));
            if (_tabs.ItemSize.Width != w || _tabs.ItemSize.Height != TabStripHeight)
            {
                _tabs.ItemSize = new Size(w, TabStripHeight);
                InvalidateStrip();
            }
        }

        private const int TabStripHeight = 42;

        /// <summary>
        /// 标签带宽度：有会话时由 TabControl 自己画，空态时由 _strip 面板托管。
        /// 两个控件的宽度一致，但空态下换成 _strip，所以统一从这里取。
        /// </summary>
        private int StripWidth()
        {
            if (_strip != null && _strip.Visible) return _strip.ClientSize.Width;
            return _tabs == null ? 0 : _tabs.ClientSize.Width;
        }

        /// <summary>标签胶囊：槽位内 29px 高、居中。</summary>
        private Rectangle TabChipRect(int index)
        {
            Rectangle r = _tabs.GetTabRect(index);
            int top = (TabStripHeight - 29) / 2;
            return new Rectangle(r.Left + 1, r.Top + top, Math.Max(60, r.Width - 3), 29);
        }

        /// <summary>最后一个标签右侧的虚线「＋」。</summary>
        private Rectangle TabAddRect()
        {
            int n = _tabs.TabPages.Count;
            if (n == 0) return new Rectangle(10, (TabStripHeight - 26) / 2, 26, 26);
            Rectangle last = TabChipRect(n - 1);
            Rectangle r = new Rectangle(last.Right + 3, (TabStripHeight - 26) / 2, 26, 26);
            if (r.Right > StripWidth() - 78) return Rectangle.Empty;
            return r;
        }

        /// <summary>标签条右端的展开 / 更多按钮。</summary>
        /// <summary>标签条右端：左边「宫格」，右边「更多」（设计稿顺序）。</summary>
        private Rectangle TabMoreRect()
        {
            return new Rectangle(StripWidth() - 8 - 30, (TabStripHeight - 30) / 2, 30, 30);
        }

        private Rectangle TabExpandRect()
        {
            Rectangle more = TabMoreRect();
            return new Rectangle(more.Left - 30, more.Top, 30, 30);
        }

        private int TabStripBottom() { return TabStripHeight; }

        private void InvalidateStrip()
        {
            if (_tabs != null && _tabs.IsHandleCreated)
                _tabs.Invalidate(new Rectangle(0, 0, _tabs.ClientSize.Width, TabStripHeight));
            if (_strip != null) _strip.Invalidate();
        }

        /// <summary>空态标签带：没有 TabPage 时由独立面板托管，几何与有会话时完全一致。</summary>
        private void Strip_Paint(object sender, PaintEventArgs e)
        {
            DrawStrip(e.Graphics, _strip.ClientSize.Width);
        }

        /// <summary>整条标签带：底色、胶囊、虚线加号、右侧按钮、底部分隔线。</summary>
        private void Tabs_PaintStrip(Graphics g)
        {
            DrawStrip(g, _tabs.ClientSize.Width);
        }

        private void DrawStrip(Graphics g, int right)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using (SolidBrush bg = new SolidBrush(Ui.Panel)) g.FillRectangle(bg, 0, 0, right, TabStripHeight);

            for (int i = 0; i < _tabs.TabPages.Count; i++) DrawTabPill(g, i);

            Rectangle add = TabAddRect();
            if (add.Width > 0)
            {
                if (_hoverAdd)
                    using (SolidBrush b = new SolidBrush(Ui.Hover)) Ui.FillRound(g, b, add, 6);
                using (Pen dash = new Pen(_hoverAdd ? Ui.Accent : Ui.LineStrong, 1f))
                {
                    dash.DashStyle = DashStyle.Dash;
                    Ui.DrawRound(g, dash, new Rectangle(add.Left, add.Top, add.Width - 1, add.Height - 1), 6);
                }
                Ui.DrawIcon(g, UiIcon.Plus,
                    new Rectangle(add.Left + 7, add.Top + 7, 12, 12),
                    _hoverAdd ? Ui.Accent : Ui.Text3, 1.7f);
            }

            // 右侧两个图标按钮：全屏宫格与标签操作。
            DrawStripIcon(g, TabMoreRect(), UiIcon.More, _hoverTabsBtn == 2);
            DrawStripIcon(g, TabExpandRect(), UiIcon.Expand, _hoverTabsBtn == 1);

            using (Pen sep = new Pen(Ui.Line))
                g.DrawLine(sep, 0, TabStripHeight - 1, right, TabStripHeight - 1);
        }

        private void DrawStripIcon(Graphics g, Rectangle r, UiIcon icon, bool hot)
        {
            if (hot)
                using (SolidBrush b = new SolidBrush(Ui.Hover)) Ui.FillRound(g, b, r, 7);
            int s = 13;
            Ui.DrawIcon(g, icon, new Rectangle(r.Left + (r.Width - s) / 2, r.Top + (r.Height - s) / 2, s, s),
                hot ? Ui.Text2 : Ui.Text3, 1.5f);
        }

        private void DrawTabPill(Graphics g, int index)
        {
            if (index < 0 || index >= _tabs.TabPages.Count) return;
            TabPage page = _tabs.TabPages[index];
            Rectangle chip = TabChipRect(index);
            bool active = index == _tabs.SelectedIndex;
            bool bodyHot = (_hoverBody == index) && !active;
            bool closeHot = (_hoverTab == index);

            Session s;
            bool has = _sessions.TryGetValue(page, out s);
            bool ssh = has && s.Ssh != null;
            bool online = has && (ssh
                ? s.Ssh.IsAlive
                : (s.Host != null && !s.Host.IsDisposed && s.Host.IsOnline));

            Color proto = ssh ? Ui.Ssh : Ui.Rdp;
            if (!has) proto = Ui.Text3;

            if (active)
            {
                // 活动标签 = 白卡片 + 1px 边框；（设计稿 .tab.on 用 panel-2 底 + shadow）
                using (SolidBrush b = new SolidBrush(Ui.TabActive)) Ui.FillRound(g, b, chip, 7);
                using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, chip, 7);
            }
            else if (bodyHot)
            {
                using (SolidBrush b = new SolidBrush(Ui.Hover)) Ui.FillRound(g, b, chip, 7);
            }

            // 圆点 + 标题 + 关闭，间距 7/7，整体左对齐（设计稿 .tab）。
            int x = chip.Left + 9;
            using (SolidBrush db = new SolidBrush(online ? proto : Color.FromArgb(120, proto)))
                g.FillEllipse(db, x, chip.Top + chip.Height / 2 - 3, 6, 6);
            x += 13;

            string title = page.Text;
            int closeW = active || bodyHot || closeHot ? 18 : 4;
            int titleW = Math.Max(10, chip.Right - x - closeW - 4);
            TextRenderer.DrawText(g, title, active ? Ui.PxBold(11.5F) : Ui.Px(11.5F),
                new Rectangle(x, chip.Top, titleW, chip.Height),
                active ? Ui.Text : (bodyHot ? Ui.Text : Ui.Text2),
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

            if (closeW > 4)
                Ui.DrawIcon(g, UiIcon.Close,
                    new Rectangle(chip.Right - 20, chip.Top + chip.Height / 2 - 5, 11, 11),
                    closeHot ? Ui.Danger : Ui.Text3, 1.7f);
        }

        private int TabCloseHit(Point p)
        {
            for (int i = 0; i < _tabs.TabPages.Count; i++)
            {
                if (i != _tabs.SelectedIndex && _hoverBody != i && _hoverTab != i) continue;
                Rectangle chip = TabChipRect(i);
                if (new Rectangle(chip.Right - 24, chip.Top, 26, chip.Height).Contains(p)) return i;
            }
            return -1;
        }

        private int TabAt(Point p)
        {
            for (int i = 0; i < _tabs.TabPages.Count; i++)
                if (TabChipRect(i).Contains(p)) return i;
            return -1;
        }

        private void Tabs_MouseMove(object sender, MouseEventArgs e)
        {
            int h = TabCloseHit(e.Location);
            int b = TabAt(e.Location);
            bool add = TabAddRect().Contains(e.Location);
            int btn = TabExpandRect().Contains(e.Location) ? 1 : (TabMoreRect().Contains(e.Location) ? 2 : 0);
            if (h != _hoverTab || b != _hoverBody || add != _hoverAdd || btn != _hoverTabsBtn)
            {
                _hoverTab = h;
                _hoverBody = b;
                _hoverAdd = add;
                _hoverTabsBtn = btn;
                InvalidateStrip();
            }
        }

        private void Tabs_MouseLeave(object sender, EventArgs e)
        {
            _hoverTab = -1; _hoverBody = -1; _hoverAdd = false; _hoverTabsBtn = 0;
            InvalidateStrip();
        }

        private void Tabs_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (TabExpandRect().Contains(e.Location)) { ToggleGrid(); return; }
                if (TabMoreRect().Contains(e.Location)) { ShowTabStripMenu(); return; }
                if (TabAddRect().Contains(e.Location)) { NewConnection(); return; }
                int hit = TabCloseHit(e.Location);
                if (hit >= 0) { CloseTab(_tabs.TabPages[hit]); return; }
                int pick = TabAt(e.Location);
                if (pick >= 0) { _tabs.SelectedIndex = pick; InvalidateStrip(); }
            }
            if (e.Button != MouseButtons.Right) return;
            for (int i = 0; i < _tabs.TabPages.Count; i++)
            {
                if (TabChipRect(i).Contains(e.Location))
                {
                    _tabs.SelectedIndex = i;
                    _tabMenu.Show(_tabs, e.Location);
                    break;
                }
            }
        }

        private void ShowTabStripMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip { Renderer = new UiToolStripRenderer(), Font = Ui.NewF(9F) };
            AddItem(m, "多画面宫格", delegate { ToggleGrid(); });
            AddItem(m, "关闭当前标签", delegate { CloseCurrentTab(); });
            AddItem(m, "关闭其他标签", delegate { CloseOtherTabs(); });
            AddItem(m, "关闭所有标签", delegate { CloseAllTabs(); });
            m.Show(_tabs, new Point(TabMoreRect().Left, TabMoreRect().Bottom + 2));
        }

        private void Welcome_Paint(object sender, PaintEventArgs e)
        {
            // 空态（设计稿 01 屏）：一个图标牌 + 一句标题 + 三枚快捷键提示 + 一张台账卡片。
            // 不是营销落地页：没有大标语，没有渐变插画，只有「下一步该做什么」。
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            using (SolidBrush bg = new SolidBrush(Ui.Bg)) g.FillRectangle(bg, _welcome.ClientRectangle);

            int cx = _welcome.Width / 2;
            BuildRecentRows(3);
            int rows = _recent.Count;
            int cardH = rows == 0 ? 0 : 33 + rows * 34 + 8;
            int blockH = 60 + 16 + 22 + 6 + 20 + 16 + 28 + 30 + cardH;
            // 设计稿 .empty 底部留 24px，内容整体略高于几何中心；blockH 里已含 4px 行间余量，
            // 因此这里只再扣 20px，块顶落在 y=198，与设计稿实测的 199 一致。
            int bottomBias = 20;
            int top = Math.Max(28, (_welcome.Height - blockH - bottomBias) / 2);

            Rectangle glyph = new Rectangle(cx - 30, top, 60, 60);
            using (SolidBrush sh = new SolidBrush(Color.FromArgb(Ui.Dark ? 60 : 18, Ui.Shadow)))
                Ui.FillRound(g, sh, new Rectangle(glyph.X, glyph.Y + 2, glyph.Width, glyph.Height), 17);
            using (SolidBrush b = new SolidBrush(Ui.Panel)) Ui.FillRound(g, b, glyph, 17);
            using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, glyph, 17);
            Ui.DrawIcon(g, UiIcon.Monitor, new Rectangle(glyph.X + 18, glyph.Y + 18, 24, 24), Ui.Text3, 1.5f);

            string head = "双击左侧主机即可连接";
            Font hf = Ui.PxBold(14F);
            TextRenderer.DrawText(g, head, hf,
                new Rectangle(cx - 240, glyph.Bottom + 16, 480, 22), Ui.Text,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            TextRenderer.DrawText(g, "或按 Ctrl K 输入 IP 直接发起会话", Ui.Px(11.5F),
                new Rectangle(cx - 260, glyph.Bottom + 44, 520, 20), Ui.Text3,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            // 三枚键位提示，等宽排布。
            string[] keys = { "Ctrl K", "Ctrl N", "Ctrl F" };
            string[] tips = { "命令面板", "新建连接", "搜索台账" };
            Font kf = Ui.PxMono(9.5F);
            Font tf = Ui.Px(10.5F);
            int[] kw = new int[3];
            int total = 0;
            for (int i = 0; i < 3; i++)
            {
                kw[i] = TextRenderer.MeasureText(keys[i], kf).Width + 8;
                total += kw[i] + 6 + TextRenderer.MeasureText(tips[i], tf).Width + 14;
            }
            total += 8 * 2;
            int hx = cx - total / 2;
            int hy = glyph.Bottom + 78;
            for (int i = 0; i < 3; i++)
            {
                int tw = TextRenderer.MeasureText(tips[i], tf).Width;
                Rectangle chip = new Rectangle(hx, hy, kw[i] + 6 + tw + 14, 24);
                using (SolidBrush b = new SolidBrush(Ui.Panel)) Ui.FillRound(g, b, chip, 6);
                using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, chip, 6);
                Rectangle kb = new Rectangle(chip.Left + 6, chip.Top + 4, kw[i], 16);
                using (SolidBrush b = new SolidBrush(Ui.Panel2)) Ui.FillRound(g, b, kb, 4);
                using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, kb, 4);
                TextRenderer.DrawText(g, keys[i], kf, kb, Ui.Text3,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, tips[i], tf,
                    new Rectangle(kb.Right + 6, chip.Top, tw + 8, chip.Height), Ui.Text2,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                hx = chip.Right + 8;
            }

            if (rows == 0) return;

            // 「最近会话」卡片（设计稿 .recent）：真实历史优先，没有历史就用台账前几台兜底，
            // 保证空态永远有内容可点，而不是一张空卡片。
            int cardW = 640;
            Rectangle card = new Rectangle(cx - cardW / 2, hy + 54, cardW, cardH);
            using (SolidBrush b = new SolidBrush(Ui.Panel)) Ui.FillRound(g, b, card, 11);
            using (Pen p = new Pen(Ui.Line)) Ui.DrawRound(g, p, card, 11);

            Ui.DrawIcon(g, UiIcon.History, new Rectangle(card.Left + 13, card.Top + 10, 12, 12), Ui.Text3, 1.6f);
            TextRenderer.DrawText(g, "最近会话", Ui.PxBold(10.5F),
                new Rectangle(card.Left + 31, card.Top, 160, 33), Ui.Text2,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, "清空记录", Ui.Px(10F),
                new Rectangle(card.Right - 90, card.Top, 77, 33), Ui.Text3,
                TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            using (Pen p = new Pen(Ui.Line))
                g.DrawLine(p, card.Left, card.Top + 33, card.Right, card.Top + 33);

            for (int i = 0; i < rows; i++)
            {
                RecentRow row = _recent[i];
                int y = card.Top + 33 + i * 34;
                if (i > 0)
                    using (Pen p = new Pen(Ui.Line))
                        g.DrawLine(p, card.Left + 13, y, card.Right - 13, y);

                // 协议色圆点，和标签条的圆点是同一套语义。
                using (SolidBrush db = new SolidBrush(row.Ssh ? Ui.Ssh : Ui.Accent))
                    g.FillEllipse(db, card.Left + 13, y + 14, 6, 6);

                TextRenderer.DrawText(g, row.Name, Ui.PxBold(11.5F),
                    new Rectangle(card.Left + 29, y, 124, 34), Ui.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

                Font metaFont = Ui.PxMono(10F);
                int metaW = Math.Min(210, TextRenderer.MeasureText(row.Meta, metaFont).Width);
                TextRenderer.DrawText(g, row.Meta, metaFont,
                    new Rectangle(card.Left + 153, y, metaW + 2, 34), Ui.Text3,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

                // 协议胶囊紧跟地址，不是固定列（设计稿里地址长短不一，胶囊跟着走）。
                string proto = row.Ssh ? "SSH" : "RDP";
                Font protoFont = Ui.PxBold(9F);
                int protoW = TextRenderer.MeasureText(proto, protoFont).Width + 12;
                Rectangle pill = new Rectangle(card.Left + 163 + metaW, y + 9, protoW, 16);
                if (pill.Right < card.Right - 130)
                {
                    using (SolidBrush pb = new SolidBrush(row.Ssh ? Ui.SshSoft : Ui.RdpSoft))
                        Ui.FillRound(g, pb, pill, 4);
                    TextRenderer.DrawText(g, proto, protoFont, pill,
                        row.Ssh ? Ui.Ssh : Ui.AccentInk,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                }

                TextRenderer.DrawText(g, row.When, Ui.Px(10F),
                    new Rectangle(card.Right - 170, y, 157, 34), Ui.Text3,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            }
        }

        /// <summary>空态卡片的一行：名称、地址、协议、相对时间。</summary>
        private struct RecentRow
        {
            public string Name;
            public string Meta;
            public string When;
            public bool Ssh;
        }

        private readonly List<RecentRow> _recent = new List<RecentRow>();

        /// <summary>把会话历史 + 台账揉成空态卡片的三行。</summary>
        private void BuildRecentRows(int count)
        {
            _recent.Clear();
            List<SessionRecord> hist = RecentRows(count);
            for (int i = 0; i < hist.Count && _recent.Count < count; i++)
            {
                SessionRecord r = hist[i];
                bool ssh = false;
                if (_store != null)
                    foreach (ConnectionInfo c in _store.Items)
                        if (c.Address == r.Address) { ssh = c.IsSsh; break; }
                _recent.Add(new RecentRow
                {
                    Name = string.IsNullOrEmpty(r.Name) ? r.Address : r.Name,
                    Meta = r.Address,
                    When = WhenText(r.Ended) + (r.Seconds > 0 ? " · " + SpanText(r.Seconds) : ""),
                    Ssh = ssh
                });
            }
            // 没历史就从台账顶上取几台，别让卡片空着。
            if (_store != null)
                foreach (ConnectionInfo c in _store.Items)
                {
                    if (_recent.Count >= count) break;
                    bool dup = false;
                    foreach (RecentRow r0 in _recent) if (r0.Meta == c.Address) { dup = true; break; }
                    if (dup) continue;
                    _recent.Add(new RecentRow
                    {
                        Name = c.Name,
                        Meta = c.Address,
                        When = "尚未连接",
                        Ssh = c.IsSsh
                    });
                }
        }

        private static string WhenText(DateTime t)
        {
            DateTime now = DateTime.Now;
            if (t.Date == now.Date) return "今天 " + t.ToString("HH:mm");
            if (t.Date == now.Date.AddDays(-1)) return "昨天 " + t.ToString("HH:mm");
            return t.ToString("MM-dd HH:mm");
        }

        private static string SpanText(int seconds)
        {
            if (seconds < 60) return seconds + " 秒";
            if (seconds < 3600) return (seconds / 60) + " 分钟";
            int h = seconds / 3600, m = (seconds % 3600) / 60;
            return m == 0 ? h + " 小时" : h + " 小时 " + m + " 分";
        }

        /// <summary>每个地址最近一次会话结束时间，空态卡片右侧的「多久以前」用它。</summary>
        private void RefreshLastUse()
        {
            _lastUse.Clear();
            try
            {
                HistoryBook book = SessionHistory.Load();
                if (book == null || book.Items == null) return;
                foreach (SessionRecord r in book.Items)
                {
                    if (string.IsNullOrEmpty(r.Address)) continue;
                    DateTime prev;
                    if (!_lastUse.TryGetValue(r.Address, out prev) || r.Ended > prev)
                        _lastUse[r.Address] = r.Ended;
                }
            }
            catch { }
        }

        private List<SessionRecord> RecentRows(int count)
        {
            List<SessionRecord> list = new List<SessionRecord>();
            try
            {
                HistoryBook book = SessionHistory.Load();
                if (book == null || book.Items == null) return list;
                List<SessionRecord> all = new List<SessionRecord>(book.Items);
                all.Sort(delegate(SessionRecord a, SessionRecord b) { return b.Ended.CompareTo(a.Ended); });
                for (int i = 0; i < all.Count && list.Count < count; i++) list.Add(all[i]);
            }
            catch { }
            return list;
        }

        private static string Ago(DateTime t)
        {
            TimeSpan d = DateTime.Now - t;
            if (d.TotalMinutes < 1) return "刚刚";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + " 分钟前";
            if (d.TotalHours < 24) return (int)d.TotalHours + " 小时前";
            if (d.TotalDays < 30) return (int)d.TotalDays + " 天前";
            return t.ToString("MM-dd");
        }

        // ==================== theme ====================

        private void ToggleTheme()
        {
            Ui.ToggleTheme();
            SetStatus("已切换到" + Ui.ThemeName + "主题。");
        }

        /// <summary>Live colour changes (including preview) repaint the whole window.</summary>
        private void Ui_ThemeChanged(object sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated) return;
            ApplyThemeNow();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            Ui.ThemeChanged -= Ui_ThemeChanged;
            base.OnFormClosed(e);
        }

        private void IdleTimer_Tick(object sender, EventArgs e)
        {
            if (_vault == null || !_vault.Enabled || _vault.IdleMinutes <= 0) return;
            if (_lock == null || _lock.Visible) return;
            if (Environment.GetEnvironmentVariable("RH_PREVIEW") == "1") return;
            if (IdleWatcher.Idle.TotalMinutes >= _vault.IdleMinutes) LockNow();
        }

        private void ApplyThemeNow()
        {
            Ui.ApplyTheme(this);
            this.BackColor = Ui.Border;
            _btnTheme.Icon = Ui.Dark ? UiIcon.Moon : UiIcon.Sun;
            _btnTheme.Invalidate();
            _statusDot = Ui.Ok;
            foreach (TabPage page in _tabs.TabPages) page.BackColor = Ui.Bg;
            foreach (Control c in _header.Controls) c.Invalidate();
            foreach (Control c in _toolBar.Controls) c.Invalidate();
            _header.Invalidate();
            _toolBar.Invalidate();
            _statusBar.Invalidate();
            _welcome.Invalidate();
            if (_livePill != null) _livePill.Invalidate();
            if (_segBar != null) _segBar.Invalidate();
            if (_sideHead != null) _sideHead.Invalidate();
            _searchBox.Invalidate();
            _quickWrap.BackColor = Ui.Panel2;
            _quickWrap.Invalidate();
            _quick.BackColor = Ui.Panel2;
            _quick.ForeColor = Ui.Text;
            if (_grid != null) _grid.ApplyTheme();
            if (_lock != null) _lock.ApplyTheme();
            _tree.Invalidate();
            _tabs.Invalidate();
            if (_strip != null) { _strip.BackColor = Ui.Panel; _strip.Invalidate(); }
            LayoutHeader();
            LayoutSidebar();
            SyncFitUi();
            ApplyWindowShape();
        }

        private void UpdateWelcome()
        {
            bool show = _tabs.TabPages.Count == 0;
            // 空态：TabControl 的标签带塌成 0 高度，交给 _strip 顶班，保证这一行始终在。
            if (_strip != null) _strip.Visible = show;
            if (show) RefreshLastUse();
            _welcome.Visible = show;
            if (show) _welcome.BringToFront();
            InvalidateStrip();
            LayoutWelcome();
        }

        // ==================== address book ====================

        private void SearchTextChanged(object sender, EventArgs e)
        {
            if (_tree == null || _store == null) return;
            BuildTree(_search.Text.Trim());
        }

        private string CleanFilter()
        {
            return _search == null ? "" : _search.Text.Trim();
        }

        private void SetSideCount()
        {
            if (_sideCount == null || _store == null) return;
            SortedDictionary<string, bool> groups = new SortedDictionary<string, bool>();
            foreach (ConnectionInfo c in _store.Items)
                if (!groups.ContainsKey(c.DisplayGroup)) groups[c.DisplayGroup] = true;
            _sideCount.Text = _store.Items.Count + " 台 · " + groups.Count + " 分组";
        }

        private void BuildTree(string filter)
        {
            _tree.BeginUpdate();
            _tree.Nodes.Clear();
            SortedDictionary<string, List<ConnectionInfo>> groups =
                new SortedDictionary<string, List<ConnectionInfo>>(StringComparer.CurrentCultureIgnoreCase);

            foreach (ConnectionInfo c in _store.Items)
            {
                if (!string.IsNullOrEmpty(filter))
                {
                    string hay = (c.Name + " " + c.Host + " " + c.UserName + " " + c.Group + " " + c.Notes);
                    if (hay.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                // 分段筛选：在线 = 已连接的会话或探测可达；SSH = 协议为终端。
                if (_segIndex == 1 && ProbeStateOf(c) != ProbeState.Online) continue;
                if (_segIndex == 2 && !c.IsSsh) continue;
                string g = c.DisplayGroup;
                if (!groups.ContainsKey(g)) groups[g] = new List<ConnectionInfo>();
                groups[g].Add(c);
            }

            foreach (KeyValuePair<string, List<ConnectionInfo>> kv in groups)
            {
                TreeNode groupNode = new TreeNode(kv.Key + "   (" + kv.Value.Count + ")");
                groupNode.Tag = kv.Key;
                foreach (ConnectionInfo c in kv.Value)
                {
                    TreeNode n = new TreeNode(c.Name);
                    n.Tag = c;
                    n.ToolTipText = "协议: " + (c.IsSsh ? "SSH（终端 + 文件列表同屏）" : "RDP（远程桌面）") +
                        "\r\n主机: " + c.Address + "\r\n用户: " + c.UserName +
                        "\r\n分组: " + c.DisplayGroup +
                        (string.IsNullOrEmpty(c.Notes) ? "" : "\r\n备注: " + c.Notes);
                    groupNode.Nodes.Add(n);
                }
                _tree.Nodes.Add(groupNode);
            }
            _tree.ExpandAll();
            _tree.EndUpdate();
            _tree.Invalidate();
            SetSideCount();

            // Only one of the two Fill controls is visible at a time; overlapping them
            // would let the TreeView's native window sit on top of the hint label.
            bool empty = _tree.Nodes.Count == 0;
            if (_treeEmpty != null)
            {
                if (empty)
                {
                    _treeEmpty.Text = string.IsNullOrEmpty(filter)
                        ? "没有主机\r\n\r\n点下方「新建主机」添加"
                        : "没有匹配的主机\r\n\r\n换个关键词试试";
                }
                _treeEmpty.Visible = empty;
                _tree.Visible = !empty;
            }
        }

        private ConnectionInfo SelectedConnection()
        {
            if (_tree.SelectedNode == null) return null;
            return _tree.SelectedNode.Tag as ConnectionInfo;
        }

        private string SelectedGroup()
        {
            if (_tree.SelectedNode == null) return null;
            TreeNode n = _tree.SelectedNode;
            if (n.Tag is ConnectionInfo) n = n.Parent;
            return n == null ? null : n.Tag as string;
        }

        private void NewConnection()
        {
            ConnectionInfo c = new ConnectionInfo();
            string g = SelectedGroup();
            if (!string.IsNullOrEmpty(g) && g != "未分组") c.Group = g;
            using (ConnectionDialog d = new ConnectionDialog(c, _store.Groups(), true))
            {
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    _store.Items.Add(d.Result);
                    _store.Save();
                    BuildTree(CleanFilter());
                    SetStatus("已添加主机 " + d.Result.Address);
                }
            }
        }

        private void EditSelected()
        {
            ConnectionInfo c = SelectedConnection();
            if (c == null) { SetStatus("请先在左侧选中一台主机。"); return; }
            using (ConnectionDialog d = new ConnectionDialog(c, _store.Groups(), false))
            {
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    int idx = _store.Items.IndexOf(c);
                    if (idx >= 0) _store.Items[idx] = d.Result;
                    _store.Save();
                    BuildTree(CleanFilter());
                    SetStatus("已保存 " + d.Result.Name + "（已打开的会话需重连）");
                }
            }
        }

        private void DuplicateSelected()
        {
            ConnectionInfo c = SelectedConnection();
            if (c == null) return;
            ConnectionInfo copy = c.Clone();
            copy.Name = c.Name + " - 副本";
            _store.Items.Add(copy);
            _store.Save();
            BuildTree(CleanFilter());
            SetStatus("已复制 " + c.Name);
        }

        private void DeleteSelected()
        {
            ConnectionInfo c = SelectedConnection();
            if (c == null) { SetStatus("请先在左侧选中一台主机。"); return; }
            if (MessageBox.Show("确定删除主机「" + c.Name + "」(" + c.Address + ") 吗？",
                "RemoteHub", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            _store.Items.Remove(c);
            _store.Save();
            BuildTree(CleanFilter());
            SetStatus("已删除 " + c.Name);
        }

        private void ConnectSelected()
        {
            ConnectionInfo c = SelectedConnection();
            if (c == null) { SetStatus("请先在左侧选中一台主机。"); return; }
            OpenConnection(c.Clone());
        }

        private void BatchConnectGroup()
        {
            string g = SelectedGroup();
            if (string.IsNullOrEmpty(g)) { SetStatus("请选中一个分组或分组下的主机。"); return; }
            List<ConnectionInfo> list = new List<ConnectionInfo>();
            foreach (ConnectionInfo c in _store.Items)
                if (c.DisplayGroup == g) list.Add(c);
            if (list.Count == 0) return;
            if (list.Count > 8 &&
                MessageBox.Show("该分组共 " + list.Count + " 台主机，将同时建立 " + list.Count +
                    " 个远程会话，可能占用较多资源。继续？", "RemoteHub",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            foreach (ConnectionInfo c in list) OpenConnection(c.Clone());
            SetStatus("已批量发起 " + list.Count + " 个连接。");
        }

        private void ImportHosts()
        {
            using (ImportDialog d = new ImportDialog())
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                List<string> problems;
                int added = _store.ImportText(d.ImportText, out problems);
                if (added > 0) _store.Save();
                BuildTree(CleanFilter());
                string msg = "导入完成：新增 " + added + " 台。";
                if (problems.Count > 0)
                {
                    msg += " 跳过/提示 " + problems.Count + " 条：\r\n" +
                        string.Join("\r\n", problems.ToArray(), 0, Math.Min(10, problems.Count));
                    if (problems.Count > 10) msg += "\r\n...";
                    MessageBox.Show(msg, "RemoteHub", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                SetStatus("批量导入：新增 " + added + " 台主机。");
            }
        }

        private void ExportCsv()
        {
            DialogResult incl = MessageBox.Show(
                "导出的 CSV 是否包含明文密码？\r\n「否」为推荐选项，导出的文件不含密码。",
                "RemoteHub", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (incl == DialogResult.Cancel) return;
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Filter = "CSV 文件|*.csv";
                d.FileName = "RemoteHub-主机台账-" + DateTime.Now.ToString("yyyyMMdd") + ".csv";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    File.WriteAllText(d.FileName, _store.ToCsv(incl == DialogResult.Yes), new UTF8Encoding(true));
                    SetStatus("已导出 " + d.FileName + (incl == DialogResult.Yes ? "（含明文密码，请妥善保管）" : ""));
                }
                catch (Exception ex) { MessageBox.Show("导出失败：" + ex.Message); }
            }
        }

        // ==================== sessions ====================

        /// <summary>
        /// Open a Linux host as a tab in this window - terminal and file rail on
        /// one screen, same tab strip as the RDP desktops. No second window.
        /// </summary>
        private void OpenSshManager(ConnectionInfo c)
        {
            if (!SshBackend.IsAvailable)
            {
                MessageBox.Show(this, SshBackend.MissingMessage, "SSH 不可用",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (c == null) return;

            // One tab per host target: clicking the same Linux host again just
            // brings its tab forward instead of stacking duplicate shells.
            string target = c.SshTarget;
            foreach (KeyValuePair<TabPage, Session> kv in _sessions)
            {
                Session open = kv.Value;
                if (open == null || open.Ssh == null || open.Info == null) continue;
                if (!string.Equals(open.Info.SshTarget, target, StringComparison.OrdinalIgnoreCase)) continue;
                if (_gridMode) ExitGrid(-1);
                _tabs.SelectedTab = kv.Key;
                open.Ssh.FocusTerminal();
                SetStatus("切换到已打开的 SSH 标签：" + c.Address);
                return;
            }

            if (_gridMode) ExitGrid(-1);
            TabPage page = new TabPage(c.Name);
            page.BackColor = Ui.Surface;
            Session sess = new Session { Info = c.Clone(), Started = DateTime.Now };

            SshWorkbench wb = new SshWorkbench(sess.Info);
            if (_demo)
            {
                // Fabricated terminal + file rows: no ssh.exe, no real host.
                wb.UseDemoFiles();
                wb.DemoScreen = SshWorkbench.BuildDemoTranscript(sess.Info.UserName, "build-01");
            }
            // Host it as a child control of the tab (same trick as the file rail):
            // a bare Form is the one shape that already handles its own header,
            // footer and split layout independent of the main window chrome.
            wb.TopLevel = false;
            wb.FormBorderStyle = FormBorderStyle.None;
            wb.MinimumSize = new Size(0, 0);
            wb.Dock = DockStyle.Fill;
            page.Controls.Add(wb);
            wb.Visible = true;
            sess.Ssh = wb;

            _sessions[page] = sess;
            _tabs.TabPages.Add(page);
            _tabs.SelectedTab = page;
            SyncTabWidth();
            UpdateWelcome();
            SyncUi();

            // The embedded form never raises Shown, so start the shell explicitly
            // once the tab has been laid out - ConPTY then gets the real size.
            BeginInvoke(new MethodInvoker(delegate
            {
                try { wb.StartSession(); }
                catch (Exception ex) { SetStatus("SSH 启动异常：" + ex.Message); }
            }));
            SetStatus("已打开 SSH 标签：" + c.Address +
                      "（终端敲命令，旁边文件列表可直接拖拽传文件）");
        }

        /// <summary>Tool-menu entry: use the selected SSH host, else the first one on file.</summary>
        private void OpenSshPicker()
        {
            ConnectionInfo c = SelectedConnection();
            if (c == null || !c.IsSsh)
            {
                c = null;
                foreach (ConnectionInfo x in _store.Items)
                    if (x.IsSsh) { c = x; break; }
            }
            if (c == null)
            {
                MessageBox.Show(this,
                    "台账里还没有 SSH 主机。\r\n请点「新建连接」，把「协议」选为 SSH（Linux 终端 / 文件），\r\n" +
                    "填写地址、端口 22、用户名与密码或私钥。",
                    "RemoteHub", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            OpenSshManager(c);
        }

        private void OpenConnection(ConnectionInfo c)
        {
            // SSH hosts are not RDP sessions: they open the workbench (interactive
            // terminal with the remote file list visible alongside it).
            if (c != null && c.IsSsh)
            {
                OpenSshManager(c);
                return;
            }
            if (_gridMode) ExitGrid(-1);   // structural change: leave the wall first
            TabPage page = new TabPage(c.Name);
            page.BackColor = Ui.Surface;
            Session sess = new Session { Info = c, Started = DateTime.Now };
            RdpHost host = new RdpHost();
            page.Controls.Add(host);
            sess.Veil = MakeVeil(c);
            page.Controls.Add(sess.Veil);
            _tabs.TabPages.Add(page);
            _tabs.SelectedTab = page;
            SyncTabWidth();
            _sessions[page] = sess;
            sess.Host = host;
            UpdateWelcome();

            Application.DoEvents();
            PrepareAndConnect(page, sess);
            SyncUi();
        }

        private void PrepareAndConnect(TabPage page, Session sess)
        {
            RemoveBanner(page);
            if (sess.Veil != null)
            {
                sess.Veil.Visible = true;
                sess.Veil.BringToFront();   // the ActiveX control tries to stay on top
            }
            RdpHost host = sess.Host;
            ConnectionInfo c = sess.Info;
            if (_demo)
            {
                // Screenshot mode: keep the "正在连接" veil but never dial out.
                // Demo addresses are RFC 5737 TEST-NET, which is not routable.
                SetStatus("正在连接 " + c.Address + " ...");
                return;
            }
            int w = c.DesktopWidth, h = c.DesktopHeight;

            // Follow-the-window mode overrides a per-host fixed resolution: the session is
            // created at exactly the size of the area it will occupy, so nothing is letterboxed.
            if (Ui.FitToWindow || w <= 0 || h <= 0)
            {
                Size size = host.ClientSize;
                if (size.Width < 320 || size.Height < 240)
                {
                    // Layout not done yet: use the page's usable area (minus its padding).
                    size = page.ClientSize;
                    size.Width -= page.Padding.Horizontal;
                    size.Height -= page.Padding.Vertical;
                }
                w = size.Width;
                h = size.Height;
            }
            w = Math.Max(640, (w / 2) * 2);
            h = Math.Max(480, (h / 2) * 2);
            sess.FitApplied = false;
            try
            {
                bool ok = host.ApplySettings(c, w, h);
                if (!ok) throw new InvalidOperationException("无法设置 Server 属性，控件版本可能不兼容。");
                host.Connect();
                if (sess.Veil != null) sess.Veil.BringToFront();
                SetStatus("正在连接 " + c.Address + " ..." +
                    (string.IsNullOrEmpty(host.LastError) ? "" : " " + host.LastError));
            }
            catch (Exception ex)
            {
                ShowBanner(page, "连接失败：" + ex.Message);
                SetStatus("连接失败：" + ex.Message);
                Program.Log("CONNECT", ex);
                RecordEnd(sess, "连接失败", ex.Message);
            }
        }

        // ---------- follow-the-window sizing ----------

        private void ScheduleFit()
        {
            if (!Ui.FitToWindow || _fitTimer == null) return;
            _fitTimer.Stop();
            _fitTimer.Start();
        }

        private void ApplyFitToCurrent()
        {
            Session s = CurrentSession();
            if (s != null) ApplyFit(s);
        }

        /// <summary>
        /// Resizes the remote desktop to the exact area the control occupies. While connected
        /// this is a live resolution change, so no reconnect and no blank border.
        /// </summary>
        private void ApplyFit(Session s)
        {
            if (!Ui.FitToWindow || s == null || s.Host == null || s.Host.IsDisposed) return;
            Size area = s.Host.ClientSize;
            if (area.Width < 200 || area.Height < 150) return;
            try { s.Host.ResizeDesktop(area.Width, area.Height); }
            catch (Exception ex) { Program.Log("FIT", ex); }
        }

        private void ToggleFit()
        {
            Ui.FitToWindow = !Ui.FitToWindow;
            SyncFitUi();
            if (Ui.FitToWindow)
            {
                ApplyFitToCurrent();
                SetStatus("跟随窗口：开（分辨率随窗口调整）");
            }
            else
            {
                SetStatus("跟随窗口：关（使用主机配置的分辨率）");
            }
        }

        private void SyncFitUi()
        {
            if (_mFit != null) _mFit.Checked = Ui.FitToWindow;
            if (_statusBar != null) _statusBar.Invalidate();
        }

        private void ShowBanner(TabPage page, string message)
        {
            Session s;
            if (!_sessions.TryGetValue(page, out s)) return;
            RemoveBanner(page);
            if (s.Veil != null) s.Veil.Visible = false;
            Panel p = new Panel { Dock = DockStyle.Top, Height = 36, BackColor = Ui.CardAlt, Tag = "cardalt" };
            p.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen line = new Pen(Ui.Border))
                    e.Graphics.DrawLine(line, 0, p.Height - 1, p.Width, p.Height - 1);
            };
            Label l = new Label
            {
                Dock = DockStyle.Fill,
                Text = message,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(12, 0, 8, 0),
                ForeColor = Ui.Text,
                BackColor = Color.Transparent,
                Font = Ui.NewF(9F),
                Tag = "title"
            };
            Button reconnect = new Button { Text = "重连", Dock = DockStyle.Right, Width = 70 };
            Ui.StyleButton(reconnect, RhButtonKind.Chip);
            reconnect.Click += delegate { Reconnect(page); };
            Button close = new Button { Text = "关闭标签", Dock = DockStyle.Right, Width = 80 };
            Ui.StyleButton(close, RhButtonKind.Chip);
            close.Click += delegate { CloseTab(page); };
            p.Controls.Add(l);
            p.Controls.Add(reconnect);
            p.Controls.Add(close);
            page.Controls.Add(p);
            s.Banner = p;
            ScheduleFit();
        }

        private void RemoveBanner(TabPage page)
        {
            Session s;
            if (!_sessions.TryGetValue(page, out s)) return;
            if (s.Banner == null) return;
            try { page.Controls.Remove(s.Banner); s.Banner.Dispose(); } catch { }
            s.Banner = null;
            ScheduleFit();
        }

        /// <summary>Full-tab overlay shown while the RDP session is being established.</summary>
        private Panel MakeVeil(ConnectionInfo c)
        {
            Panel veil = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Surface, Tag = "surface" };
            veil.Paint += delegate(object sender, PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                int cx = veil.Width / 2;
                int cy = veil.Height / 2;
                Ui.DrawIcon(g, UiIcon.Logo, new Rectangle(cx - 24, cy - 78, 48, 48), Ui.Accent);
                Ui.DrawCentered(g, "正在连接 " + c.Address, Ui.F(12F, FontStyle.Bold), Ui.Text,
                    new Rectangle(cx - 220, cy - 22, 440, 28));
                Ui.DrawCentered(g, "建立 RDP 会话", Ui.F(9F), Ui.TextMuted,
                    new Rectangle(cx - 220, cy + 8, 440, 22));
            };
            return veil;
        }

        private void Reconnect(TabPage page)
        {
            if (_gridMode) ExitGrid(-1);
            Session s;
            if (!_sessions.TryGetValue(page, out s)) return;
            if (s.Ssh != null)
            {
                // Linux tab: restart the shell and rebuild the sftp session; the
                // file rail keeps its current directory. No RDP history record -
                // this tab is not an RDP session.
                s.Ssh.ReconnectSession();
                SetStatus("正在重连 SSH 会话 " + s.Info.Address + " ...");
                return;
            }
            if (s.ConnectedAt.HasValue && !s.HistoryWritten)
                RecordEnd(s, "重连", "本地正常断开");
            try { s.Host.Disconnect(); } catch { }
            RemoveBanner(page);
            if (s.Veil != null) { try { page.Controls.Remove(s.Veil); s.Veil.Dispose(); } catch { } s.Veil = null; }
            page.Controls.Remove(s.Host);
            try { s.Host.Dispose(); } catch { }
            RdpHost host = new RdpHost();
            page.Controls.Add(host);
            s.Veil = MakeVeil(s.Info);
            page.Controls.Add(s.Veil);
            s.Host = host;
            s.Notified = false;
            s.HistoryWritten = false;
            s.ConnectedAt = null;
            s.ManualDisconnect = false;
            s.Started = DateTime.Now;
            Application.DoEvents();
            PrepareAndConnect(page, s);
            SetStatus("正在重连 " + s.Info.Address + " ...");
        }

        private void CloseTab(TabPage page)
        {
            if (_gridMode) ExitGrid(-1);
            if (page == null) return;
            Session s;
            if (_sessions.TryGetValue(page, out s))
            {
                if (s.Ssh != null)
                {
                    // Stop ssh.exe and the sftp child before the tab disappears.
                    try { s.Ssh.StopSession(); } catch { }
                }
                else
                {
                    if (s.ConnectedAt.HasValue && !s.HistoryWritten)
                        RecordEnd(s, "关闭标签", "本地正常断开");
                    try { s.Host.Disconnect(); } catch { }
                }
                _sessions.Remove(page);
            }
            try { _tabs.TabPages.Remove(page); } catch { }
            SyncTabWidth();
            if (s != null)
            {
                if (s.Ssh != null) { try { s.Ssh.Dispose(); } catch { } }
                else { try { s.Host.Dispose(); } catch { } }
            }
            try { page.Dispose(); } catch { }
            UpdateWelcome();
            SyncUi();
        }

        private void CloseOtherTabs()
        {
            TabPage keep = _tabs.SelectedTab;
            List<TabPage> pages = new List<TabPage>(_sessions.Keys);
            foreach (TabPage p in pages) if (p != keep) CloseTab(p);
        }

        private void CloseAllTabs()
        {
            List<TabPage> pages = new List<TabPage>(_sessions.Keys);
            foreach (TabPage p in pages) CloseTab(p);
        }

        private Session CurrentSession()
        {
            if (_tabs.SelectedTab == null) return null;
            Session s;
            return _sessions.TryGetValue(_tabs.SelectedTab, out s) ? s : null;
        }

        private void DisconnectCurrent()
        {
            Session s = CurrentSession();
            if (s == null) { SetStatus("当前没有打开的会话。"); return; }
            if (s.Ssh != null)
            {
                s.Ssh.StopSession();
                SetStatus("已断开 SSH 会话 " + s.Info.Address + "（终端与文件列表已停止）");
                SyncUi();
                return;
            }
            s.ManualDisconnect = true;
            try { s.Host.Disconnect(); } catch { }
            ShowBanner(_tabs.SelectedTab, "已主动断开连接，可点击重连。");
            SetStatus("已断开 " + s.Info.Address);
        }

        private void ReconnectCurrent()
        {
            if (_tabs.SelectedTab == null) { SetStatus("当前没有打开的会话。"); return; }
            Reconnect(_tabs.SelectedTab);
        }

        private void ToggleFullScreen()
        {
            Session s = CurrentSession();
            if (s == null) { SetStatus("当前没有打开的会话。"); return; }
            if (s.Ssh != null)
            {
                SetStatus("SSH 标签本身就是窗口内的工作台，可用「切换布局」调整终端与文件栏的位置。");
                return;
            }
            try
            {
                bool on = s.Host.ToggleFullScreen();
                s.FullScreenAtTick = on;   // already synced inside ToggleFullScreen
                SetStatus(on
                    ? "全屏（Ctrl+Alt+Break 退出）"
                    : "已退出全屏");
                if (!on) this.Activate();
            }
            catch (Exception ex)
            {
                MessageBox.Show("全屏切换失败：" + ex.Message, "RemoteHub",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            SyncUi();
        }

        private void Timer_Tick(object sender, EventArgs e)
        {
            int online = 0;
            List<TabPage> pages = new List<TabPage>(_sessions.Keys);
            foreach (TabPage page in pages)
            {
                Session s = _sessions[page];
                if (s.Ssh != null)
                {
                    // Linux tab: "online" simply means the ssh.exe shell is alive.
                    if (s.Ssh.IsAlive) online++;
                    continue;
                }
                if (s.Host == null || s.Host.IsDisposed) continue;
                int state = s.Host.ConnectedState;
                if (state == 1)
                {
                    online++;
                    if (!s.ConnectedAt.HasValue)
                    {
                        s.ConnectedAt = DateTime.Now;
                        // 连上之后状态栏还挂着「正在连接 …」会让人以为一直在连。
                        SetStatus("已连接 " + s.Info.Address + " · " +
                                  s.Host.ClientSize.Width + "×" + s.Host.ClientSize.Height);
                    }
                    if (s.Veil != null && s.Veil.Visible) s.Veil.Visible = false;
                    // mstscax can enter / leave fullscreen on its own (Ctrl+Alt+Break):
                    // resync the remote resolution on every transition.
                    bool fs = s.Host.ReadFullScreen();
                    if (fs != s.FullScreenAtTick)
                    {
                        s.FullScreenAtTick = fs;
                        s.Host.SyncResolutionToFullScreen(fs);
                    }
                    // While fullscreen the desktop must stay at screen size - fitting it
                    // back to the (still window-sized) control area is what caused the
                    // big black letterbox bars.
                    if (Ui.FitToWindow && !fs) ApplyFit(s);
                }
                else
                {
                    // Do not let the "connecting" overlay hide a stuck connection forever.
                    if (s.Veil != null && s.Veil.Visible &&
                        (DateTime.Now - s.Started).TotalSeconds > 25)
                        s.Veil.Visible = false;
                    if (state == 0 && s.Host.EverConnected && !s.Notified)
                    {
                        s.Notified = true;
                        RecordEnd(s,
                            s.ManualDisconnect ? "主动断开" : "意外断开",
                            SessionHistory.DescribeReason(s.Host.DisconnectReasonCode));
                        ShowBanner(page, "远程会话已断开，可点击重连。");
                    }
                }
            }
            _onlineCount = online;
            int reachable = 0;
            lock (_probe)
                foreach (ProbeState st in _probe.Values)
                    if (st == ProbeState.Online) reachable++;
            _probeOnline = reachable;
            _statusDot = Ui.Ok;
            SetStatusPanes(online, _sessions.Count, _store.Items.Count, reachable, _store.Items.Count);
            if (_livePill != null) _livePill.Invalidate();
            _statusBar.Invalidate();
            InvalidateStrip();
            // The tree is NOT redrawn here: this timer runs every 1.5s to watch session
            // state, and repainting the host tree on every tick made it look like it was
            // constantly refreshing. The tree repaints itself only when probe results or
            // the stored hosts actually change (see StartProbe / BuildTree).
            if (_gridMode && _grid != null)
            {
                for (int i = 0; i < _gridPages.Count; i++)
                {
                    Session gs;
                    bool on = _sessions.TryGetValue(_gridPages[i], out gs) &&
                              gs.Host != null && !gs.Host.IsDisposed && gs.Host.IsOnline;
                    _grid.SetConnected(i, on);
                }
            }
            SyncFullScreenLabel();
        }

        private void SyncFullScreenLabel()
        {
            Session s = CurrentSession();
            bool on = s != null && s.Host != null && !s.Host.IsDisposed && s.Host.ReadFullScreen();
            _mFullScreen.Text = on ? "退出全屏 (F11)" : "切换全屏 (F11)";
        }

        private void SyncUi()
        {
            Session s = CurrentSession();
            this.Text = "RemoteHub - 内嵌远程桌面工作台" +
                        (s == null ? "" : "  [" + s.Info.Address + "]");
            SyncFullScreenLabel();
        }

        private void SetStatus(string message)
        {
            _lblMsg.Text = message;
        }

        /// <summary>Refreshes the four counter panes on the right of the status bar.</summary>
        private void SetStatusPanes(int online, int tabs, int hosts, int reachable, int total)
        {
            _statusPanes[0] = "在线 " + online;
            _statusPanes[1] = "标签 " + tabs;
            _statusPanes[2] = "主机 " + hosts;
            _statusPanes[3] = "可达 " + reachable + "/" + total;
        }

        /// <summary>Sends Ctrl+Alt+Del into the current remote session (secure attention sequence).</summary>
        private void SendSecureKey()
        {
            Session s = CurrentSession();
            if (s == null) { SetStatus("当前没有打开的会话。"); return; }
            if (s.Ssh != null)
            {
                SetStatus("SSH 标签是 Linux 终端，没有 Ctrl+Alt+Del；直接在终端里敲命令即可。");
                return;
            }
            string err = s.Host.SendCtrlAltDel();
            if (err == null)
            {
                SetStatus("已发送 Ctrl+Alt+Del");
                return;
            }
            SetStatus(err);
            if (_secureKeyHintShown) return;
            _secureKeyHintShown = true;
            MessageBox.Show(err + "\r\n\r\n" +
                "这是本机 Windows 版本对 RDP 控件的接口限制，不是软件故障。\r\n" +
                "在远程桌面窗口内按 Ctrl+Alt+End 可以达到完全相同的效果\r\n" +
                "（Ctrl+Alt+End 是 RDP 标准快捷键，等价于远程机的 Ctrl+Alt+Del）。",
                "RemoteHub", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ShowHistory()
        {
            using (SessionHistoryDialog d = new SessionHistoryDialog()) d.ShowDialog(this);
        }

        private void ClearHistory()
        {
            if (MessageBox.Show("确定清空全部连接历史吗？此操作不可撤销。", "RemoteHub",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            SessionHistory.Clear();
            SetStatus("连接历史已清空。");
        }

        /// <summary>Writes one immutable log row; a session is never recorded twice.</summary>
        private void RecordEnd(Session s, string outcome, string detail)
        {
            if (s == null || s.HistoryWritten || s.Info == null) return;
            s.HistoryWritten = true;
            DateTime start = s.ConnectedAt.HasValue ? s.ConnectedAt.Value : s.Started;
            DateTime end = DateTime.Now;
            SessionHistory.Append(new SessionRecord
            {
                Name = s.Info.Name,
                Address = s.Info.Address,
                UserName = s.Info.UserName,
                Started = start,
                Ended = end,
                Seconds = (int)Math.Max(0, (end - start).TotalSeconds),
                Outcome = outcome,
                Detail = detail ?? ""
            });
        }

        private void ShowFileTransfer()
        {
            Session s = CurrentSession();
            if (s != null && s.Ssh != null)
            {
                SetStatus("SSH 标签请直接用旁边的 Linux 文件列表：往里拖=上传，往外拖=下载。");
                return;
            }
            ConnectionInfo info = s != null ? s.Info : null;
            string state = (s != null && s.Host != null && !s.Host.IsDisposed)
                ? s.Host.RedirectionReport : "";
            using (FileTransferDialog d = new FileTransferDialog(info, _store.TransferFolder, state))
            {
                d.ShowDialog(this);
                if (!string.Equals(d.TransferFolder, _store.TransferFolder, StringComparison.OrdinalIgnoreCase))
                {
                    _store.TransferFolder = d.TransferFolder;
                    try { _store.Save(); } catch (Exception ex) { Program.Log("TRANSFER", ex); }
                }
            }
            SetStatus(@"磁盘映射与剪贴板共享：开");
        }

        private void ShowDiagnostics()
        {
            string report;
            try { report = Diagnostics.Run(); }
            catch (Exception ex) { report = "自检失败：" + ex; }
            using (DiagnosticsDialog d = new DiagnosticsDialog(report)) d.ShowDialog(this);
        }

        private void ShowShortcuts()
        {
            using (InfoDialog d = new InfoDialog("快捷键", "键盘与鼠标操作",
                "Ctrl + K  命令面板（所有命令 + 主机搜索）\r\n" +
                "Ctrl + N  新建      Ctrl + F  搜索      Ctrl + W  关闭标签\r\n" +
                "Ctrl + T  文件共享      F5  刷新列表      F11  全屏\r\n" +
                "Enter  连接选中主机      Delete  删除选中主机\r\n\r\n" +
                "画面大小：默认「跟随窗口」，远程分辨率随窗口自动调整；\r\n" +
                "关闭后按主机配置的分辨率显示（需重连生效）。\r\n\r\n" +
                @"文件共享：顶栏「传文件」。远程机地址栏输入 \\tsclient\C" + "\r\n" +
                "即可读写本机磁盘；小文件可「放入剪贴板」后到远程 Ctrl+V。\r\n\r\n" +
                "安全键：命令面板搜「安全键」向远程发送 Ctrl+Alt+Del；\r\n" +
                "若提示不支持，在远程窗口按 Ctrl+Alt+End 效果相同。\r\n\r\n" +
                "连接历史：命令面板搜「历史」，记录时长与断开方式。\r\n\r\n" +
                "注意：会话建立后键盘优先发给远端，请用顶栏或右键菜单操作。\r\n" +
                "全屏状态可用 Ctrl+Alt+Break 退出。"))
                d.ShowDialog(this);
        }

        private void ShowAbout()
        {
            using (InfoDialog d = new InfoDialog("关于 RemoteHub", "RemoteHub v" + Application.ProductVersion,
                "内嵌远程桌面工作台\r\n" +
                "运行模式：" + ConnectionStore.ModeText + "\r\n" +
                "当前主题：" + Ui.ThemeName + "\r\n" +
                "画面尺寸：" + (Ui.FitToWindow ? "跟随窗口（分辨率随窗口自动调整）" : "固定分辨率（使用主机配置）") + "\r\n\r\n" +
                "远程画面由系统自带 RDP ActiveX 控件 (mstscax.dll) 直接承载在本程序窗口内，\r\n" +
                "不是启动 mstsc.exe 外部窗口，可多标签同时连接多台主机。\r\n" +
                "Linux 主机也用同一排标签：一个标签内同时是 SSH 终端与远程文件列表，\r\n" +
                "Windows 远程与 Linux 终端不再分成两个窗口。\r\n\r\n" +
                "· 仅依赖 Windows 自带的 .NET Framework 4.x，无需额外运行时\r\n" +
                "· 不联网、不安装服务、被控端无需装任何 agent（只需开启系统远程桌面）\r\n" +
                "· 默认打通磁盘映射 + 剪贴板，远程机可直接读写本机文件（Ctrl+T）\r\n" +
                "· 音频可重定向到本机、留在远程或静音；工具栏可发送 Ctrl+Alt+Del\r\n" +
                "· 每次会话的开始、时长与断开原因都会写入连接历史（记录 → 查看）\r\n" +
                "· 密码使用当前 Windows 账户的 DPAPI 加密后落盘，明文仅存在于内存\r\n" +
                "· 安装版可从开始菜单 / 应用和功能卸载；绿色版直接删除目录即可"))
                d.ShowDialog(this);
        }

        // ==================== 1.3.0: probe / quick connect / scan / shot / grid / vault ====

        /// <summary>Re-checks every host on the thread pool; the tree repaints as results land.</summary>
        private void StartProbe(bool manual)
        {
            if (_store == null || IsDisposed) return;
            List<ConnectionInfo> items = new List<ConnectionInfo>(_store.Items);
            if (items.Count == 0) return;
            if (Environment.GetEnvironmentVariable("RH_PREVIEW_PROBE") == "1")
            {
                // Screenshot-only: exercise all three dot colours without network traffic.
                lock (_probe)
                {
                    _probe.Clear();
                    for (int i = 0; i < items.Count; i++)
                        _probe[items[i].Address] = (i % 3 == 0) ? ProbeState.Online
                            : (i % 3 == 1) ? ProbeState.Reachable : ProbeState.Offline;
                }
                _tree.Invalidate();
                return;
            }
            int gen = ++_probeGeneration;
            lock (_probe)
            {
                _probe.Clear();
                foreach (ConnectionInfo c in items) _probe[c.Address] = ProbeState.Checking;
            }
            _tree.Invalidate();
            if (manual) SetStatus("正在探测 " + items.Count + " 台主机的在线状态 ...");

            System.Threading.Tasks.Task.Factory.StartNew(delegate
            {
                try
                {
                    System.Threading.Tasks.Parallel.ForEach(items,
                        new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 8 },
                        delegate(ConnectionInfo c)
                        {
                            ProbeState st = NetProbe.Check(c, 700);
                            try
                            {
                                BeginInvoke(new Action(delegate
                                {
                                    if (IsDisposed || gen != _probeGeneration) return;
                                    lock (_probe) _probe[c.Address] = st;
                                    _tree.Invalidate();
                                }));
                            }
                            catch { }
                        });
                }
                catch { }
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (IsDisposed || gen != _probeGeneration) return;
                        int ok = 0;
                        lock (_probe)
                        {
                            foreach (ProbeState st in _probe.Values)
                                if (st == ProbeState.Online) ok++;
                        }
                        _probeOnline = ok;
                        if (manual) SetStatus("在线状态探测完成：" + ok + " / " + items.Count + " 台 RDP 端口可达。");
                    }));
                }
                catch { }
            });
        }

        /// <summary>Type an IP / name and press Enter. Falls back to a temporary session.</summary>
        private void QuickConnect()
        {
            string text = (_quick.Text ?? "").Trim();
            if (text.Length == 0) { SetStatus("请输入 IP 或主机名称后再回车。"); return; }

            string user = "";
            int at = text.IndexOf('@');
            if (at > 0) { user = text.Substring(0, at); text = text.Substring(at + 1); }
            string host = text;
            int port = 3389;
            int colon = text.LastIndexOf(':');
            if (colon > 0)
            {
                int p;
                if (int.TryParse(text.Substring(colon + 1), out p) && p > 0 && p <= 65535)
                {
                    host = text.Substring(0, colon);
                    port = p;
                }
            }
            if (host.Length == 0) { SetStatus("地址为空。"); return; }

            ConnectionInfo match = null;
            int hits = 0;
            foreach (ConnectionInfo c in _store.Items)
            {
                bool hit = string.Equals(c.Name, text, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(c.Host, host, StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(c.Address, host + (port == 3389 ? "" : ":" + port),
                               StringComparison.OrdinalIgnoreCase) ||
                           (!string.IsNullOrEmpty(c.Notes) &&
                            c.Notes.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0);
                if (hit) { if (match == null) match = c; hits++; }
            }
            if (match != null)
            {
                OpenConnection(match.Clone());
                SetStatus("快速连接 " + match.Address +
                    (hits > 1 ? "（匹配到 " + hits + " 台，已连接第一台）" : "。"));
                _quick.Text = "";
                return;
            }

            ConnectionInfo temp = new ConnectionInfo();
            temp.Name = string.IsNullOrEmpty(user) ? host : user + "@" + host;
            temp.Host = host;
            temp.Port = port;
            temp.UserName = user;
            temp.Group = "临时连接";
            temp.ShareDrives = true;
            temp.ShareClipboard = true;
            OpenConnection(temp);
            _quick.Text = "";
            SetStatus("临时连接 " + temp.Address + "（未入台账，⋯ → 将当前会话保存到台账）。");
        }

        private void SaveCurrentToBook()
        {
            Session s = CurrentSession();
            if (s == null) { SetStatus("当前没有会话可保存。"); return; }
            ConnectionInfo c = s.Info.Clone();
            if (_store.IsDuplicate(c, null))
            {
                SetStatus("台账里已有 " + c.Address + "，无需重复保存。");
                return;
            }
            _store.Items.Add(c);
            _store.Save();
            BuildTree(CleanFilter());
            StartProbe(false);
            SetStatus("已把 " + c.Address + " 保存到主机台账。");
        }

        private void ShowLanScan()
        {
            using (LanScanDialog d = new LanScanDialog())
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                int added = 0, skipped = 0;
                foreach (ConnectionInfo c in d.Selected)
                {
                    if (_store.IsDuplicate(c, null)) { skipped++; continue; }
                    _store.Items.Add(c);
                    added++;
                }
                if (added > 0)
                {
                    _store.Save();
                    BuildTree(CleanFilter());
                    StartProbe(false);
                }
                SetStatus("局域网扫描：新增 " + added + " 台（分组「扫描发现」）" +
                    (skipped > 0 ? "，跳过 " + skipped + " 台重复。" : "。"));
            }
        }

        /// <summary>Grabs the visible remote desktop (or the SSH tab) into a PNG and the clipboard.</summary>
        private void CaptureSession()
        {
            Session s = CurrentSession();
            Control view = s == null ? null : (s.Ssh != null ? (Control)s.Ssh : (Control)s.Host);
            if (view == null || view.IsDisposed || !view.Visible ||
                view.Width < 20 || view.Height < 20)
            {
                SetStatus("当前没有可见的会话画面可截图。");
                return;
            }
            try
            {
                Rectangle r = view.RectangleToScreen(view.ClientRectangle);
                if (r.Width < 20 || r.Height < 20) { SetStatus("会话区域太小，无法截图。"); return; }
                using (Bitmap bmp = new Bitmap(r.Width, r.Height))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                        g.CopyFromScreen(r.Location, Point.Empty, r.Size);
                    string dir = Path.Combine(ConnectionStore.DirectoryPath, "Screenshots");
                    Directory.CreateDirectory(dir);
                    string file = Path.Combine(dir,
                        SafeFileName(s.Info.Name) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".png");
                    bmp.Save(file, ImageFormat.Png);
                    try { Clipboard.SetImage(new Bitmap(bmp)); } catch { }
                    SetStatus("已截图 " + file + "（同时已放入剪贴板）");
                }
            }
            catch (Exception ex) { SetStatus("截图失败：" + ex.Message); }
        }

        private static string SafeFileName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "session";
            foreach (char ch in Path.GetInvalidFileNameChars()) s = s.Replace(ch, '_');
            return s.Length > 48 ? s.Substring(0, 48) : s;
        }

        private void ToggleGrid()
        {
            if (_gridMode) { ExitGrid(-1); return; }
            if (_sessions.Count < 2)
            {
                SetStatus("多画面宫格至少需要 2 个会话，请先连接两台主机。");
                return;
            }
            EnterGrid();
        }

        private void EnterGrid()
        {
            _gridPages.Clear();
            List<SessionGrid.Item> items = new List<SessionGrid.Item>();
            int max = Math.Min(4, _tabs.TabPages.Count);
            for (int i = 0; i < max; i++)
            {
                TabPage page = _tabs.TabPages[i];
                Session s;
                if (!_sessions.TryGetValue(page, out s) || s.Host == null || s.Host.IsDisposed) continue;
                items.Add(new SessionGrid.Item
                {
                    Title = s.Info.Name,
                    Sub = s.Info.Address,
                    View = s.Host,
                    Overlay = s.Veil
                });
                _gridPages.Add(page);
            }
            if (items.Count < 2) { SetStatus("可用会话不足 2 个，无法进入宫格。"); return; }
            _grid.ShowItems(items, 2);
            _gridMode = true;
            _tabs.Visible = false;
            _welcome.Visible = false;
            _grid.Visible = true;
            _grid.BringToFront();
            SetStatus("多画面宫格：" + items.Count + " 台并排显示，双击标题返回标签视图。");
        }

        private void ExitGrid(int selectIndex)
        {
            if (!_gridMode) return;
            _grid.ReleaseViews();
            foreach (TabPage page in _tabs.TabPages)
            {
                Session s;
                if (!_sessions.TryGetValue(page, out s) || s.Host == null || s.Host.IsDisposed) continue;
                if (s.Host.Parent != page)
                {
                    s.Host.Dock = DockStyle.Fill;
                    page.Controls.Add(s.Host);
                }
                if (s.Veil != null && s.Veil.Parent != page)
                {
                    s.Veil.Dock = DockStyle.Fill;
                    page.Controls.Add(s.Veil);
                    if (s.Veil.Visible) s.Veil.BringToFront();
                }
            }
            _grid.Visible = false;
            _tabs.Visible = true;
            _gridMode = false;
            _gridPages.Clear();
            if (selectIndex >= 0 && selectIndex < _tabs.TabPages.Count)
                _tabs.SelectedTab = _tabs.TabPages[selectIndex];
            UpdateWelcome();
            ScheduleFit();
            SetStatus("已返回标签视图。");
        }

        private void Grid_Activate(int index)
        {
            TabPage page = (index >= 0 && index < _gridPages.Count) ? _gridPages[index] : null;
            int at = page == null ? -1 : _tabs.TabPages.IndexOf(page);
            ExitGrid(at);
        }

        private void LockNow()
        {
            if (_vault == null || !_vault.Enabled)
            {
                SetStatus("尚未设置主密码。可在 ⋯ → 主密码 / 自动锁定… 中设置。");
                return;
            }
            if (_gridMode) ExitGrid(-1);
            _lock.ShowLock();
        }

        private void ShowVaultSettings()
        {
            using (VaultSettingsDialog d = new VaultSettingsDialog(_vault))
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                _vault = VaultConfig.Load();
                _lock.SetConfig(_vault);
                SetStatus(d.Removed ? "已取消主密码。" : "已保存主密码与自动锁定设置。");
            }
        }

        /// <summary>Preview helper for --shotgrid.</summary>
        internal void PreviewShowGrid()
        {
            if (_sessions.Count < 2) PreviewOpenFirstHost();
            EnterGrid();
        }

        /// <summary>
        /// 1.11: the menu bar lives here now. Every command that used to sit behind
        /// 文件 / 编辑 / 视图 / 工具 / 帮助 is one search box away, and the address book
        /// is searchable in the same list — typing "web" and pressing Enter connects.
        /// </summary>
        private void ShowCommandPalette()
        {
            // 弹出层而不是模态框：模态会把主窗体禁用，点外面只会「叮」一声，只有 Esc 能关。
            // 非模态 + 失活即收起，点主窗体、点别的程序、点桌面都能关掉。
            CommandPalette open = CommandPalette.Current;
            if (open != null && !open.IsDisposed && open.Visible)
            {
                open.Close();
                return;
            }
            // 刚关掉的 300ms 内不再弹：点回触发源时，Click 可能晚于 Deactivate 到达，
            // 没有这道闸就会出现「点一下关掉又立刻弹出来」。
            if (CommandPalette.LastClosedTick != 0 &&
                unchecked(Environment.TickCount - CommandPalette.LastClosedTick) < 300)
                return;

            CommandPalette dlg = BuildPalette();
            dlg.FormClosed += delegate { dlg.Dispose(); };
            dlg.Show(this);
        }

        /// <summary>Builds the palette without showing it, so preview modes can render it.</summary>
        internal CommandPalette BuildPalette()
        {
            List<CommandPalette.Item> items = new List<CommandPalette.Item>();
            Action<string, string, string, Action> add = delegate(string g, string t, string k, Action a)
            {
                items.Add(new CommandPalette.Item(g, t, "", k, a));
            };

            add("文件", "新建连接", "Ctrl N", delegate { NewConnection(); });
            add("文件", "编辑当前主机", "", delegate { EditSelected(); });
            add("文件", "删除当前主机", "", delegate { DeleteSelected(); });
            add("文件", "复制一份主机", "", delegate { DuplicateSelected(); });
            add("文件", "批量导入主机 (CSV)", "", delegate { ImportHosts(); });
            add("文件", "导出台账 CSV", "", delegate { ExportCsv(); });

            add("连接", "连接选中主机", "Enter", delegate { ConnectSelected(); });
            add("连接", "断开当前会话", "", delegate { DisconnectCurrent(); });
            add("连接", "重新连接当前会话", "", delegate { ReconnectCurrent(); });
            add("连接", "批量连接整个分组", "", delegate { BatchConnectGroup(); });
            add("连接", "将当前会话保存到台账", "", delegate { SaveCurrentToBook(); });

            add("视图", "切换深色 / 浅色主题", "", delegate { ToggleTheme(); });
            add("视图", "远程画面跟随窗口", "", delegate { ToggleFit(); });
            add("视图", "切换全屏", "F11", delegate { ToggleFullScreen(); });
            add("视图", "多画面宫格", "Ctrl Shift G", delegate { ToggleGrid(); });
            add("视图", "关闭当前标签", "Ctrl W", delegate { CloseCurrentTab(); });
            add("视图", "关闭所有标签", "", delegate { CloseAllTabs(); });

            add("工具", "局域网扫描 / 发现主机", "", delegate { ShowLanScan(); });
            add("工具", "立即重新探测在线状态", "", delegate { StartProbe(true); });
            add("工具", "文件共享 / 传输", "Ctrl T", delegate { ShowFileTransfer(); });
            add("工具", "SSH 标签（终端 + 文件同屏）", "", delegate { OpenSshPicker(); });
            add("工具", "发送 Ctrl Alt Del", "", delegate { SendSecureKey(); });
            add("工具", "会话截图", "Ctrl Shift S", delegate { CaptureSession(); });
            add("工具", "刷新台账", "F5", delegate { BuildTree(CleanFilter()); });

            add("安全", "立即锁定台账", "Ctrl Shift L", delegate { LockNow(); });
            add("安全", "主密码 / 自动锁定", "", delegate { ShowVaultSettings(); });

            add("帮助", "连接历史", "", delegate { ShowHistory(); });
            add("帮助", "清空连接历史", "", delegate { ClearHistory(); });
            add("帮助", "环境自检", "", delegate { ShowDiagnostics(); });
            add("帮助", "快捷键说明", "", delegate { ShowShortcuts(); });
            add("帮助", "关于 RemoteHub", "", delegate { ShowAbout(); });

            if (_store != null)
            {
                foreach (ConnectionInfo c in _store.Items)
                {
                    ConnectionInfo host = c;
                    bool ssh = string.Equals(host.Protocol, "SSH", StringComparison.OrdinalIgnoreCase);
                    items.Add(new CommandPalette.Item(
                        ssh ? "SSH 主机" : "RDP 主机",
                        host.Name + "   " + host.Host,
                        "",
                        ssh ? "sftp" : host.Port.ToString(),
                        delegate { OpenConnection(host.Clone()); }));
                }
            }

            return new CommandPalette(items);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (_lock != null && _lock.Visible) return true;   // locked: swallow every shortcut
            if (keyData == (Keys.Control | Keys.K)) { ShowCommandPalette(); return true; }
            if (keyData == (Keys.Control | Keys.Shift | Keys.S)) { CaptureSession(); return true; }
            if (keyData == (Keys.Control | Keys.Shift | Keys.L)) { LockNow(); return true; }
            if (keyData == (Keys.Control | Keys.Shift | Keys.G)) { ToggleGrid(); return true; }
            if (keyData == (Keys.Control | Keys.Q)) { _quick.Focus(); _quick.SelectAll(); return true; }
            if (keyData == Keys.F11) { ToggleFullScreen(); return true; }
            if (keyData == (Keys.Control | Keys.W)) { CloseCurrentTab(); return true; }
            if (keyData == (Keys.Control | Keys.N)) { NewConnection(); return true; }
            if (keyData == (Keys.Control | Keys.F)) { _search.Focus(); _search.SelectAll(); return true; }
            if (keyData == (Keys.Control | Keys.T)) { ShowFileTransfer(); return true; }
            if (keyData == Keys.F5) { BuildTree(CleanFilter()); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void CloseCurrentTab()
        {
            if (_tabs.SelectedTab == null) { SetStatus("当前没有打开的标签。"); return; }
            CloseTab(_tabs.SelectedTab);
        }

        /// <summary>Used only by the --shotopen preview mode to render a live tab.</summary>
        internal bool PreviewOpenFirstHost()
        {
            if (_store == null || _store.Items.Count == 0) return false;
            // Preview only: RH_PREVIEW_TAB picks which kind of tab to render.
            // "ssh"   -> the SSH workbench in a tab
            // "mixed" -> an RDP tab plus an SSH tab side by side
            string kind = Environment.GetEnvironmentVariable("RH_PREVIEW_TAB") ?? "";
            ConnectionInfo first = _store.Items[0];
            ConnectionInfo ssh = _store.Items.Find(delegate(ConnectionInfo i) { return i.IsSsh; });
            if (kind.Equals("ssh", StringComparison.OrdinalIgnoreCase) && ssh != null)
                first = ssh;
            OpenConnection(first.Clone());
            if (kind.Equals("mixed", StringComparison.OrdinalIgnoreCase) && ssh != null)
                OpenConnection(ssh.Clone());
            if (Environment.GetEnvironmentVariable("RH_PREVIEW_TABS") == "2")
            {
                // Preview only: open a *different* host. Opening the same one twice
                // is rejected by Windows (one interactive session per host), which
                // would render the second cell as "not connected" in the screenshots.
                ConnectionInfo second = _store.Items.Count > 1
                    ? _store.Items[1]
                    : _store.Items[0];
                OpenConnection(second.Clone());
            }
            return true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try { _timer.Stop(); } catch { }
            List<TabPage> pages = new List<TabPage>(_sessions.Keys);
            foreach (TabPage p in pages)
            {
                Session s;
                if (_sessions.TryGetValue(p, out s) && s != null)
                {
                    if (s.Ssh != null) { try { s.Ssh.StopSession(); } catch { } continue; }
                    if (s.ConnectedAt.HasValue && !s.HistoryWritten)
                        RecordEnd(s, "关闭标签", "程序退出，会话结束");
                    try { s.Host.Disconnect(); } catch { }
                }
            }
            base.OnFormClosing(e);
        }
    }
}
