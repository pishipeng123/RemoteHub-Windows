using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace RemoteHub
{
    /// <summary>
    /// 1.11 的全局命令面板（Ctrl K）。菜单栏收进顶栏之后，这里是所有低频命令的唯一入口：
    /// 敲几个字就能找到"导出 CSV""锁定台账""局域网扫描"，也能直接搜到台账里的主机并连接。
    /// 纯自绘，无第三方依赖，跟随 Ui 主题（浅色 / 深色同时可用）。
    /// </summary>
    internal sealed class CommandPalette : Form
    {
        internal sealed class Item
        {
            public string Group;
            public string Title;
            public string Detail;
            public string Keys;
            public Action Run;

            public Item(string group, string title, string detail, string keys, Action run)
            {
                Group = group; Title = title; Detail = detail; Keys = keys; Run = run;
            }
        }

        private const int SearchHeight = 54;
        private const int FooterHeight = 32;
        private const int RowHeight = 44;
        private const int EM_SETCUEBANNER = 0x1501;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

        private readonly List<Item> _all;
        private readonly List<Item> _view = new List<Item>();
        private TextBox _input;
        private ListBox _list;
        private Label _empty;

        /// <summary>当前打开着的面板（同一时间只允许一个，供主窗体做「再点一次即收起」）。</summary>
        internal static CommandPalette Current;

        /// <summary>最近一次关闭的时刻，用来抑制「关掉的同时又被同一个 Click 重新弹出」。</summary>
        internal static int LastClosedTick;

        /// <summary>截图模式需要在失焦后仍然保留面板，那里会把它关掉。</summary>
        internal bool CloseOnDeactivate = true;

        private bool _activated;
        private bool _closing;

        internal CommandPalette(IEnumerable<Item> items) : this(items, "命令面板")
        {
        }

        internal CommandPalette(IEnumerable<Item> items, string caption)
        {
            _all = new List<Item>(items);
            Text = caption;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(680, 470);
            BackColor = Ui.Card;
            ShowInTaskbar = false;
            KeyPreview = true;
            DoubleBuffered = true;
            Font = Ui.NewF(9F);

            BuildUi();
            Filter("");
        }

        private void BuildUi()
        {
            Panel head = new Panel { Dock = DockStyle.Top, Height = SearchHeight, BackColor = Ui.Card };
            head.Paint += delegate(object s, PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                Ui.DrawIcon(g, UiIcon.Search, new Rectangle(18, SearchHeight / 2 - 8, 16, 16), Ui.TextMuted, 1.8f);
                using (Pen p = new Pen(Ui.BorderSoft))
                    g.DrawLine(p, 0, head.Height - 1, head.Width, head.Height - 1);
            };

            _input = new TextBox
            {
                BorderStyle = BorderStyle.None,
                BackColor = Ui.Card,
                ForeColor = Ui.Text,
                Font = Ui.NewF(12F),
                Location = new Point(46, 16),
                Width = head.Width - 60
            };
            _input.TextChanged += delegate { Filter(_input.Text); };
            _input.HandleCreated += delegate
            {
                try { SendMessage(_input.Handle, EM_SETCUEBANNER, (IntPtr)1, "搜索命令、主机名或 IP…"); }
                catch { }
            };
            _input.KeyDown += Input_KeyDown;
            head.Controls.Add(_input);
            // head 是 Dock=Top，构造时宽度还是默认值；输入框必须跟着面板宽度重排，
            // 否则占位提示会在 140px 处被截断。
            head.Resize += delegate
            {
                _input.Width = Math.Max(120, head.Width - 60);
            };

            Panel foot = new Panel { Dock = DockStyle.Bottom, Height = FooterHeight, BackColor = Ui.CardAlt };
            foot.Paint += delegate(object s, PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                using (Pen p = new Pen(Ui.BorderSoft)) g.DrawLine(p, 0, 0, foot.Width, 0);
                TextRenderer.DrawText(g, "↑↓ 选择      Enter 执行      Esc 或点外侧 关闭", Ui.F(8.5F),
                    new Rectangle(16, 0, foot.Width - 32, foot.Height), Ui.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
                TextRenderer.DrawText(g, "RemoteHub  ·  Ctrl K", Ui.F(8.5F),
                    new Rectangle(16, 0, foot.Width - 32, foot.Height), Ui.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            };

            _list = new BufferedListBox()
            {
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                DrawMode = DrawMode.OwnerDrawFixed,
                ItemHeight = RowHeight,
                IntegralHeight = false,
                BackColor = Ui.Card,
                ForeColor = Ui.Text,
                Font = Ui.NewF(9F)
            };
            _list.DrawItem += List_DrawItem;
            _list.DoubleClick += delegate { Accept(); };
            _list.KeyDown += Input_KeyDown;

            _empty = new Label
            {
                Dock = DockStyle.Fill,
                Text = "没有匹配的命令",
                TextAlign = ContentAlignment.MiddleCenter,
                ForeColor = Ui.TextMuted,
                BackColor = Ui.Card,
                Visible = false
            };

            Controls.Add(_list);
            Controls.Add(_empty);
            Controls.Add(foot);
            Controls.Add(head);
            Padding = new Padding(1);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            using (Pen p = new Pen(Ui.Border))
                e.Graphics.DrawRectangle(p, 0, 0, Width - 1, Height - 1);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Current = this;
            _input.Focus();
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            _activated = true;
        }

        /// <summary>
        /// 弹出层语义：点到面板外面（主窗体、别的程序、桌面）就收起，而不是非得按 Esc。
        /// 用 BeginInvoke 延后一拍再关，原因有两个：① Deactivate 发生在激活转移的当下，
        /// 同步 Close() 会把随后要派发的鼠标消息一起吞掉；② 点回触发面板的那个搜索框时，
        /// 必须先让 Click 事件跑完（它会把面板 toggle 掉），否则顺序颠倒会「关了又开」。
        /// </summary>
        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            if (!CloseOnDeactivate || !_activated || _closing || IsDisposed) return;
            try
            {
                BeginInvoke((MethodInvoker)delegate
                {
                    if (!_closing && !IsDisposed) Close();
                });
            }
            catch (InvalidOperationException)
            {
                // 句柄已销毁：直接关，别再排队。
                if (!IsDisposed) Close();
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _closing = true;
            LastClosedTick = Environment.TickCount;
            if (Current == this) Current = null;
            base.OnFormClosing(e);
        }

        /// <summary>再按一次 Ctrl+K 收起面板：弹出层的常规手感，和主窗体那边对称。</summary>
        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == (Keys.Control | Keys.K)) { Close(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        /// <summary>Centres the palette over its owner even though it is borderless.</summary>
        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            if (Owner != null)
                Location = new Point(Owner.Left + (Owner.Width - Width) / 2,
                                     Owner.Top + Math.Max(60, (Owner.Height - Height) / 3));
        }

        private void Filter(string text)
        {
            string q = (text ?? "").Trim();
            _view.Clear();
            if (q.Length == 0)
            {
                _view.AddRange(_all);
            }
            else
            {
                List<Item> starts = new List<Item>(), contains = new List<Item>();
                foreach (Item it in _all)
                {
                    if (Matches(it, q, true)) starts.Add(it);
                    else if (Matches(it, q, false)) contains.Add(it);
                }
                _view.AddRange(starts);
                _view.AddRange(contains);
            }

            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (Item it in _view) _list.Items.Add(it.Title);
            _list.EndUpdate();

            bool any = _view.Count > 0;
            _list.Visible = any;
            _empty.Visible = !any;
            if (any) _list.SelectedIndex = 0;
        }

        private static bool Matches(Item it, string q, bool prefix)
        {
            string[] fields = new string[] { it.Title, it.Group, it.Detail };
            foreach (string f in fields)
            {
                if (string.IsNullOrEmpty(f)) continue;
                int at = f.IndexOf(q, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                if (!prefix || at == 0) return true;
            }
            return false;
        }

        private void Input_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { Close(); e.Handled = true; e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.Enter) { Accept(); e.Handled = true; e.SuppressKeyPress = true; return; }
            if (e.KeyCode == Keys.Down)
            {
                if (_list.Items.Count > 0)
                    _list.SelectedIndex = Math.Min(_list.Items.Count - 1, _list.SelectedIndex + 1);
                e.Handled = true; e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.Up)
            {
                if (_list.Items.Count > 0)
                    _list.SelectedIndex = Math.Max(0, _list.SelectedIndex - 1);
                e.Handled = true; e.SuppressKeyPress = true;
                return;
            }
            // 输入焦点留在文本框里：任何普通按键都转回搜索框，避免方向键之外的键被吞掉。
            if (sender == _list && e.KeyCode != Keys.Tab)
            {
                _input.Focus();
                SendKeys.SendWait("{RIGHT}");
            }
        }

        private void Accept()
        {
            int i = _list.SelectedIndex;
            if (i < 0 || i >= _view.Count) return;
            Item it = _view[i];
            Close();
            if (it.Run != null)
            {
                // 等面板真正关掉再执行，避免目标对话框被本窗体的模态循环挡住。
                Application.Idle += RunOnce;
                _pending = it.Run;
            }
        }

        private Action _pending;

        private void RunOnce(object sender, EventArgs e)
        {
            Application.Idle -= RunOnce;
            Action a = _pending;
            _pending = null;
            if (a != null) a();
        }

        /// <summary>
        /// 打开双缓冲的 ListBox。OwnerDraw 列表在快速改选或滚动时会闪，也会留下半张残影；
        /// 双缓冲 + DrawItem 里的显式擦底，两样一起才干净。
        /// </summary>
        private sealed class BufferedListBox : ListBox
        {
            public BufferedListBox() { DoubleBuffered = true; }
        }

        private void List_DrawItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _view.Count) return;
            Item it = _view[e.Index];
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // 先把整行铺成列表底色。OwnerDraw 的 ListBox 不会替我们擦背景，少了这一步，
            // 上一次选中时画的粗体标题和圆角底色会原样留在原地，再叠一层常规体就成了重影。
            using (SolidBrush bg = new SolidBrush(Ui.Card)) g.FillRectangle(bg, e.Bounds);

            Rectangle row = new Rectangle(8, e.Bounds.Top + 2, _list.ClientSize.Width - 16, RowHeight - 4);
            bool sel = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            if (sel)
                using (SolidBrush b = new SolidBrush(Ui.AccentSoft)) Ui.FillRound(g, b, row, Ui.Radius);

            // 协议 / 分组标签：RDP 靛蓝、SSH 青绿，其余用中性灰。颜色只在选中行上更明显。
            Color tag = Ui.TextMuted;
            bool proto = false;
            if (it.Group != null && it.Group.StartsWith("SSH", StringComparison.Ordinal)) { tag = Ui.Ssh; proto = true; }
            else if (it.Group != null && it.Group.StartsWith("RDP", StringComparison.Ordinal)) { tag = Ui.Rdp; proto = true; }
            else if (sel) tag = Ui.Accent;

            Rectangle tagRect = new Rectangle(row.Left + 10, row.Top, 74, row.Height);
            TextRenderer.DrawText(g, it.Group ?? "", Ui.F(8.5F, proto ? FontStyle.Bold : FontStyle.Regular), tagRect, tag,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

            int keyW = string.IsNullOrEmpty(it.Keys) ? 0 : TextRenderer.MeasureText(it.Keys, Ui.F(8.5F)).Width + 12;
            Rectangle titleRect = new Rectangle(tagRect.Right, row.Top, row.Width - tagRect.Width - keyW - 20, row.Height);
            TextRenderer.DrawText(g, it.Title, Ui.F(9.5F, sel ? FontStyle.Bold : FontStyle.Regular), titleRect,
                sel ? Ui.Text : Ui.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);

            if (keyW > 0)
                TextRenderer.DrawText(g, it.Keys, Ui.F(8.5F),
                    new Rectangle(row.Right - keyW - 6, row.Top, keyW, row.Height), Ui.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        }
    }
}
