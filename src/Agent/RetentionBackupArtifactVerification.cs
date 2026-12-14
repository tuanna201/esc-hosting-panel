using Esc.Panel.Core;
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
        string expectedManifestSha256,string privateRoot,string documentRoot,BackupStorageConfig storage,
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
            var retained=await RetainedWebsitePreflight.CaptureAsync(siteId,privateRoot,documentRoot,token:ct);
            if(items.Count(i=>i.Kind=="files")!=1)throw new InvalidOperationException("Exactly one files artifact required.");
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
                if(item.Kind=="files")
                {
                    var backupFiles=await VerifyZipEmbeddedManifestAsync(output,ct);
                    var digest=FileManifestComparison.Compare(retained.Files.Select(f=>new FileContentEvidence(f.RelativePath,f.SizeBytes,f.Sha256)).ToArray(),backupFiles,documentRoot);
                    proofs.Add("retained:"+retained.ManifestSha256+":"+digest);
                }
                proofs.Add(item.ItemId.ToString("N")+":"+actual);
            }
            // A long download must not certify a retained tree that changed while it ran.
            var after=await RetainedWebsitePreflight.CaptureAsync(siteId,privateRoot,documentRoot,token:ct);
            RetainedWebsitePreflight.VerifyMatchesBackup(after,retained.ManifestSha256);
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

    private static async Task<IReadOnlyList<FileContentEvidence>> VerifyZipEmbeddedManifestAsync(string path,CancellationToken ct)
    {
        using var archive=ZipFile.OpenRead(path);
        const string embedded=".esc-backup-files-manifest.json";
        var entries=new Dictionary<string,(long Size,string Sha)>(StringComparer.Ordinal);
        JsonDocument? manifest=null;
        long expandedBytes=0;
        try
        {
            if(archive.Entries.Count>100001)throw new InvalidOperationException("ZIP entry count limit exceeded.");
            foreach(var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var name=entry.FullName;
                if(name.Length==0||name.Length>1024||name.Contains('\\')||name.Contains(':')||
                   Path.IsPathRooted(name)||name.Split('/').Any(p=>p==".."||p=="."||p.Any(char.IsControl)))
                    throw new InvalidOperationException("Unsafe ZIP entry.");
                if(name.EndsWith("/",StringComparison.Ordinal))continue;
                if(name==embedded)
                {
                    if(manifest is not null||entry.Length>16*1024*1024)
                        throw new InvalidOperationException("Duplicate or oversized embedded manifest.");
                    using var stream=entry.Open();
                    manifest=await JsonDocument.ParseAsync(stream,cancellationToken:ct);
                    continue;
                }
                expandedBytes=checked(expandedBytes+entry.Length);
                if(entry.Length<0||expandedBytes>20L*1024*1024*1024)
                    throw new InvalidOperationException("ZIP entry too large.");
                using var input=entry.Open();
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer=new byte[1024*1024];long size=0;
                while(true)
                {
                    var read=await input.ReadAsync(buffer.AsMemory(),ct);
                    if(read==0)break;
                    size=checked(size+read);
                    if(size>entry.Length)throw new InvalidOperationException("ZIP entry length mismatch.");
                    hash.AppendData(buffer,0,read);
                }
                if(size!=entry.Length||!entries.TryAdd(name,(size,Convert.ToHexString(hash.GetHashAndReset()))))
                    throw new InvalidOperationException("Duplicate ZIP path or size mismatch.");
            }
            if(manifest is null||!manifest.RootElement.TryGetProperty("version",out var v)||v.GetInt32()!=1||
               !manifest.RootElement.TryGetProperty("files",out var files)||files.ValueKind!=JsonValueKind.Array)
                throw new InvalidOperationException("Invalid embedded files manifest.");
            var expected=new Dictionary<string,(long Size,string Sha)>(StringComparer.Ordinal);
            foreach(var file in files.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if(!(file.TryGetProperty("Path",out var p)||file.TryGetProperty("path",out p))||
                   !(file.TryGetProperty("Size",out var s)||file.TryGetProperty("size",out s))||
                   !(file.TryGetProperty("Sha256",out var h)||file.TryGetProperty("sha256",out h)))
                    throw new InvalidOperationException("Invalid embedded file row.");
                var name=p.GetString()??"";
                var sha=h.GetString()??"";
                if(name.Length==0||name.Length>1024||name.Contains('\\')||name.Contains(':')||
                   name.Split('/').Any(x=>x is "" or "." or "..")||
                   !ValidSha(sha)||s.GetInt64()<0||
                   !expected.TryAdd(name,(s.GetInt64(),sha.ToUpperInvariant())))
                    throw new InvalidOperationException("Invalid embedded file row.");
            }
            if(expected.Count!=entries.Count)throw new InvalidOperationException("Embedded manifest file count mismatch.");
            foreach(var file in expected)
                if(!entries.TryGetValue(file.Key,out var actual)||actual.Size!=file.Value.Size||
                   !string.Equals(actual.Sha,file.Value.Sha,StringComparison.Ordinal))
                    throw new InvalidOperationException("Embedded file SHA-256 mismatch.");
            return expected.Select(f=>new FileContentEvidence(f.Key,f.Value.Size,f.Value.Sha)).ToArray();
        }
        finally{manifest?.Dispose();}
    }

    private static bool ValidSha(string? sha)=>sha is {Length:64} && sha.All(Uri.IsHexDigit);
    private static async Task<string> HashFileAsync(string path,CancellationToken token)
    {
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,token));
    }
}
