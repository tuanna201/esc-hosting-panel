using System.Security.Principal;
using Esc.Panel.Core;
namespace Esc.Panel.Agent;
// Internal only. Directory cleanup is non-recursive and refuses changed ACLs/reparse points.
internal sealed class NtfsDirectoryCreateStep(string privateRoot, Guid jobId) : IProvisioningStep
{
    public Task<IProvisioningCompensation> ApplyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = IisPoolCreateStep.PoolName(jobId);
        var sid = (SecurityIdentifier)new NTAccount("IIS AppPool", name).Translate(typeof(SecurityIdentifier));
        var path = NtfsIsolation.CreateDirectory(privateRoot, name, sid);
        var directory = new DirectoryInfo(path);
        try { IisSiteCreateStep.VerifyAcl(directory, sid); }
        catch (Exception error) { throw new InvalidOperationException("Created directory needs manual inspection.", error); }
        return Task.FromResult<IProvisioningCompensation>(new UndoDirectory(path, sid));
    }
    private sealed class UndoDirectory(string path, SecurityIdentifier appSid) : IProvisioningCompensation
    {
        public string Name => "ntfs-directory";
        public Task UndoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = new DirectoryInfo(path);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(path); }
            catch (FileNotFoundException) { return Task.CompletedTask; }
            catch (DirectoryNotFoundException) { return Task.CompletedTask; }
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Directory changed; manual inspection required.");
            for (var item = directory; item is not null; item = item.Parent)
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidOperationException("Reparse point detected; manual inspection required.");
            IisSiteCreateStep.VerifyAcl(directory, appSid);
            directory.Delete(recursive: false);
            return Task.CompletedTask;
        }
    }
}
internal static class WindowsSitePlan
{
    // The root is trusted agent configuration, never a value supplied by a tenant.
    internal static IReadOnlyList<IProvisioningStep> Create(Guid jobId, string privateRoot, string host, int port)
    {
        var name = IisPoolCreateStep.PoolName(jobId);
        var root = Path.GetFullPath(privateRoot);
        var path = Path.Combine(root, name);
        return [new IisPoolCreateStep(jobId), new NtfsDirectoryCreateStep(root, jobId), new IisSiteCreateStep(jobId, host, port, path)];
    }
}
