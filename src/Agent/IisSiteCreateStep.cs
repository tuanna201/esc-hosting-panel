using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using Esc.Panel.Core;
using Microsoft.Web.Administration;
namespace Esc.Panel.Agent;
// Internal only. Not exposed by the service; requires VM verification and a trusted private ancestor.
internal sealed class IisSiteCreateStep(Guid jobId, string host, int port, string contentDirectory) : IProvisioningStep
{
    private const int IisObjectNotReady = unchecked((int)0x800710D8);

    public async Task<IProvisioningCompensation> ApplyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = IisPoolCreateStep.PoolName(jobId);
        if (SiteValidator.Validate(new SiteRequest(name, host, port)).Count != 0) throw new NoSideEffectsException("Invalid site parameters.");
        var path = Path.GetFullPath(contentDirectory);
        var directory = new DirectoryInfo(path);
        if (!directory.Exists) throw new NoSideEffectsException("Content directory is missing.");
        for (var item = directory; item is not null; item = item.Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new NoSideEffectsException("Reparse point in content path.");
        var appSid = (SecurityIdentifier)new NTAccount("IIS AppPool", name).Translate(typeof(SecurityIdentifier));
        VerifyAcl(directory, appSid);
        var binding = $"*:{port}:{host}";
        using (var manager = new ServerManager())
        {
            if (manager.Sites[name] is not null) throw new NoSideEffectsException("Site already exists.");
            var pool = manager.ApplicationPools[name];
            if (pool is null || pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity || pool.ManagedRuntimeVersion != "" || pool.AutoStart) throw new NoSideEffectsException("Expected isolated pool not found.");
            if (manager.Sites.SelectMany(site => site.Bindings).Any(b => IisBindingRules.Conflicts(b.Protocol, b.BindingInformation, port, host))) throw new NoSideEffectsException("Potential binding conflict.");
            var site = manager.Sites.Add(name, "http", binding, path);
            site.ServerAutoStart = false;
            site.Applications["/"].ApplicationPoolName = name;
            var anonymous = manager.GetApplicationHostConfiguration().GetSection("system.webServer/security/authentication/anonymousAuthentication", name);
            anonymous["userName"] = "";
            manager.CommitChanges();
        }
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var verify = new ServerManager();
            var site = verify.Sites[name];
            if (Matches(site, name, binding, path, requireStopped: false) && IsStoppedAfterCreate(site!))
            {
                var anonymous = verify.GetApplicationHostConfiguration().GetSection("system.webServer/security/authentication/anonymousAuthentication", name);
                if (string.Equals(anonymous["userName"] as string, "", StringComparison.Ordinal))
                    return new UndoSite(name, binding, path);
            }
            await Task.Delay(100, cancellationToken);
        }
        throw new InvalidOperationException("Site verification failed; manual inspection required.");
    }

    private static bool IsStoppedAfterCreate(Site site)
    {
        try { return site.State == ObjectState.Stopped; }
        catch (COMException error) when (error.HResult == IisObjectNotReady)
        {
            // IIS can persist the configuration before WAS exposes the new site state.
            return false;
        }
    }
    internal static void VerifyAcl(DirectoryInfo directory, SecurityIdentifier appSid)
    {
        for (var item = directory; item is not null; item = item.Parent)
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new NoSideEffectsException("Reparse point in content path.");
        var acl = directory.GetAccessControl();
        var agentSid = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Agent SID unavailable.");
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value;
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value;
        var owners = new HashSet<string>(StringComparer.Ordinal) { agentSid.Value, system, admins };
        if (!acl.AreAccessRulesProtected || !owners.Contains(acl.GetOwner(typeof(SecurityIdentifier))?.Value ?? "")) throw new NoSideEffectsException("Content ACL or owner is not isolated.");
        var allowed = new HashSet<string>(StringComparer.Ordinal) { appSid.Value, system, admins };
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        var write = FileSystemRights.Write | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
        if (rules.Any(rule => rule.IsInherited || rule.AccessControlType != AccessControlType.Allow || !allowed.Contains(rule.IdentityReference.Value) || (rule.IdentityReference.Value == appSid.Value && (rule.FileSystemRights & write) != 0)))
            throw new NoSideEffectsException("Content ACL grants unexpected access.");
        if (!rules.Any(rule => rule.IdentityReference.Value == appSid.Value && (rule.FileSystemRights & FileSystemRights.ReadAndExecute) == FileSystemRights.ReadAndExecute) || !rules.Any(rule => rule.IdentityReference.Value == system && (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl) || !rules.Any(rule => rule.IdentityReference.Value == admins && (rule.FileSystemRights & FileSystemRights.FullControl) == FileSystemRights.FullControl))
            throw new NoSideEffectsException("Content ACL lacks required rights.");
    }
    internal static bool Matches(Site? site, string name, string binding, string path, bool requireStopped = true)
    {
        if (site is null || site.ServerAutoStart || (requireStopped && site.State != ObjectState.Stopped) || site.Bindings.Count != 1 || site.Applications.Count != 1) return false;
        var root = site.Applications["/"];
        var directory = root?.VirtualDirectories["/"];
        return root is not null && root.VirtualDirectories.Count == 1 && directory is not null && string.Equals(root.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetFullPath(directory.PhysicalPath), path, StringComparison.OrdinalIgnoreCase) && string.Equals(site.Bindings[0].Protocol, "http", StringComparison.OrdinalIgnoreCase) && string.Equals(site.Bindings[0].BindingInformation, binding, StringComparison.OrdinalIgnoreCase);
    }
    private sealed class UndoSite(string name, string binding, string path) : IProvisioningCompensation
    {
        public string Name => "iis-site";
        public Task UndoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var manager = new ServerManager();
            var site = manager.Sites[name];
            if (site is null) return Task.CompletedTask;
            if (!Matches(site, name, binding, path)) throw new InvalidOperationException("Site changed or started; manual inspection required.");
            var anonymous = manager.GetApplicationHostConfiguration().GetSection("system.webServer/security/authentication/anonymousAuthentication", name);
            if (!string.Equals(anonymous["userName"] as string, "", StringComparison.Ordinal)) throw new InvalidOperationException("Anonymous identity changed; manual inspection required.");
            anonymous.RevertToParent();
            manager.Sites.Remove(site);
            manager.CommitChanges();
            return Task.CompletedTask;
        }
    }
}
