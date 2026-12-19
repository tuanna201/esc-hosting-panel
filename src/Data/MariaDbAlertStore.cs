using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ServerAlert(Guid AlertId,string ServerId,string ReasonCodes,DateTime OpenedUtc,DateTime UpdatedUtc,DateTime? ResolvedUtc,DateTime? AcknowledgedUtc,string EmailState);
public sealed record AlertEmailLease(Guid AlertId,Guid LeaseToken,string ServerId,string ReasonCodes);

public sealed class MariaDbAlertStore(string connectionString)
{
    public async Task RefreshAsync(CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);
        // Serialize evaluators across API replicas, without blocking request-side fleet writes.
        await using var mutex=conn.CreateCommand();mutex.CommandText="SELECT GET_LOCK(CONCAT('esc-alert:',DATABASE()),0)";
        if(Convert.ToInt32(await mutex.ExecuteScalarAsync(token))!=1)return;
        try
        {
            await using var tx=await conn.BeginTransactionAsync(token);
            var fleet=await MariaDbWindowsServerStore.ReadFleetAsync(conn,tx,token);
            var siteReasons=await ReadSiteReasonsAsync(conn,tx,token);
            foreach(var server in fleet)
            {
                // Disabled and intentionally unenrolled servers are silent. Unknown metrics on enabled servers are alerts.
                var reasons=server.Enabled?server.Health.Reasons.Where(x=>x is not ("policy-missing" or "maintenance"))
                    .Concat(siteReasons.GetValueOrDefault(server.ServerId)??[]).Distinct(StringComparer.Ordinal).OrderBy(x=>x,StringComparer.Ordinal).ToArray():[];
                var codes=string.Join(",",reasons);
                string? active=null, previousCodes=null;
                await using(var find=conn.CreateCommand())
                {
                    find.Transaction=tx;find.CommandText="SELECT alert_id,reason_codes FROM server_alerts WHERE server_id=@server AND resolved_utc IS NULL FOR UPDATE";
                    find.Parameters.AddWithValue("@server",server.ServerId);await using var reader=await find.ExecuteReaderAsync(token);
                    if(await reader.ReadAsync(token)){active=reader.GetString(0);previousCodes=reader.GetString(1);}
                }
                // New reason after acknowledgement or email delivery starts a new incident.
                // This prevents a long-lived host incident from masking a newly failing site.
                if(active is not null && reasons.Any(code=>!previousCodes!.Split(',').Contains(code,StringComparer.Ordinal)))
                {
                    await using var close=conn.CreateCommand();close.Transaction=tx;
                    close.CommandText="UPDATE server_alerts SET resolved_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE alert_id=@id";
                    close.Parameters.AddWithValue("@id",active);await close.ExecuteNonQueryAsync(token);
                    active=null;
                }
                if(active is not null)
                {
                    await using var update=conn.CreateCommand();update.Transaction=tx;
                    update.CommandText="UPDATE server_alerts SET updated_utc=UTC_TIMESTAMP(6),reason_codes=CASE WHEN @codes='' THEN reason_codes ELSE @codes END,resolved_utc=CASE WHEN @codes='' THEN UTC_TIMESTAMP(6) ELSE NULL END WHERE alert_id=@id";
                    update.Parameters.AddWithValue("@id",active);update.Parameters.AddWithValue("@codes",codes);await update.ExecuteNonQueryAsync(token);
                }
                else if(codes.Length>0)
                {
                    var id=Guid.NewGuid().ToString("D");
                    await using var insert=conn.CreateCommand();insert.Transaction=tx;
                    insert.CommandText="INSERT INTO server_alerts(alert_id,server_id,reason_codes,opened_utc,updated_utc) VALUES(@id,@server,@codes,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6)); INSERT INTO alert_email_outbox(alert_id,created_utc) VALUES(@id,UTC_TIMESTAMP(6))";
                    insert.Parameters.AddWithValue("@id",id);insert.Parameters.AddWithValue("@server",server.ServerId);insert.Parameters.AddWithValue("@codes",codes);await insert.ExecuteNonQueryAsync(token);
                }
            }
            await tx.CommitAsync(token);
        }
        finally
        {
            await using var release=conn.CreateCommand();release.CommandText="SELECT RELEASE_LOCK(CONCAT('esc-alert:',DATABASE()))";await release.ExecuteScalarAsync(CancellationToken.None);
        }
    }

    // Aggregate only fixed reason codes, never customer hostnames or database names in admin email.
    // Use the configured SSL renewal window, backup cadence and existing quota enforcement state.
    private static async Task<Dictionary<string,List<string>>> ReadSiteReasonsAsync(MySqlConnection conn,MySqlTransaction tx,CancellationToken token)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=@"
SELECT DISTINCT w.server_id,'ssl-expiry-record' FROM hosting_websites w
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
JOIN website_ssl_policies p ON p.site_id=w.site_id AND p.mode='automatic'
JOIN website_ssl_orders o ON o.site_id=w.site_id AND o.state='issued' AND o.not_after_utc IS NOT NULL
WHERE w.deprovisioned_utc IS NULL AND o.not_after_utc<=TIMESTAMPADD(DAY,p.renew_before_days,UTC_TIMESTAMP(6))
AND NOT EXISTS(SELECT 1 FROM website_ssl_orders newer WHERE newer.site_id=o.site_id AND newer.hostname=o.hostname AND newer.state='issued' AND newer.not_after_utc>o.not_after_utc)
UNION
SELECT DISTINCT w.server_id,'backup-overdue' FROM hosting_websites w
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
JOIN website_backup_schedules s ON s.site_id=w.site_id AND s.enabled=1
WHERE w.deprovisioned_utc IS NULL AND s.updated_utc<TIMESTAMPADD(DAY,CASE WHEN s.cadence_kind='daily' THEN -2 ELSE -8 END,UTC_TIMESTAMP(6))
AND NOT EXISTS(SELECT 1 FROM hosting_backup_sets b WHERE b.site_id=w.site_id AND b.scope_kind=s.scope_kind AND b.state='ready' AND b.manifest_sha256 REGEXP '^[0-9a-fA-F]{64}(Guid actor,Guid session,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbWindowsServerStore.AuthorizeAsync(conn,tx,actor,session,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT a.alert_id,a.server_id,a.reason_codes,a.opened_utc,a.updated_utc,a.resolved_utc,a.acknowledged_utc,COALESCE(o.state,'none') FROM server_alerts a LEFT JOIN alert_email_outbox o ON o.alert_id=a.alert_id ORDER BY a.resolved_utc IS NULL DESC,a.opened_utc DESC LIMIT 200";
        var result=new List<ServerAlert>();
        await using(var r=await cmd.ExecuteReaderAsync(token))while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),Utc(r.GetDateTime(3)),Utc(r.GetDateTime(4)),r.IsDBNull(5)?null:Utc(r.GetDateTime(5)),r.IsDBNull(6)?null:Utc(r.GetDateTime(6)),r.GetString(7)));
        await tx.CommitAsync(token);return result;
    }

    public async Task<AccountStateResult> AcknowledgeAsync(Guid actor,Guid session,Guid alert,CancellationToken token=default)
    {
        if(alert==Guid.Empty)throw new ArgumentException("Invalid alert.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbWindowsServerStore.AuthorizeAsync(conn,tx,actor,session,token))return AccountStateResult.Forbidden;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="UPDATE server_alerts SET acknowledged_utc=UTC_TIMESTAMP(6),acknowledged_by=@actor WHERE alert_id=@id AND acknowledged_utc IS NULL";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));cmd.Parameters.AddWithValue("@id",alert.ToString("D"));
        if(await cmd.ExecuteNonQueryAsync(token)==0)return AccountStateResult.Conflict;
        await MariaDbWindowsServerStore.AuditAsync(conn,tx,actor,alert.ToString("D"),"alert.acknowledge",Guid.NewGuid(),token);
        await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<AlertEmailLease?> ClaimEmailAsync(CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        // SMTP cannot offer exactly-once delivery. Never auto resend an uncertain result.
        await using(var expire=conn.CreateCommand())
        {
            expire.Transaction=tx;expire.CommandText="UPDATE alert_email_outbox SET state='needsAttention',error_code='delivery-uncertain',lease_token=NULL,lease_until_utc=NULL WHERE state='sending' AND lease_until_utc<=UTC_TIMESTAMP(6)";await expire.ExecuteNonQueryAsync(token);
        }
        await using(var cancel=conn.CreateCommand())
        {
            cancel.Transaction=tx;cancel.CommandText="UPDATE alert_email_outbox o JOIN server_alerts a ON a.alert_id=o.alert_id SET o.state='cancelled' WHERE o.state='pending' AND (a.resolved_utc IS NOT NULL OR a.acknowledged_utc IS NOT NULL)";await cancel.ExecuteNonQueryAsync(token);
        }
        string id,server,codes;
        await using(var select=conn.CreateCommand())
        {
            select.Transaction=tx;select.CommandText="SELECT o.alert_id,a.server_id,a.reason_codes FROM alert_email_outbox o JOIN server_alerts a ON a.alert_id=o.alert_id WHERE o.state='pending' AND a.resolved_utc IS NULL AND a.acknowledged_utc IS NULL ORDER BY o.created_utc LIMIT 1 FOR UPDATE SKIP LOCKED";
            await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token)){await r.DisposeAsync();await tx.CommitAsync(token);return null;}
            id=r.GetString(0);server=r.GetString(1);codes=r.GetString(2);
        }
        var lease=Guid.NewGuid();
        await using var update=conn.CreateCommand();update.Transaction=tx;update.CommandText="UPDATE alert_email_outbox SET state='sending',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE) WHERE alert_id=@id";
        update.Parameters.AddWithValue("@id",id);update.Parameters.AddWithValue("@lease",lease.ToString("D"));await update.ExecuteNonQueryAsync(token);await tx.CommitAsync(token);
        return new(Guid.Parse(id),lease,server,codes);
    }

    public async Task<bool> CompleteEmailAsync(Guid alert,Guid lease,bool sent,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var cmd=conn.CreateCommand();
        cmd.CommandText="UPDATE alert_email_outbox SET state=@state,error_code=@error,sent_utc=CASE WHEN @sent THEN UTC_TIMESTAMP(6) ELSE NULL END,lease_token=NULL,lease_until_utc=NULL WHERE alert_id=@id AND state='sending' AND lease_token=@lease AND lease_until_utc>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@state",sent?"sent":"needsAttention");cmd.Parameters.AddWithValue("@error",sent?DBNull.Value:"delivery-uncertain");cmd.Parameters.AddWithValue("@sent",sent);cmd.Parameters.AddWithValue("@id",alert.ToString("D"));cmd.Parameters.AddWithValue("@lease",lease.ToString("D"));return await cmd.ExecuteNonQueryAsync(token)==1;
    }
    private static DateTime Utc(DateTime value)=>DateTime.SpecifyKind(value,DateTimeKind.Utc);
}
 AND b.retention_until_utc>UTC_TIMESTAMP(6)
AND b.created_utc>=TIMESTAMPADD(DAY,CASE WHEN s.cadence_kind='daily' THEN -2 ELSE -8 END,UTC_TIMESTAMP(6)))
UNION
SELECT DISTINCT w.server_id,'backup-failed' FROM hosting_websites w
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
JOIN hosting_backup_sets b ON b.site_id=w.site_id AND b.state IN ('failed','needsAttention')
WHERE w.deprovisioned_utc IS NULL AND NOT EXISTS(SELECT 1 FROM hosting_backup_sets newer WHERE newer.site_id=b.site_id AND newer.scope_kind=b.scope_kind AND (newer.created_utc>b.created_utc OR (newer.created_utc=b.created_utc AND newer.backup_id>b.backup_id)))
UNION
SELECT DISTINCT s.server_id,'subscription-quota' FROM hosting_subscriptions s WHERE s.server_id IS NOT NULL AND s.status='active' AND s.quota_state<>'normal'";
        var result=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        await using var reader=await cmd.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token))
        {
            var id=reader.GetString(0);
            if(!result.TryGetValue(id,out var reasons))result[id]=reasons=new();
            reasons.Add(reader.GetString(1));
        }
        return result;
    }

    public async Task<IReadOnlyList<ServerAlert>?> ListAsync(Guid actor,Guid session,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbWindowsServerStore.AuthorizeAsync(conn,tx,actor,session,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT a.alert_id,a.server_id,a.reason_codes,a.opened_utc,a.updated_utc,a.resolved_utc,a.acknowledged_utc,COALESCE(o.state,'none') FROM server_alerts a LEFT JOIN alert_email_outbox o ON o.alert_id=a.alert_id ORDER BY a.resolved_utc IS NULL DESC,a.opened_utc DESC LIMIT 200";
        var result=new List<ServerAlert>();
        await using(var r=await cmd.ExecuteReaderAsync(token))while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),Utc(r.GetDateTime(3)),Utc(r.GetDateTime(4)),r.IsDBNull(5)?null:Utc(r.GetDateTime(5)),r.IsDBNull(6)?null:Utc(r.GetDateTime(6)),r.GetString(7)));
        await tx.CommitAsync(token);return result;
    }

    public async Task<AccountStateResult> AcknowledgeAsync(Guid actor,Guid session,Guid alert,CancellationToken token=default)
    {
        if(alert==Guid.Empty)throw new ArgumentException("Invalid alert.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbWindowsServerStore.AuthorizeAsync(conn,tx,actor,session,token))return AccountStateResult.Forbidden;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="UPDATE server_alerts SET acknowledged_utc=UTC_TIMESTAMP(6),acknowledged_by=@actor WHERE alert_id=@id AND acknowledged_utc IS NULL";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));cmd.Parameters.AddWithValue("@id",alert.ToString("D"));
        if(await cmd.ExecuteNonQueryAsync(token)==0)return AccountStateResult.Conflict;
        await MariaDbWindowsServerStore.AuditAsync(conn,tx,actor,alert.ToString("D"),"alert.acknowledge",Guid.NewGuid(),token);
        await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<AlertEmailLease?> ClaimEmailAsync(CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        // SMTP cannot offer exactly-once delivery. Never auto resend an uncertain result.
        await using(var expire=conn.CreateCommand())
        {
            expire.Transaction=tx;expire.CommandText="UPDATE alert_email_outbox SET state='needsAttention',error_code='delivery-uncertain',lease_token=NULL,lease_until_utc=NULL WHERE state='sending' AND lease_until_utc<=UTC_TIMESTAMP(6)";await expire.ExecuteNonQueryAsync(token);
        }
        await using(var cancel=conn.CreateCommand())
        {
            cancel.Transaction=tx;cancel.CommandText="UPDATE alert_email_outbox o JOIN server_alerts a ON a.alert_id=o.alert_id SET o.state='cancelled' WHERE o.state='pending' AND (a.resolved_utc IS NOT NULL OR a.acknowledged_utc IS NOT NULL)";await cancel.ExecuteNonQueryAsync(token);
        }
        string id,server,codes;
        await using(var select=conn.CreateCommand())
        {
            select.Transaction=tx;select.CommandText="SELECT o.alert_id,a.server_id,a.reason_codes FROM alert_email_outbox o JOIN server_alerts a ON a.alert_id=o.alert_id WHERE o.state='pending' AND a.resolved_utc IS NULL AND a.acknowledged_utc IS NULL ORDER BY o.created_utc LIMIT 1 FOR UPDATE SKIP LOCKED";
            await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token)){await r.DisposeAsync();await tx.CommitAsync(token);return null;}
            id=r.GetString(0);server=r.GetString(1);codes=r.GetString(2);
        }
        var lease=Guid.NewGuid();
        await using var update=conn.CreateCommand();update.Transaction=tx;update.CommandText="UPDATE alert_email_outbox SET state='sending',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE) WHERE alert_id=@id";
        update.Parameters.AddWithValue("@id",id);update.Parameters.AddWithValue("@lease",lease.ToString("D"));await update.ExecuteNonQueryAsync(token);await tx.CommitAsync(token);
        return new(Guid.Parse(id),lease,server,codes);
    }

    public async Task<bool> CompleteEmailAsync(Guid alert,Guid lease,bool sent,CancellationToken token=default)
    {
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var cmd=conn.CreateCommand();
        cmd.CommandText="UPDATE alert_email_outbox SET state=@state,error_code=@error,sent_utc=CASE WHEN @sent THEN UTC_TIMESTAMP(6) ELSE NULL END,lease_token=NULL,lease_until_utc=NULL WHERE alert_id=@id AND state='sending' AND lease_token=@lease AND lease_until_utc>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@state",sent?"sent":"needsAttention");cmd.Parameters.AddWithValue("@error",sent?DBNull.Value:"delivery-uncertain");cmd.Parameters.AddWithValue("@sent",sent);cmd.Parameters.AddWithValue("@id",alert.ToString("D"));cmd.Parameters.AddWithValue("@lease",lease.ToString("D"));return await cmd.ExecuteNonQueryAsync(token)==1;
    }
    private static DateTime Utc(DateTime value)=>DateTime.SpecifyKind(value,DateTimeKind.Utc);
}
