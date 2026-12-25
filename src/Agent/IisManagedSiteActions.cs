using Esc.Panel.Core;
using Microsoft.Web.Administration;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Esc.Panel.Agent;

// Local disposable-VM execution only. Every action verifies the expected ESC
// site, pool, binding set and NTFS boundary before changing IIS state.
internal static class IisManagedSiteActions
{
    internal static void Execute(Guid siteId, string kind, string primaryHostname, IReadOnlyList<string> hostnames, int port, string privateRoot, string documentRoot)
    {
        if (!AgentExecutionPolicy.Allows("ESC_IIS_LAB_CONFIRM"))
            throw new InvalidOperationException("Disposable VM acknowledgement required.");
        if (kind is not ("start" or "stop" or "restart")) throw new ArgumentException("Unsupported website operation.");
        var expected = NormalizeHosts(primaryHostname, hostnames, port);
        var name = IisPoolCreateStep.PoolName(siteId);
        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), name);
        var content = ResolveDocumentRoot(siteRoot, documentRoot);
        using var manager = new ServerManager();
        var site = manager.Sites[name] ?? throw new InvalidOperationException("Managed IIS site is missing.");
        var pool = manager.ApplicationPools[name] ?? throw new InvalidOperationException("Managed application pool is missing.");
        Validate(manager, site, pool, name, siteRoot, content, expected, port);

        if (kind == "start")
        {
            RequireStopped(site, pool);
            Start(site, pool);
            return;
        }
        if (kind == "stop")
        {
            Stop(site, pool);
            return;
        }

        if (site.State != ObjectState.Started || pool.State != ObjectState.Started)
            throw new InvalidOperationException("Restart requires a fully started managed site.");
        Stop(site, pool);
        Start(site, pool);
    }

    internal static void Remove(Guid siteId, string primaryHostname, IReadOnlyList<string> hostnames, int port, string privateRoot, string documentRoot)
    {
        if (!AgentExecutionPolicy.Allows("ESC_IIS_LAB_CONFIRM"))
            throw new InvalidOperationException("Disposable VM acknowledgement required.");
        var expected = NormalizeHosts(primaryHostname, hostnames, port);
        var name = IisPoolCreateStep.PoolName(siteId);
        var siteRoot = Path.Combine(Path.GetFullPath(privateRoot), name);
        var content = ResolveDocumentRoot(siteRoot, documentRoot);
        using (var manager = new ServerManager())
        {
            var site = manager.Sites[name] ?? throw new InvalidOperationException("Managed IIS site is missing.");
            var pool = manager.ApplicationPools[name] ?? throw new InvalidOperationException("Managed application pool is missing.");
            Validate(manager, site, pool, name, siteRoot, content, expected, port);
            Stop(site, pool);
            manager.Sites.Remove(site);
            manager.ApplicationPools.Remove(pool);
            manager.CommitChanges();
        }

        using var verify = new ServerManager();
        if (verify.Sites[name] is not null || verify.ApplicationPools[name] is not null)
            throw new InvalidOperationException("IIS deprovision verification failed; inspect the server manually.");

        // Deliberately preserve website files, databases, backups and certificates.
        // Data cleanup requires a separate, explicit retention workflow after IIS removal is verified.
    }

    private static HashSet<string> NormalizeHosts(string primary, IReadOnlyList<string> hosts, int port)
    {
        if (port is < 1 or > 65535 || hosts is null || hosts.Count is < 1 or > 201)
            throw new ArgumentException("Invalid binding plan.");
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var host in hosts)
        {
            if (SiteValidator.Validate(new SiteRequest("binding", host, port)).Count != 0) throw new ArgumentException("Invalid hostname.");
            result.Add(host.ToLowerInvariant());
        }
        if (result.Count != hosts.Count || !result.Contains(primary)) throw new ArgumentException("Invalid primary binding.");
        return result;
    }

    private static string ResolveDocumentRoot(string siteRoot, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 240 || Path.IsPathRooted(relative)) throw new InvalidOperationException("Invalid document root.");
        var normalized = relative.Replace('\\', '/');
        var parts = normalized == "." ? Array.Empty<string>() : normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 8 || parts.Any(p => p is "." or ".." || p.Length is < 1 or > 63 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new InvalidOperationException("Invalid document root.");
        var root = Path.GetFullPath(siteRoot);
        var path = Path.GetFullPath(parts.Aggregate(root, Path.Combine));
        if (!string.Equals(path, root, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Document root escapes site boundary.");
        var info = new DirectoryInfo(path);
        if (!info.Exists) throw new InvalidOperationException("Document root is missing.");
        for (var item = info; item is not null && item.FullName.Length >= root.Length; item = item.Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Reparse point in document root.");
        return path;
    }

    private static void Validate(ServerManager manager, Site site, ApplicationPool pool, string name, string siteRoot, string content, HashSet<string> hosts, int port)
    {
        if (site.ServerAutoStart || site.Applications.Count != 1 || pool.AutoStart ||
            pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity)
            throw new InvalidOperationException("Managed IIS identity differs.");

        var root = site.Applications["/"] ?? throw new InvalidOperationException("Root application is missing.");
        var directory = root.VirtualDirectories["/"] ?? throw new InvalidOperationException("Root virtual directory is missing.");
        if (root.VirtualDirectories.Count != 1 || !string.Equals(root.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(directory.PhysicalPath), content, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Managed document root differs.");

        var actual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in site.Bindings)
        {
            if (string.Equals(binding.Protocol, "http", StringComparison.OrdinalIgnoreCase))
            {
                var expectedPrefix = "*:" + port + ":";
                if (!binding.BindingInformation.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected HTTP binding endpoint.");
                actual.Add(binding.BindingInformation[expectedPrefix.Length..]);
                continue;
            }
            if (string.Equals(binding.Protocol, "https", StringComparison.OrdinalIgnoreCase))
            {
                const string httpsPrefix = "*:443:";
                if (!binding.BindingInformation.StartsWith(httpsPrefix, StringComparison.OrdinalIgnoreCase) ||
                    !hosts.Contains(binding.BindingInformation[httpsPrefix.Length..]) ||
                    binding.SslFlags != SslFlags.Sni || binding.CertificateHash is not { Length: > 0 } ||
                    !string.Equals(binding.CertificateStoreName, "My", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unexpected HTTPS SNI binding.");
                continue;
            }
            throw new InvalidOperationException("Unexpected IIS binding protocol.");
        }
        if (!actual.SetEquals(hosts)) throw new InvalidOperationException("HTTP binding set differs from catalog.");

        var anonymous = manager.GetApplicationHostConfiguration().GetSection("system.webServer/security/authentication/anonymousAuthentication", name);
        if (!string.Equals(anonymous["userName"] as string, "", StringComparison.Ordinal)) throw new InvalidOperationException("Anonymous identity differs.");

        var appSid = (SecurityIdentifier)new NTAccount("IIS AppPool", name).Translate(typeof(SecurityIdentifier));
        IisSiteCreateStep.VerifyAcl(new DirectoryInfo(siteRoot), appSid);
        if (!string.Equals(siteRoot, content, StringComparison.OrdinalIgnoreCase))
            VerifyDocumentRoot(new DirectoryInfo(content), appSid);
    }

    private static void VerifyDocumentRoot(DirectoryInfo directory, SecurityIdentifier appSid)
    {
        var acl = directory.GetAccessControl();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value;
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value;
        var allowed = new HashSet<string>(StringComparer.Ordinal) { appSid.Value, system, admins };
        if (!allowed.Contains(acl.GetOwner(typeof(SecurityIdentifier))?.Value ?? "")) throw new InvalidOperationException("Unexpected document root owner.");
        var write = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (rules.Any(r => r.AccessControlType != AccessControlType.Allow || !allowed.Contains(r.IdentityReference.Value) ||
            (r.IdentityReference.Value == appSid.Value && (r.FileSystemRights & write) != 0)))
            throw new InvalidOperationException("Unexpected document root ACL.");
        if (!rules.Any(r => r.IdentityReference.Value == appSid.Value && (r.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute))
            throw new InvalidOperationException("Application pool lacks document read access.");
    }

    private static void RequireStopped(Site site, ApplicationPool pool)
    {
        if (site.State != ObjectState.Stopped || pool.State != ObjectState.Stopped) throw new InvalidOperationException("Managed site is not fully stopped.");
    }

    private static void Start(Site site, ApplicationPool pool)
    {
        if (pool.Start() != ObjectState.Started) throw new InvalidOperationException("Application pool did not start.");
        try
        {
            if (site.Start() != ObjectState.Started) throw new InvalidOperationException("Website did not start.");
        }
        catch
        {
            if (pool.State == ObjectState.Started) pool.Stop();
            throw;
        }
    }

    private static void Stop(Site site, ApplicationPool pool)
    {
        if (site.State == ObjectState.Started) site.Stop();
        if (!WaitForStopped(() => site.State)) throw new InvalidOperationException("Website did not stop.");

        if (pool.State == ObjectState.Started) pool.Stop();
        if (!WaitForStopped(() => pool.State)) throw new InvalidOperationException("Application pool did not stop.");
    }

    private static bool WaitForStopped(Func<ObjectState> readState)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        var state = readState();
        while (state == ObjectState.Stopping && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            Thread.Sleep(100);
            state = readState();
        }
        return state == ObjectState.Stopped;
    }
}
