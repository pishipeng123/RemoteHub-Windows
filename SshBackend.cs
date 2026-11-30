using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace RemoteHub
{
    internal sealed class SshEntry
    {
        public string Name = "";
        public bool IsDirectory;
        public bool IsLink;
        public long Size;
        public string TimeText = "";
        public string Permissions = "";
    }

    internal sealed class SshResult
    {
        public bool Ok;
        public string Output = "";
        public string Error = "";
        /// <summary>Absolute remote path reported by "pwd" (empty when unavailable).</summary>
        public string CurrentPath = "";
        public List<SshEntry> Entries = new List<SshEntry>();
    }

    /// <summary>
    /// SFTP transport for Linux hosts.
    ///
    /// Built on the OpenSSH client that ships with Windows 10/11
    /// (%WINDIR%\System32\OpenSSH\sftp.exe): no third-party DLL, no NuGet, no
    /// agent on the remote side, nothing installed beyond the Linux box's own
    /// sshd. A workbench opens ONE long-lived interactive sftp session in a
    /// ConPTY (see SshSession), so directory changes and transfers reuse a
    /// single login. The original short-lived "sftp -b" / askpass paths remain
    /// as fallbacks when ConPTY is unavailable or the session drops.
    /// </summary>
    internal sealed class SshBackend
    {
        private readonly ConnectionInfo _c;
        /// <summary>Optional long-lived interactive sftp session. When present,
        /// every operation reuses one login instead of starting a new process.</summary>
        private SshSession _session;
        /// <summary>Folder the sftp session starts in (the login folder). Learned
        /// from the first "pwd" and used to resolve relative paths.</summary>
        private string _basePath = "";
        public string LastError = "";

        public SshBackend(ConnectionInfo c) { _c = c; }

        // sftp's "ls -l" prints the date in the server's locale: "Nov 30 10:46"
        // on US builds and "30 Nov 10:46" on many European/Chinese builds.
        // Accept both orders, plus a 4-digit year for older entries.
        private static readonly Regex LsLine = new Regex(
            @"^([dlbcps-][rwxstST-]{9})\s+\d+\s+\S+\s+\S+\s+(\d+)\s+" +
            @"((?:[A-Za-z]{3}\s+\d{1,2}|\d{1,2}\s+[A-Za-z]{3})\s+(?:\d{4}|\d{1,2}:\d{2}))\s+(.+)$",
            RegexOptions.Compiled);

        /// <summary>Looks only in the system directory. Never trusts a random sftp.exe on PATH.</summary>
        public static string FindSftp()
        {
            try
            {
                string win = Environment.GetEnvironmentVariable("WINDIR");
                if (string.IsNullOrEmpty(win)) win = @"C:\Windows";
                string p = Path.Combine(win, "System32", "OpenSSH", "sftp.exe");
                return File.Exists(p) ? p : null;
            }
            catch { return null; }
        }

        public static string FindSsh()
        {
            try
            {
                string win = Environment.GetEnvironmentVariable("WINDIR");
                if (string.IsNullOrEmpty(win)) win = @"C:\Windows";
                string p = Path.Combine(win, "System32", "OpenSSH", "ssh.exe");
                return File.Exists(p) ? p : null;
            }
            catch { return null; }
        }

        public static bool IsAvailable { get { return FindSftp() != null; } }

        public static string MissingMessage
        {
            get
            {
                return "未找到系统 OpenSSH 客户端。SSH 文件管理需要 Windows 10 1809 / Windows 11 " +
                    "自带的 C:\\Windows\\System32\\OpenSSH\\sftp.exe（或 Windows Server 2019+）。\r\n" +
                    "Windows 7 请先安装微软官方 OpenSSH 客户端，或改用 RDP 主机。";
            }
        }

        // ------------------------------------------------------------------
        // Public operations
        // ------------------------------------------------------------------

        public SshResult List(string remoteDir)
        {
            string dir = Norm(remoteDir);
            List<string> cmds = new List<string>();
            // "pwd" resolves "." / "~" into a real absolute path, so the address bar
            // always shows where we actually are instead of a relative placeholder.
            cmds.Add("pwd");
            cmds.Add("ls -l " + Q(dir));
            SshResult r = Run(cmds, 25000);
            if (r.Ok)
            {
                // The session works in ONE folder for its whole life: "ls -l <path>"
                // lists another folder without moving there, and "pwd" keeps
                // answering with the folder the login started in. Taking that
                // answer as "the folder we are in" made every child row - and
                // every upload target - fall back to the login folder, so a file
                // dropped into a sub folder landed in the root instead.
                // The login folder is remembered once and used to turn the
                // requested path into the absolute path that was really listed.
                string pwd = ParsePwd(r.Output);
                if (!string.IsNullOrEmpty(pwd) && string.IsNullOrEmpty(_basePath))
                    _basePath = pwd;
                r.CurrentPath = ResolveRemotePath(dir);
                r.Entries = ParseListing(r.Output);
                // An interactive sftp keeps running after a bad path, so it exits
                // 0 with an empty listing plus "Can't ls: ... not found". Treat
                // that as a real failure instead of showing an empty folder.
                if (r.Entries.Count == 0 && ListingFailed(r.Output))
                {
                    r.Ok = false;
                    r.Error = "远程目录不存在或没有访问权限：" + remoteDir;
                }
            }
            else LastError = Explain(r);
            return r;
        }

        private static bool ListingFailed(string output)
        {
            if (string.IsNullOrEmpty(output)) return false;
            string low = output.ToLowerInvariant();
            return low.IndexOf("can't ls") >= 0 ||
                   low.IndexOf("couldn't ") >= 0 ||
                   low.IndexOf("no such file") >= 0 ||
                   low.IndexOf("not found") >= 0 ||
                   low.IndexOf("permission denied") >= 0;
        }

        private static string ParsePwd(string output)
        {
            if (string.IsNullOrEmpty(output)) return "";
            const string marker = "Remote working directory:";
            using (StringReader sr = new StringReader(output))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    int i = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (i >= 0) return line.Substring(i + marker.Length).Trim();
                }
            }
            return "";
        }

        public SshResult Upload(string[] localFiles, string remoteDir)
        {
            List<string> cmds = new List<string>();
            string dir = Norm(remoteDir);
            foreach (string root in localFiles)
            {
                if (File.Exists(root))
                {
                    // The sftp batch parser treats a backslash as an escape character
                    // even inside quotes. Windows accepts forward slashes just as well.
                    cmds.Add("put " + Q(root.Replace('\\', '/')) + " " +
                             Q(CombineRemote(dir, Path.GetFileName(root))));
                }
                else if (Directory.Exists(root))
                {
                    string leaf = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
                    AddTree(cmds, root, CombineRemote(dir, leaf));
                }
            }
            if (cmds.Count == 0) return Fail("没有可上传的文件或目录。");
            SshResult r = Run(cmds, 180000);
            if (!r.Ok) LastError = Explain(r);
            return r;
        }

        /// <summary>Expand a local directory into mkdir + put commands, preserving its shape.</summary>
        private static void AddTree(List<string> cmds, string localDir, string remoteSub)
        {
            // A leading '-' makes sftp batch mode ignore "directory already exists".
            cmds.Add("-mkdir " + Q(remoteSub));
            try
            {
                foreach (string f in Directory.GetFiles(localDir))
                    cmds.Add("put " + Q(f.Replace('\\', '/')) + " " +
                             Q(CombineRemote(remoteSub, Path.GetFileName(f))));
                foreach (string d in Directory.GetDirectories(localDir))
                    AddTree(cmds, d, CombineRemote(remoteSub, Path.GetFileName(d)));
            }
            catch { }
        }

        public SshResult Download(string[] remoteFiles, string localDir)
        {
            List<string> cmds = new List<string>();
            foreach (string f in remoteFiles)
            {
                cmds.Add("get " + Q(f) + " " +
                         Q(Path.Combine(localDir, RemoteNameFor(f)).Replace('\\', '/')));
            }
            if (cmds.Count == 0) return Fail("没有可下载的文件。");
            try { Directory.CreateDirectory(localDir); }
            catch (Exception ex) { return Fail("无法创建本机目录：" + ex.Message); }
            SshResult r = Run(cmds, 180000);
            if (!r.Ok) LastError = Explain(r);
            return r;
        }

        public SshResult MakeDir(string remoteDir)
        {
            SshResult r = Run(new List<string>(new string[] { "mkdir " + Q(Norm(remoteDir)) }), 25000);
            if (!r.Ok) LastError = Explain(r);
            return r;
        }

        public SshResult DeleteRemote(string[] entries, string remoteDir)
        {
            List<string> cmds = new List<string>();
            foreach (string e in entries)
            {
                bool isDir = e.EndsWith("/", StringComparison.Ordinal);
                string p = Norm(CombineRemote(remoteDir, e.TrimEnd('/')));
                cmds.Add(isDir ? "rmdir " + Q(p) : "rm " + Q(p));
            }
            if (cmds.Count == 0) return Fail("没有选中文件。");
            SshResult r = Run(cmds, 60000);
            if (!r.Ok) LastError = Explain(r);
            return r;
        }

        public SshResult Rename(string remoteDir, string oldName, string newName)
        {
            List<string> cmds = new List<string>();
            cmds.Add("rename " + Q(CombineRemote(remoteDir, oldName)) + " " +
                     Q(CombineRemote(remoteDir, newName)));
            SshResult r = Run(cmds, 25000);
            if (!r.Ok) LastError = Explain(r);
            return r;
        }

        /// <summary>Opens a native ssh.exe console window for interactive shell work.</summary>
        public bool OpenTerminal()
        {
            string ssh = FindSsh();
            if (ssh == null) return false;
            try
            {
                StringBuilder a = new StringBuilder();
                a.Append("-t -o StrictHostKeyChecking=accept-new -o ConnectTimeout=10 ");
                if (_c.Port > 0) a.Append("-p ").Append(_c.Port).Append(' ');
                if (!string.IsNullOrEmpty(_c.KeyFile)) a.Append("-i \"").Append(_c.KeyFile).Append("\" ");
                a.Append(Q(_c.SshTarget));
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/k \"" + ssh + "\" " + a.ToString());
                psi.UseShellExecute = true;
                Process.Start(psi);
                return true;
            }
            catch { return false; }
        }

        // ------------------------------------------------------------------
        // Process plumbing
        // ------------------------------------------------------------------

        private SshResult Run(List<string> commands, int timeoutMs)
        {
            // Reuse the live session when we have one. Directory changes, uploads
            // and downloads then cost one round trip instead of a full SSH
            // handshake + password prompt. A dead/timeout session returns null
            // so this call (and later ones) transparently fall back below.
            if (_session != null)
            {
                SshResult live = _session.Execute(commands, timeoutMs);
                if (live != null) return live;
                DropSession();
            }

            bool usePassword = !string.IsNullOrEmpty(_c.Password) &&
                               string.IsNullOrEmpty(_c.KeyFile);

            // Windows 10 19045 ships OpenSSH 8.1p1, which ignores SSH_ASKPASS,
            // and "sftp -b" implicitly forces BatchMode=yes, so it can never
            // show a password prompt. An *interactive* sftp inside a ConPTY has
            // a real console: we answer host-key / password prompts ourselves,
            // then feed the very same command list through stdin. Key / agent
            // hosts keep the original batch path completely untouched.
            if (usePassword && ConPty.IsSupported)
            {
                SshResult pty = RunInteractive(commands, timeoutMs);
                if (pty != null) return pty;   // null = PTY could not start, fall back
            }
            return RunBatch(commands, timeoutMs, usePassword);
        }

        /// <summary>Original sftp -b transport: used for key auth and as a fallback.</summary>
        private SshResult RunBatch(List<string> commands, int timeoutMs, bool usePassword)
        {
            SshResult r = new SshResult();
            string exe = FindSftp();
            if (exe == null) { r.Error = MissingMessage; return r; }

            string tempDir = TempDir();
            string id = Guid.NewGuid().ToString("N");
            string batch = Path.Combine(tempDir, "rh-" + id + ".txt");
            string passFile = null;

            try
            {
                File.WriteAllText(batch, string.Join("\n", commands.ToArray()) + "\n",
                    new UTF8Encoding(false));

                string helper = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                                             "RemoteHubAskPass.exe");
                if (usePassword && !File.Exists(helper))
                {
                    r.Error = "密码认证需要 RemoteHubAskPass.exe（应位于程序目录）。" +
                              "请重新解压完整绿色版，或改用密钥认证（推荐）。";
                    return r;
                }

                StringBuilder args = new StringBuilder();
                args.Append("-b ").Append(Q(batch.Replace('\\', '/'))).Append(' ');
                args.Append("-P ").Append(_c.Port > 0 ? _c.Port : 22).Append(' ');
                args.Append("-o StrictHostKeyChecking=accept-new ");
                args.Append("-o ConnectTimeout=10 ");
                args.Append("-o ServerAliveInterval=15 ");
                args.Append("-o NumberOfPasswordPrompts=1 ");

                string sftpArgs;
                if (usePassword)
                {
                    // OpenSSH reads the password from an askpass helper when it has no tty.
                    // The helper reads a short-lived file, so the plaintext never appears
                    // in any process environment.
                    passFile = Path.Combine(tempDir, "rh-" + id + ".pwd");
                    File.WriteAllText(passFile, _c.Password, new UTF8Encoding(false));
                    sftpArgs = args.ToString() +
                        "-o PreferredAuthentications=password,keyboard-interactive " +
                        "-o PubkeyAuthentication=no " + Q(_c.SshTarget);
                }
                else
                {
                    // Key / ssh-agent path: never prompt, fail fast instead of hanging.
                    sftpArgs = args.ToString() + "-o BatchMode=yes ";
                    if (!string.IsNullOrEmpty(_c.KeyFile))
                        sftpArgs += "-i " + Q(_c.KeyFile.Replace('\\', '/')) + " ";
                    sftpArgs += Q(_c.SshTarget);
                }

                ProcessStartInfo psi = new ProcessStartInfo(exe, sftpArgs);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                // Deliberately do NOT touch psi.Environment / EnvironmentVariables.
                // On .NET 4.x that case-insensitive dictionary throws "an item with
                // the same key has already been added" when the host process carries
                // both HTTPS_PROXY and https_proxy - a normal setup on proxied
                // corporate machines. We set the few SSH variables on our own process
                // instead, let the child inherit them, and restore right after CreateProcess.

                byte[] outBytes = null, errBytes = null;
                lock (EnvLock)
                {
                    Dictionary<string, string> saved = SaveSshEnv();
                    try
                    {
                        ApplySshEnv(usePassword, helper, passFile);
                        using (Process p = new Process())
                        {
                            p.StartInfo = psi;
                            p.Start();
                            Thread to = new Thread(delegate() { outBytes = ReadAll(p.StandardOutput.BaseStream); });
                            Thread te = new Thread(delegate() { errBytes = ReadAll(p.StandardError.BaseStream); });
                            to.IsBackground = true; te.IsBackground = true;
                            to.Start(); te.Start();

                            bool exited = p.WaitForExit(timeoutMs);
                            if (!exited)
                            {
                                try { p.Kill(); }
                                catch { }
                                r.Error = "操作超时（" + (timeoutMs / 1000) + " 秒），已终止。\r\n" +
                                    "常见原因：主机不可达、密码认证未被系统 OpenSSH 接受，或文件过大。";
                                return r;
                            }
                            to.Join(1500);
                            te.Join(1500);
                            r.Ok = p.ExitCode == 0;
                        }
                        r.Output = Decode(outBytes);
                        r.Error = r.Error + Decode(errBytes);
                        // sftp reports some failures on stdout with a zero exit code in batch mode.
                        if (r.Ok && LooksLikeFailure(r.Output, false)) { r.Ok = false; }
                    }
                    finally { RestoreSshEnv(saved); }
                }
                return r;
            }
            catch (Exception ex)
            {
                r.Error = "启动 sftp 失败：" + ex.Message;
                return r;
            }
            finally
            {
                TryDelete(batch);
                TryDelete(passFile);   // plaintext password must never survive the operation
            }
        }

        // ------------------------------------------------------------------
        // Interactive sftp inside ConPTY (password auth on old OpenSSH)
        // ------------------------------------------------------------------

        private const int MaxPtyBytes = 4 * 1024 * 1024;

        private static readonly Regex AnsiSeq = new Regex(
            @"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B[@-Z\\-_]",
            RegexOptions.Compiled);

        /// <summary>
        /// Run the same command list against an interactive sftp session that
        /// lives in a pseudo console. Returns null only when the PTY itself
        /// could not be created, so the caller can fall back to batch/askpass.
        /// The password never touches disk or the process environment: it is
        /// typed into the console input pipe in response to OpenSSH's prompt.
        /// </summary>
        private SshResult RunInteractive(List<string> commands, int timeoutMs)
        {
            string exe = FindSftp();
            if (exe == null) return null;   // let RunBatch report the missing client

            StringBuilder a = new StringBuilder();
            a.Append("-P ").Append(_c.Port > 0 ? _c.Port : 22).Append(' ');
            a.Append("-o StrictHostKeyChecking=accept-new ");
            a.Append("-o ConnectTimeout=10 ");
            a.Append("-o ServerAliveInterval=15 ");
            a.Append("-o NumberOfPasswordPrompts=1 ");
            a.Append("-o PreferredAuthentications=password,keyboard-interactive ");
            a.Append("-o PubkeyAuthentication=no ");
            a.Append(Q(_c.SshTarget));

            ConPty pty = new ConPty();
            try { pty.Start(exe, a.ToString(), 240, 50); }
            catch { try { pty.Dispose(); } catch { } return null; }

            MemoryStream buffer = new MemoryStream();
            object gate = new object();
            ManualResetEvent exited = new ManualResetEvent(false);
            PtyState st = new PtyState { Password = _c.Password ?? "", Commands = commands };

            pty.Exited += delegate { try { exited.Set(); } catch { } };
            pty.Data += delegate(byte[] chunk)
            {
                string tail;
                lock (gate)
                {
                    if (buffer.Length < MaxPtyBytes)
                        buffer.Write(chunk, 0, chunk.Length);
                    int len = (int)Math.Min(buffer.Length, 600);
                    tail = Decode(Slice(buffer.GetBuffer(),
                        (int)buffer.Length - len, len)).ToLowerInvariant();
                }

                if (!st.HostKeyAnswered && tail.IndexOf("(yes/no", StringComparison.Ordinal) >= 0)
                {
                    st.HostKeyAnswered = true;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(120);
                        try { pty.Write("yes\r"); } catch { }
                    });
                }
                // Match only the real prompt. "Permission denied (password,publickey)"
                // also contains the word "password" and must not trigger a write.
                if (!st.PasswordSent &&
                    (tail.IndexOf("password:", StringComparison.Ordinal) >= 0 ||
                     tail.IndexOf("'s password", StringComparison.Ordinal) >= 0 ||
                     tail.IndexOf("passphrase", StringComparison.Ordinal) >= 0 ||
                     tail.IndexOf("密码", StringComparison.Ordinal) >= 0))
                {
                    st.PasswordSent = true;
                    string pwd = st.Password;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(140);
                        try { pty.Write(pwd + "\r"); } catch { }
                    });
                }
                if (!st.CommandsSent && tail.IndexOf("sftp>", StringComparison.Ordinal) >= 0)
                {
                    st.CommandsSent = true;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(240);
                        try
                        {
                            foreach (string cmd in st.Commands)
                            {
                                // Batch mode prefixes a command with '-' to ignore
                                // its error. Interactive sftp does not need that;
                                // strip it so "-mkdir" is not read as a bad verb.
                                pty.Write((cmd.StartsWith("-") ? cmd.Substring(1) : cmd) + "\r");
                            }
                            Thread.Sleep(80);
                            pty.Write("bye\r");
                        }
                        catch { }
                    });
                }
            };

            SshResult r = new SshResult();
            bool finished = exited.WaitOne(timeoutMs);
            if (!finished)
            {
                r.Error = "操作超时（" + (timeoutMs / 1000) + " 秒），已终止。\r\n" +
                          "常见原因：主机不可达、密码错误，或传输文件过大。";
                try { pty.Kill(); } catch { }
                try { exited.WaitOne(1200); } catch { }
            }

            byte[] all;
            lock (gate) all = buffer.ToArray();
            r.Output = CleanPty(Decode(all));
            r.Ok = finished && pty.ExitCode == 0 &&
                   !LooksLikeFailure(r.Output, true);
            if (!r.Ok && string.IsNullOrEmpty(r.Error)) r.Error = r.Output;

            try { pty.Dispose(); } catch { }
            try { exited.Close(); } catch { }
            return r;
        }

        private sealed class PtyState
        {
            public string Password;
            public List<string> Commands;
            public volatile bool HostKeyAnswered;
            public volatile bool PasswordSent;
            public volatile bool CommandsSent;
        }

        // ------------------------------------------------------------------
        // Long-lived interactive session: one login, many operations
        // ------------------------------------------------------------------

        /// <summary>True while a reusable sftp session is alive. Directory changes
        /// and transfers then reuse it instead of re-authenticating.</summary>
        public bool HasSession { get { return _session != null && _session.Connected; } }

        /// <summary>
        /// Log in once and keep that interactive sftp session alive. Safe to call
        /// repeatedly. Returns false when ConPTY is unavailable or login fails;
        /// the caller then keeps using the original one-shot transports.
        /// </summary>
        public bool EnsureSession()
        {
            if (HasSession) return true;
            DropSession();
            if (!IsAvailable || !ConPty.IsSupported) return false;
            SshSession s = new SshSession(_c);
            try
            {
                if (!s.Start()) { s.Dispose(); return false; }
            }
            catch { try { s.Dispose(); } catch { } return false; }
            _session = s;
            return true;
        }

        /// <summary>Drop the live session (workbench closing, credentials changed,
        /// or the session died). Later calls fall back to one-shot mode.</summary>
        public void DropSession()
        {
            SshSession s = _session;
            _session = null;
            if (s != null) { try { s.Dispose(); } catch { } }
        }

        private sealed class SshSession : IDisposable
        {
            private readonly ConnectionInfo _c;
            private ConPty _pty;
            private readonly MemoryStream _buf = new MemoryStream();
            private readonly object _gate = new object();
            private volatile bool _connected;
            private volatile bool _dead;
            private volatile bool _disposed;
            private volatile bool _hostKeyAnswered;
            private volatile bool _passwordSent;

            public SshSession(ConnectionInfo c) { _c = c; }

            public bool Connected
            {
                get
                {
                    return _connected && !_dead && !_disposed &&
                           _pty != null && _pty.Running;
                }
            }

            public bool Start()
            {
                string exe = FindSftp();
                if (exe == null) return false;

                bool usePassword = !string.IsNullOrEmpty(_c.Password) &&
                                   string.IsNullOrEmpty(_c.KeyFile);
                StringBuilder a = new StringBuilder();
                a.Append("-P ").Append(_c.Port > 0 ? _c.Port : 22).Append(' ');
                a.Append("-o StrictHostKeyChecking=accept-new ");
                a.Append("-o ConnectTimeout=10 ");
                a.Append("-o ServerAliveInterval=30 ");
                a.Append("-o ServerAliveCountMax=3 ");
                a.Append("-o NumberOfPasswordPrompts=1 ");
                if (usePassword)
                {
                    a.Append("-o PreferredAuthentications=password,keyboard-interactive ");
                    a.Append("-o PubkeyAuthentication=no ");
                }
                else
                {
                    a.Append("-o BatchMode=yes ");
                    if (!string.IsNullOrEmpty(_c.KeyFile))
                        a.Append("-i ").Append(Q(_c.KeyFile.Replace('\\', '/'))).Append(' ');
                }
                a.Append(Q(_c.SshTarget));

                ConPty pty = new ConPty();
                try { pty.Start(exe, a.ToString(), 240, 50); }
                catch { try { pty.Dispose(); } catch { } return false; }
                _pty = pty;
                pty.Exited += delegate { _dead = true; };
                pty.Data += OnData;

                // The first "sftp>" prompt means authenticated and idle. A failed
                // login exits without ever printing one.
                DateTime until = DateTime.Now.AddSeconds(18);
                while (DateTime.Now < until && !_dead)
                {
                    string low;
                    lock (_gate) low = Decode(_buf.ToArray()).ToLowerInvariant();
                    if (low.IndexOf("sftp>", StringComparison.Ordinal) >= 0)
                    {
                        _connected = true;
                        return true;
                    }
                    Thread.Sleep(25);
                }
                _dead = true;
                return false;
            }

            private void OnData(byte[] chunk)
            {
                string tail;
                lock (_gate)
                {
                    if (_buf.Length < MaxPtyBytes) _buf.Write(chunk, 0, chunk.Length);
                    int len = (int)Math.Min(_buf.Length, 800);
                    tail = Decode(Slice(_buf.GetBuffer(), (int)_buf.Length - len, len))
                        .ToLowerInvariant();
                }

                if (!_hostKeyAnswered && tail.IndexOf("(yes/no", StringComparison.Ordinal) >= 0)
                {
                    _hostKeyAnswered = true;
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(60);
                        try { _pty.Write("yes\r"); } catch { }
                    });
                }
                // Match only the real prompt, never "Permission denied (password,...)".
                if (!_connected && !_passwordSent &&
                    (tail.IndexOf("password:", StringComparison.Ordinal) >= 0 ||
                     tail.IndexOf("'s password", StringComparison.Ordinal) >= 0 ||
                     tail.IndexOf("passphrase", StringComparison.Ordinal) >= 0 ||
                     tail.IndexOf("密码", StringComparison.Ordinal) >= 0))
                {
                    _passwordSent = true;
                    string pwd = _c.Password ?? "";
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(70);
                        try { _pty.Write(pwd + "\r"); } catch { }
                    });
                }
            }

            /// <summary>
            /// Run one command group over the existing session. A unique local
            /// echo is the end marker: sftp prints "sftp> " without a newline and
            /// echoes our keystrokes, so counting prompts is unreliable, whereas
            /// `!echo TOKEN` produces one standalone line we can split on.
            /// Returns null when the session died / timed out (caller falls back).
            /// </summary>
            public SshResult Execute(List<string> commands, int timeoutMs)
            {
                if (!Connected) return null;
                string tok = "RHEND_" + Guid.NewGuid().ToString("N").Substring(0, 12)
                    .ToUpperInvariant();

                // Each group starts from a clean buffer, so a long-lived session
                // never accumulates megabytes of old listings.
                lock (_gate) _buf.SetLength(0);

                try
                {
                    foreach (string cmd in commands)
                        _pty.Write((cmd.StartsWith("-") ? cmd.Substring(1) : cmd) + "\r");
                    _pty.Write("!echo " + tok + "\r");
                }
                catch { _dead = true; return null; }

                string raw = "";
                bool found = false;
                DateTime until = DateTime.Now.AddMilliseconds(timeoutMs);
                while (DateTime.Now < until)
                {
                    lock (_gate)
                        raw = Decode(Slice(_buf.GetBuffer(), 0, (int)_buf.Length));
                    int i = raw.IndexOf("\n" + tok, StringComparison.Ordinal);
                    if (i < 0) i = raw.IndexOf("\r" + tok, StringComparison.Ordinal);
                    if (i >= 0) { raw = raw.Substring(0, i); found = true; break; }
                    if (_dead) break;
                    Thread.Sleep(15);
                }

                if (!found)
                {
                    _dead = true;
                    try { _pty.Kill(); } catch { }
                    return null;
                }

                SshResult r = new SshResult();
                r.Output = CleanPty(raw);
                r.Ok = !_dead && !LooksLikeFailure(r.Output, true);
                if (!r.Ok && string.IsNullOrEmpty(r.Error)) r.Error = r.Output;
                return r;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _connected = false;
                _dead = true;
                ConPty pty = _pty;
                _pty = null;
                if (pty != null)
                {
                    try { pty.Data -= OnData; } catch { }
                    try { pty.Write("bye\r"); } catch { }
                    Thread.Sleep(80);
                    try { pty.Kill(); } catch { }
                    try { pty.Dispose(); } catch { }
                }
                lock (_gate) { try { _buf.Dispose(); } catch { } }
            }
        }

        private static byte[] Slice(byte[] src, int offset, int count)
        {
            if (src == null || count <= 0) return new byte[0];
            if (offset < 0) offset = 0;
            if (offset + count > src.Length) count = src.Length - offset;
            if (count <= 0) return new byte[0];
            byte[] b = new byte[count];
            Buffer.BlockCopy(src, offset, b, 0, count);
            return b;
        }

        /// <summary>ConPTY output carries CR progress updates, CSI sequences and
        /// echoed prompts. Normalise it into plain lines the batch parsers expect.</summary>
        private static string CleanPty(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = AnsiSeq.Replace(s, "");
            StringBuilder sb = new StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (ch == '\r')
                {
                    if (sb.Length == 0 || sb[sb.Length - 1] != '\n') sb.Append('\n');
                    continue;
                }
                if (ch == '\n') { sb.Append('\n'); continue; }
                if (ch < ' ' && ch != '\t') continue;
                sb.Append(ch);
            }
            return sb.ToString();
        }

        // The four SSH_ASKPASS variables are process-wide. Serialise the short
        // window in which they are set, so one transfer cannot leak its password
        // file path into another one that starts at the same time.
        private static readonly object EnvLock = new object();
        private static readonly string[] SshEnvNames = new string[]
        {
            "SSH_ASKPASS", "DISPLAY", "SSH_ASKPASS_REQUIRE", "REMOTEHUB_ASKPASS_FILE"
        };

        private static Dictionary<string, string> SaveSshEnv()
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (string n in SshEnvNames)
            {
                try { d[n] = Environment.GetEnvironmentVariable(n); }
                catch { d[n] = null; }
            }
            return d;
        }

        private static void ApplySshEnv(bool usePassword, string helper, string passFile)
        {
            SetSshEnv("SSH_ASKPASS_REQUIRE", usePassword ? "force" : "never");
            SetSshEnv("SSH_ASKPASS", usePassword ? helper : null);
            SetSshEnv("DISPLAY", usePassword ? ":0" : null);
            SetSshEnv("REMOTEHUB_ASKPASS_FILE", usePassword ? passFile : null);
        }

        private static void RestoreSshEnv(Dictionary<string, string> saved)
        {
            foreach (KeyValuePair<string, string> kv in saved) SetSshEnv(kv.Key, kv.Value);
        }

        private static void SetSshEnv(string name, string value)
        {
            try { Environment.SetEnvironmentVariable(name, value); }
            catch { }
        }

        /// <summary>
        /// In interactive mode only connection/authentication-level failures are
        /// fatal: a benign "Couldn't create directory" for an already existing
        /// folder must not turn a successful transfer into an error.
        /// </summary>
        private static bool LooksLikeFailure(string s, bool interactive)
        {
            if (string.IsNullOrEmpty(s)) return false;
            string low = s.ToLowerInvariant();
            if (low.IndexOf("permission denied") >= 0 ||
                low.IndexOf("authentication failed") >= 0 ||
                low.IndexOf("no such host") >= 0 ||
                low.IndexOf("host key verification failed") >= 0 ||
                low.IndexOf("remote host identification has changed") >= 0 ||
                low.IndexOf("connection refused") >= 0 ||
                low.IndexOf("connection timed out") >= 0 ||
                low.IndexOf("operation timed out") >= 0)
                return true;
            if (interactive) return false;
            return low.IndexOf("no such file") >= 0 ||
                   low.IndexOf("couldn't ") >= 0 ||
                   low.IndexOf("file not found") >= 0;
        }

        private static byte[] ReadAll(Stream s)
        {
            try
            {
                using (MemoryStream ms = new MemoryStream())
                {
                    byte[] buf = new byte[8192];
                    int n;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n);
                    return ms.ToArray();
                }
            }
            catch { return null; }
        }

        /// <summary>
        /// Windows OpenSSH may emit UTF-8 or the local ANSI code page depending on the
        /// build. Decode as UTF-8 first, fall back to the system code page (GBK on
        /// Chinese Windows) when replacement characters show up, so Chinese file
        /// names do not turn into question marks.
        /// </summary>
        private static string Decode(byte[] b)
        {
            if (b == null || b.Length == 0) return "";
            string u = Encoding.UTF8.GetString(b);
            if (u.IndexOf('\uFFFD') < 0) return u;
            string d = Encoding.Default.GetString(b);
            return d.IndexOf('\uFFFD') < 0 ? d : u;
        }

        private static List<SshEntry> ParseListing(string output)
        {
            List<SshEntry> list = new List<SshEntry>();
            if (string.IsNullOrEmpty(output)) return list;
            using (StringReader sr = new StringReader(output))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    line = line.TrimEnd('\r', '\n').Trim();
                    if (line.Length == 0) continue;
                    // sftp batch mode echoes the command or prints "sftp>" on some builds.
                    if (line.StartsWith("sftp>") || line.StartsWith("Connected to") ||
                        line.StartsWith("Changing to") ||
                        line.StartsWith("Remote working directory:", StringComparison.OrdinalIgnoreCase))
                        continue;
                    Match m = LsLine.Match(line);
                    if (!m.Success) continue;
                    string perms = m.Groups[1].Value;
                    string name = m.Groups[4].Value.Trim();
                    if (name == "." || name == "..") continue;
                    SshEntry e = new SshEntry();
                    e.Permissions = perms;
                    e.IsDirectory = perms[0] == 'd';
                    e.IsLink = perms[0] == 'l';
                    long size;
                    long.TryParse(m.Groups[2].Value, out size);
                    e.Size = size;
                    e.TimeText = m.Groups[3].Value;
                    // Symbolic links are rendered as "name -> target"; keep the link name.
                    int arrow = name.IndexOf(" -> ");
                    if (arrow > 0 && e.IsLink) name = name.Substring(0, arrow);
                    e.Name = name;
                    list.Add(e);
                }
            }
            list.Sort(delegate(SshEntry a, SshEntry b)
            {
                if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;
                return string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            });
            return list;
        }

        private string Explain(SshResult r)
        {
            string t = ((r.Error ?? "") + "\n" + (r.Output ?? "")).ToLowerInvariant();
            if (t.IndexOf("permission denied") >= 0 || t.IndexOf("authentication failed") >= 0)
            {
                string hint = "";
                if (!string.IsNullOrEmpty(_c.Password) && string.IsNullOrEmpty(_c.KeyFile))
                    hint = "\r\n\r\n请确认台账里的用户名与密码。也可以在旁边的终端里用同一账号\r\n" +
                           "登录一次，验证账号是否被锁定、服务端是否允许密码认证；\r\n" +
                           "若改用密钥，点「帮助」可复制公钥部署命令。";
                return "认证失败：密码或私钥不正确，或该账号无权访问此目录。" + hint;
            }
            if (t.IndexOf("host key verification failed") >= 0 ||
                t.IndexOf("remote host identification has changed") >= 0)
                return "主机密钥校验失败：服务器指纹已变化，请检查 %USERPROFILE%\\.ssh\\known_hosts。";
            if (t.IndexOf("connection refused") >= 0)
                return "主机拒绝连接：确认 Linux 上 sshd 正在运行、端口 " + _c.Port +
                       " 是否正确、防火墙是否放行。";
            if (t.IndexOf("connection timed out") >= 0 || t.IndexOf("operation timed out") >= 0 ||
                t.IndexOf("操作超时") >= 0)
                return "连接超时：检查网络、路由与防火墙规则。";
            if (t.IndexOf("could not resolve hostname") >= 0 || t.IndexOf("no such host") >= 0)
                return "无法解析主机名：请检查 IP / DNS 配置。";
            if (t.IndexOf("no such file") >= 0 || t.IndexOf("not found") >= 0)
                return "远程路径不存在，或当前账号没有访问权限。";
            if (t.IndexOf("no such file or directory") >= 0)
                return "远程目录不存在。";
            string msg = ((r.Error ?? "").Trim() + " " + (r.Output ?? "").Trim()).Trim();
            if (msg.Length > 600) msg = msg.Substring(0, 600) + " ...";
            return string.IsNullOrEmpty(msg) ? "sftp 返回失败状态。" : msg;
        }

        private static SshResult Fail(string message)
        {
            SshResult r = new SshResult();
            r.Error = message;
            return r;
        }

        // ------------------------------------------------------------------
        // Path helpers
        // ------------------------------------------------------------------

        private static string Norm(string p)
        {
            if (string.IsNullOrEmpty(p)) return "/";
            return p.Replace('\\', '/');
        }

        public static string CombineRemote(string dir, string name)
        {
            string d = Norm(dir);
            if (d == "/") return "/" + name;
            return d.TrimEnd('/') + "/" + name;
        }

        /// <summary>
        /// Turn a requested path into the absolute remote path it points at.
        /// Absolute input is kept (with "." / ".." collapsed), relative input is
        /// resolved against the folder the sftp session starts in - exactly the
        /// folder the server itself uses to resolve a relative "ls" argument.
        /// </summary>
        public string ResolveRemotePath(string input)
        {
            string p = Norm(input);
            if (p.Length == 0) p = ".";
            if (p == "~") return string.IsNullOrEmpty(_basePath) ? p : _basePath;
            if (p.StartsWith("~/"))
                return string.IsNullOrEmpty(_basePath)
                    ? p
                    : NormalizeRemote(CombineRemote(_basePath, p.Substring(2)));
            if (p.StartsWith("/")) return NormalizeRemote(p);
            if (string.IsNullOrEmpty(_basePath)) return p;
            return NormalizeRemote(CombineRemote(_basePath, p));
        }

        /// <summary>Collapse "." and ".." segments of an absolute remote path.</summary>
        public static string NormalizeRemote(string path)
        {
            string p = Norm(path);
            if (!p.StartsWith("/")) p = "/" + p;
            string[] parts = p.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            List<string> stack = new List<string>();
            foreach (string s in parts)
            {
                if (s == ".") continue;
                if (s == "..")
                {
                    if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                stack.Add(s);
            }
            if (stack.Count == 0) return "/";
            return "/" + string.Join("/", stack.ToArray());
        }

        public static string ParentRemote(string dir)
        {
            string d = Norm(dir).TrimEnd('/');
            if (d.Length == 0) return "/";
            int i = d.LastIndexOf('/');
            return i <= 0 ? "/" : d.Substring(0, i);
        }

        public static string RemoteNameFor(string remotePath)
        {
            string p = Norm(remotePath).TrimEnd('/');
            int i = p.LastIndexOf('/');
            return i >= 0 ? p.Substring(i + 1) : p;
        }

        /// <summary>Quote one argument for the sftp batch parser.</summary>
        private static string Q(string s)
        {
            string v = (s ?? "").Replace('"', '\'');
            return "\"" + v + "\"";
        }

        private static string TempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "RemoteHub-Ssh");
            try { Directory.CreateDirectory(d); }
            catch { }
            return d;
        }

        private static void TryDelete(string p)
        {
            if (string.IsNullOrEmpty(p)) return;
            try { if (File.Exists(p)) File.Delete(p); }
            catch { }
        }
    }

    /// <summary>
    /// End-to-end SFTP self test, driven by environment variables so it can be
    /// pointed at any throw-away SSH server:
    ///   RH_SSH_HOST / RH_SSH_PORT / RH_SSH_USER / RH_SSH_PASSWORD / RH_SSH_REMOTE
    /// Run with: RemoteHub.exe --sshtest   (writes sshtest.log, exit code 0 = pass)
    /// </summary>
    internal static class SshSelfTest
    {
        public static bool Run(out string report)
        {
            StringBuilder sb = new StringBuilder();
            bool ok = true;
            string host = Env("RH_SSH_HOST");
            int port;
            if (!int.TryParse(Env("RH_SSH_PORT"), out port) || port <= 0) port = 22;
            string user = Env("RH_SSH_USER");
            string pwd = Env("RH_SSH_PASSWORD");
            string remote = Env("RH_SSH_REMOTE");
            if (string.IsNullOrEmpty(remote)) remote = ".";

            sb.AppendLine("RemoteHub SSH / SFTP 自检");
            sb.AppendLine("时间   : " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("sftp   : " + (SshBackend.FindSftp() ?? "未找到"));
            sb.AppendLine("ssh    : " + (SshBackend.FindSsh() ?? "未找到"));
            string helper = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "RemoteHubAskPass.exe");
            sb.AppendLine("askpass: " + (File.Exists(helper) ? helper : "缺失"));
            sb.AppendLine("目标   : " + user + "@" + host + ":" + port + "  目录 " + remote);
            sb.AppendLine();

            if (!SshBackend.IsAvailable)
            {
                sb.AppendLine("失败: " + SshBackend.MissingMessage);
                report = sb.ToString();
                return false;
            }
            if (string.IsNullOrEmpty(host) || string.IsNullOrEmpty(user))
            {
                sb.AppendLine("失败: 需要设置环境变量 RH_SSH_HOST 与 RH_SSH_USER。");
                report = sb.ToString();
                return false;
            }

            ConnectionInfo c = new ConnectionInfo();
            c.Protocol = "SSH";
            c.Host = host;
            c.Port = port;
            c.UserName = user;
            c.Password = pwd;
            c.KeyFile = Env("RH_SSH_KEY");   // optional: exercise key / BatchMode path
            SshBackend ssh = new SshBackend(c);

            // Exercise the same long-lived session the workbench uses. Set
            // RH_SSH_NOSESSION=1 to compare against the original one-shot path.
            bool useSession = Env("RH_SSH_NOSESSION") != "1";
            if (useSession) ssh.EnsureSession();
            sb.AppendLine("会话   : " + (useSession
                ? (ssh.HasSession ? "常驻交互式 sftp（一次登录，多操作复用）" : "建立失败，已回退一次性路径")
                : "一次性路径（RH_SSH_NOSESSION=1）"));
            sb.AppendLine();

            SshResult list = ssh.List(remote);
            sb.AppendLine("[1] 列目录");
            sb.AppendLine("  Ok=" + list.Ok + "  CurrentPath=" + list.CurrentPath +
                          "  条目=" + list.Entries.Count);
            if (!string.IsNullOrEmpty(list.Output)) sb.AppendLine("  stdout: " + OneLine(list.Output));
            if (!string.IsNullOrEmpty(list.Error)) sb.AppendLine("  stderr: " + OneLine(list.Error));
            if (!list.Ok) { ok = false; sb.AppendLine("  错误: " + ssh.LastError); }
            else
                foreach (SshEntry e in list.Entries)
                    sb.AppendLine("  " + (e.IsDirectory ? "D " : "- ") + e.Name + "  " + e.Size);

            string work = Path.Combine(Path.GetTempPath(), "RemoteHub-SshTest");
            try { Directory.CreateDirectory(work); }
            catch { }
            string leaf = "rh-selftest-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt";
            string localFile = Path.Combine(work, leaf);
            string content = "RemoteHub SSH self-test " + DateTime.Now.ToString("o");
            try { File.WriteAllText(localFile, content, new UTF8Encoding(false)); }
            catch (Exception ex) { sb.AppendLine("创建测试文件失败：" + ex.Message); ok = false; }

            string baseDir = string.IsNullOrEmpty(list.CurrentPath) ? remote : list.CurrentPath;
            string remoteFile = SshBackend.CombineRemote(baseDir, leaf);

            SshResult up = ssh.Upload(new string[] { localFile }, baseDir);
            sb.AppendLine();
            sb.AppendLine("[2] 上传 " + leaf);
            sb.AppendLine("  Ok=" + up.Ok + "  " + OneLine(up.Output + " " + up.Error));
            if (!up.Ok) { ok = false; sb.AppendLine("  错误: " + ssh.LastError); }

            SshResult verify = ssh.List(remote);
            bool found = false;
            foreach (SshEntry e in verify.Entries) if (e.Name == leaf) found = true;
            sb.AppendLine();
            sb.AppendLine("[3] 上传后远程可见 = " + found);
            if (!found) ok = false;

            string downDir = Path.Combine(work, "down");
            SshResult down = ssh.Download(new string[] { remoteFile }, downDir);
            string downFile = Path.Combine(downDir, leaf);
            bool same = false;
            try { same = File.Exists(downFile) && File.ReadAllText(downFile) == content; }
            catch { }
            sb.AppendLine();
            sb.AppendLine("[4] 下载并比对内容 = " + same);
            sb.AppendLine("  Ok=" + down.Ok + "  " + OneLine(down.Output + " " + down.Error));
            if (!down.Ok || !same) ok = false;

            SshResult del = ssh.DeleteRemote(new string[] { leaf }, remote);
            sb.AppendLine();
            sb.AppendLine("[5] 清理远程测试文件 = " + del.Ok);
            if (!del.Ok) sb.AppendLine("  " + OneLine(del.Output + " " + del.Error));

            // Older runs could leave their test file behind when the path
            // bookkeeping was wrong. Remove every rh-selftest-* file in the
            // folder we tested in, so a self test never leaves a mess.
            SshResult cleanList = ssh.List(baseDir);
            List<string> leftovers = new List<string>();
            foreach (SshEntry e in cleanList.Entries)
                if (e.Name.StartsWith("rh-selftest-", StringComparison.OrdinalIgnoreCase))
                    leftovers.Add(e.Name);
            if (leftovers.Count > 0)
            {
                SshResult clean = ssh.DeleteRemote(leftovers.ToArray(), baseDir);
                sb.AppendLine("  清理历史残留 " + leftovers.Count + " 个 = " + clean.Ok);
                if (!clean.Ok) ok = false;
            }

            // [6] Repeated listings simulate double-clicking through folders.
            // With a live session each one is a single round trip, not a new
            // SSH handshake + password prompt.
            sb.AppendLine();
            sb.AppendLine("[6] 连续列目录（模拟双击文件夹，不应重新连接）");
            for (int i = 1; i <= 3; i++)
            {
                Stopwatch sw = Stopwatch.StartNew();
                SshResult again = ssh.List(remote);
                sw.Stop();
                sb.AppendLine("  第 " + i + " 次: Ok=" + again.Ok +
                              "  条目=" + again.Entries.Count +
                              "  耗时=" + sw.ElapsedMilliseconds + " ms" +
                              "  会话=" + ssh.HasSession);
                if (!again.Ok) ok = false;
            }

            // [7] Walk down into sub folders the way a double click does.
            // Every step must report the folder that was really opened, and a
            // file uploaded there must stay there - not fall back to the login
            // folder.
            sb.AppendLine();
            sb.AppendLine("[7] 逐级进入子目录（模拟双击文件夹）");
            string cur = string.IsNullOrEmpty(list.CurrentPath) ? remote : list.CurrentPath;
            string deepest = cur;
            for (int level = 1; level <= 2; level++)
            {
                SshResult step = ssh.List(cur);
                if (!step.Ok)
                {
                    ok = false;
                    sb.AppendLine("  第 " + level + " 层读取失败: " + cur);
                    break;
                }
                SshEntry sub = null;
                foreach (SshEntry e in step.Entries) if (e.IsDirectory) { sub = e; break; }
                if (sub == null)
                {
                    sb.AppendLine("  第 " + level + " 层 " + cur + " 下没有子目录，跳过");
                    break;
                }
                string next = SshBackend.CombineRemote(step.CurrentPath, sub.Name);
                SshResult inside = ssh.List(next);
                bool pathOk = inside.Ok &&
                              string.Equals(inside.CurrentPath, next, StringComparison.Ordinal);
                sb.AppendLine("  " + cur + " -> " + next +
                              "  CurrentPath=" + inside.CurrentPath +
                              "  条目=" + inside.Entries.Count +
                              (pathOk ? "  OK" : "  失败：路径没有跟随"));
                if (!pathOk) ok = false;
                cur = next;
                deepest = next;
            }

            // Upload into the folder we ended up in and make sure it is listed
            // there - and not in the folder we came from.
            if (deepest != baseDir && File.Exists(localFile))
            {
                SshResult deepUp = ssh.Upload(new string[] { localFile }, deepest);
                SshResult deepList = ssh.List(deepest);
                bool deepFound = false;
                foreach (SshEntry e in deepList.Entries) if (e.Name == leaf) deepFound = true;
                SshResult rootList = ssh.List(baseDir);
                bool leakedToRoot = false;
                foreach (SshEntry e in rootList.Entries)
                    if (e.Name == leaf && baseDir != deepest) leakedToRoot = true;
                sb.AppendLine("  上传到二级目录 " + deepest +
                              ": Ok=" + deepUp.Ok + "  该目录可见=" + deepFound +
                              "  误落根目录=" + leakedToRoot);
                if (!deepUp.Ok || !deepFound || leakedToRoot) ok = false;
                ssh.DeleteRemote(new string[] { leaf }, deepest);
            }

            ssh.DropSession();
            sb.AppendLine();
            sb.AppendLine("结果: " + (ok ? "全部通过" : "存在失败项"));
            report = sb.ToString();
            return ok;
        }

        private static string Env(string name)
        {
            try { return Environment.GetEnvironmentVariable(name) ?? ""; }
            catch { return ""; }
        }

        private static string OneLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string v = s.Replace("\r", " ").Replace("\n", " | ").Trim();
            return v.Length > 700 ? v.Substring(0, 700) + " ..." : v;
        }
    }
}
