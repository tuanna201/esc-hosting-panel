using Esc.Panel.Core;
using Microsoft.Web.Administration;
namespace Esc.Panel.Agent;
// Not exposed by the agent or API. Requires a disposable Windows Server VM for validation.
internal sealed class IisPoolCreateStep(Guid jobId) : IProvisioningStep
{
    internal static string PoolName(Guid id) => id != Guid.Empty ? "ESC_" + id.ToString("N") : throw new ArgumentException("Job ID required.");
    public Task<IProvisioningCompensation> ApplyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name = PoolName(jobId);
        using (var manager = new ServerManager())
        {
            if (manager.ApplicationPools[name] is not null) throw new NoSideEffectsException("Application pool already exists.");
            var pool = manager.ApplicationPools.Add(name);
            pool.ManagedRuntimeVersion = "";
            pool.ProcessModel.IdentityType = ProcessModelIdentityType.ApplicationPoolIdentity;
            pool.AutoStart = false;
            manager.CommitChanges();
        }
        using (var verify = new ServerManager())
        {
            var pool = verify.ApplicationPools[name];
            if (pool is null || pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity || pool.ManagedRuntimeVersion != "" || pool.AutoStart)
                throw new InvalidOperationException("Pool verification failed; manual inspection required.");
        }
        return Task.FromResult<IProvisioningCompensation>(new UndoPool(name));
    }
    private sealed class UndoPool(string name) : IProvisioningCompensation
    {
        public string Name => "iis-pool";
        public Task UndoAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var manager = new ServerManager();
            var pool = manager.ApplicationPools[name];
            if (pool is null) return Task.CompletedTask;
            var defaults = manager.GetApplicationHostConfiguration().GetSection("system.applicationHost/sites").GetChildElement("applicationDefaults").GetAttributeValue("applicationPool") as string;
            if (string.Equals(defaults, name, StringComparison.OrdinalIgnoreCase) || pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity || pool.ManagedRuntimeVersion != "" || pool.AutoStart || manager.Sites.Any(site => string.Equals(site.ApplicationDefaults.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase) || site.Applications.Any(app => string.Equals(app.ApplicationPoolName, name, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("Pool changed or is in use; manual inspection required.");
            manager.ApplicationPools.Remove(pool);
            manager.CommitChanges();
            return Task.CompletedTask;
        }
    }
}
