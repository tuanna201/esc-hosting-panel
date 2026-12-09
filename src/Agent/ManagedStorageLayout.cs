using System.Security.AccessControl;
using System.Security.Principal;

namespace Esc.Panel.Agent;

internal static class ManagedStorageLayout
{
    internal static string SiteParent(string privateRoot, Guid? subscriptionId, int storageLayoutVersion)
    {
        var root=ValidatePrivateRoot(privateRoot);
        if(storageLayoutVersion==1)return root;
        if(storageLayoutVersion!=2||subscriptionId is null||subscriptionId==Guid.Empty)
            throw new InvalidOperationException("Invalid managed storage layout.");
        var subscriptionRoot=EnsureSubscriptionRoot(root,subscriptionId.Value);
        var sites=Path.Combine(subscriptionRoot,"sites");
        EnsureTrustedDirectory(sites,create:true);
        return sites;
    }

    internal static string SubscriptionRoot(string privateRoot, Guid subscriptionId)
    {
        if(subscriptionId==Guid.Empty)throw new ArgumentException("Subscription ID required.");
        var root=ValidatePrivateRoot(privateRoot);
        return EnsureSubscriptionRoot(root,subscriptionId);
    }

    internal static string SiteRoot(string privateRoot, Guid? subscriptionId, int storageLayoutVersion, Guid siteId)
    {
        if(siteId==Guid.Empty)throw new ArgumentException("Site ID required.");
        return Path.Combine(SiteParent(privateRoot,subscriptionId,storageLayoutVersion),IisPoolCreateStep.PoolName(siteId));
    }

    private static string EnsureSubscriptionRoot(string root,Guid subscriptionId)
    {
        var subscriptions=Path.Combine(root,"subscriptions");
        EnsureTrustedDirectory(subscriptions,create:true);
        var subscription=Path.Combine(subscriptions,subscriptionId.ToString("N"));
        EnsureTrustedDirectory(subscription,create:true);
        return subscription;
    }

    private static string ValidatePrivateRoot(string privateRoot)
    {
        if(!OperatingSystem.IsWindows()||string.IsNullOrWhiteSpace(privateRoot)||!Path.IsPathFullyQualified(privateRoot))
            throw new InvalidOperationException("Absolute Windows private root required.");
        var root=Path.GetFullPath(privateRoot);
        EnsureTrustedDirectory(root,create:false);
        var volume=Path.GetPathRoot(root)??throw new InvalidOperationException("Invalid storage volume.");
        if(!string.Equals(new DriveInfo(volume).DriveFormat,"NTFS",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("NTFS storage is required.");
        return root;
    }

    private static void EnsureTrustedDirectory(string path,bool create)
    {
        var info=new DirectoryInfo(path);
        if(!info.Exists)
        {
            if(!create)throw new DirectoryNotFoundException("Managed storage root is missing.");
            var security=TrustedDirectorySecurity();
            info.Create(security);
            info.Refresh();
        }
        for(var current=info;current is not null;current=current.Parent)
            if((current.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidOperationException("Reparse point in managed storage path.");
        var acl=info.GetAccessControl();
        var trusted=TrustedSids();
        if(!acl.AreAccessRulesProtected||!trusted.Contains(acl.GetOwner(typeof(SecurityIdentifier))?.Value??""))
            throw new InvalidOperationException("Managed storage ACL or owner is not trusted.");
        var rules=acl.GetAccessRules(true,true,typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();
        if(rules.Any(r=>r.IsInherited||r.AccessControlType!=AccessControlType.Allow||!trusted.Contains(r.IdentityReference.Value)))
            throw new InvalidOperationException("Managed storage grants unexpected access.");
    }

    private static DirectorySecurity TrustedDirectorySecurity()
    {
        var security=new DirectorySecurity();
        security.SetAccessRuleProtection(true,false);
        var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);
        var admins=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);
        var agent=WindowsIdentity.GetCurrent().User??throw new InvalidOperationException("Agent identity unavailable.");
        foreach(var sid in new[]{system,admins,agent})
            security.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        security.SetOwner(agent);
        return security;
    }

    private static HashSet<string> TrustedSids()
    {
        var agent=WindowsIdentity.GetCurrent().User??throw new InvalidOperationException("Agent identity unavailable.");
        return new(StringComparer.Ordinal){
            agent.Value,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null).Value,
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null).Value
        };
    }
}
