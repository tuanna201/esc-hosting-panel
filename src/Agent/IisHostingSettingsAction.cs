using Microsoft.Web.Administration;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Esc.Panel.Agent;

// Applies a bounded desired hosting configuration to an existing stopped ESC site.
// It never installs PHP/.NET or accepts executable paths from the panel.
internal static class IisHostingSettingsAction
{
    internal static void Apply(Guid siteId, string privateRoot, IReadOnlyList<string> hostnames, int port,
        string documentRoot, string runtimeKind, string? runtimeVersion, int cpuLimitPercent, int privateMemoryMb)
    {
        if (!AgentExecutionPolicy.Allows("ESC_IIS_LAB_CONFIRM"))
            throw new InvalidOperationException("Disposable VM acknowledgement required.");
        if (cpuLimitPercent is < 0 or > 100 || (privateMemoryMb != 0 && privateMemoryMb is < 128 or > 32768))
            throw new ArgumentException("Invalid application pool limits.");
        if (runtimeKind is not ("static" or "php" or "aspnet48" or "aspnetcore"))
            throw new ArgumentException("Unsupported runtime.");
        if (runtimeKind == "php" && !ValidVersion(runtimeVersion)) throw new ArgumentException("Invalid PHP version.");
        if (runtimeKind != "php" && runtimeVersion is not null) throw new ArgumentException("Runtime version is not applicable.");

        var name = IisPoolCreateStep.PoolName(siteId);
        var wantsManagedPool = runtimeKind == "aspnet48" || ProtectedDirectoriesAction.IsActive(name);
        var root = Path.Combine(Path.GetFullPath(privateRoot), name);
        var desiredRoot = ResolveDocumentRoot(root, documentRoot);
        var expectedBindings = hostnames.Select(h => "*:" + port + ":" + h.ToLowerInvariant()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (expectedBindings.Count != hostnames.Count || expectedBindings.Count is < 1 or > 201)
            throw new InvalidOperationException("Invalid binding catalog.");

        using (var manager = new ServerManager())
        {
            var site = manager.Sites[name] ?? throw new InvalidOperationException("Managed site is missing.");
            var pool = manager.ApplicationPools[name] ?? throw new InvalidOperationException("Managed pool is missing.");
            if (site.State != ObjectState.Stopped || pool.State != ObjectState.Stopped || site.ServerAutoStart || pool.AutoStart ||
                pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity)
                throw new InvalidOperationException("Hosting settings require a stopped isolated site.");
            ValidateBindings(site, expectedBindings);
            var app = site.Applications["/"] ?? throw new InvalidOperationException("Root application missing.");
            var virtualDirectory = app.VirtualDirectories["/"] ?? throw new InvalidOperationException("Root virtual directory missing.");
            if (!string.Equals(app.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase) || !UnderRoot(virtualDirectory.PhysicalPath, root))
                throw new InvalidOperationException("Site ownership differs.");
            VerifyDocumentRoot(new DirectoryInfo(desiredRoot), name);

            pool.Cpu.Limit = checked((long)cpuLimitPercent * 1000);
            if (cpuLimitPercent > 0) pool.Cpu.Action = ProcessorAction.KillW3wp;
            pool.Recycling.PeriodicRestart.PrivateMemory = checked((long)privateMemoryMb * 1024);
            pool.ManagedPipelineMode = ManagedPipelineMode.Integrated;
            // A site with password-protected directories keeps a .NET Framework 4 pool: that is where the ESC IIS module runs.
            if (wantsManagedPool && runtimeKind == "aspnetcore")
                throw new InvalidOperationException("Protected directories need a .NET Framework 4 pool; remove them before switching to ASP.NET Core.");
            pool.ManagedRuntimeVersion = wantsManagedPool ? "v4.0" : "";
            virtualDirectory.PhysicalPath = desiredRoot;

            var configuration = manager.GetApplicationHostConfiguration();
            var handlers = configuration.GetSection("system.webServer/handlers", name).GetCollection();
            RemoveEscPhpHandler(handlers);

            if (runtimeKind == "php")
            {
                var php = ResolvePhpCgi(runtimeVersion!);
                var fastCgi = configuration.GetSection("system.webServer/fastCgi").GetCollection();
                if (!fastCgi.Cast<ConfigurationElement>().Any(e => string.Equals(e["fullPath"] as string, php, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Requested PHP CGI is not registered in IIS FastCGI.");
                var handler = handlers.CreateElement("add");
                handler["name"] = "ESC-PHP";
                handler["path"] = "*.php";
                handler["verb"] = "GET,HEAD,POST";
                handler["modules"] = "FastCgiModule";
                handler["scriptProcessor"] = php;
                handler["resourceType"] = "Either";
                handlers.Add(handler);
            }
            else if (runtimeKind == "aspnetcore")
            {
                var modules = configuration.GetSection("system.webServer/globalModules").GetCollection();
                if (!modules.Cast<ConfigurationElement>().Any(e => string.Equals(e["name"] as string, "AspNetCoreModuleV2", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("ASP.NET Core Hosting Bundle module is unavailable.");
            }

            manager.CommitChanges();
        }

        using var verify = new ServerManager();
        var verifiedSite = verify.Sites[name] ?? throw new InvalidOperationException("Site disappeared after settings commit.");
        var verifiedPool = verify.ApplicationPools[name] ?? throw new InvalidOperationException("Pool disappeared after settings commit.");
        var verifiedRoot = verifiedSite.Applications["/"]?.VirtualDirectories["/"]?.PhysicalPath;
        if (!string.Equals(Path.GetFullPath(verifiedRoot ?? ""), desiredRoot, StringComparison.OrdinalIgnoreCase) ||
            verifiedPool.Cpu.Limit != checked((long)cpuLimitPercent * 1000) ||
            verifiedPool.Recycling.PeriodicRestart.PrivateMemory != checked((long)privateMemoryMb * 1024) ||
            !string.Equals(verifiedPool.ManagedRuntimeVersion, wantsManagedPool ? "v4.0" : "", StringComparison.Ordinal))
            throw new InvalidOperationException("Hosting settings verification failed; inspect manually.");
    }

    private static void ValidateBindings(Site site, HashSet<string> expected)
    {
        var remaining = new HashSet<string>(expected, StringComparer.OrdinalIgnoreCase);
        var expectedHosts = expected.Select(x => x[(x.LastIndexOf(':') + 1)..]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in site.Bindings)
        {
            if (string.Equals(binding.Protocol, "http", StringComparison.OrdinalIgnoreCase))
            {
                if (!remaining.Remove(binding.BindingInformation)) throw new InvalidOperationException("Unexpected HTTP binding.");
                continue;
            }
            if (string.Equals(binding.Protocol, "https", StringComparison.OrdinalIgnoreCase))
            {
                const string prefix = "*:443:";
                if (!binding.BindingInformation.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    !expectedHosts.Contains(binding.BindingInformation[prefix.Length..]) ||
                    binding.SslFlags != SslFlags.Sni || binding.CertificateHash is not { Length: > 0 } ||
                    !string.Equals(binding.CertificateStoreName, "My", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Unexpected HTTPS SNI binding.");
                continue;
            }
            throw new InvalidOperationException("Unexpected IIS binding protocol.");
        }
        if (remaining.Count != 0) throw new InvalidOperationException("Missing HTTP IIS binding.");
    }

    private static string ResolveDocumentRoot(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 240 || Path.IsPathRooted(relative)) throw new InvalidOperationException("Invalid document root.");
        var normalized = relative.Replace('\\', '/');
        var parts = normalized == "." ? Array.Empty<string>() : normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 8 || parts.Any(p => p is "." or ".." || p.Length is < 1 or > 63 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new InvalidOperationException("Invalid document root.");
        var fullRoot = Path.GetFullPath(root);
        var target = parts.Aggregate(fullRoot, Path.Combine);
        target = Path.GetFullPath(target);
        if (!string.Equals(target, fullRoot, StringComparison.OrdinalIgnoreCase) && !target.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Document root escapes site boundary.");
        if (!Directory.Exists(target)) throw new InvalidOperationException("Document root does not exist.");
        for (var item = new DirectoryInfo(target); item is not null && item.FullName.Length >= fullRoot.Length; item = item.Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Reparse point in document root.");
        return target;
    }

    private static bool UnderRoot(string current, string root)
    {
        var path = Path.GetFullPath(current);
        var basePath = Path.GetFullPath(root);
        return string.Equals(path, basePath, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(basePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static void VerifyDocumentRoot(DirectoryInfo directory, string poolName)
    {
        var appSid = (SecurityIdentifier)new NTAccount("IIS AppPool", poolName).Translate(typeof(SecurityIdentifier));
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value;
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value;
        var allowed = new HashSet<string>(StringComparer.Ordinal) { appSid.Value, system, admins };
        var acl = directory.GetAccessControl();
        if (!allowed.Contains(acl.GetOwner(typeof(SecurityIdentifier))?.Value ?? "")) throw new InvalidOperationException("Unexpected document root owner.");
        var write = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (rules.Any(r => r.AccessControlType != AccessControlType.Allow || !allowed.Contains(r.IdentityReference.Value) ||
            (r.IdentityReference.Value == appSid.Value && (r.FileSystemRights & write) != 0)))
            throw new InvalidOperationException("Unexpected document root ACL.");
    }

    private static void RemoveEscPhpHandler(ConfigurationElementCollection handlers)
    {
        for (var i = handlers.Count - 1; i >= 0; i--)
            if (string.Equals(handlers[i]["name"] as string, "ESC-PHP", StringComparison.OrdinalIgnoreCase))
                handlers.RemoveAt(i);
    }

    private static string ResolvePhpCgi(string version)
    {
        var variable = "ESC_IIS_LAB_PHP_" + version.Replace('.', '_') + "_CGI";
        var path = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path) ||
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Requested PHP runtime is not provisioned locally.");
        return Path.GetFullPath(path);
    }

    private static bool ValidVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Length > 16 || version[0] == '.' || version[^1] == '.') return false;
        var parts = version.Split('.');
        return parts.Length is 2 or 3 && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit));
    }
}
