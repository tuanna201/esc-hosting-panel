using System.Security.Cryptography;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

/// <summary>
/// Non-destructive purge staging only: quarantine files, verify, and allow rollback.
/// There is deliberately no recursive delete, DROP DATABASE or certificate removal.
/// </summary>
internal static class RetentionPurgeStaging
{
    internal sealed record QuarantineReceipt(Guid ExecutionId,Guid SiteId,string OriginalPath,
        string QuarantinePath,string ManifestSha256,int FileCount,long TotalBytes);
    internal sealed record PurgeStageReview(string Resource,string Status,string Reason);

    internal static async Task<QuarantineReceipt> QuarantineFilesAsync(Guid executionId,Guid siteId,
        string privateRoot,string documentRoot,string expectedSha256,CancellationToken ct=default)
    {
        if(executionId==Guid.Empty || siteId==Guid.Empty)throw new ArgumentException("Missing execution ID.");
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_PURGE_STAGING")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Purge staging is disabled outside disposable lab.");
        var snapshot=await RetainedWebsitePreflight.CaptureAsync(siteId,privateRoot,documentRoot,token:ct);
        RetainedWebsitePreflight.VerifyMatchesBackup(snapshot,expectedSha256);
        var name=IisPoolCreateStep.PoolName(siteId);
        var quarantineParent=Path.Combine(Path.GetFullPath(privateRoot),".esc-retention-quarantine");
        if(!Directory.Exists(quarantineParent))throw new InvalidOperationException("Pre-created quarantine directory required.");
        if((new DirectoryInfo(quarantineParent).Attributes & FileAttributes.ReparsePoint)!=0)
            throw new InvalidOperationException("Quarantine must not be a reparse point.");
        if(!string.Equals(Path.GetPathRoot(quarantineParent),Path.GetPathRoot(snapshot.SiteRoot),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Quarantine must be on same volume.");
        var target=Path.Combine(quarantineParent,name+"-"+executionId.ToString("N"));
        if(Directory.Exists(target)||File.Exists(target))
            throw new InvalidOperationException("Quarantine target already exists.");
        using(var manager=new ServerManager())
        {
            if(manager.Sites[name] is not null || manager.ApplicationPools[name] is not null)
                throw new InvalidOperationException("Cannot purge a live IIS site or pool.");
        }
        ct.ThrowIfCancellationRequested();
        Directory.Move(snapshot.SiteRoot,target); // Same-volume atomic rename. Not deletion.
        try
        {
            foreach(var file in snapshot.Files)
            {
                ct.ThrowIfCancellationRequested();
                var destination=Path.GetFullPath(Path.Combine(target,file.RelativePath.Replace('/',Path.DirectorySeparatorChar)));
                if(!destination.StartsWith(target+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Quarantine path escapes root.");
                if((File.GetAttributes(destination) & FileAttributes.ReparsePoint)!=0)
                    throw new InvalidOperationException("Quarantine content changed to reparse point.");
                await using var stream=new FileStream(destination,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous);
                if(stream.Length!=file.SizeBytes)throw new InvalidOperationException("Staged file size mismatch.");
                var actual=await SHA256.HashDataAsync(stream,ct);
                if(!CryptographicOperations.FixedTimeEquals(actual,Convert.FromHexString(file.Sha256)))
                    throw new InvalidOperationException("Quarantined file checksum mismatch.");
            }
        }
        catch
        {
            // Only reverse an unchanged, single-purpose rename when original path stays free.
            // Otherwise preserve quarantine and raise needsAttention for operator review.
            if(!Directory.Exists(snapshot.SiteRoot) && Directory.Exists(target))
                Directory.Move(target,snapshot.SiteRoot);
            throw;
        }
        return new(executionId,siteId,snapshot.SiteRoot,target,snapshot.ManifestSha256,snapshot.Files.Count,snapshot.TotalBytes);
    }

    internal static void RollbackFiles(QuarantineReceipt receipt)
    {
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_PURGE_STAGING")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Purge staging gate required.");
        if(receipt.ExecutionId==Guid.Empty || receipt.SiteId==Guid.Empty ||
           !receipt.OriginalPath.EndsWith(IisPoolCreateStep.PoolName(receipt.SiteId),StringComparison.OrdinalIgnoreCase) ||
           !receipt.QuarantinePath.EndsWith(IisPoolCreateStep.PoolName(receipt.SiteId)+"-"+receipt.ExecutionId.ToString("N"),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Invalid quarantine receipt.");
        if(Directory.Exists(receipt.OriginalPath)||!Directory.Exists(receipt.QuarantinePath))
            throw new InvalidOperationException("Unsafe rollback state.");
        Directory.Move(receipt.QuarantinePath,receipt.OriginalPath);
    }

    internal static IReadOnlyList<PurgeStageReview> RequiredManualChecks() => new[]
    {
        new PurgeStageReview("files","staging-only","Quarantine verified; irreversible file deletion disabled."),
        new PurgeStageReview("database","blocked","Require exact server/database ownership, backup, lock and live connection checks."),
        new PurgeStageReview("certificate","blocked","Require exact thumbprint and zero references from all IIS sites/bindings."),
        new PurgeStageReview("backup","blocked","Require export verification, legal hold check and remote object ownership."),
    };
}
