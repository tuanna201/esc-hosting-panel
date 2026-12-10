using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record DatabaseOperationLease(
    Guid OperationId,
    Guid LeaseToken,
    Guid DatabaseId,
    Guid SiteId,
    string Engine,
    string DatabaseName,
    string LoginName,
    int QuotaMb,
    DateTime ExpiresUtc);

public sealed class MariaDbDatabaseOperationLeases(string connectionString)
{
    public async Task<DatabaseOperationLease?> TryClaimAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return null;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return null;
        Guid opId,dbId,siteId;string engine,dbName,login;int quota;
        await using(var select=conn.CreateCommand()){
            select.Transaction=tx;
            select.CommandText=@"SELECT o.operation_id,d.database_id,d.site_id,d.engine,d.database_name,d.login_name,d.quota_mb
FROM database_operations o
JOIN website_databases d ON d.database_id=o.database_id AND d.server_id=@server
JOIN server_database_catalog c ON c.server_id=d.server_id AND c.engine=d.engine AND c.enabled=1
JOIN hosting_websites w ON w.site_id=d.site_id AND w.server_id=d.server_id
JOIN tenant_servers t ON t.tenant_id=w.tenant_id AND t.server_id=w.server_id
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=w.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=sub.plan_id
WHERE o.operation_kind='create' AND o.state='queued' AND d.state='queued'
AND (w.subscription_id IS NULL OR (sub.status='active' AND sub.quota_state='normal' AND sub.starts_utc<=UTC_TIMESTAMP(6)
 AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND sub.server_id=w.server_id))
ORDER BY o.created_utc,o.operation_id
LIMIT 1 FOR UPDATE SKIP LOCKED";
            select.Parameters.AddWithValue("@server",identity.ServerId);
            await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;
            opId=Guid.Parse(r.GetString(0));dbId=Guid.Parse(r.GetString(1));siteId=Guid.Parse(r.GetString(2));engine=r.GetString(3);dbName=r.GetString(4);login=r.GetString(5);quota=checked((int)r.GetUInt32(6));
        }
        var lease=Guid.NewGuid();
        await using(var update=conn.CreateCommand()){update.Transaction=tx;update.CommandText=@"UPDATE database_operations o
JOIN website_databases d ON d.database_id=o.database_id
SET o.state='leased',o.lease_token=@lease,o.lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE),o.error_code=NULL,
 d.state='provisioning',d.updated_utc=UTC_TIMESTAMP(6)
WHERE o.operation_id=@op AND o.state='queued' AND d.state='queued'";update.Parameters.AddWithValue("@lease",lease.ToString("D"));update.Parameters.AddWithValue("@op",opId.ToString("D"));if(await update.ExecuteNonQueryAsync(token)!=1)return null;}
        await using var expiry=conn.CreateCommand();expiry.Transaction=tx;expiry.CommandText="SELECT lease_until_utc FROM database_operations WHERE operation_id=@op";expiry.Parameters.AddWithValue("@op",opId.ToString("D"));var expires=DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token)??throw new InvalidOperationException("Missing database lease expiry.")),DateTimeKind.Utc);
        await tx.CommitAsync(token);return new(opId,lease,dbId,siteId,engine,dbName,login,quota,expires);
    }

    public async Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity,Guid operationId,Guid leaseToken,bool verifiedSuccess,string? errorCode,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||operationId==Guid.Empty||leaseToken==Guid.Empty)return false;
        if(errorCode is not null&&(errorCode.Length is <1 or >64||!errorCode.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.')))return false;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        await using var update=conn.CreateCommand();update.Transaction=tx;update.CommandText=@"UPDATE database_operations o
JOIN website_databases d ON d.database_id=o.database_id
SET o.state=@opState,o.lease_token=NULL,o.lease_until_utc=NULL,o.finished_utc=CASE WHEN @ok=1 THEN UTC_TIMESTAMP(6) ELSE NULL END,o.error_code=@error,
 d.state=@dbState,d.updated_utc=UTC_TIMESTAMP(6)
WHERE o.operation_id=@op AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) AND d.server_id=@server";
        update.Parameters.AddWithValue("@opState",verifiedSuccess?"succeeded":"needsAttention");update.Parameters.AddWithValue("@dbState",verifiedSuccess?"ready":"needsAttention");update.Parameters.AddWithValue("@ok",verifiedSuccess?1:0);update.Parameters.AddWithValue("@error",(object?)errorCode??DBNull.Value);update.Parameters.AddWithValue("@op",operationId.ToString("D"));update.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));update.Parameters.AddWithValue("@server",identity.ServerId);
        if(await update.ExecuteNonQueryAsync(token)!=1)return false;await tx.CommitAsync(token);return true;
    }
}
