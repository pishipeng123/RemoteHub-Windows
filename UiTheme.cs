using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Windows.Forms;

namespace RemoteHub
{
    /// <summary>
    /// A named colour scheme. Every scheme is described by three seed colours plus one
    /// switch; Ui derives the full semantic palette from them, so a user-defined scheme
    /// stays legible in both light and dark mode without hand-tuning every control.
    /// </summary>
    internal sealed class UiPalette
    {
        public string Id;
        public string Name;
        public string Note;
        public Color Accent;
        public Color Nav;
        public Color Base;
        public bool DarkNav;

        public UiPalette(string id, string name, string note,
                         Color accent, Color nav, Color baseColor, bool darkNav)
        {
            Id = id; Name = name; Note = note;
            Accent = accent; Nav = nav; Base = baseColor; DarkNav = darkNav;
        }
    }

    internal enum UiIcon
    {
        None, Plus, Edit, Trash, Play, Stop, Refresh, Expand, Import, Export,
        Close, Search, Folder, Monitor, Moon, Sun, Check, Info, Server, Bolt,
        Copy, Help, Gear, Logo, Link, Chevron, Shield, Grid, Key, Power, More, Palette, Terminal,
        Wifi, History, ChevDown, ChevRight, Upload, Download, Square, Server2, ArrowUp
    }

    internal enum RhButtonKind { Primary, Ghost, Danger, Subtle, Chip, Outline, Tool, ToolPrimary, Icon }

    /// <summary>
    /// Central visual language for RemoteHub. Pure GDI+ so the project still builds with the
    /// .NET Framework compiler shipped with Windows (no external UI libraries, no resources).
    /// Two palettes (light / dark) are switchable at runtime and persisted next to the address book.
    /// </summary>
    internal static class Ui
    {
        /// <summary>
        /// Corner radius used by every painted surface. Kept deliberately small: a classic
        /// Windows tool uses near-square corners. The soft pills of web UIs are the single
        /// strongest "this was generated" signal, so they are gone.
        /// </summary>
        public const int Radius = 6;

        /// <summary>Window silhouette radius; the design frame is 9px.</summary>
        public const int WindowRadius = 9;

        private static bool _dark;
        private static bool _fit = true;
        // 1.3.0 goes back to the 1.1.3 look. The parameterised engine below is kept as
        // internal plumbing (the diagnostics report reads PaletteName), but every surface
        // entry point was removed, so the app always renders the classic indigo/white skin.
        private static string _paletteId = "blue";
        private static Color _accent = Color.FromArgb(75, 92, 245);
        private static Color _nav = Color.FromArgb(247, 248, 251);
        private static Color _baseColor = Color.FromArgb(255, 255, 255);
        private static bool _darkNav = false;
        private static readonly Dictionary<string, Font> FontCache = new Dictionary<string, Font>();

        /// <summary>Built-in schemes. "blue" is the old indigo/white look, kept for comparison.</summary>
        public static readonly UiPalette[] Presets = new UiPalette[]
        {
            new UiPalette("graphite", "石墨青绿", "深墨绿导航 · 青绿强调 · 冷灰白主区",
                Color.FromArgb(14, 159, 120), Color.FromArgb(20, 36, 31), Color.FromArgb(244, 246, 245), true),
            new UiPalette("sand", "暖砂铜橙", "深棕导航 · 陶土橙强调 · 暖米白主区",
                Color.FromArgb(180, 104, 47), Color.FromArgb(43, 32, 25), Color.FromArgb(248, 244, 237), true),
            new UiPalette("mono", "纯黑白灰", "完全去彩，仅在线状态保留绿色",
                Color.FromArgb(59, 65, 72), Color.FromArgb(28, 31, 35), Color.FromArgb(243, 244, 246), true),
            new UiPalette("blue", "经典蓝白", "旧版靛蓝配色，留作对照",
                Color.FromArgb(75, 92, 245), Color.FromArgb(247, 248, 251), Color.FromArgb(255, 255, 255), false),
        };

        public static bool Dark { get { return _dark; } }
        public static string ThemeName { get { return _dark ? "深色" : "浅色"; } }
        public static event EventHandler ThemeChanged;

        // ---- palette (recomputed whenever the theme changes) ----
        public static Color Accent;
        public static Color AccentHover;
        public static Color AccentSoft;
        public static Color Sidebar;
        public static Color SidebarAlt;
        public static Color SidebarText;
        public static Color SidebarMuted;
        public static Color SidebarHover;
        public static Color SidebarSelected;
        public static Color SidebarOffline;   // offline dot drawn inside the navigation column
        public static Color SidebarField;     // search box inside a dark navigation column
        public static Color SidebarBorder;
        public static Color SidebarActiveText; // selected row label, lifted for dark navigation
        public static Color TopBar;
        public static Color Surface;
        public static Color Card;
        public static Color CardAlt;
        public static Color Border;
        public static Color BorderSoft;
        public static Color Text;
        public static Color TextMuted;
        public static Color StatusBar;
        public static Color Field;
        public static Color Success;
        public static Color Warning;
        public static Color Danger;
        public static Color TabActive;
        public static Color TabInactive;
        public static Color Shadow;
        // ---- 1.11 视觉体系新增：协议色 + 单行顶栏 ----
        /// <summary>RDP 会话的识别色（靛蓝）。标签点、台账徽标、状态栏共用。</summary>
        public static Color Rdp;
        public static Color RdpSoft;
        /// <summary>SSH 会话的识别色（青绿）。</summary>
        public static Color Ssh;
        public static Color SshSoft;
        /// <summary>顶栏底色。与 Surface 有意区分，让 chrome 与会话区分层。</summary>
        public static Color Header;
        /// <summary>会话画布顶部悬浮工具条的底色。</summary>
        public static Color Glass;

        // ---- 设计稿令牌（与 .frame.light / .frame.dark 一一对应） ----
        /// <summary>窗口画布（会话区背景）。</summary>
        public static Color Bg;
        /// <summary>卡片 / 顶栏 / 标签条底色。</summary>
        public static Color Panel;
        /// <summary>次级底色：台账、输入框、选中标签、状态区。</summary>
        public static Color Panel2;
        /// <summary>悬停底色。</summary>
        public static Color Hover;
        /// <summary>1px 分隔线。</summary>
        public static Color Line;
        /// <summary>强调的分隔线 / 滚动条 / 虚线框。</summary>
        public static Color LineStrong;
        /// <summary>正文第二级（次要标签、图标）。</summary>
        public static Color Text2;
        /// <summary>正文第三级（提示、计数、路径）。</summary>
        public static Color Text3;
        /// <summary>强调色上的文字色（浅底徽标）。</summary>
        public static Color AccentInk;
        public static Color Ok;
        public static Color Warn;

        static Ui()
        {
            Dictionary<string, string> ini = ReadIni();
            _dark = ReadBool(ini, "dark", false);
            _fit = ReadBool(ini, "fit", true);
            string pid = ReadText(ini, "palette", "blue");
            UiPalette p = FindPreset(pid);
            _paletteId = (p == null && pid != "custom") ? "blue" : pid;
            _accent = ReadColor(ini, "accent", p == null ? Color.FromArgb(75, 92, 245) : p.Accent);
            _nav = ReadColor(ini, "nav", p == null ? Color.FromArgb(247, 248, 251) : p.Nav);
            _baseColor = ReadColor(ini, "base", p == null ? Color.White : p.Base);
            _darkNav = ReadBool(ini, "darknav", p != null && p.DarkNav);
            if (p != null)
            {
                // A named preset always resolves to its canonical seeds, so a stale ui.ini
                // entry can never leave a preset half-customised. The dark-navigation
                // preference is deliberately *not* reset here: it is an independent toggle,
                // so "graphite + light navigation" survives a restart.
                _accent = p.Accent; _nav = p.Nav; _baseColor = p.Base;
            }
            // RH_THEME=dark|light forces a theme for one run without writing ui.ini.
            // The screenshot modes use it so a dark shot never has to click the
            // theme button (and never leaves the developer's preference flipped).
            string forced = Environment.GetEnvironmentVariable("RH_THEME");
            if (!string.IsNullOrEmpty(forced))
                _dark = forced.Equals("dark", StringComparison.OrdinalIgnoreCase);
            ApplyPalette();
        }

        private static string SettingsFile
        {
            get { return Path.Combine(ConnectionStore.DirectoryPath, "ui.ini"); }
        }

        private static Dictionary<string, string> ReadIni()
        {
            Dictionary<string, string> d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (File.Exists(SettingsFile))
                    foreach (string line in File.ReadAllLines(SettingsFile))
                    {
                        string s = line.Trim();
                        int i = s.IndexOf('=');
                        if (i <= 0 || s[0] == ';' || s[0] == '#') continue;
                        d[s.Substring(0, i).Trim()] = s.Substring(i + 1).Trim();
                    }
            }
            catch { }
            return d;
        }

        private static bool ReadBool(Dictionary<string, string> ini, string key, bool fallback)
        {
            string v;
            if (!ini.TryGetValue(key, out v)) return fallback;
            return v != "0" && !v.Equals("false", StringComparison.OrdinalIgnoreCase);
        }

        private static string ReadText(Dictionary<string, string> ini, string key, string fallback)
        {
            string v;
            return (ini.TryGetValue(key, out v) && v.Length > 0) ? v : fallback;
        }

        private static Color ReadColor(Dictionary<string, string> ini, string key, Color fallback)
        {
            string v;
            Color c;
            return (ini.TryGetValue(key, out v) && TryParseHex(v, out c)) ? c : fallback;
        }

        public static string Hex(Color c)
        {
            return "#" + c.R.ToString("X2") + c.G.ToString("X2") + c.B.ToString("X2");
        }

        private static bool TryParseHex(string s, out Color c)
        {
            c = Color.Empty;
            if (string.IsNullOrEmpty(s)) return false;
            if (s[0] == '#') s = s.Substring(1);
            if (s.Length != 6) return false;
            int r, g, b;
            if (!int.TryParse(s.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) ||
                !int.TryParse(s.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) ||
                !int.TryParse(s.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) return false;
            c = Color.FromArgb(r, g, b);
            return true;
        }

        /// <summary>
        /// True = the remote desktop resolution follows the session area (no letterboxing,
        /// image always fills the window). False = use the resolution configured per host.
        /// </summary>
        public static bool FitToWindow
        {
            get { return _fit; }
            set
            {
                if (_fit == value) return;
                _fit = value;
                Save();
            }
        }

        // ---- appearance API ---------------------------------------------
        public static UiPalette FindPreset(string id)
        {
            foreach (UiPalette p in Presets)
                if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            return null;
        }

        public static string PaletteId { get { return _paletteId; } }
        public static string PaletteName
        {
            get { UiPalette p = FindPreset(_paletteId); return p == null ? "自定义" : p.Name; }
        }
        public static Color AccentSeed { get { return _accent; } }
        public static Color NavSeed { get { return _nav; } }
        public static Color BaseSeed { get { return _baseColor; } }
        public static bool DarkNav { get { return _darkNav; } }

        /// <summary>
        /// Recomputes every palette entry and repaints the app through ThemeChanged.
        /// persist=false is used by the appearance dialog for live preview (ui.ini untouched);
        /// persist=true commits the choice to disk.
        /// </summary>
        public static void SetAppearance(string id, Color accent, Color nav, Color baseColor,
                                         bool darkNav, bool persist)
        {
            _paletteId = string.IsNullOrEmpty(id) ? "custom" : id;
            _accent = accent; _nav = nav; _baseColor = baseColor; _darkNav = darkNav;
            ApplyPalette();
            if (persist) Save();
            if (ThemeChanged != null) ThemeChanged(null, EventArgs.Empty);
        }

        public static void UsePreset(string id, bool persist)
        {
            UiPalette p = FindPreset(id);
            if (p == null) return;
            SetAppearance(p.Id, p.Accent, p.Nav, p.Base, p.DarkNav, persist);
        }

        public static void ResetAppearance(bool persist)
        {
            UiPalette p = Presets[0];
            SetAppearance(p.Id, p.Accent, p.Nav, p.Base, p.DarkNav, persist);
        }

        public static void SetDark(bool dark, bool persist)
        {
            if (_dark == dark) return;
            _dark = dark;
            ApplyPalette();
            if (persist) Save();
            if (ThemeChanged != null) ThemeChanged(null, EventArgs.Empty);
        }

        public static void ToggleTheme()
        {
            SetDark(!_dark, true);
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(ConnectionStore.DirectoryPath);
                // 1.3.0 keeps the config file in the 1.1.3 shape: only dark / fit.
                // The colour scheme is fixed to the classic palette and no longer
                // emits any of the 1.2.0 appearance keys.
                File.WriteAllText(SettingsFile,
                    "dark=" + (_dark ? "1" : "0") + "\r\n" +
                    "fit=" + (_fit ? "1" : "0") + "\r\n",
                    System.Text.Encoding.UTF8);
            }
            catch { }
        }

        // ---- seed colours -> full semantic palette ------------------------
        private static Color Mix(Color a, Color b, double t)
        {
            if (t < 0) t = 0;
            if (t > 1) t = 1;
            return Color.FromArgb(
                (int)(a.R + (b.R - a.R) * t + 0.5),
                (int)(a.G + (b.G - a.G) * t + 0.5),
                (int)(a.B + (b.B - a.B) * t + 0.5));
        }

        private static double Luma(Color c)
        {
            return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
        }

        /// <summary>
        /// Literal 1.1.3 colour table. The 1.2.0 scheme was rejected, so the classic
        /// indigo/white look is restored verbatim instead of being re-derived from seeds.
        /// </summary>
        /// <summary>
        /// The single palette the app ships with. Values are lifted verbatim from the design
        /// document (设计稿 `.frame.light` / `.frame.dark`), so the running window and the
        /// mockup resolve to the same colours instead of "roughly similar" ones.
        /// </summary>
        private static void ApplyClassicPalette()
        {
            if (_dark)
            {
                Bg = Color.FromArgb(0x0C, 0x10, 0x15);
                Panel = Color.FromArgb(0x13, 0x18, 0x20);
                Panel2 = Color.FromArgb(0x17, 0x1D, 0x26);
                Hover = Color.FromArgb(0x1C, 0x23, 0x2D);
                Line = Color.FromArgb(0x23, 0x2B, 0x36);
                LineStrong = Color.FromArgb(0x2F, 0x39, 0x45);
                Text = Color.FromArgb(0xE7, 0xEC, 0xF3);
                Text2 = Color.FromArgb(0xA0, 0xAA, 0xB8);
                Text3 = Color.FromArgb(0x6C, 0x77, 0x87);
                Accent = Color.FromArgb(0x7C, 0x93, 0xFF);
                AccentHover = Color.FromArgb(0x5B, 0x76, 0xF5);
                AccentInk = Color.FromArgb(0xB3, 0xC1, 0xFF);
                AccentSoft = Color.FromArgb(0x1A, 0x23, 0x40);
                Rdp = Accent;
                RdpSoft = AccentSoft;
                Ssh = Color.FromArgb(0x3D, 0xD9, 0xC0);
                SshSoft = Color.FromArgb(0x0F, 0x2C, 0x2A);
                Ok = Color.FromArgb(0x35, 0xD3, 0x99);
                Warn = Color.FromArgb(0xF0, 0xB3, 0x54);
                Danger = Color.FromArgb(0xFF, 0x6B, 0x6B);
                Success = Ok;
                Warning = Warn;
                Shadow = Color.FromArgb(0, 0, 0);
            }
            else
            {
                Bg = Color.FromArgb(0xF4, 0xF6, 0xFA);
                Panel = Color.FromArgb(0xFF, 0xFF, 0xFF);
                Panel2 = Color.FromArgb(0xF7, 0xF9, 0xFC);
                Hover = Color.FromArgb(0xEF, 0xF2, 0xF7);
                Line = Color.FromArgb(0xE4, 0xE9, 0xF0);
                LineStrong = Color.FromArgb(0xD5, 0xDC, 0xE6);
                Text = Color.FromArgb(0x0F, 0x17, 0x20);
                Text2 = Color.FromArgb(0x58, 0x63, 0x74);
                Text3 = Color.FromArgb(0x8B, 0x95, 0xA5);
                Accent = Color.FromArgb(0x3F, 0x63, 0xF5);
                AccentHover = Color.FromArgb(0x27, 0x43, 0xC9);
                AccentInk = Color.FromArgb(0x2B, 0x48, 0xCE);
                AccentSoft = Color.FromArgb(0xEB, 0xEF, 0xFF);
                Rdp = Accent;
                RdpSoft = AccentSoft;
                Ssh = Color.FromArgb(0x0D, 0x94, 0x88);
                SshSoft = Color.FromArgb(0xE3, 0xF5, 0xF2);
                Ok = Color.FromArgb(0x12, 0x9A, 0x57);
                Warn = Color.FromArgb(0xC0, 0x76, 0x00);
                Danger = Color.FromArgb(0xD9, 0x3B, 0x3B);
                Success = Ok;
                Warning = Warn;
                Shadow = Color.FromArgb(15, 23, 32);
            }

            // ---- legacy aliases (kept so the rest of the code keeps compiling) ----
            Surface = Bg;
            Card = Panel;
            CardAlt = Panel2;
            TopBar = Panel;
            Header = Panel;
            StatusBar = Panel;
            Field = Panel2;
            Border = Line;
            BorderSoft = Line;
            TextMuted = Text2;
            Sidebar = Panel2;
            SidebarAlt = Panel2;
            SidebarText = Text;
            SidebarMuted = Text3;
            SidebarHover = Hover;
            SidebarSelected = AccentSoft;
            SidebarActiveText = Accent;
            SidebarOffline = LineStrong;
            SidebarField = Panel;
            SidebarBorder = Line;
            TabActive = Panel2;
            TabInactive = Panel;
            Glass = Panel;
        }

        private static void ApplyPalette()
        {
            if (string.Equals(_paletteId, "blue", StringComparison.OrdinalIgnoreCase) &&
                _accent.R == 75 && _accent.G == 92 && _accent.B == 245)
            {
                ApplyClassicPalette();
                return;
            }
            Color A = _accent, N = _nav, B = _baseColor;
            // A near-white accent would make white button labels unreadable.
            if (Luma(A) > 0.72) A = Mix(A, Color.Black, 0.18);

            if (_dark)
            {
                Color deep = Mix(Color.FromArgb(21, 25, 31), N, 0.20);
                Surface = deep;
                Card = Mix(deep, Color.White, 0.075);
                CardAlt = Mix(deep, Color.White, 0.040);
                TopBar = Mix(deep, Color.Black, 0.16);
                StatusBar = Mix(deep, Color.Black, 0.08);
                Field = Mix(deep, Color.White, 0.06);
                Border = Mix(deep, Color.White, 0.15);
                BorderSoft = Mix(deep, Color.White, 0.085);
                Text = Color.FromArgb(233, 237, 244);
                TextMuted = Color.FromArgb(141, 151, 167);
                Accent = Mix(A, Color.White, 0.16);
                AccentHover = Mix(A, Color.White, 0.30);
                AccentSoft = Mix(deep, A, 0.24);
                Sidebar = Mix(deep, Color.Black, 0.20);
                SidebarAlt = Sidebar;
                SidebarHover = Mix(Sidebar, Color.White, 0.09);
                SidebarSelected = Mix(Sidebar, A, 0.30);
                SidebarText = Text;
                SidebarMuted = TextMuted;
                SidebarOffline = Mix(Sidebar, Color.White, 0.30);
                SidebarField = Mix(Sidebar, Color.White, 0.10);
                SidebarBorder = Mix(Sidebar, Color.White, 0.18);
                SidebarActiveText = Mix(A, Color.White, 0.35);
                TabActive = Card;
                TabInactive = CardAlt;
                Shadow = Mix(deep, Color.Black, 0.35);
            }
            else
            {
                Color white = Color.White;
                Surface = B;
                Card = Mix(B, white, 0.62);
                CardAlt = Mix(B, Color.Black, 0.028);
                TopBar = Card;
                StatusBar = Mix(B, Color.Black, 0.025);
                Field = Mix(B, white, 0.78);
                Border = Mix(B, Color.Black, 0.14);
                BorderSoft = Mix(B, Color.Black, 0.075);
                Text = Mix(B, Color.Black, 0.87);
                TextMuted = Mix(B, Color.Black, 0.52);
                Accent = A;
                AccentHover = Luma(A) < 0.35 ? Mix(A, white, 0.16) : Mix(A, Color.Black, 0.13);
                AccentSoft = Mix(B, A, 0.13);
                if (_darkNav)
                {
                    // Workbench look: a deep navigation column next to a light workspace.
                    Sidebar = N;
                    SidebarAlt = Mix(N, white, 0.075);
                    SidebarHover = Mix(N, white, 0.10);
                    SidebarSelected = Mix(N, A, 0.30);
                    SidebarText = Mix(N, white, 0.92);
                    SidebarMuted = Mix(N, white, 0.58);
                    SidebarOffline = Mix(N, white, 0.36);
                    SidebarField = Mix(N, white, 0.085);
                    SidebarBorder = Mix(N, white, 0.16);
                    SidebarActiveText = Mix(A, white, 0.35);
                }
                else
                {
                    Sidebar = Mix(B, Color.Black, 0.028);
                    SidebarAlt = Sidebar;
                    SidebarHover = Mix(B, Color.Black, 0.065);
                    SidebarSelected = Mix(B, A, 0.13);
                    SidebarText = Text;
                    SidebarMuted = TextMuted;
                    SidebarOffline = Mix(B, Color.Black, 0.30);
                    SidebarField = Field;
                    SidebarBorder = Border;
                    SidebarActiveText = A;
                }
                TabActive = Card;
                TabInactive = CardAlt;
                Shadow = Mix(B, Color.Black, 0.13);
            }
            Success = _dark ? Color.FromArgb(61, 220, 132) : Color.FromArgb(22, 163, 74);
            Warning = _dark ? Color.FromArgb(251, 191, 36) : Color.FromArgb(217, 119, 6);
            Danger = _dark ? Color.FromArgb(248, 113, 113) : Color.FromArgb(220, 53, 53);

            // Protocol identity colours. RDP follows the accent so a custom scheme keeps
            // its own voice; SSH stays teal in every scheme because that is the one
            // convention an operator already has in their fingers.
            Rdp = _dark ? Mix(A, Color.White, 0.16) : A;
            Ssh = _dark ? Color.FromArgb(45, 212, 191) : Color.FromArgb(13, 148, 136);
            RdpSoft = _dark ? Mix(Sidebar, Rdp, 0.24) : Mix(B, Rdp, 0.10);
            SshSoft = _dark ? Mix(Sidebar, Ssh, 0.22) : Mix(B, Ssh, 0.12);
            Header = TopBar;
            Glass = Card;
        }

        // ---- fonts -------------------------------------------------------
        // 设计稿的拉丁文字是 Inter / SF 这类偏窄的无衬线体。微软雅黑的西文部分偏胖，
        // 同字号下每个标签都能宽出 8%，一路把整条工具条挤变形。Segoe UI 与设计稿的
        // 字宽最接近；中文由 GDI 的字体链接回落到微软雅黑，观感与设计稿一致。
        public const string UiFamily = "Segoe UI";
        public const string CjkFamily = "Microsoft YaHei UI";

        // F() returns a cached font for painting only. Never assign it to a Control
        // (controls dispose their fonts, which would invalidate the shared instance).
        public static Font F(float size)
        {
            return F(size, FontStyle.Regular);
        }

        public static Font F(float size, FontStyle style)
        {
            string key = size.ToString("0.##") + "|" + ((int)style).ToString();
            Font f;
            if (!FontCache.TryGetValue(key, out f))
            {
                f = MakeUiFont(size, style);
                FontCache[key] = f;
            }
            return f;
        }

        private static Font MakeUiFont(float size, FontStyle style)
        {
            try
            {
                Font f = new Font(UiFamily, size, style, GraphicsUnit.Point);
                if (f.Name == UiFamily) return f;
                f.Dispose();
            }
            catch { }
            return new Font(CjkFamily, size, style, GraphicsUnit.Point);
        }

        public static Font Mono(float size)
        {
            string key = "mono|" + size.ToString("0.##");
            Font f;
            if (!FontCache.TryGetValue(key, out f))
            {
                f = new Font("Consolas", size, FontStyle.Regular, GraphicsUnit.Point);
                FontCache[key] = f;
            }
            return f;
        }

        /// <summary>
        /// Design-spec font size, in CSS pixels.
        ///
        /// Everything in the mock is measured in pixels; a Point-sized Font is scaled by the
        /// screen DPI instead, so on a 125% display 11.5px became 14.4px and every
        /// text-driven box (toolbar buttons, pills, segments) came out 25% too wide. Sizing
        /// the Font in GraphicsUnit.Pixel pins it to the design grid on any DPI.
        /// </summary>
        public static Font Px(float px)
        {
            return PixelFont(px, FontStyle.Regular);
        }

        public static Font PxBold(float px)
        {
            return PixelFont(px, FontStyle.Bold);
        }

        public static Font PxMono(float px)
        {
            return MonoPx(px);
        }

        private static Font PixelFont(float px, FontStyle style)
        {
            string key = "px|" + px.ToString("0.##") + "|" + ((int)style).ToString();
            Font f;
            if (!FontCache.TryGetValue(key, out f))
            {
                // Pixel sizes still go through GDI's DPI mapping, so divide by the scale the
                // host reports: 11.5 / 1.25 = 9.2px, which GDI renders back at 11.5 physical
                // pixels — exactly the value the mock uses.
                float size = px / DesignScale;
                f = MakePixelFont(size, style);
                FontCache[key] = f;
            }
            return f;
        }

        private static Font MakePixelFont(float size, FontStyle style)
        {
            if (size < 1F) size = 1F;
            // Always ask for the CJK face directly. Requesting "Segoe UI" and letting GDI do
            // font linking for the Chinese glyphs made every hanzi ~24% wider than its design
            // size (11.5px came out as 14.25px), which cascaded into every text-sized box.
            // YaHei UI carries Latin too, so the mixed strings still render in one pass.
            try { return new Font(CjkFamily, size, style, GraphicsUnit.Pixel); }
            catch { return new Font(FontFamily.GenericSansSerif, size, style, GraphicsUnit.Pixel); }
        }

        /// <summary>
        /// Exact text advance.
        ///
        /// TextRenderer.MeasureText silently adds about 6px of padding per string even when
        /// NoPadding is requested, which was enough to make every toolbar button 5-7px wider
        /// than the mock and push the whole row out of alignment. GDI+ typographic metrics
        /// return the width the design was actually drawn with.
        /// </summary>
        /// <summary>
        /// Text width measured on the graphics that will paint it. Measuring on a desktop DC
        /// answers in 96 DPI while controls paint at the display DPI, so the two disagreed by
        /// 20% and buttons ended up narrower than their own labels.
        /// </summary>
        public static int MeasureOn(Graphics g, string s, Font f)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            if (g == null) return TextW(s, f);
            try
            {
                return TextRenderer.MeasureText(g, s, f, Size.Empty, TextFormatFlags.NoPadding).Width;
            }
            catch { return TextW(s, f); }
        }

        /// <summary>
        /// Width that TextRenderer.DrawText will actually consume.
        ///
        /// MeasureText pads every string by 6px regardless of NoPadding, and GDI+ metrics
        /// answer in 96 DPI while the glyphs get grid-fitted at the display DPI — so the
        /// honest number is GDI's own measurement minus the constant padding.
        /// </summary>
        public static int MeasureGdi(string s, Font f)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            int w = TextRenderer.MeasureText(s, f).Width;
            return Math.Max(1, w - 6);
        }

        public static int TextW(string s, Font f)
        {
            if (string.IsNullOrEmpty(s)) return 0;
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                    return (int)Math.Ceiling(g.MeasureString(s, f, PointF.Empty,
                        StringFormat.GenericTypographic).Width);
            }
            catch { return TextRenderer.MeasureText(s, f).Width; }
        }

        private static Font MonoPx(float px)
        {
            string key = "monopx|" + px.ToString("0.##");
            Font f;
            if (!FontCache.TryGetValue(key, out f))
            {
                float size = px / DesignScale;
                f = new Font("Consolas", size, FontStyle.Regular, GraphicsUnit.Pixel);
                FontCache[key] = f;
            }
            return f;
        }

        private static float _designScale = 1F;

        /// <summary>Screen DPI relative to the 96 DPI the design was drawn at.</summary>
        public static float DesignScale
        {
            get { return _designScale; }
        }

        /// <summary>Called once at startup with the real display DPI.</summary>
        public static void ConfigureDpi(int dpi)
        {
            if (dpi < 96) dpi = 96;
            _designScale = dpi / 96F;
            FontCache.Clear();
        }

        /// <summary>Fresh font instance, safe to assign to a control.</summary>
        public static Font NewF(float size)
        {
            return NewF(size, FontStyle.Regular);
        }

        public static Font NewF(float size, FontStyle style)
        {
            return MakeUiFont(size, style);
        }

        // ---- geometry ----------------------------------------------------
        public static GraphicsPath RoundPath(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = radius * 2;
            if (radius <= 0 || d > r.Width || d > r.Height)
            {
                p.AddRectangle(r);
                return p;
            }
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void FillRound(Graphics g, Brush b, Rectangle r, int radius)
        {
            using (GraphicsPath p = RoundPath(r, radius)) g.FillPath(b, p);
        }

        /// <summary>Bar with square left corners and rounded right ones (selection markers).</summary>
        public static void FillRoundRight(Graphics g, Brush b, Rectangle r, int radius)
        {
            using (GraphicsPath p = new GraphicsPath())
            {
                int d = Math.Min(radius * 2, Math.Min(r.Height, r.Width));
                if (radius <= 0 || d <= 0)
                {
                    p.AddRectangle(r);
                }
                else
                {
                    p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
                    p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                    p.AddLine(r.Left, r.Bottom, r.Left, r.Top);
                    p.CloseFigure();
                }
                g.FillPath(b, p);
            }
        }

        public static void DrawRound(Graphics g, Pen pen, Rectangle r, int radius)
        {
            using (GraphicsPath p = RoundPath(r, radius)) g.DrawPath(pen, p);
        }

        /// <summary>
        /// The one check-box glyph used everywhere in the app. Sharing it keeps the
        /// dialog controls and the dialog lists on the same visual language.
        /// </summary>
        public static void DrawCheckGlyph(Graphics g, Rectangle box, bool on, bool enabled, bool hot)
        {
            Color fill, edge;
            if (on)
            {
                fill = enabled ? Accent : BorderSoft;
                edge = fill;
            }
            else
            {
                fill = hot ? AccentSoft : Field;
                edge = !enabled ? BorderSoft : (hot ? Accent : Border);
            }
            using (SolidBrush b = new SolidBrush(fill)) FillRound(g, b, box, 3);
            if (!on)
            {
                using (Pen p = new Pen(edge, 1f)) DrawRound(g, p, box, 3);
                return;
            }
            Color tick = enabled ? Color.White : TextMuted;
            using (Pen p = new Pen(tick, 1.7f))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[]
                {
                    new PointF(box.Left + 3.4f, box.Top + 7.4f),
                    new PointF(box.Left + 6.2f, box.Top + 10.2f),
                    new PointF(box.Left + 10.8f, box.Top + 4.6f)
                });
            }
        }

        /// <summary>Path with only the top two corners rounded (used by the session tabs).</summary>
        public static GraphicsPath RoundPathTop(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = radius * 2;
            if (radius <= 0 || d > r.Width || d > r.Height)
            {
                p.AddRectangle(r);
                return p;
            }
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddLine(r.Right, r.Bottom, r.Left, r.Bottom);
            p.CloseFigure();
            return p;
        }

        /// <summary>
        /// Clips a panel to the exact rounded frame it paints.
        ///
        /// The old version clipped with <c>radius - 1</c>, which left a one-pixel square
        /// sliver of the panel's own BackColor peeking out at each corner — the
        /// "rounded box with a square shadow" artefact. The clip now uses the very same
        /// radius as the painted fill, so the corners are clean.
        /// </summary>
        public static void RoundRegion(Control c, int radius)
        {
            if (c == null) return;
            Region old = c.Region;
            if (radius <= 0 || c.Width <= 0 || c.Height <= 0 || radius * 2 > c.Width || radius * 2 > c.Height)
            {
                c.Region = null;
                if (old != null) old.Dispose();
                return;
            }
            using (GraphicsPath p = RoundPath(new Rectangle(0, 0, c.Width, c.Height), radius))
            {
                c.Region = new Region(p);
                if (old != null) old.Dispose();
            }
        }

        /// <summary>
        /// Rounded window silhouette. Uses a Region because Win10 has no DWM corner API;
        /// the caller must also turn off CS_DROPSHADOW, otherwise the system paints a square
        /// shadow behind the rounded frame and the corners look doubly wrong.
        /// </summary>
        public static void RoundWindow(Form f, int radius)
        {
            if (f == null || f.Width <= 0 || f.Height <= 0) return;
            Region old = f.Region;
            if (radius <= 0 || f.WindowState == FormWindowState.Maximized)
            {
                f.Region = null;
                if (old != null) old.Dispose();
                return;
            }
            using (GraphicsPath p = RoundPath(new Rectangle(0, 0, f.Width, f.Height), radius))
            {
                f.Region = new Region(p);
                if (old != null) old.Dispose();
            }
        }

        /// <summary>
        /// Walks up the parent chain until a solid background colour is found. Needed because
        /// Graphics.Clear(Color.Transparent) paints black on a window surface, which used to
        /// leave black square corners behind every rounded button sitting on a transparent panel.
        /// </summary>
        public static Color ResolveBackColor(Control c)
        {
            Control p = c;
            int guard = 0;
            while (p != null && guard++ < 32)
            {
                Color b = p.BackColor;
                if (b.A == 255) return b;
                p = p.Parent;
            }
            return Surface;
        }

        public static void DrawCentered(Graphics g, string text, Font font, Color color, Rectangle area)
        {
            TextRenderer.DrawText(g, text, font, area, color,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }

        // ---- vector icons ------------------------------------------------
        public static void DrawIcon(Graphics g, UiIcon icon, Rectangle bounds, Color color)
        {
            DrawIcon(g, icon, bounds, color, 1.35f);
        }

        /// <summary>
        /// Draws one vector glyph. The glyphs are authored on a 24x24 grid, so the pen width
        /// has to be divided by the scale factor - otherwise a 16px icon would render its
        /// strokes at 1.9 * 16/24 = 1.27 device pixels and look washed out and grey.
        /// <paramref name="weight"/> is therefore the width in *device* pixels.
        /// </summary>
        public static void DrawIcon(Graphics g, UiIcon icon, Rectangle bounds, Color color, float weight)
        {
            if (icon == UiIcon.None || bounds.Width <= 0 || bounds.Height <= 0) return;
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Keep the glyph on the pixel grid: without this, half-covered pixels along a
            // vertical stroke get smeared over two columns and the icon reads as blurry.
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(bounds.Left, bounds.Top);
            float scale = Math.Min(bounds.Width, bounds.Height) / 24f;
            g.ScaleTransform(bounds.Width / 24f, bounds.Height / 24f);
            using (Pen p = new Pen(color, weight / scale))
            using (SolidBrush b = new SolidBrush(color))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                switch (icon)
                {
                    case UiIcon.Plus:
                        g.DrawLine(p, 12, 4, 12, 20);
                        g.DrawLine(p, 4, 12, 20, 12);
                        break;
                    case UiIcon.Close:
                        g.DrawLine(p, 6, 6, 18, 18);
                        g.DrawLine(p, 18, 6, 6, 18);
                        break;
                    case UiIcon.More:
                        g.FillEllipse(b, 3.2f, 10.5f, 3.2f, 3.2f);
                        g.FillEllipse(b, 10.4f, 10.5f, 3.2f, 3.2f);
                        g.FillEllipse(b, 17.6f, 10.5f, 3.2f, 3.2f);
                        break;
                    case UiIcon.Check:
                        g.DrawLines(p, new PointF[] { new PointF(4, 12.5f), new PointF(9.5f, 18), new PointF(20, 6) });
                        break;
                    case UiIcon.Search:
                        g.DrawEllipse(p, 3.5f, 3.5f, 12.5f, 12.5f);
                        g.DrawLine(p, 15.2f, 15.2f, 21, 21);
                        break;
                    case UiIcon.Play:
                        g.FillPolygon(b, new PointF[] { new PointF(7, 4), new PointF(19.5f, 12), new PointF(7, 20) });
                        break;
                    case UiIcon.Stop:
                        FillRound(g, b, new Rectangle(6, 6, 12, 12), 2);
                        break;
                    case UiIcon.Power:
                        g.DrawArc(p, new RectangleF(4.5f, 4.5f, 15, 15), 132, 276);
                        g.DrawLine(p, 12, 3, 12, 11);
                        break;
                    case UiIcon.Refresh:
                        g.DrawArc(p, new RectangleF(3.5f, 3.5f, 17, 17), 35, 285);
                        g.FillPolygon(b, new PointF[] { new PointF(19, 2), new PointF(20, 10), new PointF(13, 6) });
                        break;
                    case UiIcon.Expand:
                        g.DrawLine(p, 3, 9, 3, 3); g.DrawLine(p, 3, 3, 9, 3);
                        g.DrawLine(p, 15, 3, 21, 3); g.DrawLine(p, 21, 3, 21, 9);
                        g.DrawLine(p, 21, 15, 21, 21); g.DrawLine(p, 21, 21, 15, 21);
                        g.DrawLine(p, 9, 21, 3, 21); g.DrawLine(p, 3, 21, 3, 15);
                        break;
                    case UiIcon.Import:
                        g.DrawLine(p, 12, 3, 12, 14);
                        g.DrawLine(p, 7, 9, 12, 14);
                        g.DrawLine(p, 17, 9, 12, 14);
                        g.DrawLines(p, new PointF[] { new PointF(3, 16), new PointF(3, 20), new PointF(21, 20), new PointF(21, 16) });
                        break;
                    case UiIcon.Export:
                        g.DrawLine(p, 12, 15, 12, 4);
                        g.DrawLine(p, 7, 9, 12, 4);
                        g.DrawLine(p, 17, 9, 12, 4);
                        g.DrawLines(p, new PointF[] { new PointF(3, 16), new PointF(3, 20), new PointF(21, 20), new PointF(21, 16) });
                        break;
                    case UiIcon.Trash:
                        g.DrawLine(p, 4, 6, 20, 6);
                        g.DrawLine(p, 9, 6, 9, 3.5f);
                        g.DrawLine(p, 15, 6, 15, 3.5f);
                        g.DrawLines(p, new PointF[] { new PointF(6, 6), new PointF(7, 21), new PointF(17, 21), new PointF(18, 6) });
                        g.DrawLine(p, 10, 10, 10, 17);
                        g.DrawLine(p, 14, 10, 14, 17);
                        break;
                    case UiIcon.Edit:
                        g.DrawLines(p, new PointF[] { new PointF(4, 20), new PointF(4, 16.5f), new PointF(15, 5.5f), new PointF(18.5f, 9), new PointF(7.5f, 20), new PointF(4, 20) });
                        g.DrawLine(p, 13.5f, 7, 17, 10.5f);
                        break;
                    case UiIcon.Folder:
                        g.DrawLines(p, new PointF[] { new PointF(3, 19), new PointF(3, 6), new PointF(9, 6), new PointF(11, 8.5f), new PointF(21, 8.5f), new PointF(21, 19), new PointF(3, 19) });
                        break;
                    case UiIcon.Monitor:
                        g.DrawRectangle(p, 3, 4, 18, 13);
                        g.DrawLine(p, 8, 21, 16, 21);
                        g.DrawLine(p, 12, 17, 12, 21);
                        break;
                    case UiIcon.Terminal:
                        // 终端窗口：圆角外框 + ">" 提示符 + 一个光标短线。
                        DrawRound(g, p, new Rectangle(3, 4, 18, 16), 3);
                        g.DrawLines(p, new PointF[] { new PointF(7.5f, 9.5f), new PointF(10.5f, 12f), new PointF(7.5f, 14.5f) });
                        g.DrawLine(p, 12.5f, 15.5f, 17, 15.5f);
                        break;
                    case UiIcon.Wifi:
                        // 三段同心弧 + 底部圆点：扫描网段的通用符号。
                        g.DrawArc(p, new RectangleF(2.5f, 3.5f, 19, 19), 205, 130);
                        g.DrawArc(p, new RectangleF(6.5f, 7.5f, 11, 11), 205, 130);
                        g.DrawArc(p, new RectangleF(9.8f, 10.8f, 4.4f, 4.4f), 205, 130);
                        g.FillEllipse(b, 10.4f, 17.2f, 3.2f, 3.2f);
                        break;
                    case UiIcon.History:
                        g.DrawEllipse(p, 3.5f, 3.5f, 17, 17);
                        g.DrawLine(p, 12, 7.5f, 12, 12.5f);
                        g.DrawLine(p, 12, 12.5f, 15.5f, 14.5f);
                        break;
                    case UiIcon.ChevDown:
                        g.DrawLines(p, new PointF[] { new PointF(6, 9), new PointF(12, 15), new PointF(18, 9) });
                        break;
                    case UiIcon.ChevRight:
                        g.DrawLines(p, new PointF[] { new PointF(9, 6), new PointF(15, 12), new PointF(9, 18) });
                        break;
                    case UiIcon.Upload:
                        g.DrawLine(p, 12, 20, 12, 6);
                        g.DrawLine(p, 6, 11.5f, 12, 5.5f);
                        g.DrawLine(p, 18, 11.5f, 12, 5.5f);
                        g.DrawLine(p, 4, 21, 20, 21);
                        break;
                    case UiIcon.Download:
                        g.DrawLine(p, 12, 4, 12, 18);
                        g.DrawLine(p, 6, 12.5f, 12, 18.5f);
                        g.DrawLine(p, 18, 12.5f, 12, 18.5f);
                        g.DrawLine(p, 4, 21, 20, 21);
                        break;
                    case UiIcon.ArrowUp:
                        g.DrawLine(p, 12, 19, 12, 5);
                        g.DrawLine(p, 6, 11, 12, 5);
                        g.DrawLine(p, 18, 11, 12, 5);
                        break;
                    case UiIcon.Square:
                        DrawRound(g, p, new Rectangle(4, 4, 16, 16), 3);
                        break;
                    case UiIcon.Server2:
                        g.DrawRectangle(p, 3, 4, 18, 7);
                        g.DrawRectangle(p, 3, 13, 18, 7);
                        g.DrawLine(p, 7, 7.5f, 17, 7.5f);
                        g.DrawLine(p, 7, 16.5f, 17, 16.5f);
                        break;
                    case UiIcon.Moon:
                        // Crescent: a disc with a second disc cut out of it. The inner
                        // ellipse is traced in the opposite direction so the Winding
                        // fill mode cancels it out; two overlapping arcs produced a
                        // broken blob at 16px.
                        using (GraphicsPath moon = new GraphicsPath())
                        {
                            moon.FillMode = FillMode.Winding;
                            moon.AddEllipse(3.5f, 3.5f, 17, 17);
                            // Traced counter-clockwise so it subtracts from the outer disc.
                            // Offset up and to the right, which leaves a slim crescent.
                            moon.AddArc(11.5f, 0.5f, 17, 17, 0, -180);
                            moon.AddArc(11.5f, 0.5f, 17, 17, 180, -180);
                            g.FillPath(b, moon);
                        }
                        break;
                    case UiIcon.Sun:
                        g.DrawEllipse(p, 7, 7, 10, 10);
                        for (int i = 0; i < 8; i++)
                        {
                            double a = i * Math.PI / 4.0;
                            float x1 = 12 + (float)(7.5 * Math.Cos(a));
                            float y1 = 12 + (float)(7.5 * Math.Sin(a));
                            float x2 = 12 + (float)(10.3 * Math.Cos(a));
                            float y2 = 12 + (float)(10.3 * Math.Sin(a));
                            g.DrawLine(p, x1, y1, x2, y2);
                        }
                        break;
                    case UiIcon.Info:
                        g.DrawEllipse(p, 3.5f, 3.5f, 17, 17);
                        g.DrawLine(p, 12, 11, 12, 17);
                        g.FillEllipse(b, 10.6f, 6.4f, 2.8f, 2.8f);
                        break;
                    case UiIcon.Server:
                        g.DrawRectangle(p, 3, 4, 18, 7);
                        g.DrawRectangle(p, 3, 13, 18, 7);
                        g.FillEllipse(b, 6, 6.6f, 2.2f, 2.2f);
                        g.FillEllipse(b, 6, 15.6f, 2.2f, 2.2f);
                        g.DrawLine(p, 10, 7.5f, 18, 7.5f);
                        g.DrawLine(p, 10, 16.5f, 18, 16.5f);
                        break;
                    case UiIcon.Bolt:
                        g.FillPolygon(b, new PointF[] { new PointF(13, 2), new PointF(5, 13), new PointF(11, 13), new PointF(10, 22), new PointF(19, 10), new PointF(13, 10) });
                        break;
                    case UiIcon.Copy:
                        g.DrawRectangle(p, 8, 8, 13, 13);
                        g.DrawLines(p, new PointF[] { new PointF(16, 5), new PointF(4, 5), new PointF(4, 17) });
                        break;
                    case UiIcon.Help:
                        // The question mark is drawn as strokes rather than with a font:
                        // a scaled DrawString produced a double-exposed, colour-fringed
                        // glyph at 16px.
                        g.DrawEllipse(p, 3.5f, 3.5f, 17, 17);
                        g.DrawArc(p, new RectangleF(7.5f, 7, 9, 8), 200, 260);
                        g.DrawLine(p, 12, 14.4f, 12, 16.4f);
                        g.FillEllipse(b, 10.4f, 18.2f, 3.2f, 3.2f);
                        break;
                    case UiIcon.Gear:
                        g.DrawEllipse(p, 7.5f, 7.5f, 9, 9);
                        for (int i = 0; i < 8; i++)
                        {
                            double a = i * Math.PI / 4.0;
                            float x1 = 12 + (float)(7.4 * Math.Cos(a));
                            float y1 = 12 + (float)(7.4 * Math.Sin(a));
                            float x2 = 12 + (float)(10.2 * Math.Cos(a));
                            float y2 = 12 + (float)(10.2 * Math.Sin(a));
                            g.DrawLine(p, x1, y1, x2, y2);
                        }
                        break;
                    case UiIcon.Link:
                        g.DrawLines(p, new PointF[] { new PointF(10, 7), new PointF(8, 7), new PointF(8, 12), new PointF(10, 12) });
                        g.DrawLines(p, new PointF[] { new PointF(14, 12), new PointF(16, 12), new PointF(16, 7), new PointF(14, 7) });
                        g.DrawLine(p, 10, 12, 14, 7);
                        break;
                    case UiIcon.Chevron:
                        g.DrawLines(p, new PointF[] { new PointF(9, 5), new PointF(15, 12), new PointF(9, 19) });
                        break;
                    case UiIcon.Shield:
                        g.DrawLines(p, new PointF[] { new PointF(12, 2.5f), new PointF(20.5f, 5.5f), new PointF(20.5f, 12), new PointF(12, 21.5f), new PointF(3.5f, 12), new PointF(3.5f, 5.5f), new PointF(12, 2.5f) });
                        g.DrawLines(p, new PointF[] { new PointF(8.5f, 12), new PointF(11, 14.5f), new PointF(16, 9) });
                        break;
                    case UiIcon.Grid:
                        g.DrawRectangle(p, 3, 3, 8, 8);
                        g.DrawRectangle(p, 13, 3, 8, 8);
                        g.DrawRectangle(p, 3, 13, 8, 8);
                        g.DrawRectangle(p, 13, 13, 8, 8);
                        break;
                    case UiIcon.Key:
                        g.DrawEllipse(p, 4, 8, 8, 8);
                        g.DrawLine(p, 11, 12, 21, 12);
                        g.DrawLine(p, 17, 12, 17, 16);
                        g.DrawLine(p, 20, 12, 20, 15);
                        break;
                    case UiIcon.Palette:
                        // Colour wheel: an outline ring with four pigment dots.
                        g.DrawEllipse(p, 3, 3, 18, 18);
                        g.FillEllipse(b, 7.2f, 7.2f, 3.6f, 3.6f);
                        g.FillEllipse(b, 13.2f, 6.6f, 3.6f, 3.6f);
                        g.FillEllipse(b, 15.4f, 12.4f, 3.6f, 3.6f);
                        g.FillEllipse(b, 9.2f, 14.2f, 3.6f, 3.6f);
                        break;
                    case UiIcon.Logo:
                        // Full mark: coloured tile plus the glyph. Callers that already
                        // paint their own tile must use DrawLogoMark instead, otherwise
                        // the two tiles stack up and the mark reads as a blurry blob.
                        using (SolidBrush tile = new SolidBrush(Accent))
                            FillRound(g, tile, new Rectangle(0, 0, 24, 24), 3);
                        DrawLogoGlyph(g, Color.White, 1.8f / scale);
                        break;
                }
            }
            g.Restore(state);
        }

        /// <summary>
        /// The logo glyph on its own, without the surrounding tile: a monitor with a
        /// connection arrow inside. Used where the tile is painted by the caller.
        /// </summary>
        public static void DrawLogoMark(Graphics g, Rectangle bounds, Color color)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            GraphicsState state = g.Save();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TranslateTransform(bounds.Left, bounds.Top);
            float scale = Math.Min(bounds.Width, bounds.Height) / 24f;
            g.ScaleTransform(bounds.Width / 24f, bounds.Height / 24f);
            DrawLogoGlyph(g, color, 1.8f / scale);
            g.Restore(state);
        }

        private static void DrawLogoGlyph(Graphics g, Color color, float width)
        {
            // A monitor outline with a small connection arrow. Kept to three strokes so it
            // stays legible at 14px - more detail than that turns into a smudge.
            using (Pen pen = new Pen(color, width))
            {
                pen.LineJoin = LineJoin.Round;
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawRectangle(pen, 4, 6.5f, 16, 11);
                g.DrawLine(pen, 9.5f, 20, 14.5f, 20);
            }
            using (SolidBrush brush = new SolidBrush(color))
                g.FillPolygon(brush, new PointF[] { new PointF(9, 9.5f), new PointF(15, 12), new PointF(9, 14.5f) });
        }

        public static Bitmap IconBitmap(UiIcon icon, int size, Color color)
        {
            Bitmap bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                DrawIcon(g, icon, new Rectangle(0, 0, size, size), color);
            }
            return bmp;
        }

        // ---- control styling ---------------------------------------------
        public static void StyleButton(Button b, RhButtonKind kind)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.Font = NewF(9F, kind == RhButtonKind.Primary ? FontStyle.Bold : FontStyle.Regular);
            b.Cursor = Cursors.Hand;
            b.FlatAppearance.BorderSize = 0;
            b.Tag = "rhbtn|" + kind.ToString();
            b.Paint += delegate(object s, PaintEventArgs e)
            {
                Button bb = (Button)s;
                RhButtonKind k = RhButtonKind.Ghost;
                string t = bb.Tag as string;
                if (t != null && t.StartsWith("rhbtn|"))
                {
                    try { k = (RhButtonKind)Enum.Parse(typeof(RhButtonKind), t.Substring(6)); }
                    catch { }
                }
                PaintPlainButton(e.Graphics, bb, k);
            };
            b.BackColor = Card;
            b.ForeColor = Text;
            b.Invalidate();
        }

        internal static void PaintPlainButton(Graphics g, Button b, RhButtonKind kind)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(ResolveBackColor(b));
            Rectangle r = new Rectangle(0, 0, b.Width - 1, b.Height - 1);
            bool hot = b.ClientRectangle.Contains(b.PointToClient(Cursor.Position)) && b.Enabled;
            Color bg;
            Color fg;
            if (!b.Enabled)
            {
                bg = CardAlt; fg = TextMuted;
            }
            else if (kind == RhButtonKind.Primary)
            {
                bg = hot ? AccentHover : Accent; fg = Color.White;
            }
            else if (kind == RhButtonKind.Danger)
            {
                bg = hot ? Danger : Color.FromArgb(Math.Max(0, Danger.R - 18), Danger.G, Danger.B);
                fg = Color.White;
            }
            else if (kind == RhButtonKind.Subtle)
            {
                bg = hot ? SidebarHover : SidebarAlt; fg = SidebarText;
            }
            else if (kind == RhButtonKind.Chip)
            {
                bg = hot ? AccentSoft : ResolveBackColor(b); fg = hot ? Accent : Text;
            }
            else
            {
                bg = hot ? AccentSoft : Card; fg = hot ? Accent : Text;
            }
            using (SolidBrush brush = new SolidBrush(bg)) FillRound(g, brush, r, Radius);
            if (kind == RhButtonKind.Ghost && b.Enabled)
                using (Pen pen = new Pen(hot ? Accent : BorderSoft)) DrawRound(g, pen, r, Radius);
            DrawCentered(g, b.Text, F(9F, kind == RhButtonKind.Primary ? FontStyle.Bold : FontStyle.Regular), fg, r);
        }

        public static void StyleField(Control c)
        {
            c.ForeColor = Text;
            c.BackColor = Field;
            c.Font = NewF(9F);
            if (c is TextBox)
            {
                TextBox t = (TextBox)c;
                t.BorderStyle = BorderStyle.FixedSingle;
            }
            else if (c is ComboBox)
            {
                ComboBox cb = (ComboBox)c;
                cb.FlatStyle = FlatStyle.Flat;
            }
            else if (c is NumericUpDown)
            {
                NumericUpDown n = (NumericUpDown)c;
                n.BorderStyle = BorderStyle.FixedSingle;
            }
            c.Tag = "field";
        }

        public static void StyleCheck(RhCheck c)
        {
            c.BackColor = Color.Transparent;
            c.Font = NewF(9F);
            c.Tag = "check";
        }

        public static void StyleLabel(Label l, string role)
        {
            l.BackColor = Color.Transparent;
            l.Font = NewF(9F);
            l.Tag = role;
            switch (role)
            {
                case "muted": l.ForeColor = TextMuted; break;
                case "accent": l.ForeColor = Accent; break;
                case "sidetext": l.ForeColor = SidebarText; break;
                case "sidemuted": l.ForeColor = SidebarMuted; break;
                default: l.ForeColor = Text; break;
            }
        }

        /// <summary>
        /// Recursively repaints controls according to their Tag role. Colours are always read
        /// from the current palette, so calling this after a theme switch updates everything.
        /// </summary>
        public static void ApplyTheme(Control root)
        {
            ApplyOne(root);
            try
            {
                foreach (Control c in root.Controls) ApplyTheme(c);
            }
            catch { }
            root.Invalidate(true);
        }

        private static void ApplyOne(Control c)
        {
            if (c is RhButton) { c.Invalidate(); return; }
            if (c is RhSelect) { c.Invalidate(); return; }
            if (c is RhNumber) { c.Invalidate(); return; }
            if (c is RhCheck) { c.Invalidate(); return; }
            string tag = c.Tag as string;
            if (tag != null && tag.StartsWith("rhbtn|")) { c.Invalidate(); return; }
            if (tag == "rhselect")
            {
                if (c is TextBox) { c.BackColor = Field; c.ForeColor = Text; }
                c.Invalidate();
                return;
            }
            if (tag == "plain") { c.Invalidate(); return; }

            switch (tag)
            {
                case "sidebar": c.BackColor = Sidebar; c.ForeColor = SidebarMuted; break;
                case "sidehead": c.BackColor = SidebarAlt; break;
                case "topbar": c.BackColor = Header; break;
                case "header": c.BackColor = Header; break;
                case "glass": c.BackColor = Glass; break;
                case "toolbar": c.BackColor = Card; break;
                case "status": c.BackColor = StatusBar; break;
                case "card": c.BackColor = Card; break;
                case "cardalt": c.BackColor = CardAlt; break;
                case "welcome": c.BackColor = Surface; break;
                case "surface": c.BackColor = Surface; break;
                case "field": c.BackColor = Field; c.ForeColor = Text; break;
                case "fieldwrap": c.BackColor = Field; break;
                case "line": c.BackColor = Border; break;
                case "muted": c.ForeColor = TextMuted; c.BackColor = Color.Transparent; break;
                case "accent": c.ForeColor = Accent; c.BackColor = Color.Transparent; break;
                case "title": c.ForeColor = Text; c.BackColor = Color.Transparent; break;
                case "sidetext": c.ForeColor = SidebarText; c.BackColor = Color.Transparent; break;
                case "sidemuted": c.ForeColor = SidebarMuted; c.BackColor = Color.Transparent; break;
                case "check": c.ForeColor = Text; c.BackColor = Color.Transparent; break;
                case "sidepanel": c.BackColor = Sidebar; break;
                case "sidefield": c.BackColor = SidebarField; c.ForeColor = SidebarText; break;
                default:
                    if (c is TextBox || c is ComboBox || c is NumericUpDown)
                    {
                        c.BackColor = Field; c.ForeColor = Text;
                    }
                    else if (c is TreeView) { c.BackColor = Sidebar; c.ForeColor = SidebarText; }
                    else if (c is TabControl) { c.BackColor = Surface; }
                    break;
            }
            if (c is MenuStrip || c is ToolStrip || c is StatusStrip) c.Invalidate();
        }

        public static void DrawPanelBorder(Graphics g, Rectangle bounds, Color color, int radius)
        {
            using (Pen p = new Pen(color)) DrawRound(g, p, new Rectangle(0, 0, bounds.Width - 1, bounds.Height - 1), radius);
        }
    }

    /// <summary>Fully custom-drawn flat button with an optional vector icon.</summary>
    internal sealed class RhButton : Button
    {
        private bool _hover;
        private bool _down;
        private UiIcon _icon = UiIcon.None;
        private RhButtonKind _kind = RhButtonKind.Ghost;

        public UiIcon Icon { get { return _icon; } set { _icon = value; Invalidate(); } }
        public RhButtonKind Kind { get { return _kind; } set { _kind = value; Invalidate(); } }

        public RhButton()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            this.FlatStyle = FlatStyle.Flat;
            this.FlatAppearance.BorderSize = 0;
            this.BackColor = Color.Transparent;
            this.Cursor = Cursors.Hand;
            this.Font = Ui.NewF(9F);
            this.Height = 34;
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _down = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { _down = false; Invalidate(); base.OnMouseUp(e); }

        protected override void OnPaint(PaintEventArgs pe)
        {
            Graphics g = pe.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            // Clear with the nearest *solid* ancestor background. Using Color.Transparent here
            // paints black on a window surface and leaves square black corners around the radius.
            g.Clear(Ui.ResolveBackColor(this));

            // Toolbar buttons from the design spec: 30px tall, 7px radius, icon 14 + 6 gap,
            // label 11.5px, left aligned with a 10px inset. The generic path below centres
            // icon + text, which is what a dialog button wants but not a toolbar.
            if (_kind == RhButtonKind.Tool || _kind == RhButtonKind.ToolPrimary)
            {
                bool hot = _hover && Enabled;
                Color tbg = _kind == RhButtonKind.ToolPrimary
                    ? (hot || _down ? Ui.AccentHover : Ui.Accent)
                    : (hot || _down ? Ui.Hover : Color.Transparent);
                Color tfg = _kind == RhButtonKind.ToolPrimary
                    ? Color.White
                    : (hot || _down ? Ui.Text : Ui.Text2);
                if (!Enabled) tfg = Ui.Text3;
                Rectangle tr = new Rectangle(0, 0, Width - 1, Height - 1);
                if (tbg != Color.Transparent)
                    using (SolidBrush sb = new SolidBrush(tbg)) Ui.FillRound(g, sb, tr, 7);

                int iw = 14;
                int tgap = 6;
                int tw = Text.Length == 0 ? 0 : Ui.MeasureGdi(Text, Ui.Px(11.5F));
                int ttotal = (Icon != UiIcon.None ? iw : 0) + (tw > 0 && Icon != UiIcon.None ? tgap : 0) + tw;
                // 设计稿 .tbtn{padding:0 10px}：图标永远从左边 10px 起，靠左不靠中。
                int tx = 10;
                if (Icon != UiIcon.None)
                {
                    Ui.DrawIcon(g, Icon, new Rectangle(tx, Height / 2 - iw / 2, iw, iw), tfg, 1.6f);
                    tx += iw + tgap;
                }
                if (tw > 0)
                    TextRenderer.DrawText(g, Text, Ui.Px(11.5F),
                        new Rectangle(tx, 0, Math.Max(1, Width - tx - 4), Height), tfg,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
                return;
            }

            // Square icon button (30x30): no frame until hovered.
            if (_kind == RhButtonKind.Icon)
            {
                bool hot = _hover && Enabled;
                if (hot || _down)
                    using (SolidBrush sb = new SolidBrush(Ui.Hover))
                        Ui.FillRound(g, sb, new Rectangle(0, 0, Width - 1, Height - 1), 7);
                int s = Math.Min(16, Math.Min(Width, Height) - 8);
                Ui.DrawIcon(g, Icon,
                    new Rectangle((Width - s) / 2, (Height - s) / 2, s, s),
                    hot ? Ui.Text : Ui.Text2, 1.6f);
                return;
            }

            int radius = Ui.Radius;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            Color bg;
            Color fg;
            bool hasBg = true;
            bool border = false;
            bool active = _hover && Enabled;
            if (!Enabled)
            {
                bg = Ui.CardAlt; fg = Ui.TextMuted;
            }
            else if (_kind == RhButtonKind.Primary)
            {
                bg = (_down || active) ? Ui.AccentHover : Ui.Accent;
                fg = Color.White;
            }
            else if (_kind == RhButtonKind.Danger)
            {
                bg = active || _down ? Ui.Danger : Color.FromArgb(Math.Max(0, Ui.Danger.R - 16), Ui.Danger.G, Ui.Danger.B);
                fg = Color.White;
            }
            else if (_kind == RhButtonKind.Subtle)
            {
                bg = active || _down ? Ui.SidebarHover : Ui.SidebarAlt;
                fg = Ui.SidebarText;
            }
            else if (_kind == RhButtonKind.Chip)
            {
                // Borderless toolbar button: only the hover state paints a surface.
                bg = Ui.AccentSoft;
                fg = (active || _down) ? Ui.Accent : Ui.Text;
                hasBg = active || _down;
            }
            else if (_kind == RhButtonKind.Outline)
            {
                // Secondary command: visible frame, accent label, no fill until hovered.
                bg = active || _down ? Ui.AccentSoft : Ui.Card;
                fg = Ui.Accent;
                border = true;
            }
            else
            {
                bg = active ? Ui.AccentSoft : Ui.Card;
                fg = active ? Ui.Accent : Ui.Text;
                border = true;
            }

            if (hasBg)
                using (SolidBrush brush = new SolidBrush(bg)) Ui.FillRound(g, brush, r, radius);
            if (border && Enabled)
            {
                Color edge = active ? Ui.Accent
                    : (_kind == RhButtonKind.Outline ? Color.FromArgb(105, Ui.Accent) : Ui.BorderSoft);
                using (Pen pen = new Pen(edge)) Ui.DrawRound(g, pen, r, radius);
            }

            int iconSize = 16;
            int gap = 7;
            int textW = Text.Length == 0 ? 0 : TextRenderer.MeasureText(Text, Font).Width;
            int total = (Icon != UiIcon.None ? iconSize + (textW > 0 ? gap : 0) : 0) + textW;
            int x = (Width - total) / 2;
            if (x < 6) x = 6;

            if (Icon != UiIcon.None)
            {
                Ui.DrawIcon(g, Icon, new Rectangle(x, Height / 2 - iconSize / 2, iconSize, iconSize), fg);
                x += iconSize + gap;
            }
            if (textW > 0)
            {
                // Draw the label exactly after the icon. Centring it inside the *remaining*
                // width (the old approach) pushed text away from the icon on wide buttons.
                // Clamp to the button's right edge: a narrow button must ellipsize the label,
                // never clip the last glyph against the rounded corner.
                int available = Width - (x - 1) - 4;
                Rectangle textRect = new Rectangle(x - 1, 0,
                    Math.Min(textW + 4, Math.Max(1, available)), Height);
                TextRenderer.DrawText(g, Text, Font, textRect, fg,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            }
        }
    }

    /// <summary>
    /// Rounded, fully themed drop-down that replaces ComboBox. The stock ComboBox always paints a
    /// square 1px frame, which shows up as a straight line inside every rounded input wrapper.
    /// </summary>
    internal sealed class RhSelect : Control
    {
        private readonly List<string> _items = new List<string>();
        private readonly TextBox _edit;
        private ContextMenuStrip _menu;   // last shown drop-down, cleared on Closed
        private int _index = -1;
        private bool _hover;

        public event EventHandler ValueChanged;

        public RhSelect() : this(false) { }

        public RhSelect(bool editable)
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Font = Ui.NewF(9F);
            Height = 28;
            TabStop = true;
            if (editable)
            {
                _edit = new TextBox
                {
                    BorderStyle = BorderStyle.None,
                    BackColor = Ui.Field,
                    ForeColor = Ui.Text,
                    Font = Ui.NewF(9F),
                    Tag = "rhselect"
                };
                _edit.TextChanged += delegate { Raise(); };
                Controls.Add(_edit);
            }
        }

        private void Raise()
        {
            if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
        }

        public void SetItems(params string[] items)
        {
            _items.Clear();
            if (items != null) _items.AddRange(items);
            if (_index >= _items.Count) _index = _items.Count - 1;
            Invalidate();
        }

        public int ItemCount { get { return _items.Count; } }

        public string ItemAt(int index)
        {
            return (index >= 0 && index < _items.Count) ? _items[index] : "";
        }

        public int SelectedIndex
        {
            get { return _index; }
            set
            {
                if (value < -1) value = -1;
                if (value >= _items.Count) value = _items.Count - 1;
                if (_index == value) return;
                _index = value;
                if (_edit != null && _index >= 0) _edit.Text = _items[_index];
                Invalidate();
                Raise();
            }
        }

        public string Value
        {
            get
            {
                if (_edit != null) return _edit.Text;
                return (_index >= 0 && _index < _items.Count) ? _items[_index] : "";
            }
            set
            {
                string v = value == null ? "" : value;
                if (_edit != null)
                {
                    if (_edit.Text != v) _edit.Text = v;
                    return;
                }
                SelectedIndex = _items.IndexOf(v);
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            if (_edit != null)
                _edit.SetBounds(11, Math.Max(1, (Height - 18) / 2), Math.Max(10, Width - 40), 18);
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) ShowPopup();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Down || e.KeyCode == Keys.F4 || (e.KeyCode == Keys.Space && _edit == null))
            {
                ShowPopup();
                e.Handled = true;
                return;
            }
            base.OnKeyDown(e);
        }

        private void ShowPopup()
        {
            if (_items.Count == 0) return;
            ContextMenuStrip m = new ContextMenuStrip
            {
                Renderer = new UiToolStripRenderer(),
                Font = Ui.NewF(9F),
                ShowImageMargin = false
            };
            m.MinimumSize = new Size(Math.Max(140, Width), 0);
            _menu = m;
            for (int i = 0; i < _items.Count; i++)
            {
                int idx = i;
                ToolStripMenuItem it = new ToolStripMenuItem(_items[i]);
                if (i == _index) it.Font = Ui.F(9F, FontStyle.Bold);
                it.Click += delegate { SelectedIndex = idx; };
                m.Items.Add(it);
            }
            // Do NOT dispose the drop-down from inside its own Closed event.
            // ToolStripDropDown.OnItemClicked keeps using the handle after the
            // event (ReparentToDropDownOwnerWindow / CreateHandle), and the
            // modal menu filter may hide the menu again during activation
            // changes - disposing here produced ObjectDisposedException as soon
            // as an item was clicked. Defer it until the click has unwound.
            ContextMenuStrip menu = m;
            m.Closed += delegate
            {
                _menu = null;
                try
                {
                    BeginInvoke(new MethodInvoker(delegate
                    {
                        try { menu.Dispose(); }
                        catch { }
                    }));
                }
                catch { }
            };
            m.Show(this, new Point(0, Height + 3));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Ui.ResolveBackColor(this));

            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (SolidBrush b = new SolidBrush(Ui.Field)) Ui.FillRound(g, b, r, Ui.Radius);
            using (Pen p = new Pen(_hover ? Ui.Accent : Ui.Border)) Ui.DrawRound(g, p, r, Ui.Radius);

            if (_edit == null)
            {
                string text = (_index >= 0 && _index < _items.Count) ? _items[_index] : "";
                TextRenderer.DrawText(g, text, Font,
                    new Rectangle(11, 0, Math.Max(10, Width - 36), Height), Ui.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            }

            int cx = Width - 19, cy = Height / 2;
            using (Pen p = new Pen(_hover ? Ui.Accent : Ui.TextMuted, 1.6f))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[]
                {
                    new PointF(cx - 4, cy - 2), new PointF(cx, cy + 2), new PointF(cx + 4, cy - 2)
                });
            }
        }
    }

    /// <summary>
    /// Self-drawn spin box. The stock NumericUpDown always stamps its own square
    /// grey stepper in the corner, which clashes badly with the rounded input frame
    /// around it - the clearest sign of a mixed, unpolished UI.
    /// </summary>
    internal sealed class RhNumber : Control
    {
        private int _value;
        private int _minimum;
        private int _maximum = 100;
        private bool _hoverUp, _hoverDown;
        private bool _pressUp, _pressDown;
        private int _increment = 1;

        public event EventHandler ValueChanged;

        public RhNumber()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Default;
            Font = Ui.NewF(9F);
            Height = 28;
            TabStop = true;
        }

        public int Minimum
        {
            get { return _minimum; }
            set { _minimum = value; if (_value < value) _value = value; Invalidate(); }
        }

        public int Maximum
        {
            get { return _maximum; }
            set { _maximum = value; if (_value > value) _value = value; Invalidate(); }
        }

        public int Value
        {
            get { return _value; }
            set
            {
                int v = value;
                if (v < _minimum) v = _minimum;
                if (v > _maximum) v = _maximum;
                if (v == _value) return;
                _value = v;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        /// <summary>How much one step of the arrow keys / wheel changes the value.</summary>
        public int Increment
        {
            get { return _increment < 1 ? 1 : _increment; }
            set { _increment = value < 1 ? 1 : value; }
        }

        private Rectangle StepperRect
        {
            get { return new Rectangle(Width - 24, 0, 24, Height); }
        }

        private Rectangle UpRect
        {
            get { Rectangle s = StepperRect; return new Rectangle(s.Left, 0, s.Width, Height / 2); }
        }

        private Rectangle DownRect
        {
            get { Rectangle s = StepperRect; return new Rectangle(s.Left, Height / 2, s.Width, Height - Height / 2); }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            _hoverUp = UpRect.Contains(e.Location);
            _hoverDown = DownRect.Contains(e.Location);
            Cursor = (_hoverUp || _hoverDown) ? Cursors.Hand : Cursors.Default;
            Invalidate();
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            _hoverUp = _hoverDown = false;
            _pressUp = _pressDown = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (UpRect.Contains(e.Location)) { _pressUp = true; Invalidate(); }
                else if (DownRect.Contains(e.Location)) { _pressDown = true; Invalidate(); }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (_pressUp && UpRect.Contains(e.Location)) Value = _value + Increment;
            if (_pressDown && DownRect.Contains(e.Location)) Value = _value - Increment;
            _pressUp = _pressDown = false;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            Value = _value + (e.Delta > 0 ? Increment : -Increment);
            base.OnMouseWheel(e);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Up) { Value = _value + Increment; return true; }
            if (keyData == Keys.Down) { Value = _value - Increment; return true; }
            return base.IsInputKey(keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Ui.ResolveBackColor(this));

            bool on = Enabled;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (SolidBrush b = new SolidBrush(on ? Ui.Field : Ui.CardAlt)) Ui.FillRound(g, b, r, Ui.Radius);
            using (Pen p = new Pen(on ? Ui.Border : Ui.BorderSoft)) Ui.DrawRound(g, p, r, Ui.Radius);

            TextRenderer.DrawText(g, _value.ToString(), Font,
                new Rectangle(9, 0, Math.Max(10, Width - 34), Height), on ? Ui.Text : Ui.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.SingleLine);

            if (!on) return;

            // Two small chevrons stacked on the right, matching the select control.
            int cx = Width - 12;
            int cy = Height / 2;
            using (Pen p = new Pen(Ui.TextMuted, 1.4f))
            {
                p.StartCap = LineCap.Round;
                p.EndCap = LineCap.Round;
                p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[]
                {
                    new PointF(cx - 4, cy - 6), new PointF(cx, cy - 10), new PointF(cx + 4, cy - 6)
                });
                g.DrawLines(p, new PointF[]
                {
                    new PointF(cx - 4, cy + 6), new PointF(cx, cy + 10), new PointF(cx + 4, cy + 6)
                });
            }
        }
    }

    /// <summary>
    /// Self-drawn check box. The stock control paints a square system-blue glyph that
    /// belongs to no theme in particular, so a dialog ends up with two visual languages
    /// side by side.
    /// </summary>
    internal sealed class RhCheck : Control
    {
        private bool _checked;
        private bool _hover;
        private bool _press;

        public event EventHandler CheckedChanged;

        public RhCheck()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            BackColor = Color.Transparent;
            Cursor = Cursors.Hand;
            Font = Ui.NewF(9F);
            Height = 20;
            TabStop = true;
        }

        public bool Checked
        {
            get { return _checked; }
            set
            {
                if (_checked == value) return;
                _checked = value;
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }

        public string Caption
        {
            get { return Text; }
            set { Text = value; Invalidate(); }
        }

        protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _hover = false; _press = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { _press = true; Invalidate(); base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            bool inside = ClientRectangle.Contains(e.Location);
            _press = false;
            if (inside && Enabled) Checked = !_checked;
            Invalidate();
            base.OnMouseUp(e);
        }

        protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space) { Checked = !_checked; e.Handled = true; }
            base.OnKeyDown(e);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            if (keyData == Keys.Space) return true;
            return base.IsInputKey(keyData);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Ui.ResolveBackColor(this));

            const int Box = 14;
            int cy = (Height - Box) / 2;
            Rectangle box = new Rectangle(0, cy, Box, Box);

            // Hover and press tint the empty box towards the accent so the control
            // reacts before the click lands.
            bool hot = Enabled && (_hover || _press);
            Ui.DrawCheckGlyph(g, box, _checked, Enabled, hot);

            if (!string.IsNullOrEmpty(Text))
            {
                TextRenderer.DrawText(g, Text, Font,
                    new Rectangle(Box + 7, 0, Math.Max(10, Width - Box - 7), Height),
                    Enabled ? Ui.Text : Ui.TextMuted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                    TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
            }
        }
    }

    /// <summary>
    /// TabControl repaints its own square frame with a fixed dark colour. Overpainting the
    /// non-client edge with our border colour keeps the workspace free of stray hard lines.
    /// </summary>
    internal sealed class RhTabControl : TabControl
    {
        /// <summary>
        /// The whole strip is painted by the owner. The stock control stamps its own tab
        /// separators *after* DrawItem, which leaves a stray 1px line beside every pill,
        /// so we take the painting over completely.
        /// </summary>
        public Action<Graphics> PaintStrip;

        public RhTabControl()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer, true);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // Nothing of the native strip is reused: background + pills + hairline only.
            if (PaintStrip != null) PaintStrip(e.Graphics);
            else e.Graphics.Clear(Ui.Surface);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x0085 /*WM_NCPAINT*/)
            {
                try
                {
                    using (Graphics g = Graphics.FromHwnd(Handle))
                    using (Pen p = new Pen(Ui.Border))
                    {
                        g.DrawLine(p, 0, Height - 1, Width - 1, Height - 1);
                        g.DrawLine(p, 0, 0, 0, Height - 1);
                        g.DrawLine(p, Width - 1, 0, Width - 1, Height - 1);
                    }
                }
                catch (Exception ex) { Program.Log("TABWND", ex); }
            }
        }
    }

    /// <summary>Modern colour table; values are read live so theme switching needs no rebuild.</summary>
    internal sealed class UiColorTable : ProfessionalColorTable
    {
        public override Color MenuBorder { get { return Ui.Border; } }
        public override Color MenuItemBorder { get { return Ui.AccentSoft; } }
        public override Color MenuItemSelected { get { return Ui.AccentSoft; } }
        public override Color MenuItemSelectedGradientBegin { get { return Ui.AccentSoft; } }
        public override Color MenuItemSelectedGradientEnd { get { return Ui.AccentSoft; } }
        public override Color MenuItemPressedGradientBegin { get { return Ui.AccentSoft; } }
        public override Color MenuItemPressedGradientEnd { get { return Ui.AccentSoft; } }
        public override Color MenuItemPressedGradientMiddle { get { return Ui.AccentSoft; } }
        public override Color MenuStripGradientBegin { get { return Ui.TopBar; } }
        public override Color MenuStripGradientEnd { get { return Ui.TopBar; } }
        public override Color ToolStripDropDownBackground { get { return Ui.Card; } }
        public override Color ImageMarginGradientBegin { get { return Ui.Card; } }
        public override Color ImageMarginGradientMiddle { get { return Ui.Card; } }
        public override Color ImageMarginGradientEnd { get { return Ui.Card; } }
        public override Color ToolStripGradientBegin { get { return Ui.Card; } }
        public override Color ToolStripGradientMiddle { get { return Ui.Card; } }
        public override Color ToolStripGradientEnd { get { return Ui.Card; } }
        public override Color SeparatorDark { get { return Ui.Border; } }
        public override Color SeparatorLight { get { return Ui.Card; } }
        public override Color CheckBackground { get { return Ui.AccentSoft; } }
        public override Color CheckSelectedBackground { get { return Ui.AccentSoft; } }
        public override Color CheckPressedBackground { get { return Ui.AccentSoft; } }
        public override Color ButtonSelectedBorder { get { return Ui.AccentSoft; } }
        public override Color ButtonSelectedGradientBegin { get { return Ui.AccentSoft; } }
        public override Color ButtonSelectedGradientEnd { get { return Ui.AccentSoft; } }
        public override Color ButtonPressedBorder { get { return Ui.AccentSoft; } }
        public override Color GripDark { get { return Ui.Border; } }
        public override Color GripLight { get { return Ui.Card; } }
    }

    internal sealed class UiToolStripRenderer : ToolStripProfessionalRenderer
    {
        public UiToolStripRenderer() : base(new UiColorTable()) { }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using (SolidBrush b = new SolidBrush(e.ToolStrip is MenuStrip ? Ui.TopBar : Ui.Card))
                e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (Pen p = new Pen(Ui.Border))
                e.Graphics.DrawLine(p, 0, e.ToolStrip.Height - 1, e.ToolStrip.Width, e.ToolStrip.Height - 1);
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = !e.Item.Enabled ? Ui.TextMuted : (e.Item.Selected ? Ui.Accent : Ui.Text);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using (Pen p = new Pen(Ui.Border))
                e.Graphics.DrawLine(p, 10, e.Item.Height / 2, e.Item.Width - 10, e.Item.Height / 2);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Ui.TextMuted;
            base.OnRenderArrow(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            Rectangle r = new Rectangle(4, 3, 16, 16);
            using (SolidBrush b = new SolidBrush(Ui.AccentSoft)) Ui.FillRound(e.Graphics, b, r, 4);
            Ui.DrawIcon(e.Graphics, UiIcon.Check, new Rectangle(6, 5, 12, 12), Ui.Accent, 2.4f);
        }
    }

    /// <summary>
    /// 1.11 的协议选择器：两张并排的卡片，取代原来的下拉框。
    /// 下拉框的毛病是"选错了才知道"——协议决定端口、认证方式和后面的整块表单，
    /// 摆成两张卡片就能在点之前看清"这是远程桌面还是终端"。
    /// 控件只负责画和选中，语义仍是 0 = RDP、1 = SSH，调用方用 SelectedIndex。
    /// </summary>
    internal sealed class ProtoCards : Control
    {
        private int _index;
        private int _hover = -1;

        public event EventHandler ValueChanged;

        public ProtoCards()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                     ControlStyles.SupportsTransparentBackColor, true);
            Height = 28;
            Cursor = Cursors.Hand;
            TabStop = false;
        }

        public int SelectedIndex
        {
            get { return _index; }
            set
            {
                int v = value < 0 ? 0 : (value > 1 ? 1 : value);
                if (v == _index) return;
                _index = v;
                Invalidate();
                if (ValueChanged != null) ValueChanged(this, EventArgs.Empty);
            }
        }

        private Rectangle Segment(int i)
        {
            int gap = 8;
            int w = Math.Max(40, (Width - gap) / 2);
            return new Rectangle(i == 0 ? 0 : w + gap, 0, w, Height - 1);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Segment(0).Contains(e.Location) ? 0 : (Segment(1).Contains(e.Location) ? 1 : -1);
            if (h != _hover) { _hover = h; Invalidate(); }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (_hover != -1) { _hover = -1; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (Segment(0).Contains(e.Location)) SelectedIndex = 0;
                else if (Segment(1).Contains(e.Location)) SelectedIndex = 1;
            }
            base.OnMouseDown(e);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            g.Clear(Ui.ResolveBackColor(this));

            DrawCard(g, 0, Ui.Rdp, Ui.RdpSoft, UiIcon.Monitor, "RDP", "远程桌面");
            DrawCard(g, 1, Ui.Ssh, Ui.SshSoft, UiIcon.Terminal, "SSH", "终端 / 文件");
        }

        private void DrawCard(Graphics g, int i, Color tint, Color soft, UiIcon icon, string title, string sub)
        {
            Rectangle r = Segment(i);
            bool on = _index == i;
            bool hot = _hover == i && !on;

            using (SolidBrush b = new SolidBrush(on ? soft : (hot ? Ui.CardAlt : Ui.Card)))
                Ui.FillRound(g, b, r, Ui.Radius);
            using (Pen p = new Pen(on ? tint : (hot ? Ui.Border : Ui.BorderSoft)))
                Ui.DrawRound(g, p, r, Ui.Radius);

            Color fg = on ? tint : Ui.TextMuted;
            Ui.DrawIcon(g, icon, new Rectangle(r.Left + 10, r.Top + (r.Height - 15) / 2, 15, 15), fg, 1.7f);

            Font tf = Ui.F(9F, FontStyle.Bold);
            int tw = TextRenderer.MeasureText(title, tf).Width;
            TextRenderer.DrawText(g, title, tf,
                new Rectangle(r.Left + 31, r.Top, tw + 2, r.Height),
                on ? Ui.Text : Ui.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);

            TextRenderer.DrawText(g, sub, Ui.F(8.5F),
                new Rectangle(r.Left + 31 + tw + 6, r.Top, Math.Max(10, r.Width - tw - 44), r.Height),
                on ? fg : Ui.TextMuted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix |
                TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine);
        }
    }
}
