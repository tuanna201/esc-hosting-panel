using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Esc.Panel.Core;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal static class WindowsFtpAccessAction
{
    internal sealed record Account(Guid AccessId, string LoginName, string HomeDir, string Permission, bool Enabled, bool IssuePassword, bool Remove);
    internal sealed record Result(Guid AccessId, string Password);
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
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct USER_INFO_1003 { public string usri1003_password; }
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
    private static extern int NetUserSetInfo(string? servername, string username, int level, ref USER_INFO_1003 buf, out uint parm_err);
    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "NetUserSetInfo")]
    private static extern int NetUserSetFlags(string? servername, string username, int level, ref USER_INFO_1008 buf, out uint parm_err);

    /// <summary>
    /// Brings the website's FTPS accounts to the desired state: IIS FTPS binding and per-account authorization rule
    /// (Read or Read+Write), one managed Windows account per login, and NTFS permission only on that account's home
    /// directory inside the website document root. Passwords are generated here, only for accounts the panel flagged
    /// (new, first enable, or reset), and are returned to be stored encrypted for a single reveal.
    /// </summary>
    internal static IReadOnlyList<Result> Apply(Guid siteId, string primaryHostname, string privateRoot, string documentRoot, int port, IReadOnlyList<Account> accounts)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_FTP", "FTPS");
        if (siteId == Guid.Empty || port is < 20000 or > 29999 || accounts.Count is < 1 or > FtpAccountPolicy.MaxAccountsPerSite + 1 ||
            accounts.Any(a => a.AccessId == Guid.Empty || !ValidLogin(a.LoginName) || a.Permission is not (FtpAccountPolicy.Read or FtpAccountPolicy.ReadWrite)) ||
            accounts.Select(a => a.LoginName.ToLowerInvariant()).Distinct().Count() != accounts.Count)
            throw new ArgumentException("Invalid FTP accounts.");

        var name = IisPoolCreateStep.PoolName(siteId);
        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), name);
        var contentRoot = ResolveDocumentRoot(siteRoot, documentRoot);
        var identityRoot = Path.Combine(Path.GetFullPath(privateRoot), ".esc-identities");
        Directory.CreateDirectory(identityRoot);
        EnsureNoReparse(new DirectoryInfo(identityRoot));

        var managed = accounts.Select(a => a.LoginName).ToArray();
        var active = accounts.Where(a => a.Enabled && !a.Remove).ToArray();
        var issued = new List<Result>();

        // Folders are resolved (and created below the document root only) before anything is changed.
        var homes = accounts.ToDictionary(a => a.LoginName, a => FtpAccountPolicy.TryNormalizeHome(a.HomeDir, out var h) ? h : throw new ArgumentException("Invalid FTP home directory."), StringComparer.OrdinalIgnoreCase);
        foreach (var account in active) EnsureHomeDirectory(contentRoot, homes[account.LoginName]);

        if (active.Length == 0) DisableIisFtp(name, managed, port);
        else ConfigureIisFtps(name, primaryHostname, managed, active, port, () =>
        {
            foreach (var account in active)
            {
                var marker = Path.Combine(identityRoot, account.LoginName + ".ftp");
                var created = !UserExists(account.LoginName);
                var password = account.IssuePassword || created ? CreatePassword() : null;
                EnsureManagedUser(account.LoginName, marker, siteId, password ?? CreatePassword());
                if (password is not null) { SetPassword(account.LoginName, password); issued.Add(new(account.AccessId, password)); }
                SetEnabled(account.LoginName, true);
                var home = homes[account.LoginName];
                var previous = ReadMarkerHome(marker);
                if (previous is not null && previous != home) SetAcl(contentRoot, previous, account.LoginName, null);
                SetAcl(contentRoot, home, account.LoginName, account.Permission);
                WriteMarker(marker, siteId, home);
            }
        });

        // Suspended and removed accounts lose access to their folder first; removed ones are then deleted.
        foreach (var account in accounts.Where(a => !(a.Enabled && !a.Remove)))
        {
            var marker = Path.Combine(identityRoot, account.LoginName + ".ftp");
            if (!UserExists(account.LoginName)) { if (account.Remove && IsOurs(marker, siteId)) File.Delete(marker); continue; }
            if (!IsOurs(marker, siteId)) throw new InvalidOperationException("FTP login collides with an unmanaged Windows account.");
            SetEnabled(account.LoginName, false);
            foreach (var home in new[] { homes[account.LoginName], ReadMarkerHome(marker) }.Where(h => h is not null).Distinct())
                SetAcl(contentRoot, home!, account.LoginName, null);
            if (account.Remove) Remove(siteId, Path.GetFullPath(privateRoot), account.LoginName);
        }
        return issued;
    }

    private static void EnsureHomeDirectory(string contentRoot, string home)
    {
        var target = FtpAccountPolicy.ResolveUnder(contentRoot, home);
        var current = new DirectoryInfo(Path.GetFullPath(contentRoot));
        EnsureNoReparse(current);
        foreach (var part in home.Length == 0 ? Array.Empty<string>() : home.Split('/'))
        {
            var next = Path.Combine(current.FullName, part);
            if (!Directory.Exists(next)) Directory.CreateDirectory(next);
            current = new DirectoryInfo(next);
            EnsureNoReparse(current); // a junction or symlink could point outside the website
        }
        if (!string.Equals(current.FullName, target, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("FTP home directory resolution mismatch.");
    }

    // The marker proves a Windows account belongs to this website. Line 1: website id. Line 2 (optional): "home=<relative path>".
    private static string[] ReadMarkerLines(string marker) =>
        File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0 ? File.ReadAllText(marker).Split('\n', StringSplitOptions.TrimEntries) : [];
    private static bool IsOurs(string marker, Guid siteId) =>
        ReadMarkerLines(marker) is { Length: > 0 } lines && string.Equals(lines[0], siteId.ToString("D"), StringComparison.OrdinalIgnoreCase);
    private static string? ReadMarkerHome(string marker)
    {
        var line = ReadMarkerLines(marker).Skip(1).FirstOrDefault(l => l.StartsWith("home=", StringComparison.Ordinal));
        if (line is null) return "";
        return FtpAccountPolicy.TryNormalizeHome(line[5..], out var home) ? home : null;
    }
    private static void WriteMarker(string marker, Guid siteId, string home) => File.WriteAllText(marker, siteId.ToString("D") + "\nhome=" + home);

    /// <summary>
    /// Subscription data deletion: removes the Windows account of one FTPS login. The account is only deleted when the
    /// marker file written at creation proves it belongs to exactly this website; anything else is refused untouched.
    /// </summary>
    internal static string Remove(Guid siteId, string siteParent, string login)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_FTP", "FTPS");
        if (siteId == Guid.Empty || !ValidLogin(login)) throw new PurgeRefusedException("bad_login");
        var identityRoot = Path.Combine(Path.GetFullPath(siteParent), ".esc-identities");
        var marker = Path.Combine(identityRoot, login + ".ftp");
        var ours = IsOurs(marker, siteId);
        if (!UserExists(login))
        {
            if (ours) File.Delete(marker);
            return PurgeItemReport.Absent;
        }
        if (!ours) throw new PurgeRefusedException("unmanaged_account");
        SetEnabled(login, false);
        var result = NetUserDel(null, login);
        if (result is not (NERR_Success or NERR_UserNotFound) || UserExists(login)) throw new InvalidOperationException("FTP Windows account deletion failed.");
        File.Delete(marker);
        return PurgeItemReport.Deleted;
    }

    private static void ConfigureIisFtps(string siteName, string hostname, IReadOnlyCollection<string> managedLogins, IReadOnlyList<Account> active, int port, Action prepareAccount)
    {
        using var manager = new ServerManager();
        var site = manager.Sites[siteName] ?? throw new InvalidOperationException("Managed IIS site is missing.");
        var https = site.Bindings.FirstOrDefault(b =>
            string.Equals(b.Protocol, "https", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.BindingInformation, "*:443:" + hostname, StringComparison.OrdinalIgnoreCase) &&
            b.CertificateHash is { Length: > 0 });
        if (https is null) throw new InvalidOperationException("FTPS requires an existing HTTPS certificate for the primary hostname.");

        var ftpInfo = "*:" + port + ":";
        if (manager.Sites.Where(s => !string.Equals(s.Name, siteName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.Bindings)
            .Any(b => string.Equals(b.Protocol, "ftp", StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(b.BindingInformation, ftpInfo, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("FTP port is already used by another IIS site.");

        var existingBinding = site.Bindings.FirstOrDefault(b => string.Equals(b.Protocol, "ftp", StringComparison.OrdinalIgnoreCase));
        if (existingBinding is null) site.Bindings.Add(ftpInfo, "ftp");
        else if (!string.Equals(existingBinding.BindingInformation, ftpInfo, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Managed site already has a different FTP binding.");

        var configuration = manager.GetApplicationHostConfiguration();
        var sites = configuration.GetSection("system.applicationHost/sites").GetCollection();
        var siteElement = FindElement(sites, "site", "name", siteName) ?? throw new InvalidOperationException("IIS site configuration is missing.");
        var ftpServer = siteElement.GetChildElement("ftpServer");
        ftpServer.GetChildElement("userIsolation")["mode"] = "None";
        var security = ftpServer.GetChildElement("security");
        var authentication = security.GetChildElement("authentication");
        authentication.GetChildElement("anonymousAuthentication")["enabled"] = false;
        authentication.GetChildElement("basicAuthentication")["enabled"] = true;

        var ssl = security.GetChildElement("ssl");
        ssl["controlChannelPolicy"] = "SslRequire";
        ssl["dataChannelPolicy"] = "SslRequire";
        ssl["serverCertHash"] = Convert.ToHexString(https.CertificateHash);

        var authorization = configuration.GetSection("system.ftpServer/security/authorization", siteName).GetCollection();
        for (var i = authorization.Count - 1; i >= 0; i--)
        {
            var users = authorization[i]["users"] as string;
            var roles = authorization[i]["roles"] as string;
            if (!string.IsNullOrWhiteSpace(roles) || users is "*" or "?")
                throw new InvalidOperationException("Unmanaged FTP authorization rule exists.");
            if (!string.IsNullOrWhiteSpace(users) && managedLogins.Contains(users, StringComparer.OrdinalIgnoreCase)) authorization.RemoveAt(i);
            else if (!string.IsNullOrWhiteSpace(users)) throw new InvalidOperationException("Another FTP user is configured on this managed site.");
        }
        foreach (var account in active)
        {
            var allow = authorization.CreateElement("add");
            allow["accessType"] = "Allow";
            allow["users"] = account.LoginName;
            allow["permissions"] = account.Permission == FtpAccountPolicy.Read ? "Read" : "Read, Write";
            authorization.Add(allow);
        }
        prepareAccount();

        manager.CommitChanges();

        using var verify = new ServerManager();
        var verifiedSite = verify.Sites[siteName] ?? throw new InvalidOperationException("FTP site verification failed.");
        if (!verifiedSite.Bindings.Any(b => string.Equals(b.Protocol, "ftp", StringComparison.OrdinalIgnoreCase) &&
                                           string.Equals(b.BindingInformation, ftpInfo, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("FTP binding verification failed.");
    }

    private static void DisableIisFtp(string siteName, IReadOnlyCollection<string> logins, int port)
    {
        using var manager = new ServerManager();
        var site = manager.Sites[siteName];
        if (site is null) return;
        var ftpInfo = "*:" + port + ":";
        var binding = site.Bindings.FirstOrDefault(b => string.Equals(b.Protocol, "ftp", StringComparison.OrdinalIgnoreCase) &&
                                                        string.Equals(b.BindingInformation, ftpInfo, StringComparison.OrdinalIgnoreCase));
        if (binding is not null) site.Bindings.Remove(binding);

        var configuration = manager.GetApplicationHostConfiguration();
        var authorization = configuration.GetSection("system.ftpServer/security/authorization", siteName).GetCollection();
        for (var i = authorization.Count - 1; i >= 0; i--)
            if (authorization[i]["users"] is string user && logins.Contains(user, StringComparer.OrdinalIgnoreCase))
                authorization.RemoveAt(i);
        manager.CommitChanges();
    }

    private static ConfigurationElement? FindElement(ConfigurationElementCollection collection, string tag, string key, string value)
    {
        foreach (ConfigurationElement element in collection)
            if (string.Equals(element.ElementTagName, tag, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(element.GetAttributeValue(key)?.ToString(), value, StringComparison.OrdinalIgnoreCase))
                return element;
        return null;
    }

    private static void EnsureManagedUser(string login, string marker, Guid siteId, string password)
    {
        if (UserExists(login))
        {
            if (!IsOurs(marker, siteId))
                throw new InvalidOperationException("FTP login collides with an unmanaged Windows account.");
            return;
        }

        var info = new USER_INFO_1
        {
            usri1_name = login,
            usri1_password = password,
            usri1_priv = USER_PRIV_USER,
            usri1_comment = "ESC Hosting Panel FTPS account",
            usri1_flags = UF_SCRIPT | UF_NORMAL_ACCOUNT | UF_DONT_EXPIRE_PASSWD
        };
        var result = NetUserAdd(null, 1, ref info, out _);
        if (result is not (NERR_Success or ERROR_USER_EXISTS)) throw new InvalidOperationException("FTP Windows account creation failed.");
        File.WriteAllText(marker, siteId.ToString("D"));
    }

    private static bool UserExists(string login)
    {
        var result = NetUserGetInfo(null, login, 0, out var ptr);
        if (ptr != IntPtr.Zero) NetApiBufferFree(ptr);
        if (result == NERR_Success) return true;
        if (result == NERR_UserNotFound) return false;
        throw new InvalidOperationException("Unable to inspect FTP Windows account.");
    }

    private static void SetPassword(string login, string password)
    {
        var info = new USER_INFO_1003 { usri1003_password = password };
        if (NetUserSetInfo(null, login, 1003, ref info, out _) != NERR_Success)
            throw new InvalidOperationException("Unable to set FTP Windows password.");
    }

    private static void SetEnabled(string login, bool enabled)
    {
        var info = new USER_INFO_1008 { usri1008_flags = UF_SCRIPT | UF_NORMAL_ACCOUNT | UF_DONT_EXPIRE_PASSWD | (enabled ? 0u : UF_ACCOUNTDISABLE) };
        if (NetUserSetFlags(null, login, 1008, ref info, out _) != NERR_Success)
            throw new InvalidOperationException("Unable to update FTP Windows account.");
    }

    /// <summary>Sets (or with a null permission, removes) the explicit NTFS rule of one account on its home directory only.</summary>
    private static void SetAcl(string contentRoot, string home, string login, string? permission)
    {
        var target = FtpAccountPolicy.ResolveUnder(contentRoot, home);
        if (!Directory.Exists(target)) { if (permission is null) return; throw new InvalidOperationException("FTP home directory is missing."); }
        var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, login).Translate(typeof(SecurityIdentifier));
        var directory = new DirectoryInfo(target);
        EnsureNoReparse(directory);
        var acl = directory.GetAccessControl();
        var existing = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(x => x.IdentityReference.Value == sid.Value).ToArray();
        foreach (var rule in existing) acl.RemoveAccessRuleSpecific(rule);
        if (permission is not null)
            acl.AddAccessRule(new FileSystemAccessRule(sid,
                permission == FtpAccountPolicy.Read ? FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory : FileSystemRights.Modify | FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(acl);
    }

    private static string ResolveDocumentRoot(string siteRoot, string relative)
    {
        var basePath = Path.GetFullPath(siteRoot);
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains('\\') || relative.Contains(':'))
            throw new InvalidOperationException("Invalid FTP document root.");
        var target = relative == "." ? basePath : Path.GetFullPath(relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Aggregate(basePath, Path.Combine));
        if (!string.Equals(target, basePath, StringComparison.OrdinalIgnoreCase) &&
            !target.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("FTP document root escapes site boundary.");
        EnsureNoReparse(new DirectoryInfo(basePath));
        EnsureNoReparse(new DirectoryInfo(target));
        return target;
    }

    private static void EnsureNoReparse(DirectoryInfo directory)
    {
        if (!directory.Exists || (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Unsafe or missing FTP directory.");
    }

    private static string CreatePassword()
    {
        const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*-_";
        var bytes = RandomNumberGenerator.GetBytes(40);
        try
        {
            var output = new char[40];
            for (var i = 0; i < output.Length; i++) output[i] = chars[bytes[i] % chars.Length];
            return new string(output);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static bool ValidLogin(string value) =>
        value is { Length: >= 3 and <= 32 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}
