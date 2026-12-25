using System.Security.Cryptography;
using System.Text;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

/// <summary>
/// Staging preflight for a deprovisioned managed site. Nothing in this type
/// deletes customer data, recreates IIS bindings or starts application pools.
/// </summary>
internal static class RetainedWebsitePreflight
{
    internal sealed record FileEvidence(string RelativePath,long SizeBytes,string Sha256);
    internal sealed record Snapshot(string SiteRoot,string DocumentRoot,string ManifestSha256,
        IReadOnlyList<FileEvidence> Files,long TotalBytes);

    internal static async Task<Snapshot> CaptureAsync(Guid siteId,string privateRoot,string documentRoot,
        int maxFiles=100000,long maxBytes=20L*1024*1024*1024,CancellationToken token=default)
    {
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_REACTIVATE")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Explicit disposable-VM reactivation gate required.");
        if(siteId==Guid.Empty || !Path.IsPathFullyQualified(privateRoot) ||
           string.IsNullOrWhiteSpace(documentRoot) || Path.IsPathRooted(documentRoot))
            throw new ArgumentException("Invalid retained site path.");
        var name=IisPoolCreateStep.PoolName(siteId);
        var root=Path.GetFullPath(Path.Combine(privateRoot,name));
        var ancestor=Path.GetFullPath(privateRoot);
        if(!root.StartsWith(ancestor.TrimEnd(Path.DirectorySeparatorChar)+Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Site outside private root.");
        var relative=documentRoot.Replace('\\','/');
        var components=relative=="."?Array.Empty<string>():relative.Split('/');
        if(components.Length>8 || components.Any(p=>p is "" or "." or ".." ||
           p.Length>63 || p.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))))
            throw new InvalidOperationException("Invalid document root.");
        var content=components.Aggregate(root,Path.Combine);
        content=Path.GetFullPath(content);
        if(content!=root && !content.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Document root escapes managed site.");
        VerifyDirectoryChain(root,content);
        using(var manager=new ServerManager())
        {
            if(manager.Sites[name] is not null || manager.ApplicationPools[name] is not null)
                throw new InvalidOperationException("Managed IIS objects still exist; manual reconciliation required.");
        }
        var evidence=new List<FileEvidence>();
        long total=0;
        async Task Walk(string folder)
        {
            token.ThrowIfCancellationRequested();
            foreach(var entry in Directory.EnumerateFileSystemEntries(folder).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var attr=File.GetAttributes(entry);
                if((attr & FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Junction/reparse point in retained data.");
                if((attr & FileAttributes.Directory)!=0)
                {
                    await Walk(entry);
                    continue;
                }
                if((attr & FileAttributes.Normal)==0 && (attr & FileAttributes.Archive)==0 &&
                   (attr & FileAttributes.ReadOnly)==0)throw new InvalidOperationException("Unsupported file attribute.");
                if(evidence.Count>=maxFiles)throw new InvalidOperationException("Retained file count exceeds configured cap.");
                var info=new FileInfo(entry);
                if(info.Length<0 || total>maxBytes-info.Length)throw new InvalidOperationException("Retained data exceeds size cap.");
                total+=info.Length;
                await using var stream=new FileStream(entry,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
                var hash=await SHA256.HashDataAsync(stream,token);
                if(stream.Length!=info.Length || info.Length!=new FileInfo(entry).Length)
                    throw new InvalidOperationException("Retained file changed during snapshot.");
                var relativePath=Path.GetRelativePath(root,entry).Replace('\\','/');
                evidence.Add(new(relativePath,info.Length,Convert.ToHexString(hash)));
            }
        }
        await Walk(root);
        var canonical=string.Join("\n",evidence.OrderBy(e=>e.RelativePath,StringComparer.Ordinal)
          .Select(e=>e.RelativePath+"\t"+e.SizeBytes+"\t"+e.Sha256))+"\n";
        var manifest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        return new(root,content,manifest,evidence,total);
    }

    internal static void VerifyMatchesBackup(Snapshot snapshot,string expectedManifestSha256)
    {
        if(expectedManifestSha256 is null || expectedManifestSha256.Length!=64 ||
           !expectedManifestSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("Expected SHA-256 checksum required.");
        if(!CryptographicOperations.FixedTimeEquals(
          Convert.FromHexString(snapshot.ManifestSha256),Convert.FromHexString(expectedManifestSha256)))
            throw new InvalidOperationException("Snapshot does not match approved file manifest; do not reactivate.");
    }

    private static void VerifyDirectoryChain(string siteRoot,string content)
    {
        foreach(var path in new[]{siteRoot,content})
        {
            var info=new DirectoryInfo(path);
            if(!info.Exists)throw new InvalidOperationException("Retained directory missing.");
            for(var current=info;current is not null;current=current.Parent)
                if((current.Attributes & FileAttributes.ReparsePoint)!=0)
                    throw new InvalidOperationException("Retained directory contains a junction/reparse point.");
        }
    }
}
