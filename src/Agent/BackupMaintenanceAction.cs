using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Esc.Panel.Agent;

internal static class BackupMaintenanceAction
{
    internal sealed record ExportItem(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,ulong SizeBytes,string Sha256,string StorageKey);
    internal sealed record ExportResult(string Path,ulong SizeBytes,string Sha256);

    internal static async Task CleanupExpiredAsync(
        Guid backupId,
        Guid siteId,
        BackupStorageConfig storage,
        CancellationToken token)
    {
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_RETENTION")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Retention cleanup gate is disabled.");
        var backupRoot=RequiredSafeDirectory("ESC_AGENT_LAB_BACKUP_ROOT");
        await BackupStorageAction.DeleteSetAsync(storage,backupRoot,siteId,backupId,token);
    }

    internal static async Task<ExportResult> CreateExportAsync(
        Guid exportId,
        Guid backupId,
        Guid siteId,
        string expectedManifestSha,
        BackupStorageConfig storage,
        IReadOnlyList<ExportItem> items,
        CancellationToken token)
    {
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_EXPORT")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Backup export gate is disabled.");
        if(exportId==Guid.Empty||backupId==Guid.Empty||siteId==Guid.Empty||items is null||items.Count is <1 or >101||!ValidSha(expectedManifestSha))
            throw new ArgumentException("Invalid export request.");

        var backupRoot=RequiredSafeDirectory("ESC_AGENT_LAB_BACKUP_ROOT");
        var workRoot=Path.Combine(backupRoot,".exports",exportId.ToString("N"));
        if(Directory.Exists(workRoot))SafeDeleteTree(workRoot);
        Directory.CreateDirectory(workRoot);EnsureNoReparse(new DirectoryInfo(workRoot));

        try
        {
            var manifestPath=Path.Combine(workRoot,"manifest.json");
            await BackupStorageAction.MaterializeManifestAsync(storage,backupRoot,siteId,backupId,manifestPath,token);
            if(!string.Equals(await Sha256Async(manifestPath,token),expectedManifestSha,StringComparison.Ordinal))
                throw new InvalidOperationException("Export manifest checksum mismatch.");

            var localItems=new List<(ExportItem Item,string Path,string Name)>();
            foreach(var item in items.OrderBy(x=>x.ItemId))
            {
                if(!ValidSha(item.Sha256)||item.SizeBytes>1099511627776UL)throw new InvalidOperationException("Invalid export artifact.");
                var name=item.Kind=="files"?"files.zip":item.Engine=="sqlserver"
                    ?"db-"+item.DatabaseId?.ToString("N")+".bak"
                    :"db-"+item.DatabaseId?.ToString("N")+".sql";
                var path=Path.Combine(workRoot,name);
                await BackupStorageAction.MaterializeFileAsync(storage,backupRoot,siteId,backupId,item.StorageKey,path,token);
                var info=new FileInfo(path);
                if(!info.Exists||checked((ulong)info.Length)!=item.SizeBytes||!string.Equals(await Sha256Async(path,token),item.Sha256,StringComparison.Ordinal))
                    throw new InvalidOperationException("Export artifact verification failed.");
                localItems.Add((item,path,name));
            }

            var exportInfo=JsonSerializer.SerializeToUtf8Bytes(new
            {
                version=1,
                exportId,
                backupId,
                siteId,
                createdUtc=DateTime.UtcNow,
                sourceStorage=storage.Provider,
                manifestSha256=expectedManifestSha,
                artifacts=items.Select(x=>new{x.ItemId,x.Kind,x.DatabaseId,x.Engine,x.SizeBytes,x.Sha256}).ToArray()
            });
            var exportInfoPath=Path.Combine(workRoot,"export.json");
            await File.WriteAllBytesAsync(exportInfoPath,exportInfo,token);

            var zipPath=Path.Combine(Path.GetDirectoryName(workRoot)!,exportId.ToString("N")+".escbackup.zip");
            if(File.Exists(zipPath))File.Delete(zipPath);
            await using(var output=new FileStream(zipPath,FileMode.CreateNew,FileAccess.Write,FileShare.None,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan))
            using(var archive=new ZipArchive(output,ZipArchiveMode.Create,false))
            {
                await AddFileAsync(archive,manifestPath,"manifest.json",token);
                await AddFileAsync(archive,exportInfoPath,"export.json",token);
                foreach(var item in localItems)await AddFileAsync(archive,item.Path,"artifacts/"+item.Name,token);
            }
            var infoZip=new FileInfo(zipPath);
            return new(zipPath,checked((ulong)infoZip.Length),await Sha256Async(zipPath,token));
        }
        finally
        {
            try{if(Directory.Exists(workRoot))SafeDeleteTree(workRoot);}catch{}
        }
    }

    internal static void DeleteExportFile(string path)
    {
        try
        {
            if(File.Exists(path)&&(File.GetAttributes(path)&FileAttributes.ReparsePoint)==0)File.Delete(path);
        }
        catch{}
    }

    private static async Task AddFileAsync(ZipArchive archive,string source,string name,CancellationToken token)
    {
        var entry=archive.CreateEntry(name,CompressionLevel.Fastest);
        await using var input=new FileStream(source,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        await using var output=entry.Open();
        await input.CopyToAsync(output,1024*1024,token);
    }

    private static async Task<string> Sha256Async(string path,CancellationToken token)
    {
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream,token));
    }
    private static bool ValidSha(string? value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigit)&&value==value.ToUpperInvariant();
    private static string RequiredSafeDirectory(string variable){var p=Environment.GetEnvironmentVariable(variable);if(string.IsNullOrWhiteSpace(p)||!Path.IsPathFullyQualified(p)||!Directory.Exists(p))throw new InvalidOperationException(variable+" missing.");var d=new DirectoryInfo(Path.GetFullPath(p));EnsureNoReparse(d);return d.FullName;}
    private static void EnsureNoReparse(DirectoryInfo d){if(!d.Exists||(d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Unsafe backup directory.");}
    private static void SafeDeleteTree(string path){var d=new DirectoryInfo(path);if(!d.Exists)return;EnsureNoReparse(d);foreach(var x in d.EnumerateFileSystemInfos()){if((x.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Refusing to delete reparse point.");if(x is DirectoryInfo child)SafeDeleteTree(child.FullName);else x.Delete();}d.Delete();}
}
