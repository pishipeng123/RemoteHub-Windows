using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace RemoteHub
{
    /// <summary>
    /// A small, dependency-free terminal emulator control. It renders the ANSI/VT
    /// byte stream coming from <see cref="ConPty"/> into a character grid and turns
    /// keystrokes back into terminal bytes. Deliberately covers the subset real
    /// shells and TUI tools use (CSI cursor/erase/SGR, 16/256/truecolour, alt
    /// screen, scroll region) rather than implementing the whole VT spec.
    /// </summary>
    internal sealed class VtTerminal : Control
    {
        // ------------------------------------------------------------------
        // Cell model
        // ------------------------------------------------------------------
        private struct Cell
        {
            public char Ch;
            public Color Fg;
            public Color Bg;
            public bool Bold;
            public bool Dim;
            public bool Inverse;
            public bool Underline;
            public bool Wide;     // first half of a double-width glyph
            public bool Spacer;   // second half placeholder, never drawn
        }

        private enum ParseState { Ground, Escape, Csi, Osc, Charset }

        // ------------------------------------------------------------------
        // Palette. Terminals are conventionally dark even in a light app theme;
        // the surrounding chrome still follows Ui, this canvas does not.
        // ------------------------------------------------------------------
        private static readonly Color TermBack = Color.FromArgb(22, 24, 31);
        private static readonly Color TermFore = Color.FromArgb(214, 219, 232);
        private static readonly Color[] Ansi = new Color[]
        {
            Color.FromArgb(38, 41, 52),    // 0 black
            Color.FromArgb(232, 96, 96),   // 1 red
            Color.FromArgb(96, 196, 118),  // 2 green
            Color.FromArgb(232, 190, 96),  // 3 yellow
            Color.FromArgb(96, 152, 240),  // 4 blue
            Color.FromArgb(198, 132, 232), // 5 magenta
            Color.FromArgb(96, 202, 214),  // 6 cyan
            Color.FromArgb(214, 219, 232), // 7 white
            Color.FromArgb(96, 101, 116),  // 8 bright black
            Color.FromArgb(255, 134, 134), // 9 bright red
            Color.FromArgb(134, 232, 154), // 10 bright green
            Color.FromArgb(255, 224, 134), // 11 bright yellow
            Color.FromArgb(134, 182, 255), // 12 bright blue
            Color.FromArgb(232, 172, 255), // 13 bright magenta
            Color.FromArgb(134, 236, 244), // 14 bright cyan
            Color.FromArgb(246, 248, 255), // 15 bright white
        };

        // ------------------------------------------------------------------
        // State
        // ------------------------------------------------------------------
        private ConPty _pty;
        private bool _running;
        private Font _font;
        private int _charW = 8, _lineH = 16;
        private int _cols = 80, _rows = 24;
        private Cell[][] _screen;
        private readonly List<Cell[]> _history = new List<Cell[]>();
        private int _curRow, _curCol;
        private int _scrollTop, _scrollBottom;
        private int _viewOffset;

        // Current SGR attributes
        private Color _fg = Color.Empty, _bg = Color.Empty;
        private bool _bold, _dim, _inverse, _underline, _hidden;
        private int _savedRow, _savedCol;
        private Color _savedFg, _savedBg;
        private bool _savedBold, _savedDim, _savedInverse, _savedUnderline;
        private bool _cursorVisible = true;
        private bool _appCursorKeys;
        private bool _autoWrap = true;
        private bool _wrapPending;
        private bool _altActive;
        private Cell[][] _mainScreen;
        private int _mainRow, _mainCol;

        // Parser
        private ParseState _state = ParseState.Ground;
        private readonly StringBuilder _param = new StringBuilder();
        private readonly StringBuilder _osc = new StringBuilder();
        private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();

        // Incoming bytes are queued by the reader thread and drained on the UI
        // thread, so a burst of output results in one paint instead of hundreds.
        private readonly List<byte[]> _pending = new List<byte[]>();
        private bool _drainScheduled;

        // Selection (row/col in the combined history+screen buffer)
        private bool _selecting, _hasSelection;
        private int _selStart, _selEnd;
        private ContextMenuStrip _ctx;

        private string _password = "";
        private bool _autoPasswordSent;
        private DateTime _startedAt;
        // Rolling tail of decoded output; prompt detection must survive a prompt
        // that is split across two reads. Never rendered, capped at 2 KB.
        private readonly StringBuilder _recentText = new StringBuilder();
        private static readonly Regex PasswordPrompt = new Regex(
            @"(?i)(password\s*[:：]|'s password|密码\s*[:：]|passphrase\s*[:：])",
            RegexOptions.Compiled);

        public event Action<string> StatusChanged;
        public bool Running { get { return _running; } }
        public float FontSize { get { return _font == null ? 10F : _font.Size; } }

        public VtTerminal()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.Selectable, true);
            BackColor = TermBack;
            ForeColor = TermFore;
            TabStop = true;
            Cursor = Cursors.IBeam;
            _font = new Font("Consolas", 10F, FontStyle.Regular, GraphicsUnit.Point);
            _scrollBottom = _rows - 1;
            _screen = NewScreen(_rows, _cols);
            BuildContextMenu();
            RecalcSize(false);
        }

        // ------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------

        /// <summary>Launch ssh.exe inside a ConPTY and start rendering its output.</summary>
        public void Start(ConnectionInfo c)
        {
            Stop();
            _password = c.Password ?? "";
            _autoPasswordSent = false;
            _recentText.Length = 0;
            _startedAt = DateTime.Now;
            if (!ConPty.IsSupported)
            {
                PutPlainText("\r\n当前系统不支持 ConPTY（需要 Windows 10 1809 / Windows 11 / Server 2019+）。\r\n" +
                             "SSH 文件管理仍可正常使用；RDP 不受影响。\r\n");
                Invalidate();
                return;
            }
            string exe = SshBackend.FindSsh();
            if (exe == null)
            {
                PutPlainText("\r\n" + SshBackend.MissingMessage + "\r\n");
                Invalidate();
                return;
            }

            StringBuilder a = new StringBuilder();
            // -tt forces a remote pty even though our local side is a ConPTY.
            a.Append("-tt -o StrictHostKeyChecking=accept-new -o ConnectTimeout=12 ");
            a.Append("-o ServerAliveInterval=30 -o ServerAliveCountMax=3 ");
            a.Append("-o PreferredAuthentications=password,keyboard-interactive,publickey ");
            if (c.Port > 0) a.Append("-p ").Append(c.Port).Append(' ');
            if (!string.IsNullOrEmpty(c.KeyFile))
                a.Append("-i \"").Append(c.KeyFile.Replace('\\', '/')).Append("\" ");
            a.Append("\"").Append(c.SshTarget).Append("\"");

            try
            {
                _pty = new ConPty();
                _pty.Data += OnPtyData;
                _pty.Exited += OnPtyExited;
                _pty.Start(exe, a.ToString(), _cols, _rows);
                _running = true;
                PutPlainText("正在连接 " + c.SshTarget + " …\r\n");
                if (StatusChanged != null) StatusChanged("正在连接 " + c.SshTarget);
                Invalidate();
            }
            catch (Exception ex)
            {
                PutPlainText("\r\n启动 SSH 终端失败：" + ex.Message + "\r\n");
                if (StatusChanged != null) StatusChanged("启动失败");
                Invalidate();
            }
        }

        public void Stop()
        {
            _running = false;
            if (_pty != null)
            {
                try { _pty.Dispose(); }
                catch { }
                _pty = null;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Stop();
                if (_boldFont != null) { _boldFont.Dispose(); _boldFont = null; }
                if (_font != null) { _font.Dispose(); _font = null; }
                if (_ctx != null) { _ctx.Dispose(); _ctx = null; }
            }
            base.Dispose(disposing);
        }

        private void OnPtyData(byte[] chunk)
        {
            lock (_pending)
            {
                _pending.Add(chunk);
                if (!_drainScheduled)
                {
                    _drainScheduled = true;
                    try { BeginInvoke(new MethodInvoker(Drain)); }
                    catch { _drainScheduled = false; }
                }
            }
        }

        /// <summary>
        /// Output can arrive before the control has a window handle - that happens
        /// when the terminal is embedded in a tab that is created off-screen. The
        /// first BeginInvoke then fails, the bytes stay in _pending and the shell
        /// looks blank (and the auto password never gets typed). Drain on handle
        /// creation so nothing is lost.
        /// </summary>
        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            bool drain = false;
            lock (_pending)
            {
                if (_pending.Count > 0 && !_drainScheduled)
                {
                    _drainScheduled = true;
                    drain = true;
                }
            }
            if (drain)
            {
                try { BeginInvoke(new MethodInvoker(Drain)); }
                catch { lock (_pending) _drainScheduled = false; }
            }
        }

        private void Drain()
        {
            List<byte[]> chunks;
            lock (_pending)
            {
                chunks = new List<byte[]>(_pending);
                _pending.Clear();
                _drainScheduled = false;
            }
            bool atBottom = _viewOffset == 0;
            StringBuilder tail = new StringBuilder();
            foreach (byte[] b in chunks)
            {
                Feed(b);
                tail.Append(Encoding.UTF8.GetString(b));
            }
            if (atBottom) _viewOffset = 0;

            // If the address book stores a password, answer the very first SSH
            // password/passphrase prompt automatically so the operator does not
            // have to retype it. Only once, and only during the first 30 seconds,
            // so a shell session that happens to print "password:" later is safe.
            // The match runs on a rolling tail, not on this chunk alone: the
            // prompt can be split across two reads ("...'s pass" + "word: "),
            // which used to leave the session sitting at the prompt forever.
            _recentText.Append(tail);
            if (_recentText.Length > 2048) _recentText.Remove(0, _recentText.Length - 2048);
            string recent = _recentText.ToString();
            int nl = recent.LastIndexOfAny(new char[] { '\r', '\n' });
            string lastLine = nl >= 0 ? recent.Substring(nl + 1) : recent;
            if (!_autoPasswordSent && _password.Length > 0 && _running &&
                DateTime.Now - _startedAt < TimeSpan.FromSeconds(30) &&
                PasswordPrompt.IsMatch(lastLine.TrimEnd()))
            {
                _autoPasswordSent = true;
                Send(_password + "\r");
                if (StatusChanged != null) StatusChanged("已自动填入台账密码");
            }
            Invalidate();
        }

        private void OnPtyExited()
        {
            try
            {
                BeginInvoke(new MethodInvoker(delegate
                {
                    _running = false;
                    int code = _pty == null ? -1 : _pty.ExitCode;
                    PutPlainText("\r\n[连接已断开，退出码 " + code + "]\r\n");
                    _viewOffset = 0;
                    Invalidate();
                    if (StatusChanged != null) StatusChanged("连接已断开");
                }));
            }
            catch { }
        }

        // ------------------------------------------------------------------
        // Byte stream -> character grid
        // ------------------------------------------------------------------

        private void Feed(byte[] data)
        {
            char[] chars = new char[data.Length + 2];
            int n = _decoder.GetChars(data, 0, data.Length, chars, 0, false);
            for (int i = 0; i < n; i++) ProcessChar(chars[i]);
        }

        private void PutPlainText(string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            char[] chars = Encoding.UTF8.GetChars(b);
            foreach (char c in chars) ProcessChar(c);
        }

        private void ProcessChar(char c)
        {
            switch (_state)
            {
                case ParseState.Ground:
                    if (c == '\x1b') { _state = ParseState.Escape; return; }
                    if (c == '\x9b') { _state = ParseState.Csi; _param.Length = 0; return; }
                    GroundControl(c);
                    return;

                case ParseState.Escape:
                    if (c == '[') { _state = ParseState.Csi; _param.Length = 0; }
                    else if (c == ']') { _state = ParseState.Osc; _osc.Length = 0; }
                    else if (c == '(' || c == ')' || c == '*' || c == '+') { _state = ParseState.Charset; }
                    else if (c == '7') { SaveCursor(); _state = ParseState.Ground; }
                    else if (c == '8') { RestoreCursor(); _state = ParseState.Ground; }
                    else if (c == 'D') { Index(); _state = ParseState.Ground; }
                    else if (c == 'E') { _curCol = 0; Index(); _state = ParseState.Ground; }
                    else if (c == 'M') { ReverseIndex(); _state = ParseState.Ground; }
                    else if (c == 'c') { FullReset(); _state = ParseState.Ground; }
                    else if (c == '\\') { /* ST ends an OSC */ _state = ParseState.Ground; }
                    else { _state = ParseState.Ground; }
                    return;

                case ParseState.Csi:
                    if (c >= 0x20 && c <= 0x3F) { _param.Append(c); return; }
                    if (c >= 0x40 && c <= 0x7E) { ExecuteCsi(c); _state = ParseState.Ground; return; }
                    // Control byte inside a CSI: abort the sequence.
                    _state = ParseState.Ground;
                    GroundControl(c);
                    return;

                case ParseState.Osc:
                    if (c == '\x07') { _state = ParseState.Ground; }
                    else if (c == '\x1b') { _state = ParseState.Escape; }
                    else _osc.Append(c);
                    return;

                case ParseState.Charset:
                    _state = ParseState.Ground;
                    return;
            }
        }

        private void GroundControl(char c)
        {
            switch (c)
            {
                case '\r': _curCol = 0; _wrapPending = false; return;
                case '\n': Index(); return;
                case '\b': if (_curCol > 0) _curCol--; return;
                case '\t':
                    {
                        int next = ((_curCol / 8) + 1) * 8;
                        _curCol = Math.Min(_cols - 1, next);
                        return;
                    }
                case '\a': return;
                case '\x7f': return;
                default:
                    if (c < 0x20) return;
                    PutGlyph(c);
                    return;
            }
        }

        private void PutGlyph(char c)
        {
            int w = IsWide(c) ? 2 : 1;
            if (_wrapPending) { NewLine(); _wrapPending = false; }
            if (_curCol + w > _cols)
            {
                if (_autoWrap) { NewLine(); }
                else _curCol = Math.Max(0, _cols - w);
            }
            if (_curRow < 0) _curRow = 0;
            if (_curRow >= _rows) _curRow = _rows - 1;

            Cell cell = MakeCell(c);
            cell.Wide = w == 2;
            _screen[_curRow][_curCol] = cell;
            if (w == 2 && _curCol + 1 < _cols)
            {
                Cell spacer = MakeCell(' ');
                spacer.Spacer = true;
                _screen[_curRow][_curCol + 1] = spacer;
            }
            _curCol += w;
            if (_curCol >= _cols)
            {
                if (_autoWrap) { _curCol = _cols - w; _wrapPending = true; }
                else _curCol = _cols - 1;
            }
        }

        private Cell MakeCell(char c)
        {
            Cell cell = new Cell();
            // Resolve "hidden" at write time: the cell must remember it, because
            // the global SGR flag may have changed by the time the row is painted.
            cell.Ch = _hidden ? ' ' : c;
            cell.Fg = _fg;
            cell.Bg = _bg;
            cell.Bold = _bold;
            cell.Dim = _dim;
            cell.Inverse = _inverse;
            cell.Underline = _underline;
            return cell;
        }

        private void Index()
        {
            if (_curRow == _scrollBottom) ScrollUp(1);
            else if (_curRow < _rows - 1) _curRow++;
            _wrapPending = false;
        }

        private void ReverseIndex()
        {
            if (_curRow == _scrollTop) ScrollDown(1);
            else if (_curRow > 0) _curRow--;
        }

        private void NewLine()
        {
            _curCol = 0;
            Index();
        }

        private void ScrollUp(int n)
        {
            for (int k = 0; k < n; k++)
            {
                if (!_altActive && _scrollTop == 0)
                    AddHistory(_screen[0]);
                for (int r = _scrollTop; r < _scrollBottom; r++)
                    _screen[r] = _screen[r + 1];
                _screen[_scrollBottom] = BlankLine();
            }
        }

        private void ScrollDown(int n)
        {
            for (int k = 0; k < n; k++)
            {
                for (int r = _scrollBottom; r > _scrollTop; r--)
                    _screen[r] = _screen[r - 1];
                _screen[_scrollTop] = BlankLine();
            }
        }

        private void AddHistory(Cell[] line)
        {
            _history.Add((Cell[])line.Clone());
            if (_history.Count > 2000) _history.RemoveAt(0);
        }

        // ---- CSI ---------------------------------------------------------

        private void ExecuteCsi(char final)
        {
            string raw = _param.ToString();
            bool priv = raw.Length > 0 && raw[0] == '?';
            string body = priv ? raw.Substring(1) : raw;
            body = body.TrimStart('>', '<', '=', '!');
            int[] p;
            if (body.Length == 0) p = new int[] { 0 };
            else
            {
                string[] parts = body.Split(';');
                p = new int[parts.Length];
                for (int i = 0; i < parts.Length; i++)
                {
                    int v;
                    p[i] = int.TryParse(parts[i], out v) ? v : 0;
                }
            }
            int n0 = P(p, 0, 1), n1 = P(p, 1, 1);

            switch (final)
            {
                case 'A': _curRow = Math.Max(_scrollTop, _curRow - Math.Max(1, n0)); break;
                case 'B': _curRow = Math.Min(_scrollBottom, _curRow + Math.Max(1, n0)); break;
                case 'C': _curCol = Math.Min(_cols - 1, _curCol + Math.Max(1, n0)); break;
                case 'D': _curCol = Math.Max(0, _curCol - Math.Max(1, n0)); break;
                case 'E': _curRow = Math.Min(_scrollBottom, _curRow + Math.Max(1, n0)); _curCol = 0; break;
                case 'F': _curRow = Math.Max(_scrollTop, _curRow - Math.Max(1, n0)); _curCol = 0; break;
                case 'G': _curCol = Clamp(n0 - 1, 0, _cols - 1); break;
                case 'd': _curRow = Clamp(n0 - 1, 0, _rows - 1); break;
                case 'H':
                case 'f':
                    _curRow = Clamp(n0 - 1, 0, _rows - 1);
                    _curCol = Clamp(n1 - 1, 0, _cols - 1);
                    _wrapPending = false;
                    break;
                case 'J': EraseDisplay(p.Length > 0 ? p[0] : 0); break;
                case 'K': EraseLine(p.Length > 0 ? p[0] : 0); break;
                case 'L': InsertLines(Math.Max(1, n0)); break;
                case 'M': DeleteLines(Math.Max(1, n0)); break;
                case '@': InsertChars(Math.Max(1, n0)); break;
                case 'P': DeleteChars(Math.Max(1, n0)); break;
                case 'X': EraseChars(Math.Max(1, n0)); break;
                case 'S': ScrollUp(Math.Max(1, n0)); break;
                case 'T': ScrollDown(Math.Max(1, n0)); break;
                case 'm': Sgr(p); break;
                case 's': SaveCursor(); break;
                case 'u': RestoreCursor(); break;
                case 'r':
                    {
                        int top = P(p, 0, 1) - 1;
                        int bottom = P(p, 1, _rows) - 1;
                        if (top < 0) top = 0;
                        if (bottom >= _rows) bottom = _rows - 1;
                        if (top < bottom) { _scrollTop = top; _scrollBottom = bottom; }
                        _curRow = _scrollTop; _curCol = 0;
                        break;
                    }
                case 'h':
                case 'l':
                    SetMode(priv, p, final == 'h');
                    break;
                case 'n':
                    if (P(p, 0, 0) == 6 && _running && _pty != null)
                        _pty.Write("\x1b[" + (_curRow + 1) + ";" + (_curCol + 1) + "R");
                    break;
                default: break;   // DA, tab stops, etc. are irrelevant for ssh
            }
        }

        private void SetMode(bool priv, int[] p, bool on)
        {
            if (!priv) return;
            for (int i = 0; i < p.Length; i++)
            {
                switch (p[i])
                {
                    case 1: _appCursorKeys = on; break;
                    case 7: _autoWrap = on; break;
                    case 25: _cursorVisible = on; break;
                    case 47:
                    case 1047:
                    case 1049:
                        if (on && !_altActive) EnterAltScreen();
                        else if (!on && _altActive) LeaveAltScreen();
                        break;
                    default: break;   // bracketed paste, mouse reporting: ignored
                }
            }
        }

        private void EnterAltScreen()
        {
            _altActive = true;
            _mainScreen = _screen;
            _mainRow = _curRow; _mainCol = _curCol;
            _screen = NewScreen(_rows, _cols);
            _curRow = 0; _curCol = 0;
            _scrollTop = 0; _scrollBottom = _rows - 1;
            Invalidate();
        }

        private void LeaveAltScreen()
        {
            _altActive = false;
            if (_mainScreen != null) _screen = _mainScreen;
            _mainScreen = null;
            _curRow = _mainRow; _curCol = _mainCol;
            _scrollTop = 0; _scrollBottom = _rows - 1;
            Invalidate();
        }

        private void Sgr(int[] p)
        {
            if (p.Length == 0) { ResetAttr(); return; }
            for (int i = 0; i < p.Length; i++)
            {
                int v = p[i];
                if (v == 0) { ResetAttr(); continue; }
                if (v == 1) { _bold = true; continue; }
                if (v == 2) { _dim = true; continue; }
                if (v == 4) { _underline = true; continue; }
                if (v == 7) { _inverse = true; continue; }
                if (v == 8) { _hidden = true; continue; }
                if (v == 22) { _bold = false; _dim = false; continue; }
                if (v == 24) { _underline = false; continue; }
                if (v == 27) { _inverse = false; continue; }
                if (v == 28) { _hidden = false; continue; }
                if (v == 39) { _fg = Color.Empty; continue; }
                if (v == 49) { _bg = Color.Empty; continue; }
                if (v >= 30 && v <= 37) { _fg = Ansi[v - 30]; continue; }
                if (v >= 40 && v <= 47) { _bg = Ansi[v - 40]; continue; }
                if (v >= 90 && v <= 97) { _fg = Ansi[v - 90 + 8]; continue; }
                if (v >= 100 && v <= 107) { _bg = Ansi[v - 100 + 8]; continue; }
                if (v == 38 || v == 48)
                {
                    bool fore = v == 38;
                    if (i + 1 >= p.Length) continue;
                    int mode = p[i + 1];
                    if (mode == 5 && i + 2 < p.Length)
                    {
                        Color col = Xterm256(p[i + 2]);
                        if (fore) _fg = col; else _bg = col;
                        i += 2;
                    }
                    else if (mode == 2 && i + 4 < p.Length)
                    {
                        Color col = Color.FromArgb(
                            Clamp(p[i + 2], 0, 255), Clamp(p[i + 3], 0, 255), Clamp(p[i + 4], 0, 255));
                        if (fore) _fg = col; else _bg = col;
                        i += 4;
                    }
                }
            }
        }

        private static Color Xterm256(int n)
        {
            if (n < 0) n = 0;
            if (n >= 256) n = 255;
            if (n < 16) return Ansi[n];
            if (n < 232)
            {
                int i = n - 16;
                int[] cube = { 0, 95, 135, 175, 215, 255 };
                return Color.FromArgb(cube[i / 36], cube[(i % 36) / 6], cube[i % 6]);
            }
            int v = 8 + (n - 232) * 10;
            return Color.FromArgb(v, v, v);
        }

        private void ResetAttr()
        {
            _fg = Color.Empty; _bg = Color.Empty;
            _bold = _dim = _inverse = _underline = _hidden = false;
        }

        private void SaveCursor()
        {
            _savedRow = _curRow; _savedCol = _curCol;
            _savedFg = _fg; _savedBg = _bg;
            _savedBold = _bold; _savedDim = _dim;
            _savedInverse = _inverse; _savedUnderline = _underline;
        }

        private void RestoreCursor()
        {
            _curRow = Clamp(_savedRow, 0, _rows - 1);
            _curCol = Clamp(_savedCol, 0, _cols - 1);
            _fg = _savedFg; _bg = _savedBg;
            _bold = _savedBold; _dim = _savedDim;
            _inverse = _savedInverse; _underline = _savedUnderline;
        }

        private void FullReset()
        {
            ResetAttr();
            _scrollTop = 0; _scrollBottom = _rows - 1;
            _curRow = 0; _curCol = 0;
            _appCursorKeys = false; _autoWrap = true; _cursorVisible = true;
            _wrapPending = false;
            EraseDisplay(2);
        }

        private void EraseDisplay(int mode)
        {
            if (mode == 0)
            {
                EraseLine(0);
                for (int r = _curRow + 1; r <= _scrollBottom; r++) _screen[r] = BlankLine();
            }
            else if (mode == 1)
            {
                for (int r = _scrollTop; r < _curRow; r++) _screen[r] = BlankLine();
                EraseLine(1);
            }
            else if (mode == 2)
            {
                for (int r = 0; r < _rows; r++) _screen[r] = BlankLine();
            }
        }

        private void EraseLine(int mode)
        {
            Cell blank = MakeCell(' ');
            Cell[] line = _screen[_curRow];
            if (mode == 0) { for (int c = _curCol; c < _cols; c++) line[c] = blank; }
            else if (mode == 1) { for (int c = 0; c <= _curCol && c < _cols; c++) line[c] = blank; }
            else { for (int c = 0; c < _cols; c++) line[c] = blank; }
            // A wide glyph may have been split at the erase boundary.
            for (int c = 0; c < _cols; c++)
                if (line[c].Spacer && (c == 0 || !line[c - 1].Wide)) line[c].Spacer = false;
        }

        private void EraseChars(int n)
        {
            Cell blank = MakeCell(' ');
            for (int c = _curCol; c < _cols && n > 0; c++, n--) _screen[_curRow][c] = blank;
        }

        private void InsertChars(int n)
        {
            Cell[] line = _screen[_curRow];
            for (int k = 0; k < n; k++)
            {
                for (int c = _cols - 1; c > _curCol; c--) line[c] = line[c - 1];
                line[_curCol] = MakeCell(' ');
            }
        }

        private void DeleteChars(int n)
        {
            Cell[] line = _screen[_curRow];
            for (int k = 0; k < n; k++)
            {
                for (int c = _curCol; c < _cols - 1; c++) line[c] = line[c + 1];
                line[_cols - 1] = MakeCell(' ');
            }
        }

        private void InsertLines(int n)
        {
            if (_curRow < _scrollTop || _curRow > _scrollBottom) return;
            for (int k = 0; k < n; k++)
            {
                for (int r = _scrollBottom; r > _curRow; r--) _screen[r] = _screen[r - 1];
                _screen[_curRow] = BlankLine();
            }
        }

        private void DeleteLines(int n)
        {
            if (_curRow < _scrollTop || _curRow > _scrollBottom) return;
            for (int k = 0; k < n; k++)
            {
                for (int r = _curRow; r < _scrollBottom; r++) _screen[r] = _screen[r + 1];
                _screen[_scrollBottom] = BlankLine();
            }
        }

        // ------------------------------------------------------------------
        // Grid helpers
        // ------------------------------------------------------------------

        private static Cell[][] NewScreen(int rows, int cols)
        {
            Cell[][] s = new Cell[rows][];
            for (int r = 0; r < rows; r++) s[r] = BlankLine(cols);
            return s;
        }

        private Cell[] BlankLine() { return BlankLine(_cols); }

        private static Cell[] BlankLine(int cols)
        {
            Cell[] line = new Cell[cols];
            for (int c = 0; c < cols; c++) { line[c].Ch = ' '; }
            return line;
        }

        private static int P(int[] p, int i, int def)
        {
            if (i >= p.Length || p[i] == 0) return def;
            return p[i];
        }

        private static int Clamp(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        private static bool IsWide(char c)
        {
            int n = c;
            return (n >= 0x1100 && n <= 0x115F) ||
                   (n >= 0x2E80 && n <= 0xA4CF) ||
                   (n >= 0xAC00 && n <= 0xD7A3) ||
                   (n >= 0xF900 && n <= 0xFAFF) ||
                   (n >= 0xFE10 && n <= 0xFE6F) ||
                   (n >= 0xFF00 && n <= 0xFF60) ||
                   (n >= 0xFFE0 && n <= 0xFFE6);
        }

        /// <summary>Combined history + screen line at a logical index.</summary>
        private Cell[] LineAt(int index)
        {
            if (index < _history.Count) return _history[index];
            int r = index - _history.Count;
            return (r >= 0 && r < _rows) ? _screen[r] : BlankLine();
        }

        private int BufferCount { get { return _history.Count + _rows; } }

        // ------------------------------------------------------------------
        // Sizing
        // ------------------------------------------------------------------

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            RecalcSize(true);
        }

        public void SetFontSize(float pt)
        {
            if (pt < 7F) pt = 7F;
            if (pt > 22F) pt = 22F;
            Font old = _font;
            _font = new Font("Consolas", pt, FontStyle.Regular, GraphicsUnit.Point);
            if (old != null) old.Dispose();
            RecalcSize(true);
            Invalidate();
        }

        private void RecalcSize(bool notifyPty)
        {
            using (Graphics g = CreateGraphics())
            {
                Size one = TextRenderer.MeasureText(g, "M", _font,
                    new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
                _charW = Math.Max(6, one.Width);
                _lineH = Math.Max(12, _font.Height + 2);
            }
            int cols = Math.Max(20, Math.Max(1, (Width - 8) / _charW));
            int rows = Math.Max(5, Math.Max(1, (Height - 8) / _lineH));
            if (cols == _cols && rows == _rows) return;

            Cell[][] next = NewScreen(rows, cols);
            int copyRows = Math.Min(rows, _rows);
            int copyCols = Math.Min(cols, _cols);
            for (int r = 0; r < copyRows; r++)
                for (int c = 0; c < copyCols; c++)
                    next[r][c] = _screen[r][c];
            _screen = next;
            _cols = cols; _rows = rows;
            _scrollTop = 0; _scrollBottom = rows - 1;
            _curRow = Clamp(_curRow, 0, rows - 1);
            _curCol = Clamp(_curCol, 0, cols - 1);
            _viewOffset = 0;
            if (notifyPty && _running && _pty != null) _pty.Resize(cols, rows);
        }

        // ------------------------------------------------------------------
        // Painting
        // ------------------------------------------------------------------

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(TermBack);
            if (_font == null) return;

            int first = Math.Max(0, _history.Count - _viewOffset);
            for (int r = 0; r < _rows; r++)
            {
                int index = first + r;
                if (index >= BufferCount) break;
                PaintLine(g, LineAt(index), r, index);
            }

            if (_cursorVisible && _viewOffset == 0 && Focused && _running && !_hasSelection)
            {
                int x = 4 + _curCol * _charW;
                int y = 4 + _curRow * _lineH;
                using (SolidBrush b = new SolidBrush(Color.FromArgb(150, Ui.Accent)))
                    g.FillRectangle(b, x, y, _charW, _lineH);
            }
        }

        private void PaintLine(Graphics g, Cell[] line, int row, int bufferIndex)
        {
            int y = 4 + row * _lineH;
            int c = 0;
            while (c < _cols)
            {
                Cell cell = line[c];
                if (cell.Spacer) { c++; continue; }

                Color fg = EffectiveFg(cell);
                Color bg = EffectiveBg(cell);
                bool inverse = cell.Inverse;
                bool underline = cell.Underline;
                bool bold = cell.Bold;
                Font font = bold ? BoldFont : _font;
                StringBuilder run = new StringBuilder();
                int start = c;
                int width = 0;

                while (c < _cols)
                {
                    Cell x = line[c];
                    if (x.Spacer) break;
                    if (run.Length > 0 &&
                        (x.Wide || x.Inverse != inverse || x.Underline != underline ||
                         x.Bold != bold || EffectiveFg(x) != fg || EffectiveBg(x) != bg))
                        break;
                    run.Append(x.Ch == '\0' ? ' ' : x.Ch);
                    width += x.Wide ? _charW * 2 : _charW;
                    c++;
                    if (x.Wide)
                    {
                        if (c < _cols && line[c].Spacer) c++;
                        break;
                    }
                }

                int x0 = 4 + start * _charW;
                if (bg != TermBack)
                {
                    using (SolidBrush brush = new SolidBrush(bg))
                        g.FillRectangle(brush, x0, y, width, _lineH);
                }
                if (_hasSelection && InSelection(bufferIndex, start, c))
                {
                    using (SolidBrush brush = new SolidBrush(Color.FromArgb(70, Ui.Accent)))
                        g.FillRectangle(brush, x0, y, width, _lineH);
                }

                string text = run.ToString();
                if (text.Length > 0)
                {
                    Color drawFg = fg;
                    TextRenderer.DrawText(g, text, font,
                        new Rectangle(x0, y, width + 2, _lineH), drawFg,
                        TextFormatFlags.Left | TextFormatFlags.Top |
                        TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix |
                        TextFormatFlags.SingleLine);
                    if (underline)
                    {
                        using (Pen pen = new Pen(drawFg))
                            g.DrawLine(pen, x0, y + _lineH - 2, x0 + width, y + _lineH - 2);
                    }
                }
            }
        }

        private Font _boldFont;
        private Font BoldFont
        {
            get
            {
                if (_boldFont == null || _boldFont.Size != _font.Size)
                {
                    if (_boldFont != null) _boldFont.Dispose();
                    _boldFont = new Font(_font, FontStyle.Bold);
                }
                return _boldFont;
            }
        }

        private static Color EffectiveFg(Cell cell)
        {
            Color fg = cell.Fg.IsEmpty ? TermFore : cell.Fg;
            Color bg = cell.Bg.IsEmpty ? TermBack : cell.Bg;
            if (cell.Inverse) return bg;
            if (cell.Dim) fg = Color.FromArgb(
                Math.Max(0, fg.R * 2 / 3), Math.Max(0, fg.G * 2 / 3), Math.Max(0, fg.B * 2 / 3));
            return fg;
        }

        private static Color EffectiveBg(Cell cell)
        {
            Color fg = cell.Fg.IsEmpty ? TermFore : cell.Fg;
            Color bg = cell.Bg.IsEmpty ? TermBack : cell.Bg;
            if (cell.Inverse) return fg;
            return bg;
        }

        // ------------------------------------------------------------------
        // Keyboard / mouse
        // ------------------------------------------------------------------

        protected override bool IsInputKey(Keys keyData)
        {
            // Let the control receive Tab, arrows and Esc instead of them being
            // consumed as navigation keys by the Form.
            switch (keyData & Keys.KeyCode)
            {
                case Keys.Tab:
                case Keys.Up:
                case Keys.Down:
                case Keys.Left:
                case Keys.Right:
                case Keys.Escape:
                    return true;
            }
            return base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            bool ctrl = (e.Modifiers & Keys.Control) != 0;
            bool shift = (e.Modifiers & Keys.Shift) != 0;
            bool alt = (e.Modifiers & Keys.Alt) != 0;

            if (ctrl && shift && !alt)
            {
                if (e.KeyCode == Keys.C) { CopySelection(); e.SuppressKeyPress = true; return; }
                if (e.KeyCode == Keys.V) { Paste(); e.SuppressKeyPress = true; return; }
            }
            if (ctrl && !shift && !alt)
            {
                if (e.KeyCode >= Keys.A && e.KeyCode <= Keys.Z)
                {
                    int code = (int)e.KeyCode - (int)Keys.A + 1;
                    Send(((char)code).ToString());
                }
                else if (e.KeyCode == Keys.Space) Send("\x00");
                else if (e.KeyCode == Keys.Oem4) Send("\x1b");   // Ctrl+[
                else if (e.KeyCode == Keys.Oem6) Send("\x1c");   // Ctrl+\
                else if (e.KeyCode == Keys.Oem1) Send("\x1d");   // Ctrl+]
                e.SuppressKeyPress = true;
                return;
            }
            if (alt && !ctrl)
            {
                if (e.KeyCode == Keys.Back) { Send("\x1b\x7f"); e.SuppressKeyPress = true; return; }
                if (e.KeyCode >= Keys.A && e.KeyCode <= Keys.Z)
                {
                    Send("\x1b" + (char)('a' + (int)e.KeyCode - (int)Keys.A));
                    e.SuppressKeyPress = true;
                    return;
                }
            }

            string seq = null;
            switch (e.KeyCode)
            {
                case Keys.Enter: seq = "\r"; break;
                case Keys.Back: seq = "\x7f"; break;
                case Keys.Tab: seq = shift ? "\x1b[Z" : "\t"; break;
                case Keys.Escape: seq = "\x1b"; break;
                case Keys.Up: seq = _appCursorKeys ? "\x1bOA" : "\x1b[A"; break;
                case Keys.Down: seq = _appCursorKeys ? "\x1bOB" : "\x1b[B"; break;
                case Keys.Right: seq = _appCursorKeys ? "\x1bOC" : "\x1b[C"; break;
                case Keys.Left: seq = _appCursorKeys ? "\x1bOD" : "\x1b[D"; break;
                case Keys.Home: seq = _appCursorKeys ? "\x1bOH" : "\x1b[H"; break;
                case Keys.End: seq = _appCursorKeys ? "\x1bOF" : "\x1b[F"; break;
                case Keys.PageUp: seq = "\x1b[5~"; break;
                case Keys.PageDown: seq = "\x1b[6~"; break;
                case Keys.Insert: seq = "\x1b[2~"; break;
                case Keys.Delete: seq = "\x1b[3~"; break;
                case Keys.F1: seq = "\x1bOP"; break;
                case Keys.F2: seq = "\x1bOQ"; break;
                case Keys.F3: seq = "\x1bOR"; break;
                case Keys.F4: seq = "\x1bOS"; break;
                case Keys.F5: seq = "\x1b[15~"; break;
                case Keys.F6: seq = "\x1b[17~"; break;
                case Keys.F7: seq = "\x1b[18~"; break;
                case Keys.F8: seq = "\x1b[19~"; break;
                case Keys.F9: seq = "\x1b[20~"; break;
                case Keys.F10: seq = "\x1b[21~"; break;
                case Keys.F11: seq = "\x1b[23~"; break;
                case Keys.F12: seq = "\x1b[24~"; break;
                default: break;
            }
            if (seq != null)
            {
                Send(seq);
                e.SuppressKeyPress = true;
                return;
            }
            base.OnKeyDown(e);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            if (!e.Handled) Send(e.KeyChar.ToString());
            e.Handled = true;
            base.OnKeyPress(e);
        }

        protected override void WndProc(ref Message m)
        {
            // IME composition for Chinese input does not always raise KeyPress.
            if (m.Msg == 0x0286)   // WM_IME_CHAR
            {
                int v = (int)(m.WParam.ToInt64() & 0xFFFF);
                if (v > 0) Send(((char)v).ToString());
                return;
            }
            base.WndProc(ref m);
        }

        private void Send(string text)
        {
            if (!_running || _pty == null) return;
            _pty.Write(Encoding.UTF8.GetBytes(text));
            _viewOffset = 0;
        }

        /// <summary>Send one command line (also used by the preview harness).</summary>
        public void SendCommand(string command)
        {
            if (string.IsNullOrEmpty(command)) return;
            Send(command + "\r");
            Invalidate();
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button == MouseButtons.Left)
            {
                _selecting = true;
                _hasSelection = false;
                int index; int col;
                HitTest(e.X, e.Y, out index, out col);
                _selStart = _selEnd = index * 10000 + col;
                Invalidate();
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_selecting) return;
            int index; int col;
            HitTest(e.X, e.Y, out index, out col);
            _selEnd = index * 10000 + col;
            _hasSelection = _selStart != _selEnd;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!_selecting) return;
            _selecting = false;
            if (_hasSelection) CopySelection();   // select-to-copy, like a real terminal
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            bool ctrl = (Control.ModifierKeys & Keys.Control) != 0;
            if (ctrl)
            {
                SetFontSize(_font.Size + (e.Delta > 0 ? 1F : -1F));
                return;
            }
            int lines = Math.Max(1, Math.Abs(e.Delta) / 120) * 3;
            if (e.Delta > 0) _viewOffset = Math.Min(_history.Count, _viewOffset + lines);
            else _viewOffset = Math.Max(0, _viewOffset - lines);
            Invalidate();
        }

        private void HitTest(int x, int y, out int index, out int col)
        {
            col = Clamp((x - 4) / _charW, 0, _cols - 1);
            int row = Clamp((y - 4) / _lineH, 0, _rows - 1);
            index = Math.Min(BufferCount - 1, Math.Max(0, _history.Count - _viewOffset + row));
        }

        private bool InSelection(int bufferIndex, int colStart, int colEnd)
        {
            if (!_hasSelection) return false;
            int a = Math.Min(_selStart, _selEnd), b = Math.Max(_selStart, _selEnd);
            int aRow = a / 10000, aCol = a % 10000;
            int bRow = b / 10000, bCol = b % 10000;
            if (bufferIndex < aRow || bufferIndex > bRow) return false;
            if (bufferIndex == aRow && colEnd <= aCol) return false;
            if (bufferIndex == bRow && colStart >= bCol) return false;
            return true;
        }

        public void CopySelection()
        {
            if (!_hasSelection) return;
            int a = Math.Min(_selStart, _selEnd), b = Math.Max(_selStart, _selEnd);
            int aRow = a / 10000, aCol = a % 10000;
            int bRow = b / 10000, bCol = b % 10000;
            StringBuilder sb = new StringBuilder();
            for (int r = aRow; r <= bRow; r++)
            {
                Cell[] line = LineAt(r);
                int from = (r == aRow) ? aCol : 0;
                int to = (r == bRow) ? bCol : _cols;
                StringBuilder one = new StringBuilder();
                for (int c = from; c < to && c < _cols; c++)
                {
                    Cell cell = line[c];
                    if (cell.Spacer) continue;
                    one.Append(cell.Ch == '\0' ? ' ' : cell.Ch);
                }
                sb.Append(one.ToString().TrimEnd());
                if (r < bRow) sb.Append("\r\n");
            }
            try { Clipboard.SetText(sb.ToString()); }
            catch { }
        }

        public void Paste()
        {
            string text = null;
            try { if (Clipboard.ContainsText()) text = Clipboard.GetText(); }
            catch { }
            if (string.IsNullOrEmpty(text)) return;
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
            // Bracketed paste: shells that enable ?2004h will otherwise treat
            // every newline as a separate command. Harmless when it is disabled.
            Send("\x1b[200~" + text.Replace("\n", "\r") + "\x1b[201~");
        }

        public void ClearScreen()
        {
            for (int r = 0; r < _rows; r++) _screen[r] = BlankLine();
            _curRow = 0; _curCol = 0;
            Invalidate();
        }

        /// <summary>
        /// Preview / screenshot only: paint a canned transcript into the character
        /// grid without spawning a shell. Goes through the same control-character
        /// parser as live output, so wrapping and colours behave identically.
        /// </summary>
        public void ShowStaticText(string text)
        {
            ClearScreen();
            if (!string.IsNullOrEmpty(text)) PutPlainText(text);
            _viewOffset = 0;
            Invalidate();
        }

        private void BuildContextMenu()
        {
            _ctx = new ContextMenuStrip();
            _ctx.Font = Ui.NewF(9F);
            _ctx.ShowImageMargin = false;
            _ctx.Items.Add("复制  (Ctrl+Shift+C)", null, delegate { CopySelection(); });
            _ctx.Items.Add("粘贴  (Ctrl+Shift+V)", null, delegate { Paste(); Focus(); });
            _ctx.Items.Add(new ToolStripSeparator());
            _ctx.Items.Add("放大字体", null, delegate { SetFontSize(_font.Size + 1F); Focus(); });
            _ctx.Items.Add("缩小字体", null, delegate { SetFontSize(_font.Size - 1F); Focus(); });
            _ctx.Items.Add("清屏", null, delegate { ClearScreen(); Focus(); });
            ContextMenuStrip = _ctx;
        }
    }
}
