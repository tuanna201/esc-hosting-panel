using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.IO.Compression;

namespace Esc.Panel.Agent;

/// <summary>
/// Read-only verification of backup set artifacts. No restore, IIS state change
/// or delete. All local files are confined to the dedicated backup cache.
/// </summary>
internal static class RetentionBackupArtifactVerification
{
    internal sealed record Artifact(Guid ItemId,string Kind,ulong SizeBytes,string Sha256,string StorageKey);
    internal static async Task<string> VerifyAsync(Guid verificationId,Guid siteId,Guid backupId,
        string expectedManifestSha256,BackupStorageConfig storage,
        IReadOnlyList<Artifact> items,CancellationToken ct=default)
    {
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_BACKUP")!="DISPOSABLE_VM_ONLY" ||
           Environment.GetEnvironmentVariable("ESC_AGENT_LAB_REACTIVATE")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Backup verification requires disposable VM gates.");
        if(verificationId==Guid.Empty||siteId==Guid.Empty||backupId==Guid.Empty ||
           items is null || items.Count is <1 or >101 || !items.Any(i=>i.Kind=="files") ||
           !ValidSha(expectedManifestSha256))
            throw new ArgumentException("Invalid verification lease.");

        var root=Environment.GetEnvironmentVariable("ESC_AGENT_LAB_BACKUP_ROOT");
        if(string.IsNullOrWhiteSpace(root)||!Path.IsPathFullyQualified(root) ||
           !Directory.Exists(root)|| (new DirectoryInfo(root).Attributes & FileAttributes.ReparsePoint)!=0)
            throw new InvalidOperationException("Dedicated backup root required.");

        var cacheParent=Path.Combine(Path.GetFullPath(root),".retention-proof");
        if(!Directory.Exists(cacheParent)|| (new DirectoryInfo(cacheParent).Attributes & FileAttributes.ReparsePoint)!=0)
            throw new InvalidOperationException("Pre-created proof cache required.");
        var cache=Path.Combine(cacheParent,verificationId.ToString("N"));
        if(Directory.Exists(cache)||File.Exists(cache))
            throw new InvalidOperationException("Verification cache collision.");
        Directory.CreateDirectory(cache);
        try
        {
            var manifest=Path.Combine(cache,"manifest.json");
            await BackupStorageAction.MaterializeManifestAsync(storage,root,siteId,backupId,manifest,ct);
            if(!string.Equals(await HashFileAsync(manifest,ct),expectedManifestSha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Backup-set manifest checksum mismatch.");
            // Verification of each artifact is independent of metadata claims.
            var proofs=new List<string>();
            foreach(var item in items.OrderBy(i=>i.ItemId))
            {
                ct.ThrowIfCancellationRequested();
                if(item.ItemId==Guid.Empty || !ValidSha(item.Sha256) || item.SizeBytes>1099511627776UL ||
                   item.Kind is not ("files" or "database"))
                    throw new InvalidOperationException("Invalid artifact metadata.");
                var output=Path.Combine(cache,item.ItemId.ToString("N")+".artifact");
                await BackupStorageAction.MaterializeFileAsync(storage,root,siteId,backupId,item.StorageKey,output,ct);
                var info=new FileInfo(output);
                if(!info.Exists || checked((ulong)info.Length)!=item.SizeBytes)
                    throw new InvalidOperationException("Backup artifact size mismatch.");
                var actual=await HashFileAsync(output,ct);
                if(!string.Equals(actual,item.Sha256,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Backup artifact digest mismatch.");
                if(item.Kind=="files")VerifyZipEmbeddedManifest(output);
                proofs.Add(item.ItemId.ToString("N")+":"+actual);
            }
            var canonical=verificationId.ToString("N")+":"+backupId.ToString("N")+":"+
                expectedManifestSha256.ToUpperInvariant()+":"+string.Join(";",proofs);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        }
        finally
        {
            // Never delete unknown files, symlinks or paths after a failed validation.
            // Manual attention is required for any non-empty verification cache.
        }
    }

    private static void VerifyZipEmbeddedManifest(string path)
    {
        using var archive=ZipFile.OpenRead(path);
        const string embedded=".esc-backup-files-manifest.json";
        var entry=archive.GetEntry(embedded) ?? throw new InvalidOperationException("Embedded files manifest missing.");
        if(entry.Length>16*1024*1024)throw new InvalidOperationException("Embedded files manifest too large.");
        using var reader=new StreamReader(entry.Open());
        using var json=JsonDocument.Parse(reader.ReadToEnd());
        if(json.RootElement.ValueKind!=JsonValueKind.Object)
            throw new InvalidOperationException("Invalid embedded files manifest.");
        // Digest of ZIP bytes is checked above. Before allowing IIS cutover,
        // compare the per-file manifest with independently read retained content.
    }

    private static bool ValidSha(string? sha)=>sha is {Length:64} && sha.All(Uri.IsHexDigit);
    private static async Task<string> HashFileAsync(string path,CancellationToken token)
    {
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,token));
    }
}
