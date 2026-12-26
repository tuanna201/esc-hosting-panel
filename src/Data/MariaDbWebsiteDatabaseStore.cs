using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record DatabaseEngineCapability(string ServerId,string Engine,string Version,bool Enabled,DateTime UpdatedUtc);
public sealed record WebsiteDatabaseSummary(Guid DatabaseId,string Engine,string DatabaseName,string LoginName,int QuotaMb,string State,DateTime CreatedUtc);

public sealed class MariaDbWebsiteDatabaseStore(string connectionString, DatabaseSecretProtector? protector)
{
    public async Task<IReadOnlyList<DatabaseEngineCapability>?> ListEnginesAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString); await conn.OpenAsync(token); await using var tx=await conn.BeginTransactionAsync(token);
        var server=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token); if(server.Result!=AccountStateResult.Success) return server.Result==AccountStateResult.Forbidden?null:throw new KeyNotFoundException();
        await using var cmd=conn.CreateCommand(); cmd.Transaction=tx;
        cmd.CommandText="SELECT server_id,engine,engine_version,enabled,updated_utc FROM server_database_catalog WHERE server_id=@server ORDER BY engine";
        cmd.Parameters.AddWithValue("@server",server.ServerId);
        var result=new List<DatabaseEngineCapability>(); await using(var r=await cmd.ExecuteReaderAsync(token)) while(await r.ReadAsync(token))
            result.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetBoolean(3),DateTime.SpecifyKind(r.GetDateTime(4),DateTimeKind.Utc)));
        await tx.CommitAsync(token); return result;
    }

    public async Task<IReadOnlyList<DatabaseEngineCapability>?> ListAdminEnginesAsync(Guid accountId,Guid sessionId,string serverId,CancellationToken token=default)
    {
        if(!ValidId(serverId))throw new ArgumentException("Invalid server.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT server_id,engine,engine_version,enabled,updated_utc FROM server_database_catalog WHERE server_id=@server ORDER BY engine";cmd.Parameters.AddWithValue("@server",serverId);
        var result=new List<DatabaseEngineCapability>();await using(var r=await cmd.ExecuteReaderAsync(token))while(await r.ReadAsync(token))result.Add(new(r.GetString(0),r.GetString(1),r.GetString(2),r.GetBoolean(3),DateTime.SpecifyKind(r.GetDateTime(4),DateTimeKind.Utc)));
        await tx.CommitAsync(token);return result;
    }

    public async Task<AccountStateResult> UpsertEngineAsync(Guid accountId,Guid sessionId,string serverId,string? engine,string? version,bool enabled,CancellationToken token=default)
    {
        if(!ValidId(serverId)||engine is not ("sqlserver" or "mysql" or "mariadb")||string.IsNullOrWhiteSpace(version)||version.Length>32) throw new ArgumentException("Invalid database engine.");
        await using var conn=MariaDbConnections.Create(connectionString); await conn.OpenAsync(token); await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token)) return AccountStateResult.Forbidden;
        await using(var server=conn.CreateCommand()){server.Transaction=tx;server.CommandText="SELECT server_id FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE";server.Parameters.AddWithValue("@server",serverId);if(await server.ExecuteScalarAsync(token) is null)return AccountStateResult.NotFound;}
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"INSERT INTO server_database_catalog(server_id,engine,engine_version,enabled,updated_utc)
VALUES(@server,@engine,@version,@enabled,UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE engine_version=VALUES(engine_version),enabled=VALUES(enabled),updated_utc=UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@server",serverId);cmd.Parameters.AddWithValue("@engine",engine);cmd.Parameters.AddWithValue("@version",version.Trim());cmd.Parameters.AddWithValue("@enabled",enabled);await cmd.ExecuteNonQueryAsync(token);
        await AuditAsync(conn,tx,accountId,"server.database-engine.update",serverId+":"+engine,Guid.NewGuid(),token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<AccountStateResult> DeleteUnusedEngineAsync(Guid accountId,Guid sessionId,string serverId,string? engine,CancellationToken token=default)
    {
        if(!ValidId(serverId)||engine is not ("sqlserver" or "mysql" or "mariadb"))throw new ArgumentException("Invalid database engine.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return AccountStateResult.Forbidden;
        await using(var server=conn.CreateCommand()){server.Transaction=tx;server.CommandText="SELECT server_id FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE";server.Parameters.AddWithValue("@server",serverId);if(await server.ExecuteScalarAsync(token) is null)return AccountStateResult.NotFound;}
        await using(var used=conn.CreateCommand()){used.Transaction=tx;used.CommandText="SELECT database_id FROM website_databases WHERE server_id=@server AND engine=@engine LIMIT 1 FOR UPDATE";used.Parameters.AddWithValue("@server",serverId);used.Parameters.AddWithValue("@engine",engine);if(await used.ExecuteScalarAsync(token) is not null)return AccountStateResult.Conflict;}
        await using var remove=conn.CreateCommand();remove.Transaction=tx;remove.CommandText="DELETE FROM server_database_catalog WHERE server_id=@server AND engine=@engine";remove.Parameters.AddWithValue("@server",serverId);remove.Parameters.AddWithValue("@engine",engine);
        if(await remove.ExecuteNonQueryAsync(token)!=1)return AccountStateResult.NotFound;
        await AuditAsync(conn,tx,accountId,"server.database-engine.delete-unused",serverId+":"+engine,Guid.NewGuid(),token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<IReadOnlyList<WebsiteDatabaseSummary>?> ListAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var server=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(server.Result!=AccountStateResult.Success)return server.Result==AccountStateResult.Forbidden?null:throw new KeyNotFoundException();
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT database_id,engine,database_name,login_name,quota_mb,state,created_utc FROM website_databases WHERE site_id=@site ORDER BY created_utc DESC,database_id DESC";
        cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));var result=new List<WebsiteDatabaseSummary>();await using(var r=await cmd.ExecuteReaderAsync(token))while(await r.ReadAsync(token))
            result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),r.GetString(3),checked((int)r.GetUInt32(4)),r.GetString(5),DateTime.SpecifyKind(r.GetDateTime(6),DateTimeKind.Utc)));
        await tx.CommitAsync(token);return result;
    }

    public async Task<(AccountStateResult Result,Guid DatabaseId,Guid OperationId)> RequestCreateAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,string? engine,int quotaMb,CancellationToken token=default)
    {
        if(engine is not ("sqlserver" or "mysql" or "mariadb")||quotaMb is <64 or >10240) throw new ArgumentException("Invalid database request.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var server=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(server.Result!=AccountStateResult.Success)return(server.Result,Guid.Empty,Guid.Empty);
        var quota=await MariaDbHostingQuota.LockSiteQuotaAsync(conn,tx,tenantId,siteId,token);
        if(quota is not null&&!await MariaDbHostingQuota.CanAddDatabaseAsync(conn,tx,siteId,quota,quotaMb,token))
            return(AccountStateResult.Conflict,Guid.Empty,Guid.Empty);
        if(!await MariaDbResellerLimits.AllowsAsync(conn,tx,tenantId,ResellerResource.Databases,accountId,token))return(AccountStateResult.Conflict,Guid.Empty,Guid.Empty);
        await using(var cap=conn.CreateCommand()){cap.Transaction=tx;cap.CommandText="SELECT server_id FROM server_database_catalog WHERE server_id=@server AND engine=@engine AND enabled=1 FOR UPDATE";cap.Parameters.AddWithValue("@server",server.ServerId);cap.Parameters.AddWithValue("@engine",engine);if(await cap.ExecuteScalarAsync(token) is null)return(AccountStateResult.Conflict,Guid.Empty,Guid.Empty);}
        await using(var count=conn.CreateCommand()){count.Transaction=tx;count.CommandText="SELECT COUNT(*) FROM website_databases WHERE site_id=@site AND state<>'deleted'";count.Parameters.AddWithValue("@site",siteId.ToString("D"));if(Convert.ToInt64(await count.ExecuteScalarAsync(token))>=20)return(AccountStateResult.Conflict,Guid.Empty,Guid.Empty);}
        var databaseId=Guid.NewGuid();var operationId=Guid.NewGuid();var suffix=databaseId.ToString("N");var dbName="escd_"+suffix;var login="escu_"+suffix;
        await using(var insert=conn.CreateCommand()){insert.Transaction=tx;insert.CommandText=@"INSERT INTO website_databases(database_id,site_id,server_id,engine,database_name,login_name,quota_mb,state,created_utc,updated_utc)
VALUES(@id,@site,@server,@engine,@db,@login,@quota,'queued',UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";insert.Parameters.AddWithValue("@id",databaseId.ToString("D"));insert.Parameters.AddWithValue("@site",siteId.ToString("D"));insert.Parameters.AddWithValue("@server",server.ServerId);insert.Parameters.AddWithValue("@engine",engine);insert.Parameters.AddWithValue("@db",dbName);insert.Parameters.AddWithValue("@login",login);insert.Parameters.AddWithValue("@quota",quotaMb);await insert.ExecuteNonQueryAsync(token);}
        await using(var op=conn.CreateCommand()){op.Transaction=tx;op.CommandText="INSERT INTO database_operations(operation_id,database_id,actor_id,operation_kind,state,created_utc) VALUES(@op,@db,@actor,'create','queued',UTC_TIMESTAMP(6))";op.Parameters.AddWithValue("@op",operationId.ToString("D"));op.Parameters.AddWithValue("@db",databaseId.ToString("D"));op.Parameters.AddWithValue("@actor",accountId.ToString("D"));await op.ExecuteNonQueryAsync(token);}
        await AuditAsync(conn,tx,accountId,"database.create.requested",databaseId.ToString("D"),operationId,token);await tx.CommitAsync(token);return(AccountStateResult.Success,databaseId,operationId);
    }

    public async Task<bool> StoreGeneratedPasswordAuthenticatedAsync(AgentIdentity identity,Guid operationId,Guid leaseToken,Guid databaseId,string password,CancellationToken token=default)
    {
        if(protector is null||identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||operationId==Guid.Empty||leaseToken==Guid.Empty||databaseId==Guid.Empty||password.Length is <16 or >128||password.Any(char.IsControl))return false;
        var clear=Encoding.UTF8.GetBytes(password);byte[]? encrypted=null;
        try{
            encrypted=protector.Protect(databaseId,clear);
            await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
            if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
            await using(var verify=conn.CreateCommand()){verify.Transaction=tx;verify.CommandText=@"SELECT d.database_id FROM website_databases d JOIN database_operations o ON o.database_id=d.database_id
WHERE d.database_id=@db AND d.server_id=@server AND o.operation_id=@op AND o.operation_kind='create' AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) FOR UPDATE";
                verify.Parameters.AddWithValue("@db",databaseId.ToString("D"));verify.Parameters.AddWithValue("@server",identity.ServerId);verify.Parameters.AddWithValue("@op",operationId.ToString("D"));verify.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));if(await verify.ExecuteScalarAsync(token) is null)return false;}
            await using var upsert=conn.CreateCommand();upsert.Transaction=tx;upsert.CommandText=@"INSERT INTO database_one_time_secrets(database_id,encrypted_secret,key_version,created_utc,expires_utc,consumed_utc)
VALUES(@db,@secret,@version,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 15 MINUTE),NULL)
ON DUPLICATE KEY UPDATE encrypted_secret=VALUES(encrypted_secret),key_version=VALUES(key_version),created_utc=VALUES(created_utc),expires_utc=VALUES(expires_utc),consumed_utc=NULL";
            upsert.Parameters.AddWithValue("@db",databaseId.ToString("D"));upsert.Parameters.AddWithValue("@secret",encrypted);upsert.Parameters.AddWithValue("@version",protector.KeyVersion);await upsert.ExecuteNonQueryAsync(token);await tx.CommitAsync(token);return true;
        }finally{CryptographicOperations.ZeroMemory(clear);if(encrypted is not null)CryptographicOperations.ZeroMemory(encrypted);}
    }

    public async Task<(AccountStateResult Result,string? Password)> RevealPasswordOnceAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,Guid databaseId,CancellationToken token=default)
    {
        if(protector is null)return(AccountStateResult.Conflict,null);
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        var server=await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token);if(server.Result!=AccountStateResult.Success)return(server.Result,null);
        await using(var db=conn.CreateCommand()){db.Transaction=tx;db.CommandText="SELECT database_id FROM website_databases WHERE database_id=@db AND site_id=@site AND state='ready' FOR UPDATE";db.Parameters.AddWithValue("@db",databaseId.ToString("D"));db.Parameters.AddWithValue("@site",siteId.ToString("D"));if(await db.ExecuteScalarAsync(token) is null)return(AccountStateResult.NotFound,null);}
        byte[] encrypted;ushort version;
        await using(var select=conn.CreateCommand()){select.Transaction=tx;select.CommandText="SELECT encrypted_secret,key_version FROM database_one_time_secrets WHERE database_id=@db AND consumed_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";select.Parameters.AddWithValue("@db",databaseId.ToString("D"));await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return(AccountStateResult.NotFound,null);encrypted=(byte[])r.GetValue(0);version=r.GetUInt16(1);}
        byte[] clear;try{clear=protector.Unprotect(databaseId,encrypted,version);}catch(CryptographicException){return(AccountStateResult.Conflict,null);}
        try{
            var password=new UTF8Encoding(false,true).GetString(clear);
            await using var consume=conn.CreateCommand();consume.Transaction=tx;consume.CommandText="UPDATE database_one_time_secrets SET consumed_utc=UTC_TIMESTAMP(6) WHERE database_id=@db AND consumed_utc IS NULL";consume.Parameters.AddWithValue("@db",databaseId.ToString("D"));if(await consume.ExecuteNonQueryAsync(token)!=1)return(AccountStateResult.Conflict,null);
            await AuditAsync(conn,tx,accountId,"database.credential.reveal",databaseId.ToString("D"),databaseId,token);await tx.CommitAsync(token);return(AccountStateResult.Success,password);
        }finally{CryptographicOperations.ZeroMemory(clear);CryptographicOperations.ZeroMemory(encrypted);}
    }

    internal static async Task<(AccountStateResult Result,string? ServerId)> AuthorizeSiteAsync(MySqlConnection conn,MySqlTransaction tx,Guid accountId,Guid sessionId,string tenantId,Guid siteId,CancellationToken token)
    {
        if(!ValidId(tenantId)||accountId==Guid.Empty||sessionId==Guid.Empty||siteId==Guid.Empty)return(AccountStateResult.Forbidden,null);
        await using var account=conn.CreateCommand();account.Transaction=tx;account.CommandText="SELECT role_name FROM panel_accounts WHERE account_id=@account AND enabled=1 FOR UPDATE";account.Parameters.AddWithValue("@account",accountId.ToString("D"));var role=await account.ExecuteScalarAsync(token) as string;if(role is not ("Admin" or "Reseller" or "Customer"))return(AccountStateResult.Forbidden,null);
        await using var session=conn.CreateCommand();session.Transaction=tx;session.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@account AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";session.Parameters.AddWithValue("@account",accountId.ToString("D"));session.Parameters.AddWithValue("@session",sessionId.ToString("D"));if(await session.ExecuteScalarAsync(token) is null)return(AccountStateResult.Forbidden,null);
        if(role!="Admin"){await using var member=conn.CreateCommand();member.Transaction=tx;member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@account AND tenant_id=@tenant FOR UPDATE";member.Parameters.AddWithValue("@account",accountId.ToString("D"));member.Parameters.AddWithValue("@tenant",tenantId);if(await member.ExecuteScalarAsync(token) is null)return(AccountStateResult.Forbidden,null);}
        await using var site=conn.CreateCommand();site.Transaction=tx;site.CommandText=@"SELECT w.server_id FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
JOIN hosting_servers s ON s.server_id=w.server_id AND s.platform='windows' AND s.enabled=1 JOIN tenant_servers t ON t.tenant_id=w.tenant_id AND t.server_id=w.server_id
WHERE w.site_id=@site AND w.tenant_id=@tenant FOR UPDATE";site.Parameters.AddWithValue("@site",siteId.ToString("D"));site.Parameters.AddWithValue("@tenant",tenantId);var server=await site.ExecuteScalarAsync(token) as string;return server is null?(AccountStateResult.NotFound,null):(AccountStateResult.Success,server);
    }
    private static async Task<bool> AuthorizeAdminAsync(MySqlConnection conn,MySqlTransaction tx,Guid accountId,Guid sessionId,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="SELECT account_id FROM panel_accounts WHERE account_id=@a AND enabled=1 AND role_name='Admin' FOR UPDATE";a.Parameters.AddWithValue("@a",accountId.ToString("D"));if(await a.ExecuteScalarAsync(token) is null)return false;await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";s.Parameters.AddWithValue("@a",accountId.ToString("D"));s.Parameters.AddWithValue("@s",sessionId.ToString("D"));return await s.ExecuteScalarAsync(token) is not null;}
    internal static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,Guid actor,string action,string target,Guid correlation,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@action,@target,'success',@c)";a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@a",actor.ToString("D"));a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));await a.ExecuteNonQueryAsync(token);}
    internal static bool ValidId(string? value)=>value is {Length:>0 and <=128}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
}
