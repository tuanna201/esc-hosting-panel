using System.Data;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using MySqlConnector;

namespace Esc.Panel.Agent;

internal static class BackupExecutionAction
{
    internal sealed record Artifact(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,ulong SizeBytes,string Sha256,string StorageKey,string State,string? ErrorCode);
    internal sealed record Result(bool Success,ulong TotalSizeBytes,string ManifestSha256,string? ErrorCode,IReadOnlyList<Artifact> Items);

    internal static async Task<Result> CreateAsync(Guid backupId,Guid siteId,string privateRoot,string documentRoot,
        BackupStorageConfig storage,IReadOnlyList<BackupLeaseItem> items,CancellationToken token)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_BACKUP", "Backup execution");
        if(backupId==Guid.Empty||siteId==Guid.Empty||items is null||items.Count>101)throw new ArgumentException("Invalid backup plan.");
        var backupRoot=RequiredSafeDirectory(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_BACKUP_ROOT","ESC_AGENT_LAB_BACKUP_ROOT"));
        if(!HasBackupSpace(backupRoot))
            return new(false,0,new string('0',64),"backup-low-disk",items.OrderBy(x=>x.ItemId).Select(x=>FailedArtifact(x,"backup-low-disk")).ToArray());
        var siteStorage=Path.Combine(backupRoot,siteId.ToString("N"));
        var setStorage=Path.Combine(siteStorage,backupId.ToString("N"));
        Directory.CreateDirectory(siteStorage);EnsureNoReparse(new DirectoryInfo(siteStorage));
        if(Directory.Exists(setStorage))throw new InvalidOperationException("Backup storage already exists.");
        Directory.CreateDirectory(setStorage);EnsureNoReparse(new DirectoryInfo(setStorage));

        var results=new List<Artifact>();
        try
        {
            var abortRemaining=false;
            foreach(var item in items.OrderBy(x=>x.ItemId))
            {
                token.ThrowIfCancellationRequested();
                if(abortRemaining)
                {
                    results.Add(FailedArtifact(item,"backup-skipped"));
                    continue;
                }
                try
                {
                    Artifact artifact=item.Kind switch
                    {
                        "files" => await BackupFilesAsync(item,siteId,privateRoot,documentRoot,backupRoot,setStorage,token),
                        "database" => await BackupDatabaseAsync(item,backupRoot,setStorage,token),
                        _ => throw new InvalidOperationException("Unsupported backup item.")
                    };
                    results.Add(artifact);
                }
                catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
                catch
                {
                    results.Add(FailedArtifact(item,"backup-item-failed"));
                    abortRemaining=true;
                }
            }

            var success=results.Count==items.Count&&results.All(x=>x.State=="succeeded");
            if(success && storage.Provider=="s3")
            {
                for(var i=0;i<results.Count;i++)
                {
                    var artifact=results[i];
                    var localPath=Path.Combine(Path.GetFullPath(backupRoot),artifact.StorageKey.Replace('/',Path.DirectorySeparatorChar));
                    var fileName=Path.GetFileName(localPath);
                    var remoteKey=await BackupStorageAction.PublishFileAsync(storage,backupRoot,siteId,backupId,localPath,fileName,token);
                    results[i]=artifact with { StorageKey=remoteKey };
                }
            }

            var manifestModel=new
            {
                version=1,
                backupId,
                siteId,
                storage=storage.Provider,
                createdUtc=DateTime.UtcNow,
                artifacts=results.OrderBy(x=>x.ItemId).Select(x=>new{x.ItemId,x.Kind,x.DatabaseId,x.Engine,x.SizeBytes,x.Sha256,x.StorageKey,x.State,x.ErrorCode}).ToArray()
            };
            var manifestBytes=JsonSerializer.SerializeToUtf8Bytes(manifestModel,new JsonSerializerOptions{WriteIndented=false});
            var manifestSha=Convert.ToHexString(SHA256.HashData(manifestBytes));
            var manifestPath=Path.Combine(setStorage,"manifest.json");
            await File.WriteAllBytesAsync(manifestPath,manifestBytes,token);
            if(success)
                await BackupStorageAction.PublishFileAsync(storage,backupRoot,siteId,backupId,manifestPath,"manifest.json",token);
            var total=results.Aggregate(checked((ulong)manifestBytes.Length),(sum,x)=>checked(sum+x.SizeBytes));
            if(success && storage.Provider=="s3") BackupStorageAction.DeleteLocalStaging(backupRoot,siteId,backupId);
            return new(success,total,manifestSha,success?null:"backup-item-failed",results);
        }
        catch
        {
            if(storage.Provider=="s3")
                try{await BackupStorageAction.DeleteSetAsync(storage,backupRoot,siteId,backupId,CancellationToken.None);}catch{}
            var reported=results.Select(x=>x.ItemId).ToHashSet();
            foreach(var missing in items.Where(x=>!reported.Contains(x.ItemId)).OrderBy(x=>x.ItemId))
                results.Add(FailedArtifact(missing,"backup-skipped"));
            return new(false,0,new string('0',64),"backup-execution-failed",results);
        }
    }

    // Refuses to start when the backup volume would drop below the reserve (ESC_AGENT_BACKUP_MIN_FREE_MB, default 5 GiB).
    // UNC roots cannot be measured by DriveInfo; they are left to the share's own quota.
    private static bool HasBackupSpace(string backupRoot)
    {
        try
        {
            var volume=Path.GetPathRoot(Path.GetFullPath(backupRoot));
            if(string.IsNullOrEmpty(volume)||volume.StartsWith(@"\\",StringComparison.Ordinal))return true;
            return Esc.Panel.Core.BackupDiskPolicy.HasEnough((ulong)new DriveInfo(volume).AvailableFreeSpace,Esc.Panel.Core.BackupDiskPolicy.ReserveBytes(Environment.GetEnvironmentVariable("ESC_AGENT_BACKUP_MIN_FREE_MB")));
        }
        catch{return false;}
    }

    private static Artifact FailedArtifact(BackupLeaseItem item,string errorCode) =>
        new(item.ItemId,item.Kind,item.DatabaseId,item.Engine,0,new string('0',64),"failed/"+item.ItemId.ToString("N"),"failed",errorCode);

    internal sealed record BackupLeaseItem(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,string? DatabaseName);

    private sealed record FileManifestEntry(string Path,long Size,string Sha256);

    private static async Task<Artifact> BackupFilesAsync(BackupLeaseItem item,Guid siteId,string privateRoot,string documentRoot,string backupRoot,string setStorage,CancellationToken token)
    {
        const string manifestEntryName=".esc-backup-files-manifest.json";
        var source=ResolveDocumentRoot(siteId,privateRoot,documentRoot);
        var path=Path.Combine(setStorage,"files.zip");
        var fileManifest=new List<FileManifestEntry>();
        await using(var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan))
        using(var archive=new ZipArchive(output,ZipArchiveMode.Create,leaveOpen:false,entryNameEncoding:Encoding.UTF8))
        {
            foreach(var file in EnumerateFilesSafe(source,token).OrderBy(x=>x,StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                var relative=Path.GetRelativePath(source,file).Replace('\\','/');
                if(string.Equals(relative,manifestEntryName,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Reserved backup manifest filename exists in website.");
                var info=new FileInfo(file);
                if(info.Length>2L*1024*1024*1024)throw new InvalidOperationException("Individual file exceeds backup limit.");
                var entry=archive.CreateEntry(relative,CompressionLevel.Fastest);
                entry.LastWriteTime=new DateTimeOffset(info.LastWriteTimeUtc);
                await using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
                await using var target=entry.Open();
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer=new byte[1024*1024];
                long copied=0;
                while(true)
                {
                    var read=await input.ReadAsync(buffer.AsMemory(0,buffer.Length),token);
                    if(read==0)break;
                    await target.WriteAsync(buffer.AsMemory(0,read),token);
                    hash.AppendData(buffer,0,read);
                    copied+=read;
                }
                fileManifest.Add(new(relative,copied,Convert.ToHexString(hash.GetHashAndReset())));
            }
            var manifestEntry=archive.CreateEntry(manifestEntryName,CompressionLevel.Optimal);
            await using var manifestStream=manifestEntry.Open();
            await JsonSerializer.SerializeAsync(manifestStream,new {version=1,files=fileManifest},cancellationToken:token);
        }
        return await ArtifactFromFileAsync(item,path,backupRoot,token);
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root,CancellationToken token)
    {
        var pending=new Stack<DirectoryInfo>();pending.Push(new DirectoryInfo(root));
        while(pending.Count>0)
        {
            token.ThrowIfCancellationRequested();
            var dir=pending.Pop();EnsureNoReparse(dir);
            foreach(var entry in dir.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if((entry.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Reparse point in backup tree.");
                if(entry is DirectoryInfo child)pending.Push(child);
                else if(entry is FileInfo file)yield return file.FullName;
            }
        }
    }

    private static async Task<Artifact> BackupDatabaseAsync(BackupLeaseItem item,string backupRoot,string setStorage,CancellationToken token)
    {
        if(item.DatabaseId is null||string.IsNullOrWhiteSpace(item.Engine)||string.IsNullOrWhiteSpace(item.DatabaseName))
            throw new InvalidOperationException("Invalid database backup item.");
        var extension=item.Engine=="sqlserver"?".bak":".sql";
        var path=Path.Combine(setStorage,"db-"+item.DatabaseId.Value.ToString("N")+extension);
        if(item.Engine=="sqlserver")await BackupSqlServerAsync(item.DatabaseName,path,token);
        else if(item.Engine is "mysql" or "mariadb")await BackupMySqlAsync(item.Engine,item.DatabaseName,path,setStorage,token);
        else throw new InvalidOperationException("Unsupported database engine.");
        return await ArtifactFromFileAsync(item,path,backupRoot,token);
    }

    private static async Task BackupSqlServerAsync(string databaseName,string path,CancellationToken token)
    {
        if(!AgentExecutionPolicy.Allows("ESC_SQL_LAB_CONFIRM"))throw new InvalidOperationException("SQL Server backup is not enabled.");
        var connection=AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_SQL_CONNECTION","ESC_SQL_LAB_CONNECTION")??throw new InvalidOperationException("SQL Server connection missing.");
        var builder=new SqlConnectionStringBuilder(connection);
        if(!(builder.DataSource.Equals("localhost",StringComparison.OrdinalIgnoreCase)||builder.DataSource.StartsWith("localhost\\",StringComparison.OrdinalIgnoreCase)||builder.DataSource=="127.0.0.1"))
            throw new InvalidOperationException("SQL Server backup must be local.");
        builder.InitialCatalog="master";builder.Pooling=false;builder.Enlist=false;builder.ConnectTimeout=10;
        await using var conn=new SqlConnection(builder.ConnectionString);await conn.OpenAsync(token);
        await using(var exists=conn.CreateCommand()){exists.CommandText="SELECT DB_ID(@db)";exists.Parameters.Add("@db",SqlDbType.NVarChar,128).Value=databaseName;if(await exists.ExecuteScalarAsync(token) is DBNull or null)throw new InvalidOperationException("Database missing.");}
        var escaped=databaseName.Replace("]","]]");
        await using(var backup=conn.CreateCommand()){backup.CommandTimeout=1800;backup.CommandText=$"BACKUP DATABASE [{escaped}] TO DISK=@path WITH COPY_ONLY,CHECKSUM,INIT";backup.Parameters.Add("@path",SqlDbType.NVarChar,260).Value=path;await backup.ExecuteNonQueryAsync(token);}
        await using(var verify=conn.CreateCommand()){verify.CommandTimeout=1800;verify.CommandText="RESTORE VERIFYONLY FROM DISK=@path WITH CHECKSUM";verify.Parameters.Add("@path",SqlDbType.NVarChar,260).Value=path;await verify.ExecuteNonQueryAsync(token);}
    }

    private static async Task BackupMySqlAsync(string engine,string databaseName,string path,string setStorage,CancellationToken token)
    {
        if(!AgentExecutionPolicy.Allows("ESC_MYSQL_LAB_CONFIRM"))throw new InvalidOperationException("MySQL backup is not enabled.");
        var connection=AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_MYSQL_CONNECTION","ESC_MYSQL_LAB_CONNECTION")??throw new InvalidOperationException("MySQL connection missing.");
        var builder=new MySqlConnectionStringBuilder(connection);
        if(!(builder.Server=="127.0.0.1"||builder.Server.Equals("localhost",StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("MySQL backup must be local.");
        var exeVariable=engine=="mariadb"?AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_MARIADB_DUMP_EXE","ESC_MARIADB_LAB_DUMP_EXE"):AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_MYSQL_DUMP_EXE","ESC_MYSQL_LAB_DUMP_EXE");
        var exe=RequiredSafeFile(exeVariable);
        var optionPath=Path.Combine(setStorage,".dump-"+Guid.NewGuid().ToString("N")+".cnf");
        try
        {
            var option=$"[client]\nhost={builder.Server}\nport={builder.Port}\nuser={builder.UserID}\npassword={builder.Password.Replace("\n","").Replace("\r","")}\n";
            File.WriteAllText(optionPath,option,new UTF8Encoding(false));ProtectAdminFile(optionPath);
            var info=new ProcessStartInfo{FileName=exe,UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardOutput=false};
            info.ArgumentList.Add("--defaults-extra-file="+optionPath);
            info.ArgumentList.Add("--single-transaction");info.ArgumentList.Add("--routines");info.ArgumentList.Add("--triggers");info.ArgumentList.Add("--events");info.ArgumentList.Add("--hex-blob");
            info.ArgumentList.Add("--result-file="+path);info.ArgumentList.Add(databaseName);
            using var process=Process.Start(info)??throw new InvalidOperationException("Unable to start database dump.");
            var stderrTask=process.StandardError.ReadToEndAsync(token);
            await process.WaitForExitAsync(token);
            var stderr=await stderrTask;
            if(process.ExitCode!=0||!File.Exists(path)||new FileInfo(path).Length==0)throw new InvalidOperationException("Database dump failed.");
            if(stderr.Length>8192)throw new InvalidOperationException("Database dump produced excessive diagnostic output.");
        }
        finally{try{if(File.Exists(optionPath))File.Delete(optionPath);}catch{}}
    }

    private static async Task<Artifact> ArtifactFromFileAsync(BackupLeaseItem item,string path,string backupRoot,CancellationToken token)
    {
        var info=new FileInfo(path);if(!info.Exists||info.Length<1)throw new InvalidOperationException("Backup artifact missing.");
        await using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
        var hash=await SHA256.HashDataAsync(stream,token);
        var storage=Path.GetRelativePath(backupRoot,path).Replace('\\','/');
        return new(item.ItemId,item.Kind,item.DatabaseId,item.Engine,checked((ulong)info.Length),Convert.ToHexString(hash),storage,"succeeded",null);
    }

    private static string ResolveDocumentRoot(Guid siteId,string privateRoot,string relative)
    {
        if(!Path.IsPathFullyQualified(privateRoot))throw new InvalidOperationException("Private root required.");
        var siteRoot=Path.Combine(Path.GetFullPath(privateRoot),IisPoolCreateStep.PoolName(siteId));
        var basePath=Path.GetFullPath(siteRoot);
        if(string.IsNullOrWhiteSpace(relative)||Path.IsPathRooted(relative)||relative.Contains('\\')||relative.Contains(':'))throw new InvalidOperationException("Invalid document root.");
        var target=relative=="."?basePath:Path.GetFullPath(relative.Split('/',StringSplitOptions.RemoveEmptyEntries).Aggregate(basePath,Path.Combine));
        if(!string.Equals(target,basePath,StringComparison.OrdinalIgnoreCase)&&!target.StartsWith(basePath+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Document root escapes site.");
        EnsureNoReparse(new DirectoryInfo(basePath));EnsureNoReparse(new DirectoryInfo(target));return target;
    }
    private static string RequiredSafeDirectory(string variable){var p=Environment.GetEnvironmentVariable(variable);if(string.IsNullOrWhiteSpace(p)||!Path.IsPathFullyQualified(p)||!Directory.Exists(p))throw new InvalidOperationException(variable+" missing.");var d=new DirectoryInfo(Path.GetFullPath(p));EnsureNoReparse(d);return d.FullName;}
    private static string RequiredSafeFile(string variable){var p=Environment.GetEnvironmentVariable(variable);if(string.IsNullOrWhiteSpace(p)||!Path.IsPathFullyQualified(p)||!File.Exists(p)||(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException(variable+" missing.");return Path.GetFullPath(p);}
    private static void EnsureNoReparse(DirectoryInfo d){if(!d.Exists||(d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Unsafe backup path.");}
    private static void ProtectAdminFile(string path){var acl=new FileSecurity();acl.SetAccessRuleProtection(true,false);var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);var admins=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);acl.SetOwner(admins);acl.AddAccessRule(new FileSystemAccessRule(system,FileSystemRights.FullControl,AccessControlType.Allow));acl.AddAccessRule(new FileSystemAccessRule(admins,FileSystemRights.FullControl,AccessControlType.Allow));new FileInfo(path).SetAccessControl(acl);}
}
