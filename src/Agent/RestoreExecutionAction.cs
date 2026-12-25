using System.Data;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Web.Administration;
using MySqlConnector;

namespace Esc.Panel.Agent;

internal static class RestoreExecutionAction
{
    internal sealed record RestoreLeaseItem(Guid ItemId,string Kind,Guid? DatabaseId,string? Engine,string? DatabaseName,string? LoginName,ulong SizeBytes,string Sha256,string StorageKey);
    internal sealed record Result(bool Success,string? ErrorCode);

    private sealed class PreparedRestore(
        Func<CancellationToken,Task> apply,
        Func<CancellationToken,Task> rollback,
        Func<CancellationToken,Task> commit,
        Func<CancellationToken,Task> cleanup)
    {
        internal Task ApplyAsync(CancellationToken token)=>apply(token);
        internal Task RollbackAsync(CancellationToken token)=>rollback(token);
        internal Task CommitAsync(CancellationToken token)=>commit(token);
        internal Task CleanupAsync(CancellationToken token)=>cleanup(token);
    }

    internal static async Task<Result> ExecuteAsync(Guid operationId,Guid backupId,Guid siteId,string privateRoot,string documentRoot,string expectedManifestSha,
        BackupStorageConfig storage,IReadOnlyList<RestoreLeaseItem> items,CancellationToken token,Guid? artifactSiteId=null,Guid? artifactBackupId=null)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_RESTORE", "Restore execution");
        if(operationId==Guid.Empty||backupId==Guid.Empty||siteId==Guid.Empty||items is null||items.Count is <1 or >101||!ValidSha(expectedManifestSha))
            throw new ArgumentException("Invalid restore plan.");

        if(artifactSiteId.HasValue!=artifactBackupId.HasValue || artifactSiteId==Guid.Empty || artifactBackupId==Guid.Empty)
            throw new ArgumentException("Invalid artifact origin.");
        var sourceSite=artifactSiteId??siteId;
        var sourceBackup=artifactBackupId??backupId;
        var backupRoot=RequiredSafeDirectory(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_BACKUP_ROOT","ESC_AGENT_LAB_BACKUP_ROOT"));
        // SQL Server 2017 cannot open backup files through a dot-prefixed directory on Windows.
        var cacheRoot=Path.Combine(backupRoot,"restore-cache",operationId.ToString("N"));
        if(Directory.Exists(cacheRoot))SafeDeleteTree(cacheRoot);
        Directory.CreateDirectory(cacheRoot);EnsureNoReparse(new DirectoryInfo(cacheRoot));

        try
        {
            var manifestPath=Path.Combine(cacheRoot,"manifest.json");
            await BackupStorageAction.MaterializeManifestAsync(storage,backupRoot,sourceSite,sourceBackup,manifestPath,token);
            if(!string.Equals(await Sha256Async(manifestPath,token),expectedManifestSha,StringComparison.Ordinal))
                return new(false,"manifest-checksum-mismatch");

            var verified=new Dictionary<Guid,string>();
            foreach(var item in items)
            {
                if(item.ItemId==Guid.Empty||!ValidSha(item.Sha256)||item.SizeBytes>1099511627776UL)
                    return new(false,"invalid-artifact");
                var extension=item.Kind=="files"?".zip":item.Engine=="sqlserver"?".bak":".sql";
                var path=Path.Combine(cacheRoot,item.ItemId.ToString("N")+extension);
                await BackupStorageAction.MaterializeFileAsync(storage,backupRoot,sourceSite,sourceBackup,item.StorageKey,path,token);
                var info=new FileInfo(path);
                if(!info.Exists||checked((ulong)info.Length)!=item.SizeBytes)return new(false,"artifact-size-mismatch");
                if(!string.Equals(await Sha256Async(path,token),item.Sha256,StringComparison.Ordinal))return new(false,"artifact-checksum-mismatch");
                verified.Add(item.ItemId,path);
            }

            var prepared=new List<PreparedRestore>();
            try
            {
                foreach(var item in items.OrderBy(x=>x.Kind,StringComparer.Ordinal).ThenBy(x=>x.ItemId))
                {
                    token.ThrowIfCancellationRequested();
                    if(item.Kind=="files")
                        prepared.Add(await PrepareFilesAsync(operationId,siteId,privateRoot,documentRoot,verified[item.ItemId],token));
                    else if(item.Kind=="database"&&item.DatabaseId is not null&&item.Engine is not null&&item.DatabaseName is not null&&item.LoginName is not null)
                        prepared.Add(item.Engine=="sqlserver"
                            ? await PrepareSqlServerAsync(operationId,item.DatabaseId.Value,item.DatabaseName,item.LoginName,verified[item.ItemId],backupRoot,token)
                            : item.Engine is "mysql" or "mariadb"
                                ? await PrepareMySqlAsync(operationId,item.DatabaseId.Value,item.Engine,item.DatabaseName,item.LoginName,verified[item.ItemId],backupRoot,token)
                                : throw new InvalidOperationException("Unsupported restore database engine."));
                    else throw new InvalidOperationException("Invalid restore artifact.");
                }
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){await CleanupPreparedAsync(prepared);throw;}
            catch{await CleanupPreparedAsync(prepared);return new(false,"restore-staging-failed");}

            var applied=new List<PreparedRestore>();
            try
            {
                foreach(var item in prepared)
                {
                    token.ThrowIfCancellationRequested();
                    await item.ApplyAsync(token);
                    applied.Add(item);
                }
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested)
            {
                await RollbackAppliedAsync(applied);
                await CleanupPreparedAsync(prepared);
                throw;
            }
            catch
            {
                var rollbackOk=await RollbackAppliedAsync(applied);
                await CleanupPreparedAsync(prepared);
                return new(false,rollbackOk?"restore-cutover-failed":"restore-rollback-failed");
            }

            var commitOk=true;
            foreach(var item in prepared)
            {
                try{await item.CommitAsync(CancellationToken.None);}
                catch{commitOk=false;}
            }
            return commitOk?new(true,null):new(false,"restore-cleanup-needs-attention");
        }
        finally
        {
            try{if(Directory.Exists(cacheRoot))SafeDeleteTree(cacheRoot);}catch{}
            TryDeleteEmpty(Path.GetDirectoryName(cacheRoot)!);
        }
    }

    private static async Task<PreparedRestore> PrepareFilesAsync(Guid operationId,Guid siteId,string privateRoot,string documentRoot,string archivePath,CancellationToken token)
    {
        const string embeddedManifest=".esc-backup-files-manifest.json";
        var target=ResolveDocumentRoot(siteId,privateRoot,documentRoot);
        var workBase=Path.Combine(Path.GetFullPath(privateRoot),".esc-restore",siteId.ToString("N"),operationId.ToString("N"));
        if(Directory.Exists(workBase))SafeDeleteTree(workBase);
        Directory.CreateDirectory(workBase);EnsureNoReparse(new DirectoryInfo(workBase));
        var stage=Path.Combine(workBase,"files-stage");
        var rollbackPath=Path.Combine(workBase,"files-rollback");
        var failedPath=Path.Combine(workBase,"files-failed");
        Directory.CreateDirectory(stage);
        const AccessControlSections securitySections = AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group;
        var sourceSecurity = new DirectoryInfo(target).GetAccessControl(securitySections);
        var originalSecurity = sourceSecurity.GetSecurityDescriptorSddlForm(securitySections);
        var hasProtectedDacl = sourceSecurity.AreAccessRulesProtected;
        ApplyFileRestoreSecurity(stage, originalSecurity, protectInheritedRules: !hasProtectedDacl);
        if (hasProtectedDacl) VerifyFileRestoreSecurity(stage, originalSecurity);

        var computed=new Dictionary<string,(long Size,string Sha)>(StringComparer.Ordinal);
        byte[]? fileManifestBytes=null;
        using(var archive=ZipFile.OpenRead(archivePath))
        {
            foreach(var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                var relative=ValidateArchiveEntry(entry.FullName);
                if(string.Equals(relative,embeddedManifest,StringComparison.Ordinal))
                {
                    if(entry.Length>16*1024*1024)throw new InvalidOperationException("Embedded file manifest too large.");
                    await using var source=entry.Open();
                    using var memory=new MemoryStream();
                    await source.CopyToAsync(memory,token);
                    fileManifestBytes=memory.ToArray();
                    continue;
                }
                if(entry.FullName.EndsWith("/",StringComparison.Ordinal))
                {
                    var directory=ResolveInside(stage,relative);
                    Directory.CreateDirectory(directory);EnsureNoReparse(new DirectoryInfo(directory));
                    continue;
                }
                var destination=ResolveInside(stage,relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                EnsurePathNoReparse(stage,Path.GetDirectoryName(destination)!);
                await using var input=entry.Open();
                await using var output=new FileStream(destination,FileMode.CreateNew,FileAccess.Write,FileShare.None,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer=new byte[1024*1024];long size=0;
                while(true){var read=await input.ReadAsync(buffer.AsMemory(),token);if(read==0)break;await output.WriteAsync(buffer.AsMemory(0,read),token);hash.AppendData(buffer,0,read);size+=read;}
                computed.Add(relative,(size,Convert.ToHexString(hash.GetHashAndReset())));
            }
        }
        if(fileManifestBytes is null)throw new InvalidOperationException("Embedded file manifest missing.");
        VerifyEmbeddedFileManifest(fileManifestBytes,computed);

        bool wasStarted=false;
        bool applied=false;
        async Task Apply(CancellationToken ct)
        {
            try
            {
                wasStarted=await StopManagedSiteAsync(siteId,target,ct);
                if(Directory.Exists(rollbackPath)||Directory.Exists(failedPath))throw new InvalidOperationException("Restore rollback path already exists.");
                Directory.Move(target,rollbackPath);
                try{Directory.Move(stage,target);}
                catch{Directory.Move(rollbackPath,target);throw;}
                EnsureNoReparse(new DirectoryInfo(target));
                VerifyManagedSiteRoot(siteId,target);
                if (!hasProtectedDacl) ApplyFileRestoreSecurity(target, originalSecurity, protectInheritedRules: false);
                VerifyFileRestoreSecurity(target, originalSecurity);
                if(wasStarted)await StartManagedSiteAsync(siteId,ct);
                applied=true;
            }
            catch
            {
                if(Directory.Exists(rollbackPath))
                {
                    try
                    {
                        await StopManagedSiteAsync(siteId,target,CancellationToken.None);
                        if(Directory.Exists(target)){Directory.Move(target,failedPath);}
                        Directory.Move(rollbackPath,target);
                        if(wasStarted)await StartManagedSiteAsync(siteId,CancellationToken.None);
                        if(Directory.Exists(failedPath))SafeDeleteTree(failedPath);
                    }catch{}
                }
                throw;
            }
        }
        async Task Rollback(CancellationToken ct)
        {
            if(!applied||!Directory.Exists(rollbackPath))return;
            await StopManagedSiteAsync(siteId,target,ct);
            if(Directory.Exists(failedPath))SafeDeleteTree(failedPath);
            if(Directory.Exists(target))Directory.Move(target,failedPath);
            Directory.Move(rollbackPath,target);
            VerifyManagedSiteRoot(siteId,target);
            if(wasStarted)await StartManagedSiteAsync(siteId,ct);
            if(Directory.Exists(failedPath))SafeDeleteTree(failedPath);
            applied=false;
        }
        Task Commit(CancellationToken _){if(Directory.Exists(rollbackPath))SafeDeleteTree(rollbackPath);TryDeleteEmpty(workBase);return Task.CompletedTask;}
        Task Cleanup(CancellationToken _){if(!applied&&Directory.Exists(stage))SafeDeleteTree(stage);TryDeleteEmpty(workBase);return Task.CompletedTask;}
        return new(Apply,Rollback,Commit,Cleanup);
    }

    private static void ApplyFileRestoreSecurity(string path, string descriptor, bool protectInheritedRules)
    {
        const AccessControlSections sections = AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group;
        // Loading the descriptor marks its sections for persistence on a different directory.
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(descriptor, sections);
        if (protectInheritedRules) security.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private static void VerifyFileRestoreSecurity(string path, string expected)
    {
        const AccessControlSections sections = AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group;
        const ControlFlags accessFlags = ControlFlags.DiscretionaryAclPresent | ControlFlags.DiscretionaryAclProtected;
        var actualDescriptor = new DirectoryInfo(path).GetAccessControl(sections).GetSecurityDescriptorSddlForm(sections);
        var actual = new RawSecurityDescriptor(actualDescriptor);
        var original = new RawSecurityDescriptor(expected);
        // NTFS can set the auto-inherited bookkeeping flag even when the protected DACL is unchanged.
        if (!Equals(actual.Owner, original.Owner) || !Equals(actual.Group, original.Group) ||
            (actual.ControlFlags & accessFlags) != (original.ControlFlags & accessFlags) ||
            !SameAccessRules(actual.DiscretionaryAcl, original.DiscretionaryAcl))
            throw new InvalidOperationException("Restore directory security differs from the original.");
    }

    private static bool SameAccessRules(RawAcl? left, RawAcl? right)
    {
        if (left is null || right is null) return left is null && right is null;
        if (left.BinaryLength != right.BinaryLength) return false;
        var leftBytes = new byte[left.BinaryLength];
        var rightBytes = new byte[right.BinaryLength];
        left.GetBinaryForm(leftBytes, 0);
        right.GetBinaryForm(rightBytes, 0);
        return leftBytes.AsSpan().SequenceEqual(rightBytes);
    }

    private static async Task<PreparedRestore> PrepareSqlServerAsync(Guid operationId,Guid databaseId,string databaseName,string loginName,string artifactPath,string backupRoot,CancellationToken token)
    {
        if(!AgentExecutionPolicy.Allows("ESC_SQL_LAB_CONFIRM"))throw new InvalidOperationException("SQL Server restore is not enabled.");
        var builder=SqlBuilder();
        var stageName="escrs_"+operationId.ToString("N")[..12]+"_"+databaseId.ToString("N")[..8];
        var rollbackPath=Path.Combine(EnsureRestoreWork(backupRoot,operationId),"rollback-"+databaseId.ToString("N")+".bak");
        await using(var conn=new SqlConnection(builder.ConnectionString))
        {
            await conn.OpenAsync(token);
            if(!await SqlDatabaseExistsAsync(conn,databaseName,token))throw new InvalidOperationException("Managed SQL database is missing.");
            await DropSqlDatabaseIfExistsAsync(conn,stageName,token);
            try
            {
                await AllowSqlStageReadAsync(conn, artifactPath, token);
                await RestoreSqlStageAsync(conn,artifactPath,stageName,operationId,token);
                await VerifySqlDatabaseAsync(conn,stageName,loginName,token);
            }
            finally{await DropSqlDatabaseIfExistsAsync(conn,stageName,CancellationToken.None);}
        }

        var rollbackCreated=false;var applied=false;
        async Task Apply(CancellationToken ct)
        {
            await using var conn=new SqlConnection(builder.ConnectionString);await conn.OpenAsync(ct);
            await BackupSqlDatabaseAsync(conn,databaseName,rollbackPath,ct);rollbackCreated=true;
            try
            {
                await RestoreSqlInPlaceAsync(conn,databaseName,artifactPath,ct);
                await VerifySqlDatabaseAsync(conn,databaseName,loginName,ct);
                applied=true;
            }
            catch
            {
                if(rollbackCreated)try{await RestoreSqlInPlaceAsync(conn,databaseName,rollbackPath,CancellationToken.None);await VerifySqlDatabaseAsync(conn,databaseName,loginName,CancellationToken.None);}catch{}
                throw;
            }
        }
        async Task Rollback(CancellationToken ct)
        {
            if(!applied||!rollbackCreated||!File.Exists(rollbackPath))return;
            await using var conn=new SqlConnection(builder.ConnectionString);await conn.OpenAsync(ct);
            await RestoreSqlInPlaceAsync(conn,databaseName,rollbackPath,ct);await VerifySqlDatabaseAsync(conn,databaseName,loginName,ct);applied=false;
        }
        Task Commit(CancellationToken _){if(File.Exists(rollbackPath))File.Delete(rollbackPath);return Task.CompletedTask;}
        Task Cleanup(CancellationToken _){if(!applied&&File.Exists(rollbackPath))File.Delete(rollbackPath);return Task.CompletedTask;}
        return new(Apply,Rollback,Commit,Cleanup);
    }

    private static async Task<PreparedRestore> PrepareMySqlAsync(Guid operationId,Guid databaseId,string engine,string databaseName,string loginName,string artifactPath,string backupRoot,CancellationToken token)
    {
        if(!AgentExecutionPolicy.Allows("ESC_MYSQL_LAB_CONFIRM"))throw new InvalidOperationException("MySQL restore is not enabled.");
        var builder=MySqlBuilder();
        var work=EnsureRestoreWork(backupRoot,operationId);
        var stageName="escr_"+operationId.ToString("N")[..12]+"_"+databaseId.ToString("N")[..8];
        var rollbackPath=Path.Combine(work,"rollback-"+databaseId.ToString("N")+".sql");
        await using(var conn=new MySqlConnection(builder.ConnectionString))
        {
            await conn.OpenAsync(token);
            if(!await MySqlDatabaseExistsAsync(conn,databaseName,token))throw new InvalidOperationException("Managed MySQL database is missing.");
            await DropMySqlDatabaseIfExistsAsync(conn,stageName,token);
            await CreateMySqlDatabaseAsync(conn,stageName,token);
        }
        try
        {
            await ImportMySqlAsync(engine,builder,stageName,artifactPath,work,token);
            await VerifyMySqlDatabaseAsync(builder,stageName,null,token);
        }
        finally
        {
            await using var conn=new MySqlConnection(builder.ConnectionString);await conn.OpenAsync(CancellationToken.None);await DropMySqlDatabaseIfExistsAsync(conn,stageName,CancellationToken.None);
        }

        var rollbackCreated=false;var applied=false;
        async Task Apply(CancellationToken ct)
        {
            await DumpMySqlAsync(engine,builder,databaseName,rollbackPath,work,ct);rollbackCreated=true;
            try
            {
                await RecreateMySqlDatabaseAsync(builder,databaseName,ct);
                await ImportMySqlAsync(engine,builder,databaseName,artifactPath,work,ct);
                await VerifyMySqlDatabaseAsync(builder,databaseName,loginName,ct);
                applied=true;
            }
            catch
            {
                if(rollbackCreated)try{await RecreateMySqlDatabaseAsync(builder,databaseName,CancellationToken.None);await ImportMySqlAsync(engine,builder,databaseName,rollbackPath,work,CancellationToken.None);await VerifyMySqlDatabaseAsync(builder,databaseName,loginName,CancellationToken.None);}catch{}
                throw;
            }
        }
        async Task Rollback(CancellationToken ct)
        {
            if(!applied||!rollbackCreated||!File.Exists(rollbackPath))return;
            await RecreateMySqlDatabaseAsync(builder,databaseName,ct);await ImportMySqlAsync(engine,builder,databaseName,rollbackPath,work,ct);await VerifyMySqlDatabaseAsync(builder,databaseName,loginName,ct);applied=false;
        }
        Task Commit(CancellationToken _){if(File.Exists(rollbackPath))File.Delete(rollbackPath);return Task.CompletedTask;}
        Task Cleanup(CancellationToken _){if(!applied&&File.Exists(rollbackPath))File.Delete(rollbackPath);return Task.CompletedTask;}
        return new(Apply,Rollback,Commit,Cleanup);
    }

    // Materialization creates a fresh file under the private restore cache. Its
    // ACL does not inherit the source backup's SQL Server service permissions.
    private static async Task AllowSqlStageReadAsync(SqlConnection conn, string path, CancellationToken token)
    {
        var file = new FileInfo(path);
        if (!file.Exists || !file.Extension.Equals(".bak", StringComparison.OrdinalIgnoreCase) ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Invalid SQL staging file.");

        await using var command = conn.CreateCommand();
        command.CommandText = "SELECT @@SERVICENAME";
        var instance = await command.ExecuteScalarAsync(token) as string;
        if (string.IsNullOrEmpty(instance) || instance.Any(c => c is '\\' or '/' || char.IsControl(c)))
            throw new InvalidOperationException("Invalid SQL service name.");
        var service = instance.Equals("MSSQLSERVER", StringComparison.OrdinalIgnoreCase)
            ? "MSSQLSERVER" : "MSSQL$" + instance;
        var sid = (SecurityIdentifier)new NTAccount("NT SERVICE", service).Translate(typeof(SecurityIdentifier));
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(acl);
    }

    private static async Task RestoreSqlStageAsync(SqlConnection conn,string backupPath,string stageName,Guid operationId,CancellationToken token)
    {
        var files=new List<(string Logical,string Type,string Physical)>();
        await using(var list=conn.CreateCommand()){list.CommandTimeout=300;list.CommandText="RESTORE FILELISTONLY FROM DISK=@path";list.Parameters.Add("@path",SqlDbType.NVarChar,260).Value=backupPath;await using var r=await list.ExecuteReaderAsync(token);var lo=r.GetOrdinal("LogicalName");var ty=r.GetOrdinal("Type");var ph=r.GetOrdinal("PhysicalName");while(await r.ReadAsync(token))files.Add((r.GetString(lo),r.GetString(ty),r.GetString(ph)));}
        if(files.Count is <1 or >64)throw new InvalidOperationException("Unexpected SQL backup file count.");
        string? defaultData=null,defaultLog=null;
        await using(var dirs=conn.CreateCommand()){dirs.CommandText="SELECT CONVERT(nvarchar(4000),SERVERPROPERTY('InstanceDefaultDataPath')),CONVERT(nvarchar(4000),SERVERPROPERTY('InstanceDefaultLogPath'))";await using var r=await dirs.ExecuteReaderAsync(token);if(await r.ReadAsync(token)){defaultData=r.IsDBNull(0)?null:r.GetString(0);defaultLog=r.IsDBNull(1)?null:r.GetString(1);}}
        var moves=new List<string>();
        for(var i=0;i<files.Count;i++)
        {
            var f=files[i];var root=f.Type=="L"?defaultLog:defaultData;root=string.IsNullOrWhiteSpace(root)?Path.GetDirectoryName(f.Physical):root;
            if(string.IsNullOrWhiteSpace(root)||!Path.IsPathFullyQualified(root))throw new InvalidOperationException("SQL default data path unavailable.");
            var ext=f.Type=="L"?".ldf":i==0?".mdf":".ndf";var path=Path.Combine(root,"escr_"+operationId.ToString("N")+"_"+i+ext);
            moves.Add("MOVE N'"+SqlLiteral(f.Logical)+"' TO N'"+SqlLiteral(path)+"'");
        }
        await using var restore=conn.CreateCommand();restore.CommandTimeout=1800;restore.CommandText="RESTORE DATABASE ["+SqlIdentifier(stageName)+"] FROM DISK=@path WITH CHECKSUM,"+string.Join(",",moves)+",RECOVERY";restore.Parameters.Add("@path",SqlDbType.NVarChar,260).Value=backupPath;await restore.ExecuteNonQueryAsync(token);
    }

    private static async Task BackupSqlDatabaseAsync(SqlConnection conn,string database,string path,CancellationToken token)
    {
        await using var cmd=conn.CreateCommand();cmd.CommandTimeout=1800;cmd.CommandText="BACKUP DATABASE ["+SqlIdentifier(database)+"] TO DISK=@path WITH COPY_ONLY,CHECKSUM,INIT";cmd.Parameters.Add("@path",SqlDbType.NVarChar,260).Value=path;await cmd.ExecuteNonQueryAsync(token);
        await using var verify=conn.CreateCommand();verify.CommandTimeout=1800;verify.CommandText="RESTORE VERIFYONLY FROM DISK=@path WITH CHECKSUM";verify.Parameters.Add("@path",SqlDbType.NVarChar,260).Value=path;await verify.ExecuteNonQueryAsync(token);
    }

    private static async Task RestoreSqlInPlaceAsync(SqlConnection conn,string database,string path,CancellationToken token)
    {
        var id=SqlIdentifier(database);
        try
        {
            await using(var single=conn.CreateCommand()){single.CommandTimeout=120;single.CommandText="ALTER DATABASE ["+id+"] SET SINGLE_USER WITH ROLLBACK IMMEDIATE";await single.ExecuteNonQueryAsync(token);}
            await using(var restore=conn.CreateCommand()){restore.CommandTimeout=1800;restore.CommandText="RESTORE DATABASE ["+id+"] FROM DISK=@path WITH REPLACE,CHECKSUM,RECOVERY";restore.Parameters.Add("@path",SqlDbType.NVarChar,260).Value=path;await restore.ExecuteNonQueryAsync(token);}
        }
        finally
        {
            try{await using var multi=conn.CreateCommand();multi.CommandTimeout=120;multi.CommandText="ALTER DATABASE ["+id+"] SET MULTI_USER";await multi.ExecuteNonQueryAsync(CancellationToken.None);}catch{}
        }
    }

    private static async Task VerifySqlDatabaseAsync(SqlConnection master,string database,string login,CancellationToken token)
    {
        await using(var check=master.CreateCommand()){check.CommandTimeout=1800;check.CommandText="DBCC CHECKDB (N'"+SqlLiteral(database)+"') WITH PHYSICAL_ONLY,NO_INFOMSGS";await check.ExecuteNonQueryAsync(token);}
        var builder=new SqlConnectionStringBuilder(master.ConnectionString){InitialCatalog=database};
        await using var db=new SqlConnection(builder.ConnectionString);await db.OpenAsync(token);
        await using var user=db.CreateCommand();user.CommandText="SELECT DATABASE_PRINCIPAL_ID(@name),CASE WHEN EXISTS(SELECT 1 FROM sys.database_principals WHERE name=@name AND sid=SUSER_SID(@name)) THEN 1 ELSE 0 END";user.Parameters.Add("@name",SqlDbType.NVarChar,128).Value=login;await using var r=await user.ExecuteReaderAsync(token);if(!await r.ReadAsync(token)||r.IsDBNull(0)||r.GetInt32(1)!=1)throw new InvalidOperationException("SQL user mapping verification failed.");
    }

    private static async Task<bool> SqlDatabaseExistsAsync(SqlConnection conn,string database,CancellationToken token){await using var c=conn.CreateCommand();c.CommandText="SELECT DB_ID(@db)";c.Parameters.Add("@db",SqlDbType.NVarChar,128).Value=database;return await c.ExecuteScalarAsync(token) is not DBNull and not null;}
    private static async Task DropSqlDatabaseIfExistsAsync(SqlConnection conn,string database,CancellationToken token){if(!await SqlDatabaseExistsAsync(conn,database,token))return;var id=SqlIdentifier(database);await using(var single=conn.CreateCommand()){single.CommandText="ALTER DATABASE ["+id+"] SET SINGLE_USER WITH ROLLBACK IMMEDIATE";await single.ExecuteNonQueryAsync(token);}await using var drop=conn.CreateCommand();drop.CommandText="DROP DATABASE ["+id+"]";await drop.ExecuteNonQueryAsync(token);}
    private static SqlConnectionStringBuilder SqlBuilder(){var value=AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_SQL_CONNECTION","ESC_SQL_LAB_CONNECTION")??throw new InvalidOperationException("SQL connection missing.");var b=new SqlConnectionStringBuilder(value);var source=b.DataSource;if(!(source.Equals("localhost",StringComparison.OrdinalIgnoreCase)||source.StartsWith("localhost\\",StringComparison.OrdinalIgnoreCase)||source=="127.0.0.1"))throw new InvalidOperationException("SQL restore must be local.");b.InitialCatalog="master";b.Pooling=false;b.Enlist=false;b.ConnectTimeout=10;return b;}

    private static MySqlConnectionStringBuilder MySqlBuilder(){var value=AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_MYSQL_CONNECTION","ESC_MYSQL_LAB_CONNECTION")??throw new InvalidOperationException("MySQL connection missing.");var b=new MySqlConnectionStringBuilder(value);if(!(b.Server=="127.0.0.1"||b.Server.Equals("localhost",StringComparison.OrdinalIgnoreCase)))throw new InvalidOperationException("MySQL restore must be local.");b.Database="";b.Pooling=false;b.ConnectionTimeout=10;b.SslMode=MySqlSslMode.Required;return b;}
    private static async Task<bool> MySqlDatabaseExistsAsync(MySqlConnection conn,string db,CancellationToken token){await using var c=conn.CreateCommand();c.CommandText="SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@db";c.Parameters.AddWithValue("@db",db);return Convert.ToInt64(await c.ExecuteScalarAsync(token))==1;}
    private static async Task CreateMySqlDatabaseAsync(MySqlConnection conn,string db,CancellationToken token){await using var c=conn.CreateCommand();c.CommandText="CREATE DATABASE `"+MySqlIdentifier(db)+"` CHARACTER SET utf8mb4 COLLATE utf8mb4_bin";await c.ExecuteNonQueryAsync(token);}
    private static async Task DropMySqlDatabaseIfExistsAsync(MySqlConnection conn,string db,CancellationToken token){await using var c=conn.CreateCommand();c.CommandText="DROP DATABASE IF EXISTS `"+MySqlIdentifier(db)+"`";await c.ExecuteNonQueryAsync(token);}
    private static async Task RecreateMySqlDatabaseAsync(MySqlConnectionStringBuilder b,string db,CancellationToken token){await using var c=new MySqlConnection(b.ConnectionString);await c.OpenAsync(token);await DropMySqlDatabaseIfExistsAsync(c,db,token);await CreateMySqlDatabaseAsync(c,db,token);}

    private static async Task VerifyMySqlDatabaseAsync(MySqlConnectionStringBuilder builder,string database,string? login,CancellationToken token)
    {
        await using var conn=new MySqlConnection(builder.ConnectionString);await conn.OpenAsync(token);
        if(!await MySqlDatabaseExistsAsync(conn,database,token))throw new InvalidOperationException("MySQL restored database missing.");
        var tables=new List<string>();await using(var q=conn.CreateCommand()){q.CommandText="SELECT TABLE_NAME FROM information_schema.TABLES WHERE TABLE_SCHEMA=@db AND TABLE_TYPE='BASE TABLE' ORDER BY TABLE_NAME LIMIT 5001";q.Parameters.AddWithValue("@db",database);await using var r=await q.ExecuteReaderAsync(token);while(await r.ReadAsync(token))tables.Add(r.GetString(0));}
        if(tables.Count>5000)throw new InvalidOperationException("Too many tables for restore verification.");
        foreach(var table in tables){await using var check=conn.CreateCommand();check.CommandText="CHECK TABLE `"+MySqlIdentifier(database)+"`.`"+MySqlIdentifier(table)+"` QUICK";await using var r=await check.ExecuteReaderAsync(token);var msgType=r.GetOrdinal("Msg_type");var msgText=r.GetOrdinal("Msg_text");while(await r.ReadAsync(token)){var msg=r.GetString(msgType);var text=r.GetString(msgText);if(msg.Equals("error",StringComparison.OrdinalIgnoreCase)||text.Contains("corrupt",StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("MySQL table verification failed.");}}
        if(login is not null){await using var grants=conn.CreateCommand();grants.CommandText="SHOW GRANTS FOR '"+MySqlLiteral(login)+"'@'localhost'";var found=false;await using var r=await grants.ExecuteReaderAsync(token);while(await r.ReadAsync(token)){var grant=r.GetString(0);if(grant.Contains(database,StringComparison.Ordinal))found=true;}if(!found)throw new InvalidOperationException("MySQL login grant verification failed.");}
    }

    private static async Task DumpMySqlAsync(string engine,MySqlConnectionStringBuilder builder,string database,string path,string work,CancellationToken token)
    {
        var exe=RequiredSafeFile(engine=="mariadb"?AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_MARIADB_DUMP_EXE","ESC_MARIADB_LAB_DUMP_EXE"):AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_MYSQL_DUMP_EXE","ESC_MYSQL_LAB_DUMP_EXE"));
        var options=WriteMySqlOptions(builder,work);
        try
        {
            var info=new ProcessStartInfo{FileName=exe,UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true};
            info.ArgumentList.Add("--defaults-extra-file="+options);info.ArgumentList.Add("--single-transaction");info.ArgumentList.Add("--routines");info.ArgumentList.Add("--triggers");info.ArgumentList.Add("--events");info.ArgumentList.Add("--hex-blob");info.ArgumentList.Add("--result-file="+path);info.ArgumentList.Add(database);
            using var p=Process.Start(info)??throw new InvalidOperationException("Unable to start MySQL dump.");var stderr=p.StandardError.ReadToEndAsync(token);await p.WaitForExitAsync(token);var diagnostic=await stderr;if(p.ExitCode!=0||!File.Exists(path)||new FileInfo(path).Length==0||diagnostic.Length>8192)throw new InvalidOperationException("MySQL safety dump failed.");
        }finally{try{File.Delete(options);}catch{}}
    }

    private static async Task ImportMySqlAsync(string engine,MySqlConnectionStringBuilder builder,string database,string dumpPath,string work,CancellationToken token)
    {
        var exe=RequiredSafeFile(engine=="mariadb"?AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_MARIADB_CLIENT_EXE","ESC_MARIADB_LAB_CLIENT_EXE"):AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_MYSQL_CLIENT_EXE","ESC_MYSQL_LAB_CLIENT_EXE"));
        var options=WriteMySqlOptions(builder,work);
        try
        {
            var info=new ProcessStartInfo{FileName=exe,UseShellExecute=false,CreateNoWindow=true,RedirectStandardError=true,RedirectStandardInput=true};
            info.ArgumentList.Add("--defaults-extra-file="+options);info.ArgumentList.Add("--database="+database);
            using var p=Process.Start(info)??throw new InvalidOperationException("Unable to start MySQL restore.");
            await using(var input=new FileStream(dumpPath,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan)){await input.CopyToAsync(p.StandardInput.BaseStream,1024*1024,token);p.StandardInput.Close();}
            var stderr=p.StandardError.ReadToEndAsync(token);await p.WaitForExitAsync(token);var diagnostic=await stderr;if(p.ExitCode!=0||diagnostic.Length>8192)throw new InvalidOperationException("MySQL restore import failed.");
        }finally{try{File.Delete(options);}catch{}}
    }

    private static string WriteMySqlOptions(MySqlConnectionStringBuilder b,string work){var path=Path.Combine(work,".mysql-"+Guid.NewGuid().ToString("N")+".cnf");var text=$"[client]\nhost={b.Server}\nport={b.Port}\nuser={b.UserID}\npassword={b.Password.Replace("\r","").Replace("\n","")}\n";File.WriteAllText(path,text,new UTF8Encoding(false));ProtectAdminFile(path);return path;}

    private static void VerifyEmbeddedFileManifest(byte[] bytes,Dictionary<string,(long Size,string Sha)> computed)
    {
        using var doc=JsonDocument.Parse(bytes);var root=doc.RootElement;if(!root.TryGetProperty("version",out var version)||version.GetInt32()!=1||!root.TryGetProperty("files",out var files)||files.ValueKind!=JsonValueKind.Array)throw new InvalidOperationException("Invalid embedded file manifest.");
        var expected=new Dictionary<string,(long Size,string Sha)>(StringComparer.Ordinal);
        foreach(var f in files.EnumerateArray()){if(!(f.TryGetProperty("Path",out var p)||f.TryGetProperty("path",out p))||!(f.TryGetProperty("Size",out var s)||f.TryGetProperty("size",out s))||!(f.TryGetProperty("Sha256",out var h)||f.TryGetProperty("sha256",out h)))throw new InvalidOperationException("Invalid file manifest entry.");var path=ValidateArchiveEntry(p.GetString()??"");var size=s.GetInt64();var sha=h.GetString()??"";if(size<0||!ValidSha(sha)||!expected.TryAdd(path,(size,sha)))throw new InvalidOperationException("Invalid file manifest entry.");}
        if(expected.Count!=computed.Count)throw new InvalidOperationException("File manifest count mismatch.");
        foreach(var e in expected){if(!computed.TryGetValue(e.Key,out var actual)||actual.Size!=e.Value.Size||actual.Sha!=e.Value.Sha)throw new InvalidOperationException("File manifest checksum mismatch.");}
    }

    private static string ValidateArchiveEntry(string name)
    {
        if(string.IsNullOrWhiteSpace(name)||name.Length>1024||name.Contains('\\')||name.Contains(':')||Path.IsPathRooted(name))throw new InvalidOperationException("Unsafe archive path.");
        var normalized=name.TrimEnd('/');if(normalized.Length==0)return ".";
        var parts=normalized.Split('/',StringSplitOptions.RemoveEmptyEntries);if(parts.Any(p=>p is "." or ".."||p.Any(char.IsControl)))throw new InvalidOperationException("Unsafe archive path.");return string.Join("/",parts);
    }
    private static string ResolveInside(string root,string relative){if(relative==".")return root;var target=Path.GetFullPath(relative.Split('/').Aggregate(Path.GetFullPath(root),Path.Combine));if(!target.StartsWith(Path.GetFullPath(root)+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Archive path escapes staging.");return target;}
    private static string ResolveArtifact(string backupRoot,string setStorage,string storageKey){if(string.IsNullOrWhiteSpace(storageKey)||storageKey.Length>256||storageKey.Contains("..",StringComparison.Ordinal)||storageKey.Contains('\\'))throw new InvalidOperationException("Invalid storage key.");var target=Path.GetFullPath(Path.Combine(backupRoot,storageKey.Replace('/',Path.DirectorySeparatorChar)));var set=Path.GetFullPath(setStorage);if(!target.StartsWith(set+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Artifact outside backup set.");EnsurePathNoReparse(set,Path.GetDirectoryName(target)!);if((File.GetAttributes(target)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Artifact is reparse point.");return target;}
    private static string ResolveDocumentRoot(Guid siteId,string privateRoot,string relative){if(!Path.IsPathFullyQualified(privateRoot))throw new InvalidOperationException("Private root required.");var siteRoot=Path.Combine(Path.GetFullPath(privateRoot),IisPoolCreateStep.PoolName(siteId));var root=Path.GetFullPath(siteRoot);if(string.IsNullOrWhiteSpace(relative)||Path.IsPathRooted(relative)||relative.Contains('\\')||relative.Contains(':'))throw new InvalidOperationException("Invalid document root.");var target=relative=="."?root:Path.GetFullPath(relative.Split('/',StringSplitOptions.RemoveEmptyEntries).Aggregate(root,Path.Combine));if(!string.Equals(target,root,StringComparison.OrdinalIgnoreCase)&&!target.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Document root escapes site.");EnsurePathNoReparse(root,target);return target;}

    private static async Task<bool> StopManagedSiteAsync(Guid siteId,string expectedRoot,CancellationToken token){var name=IisPoolCreateStep.PoolName(siteId);using(var manager=new ServerManager()){var site=manager.Sites[name]??throw new InvalidOperationException("Managed IIS site missing.");var root=site.Applications["/"]?.VirtualDirectories["/"]?.PhysicalPath??throw new InvalidOperationException("IIS root missing.");if(!string.Equals(Path.GetFullPath(root),Path.GetFullPath(expectedRoot),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("IIS root differs.");var started=site.State==ObjectState.Started;if(site.State!=ObjectState.Stopped)site.Stop();if(!started&&site.State==ObjectState.Stopped)return false;}await WaitSiteStateAsync(name,ObjectState.Stopped,token);return true;}
    private static async Task StartManagedSiteAsync(Guid siteId,CancellationToken token){var name=IisPoolCreateStep.PoolName(siteId);using(var manager=new ServerManager()){var site=manager.Sites[name]??throw new InvalidOperationException("Managed IIS site missing.");if(site.State!=ObjectState.Started)site.Start();}await WaitSiteStateAsync(name,ObjectState.Started,token);}
    private static async Task WaitSiteStateAsync(string name,ObjectState expected,CancellationToken token){for(var i=0;i<30;i++){token.ThrowIfCancellationRequested();using var m=new ServerManager();if(m.Sites[name]?.State==expected)return;await Task.Delay(500,token);}throw new InvalidOperationException("IIS site state transition timed out.");}
    private static void VerifyManagedSiteRoot(Guid siteId,string expectedRoot){using var m=new ServerManager();var site=m.Sites[IisPoolCreateStep.PoolName(siteId)]??throw new InvalidOperationException("Managed IIS site missing.");var root=site.Applications["/"]?.VirtualDirectories["/"]?.PhysicalPath??throw new InvalidOperationException("IIS root missing.");if(!string.Equals(Path.GetFullPath(root),Path.GetFullPath(expectedRoot),StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("IIS root verification failed.");EnsureNoReparse(new DirectoryInfo(expectedRoot));}

    private static async Task<bool> RollbackAppliedAsync(IReadOnlyList<PreparedRestore> applied){var ok=true;for(var i=applied.Count-1;i>=0;i--){try{await applied[i].RollbackAsync(CancellationToken.None);}catch{ok=false;}}return ok;}
    private static async Task CleanupPreparedAsync(IReadOnlyList<PreparedRestore> prepared){for(var i=prepared.Count-1;i>=0;i--)try{await prepared[i].CleanupAsync(CancellationToken.None);}catch{}}
    private static string EnsureRestoreWork(string backupRoot,Guid op){var root=Path.Combine(backupRoot,"restore-work");Directory.CreateDirectory(root);EnsureNoReparse(new DirectoryInfo(root));var work=Path.Combine(root,op.ToString("N"));Directory.CreateDirectory(work);EnsureNoReparse(new DirectoryInfo(work));return work;}
    private static async Task<string> Sha256Async(string path,CancellationToken token){await using var s=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,1024*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);return Convert.ToHexString(await SHA256.HashDataAsync(s,token));}
    private static bool ValidSha(string? value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigit)&&value==value.ToUpperInvariant();
    private static string RequiredSafeDirectory(string variable){var p=Environment.GetEnvironmentVariable(variable);if(string.IsNullOrWhiteSpace(p)||!Path.IsPathFullyQualified(p)||!Directory.Exists(p))throw new InvalidOperationException(variable+" missing.");var d=new DirectoryInfo(Path.GetFullPath(p));EnsureNoReparse(d);return d.FullName;}
    private static string RequiredSafeFile(string variable){var p=Environment.GetEnvironmentVariable(variable);if(string.IsNullOrWhiteSpace(p)||!Path.IsPathFullyQualified(p)||!File.Exists(p)||(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException(variable+" missing.");return Path.GetFullPath(p);}
    private static void EnsureNoReparse(DirectoryInfo d){if(!d.Exists||(d.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Unsafe directory.");}
    private static void EnsurePathNoReparse(string root,string target){var rootFull=Path.GetFullPath(root);var current=new DirectoryInfo(Path.GetFullPath(target));while(current is not null&&current.FullName.Length>=rootFull.Length){if(current.Exists&&(current.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Reparse point in managed path.");if(string.Equals(current.FullName,rootFull,StringComparison.OrdinalIgnoreCase))return;current=current.Parent;}throw new InvalidOperationException("Path outside managed root.");}
    private static void SafeDeleteTree(string path){var dir=new DirectoryInfo(path);if(!dir.Exists)return;EnsureNoReparse(dir);foreach(var child in dir.EnumerateFileSystemInfos()){if((child.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Refusing to delete reparse point.");if(child is DirectoryInfo d)SafeDeleteTree(d.FullName);else child.Delete();}dir.Delete();}
    private static void TryDeleteEmpty(string path){try{if(Directory.Exists(path)&&!Directory.EnumerateFileSystemEntries(path).Any())Directory.Delete(path);}catch{}}
    private static void ProtectAdminFile(string path){var acl=new FileSecurity();acl.SetAccessRuleProtection(true,false);var system=new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null);var admins=new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null);acl.SetOwner(admins);acl.AddAccessRule(new FileSystemAccessRule(system,FileSystemRights.FullControl,AccessControlType.Allow));acl.AddAccessRule(new FileSystemAccessRule(admins,FileSystemRights.FullControl,AccessControlType.Allow));new FileInfo(path).SetAccessControl(acl);}
    private static string SqlIdentifier(string value){if(value.Length is <1 or >128||value.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c=='_')))throw new InvalidOperationException("Unsafe SQL identifier.");return value.Replace("]","]]");}
    private static string SqlLiteral(string value)=>value.Replace("'","''");
    private static string MySqlIdentifier(string value){if(value.Length is <1 or >64||value.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c=='_')))throw new InvalidOperationException("Unsafe MySQL identifier.");return value.Replace("`","``");}
    private static string MySqlLiteral(string value)=>value.Replace("'","''");
}
