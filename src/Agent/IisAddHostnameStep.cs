using Esc.Panel.Core;
using Microsoft.Web.Administration;
using System.Security.Principal;

namespace Esc.Panel.Agent;

// Disposable IIS VM only. Not exposed to the worker or HTTP API.
// Add one HTTP hostname to an existing stopped, isolated ESC site.
// The expected complete binding set is supplied by a trusted reconciliation
// plan, not by an untrusted customer request.
internal sealed class IisAddHostnameStep(Guid siteId, string privateRoot, string primaryHost, IReadOnlyList<string> expectedHosts, string newHost, int port) : IProvisioningStep
{
    public Task<IProvisioningCompensation> ApplyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Environment.GetEnvironmentVariable("ESC_IIS_LAB_CONFIRM") != "DISPOSABLE_VM_ONLY")
            throw new NoSideEffectsException("Disposable VM acknowledgement required.");
        var name = IisPoolCreateStep.PoolName(siteId);
        if (!Path.IsPathFullyQualified(privateRoot) || port != 49377 || expectedHosts is null ||
            expectedHosts.Count is < 1 or > 200)
            throw new NoSideEffectsException("Invalid lab binding plan.");
        var before = expectedHosts.Select(NormalizeHost).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var primary = NormalizeHost(primaryHost);
        var added = NormalizeHost(newHost);
        if (before.Count != expectedHosts.Count || !before.Contains(primary) || before.Contains(added))
            throw new NoSideEffectsException("Binding plan does not match primary hostname.");
        var after = new HashSet<string>(before, StringComparer.OrdinalIgnoreCase) { added };
        var path = Path.Combine(Path.GetFullPath(privateRoot), name);
        Change(name, path, port, before, after, added, true);
        return Task.FromResult<IProvisioningCompensation>(new Undo(name, path, port, after, before, added));
    }

    private static string NormalizeHost(string host)
    {
        if (SiteValidator.Validate(new SiteRequest("binding", host, 49377)).Count != 0 ||
            !host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase))
            throw new NoSideEffectsException("Only valid disposable lab hostnames are allowed.");
        return host.ToLowerInvariant();
    }

    private static void Change(string name, string path, int port, HashSet<string> before, HashSet<string> after, string host, bool add)
    {
        using (var manager = new ServerManager())
        {
            var site = manager.Sites[name];
            if (!Matches(manager, site, name, path, port, before))
                throw new NoSideEffectsException("Site ownership or expected binding set differs.");
            if (add)
            {
                if (manager.Sites.Where(s => !string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                    .SelectMany(s => s.Bindings).Any(b => IisBindingRules.Conflicts(b.Protocol, b.BindingInformation, port, host)))
                    throw new NoSideEffectsException("Potential IIS binding conflict.");
                site!.Bindings.Add($"*:{port}:{host}", "http");
            }
            else
            {
                var binding = site!.Bindings.Single(b => string.Equals(b.BindingInformation, $"*:{port}:{host}", StringComparison.OrdinalIgnoreCase));
                site.Bindings.Remove(binding);
            }
            manager.CommitChanges();
        }
        using var verify = new ServerManager();
        if (!Matches(verify, verify.Sites[name], name, path, port, after))
            throw new InvalidOperationException("Binding change could not be verified; manual reconciliation required.");
    }

    private static bool Matches(ServerManager manager, Site? site, string name, string path, int port, HashSet<string> hosts)
    {
        if (site is null || site.State != ObjectState.Stopped || site.ServerAutoStart ||
            site.Applications.Count != 1 || site.Bindings.Count != hosts.Count) return false;
        var root = site.Applications["/"];
        var directory = root?.VirtualDirectories["/"];
        var pool = manager.ApplicationPools[name];
        if (root is null || directory is null || root.VirtualDirectories.Count != 1 ||
            !string.Equals(root.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFullPath(directory.PhysicalPath), path, StringComparison.OrdinalIgnoreCase) ||
            pool is null || pool.State != ObjectState.Stopped || pool.AutoStart ||
            pool.ManagedRuntimeVersion != "" || pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity)
            return false;
        if (manager.Sites.Any(s => !string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase) &&
            s.Applications.Any(a => string.Equals(a.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase))))
            return false;
        var expected = hosts.Select(h => $"*:{port}:{h}").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (site.Bindings.Any(b => !string.Equals(b.Protocol, "http", StringComparison.OrdinalIgnoreCase) ||
            !expected.Remove(b.BindingInformation)) || expected.Count != 0) return false;
        var anonymous = manager.GetApplicationHostConfiguration().GetSection("system.webServer/security/authentication/anonymousAuthentication", name);
        if (!string.Equals(anonymous["userName"] as string, "", StringComparison.Ordinal)) return false;
        var sid = (SecurityIdentifier)new NTAccount("IIS AppPool", name).Translate(typeof(SecurityIdentifier));
        IisSiteCreateStep.VerifyAcl(new DirectoryInfo(path), sid);
        return true;
    }

    private sealed class Undo(string name, string path, int port, HashSet<string> before, HashSet<string> after, string host) : IProvisioningCompensation
    {
        public string Name => "iis-add-hostname";
        public Task UndoAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Change(name, path, port, before, after, host, false);
            return Task.CompletedTask;
        }
    }
}
