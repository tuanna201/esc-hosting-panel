using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record AgentFsrmQuota(Guid SubscriptionId,int DiskQuotaMb,string QuotaState);
public sealed record AgentFsrmReport(Guid SubscriptionId,int ConfiguredQuotaMb,bool HardLimit,string Status,string? ErrorCode,DateTime ReportedUtc);

public sealed class MariaDbFsrmQuotaStore(string connectionString)
{
    public async Task<IReadOnlyList<AgentFsrmQuota>?> ListAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return null;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=@"SELECT s.subscription_id,p.disk_quota_mb,s.quota_state
FROM hosting_subscriptions s JOIN hosting_service_plans p ON p.plan_id=s.plan_id
WHERE s.server_id=@server AND s.status<>'cancelled'
AND NOT EXISTS (SELECT 1 FROM hosting_websites w WHERE w.subscription_id=s.subscription_id AND w.storage_layout_version<>2)
ORDER BY s.subscription_id LIMIT 1000";
        cmd.Parameters.AddWithValue("@server",identity.ServerId);
        var result=new List<AgentFsrmQuota>();await using var r=await cmd.ExecuteReaderAsync(token);
        while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),checked((int)r.GetUInt32(1)),r.GetString(2)));
        await r.DisposeAsync();await tx.CommitAsync(token);return result;
    }

    public async Task<bool> ReportAuthenticatedAsync(AgentIdentity identity,IReadOnlyList<AgentFsrmReport> reports,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||reports is null||reports.Count>1000)return false;
        var now=DateTime.UtcNow;
        if(reports.Any(x=>x.SubscriptionId==Guid.Empty||x.ConfiguredQuotaMb is <128 or >10_485_760||x.Status is not("configured" or "failed" or "unavailable" or "disabled" or "invalid")||
            (x.ErrorCode is not null&&(x.ErrorCode.Length>64||x.ErrorCode.Any(c=>!char.IsAsciiLetterOrDigit(c)&&c is not('-' or '_' or '.'))))||
            x.ReportedUtc.Kind!=DateTimeKind.Utc||x.ReportedUtc<now.AddMinutes(-15)||x.ReportedUtc>now.AddMinutes(2))||
            reports.Select(x=>x.SubscriptionId).Distinct().Count()!=reports.Count)return false;

        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        foreach(var report in reports)
        {
            await using(var owns=conn.CreateCommand()){owns.Transaction=tx;owns.CommandText="SELECT subscription_id FROM hosting_subscriptions WHERE subscription_id=@subscription AND server_id=@server FOR UPDATE";owns.Parameters.AddWithValue("@subscription",report.SubscriptionId.ToString("D"));owns.Parameters.AddWithValue("@server",identity.ServerId);if(await owns.ExecuteScalarAsync(token) is null)return false;}
            await using var upsert=conn.CreateCommand();upsert.Transaction=tx;
            upsert.CommandText=@"INSERT INTO subscription_fsrm_state(subscription_id,server_id,configured_quota_mb,hard_limit,status,error_code,reported_utc)
VALUES(@subscription,@server,@quota,@hard,@status,@error,@reported)
ON DUPLICATE KEY UPDATE server_id=VALUES(server_id),configured_quota_mb=VALUES(configured_quota_mb),hard_limit=VALUES(hard_limit),status=VALUES(status),error_code=VALUES(error_code),reported_utc=VALUES(reported_utc)";
            upsert.Parameters.AddWithValue("@subscription",report.SubscriptionId.ToString("D"));upsert.Parameters.AddWithValue("@server",identity.ServerId);
            upsert.Parameters.AddWithValue("@quota",report.ConfiguredQuotaMb);upsert.Parameters.AddWithValue("@hard",report.HardLimit);
            upsert.Parameters.AddWithValue("@status",report.Status);upsert.Parameters.AddWithValue("@error",(object?)report.ErrorCode??DBNull.Value);upsert.Parameters.AddWithValue("@reported",report.ReportedUtc);
            await upsert.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);return true;
    }
}
