using System;
using System.IO;

/// <summary>
/// Tiny SSH_ASKPASS helper for RemoteHub. OpenSSH refuses to read a password from
/// stdin (it opens /dev/tty instead), so when sftp.exe is launched without a
/// console it asks this helper instead. The password lives in a short-lived file
/// that SshBackend deletes as soon as the sftp process exits.
///
/// Built as a separate console executable because the main program is /target:winexe
/// and has no stdout for OpenSSH to read.
/// </summary>
internal static class RemoteHubAskPass
{
    private static int Main(string[] args)
    {
        try
        {
            string file = Environment.GetEnvironmentVariable("REMOTEHUB_ASKPASS_FILE");
            if (!string.IsNullOrEmpty(file) && File.Exists(file))
            {
                string value = File.ReadAllText(file).TrimEnd('\r', '\n');
                Console.Out.Write(value + "\n");
                return 0;
            }
        }
        catch { }
        return 1;
    }
}
