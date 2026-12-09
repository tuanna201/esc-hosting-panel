using Microsoft.Web.Administration;
using Esc.Panel.Core;

namespace Esc.Panel.Agent;

/// <summary>
/// Explicit, stopped-only IIS reconstruction from retained content.
/// Caller must verify a trusted backup manifest, subscription, tenant, domain ownership,
/// database readiness and execution lease before invoking this local VM operation.
/// </summary>
internal static class RetainedIisReactivation
{
    internal static async Task<string> PrepareStoppedAsync(Guid siteId,string privateRoot,string documentRoot,
        string hostname,int port,string approvedSnapshotSha256,CancellationToken ct=default)
    {
        if(Environment.GetEnvironmentVariable("ESC_IIS_LAB_CONFIRM")!="DISPOSABLE_VM_ONLY" ||
           Environment.GetEnvironmentVariable("ESC_AGENT_LAB_REACTIVATE")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Both disposable VM gates are required.");
        if(siteId==Guid.Empty || string.IsNullOrWhiteSpace(hostname) ||
           Esc.Panel.Core.SiteValidator.Validate(new Esc.Panel.Core.SiteRequest("reactivate",hostname,port)).Count!=0)
            throw new ArgumentException("Invalid reactivation binding.");
        // Snapshot is recomputed and compared immediately before IIS modifications.
        var snapshot=await RetainedWebsitePreflight.CaptureAsync(siteId,privateRoot,documentRoot,token:ct);
        RetainedWebsitePreflight.VerifyMatchesBackup(snapshot,approvedSnapshotSha256);
        ct.ThrowIfCancellationRequested();
        var name=IisPoolCreateStep.PoolName(siteId);
        var binding=$"*:{port}:{hostname}";
        using(var manager=new ServerManager())
        {
            if(manager.Sites[name] is not null || manager.ApplicationPools[name] is not null)
                throw new InvalidOperationException("IIS objects already exist.");
            if(manager.Sites.SelectMany(s=>s.Bindings)
               .Any(b=>IisBindingRules.Conflicts(b.Protocol,b.BindingInformation,port,hostname)))
                throw new InvalidOperationException("IIS binding conflict.");
            var pool=manager.ApplicationPools.Add(name);
            pool.ManagedRuntimeVersion="";
            pool.AutoStart=false;
            pool.ProcessModel.IdentityType=ProcessModelIdentityType.ApplicationPoolIdentity;
            var site=manager.Sites.Add(name,"http",binding,snapshot.DocumentRoot);
            site.ServerAutoStart=false;
            site.Applications["/"].ApplicationPoolName=name;
            manager.GetApplicationHostConfiguration()
                .GetSection("system.webServer/security/authentication/anonymousAuthentication",name)["userName"]="";
            manager.CommitChanges();
        }
        using(var verify=new ServerManager())
        {
            var pool=verify.ApplicationPools[name];
            if(!IisSiteCreateStep.Matches(verify.Sites[name],name,binding,snapshot.DocumentRoot) ||
               pool is null || pool.AutoStart ||
               pool.ProcessModel.IdentityType!=ProcessModelIdentityType.ApplicationPoolIdentity)
                throw new InvalidOperationException("IIS reconstruction uncertain; manual attention required.");
        }
        // Never start a restored website or mark it active automatically.
        return snapshot.ManifestSha256;
    }
}
