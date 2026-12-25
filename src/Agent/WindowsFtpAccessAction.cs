using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Esc.Panel.Core;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal static class WindowsFtpAccessAction
{
    internal sealed record Profile(Guid AccessId, string LoginName, int ListenPort, bool Enabled);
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

    internal static Result? Apply(Guid siteId, string primaryHostname, string privateRoot, string documentRoot, Profile? profile)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_FTP", "FTPS");
        if (profile is null) return null;
        if (siteId == Guid.Empty || profile.AccessId == Guid.Empty || profile.ListenPort is < 20000 or > 29999 || !ValidLogin(profile.LoginName))
            throw new ArgumentException("Invalid FTP profile.");

        var name = IisPoolCreateStep.PoolName(siteId);
        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), name);
        var contentRoot = ResolveDocumentRoot(siteRoot, documentRoot);
        var identityRoot = Path.Combine(Path.GetFullPath(privateRoot), ".esc-identities");
        Directory.CreateDirectory(identityRoot);
        EnsureNoReparse(new DirectoryInfo(identityRoot));
        var marker = Path.Combine(identityRoot, profile.LoginName + ".ftp");

        if (!profile.Enabled)
        {
            DisableIisFtp(name, profile.LoginName, profile.ListenPort);
            if (File.Exists(marker))
            {
                ApplyDocumentAcl(contentRoot, profile.LoginName, false);
                SetEnabled(profile.LoginName, false);
            }
            return null;
        }

        var password = CreatePassword();
        // Validate the certificate, binding and authorization before changing the account.
        ConfigureIisFtps(name, primaryHostname, profile.LoginName, profile.ListenPort, () =>
        {
            EnsureManagedUser(profile.LoginName, marker, siteId, password);
            SetPassword(profile.LoginName, password);
            SetEnabled(profile.LoginName, true);
            ApplyDocumentAcl(contentRoot, profile.LoginName, true);
        });
        return new(profile.AccessId, password);
    }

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
        var hasMarker = File.Exists(marker) && (File.GetAttributes(marker) & FileAttributes.ReparsePoint) == 0;
        var ours = hasMarker && string.Equals(File.ReadAllText(marker).Trim(), siteId.ToString("D"), StringComparison.OrdinalIgnoreCase);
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

    private static void ConfigureIisFtps(string siteName, string hostname, string login, int port, Action prepareAccount)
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
            if (string.Equals(users, login, StringComparison.OrdinalIgnoreCase)) authorization.RemoveAt(i);
            else if (!string.IsNullOrWhiteSpace(users)) throw new InvalidOperationException("Another FTP user is configured on this managed site.");
        }
        var allow = authorization.CreateElement("add");
        allow["accessType"] = "Allow";
        allow["users"] = login;
        allow["permissions"] = "Read, Write";
        authorization.Add(allow);
        prepareAccount();

        manager.CommitChanges();

        using var verify = new ServerManager();
        var verifiedSite = verify.Sites[siteName] ?? throw new InvalidOperationException("FTP site verification failed.");
        if (!verifiedSite.Bindings.Any(b => string.Equals(b.Protocol, "ftp", StringComparison.OrdinalIgnoreCase) &&
                                           string.Equals(b.BindingInformation, ftpInfo, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("FTP binding verification failed.");
    }

    private static void DisableIisFtp(string siteName, string login, int port)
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
            if (string.Equals(authorization[i]["users"] as string, login, StringComparison.OrdinalIgnoreCase))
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
            if (!File.Exists(marker) || !string.Equals(File.ReadAllText(marker).Trim(), siteId.ToString("D"), StringComparison.OrdinalIgnoreCase))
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

    private static void ApplyDocumentAcl(string contentRoot, string login, bool enabled)
    {
        var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, login).Translate(typeof(SecurityIdentifier));
        var directory = new DirectoryInfo(contentRoot);
        EnsureNoReparse(directory);
        var acl = directory.GetAccessControl();
        var existing = acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(x => x.IdentityReference.Value == sid.Value).ToArray();
        foreach (var rule in existing) acl.RemoveAccessRuleSpecific(rule);
        if (enabled)
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify | FileSystemRights.ReadAndExecute | FileSystemRights.ListDirectory,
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
