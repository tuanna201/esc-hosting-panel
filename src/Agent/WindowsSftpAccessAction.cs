using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Esc.Panel.Core;

namespace Esc.Panel.Agent;

internal static class WindowsSftpAccessAction
{
    internal sealed record Profile(Guid AccessId, string Protocol, string LoginName, string? SshPublicKey, bool Enabled);

    private const uint UF_SCRIPT = 0x0001;
    private const uint UF_ACCOUNTDISABLE = 0x0002;
    private const uint UF_NORMAL_ACCOUNT = 0x0200;
    private const uint UF_DONT_EXPIRE_PASSWD = 0x10000;
    private const uint USER_PRIV_USER = 1;
    private const int NERR_Success = 0;
    private const int NERR_UserNotFound = 2221;
    private const int ERROR_USER_EXISTS = 2224;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1
    {
        public string usri1_name;
        public string usri1_password;
        public uint usri1_password_age;
        public uint usri1_priv;
        public string? usri1_home_dir;
        public string? usri1_comment;
        public uint usri1_flags;
        public string? usri1_script_path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_INFO_1008 { public uint usri1008_flags; }

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserAdd(string? servername, int level, ref USER_INFO_1 buf, out uint parm_err);

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserGetInfo(string? servername, string username, int level, out IntPtr bufptr);

    [DllImport("Netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserDel(string? servername, string username);

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? servername, string username, int level, ref USER_INFO_1008 buf, out uint parm_err);

    internal static void Apply(Guid siteId, string privateRoot, string documentRoot, IReadOnlyList<Profile> profiles)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_SFTP", "SFTP");
        if (siteId == Guid.Empty || profiles is null || profiles.Count > 2) throw new ArgumentException("Invalid transfer profiles.");
        var sftp = profiles.SingleOrDefault(x => x.Protocol == "sftp");
        if (profiles.Any(x => x.Protocol == "ftp" && x.Enabled))
            throw new InvalidOperationException("FTP execution is not enabled.");
        if (sftp is null) return;
        if (!ValidLogin(sftp.LoginName)) throw new ArgumentException("Invalid SFTP login.");
        if (sftp.Enabled && !ValidKey(sftp.SshPublicKey)) throw new ArgumentException("Invalid SFTP public key.");

        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), IisPoolCreateStep.PoolName(siteId));
        var contentRoot = ResolveDocumentRoot(siteRoot, documentRoot);
        if (string.Equals(siteRoot.TrimEnd(Path.DirectorySeparatorChar), contentRoot.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SFTP requires a document root below the site root, for example httpdocs.");

        var configPath = RequiredSafeFile(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_SSHD_CONFIG", "ESC_AGENT_LAB_SSHD_CONFIG"));
        var sshdExe = RequiredSafeFile(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_SSHD_EXE", "ESC_AGENT_LAB_SSHD_EXE"));
        var keyRoot = RequiredSafeDirectory(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_SFTP_KEYS_ROOT", "ESC_AGENT_LAB_SFTP_KEYS_ROOT"));
        var identityRoot = Path.Combine(Path.GetFullPath(privateRoot), ".esc-identities");
        Directory.CreateDirectory(identityRoot);
        EnsureNoReparse(new DirectoryInfo(identityRoot));

        var marker = Path.Combine(identityRoot, sftp.LoginName + ".sftp");
        if (sftp.Enabled)
        {
            var command = BuildSftpCommand(sshdExe, documentRoot);
            EnsureEscUser(sftp.LoginName, marker, siteId);
            ApplyDocumentAcl(contentRoot, sftp.LoginName, enabled: true);
            var keyFile = WriteAuthorizedKey(keyRoot, sftp.LoginName, sftp.SshPublicKey!);
            UpdateSshdConfig(configPath, sshdExe, sftp.LoginName, siteRoot, command, keyFile);
            SetUserEnabled(sftp.LoginName, true);
        }
        else
        {
            if (File.Exists(marker))
            {
                UpdateSshdConfig(configPath, sshdExe, sftp.LoginName, siteRoot, null, null);
                var keyFile = Path.Combine(keyRoot, sftp.LoginName);
                if (File.Exists(keyFile) && (File.GetAttributes(keyFile) & FileAttributes.ReparsePoint) == 0) File.Delete(keyFile);
                ApplyDocumentAcl(contentRoot, sftp.LoginName, enabled: false);
                SetUserEnabled(sftp.LoginName, false);
            }
        }
    }

    /// <summary>
    /// Subscription data deletion: removes the sshd block, key file and Windows account of one SFTP login. Only when the
    /// marker file proves the account belongs to exactly this website; anything else is refused untouched.
    /// </summary>
    internal static string Remove(Guid siteId, string siteParent, string login)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_SFTP", "SFTP");
        if (siteId == Guid.Empty || !ValidLogin(login)) throw new PurgeRefusedException("bad_login");
        var marker = Path.Combine(Path.GetFullPath(siteParent), ".esc-identities", login + ".sftp");
        var hasMarker = File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0;
        var ours = hasMarker && string.Equals(File.ReadAllText(marker).Trim(), siteId.ToString("D"), StringComparison.OrdinalIgnoreCase);
        var exists = UserExists(login);
        if (!exists && !ours) return PurgeItemReport.Absent;
        if (exists && !ours) throw new PurgeRefusedException("unmanaged_account");

        var configPath = RequiredSafeFile(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_SSHD_CONFIG", "ESC_AGENT_LAB_SSHD_CONFIG"));
        var sshdExe = RequiredSafeFile(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_SSHD_EXE", "ESC_AGENT_LAB_SSHD_EXE"));
        var keyRoot = RequiredSafeDirectory(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_SFTP_KEYS_ROOT", "ESC_AGENT_LAB_SFTP_KEYS_ROOT"));
        if (File.ReadAllText(configPath).Contains("# BEGIN ESC-HOSTING-SFTP " + login, StringComparison.Ordinal))
            UpdateSshdConfig(configPath, sshdExe, login, siteParent, null, null);
        var keyFile = Path.Combine(keyRoot, login);
        if (File.Exists(keyFile) && (File.GetAttributes(keyFile) & FileAttributes.ReparsePoint) == 0) File.Delete(keyFile);
        if (exists)
        {
            SetUserEnabled(login, false);
            var result = NetUserDel(null, login);
            if (result is not (NERR_Success or NERR_UserNotFound) || UserExists(login)) throw new InvalidOperationException("SFTP Windows account deletion failed.");
        }
        File.Delete(marker);
        return exists ? PurgeItemReport.Deleted : PurgeItemReport.Absent;
    }

    private static void EnsureEscUser(string login, string marker, Guid siteId)
    {
        var exists = UserExists(login);
        if (exists && !File.Exists(marker)) throw new InvalidOperationException("SFTP login collides with an unmanaged Windows account.");
        if (!exists)
        {
            var password = CreatePassword();
            try
            {
                var info = new USER_INFO_1
                {
                    usri1_name = login,
                    usri1_password = password,
                    usri1_priv = USER_PRIV_USER,
                    usri1_comment = "ESC Hosting Panel SFTP account",
                    usri1_flags = UF_SCRIPT | UF_NORMAL_ACCOUNT | UF_DONT_EXPIRE_PASSWD
                };
                var result = NetUserAdd(null, 1, ref info, out _);
                if (result is not (NERR_Success or ERROR_USER_EXISTS)) throw new InvalidOperationException("Windows SFTP account creation failed.");
            }
            finally { }
            File.WriteAllText(marker, siteId.ToString("D"), new UTF8Encoding(false));
        }
        else
        {
            var markerSite = File.ReadAllText(marker).Trim();
            if (!string.Equals(markerSite, siteId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SFTP account marker belongs to another website.");
        }
    }

    private static bool UserExists(string login)
    {
        var result = NetUserGetInfo(null, login, 0, out var buffer);
        if (buffer != IntPtr.Zero) NetApiBufferFree(buffer);
        if (result == NERR_Success) return true;
        if (result == NERR_UserNotFound) return false;
        throw new InvalidOperationException("Unable to inspect Windows SFTP account.");
    }

    private static void SetUserEnabled(string login, bool enabled)
    {
        var flags = UF_SCRIPT | UF_NORMAL_ACCOUNT | UF_DONT_EXPIRE_PASSWD | (enabled ? 0u : UF_ACCOUNTDISABLE);
        var info = new USER_INFO_1008 { usri1008_flags = flags };
        if (NetUserSetInfo(null, login, 1008, ref info, out _) != NERR_Success)
            throw new InvalidOperationException("Unable to update Windows SFTP account.");
    }

    private static string WriteAuthorizedKey(string keyRoot, string login, string key)
    {
        var path = Path.Combine(keyRoot, login);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Unsafe SFTP key file.");
        File.WriteAllText(path, key.Trim() + Environment.NewLine, new UTF8Encoding(false));
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        security.SetOwner(admins);
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        return path;
    }

    private static void ApplyDocumentAcl(string contentRoot, string login, bool enabled)
    {
        var account = new NTAccount(Environment.MachineName, login);
        var sid = (SecurityIdentifier)account.Translate(typeof(SecurityIdentifier));
        var directory = new DirectoryInfo(contentRoot);
        EnsureNoReparse(directory);
        var acl = directory.GetAccessControl();
        var existing = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(x => x.IdentityReference.Value == sid.Value).ToArray();
        foreach (var rule in existing) acl.RemoveAccessRuleSpecific(rule);
        if (enabled)
        {
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify | FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        directory.SetAccessControl(acl);
    }

    // Windows OpenSSH can launch internal-sftp via cmd without the service PATH.
    // Resolve the companion binary before provisioning an account or granting ACLs.
    internal static string BuildSftpCommand(string sshdExe, string documentRoot)
    {
        var server = Path.Combine(Path.GetDirectoryName(sshdExe)!, "sftp-server.exe");
        if (!Path.IsPathFullyQualified(server) || !File.Exists(server) ||
            (File.GetAttributes(server) & FileAttributes.ReparsePoint) != 0 ||
            server.Any(c => char.IsControl(c) || "\"%&|<>^!".Contains(c)))
            throw new InvalidOperationException("Missing or unsafe SFTP server executable.");

        foreach (var segment in documentRoot.Split('/'))
            if (segment is "" or "." or ".." || segment.Any(c => !char.IsLetterOrDigit(c) && !"._- ".Contains(c)))
                throw new InvalidOperationException("Invalid SFTP start directory.");
        return $"\"{server.Replace('\\', '/')}\" -d \"/{documentRoot}\"";
    }

    private static void UpdateSshdConfig(string configPath, string sshdExe, string login, string siteRoot, string? command, string? keyFile)
    {
        var original = File.ReadAllText(configPath);
        var begin = "# BEGIN ESC-HOSTING-SFTP " + login;
        var end = "# END ESC-HOSTING-SFTP " + login;
        var stripped = RemoveManagedBlock(original, begin, end).TrimEnd() + Environment.NewLine;
        if (command is not null && keyFile is not null)
        {
            var chroot = siteRoot.Replace('\\', '/');
            var key = keyFile.Replace('\\', '/');
            stripped += $@"{begin}
Match User {login}
    AuthenticationMethods publickey
    PasswordAuthentication no
    PubkeyAuthentication yes
    ChrootDirectory ""{chroot}""
    ForceCommand {command}
    DisableForwarding yes
    PermitTTY no
    AuthorizedKeysFile ""{key}""
    AllowTcpForwarding no
    X11Forwarding no
{end}
";
        }

        var temp = configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var backup = configPath + ".esc-backup";
        try
        {
            File.WriteAllText(temp, stripped, new UTF8Encoding(false));
            ValidateSshdConfig(sshdExe, temp);
            File.Copy(configPath, backup, true);
            File.Copy(temp, configPath, true);
            try
            {
                ValidateSshdConfig(sshdExe, configPath);
                RestartSshd();
            }
            catch
            {
                File.Copy(backup, configPath, true);
                throw;
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            try { if (File.Exists(backup)) File.Delete(backup); } catch { }
        }
    }

    private static string RemoveManagedBlock(string text, string begin, string end)
    {
        var start = text.IndexOf(begin, StringComparison.Ordinal);
        if (start < 0) return text;
        var finish = text.IndexOf(end, start, StringComparison.Ordinal);
        if (finish < 0) throw new InvalidOperationException("Malformed managed SFTP block.");
        finish += end.Length;
        return text.Remove(start, finish - start).TrimEnd();
    }

    private static void ValidateSshdConfig(string sshdExe, string configPath)
    {
        var info = new ProcessStartInfo
        {
            FileName = sshdExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        info.ArgumentList.Add("-t");
        info.ArgumentList.Add("-f");
        info.ArgumentList.Add(configPath);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to validate sshd configuration.");
        if (!process.WaitForExit(10000))
        {
            try { process.Kill(true); } catch { }
            throw new InvalidOperationException("sshd configuration validation timed out.");
        }
        if (process.ExitCode != 0) throw new InvalidOperationException("sshd rejected the managed configuration.");
    }

    private static void RestartSshd()
    {
        RunSc("stop", "sshd");
        RunSc("start", "sshd");
    }

    private static void RunSc(string action, string service)
    {
        var sc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "sc.exe");
        var info = new ProcessStartInfo { FileName = sc, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(action);
        info.ArgumentList.Add(service);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to control sshd service.");
        if (!process.WaitForExit(15000) || process.ExitCode != 0) throw new InvalidOperationException("sshd service control failed.");
    }

    private static string ResolveDocumentRoot(string siteRoot, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative == "." || Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Contains(':'))
            throw new InvalidOperationException("SFTP requires a non-root relative document root.");
        var basePath = Path.GetFullPath(siteRoot);
        var target = Path.GetFullPath(relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Aggregate(basePath, Path.Combine));
        if (!target.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SFTP document root escapes site boundary.");
        EnsureNoReparse(new DirectoryInfo(basePath));
        EnsureNoReparse(new DirectoryInfo(target));
        return target;
    }

    private static string RequiredSafeFile(string variable)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException(variable + " is not a safe file.");
        return Path.GetFullPath(path);
    }

    private static string RequiredSafeDirectory(string variable)
    {
        var path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
            throw new InvalidOperationException(variable + " is not a safe directory.");
        var info = new DirectoryInfo(Path.GetFullPath(path));
        EnsureNoReparse(info);
        return info.FullName;
    }

    private static void EnsureNoReparse(DirectoryInfo directory)
    {
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Unsafe or missing managed directory.");
    }

    private static string CreatePassword()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_";
        var bytes = RandomNumberGenerator.GetBytes(40);
        try
        {
            var result = new char[40];
            for (var i = 0; i < result.Length; i++) result[i] = chars[bytes[i] % chars.Length];
            return new string(result);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static bool ValidLogin(string value) => value is { Length: >= 3 and <= 32 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    private static bool ValidKey(string? value) => value is { Length: >= 32 and <= 2048 } &&
        (value.StartsWith("ssh-ed25519 ", StringComparison.Ordinal) || value.StartsWith("ecdsa-sha2-nistp256 ", StringComparison.Ordinal) || value.StartsWith("ssh-rsa ", StringComparison.Ordinal)) &&
        !value.Any(c => c is '\r' or '\n' or '\0');

}
