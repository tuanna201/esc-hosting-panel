using System.Security.Principal;
using Esc.Panel.Core;
using Microsoft.Web.Administration;
namespace Esc.Panel.Agent;
// Internal and disconnected from the API/worker until tested on a disposable IIS VM.
internal static class IisSiteActions
{
    public static void Start(Guid jobId, string host, int port, string contentDirectory)
    {
        var name=IisPoolCreateStep.PoolName(jobId); var path=Path.GetFullPath(contentDirectory); var binding=$"*:{port}:{host}";
        if (SiteValidator.Validate(new SiteRequest(name,host,port)).Count != 0) throw new ArgumentException("Invalid site parameters.");
        using var manager=new ServerManager(); var site=manager.Sites[name];
        if (!IisSiteCreateStep.Matches(site,name,binding,path)) throw new InvalidOperationException("Site configuration differs or site is not stopped.");
        var pool=manager.ApplicationPools[name];
        if (pool is null || pool.AutoStart || pool.ManagedRuntimeVersion != "" || pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity) throw new InvalidOperationException("Expected application pool is unavailable.");
        var sid=(SecurityIdentifier)new NTAccount("IIS AppPool",name).Translate(typeof(SecurityIdentifier));
        IisSiteCreateStep.VerifyAcl(new DirectoryInfo(path),sid);
        if (pool.State != ObjectState.Stopped || pool.Start() != ObjectState.Started) throw new InvalidOperationException("Pool did not start; inspect manually.");
        try {
            if (site!.Start()!=ObjectState.Started) throw new InvalidOperationException("Site did not start; inspect manually.");
        } catch {
            if (pool.State == ObjectState.Started) pool.Stop();
            throw;
        }
    }
    public static void Stop(Guid jobId, string host, int port, string contentDirectory)
    {
        var name=IisPoolCreateStep.PoolName(jobId); var path=Path.GetFullPath(contentDirectory); var binding=$"*:{port}:{host}";
        if (SiteValidator.Validate(new SiteRequest(name,host,port)).Count != 0) throw new ArgumentException("Invalid site parameters.");
        using var manager=new ServerManager(); var site=manager.Sites[name];
        if (!IisSiteCreateStep.Matches(site,name,binding,path,requireStopped:false)) throw new InvalidOperationException("Site configuration differs.");
        if (site!.State != ObjectState.Stopped && (site.State != ObjectState.Started || site.Stop()!=ObjectState.Stopped)) throw new InvalidOperationException("Site did not stop; inspect manually.");
        var pool=manager.ApplicationPools[name];
        if (pool is null || pool.AutoStart || pool.ManagedRuntimeVersion != "" || pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity) throw new InvalidOperationException("Pool configuration differs.");
        if (pool.State != ObjectState.Stopped && (pool.State != ObjectState.Started || pool.Stop()!=ObjectState.Stopped)) throw new InvalidOperationException("Pool did not stop; inspect manually.");
    }
}
// A binding change is allowed only for the expected stopped site. Failed/ambiguous commits require inspection.
internal sealed class IisRebindStep(Guid jobId, string oldHost, int oldPort, string newHost, int newPort, string contentDirectory) : IProvisioningStep
{
    public Task<IProvisioningCompensation> ApplyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var name=IisPoolCreateStep.PoolName(jobId); var path=Path.GetFullPath(contentDirectory);
        if (SiteValidator.Validate(new SiteRequest(name,oldHost,oldPort)).Count != 0 || SiteValidator.Validate(new SiteRequest(name,newHost,newPort)).Count != 0) throw new NoSideEffectsException("Invalid binding.");
        Change(name,path,oldHost,oldPort,newHost,newPort);
        return Task.FromResult<IProvisioningCompensation>(new Undo(name,path,newHost,newPort,oldHost,oldPort));
    }
    private static void Change(string name,string path,string fromHost,int fromPort,string toHost,int toPort)
    {
        var from=$"*:{fromPort}:{fromHost}"; var to=$"*:{toPort}:{toHost}";
        using (var manager=new ServerManager())
        {
            var site=manager.Sites[name];
            if (!IisSiteCreateStep.Matches(site,name,from,path)) throw new NoSideEffectsException("Site configuration differs or site is running.");
            if (manager.Sites.Where(s => !string.Equals(s.Name,name,StringComparison.OrdinalIgnoreCase)).SelectMany(s => s.Bindings).Any(binding => IisBindingRules.Conflicts(binding.Protocol,binding.BindingInformation,toPort,toHost))) throw new NoSideEffectsException("Potential binding conflict.");
            site!.Bindings.Clear(); site.Bindings.Add(to,"http"); manager.CommitChanges();
        }
        using var verify=new ServerManager();
        if(!IisSiteCreateStep.Matches(verify.Sites[name],name,to,path)) throw new InvalidOperationException("Binding verification failed; inspect manually.");
    }
    private sealed class Undo(string name,string path,string fromHost,int fromPort,string toHost,int toPort) : IProvisioningCompensation
    {
        public string Name => "iis-binding";
        public Task UndoAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); Change(name,path,fromHost,fromPort,toHost,toPort); return Task.CompletedTask; }
    }
}
