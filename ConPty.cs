using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace RemoteHub
{
    /// <summary>
    /// Runs a console program (ssh.exe) inside a Windows pseudo console (ConPTY)
    /// and streams its byte I/O. Requires Windows 10 1809 / Server 2019 or newer.
    ///
    /// Why ConPTY instead of plain redirected pipes: OpenSSH for Windows refuses
    /// to allocate an interactive pty when stdin/stdout are anonymous pipes, and
    /// older builds do not accept a password through SSH_ASKPASS. ConPTY gives
    /// ssh.exe a real console, so key auth, password prompts, vim/top, ANSI
    /// colours and Ctrl+C all behave exactly as in a normal terminal window.
    /// No third-party SSH library and no agent on the Linux side.
    /// </summary>
    internal sealed class ConPty : IDisposable
    {
        // ------------------------------------------------------------------
        // Win32 surface
        // ------------------------------------------------------------------
        [StructLayout(LayoutKind.Sequential)]
        private struct COORD { public short X; public short Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)] public bool bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpReserved;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpDesktop;
            [MarshalAs(UnmanagedType.LPWStr)] public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize;
            public int dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CreatePipe(out IntPtr hRead, out IntPtr hWrite,
            ref SECURITY_ATTRIBUTES sa, uint nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int CreatePseudoConsole(COORD size, IntPtr hInput,
            IntPtr hOutput, uint dwFlags, out IntPtr hPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

        [DllImport("kernel32.dll")]
        private static extern void ClosePseudoConsole(IntPtr hPC);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(IntPtr hFile, byte[] buffer,
            int nNumberOfBytesToRead, out int lpNumberOfBytesRead, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(IntPtr hFile, byte[] buffer,
            int nNumberOfBytesToWrite, out int lpNumberOfBytesWritten, IntPtr lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool InitializeProcThreadAttributeList(
            IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList,
            uint dwFlags, IntPtr attribute, IntPtr lpValue, IntPtr cbSize,
            IntPtr lpPreviousValue, IntPtr lpReturnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string lpApplicationName,
            StringBuilder lpCommandLine, IntPtr lpProcessAttributes, IntPtr lpThreadAttributes,
            bool bInheritHandles, uint dwCreationFlags, IntPtr lpEnvironment,
            string lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool PeekNamedPipe(IntPtr hNamedPipe, IntPtr lpBuffer,
            uint nBufferSize, IntPtr lpBytesRead, out uint lpTotalBytesAvail,
            IntPtr lpBytesLeftThisMessage);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr hModule, string lpProcName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);

        private const uint HANDLE_FLAG_INHERIT = 0x00000001;
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
        private const uint STARTF_USESTDHANDLES = 0x00000100;
        private const uint PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
        private const uint INFINITE = 0xFFFFFFFF;
        private const int S_OK = 0;

        // ------------------------------------------------------------------
        // State
        // ------------------------------------------------------------------
        public event Action<byte[]> Data;
        public event Action Exited;

        private IntPtr _hInWrite;      // parent writes keystrokes here
        private IntPtr _hOutRead;      // parent reads terminal output here
        private IntPtr _hInRead;       // ConPTY-side pipe ends; must stay open
        private IntPtr _hOutWrite;     // for the whole lifetime of the session
        private IntPtr _hPC;
        private IntPtr _hProcess;
        private Thread _reader;
        private volatile bool _stop;
        private bool _disposed;
        private int _exitCode = -1;

        public bool Running { get { return !_stop && _hProcess != IntPtr.Zero; } }
        public int ExitCode { get { return _exitCode; } }

        /// <summary>True when kernel32 exports the ConPTY entry points.</summary>
        public static bool IsSupported
        {
            get
            {
                try
                {
                    IntPtr k = GetModuleHandle("kernel32.dll");
                    return k != IntPtr.Zero &&
                           GetProcAddress(k, "CreatePseudoConsole") != IntPtr.Zero &&
                           GetProcAddress(k, "ResizePseudoConsole") != IntPtr.Zero;
                }
                catch { return false; }
            }
        }

        // ------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------

        /// <summary>Start the console program attached to a new pseudo console.</summary>
        public void Start(string exe, string arguments, int cols, int rows)
        {
            if (!IsSupported)
                throw new NotSupportedException("当前系统不支持 ConPTY，需要 Windows 10 1809 / Windows Server 2019 或更新版本。");
            if (cols < 20) cols = 20;
            if (rows < 5) rows = 5;

            // The child is created with bInheritHandles = FALSE: ConPTY receives
            // its endpoints through the startup attribute list, so the pipe
            // handles do not need to be inheritable (this is the documented
            // CreatePseudoConsole sample setup).
            SECURITY_ATTRIBUTES sa = new SECURITY_ATTRIBUTES();
            sa.nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES));
            sa.lpSecurityDescriptor = IntPtr.Zero;
            sa.bInheritHandle = false;

            if (!CreatePipe(out _hInRead, out _hInWrite, ref sa, 0))
                throw new Win32ExceptionText("CreatePipe(input) 失败", Marshal.GetLastWin32Error());
            if (!CreatePipe(out _hOutRead, out _hOutWrite, ref sa, 0))
                throw new Win32ExceptionText("CreatePipe(output) 失败", Marshal.GetLastWin32Error());

            COORD size = new COORD { X = (short)cols, Y = (short)rows };
            int hr = CreatePseudoConsole(size, _hInRead, _hOutWrite, 0, out _hPC);
            if (hr != S_OK)
            {
                throw new Win32ExceptionText("CreatePseudoConsole 失败 (HRESULT 0x" +
                    hr.ToString("X8") + ")", Marshal.GetLastWin32Error());
            }

            // The ConPTY-side pipe ends stay open until the child process has
            // attached; they are released immediately after CreateProcess below.

            IntPtr attrSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            IntPtr attrList = Marshal.AllocHGlobal(attrSize.ToInt32());
            PROCESS_INFORMATION pi = new PROCESS_INFORMATION();
            bool created = false;
            try
            {
                if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
                    throw new Win32ExceptionText("InitializeProcThreadAttributeList 失败",
                        Marshal.GetLastWin32Error());
                // The documented call passes the HPCON value itself as lpValue
                // (not a pointer to it) with cbSize = sizeof(HPCON). Passing a
                // pointer instead silently leaves the child on the parent console.
                if (!UpdateProcThreadAttribute(attrList, 0,
                        (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, _hPC,
                        (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                    throw new Win32ExceptionText("UpdateProcThreadAttribute 失败",
                        Marshal.GetLastWin32Error());

                STARTUPINFOEX si = new STARTUPINFOEX();
                si.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
                si.lpAttributeList = attrList;
                // Without explicit std handles the child (ssh.exe / cmd.exe) keeps
                // whatever stdout it inherits from the host process and writes its
                // text straight there; ConPTY then emits only control sequences.
                // Point stdin/stdout/stderr at the ConPTY pipe ends so all output
                // comes back through the pipe we read.
                si.StartupInfo.dwFlags = (int)STARTF_USESTDHANDLES;
                si.StartupInfo.hStdInput = _hInRead;
                si.StartupInfo.hStdOutput = _hOutWrite;
                si.StartupInfo.hStdError = _hOutWrite;

                // A null environment means "inherit the parent's". This deliberately
                // bypasses ProcessStartInfo.EnvironmentVariables, which throws on
                // corporate machines that define both HTTPS_PROXY and https_proxy.
                StringBuilder cmd = new StringBuilder();
                cmd.Append('\"').Append(exe).Append("\" ");
                if (!string.IsNullOrEmpty(arguments)) cmd.Append(arguments);
                created = CreateProcess(null, cmd, IntPtr.Zero, IntPtr.Zero, false,
                    EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, null, ref si, out pi);
                if (!created)
                    throw new Win32ExceptionText("CreateProcess 启动 ssh.exe 失败",
                        Marshal.GetLastWin32Error());
                _hProcess = pi.hProcess;
                if (pi.hThread != IntPtr.Zero) CloseHandle(pi.hThread);

                // Once the child has attached, release our copies of the
                // ConPTY-side pipe ends as the docs require. Closing the output
                // write end also lets ReadFile detect a broken channel when the
                // session ends.
                if (_hInRead != IntPtr.Zero) { CloseHandle(_hInRead); _hInRead = IntPtr.Zero; }
                if (_hOutWrite != IntPtr.Zero) { CloseHandle(_hOutWrite); _hOutWrite = IntPtr.Zero; }
            }
            finally
            {
                if (attrList != IntPtr.Zero)
                {
                    DeleteProcThreadAttributeList(attrList);
                    Marshal.FreeHGlobal(attrList);
                }
            }

            _stop = false;
            _reader = new Thread(ReadLoop);
            _reader.IsBackground = true;
            _reader.Name = "RemoteHub-ConPty-Reader";
            _reader.Start();
        }

        private void ReadLoop()
        {
            byte[] buffer = new byte[8192];
            DateTime lastData = DateTime.Now;
            while (!_stop)
            {
                uint avail;
                if (!PeekNamedPipe(_hOutRead, IntPtr.Zero, 0, IntPtr.Zero,
                        out avail, IntPtr.Zero)) break;

                if (avail > 0)
                {
                    int want = (int)Math.Min(avail, (uint)buffer.Length);
                    int read;
                    if (!ReadFile(_hOutRead, buffer, want, out read, IntPtr.Zero) || read <= 0) break;
                    byte[] chunk = new byte[read];
                    Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                    Action<byte[]> h = Data;
                    if (h != null)
                    {
                        try { h(chunk); }
                        catch { }
                    }
                    lastData = DateTime.Now;
                    continue;
                }

                // ConPTY keeps the output pipe open even after ssh.exe quits, so a
                // blocking ReadFile would never report EOF. Poll the process itself
                // and finish once it has exited and the last output has been drained.
                uint wait = WaitForSingleObject(_hProcess, 40);
                if (wait == 0 && DateTime.Now - lastData > TimeSpan.FromMilliseconds(400))
                    break;
                Thread.Sleep(15);
            }
            try
            {
                if (_hProcess != IntPtr.Zero)
                {
                    WaitForSingleObject(_hProcess, 1500);
                    uint code;
                    if (GetExitCodeProcess(_hProcess, out code)) _exitCode = (int)code;
                }
            }
            catch { }
            Action e = Exited;
            if (e != null)
            {
                try { e(); }
                catch { }
            }
        }

        /// <summary>Send raw bytes (keystrokes) to the pseudo console.</summary>
        public void Write(byte[] data)
        {
            if (data == null || data.Length == 0 || _disposed) return;
            if (_hInWrite == IntPtr.Zero || _stop) return;
            try
            {
                int written;
                WriteFile(_hInWrite, data, data.Length, out written, IntPtr.Zero);
            }
            catch { }
        }

        public void Write(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            Write(Encoding.UTF8.GetBytes(text));
        }

        /// <summary>Force-stop the child when an SFTP operation exceeds its timeout.</summary>
        public void Kill()
        {
            try { if (_hProcess != IntPtr.Zero) TerminateProcess(_hProcess, 1); }
            catch { }
        }

        /// <summary>Tell ConPTY about a new terminal size so full-screen apps redraw.</summary>
        public void Resize(int cols, int rows)
        {
            if (_hPC == IntPtr.Zero || _disposed) return;
            if (cols < 20) cols = 20;
            if (rows < 5) rows = 5;
            try
            {
                ResizePseudoConsole(_hPC, new COORD { X = (short)cols, Y = (short)rows });
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _stop = true;
            try { if (_hPC != IntPtr.Zero) ClosePseudoConsole(_hPC); }
            catch { }
            _hPC = IntPtr.Zero;
            // Closing the ConPTY-side write end makes the blocking ReadFile return
            // so the reader thread can finish and Join does not time out.
            if (_hOutWrite != IntPtr.Zero) { CloseHandle(_hOutWrite); _hOutWrite = IntPtr.Zero; }
            if (_hInRead != IntPtr.Zero) { CloseHandle(_hInRead); _hInRead = IntPtr.Zero; }
            try { if (_reader != null) _reader.Join(1500); }
            catch { }
            if (_hInWrite != IntPtr.Zero) { CloseHandle(_hInWrite); _hInWrite = IntPtr.Zero; }
            if (_hOutRead != IntPtr.Zero) { CloseHandle(_hOutRead); _hOutRead = IntPtr.Zero; }
            if (_hProcess != IntPtr.Zero) { CloseHandle(_hProcess); _hProcess = IntPtr.Zero; }
        }
    }

    /// <summary>Small helper so Win32 failures carry a readable message plus the native code.</summary>
    internal sealed class Win32ExceptionText : Exception
    {
        public int NativeError { get; private set; }
        public Win32ExceptionText(string message, int nativeError)
            : base(message + "（错误码 " + nativeError + "）")
        {
            NativeError = nativeError;
        }
    }

    /// <summary>
    /// End-to-end check of the pseudo console plumbing: launch an interactive
    /// cmd.exe inside ConPTY, inject a keystroke string, and verify its output
    /// comes back. This catches broken STARTUPINFOEX / handle-inheritance setups
    /// that would otherwise only show up as a blank terminal window.
    /// </summary>
    internal static class ConPtySelfTest
    {
        public static bool Run(out string report)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("RemoteHub ConPTY 终端链路自检  " + DateTime.Now.ToString("s"));
            sb.AppendLine();
            bool ok = true;

            sb.AppendLine("ConPTY API : " + (ConPty.IsSupported ? "可用" : "不可用"));
            if (!ConPty.IsSupported)
            {
                sb.AppendLine("[FAIL] 系统不支持 ConPTY");
                report = sb.ToString();
                return false;
            }

            string windir = Environment.GetEnvironmentVariable("WINDIR");
            if (string.IsNullOrEmpty(windir)) windir = @"C:\Windows";
            string cmd = Path.Combine(windir, "System32", "cmd.exe");
            sb.AppendLine("宿主程序   : " + cmd);
            if (!File.Exists(cmd))
            {
                sb.AppendLine("[FAIL] 找不到 cmd.exe");
                report = sb.ToString();
                return false;
            }

            ConPty p = new ConPty();
            StringBuilder recv = new StringBuilder();
            ManualResetEvent exited = new ManualResetEvent(false);
            p.Data += delegate(byte[] b)
            {
                lock (recv) recv.Append(Encoding.UTF8.GetString(b));
            };
            p.Exited += delegate { try { exited.Set(); } catch { } };

            try
            {
                p.Start(cmd, "/q /k", 80, 24);
                sb.AppendLine("启动 ConPTY : OK");
            }
            catch (Exception ex)
            {
                sb.AppendLine("[FAIL] 启动 ConPTY : " + ex);
                ok = false;
            }

            if (ok)
            {
                Thread.Sleep(700);
                p.Write("echo RH_INPUT_OK\r");
                DateTime until = DateTime.Now.AddSeconds(12);
                bool found = false;
                while (DateTime.Now < until)
                {
                    lock (recv)
                    {
                        if (recv.ToString().IndexOf("RH_INPUT_OK", StringComparison.Ordinal) >= 0)
                        { found = true; break; }
                    }
                    Thread.Sleep(120);
                }
                sb.AppendLine("读取输出   : " + (found ? "OK（收到提示符与回显）" : "FAIL（没有输出）"));
                if (!found) ok = false;
                sb.AppendLine("键盘写入   : " + (found ? "OK（echo 命令被执行并回显）" : "FAIL"));

                p.Write("exit\r");
                bool done = exited.WaitOne(6000);
                sb.AppendLine("进程退出   : " + (done ? "OK" : "超时"));

                string text;
                lock (recv) text = recv.ToString();
                sb.AppendLine("输出长度   : " + text.Length + " 字符");
                string clean = StripAnsi(text).Replace("\r", "");
                sb.AppendLine("--- 输出摘录 ---");
                sb.AppendLine(clean.Length > 700 ? clean.Substring(0, 700) : clean);
            }

            try { p.Dispose(); }
            catch { }

            sb.AppendLine();
            sb.AppendLine(ok ? "结果 : 通过" : "结果 : 失败");
            report = sb.ToString();
            return ok;
        }

        private static string StripAnsi(string s)
        {
            try
            {
                s = Regex.Replace(s, "\x1b\\[[0-9;?]*[ -/]*[@-~]", "");
                s = Regex.Replace(s, "\x1b\\][^\x07\x1b]*(\x07|\x1b\\\\)", "");
                s = Regex.Replace(s, "\x1b[@-Z\\\\-_]", "");
                return s;
            }
            catch { return s; }
        }
    }
}
