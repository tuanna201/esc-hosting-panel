using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record WebsiteRetentionView(string State, DateTime RetainUntilUtc, DateTime? DeprovisionedUtc,
    DateTime? PurgeRequestedUtc, DateTime? PurgeApprovedUtc, DateTime? ReactivationRequestedUtc,
    bool PurgeExecutorEnabled);

public sealed record RetentionPreflightView(Guid SiteId,string RetentionState,bool Deprovisioned,
    Guid? CandidateBackupId,string? BackupManifestSha256,bool BackupMetadataReady,
    int ActiveWebsiteOperations,int ActiveBackupOperations,bool ReadyForManualReview,
    IReadOnlyList<string> Blockers);

public sealed class MariaDbWebsiteRetentionStore(string connectionString)
{
    // Read-only control-plane checks. Metadata is NOT proof that backup bytes are intact.
    public async Task<RetentionPreflightView?> PreflightAsync(Guid actor,Guid session,string tenant,Guid site,CancellationToken ct=default)
    {
        if(site==Guid.Empty)return null;
        await using var db=new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        if(!await Authorized(db,tx,actor,session,tenant,false,ct))return null;
        string? state=null;bool deprovisioned=false;
        await using(var cmd=db.CreateCommand())
        {
            cmd.Transaction=tx;
            cmd.CommandText=@"SELECT r.state,(w.deprovisioned_utc IS NOT NULL)
FROM hosting_websites w JOIN website_retention r ON r.site_id=w.site_id
WHERE w.site_id=@site AND w.tenant_id=@tenant";
            cmd.Parameters.AddWithValue("@site",site.ToString("D"));
            cmd.Parameters.AddWithValue("@tenant",tenant);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return null;
            state=reader.GetString(0);
            deprovisioned=reader.GetBoolean(1);
        }
        Guid? backupId=null;string? backupHash=null;
        await using(var backup=db.CreateCommand())
        {
            backup.Transaction=tx;
            backup.CommandText=@"SELECT b.backup_id,b.manifest_sha256
FROM hosting_backup_sets b
WHERE b.site_id=@site AND b.state='ready' AND b.retention_until_utc>UTC_TIMESTAMP(6)
 AND b.manifest_sha256 REGEXP '^[0-9A-Fa-f]{64}
    public async Task<WebsiteRetentionView?> GetAsync(Guid actor, Guid session, string tenant, Guid site, CancellationToken ct = default)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,false,ct)) return null;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT r.state,r.retain_until_utc,w.deprovisioned_utc,r.purge_requested_utc,
r.purge_approved_utc,r.reactivation_requested_utc
FROM hosting_websites w JOIN website_retention r ON r.site_id=w.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site";
        cmd.Parameters.AddWithValue("@tenant",tenant);
        cmd.Parameters.AddWithValue("@site",site.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0),Utc(reader,1)!.Value,Utc(reader,2),Utc(reader,3),Utc(reader,4),Utc(reader,5),false);
    }

    // Requests only; this method never restores or deletes files, databases, or certificates.
    public async Task<string> RequestAsync(Guid actor, Guid session, string tenant, Guid site, string action, string confirmation, CancellationToken ct = default)
    {
        if (action is not ("reactivate" or "request-purge" or "approve-purge" or "cancel-purge"))
            throw new ArgumentException("Unknown retention action.");
        if (site == Guid.Empty || string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Invalid website.");
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,action is "request-purge" or "approve-purge" or "cancel-purge",ct))
            return "forbidden";

        string? state = null, requestedBy = null;
        DateTime retainUntil = DateTime.MinValue;
        bool deprovisioned = false;
        await using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText=@"SELECT r.state,r.retain_until_utc,r.purge_requested_by,(w.deprovisioned_utc IS NOT NULL)
FROM website_retention r JOIN hosting_websites w ON w.site_id=r.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site FOR UPDATE";
            check.Parameters.AddWithValue("@tenant",tenant);
            check.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await check.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return "not-found";
            state=reader.GetString(0);
            retainUntil=Utc(reader,1)!.Value;
            requestedBy=reader.IsDBNull(2)?null:reader.GetString(2);
            deprovisioned=reader.GetBoolean(3);
        }
        if(!deprovisioned)return "conflict";
        if(action=="reactivate" && state!="retained")return "conflict";
        if(action=="request-purge" && state!="retained")return "conflict";
        if(action=="approve-purge" && (state!="purge_requested" || requestedBy==actor.ToString("D") ||
            retainUntil>DateTime.UtcNow))return "conflict";
        if(action=="cancel-purge" && state is not ("purge_requested" or "purge_approved"))return "conflict";

        // Require an exact, deliberate phrase. No secret or file paths are accepted.
        string phrase=action switch {
            "reactivate"=>"REACTIVATE "+site.ToString("D"),
            "request-purge"=>"PURGE "+site.ToString("D"),
            "approve-purge"=>"APPROVE PURGE "+site.ToString("D"),
            _=>"CANCEL PURGE "+site.ToString("D")
        };
        if(!string.Equals(confirmation,phrase,StringComparison.Ordinal))return "invalid-confirmation";
        string next=action switch {
            "reactivate"=>"reactivation_requested",
            "request-purge"=>"purge_requested",
            "approve-purge"=>"purge_approved",
            _=>"retained"
        };
        await using(var update=db.CreateCommand())
        {
            update.Transaction=tx;
            update.CommandText=action switch {
                "reactivate"=>@"UPDATE website_retention SET state='reactivation_requested',reactivation_requested_by=@actor,reactivation_requested_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "request-purge"=>@"UPDATE website_retention SET state='purge_requested',purge_requested_by=@actor,purge_requested_utc=UTC_TIMESTAMP(6),purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "approve-purge"=>@"UPDATE website_retention SET state='purge_approved',purge_approved_by=@actor,purge_approved_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                _=>@"UPDATE website_retention SET state='retained',purge_requested_by=NULL,purge_requested_utc=NULL,purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site"
            };
            update.Parameters.AddWithValue("@site",site.ToString("D"));
            update.Parameters.AddWithValue("@actor",actor.ToString("D"));
            if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Retention state update failed.");
        }
        if(action=="reactivate")
        {
            // Queue proof collection only when an unexpired, ready files backup exists.
            // No IIS action is implied; the Agent must independently verify stored bytes.
            await using var proof=db.CreateCommand();
            proof.Transaction=tx;
            proof.CommandText=@"INSERT INTO website_retention_verifications
(verification_id,site_id,backup_id,state,requested_by,created_utc)
SELECT @verification,@site,b.backup_id,'queued',@actor,UTC_TIMESTAMP(6)
FROM hosting_backup_sets b
WHERE b.site_id=@site AND b.state='ready'
 AND b.retention_until_utc>UTC_TIMESTAMP(6)
 AND b.manifest_sha256 REGEXP '^[0-9A-Fa-f]{64}
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}

 AND EXISTS(SELECT 1 FROM hosting_backup_items i
     WHERE i.backup_id=b.backup_id AND i.item_kind='files' AND i.state='succeeded'
     AND i.sha256 REGEXP '^[0-9A-Fa-f]{64}
    public async Task<WebsiteRetentionView?> GetAsync(Guid actor, Guid session, string tenant, Guid site, CancellationToken ct = default)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,false,ct)) return null;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT r.state,r.retain_until_utc,w.deprovisioned_utc,r.purge_requested_utc,
r.purge_approved_utc,r.reactivation_requested_utc
FROM hosting_websites w JOIN website_retention r ON r.site_id=w.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site";
        cmd.Parameters.AddWithValue("@tenant",tenant);
        cmd.Parameters.AddWithValue("@site",site.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0),Utc(reader,1)!.Value,Utc(reader,2),Utc(reader,3),Utc(reader,4),Utc(reader,5),false);
    }

    // Requests only; this method never restores or deletes files, databases, or certificates.
    public async Task<string> RequestAsync(Guid actor, Guid session, string tenant, Guid site, string action, string confirmation, CancellationToken ct = default)
    {
        if (action is not ("reactivate" or "request-purge" or "approve-purge" or "cancel-purge"))
            throw new ArgumentException("Unknown retention action.");
        if (site == Guid.Empty || string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Invalid website.");
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,action is "request-purge" or "approve-purge" or "cancel-purge",ct))
            return "forbidden";

        string? state = null, requestedBy = null;
        DateTime retainUntil = DateTime.MinValue;
        bool deprovisioned = false;
        await using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText=@"SELECT r.state,r.retain_until_utc,r.purge_requested_by,(w.deprovisioned_utc IS NOT NULL)
FROM website_retention r JOIN hosting_websites w ON w.site_id=r.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site FOR UPDATE";
            check.Parameters.AddWithValue("@tenant",tenant);
            check.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await check.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return "not-found";
            state=reader.GetString(0);
            retainUntil=Utc(reader,1)!.Value;
            requestedBy=reader.IsDBNull(2)?null:reader.GetString(2);
            deprovisioned=reader.GetBoolean(3);
        }
        if(!deprovisioned)return "conflict";
        if(action=="reactivate" && state!="retained")return "conflict";
        if(action=="request-purge" && state!="retained")return "conflict";
        if(action=="approve-purge" && (state!="purge_requested" || requestedBy==actor.ToString("D") ||
            retainUntil>DateTime.UtcNow))return "conflict";
        if(action=="cancel-purge" && state is not ("purge_requested" or "purge_approved"))return "conflict";

        // Require an exact, deliberate phrase. No secret or file paths are accepted.
        string phrase=action switch {
            "reactivate"=>"REACTIVATE "+site.ToString("D"),
            "request-purge"=>"PURGE "+site.ToString("D"),
            "approve-purge"=>"APPROVE PURGE "+site.ToString("D"),
            _=>"CANCEL PURGE "+site.ToString("D")
        };
        if(!string.Equals(confirmation,phrase,StringComparison.Ordinal))return "invalid-confirmation";
        string next=action switch {
            "reactivate"=>"reactivation_requested",
            "request-purge"=>"purge_requested",
            "approve-purge"=>"purge_approved",
            _=>"retained"
        };
        await using(var update=db.CreateCommand())
        {
            update.Transaction=tx;
            update.CommandText=action switch {
                "reactivate"=>@"UPDATE website_retention SET state='reactivation_requested',reactivation_requested_by=@actor,reactivation_requested_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "request-purge"=>@"UPDATE website_retention SET state='purge_requested',purge_requested_by=@actor,purge_requested_utc=UTC_TIMESTAMP(6),purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "approve-purge"=>@"UPDATE website_retention SET state='purge_approved',purge_approved_by=@actor,purge_approved_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                _=>@"UPDATE website_retention SET state='retained',purge_requested_by=NULL,purge_requested_utc=NULL,purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site"
            };
            update.Parameters.AddWithValue("@site",site.ToString("D"));
            update.Parameters.AddWithValue("@actor",actor.ToString("D"));
            if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Retention state update failed.");
        }
        if(action=="cancel-purge")
        {
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}
 AND i.storage_key IS NOT NULL
     AND i.size_bytes IS NOT NULL)
 AND NOT EXISTS(SELECT 1 FROM hosting_backup_items bad
     WHERE bad.backup_id=b.backup_id AND
     (bad.state<>'succeeded' OR bad.sha256 IS NULL OR bad.storage_key IS NULL OR bad.size_bytes IS NULL))
ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT 1";
            backup.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await backup.ExecuteReaderAsync(ct);
            if(await reader.ReadAsync(ct))
            {
                backupId=Guid.Parse(reader.GetString(0));
                backupHash=reader.GetString(1);
            }
        }
        int activeSites,activeBackups;
        await using(var ops=db.CreateCommand())
        {
            ops.Transaction=tx;
            ops.CommandText=@"SELECT COUNT(*) FROM website_operations
WHERE site_id=@site AND state IN ('queued','leased','needsAttention')";
            ops.Parameters.AddWithValue("@site",site.ToString("D"));
            activeSites=Convert.ToInt32(await ops.ExecuteScalarAsync(ct));
        }
        await using(var ops=db.CreateCommand())
        {
            ops.Transaction=tx;
            ops.CommandText=@"SELECT COUNT(*) FROM hosting_backup_operations o
JOIN hosting_backup_sets b ON b.backup_id=o.backup_id
WHERE b.site_id=@site AND o.state IN ('queued','leased','needsAttention')";
            ops.Parameters.AddWithValue("@site",site.ToString("D"));
            activeBackups=Convert.ToInt32(await ops.ExecuteScalarAsync(ct));
        }
        var blockers=new List<string>();
        if(!deprovisioned)blockers.Add("site_not_deprovisioned");
        if(state is not ("retained" or "reactivation_requested" or "purge_requested" or "purge_approved"))
            blockers.Add("invalid_retention_state");
        if(backupId is null)blockers.Add("no_ready_files_backup_metadata");
        if(activeSites!=0)blockers.Add("active_website_operations");
        if(activeBackups!=0)blockers.Add("active_backup_operations");
        // Other families (migration/deployment/SSL/etc) and backup bytes are not yet verified.
        blockers.Add("agent_backup_artifact_not_verified");
        blockers.Add("cross_service_jobs_not_verified");
        await tx.CommitAsync(ct);
        return new(site,state!,deprovisioned,backupId,backupHash,backupId is not null,
            activeSites,activeBackups,false,blockers);
    }

    public async Task<WebsiteRetentionView?> GetAsync(Guid actor, Guid session, string tenant, Guid site, CancellationToken ct = default)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,false,ct)) return null;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT r.state,r.retain_until_utc,w.deprovisioned_utc,r.purge_requested_utc,
r.purge_approved_utc,r.reactivation_requested_utc
FROM hosting_websites w JOIN website_retention r ON r.site_id=w.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site";
        cmd.Parameters.AddWithValue("@tenant",tenant);
        cmd.Parameters.AddWithValue("@site",site.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0),Utc(reader,1)!.Value,Utc(reader,2),Utc(reader,3),Utc(reader,4),Utc(reader,5),false);
    }

    // Requests only; this method never restores or deletes files, databases, or certificates.
    public async Task<string> RequestAsync(Guid actor, Guid session, string tenant, Guid site, string action, string confirmation, CancellationToken ct = default)
    {
        if (action is not ("reactivate" or "request-purge" or "approve-purge" or "cancel-purge"))
            throw new ArgumentException("Unknown retention action.");
        if (site == Guid.Empty || string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Invalid website.");
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,action is "request-purge" or "approve-purge" or "cancel-purge",ct))
            return "forbidden";

        string? state = null, requestedBy = null;
        DateTime retainUntil = DateTime.MinValue;
        bool deprovisioned = false;
        await using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText=@"SELECT r.state,r.retain_until_utc,r.purge_requested_by,(w.deprovisioned_utc IS NOT NULL)
FROM website_retention r JOIN hosting_websites w ON w.site_id=r.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site FOR UPDATE";
            check.Parameters.AddWithValue("@tenant",tenant);
            check.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await check.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return "not-found";
            state=reader.GetString(0);
            retainUntil=Utc(reader,1)!.Value;
            requestedBy=reader.IsDBNull(2)?null:reader.GetString(2);
            deprovisioned=reader.GetBoolean(3);
        }
        if(!deprovisioned)return "conflict";
        if(action=="reactivate" && state!="retained")return "conflict";
        if(action=="request-purge" && state!="retained")return "conflict";
        if(action=="approve-purge" && (state!="purge_requested" || requestedBy==actor.ToString("D") ||
            retainUntil>DateTime.UtcNow))return "conflict";
        if(action=="cancel-purge" && state is not ("purge_requested" or "purge_approved"))return "conflict";

        // Require an exact, deliberate phrase. No secret or file paths are accepted.
        string phrase=action switch {
            "reactivate"=>"REACTIVATE "+site.ToString("D"),
            "request-purge"=>"PURGE "+site.ToString("D"),
            "approve-purge"=>"APPROVE PURGE "+site.ToString("D"),
            _=>"CANCEL PURGE "+site.ToString("D")
        };
        if(!string.Equals(confirmation,phrase,StringComparison.Ordinal))return "invalid-confirmation";
        string next=action switch {
            "reactivate"=>"reactivation_requested",
            "request-purge"=>"purge_requested",
            "approve-purge"=>"purge_approved",
            _=>"retained"
        };
        await using(var update=db.CreateCommand())
        {
            update.Transaction=tx;
            update.CommandText=action switch {
                "reactivate"=>@"UPDATE website_retention SET state='reactivation_requested',reactivation_requested_by=@actor,reactivation_requested_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "request-purge"=>@"UPDATE website_retention SET state='purge_requested',purge_requested_by=@actor,purge_requested_utc=UTC_TIMESTAMP(6),purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "approve-purge"=>@"UPDATE website_retention SET state='purge_approved',purge_approved_by=@actor,purge_approved_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                _=>@"UPDATE website_retention SET state='retained',purge_requested_by=NULL,purge_requested_utc=NULL,purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site"
            };
            update.Parameters.AddWithValue("@site",site.ToString("D"));
            update.Parameters.AddWithValue("@actor",actor.ToString("D"));
            if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Retention state update failed.");
        }
        if(action=="cancel-purge")
        {
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}

 AND EXISTS(SELECT 1 FROM hosting_backup_items i WHERE i.backup_id=b.backup_id
     AND i.item_kind='files' AND i.state='succeeded'
     AND i.sha256 REGEXP '^[0-9A-Fa-f]{64}
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}

 AND EXISTS(SELECT 1 FROM hosting_backup_items i
     WHERE i.backup_id=b.backup_id AND i.item_kind='files' AND i.state='succeeded'
     AND i.sha256 REGEXP '^[0-9A-Fa-f]{64}
    public async Task<WebsiteRetentionView?> GetAsync(Guid actor, Guid session, string tenant, Guid site, CancellationToken ct = default)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,false,ct)) return null;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT r.state,r.retain_until_utc,w.deprovisioned_utc,r.purge_requested_utc,
r.purge_approved_utc,r.reactivation_requested_utc
FROM hosting_websites w JOIN website_retention r ON r.site_id=w.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site";
        cmd.Parameters.AddWithValue("@tenant",tenant);
        cmd.Parameters.AddWithValue("@site",site.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0),Utc(reader,1)!.Value,Utc(reader,2),Utc(reader,3),Utc(reader,4),Utc(reader,5),false);
    }

    // Requests only; this method never restores or deletes files, databases, or certificates.
    public async Task<string> RequestAsync(Guid actor, Guid session, string tenant, Guid site, string action, string confirmation, CancellationToken ct = default)
    {
        if (action is not ("reactivate" or "request-purge" or "approve-purge" or "cancel-purge"))
            throw new ArgumentException("Unknown retention action.");
        if (site == Guid.Empty || string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Invalid website.");
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,action is "request-purge" or "approve-purge" or "cancel-purge",ct))
            return "forbidden";

        string? state = null, requestedBy = null;
        DateTime retainUntil = DateTime.MinValue;
        bool deprovisioned = false;
        await using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText=@"SELECT r.state,r.retain_until_utc,r.purge_requested_by,(w.deprovisioned_utc IS NOT NULL)
FROM website_retention r JOIN hosting_websites w ON w.site_id=r.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site FOR UPDATE";
            check.Parameters.AddWithValue("@tenant",tenant);
            check.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await check.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return "not-found";
            state=reader.GetString(0);
            retainUntil=Utc(reader,1)!.Value;
            requestedBy=reader.IsDBNull(2)?null:reader.GetString(2);
            deprovisioned=reader.GetBoolean(3);
        }
        if(!deprovisioned)return "conflict";
        if(action=="reactivate" && state!="retained")return "conflict";
        if(action=="request-purge" && state!="retained")return "conflict";
        if(action=="approve-purge" && (state!="purge_requested" || requestedBy==actor.ToString("D") ||
            retainUntil>DateTime.UtcNow))return "conflict";
        if(action=="cancel-purge" && state is not ("purge_requested" or "purge_approved"))return "conflict";

        // Require an exact, deliberate phrase. No secret or file paths are accepted.
        string phrase=action switch {
            "reactivate"=>"REACTIVATE "+site.ToString("D"),
            "request-purge"=>"PURGE "+site.ToString("D"),
            "approve-purge"=>"APPROVE PURGE "+site.ToString("D"),
            _=>"CANCEL PURGE "+site.ToString("D")
        };
        if(!string.Equals(confirmation,phrase,StringComparison.Ordinal))return "invalid-confirmation";
        string next=action switch {
            "reactivate"=>"reactivation_requested",
            "request-purge"=>"purge_requested",
            "approve-purge"=>"purge_approved",
            _=>"retained"
        };
        await using(var update=db.CreateCommand())
        {
            update.Transaction=tx;
            update.CommandText=action switch {
                "reactivate"=>@"UPDATE website_retention SET state='reactivation_requested',reactivation_requested_by=@actor,reactivation_requested_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "request-purge"=>@"UPDATE website_retention SET state='purge_requested',purge_requested_by=@actor,purge_requested_utc=UTC_TIMESTAMP(6),purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "approve-purge"=>@"UPDATE website_retention SET state='purge_approved',purge_approved_by=@actor,purge_approved_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                _=>@"UPDATE website_retention SET state='retained',purge_requested_by=NULL,purge_requested_utc=NULL,purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site"
            };
            update.Parameters.AddWithValue("@site",site.ToString("D"));
            update.Parameters.AddWithValue("@actor",actor.ToString("D"));
            if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Retention state update failed.");
        }
        if(action=="cancel-purge")
        {
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}
 AND i.storage_key IS NOT NULL
     AND i.size_bytes IS NOT NULL)
 AND NOT EXISTS(SELECT 1 FROM hosting_backup_items bad
     WHERE bad.backup_id=b.backup_id AND
     (bad.state<>'succeeded' OR bad.sha256 IS NULL OR bad.storage_key IS NULL OR bad.size_bytes IS NULL))
ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT 1";
            backup.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await backup.ExecuteReaderAsync(ct);
            if(await reader.ReadAsync(ct))
            {
                backupId=Guid.Parse(reader.GetString(0));
                backupHash=reader.GetString(1);
            }
        }
        int activeSites,activeBackups;
        await using(var ops=db.CreateCommand())
        {
            ops.Transaction=tx;
            ops.CommandText=@"SELECT COUNT(*) FROM website_operations
WHERE site_id=@site AND state IN ('queued','leased','needsAttention')";
            ops.Parameters.AddWithValue("@site",site.ToString("D"));
            activeSites=Convert.ToInt32(await ops.ExecuteScalarAsync(ct));
        }
        await using(var ops=db.CreateCommand())
        {
            ops.Transaction=tx;
            ops.CommandText=@"SELECT COUNT(*) FROM hosting_backup_operations o
JOIN hosting_backup_sets b ON b.backup_id=o.backup_id
WHERE b.site_id=@site AND o.state IN ('queued','leased','needsAttention')";
            ops.Parameters.AddWithValue("@site",site.ToString("D"));
            activeBackups=Convert.ToInt32(await ops.ExecuteScalarAsync(ct));
        }
        var blockers=new List<string>();
        if(!deprovisioned)blockers.Add("site_not_deprovisioned");
        if(state is not ("retained" or "reactivation_requested" or "purge_requested" or "purge_approved"))
            blockers.Add("invalid_retention_state");
        if(backupId is null)blockers.Add("no_ready_files_backup_metadata");
        if(activeSites!=0)blockers.Add("active_website_operations");
        if(activeBackups!=0)blockers.Add("active_backup_operations");
        // Other families (migration/deployment/SSL/etc) and backup bytes are not yet verified.
        blockers.Add("agent_backup_artifact_not_verified");
        blockers.Add("cross_service_jobs_not_verified");
        await tx.CommitAsync(ct);
        return new(site,state!,deprovisioned,backupId,backupHash,backupId is not null,
            activeSites,activeBackups,false,blockers);
    }

    public async Task<WebsiteRetentionView?> GetAsync(Guid actor, Guid session, string tenant, Guid site, CancellationToken ct = default)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,false,ct)) return null;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT r.state,r.retain_until_utc,w.deprovisioned_utc,r.purge_requested_utc,
r.purge_approved_utc,r.reactivation_requested_utc
FROM hosting_websites w JOIN website_retention r ON r.site_id=w.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site";
        cmd.Parameters.AddWithValue("@tenant",tenant);
        cmd.Parameters.AddWithValue("@site",site.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0),Utc(reader,1)!.Value,Utc(reader,2),Utc(reader,3),Utc(reader,4),Utc(reader,5),false);
    }

    // Requests only; this method never restores or deletes files, databases, or certificates.
    public async Task<string> RequestAsync(Guid actor, Guid session, string tenant, Guid site, string action, string confirmation, CancellationToken ct = default)
    {
        if (action is not ("reactivate" or "request-purge" or "approve-purge" or "cancel-purge"))
            throw new ArgumentException("Unknown retention action.");
        if (site == Guid.Empty || string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Invalid website.");
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,action is "request-purge" or "approve-purge" or "cancel-purge",ct))
            return "forbidden";

        string? state = null, requestedBy = null;
        DateTime retainUntil = DateTime.MinValue;
        bool deprovisioned = false;
        await using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText=@"SELECT r.state,r.retain_until_utc,r.purge_requested_by,(w.deprovisioned_utc IS NOT NULL)
FROM website_retention r JOIN hosting_websites w ON w.site_id=r.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site FOR UPDATE";
            check.Parameters.AddWithValue("@tenant",tenant);
            check.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await check.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return "not-found";
            state=reader.GetString(0);
            retainUntil=Utc(reader,1)!.Value;
            requestedBy=reader.IsDBNull(2)?null:reader.GetString(2);
            deprovisioned=reader.GetBoolean(3);
        }
        if(!deprovisioned)return "conflict";
        if(action=="reactivate" && state!="retained")return "conflict";
        if(action=="request-purge" && state!="retained")return "conflict";
        if(action=="approve-purge" && (state!="purge_requested" || requestedBy==actor.ToString("D") ||
            retainUntil>DateTime.UtcNow))return "conflict";
        if(action=="cancel-purge" && state is not ("purge_requested" or "purge_approved"))return "conflict";

        // Require an exact, deliberate phrase. No secret or file paths are accepted.
        string phrase=action switch {
            "reactivate"=>"REACTIVATE "+site.ToString("D"),
            "request-purge"=>"PURGE "+site.ToString("D"),
            "approve-purge"=>"APPROVE PURGE "+site.ToString("D"),
            _=>"CANCEL PURGE "+site.ToString("D")
        };
        if(!string.Equals(confirmation,phrase,StringComparison.Ordinal))return "invalid-confirmation";
        string next=action switch {
            "reactivate"=>"reactivation_requested",
            "request-purge"=>"purge_requested",
            "approve-purge"=>"purge_approved",
            _=>"retained"
        };
        await using(var update=db.CreateCommand())
        {
            update.Transaction=tx;
            update.CommandText=action switch {
                "reactivate"=>@"UPDATE website_retention SET state='reactivation_requested',reactivation_requested_by=@actor,reactivation_requested_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "request-purge"=>@"UPDATE website_retention SET state='purge_requested',purge_requested_by=@actor,purge_requested_utc=UTC_TIMESTAMP(6),purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "approve-purge"=>@"UPDATE website_retention SET state='purge_approved',purge_approved_by=@actor,purge_approved_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                _=>@"UPDATE website_retention SET state='retained',purge_requested_by=NULL,purge_requested_utc=NULL,purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site"
            };
            update.Parameters.AddWithValue("@site",site.ToString("D"));
            update.Parameters.AddWithValue("@actor",actor.ToString("D"));
            if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Retention state update failed.");
        }
        if(action=="cancel-purge")
        {
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}
 AND i.storage_key IS NOT NULL)
 AND NOT EXISTS(SELECT 1 FROM hosting_backup_items i WHERE i.backup_id=b.backup_id
     AND (i.state<>'succeeded' OR i.sha256 IS NULL OR i.storage_key IS NULL OR i.size_bytes IS NULL))
ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT 1";
            proof.Parameters.AddWithValue("@verification",Guid.NewGuid().ToString("D"));
            proof.Parameters.AddWithValue("@site",site.ToString("D"));
            proof.Parameters.AddWithValue("@actor",actor.ToString("D"));
            // If no backup qualifies, the request remains manual review only.
            try { await proof.ExecuteNonQueryAsync(ct); }
            catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
        }
        if(action=="cancel-purge")
        {
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}

 AND EXISTS(SELECT 1 FROM hosting_backup_items i
     WHERE i.backup_id=b.backup_id AND i.item_kind='files' AND i.state='succeeded'
     AND i.sha256 REGEXP '^[0-9A-Fa-f]{64}
    public async Task<WebsiteRetentionView?> GetAsync(Guid actor, Guid session, string tenant, Guid site, CancellationToken ct = default)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,false,ct)) return null;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT r.state,r.retain_until_utc,w.deprovisioned_utc,r.purge_requested_utc,
r.purge_approved_utc,r.reactivation_requested_utc
FROM hosting_websites w JOIN website_retention r ON r.site_id=w.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site";
        cmd.Parameters.AddWithValue("@tenant",tenant);
        cmd.Parameters.AddWithValue("@site",site.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0),Utc(reader,1)!.Value,Utc(reader,2),Utc(reader,3),Utc(reader,4),Utc(reader,5),false);
    }

    // Requests only; this method never restores or deletes files, databases, or certificates.
    public async Task<string> RequestAsync(Guid actor, Guid session, string tenant, Guid site, string action, string confirmation, CancellationToken ct = default)
    {
        if (action is not ("reactivate" or "request-purge" or "approve-purge" or "cancel-purge"))
            throw new ArgumentException("Unknown retention action.");
        if (site == Guid.Empty || string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Invalid website.");
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,action is "request-purge" or "approve-purge" or "cancel-purge",ct))
            return "forbidden";

        string? state = null, requestedBy = null;
        DateTime retainUntil = DateTime.MinValue;
        bool deprovisioned = false;
        await using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText=@"SELECT r.state,r.retain_until_utc,r.purge_requested_by,(w.deprovisioned_utc IS NOT NULL)
FROM website_retention r JOIN hosting_websites w ON w.site_id=r.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site FOR UPDATE";
            check.Parameters.AddWithValue("@tenant",tenant);
            check.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await check.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return "not-found";
            state=reader.GetString(0);
            retainUntil=Utc(reader,1)!.Value;
            requestedBy=reader.IsDBNull(2)?null:reader.GetString(2);
            deprovisioned=reader.GetBoolean(3);
        }
        if(!deprovisioned)return "conflict";
        if(action=="reactivate" && state!="retained")return "conflict";
        if(action=="request-purge" && state!="retained")return "conflict";
        if(action=="approve-purge" && (state!="purge_requested" || requestedBy==actor.ToString("D") ||
            retainUntil>DateTime.UtcNow))return "conflict";
        if(action=="cancel-purge" && state is not ("purge_requested" or "purge_approved"))return "conflict";

        // Require an exact, deliberate phrase. No secret or file paths are accepted.
        string phrase=action switch {
            "reactivate"=>"REACTIVATE "+site.ToString("D"),
            "request-purge"=>"PURGE "+site.ToString("D"),
            "approve-purge"=>"APPROVE PURGE "+site.ToString("D"),
            _=>"CANCEL PURGE "+site.ToString("D")
        };
        if(!string.Equals(confirmation,phrase,StringComparison.Ordinal))return "invalid-confirmation";
        string next=action switch {
            "reactivate"=>"reactivation_requested",
            "request-purge"=>"purge_requested",
            "approve-purge"=>"purge_approved",
            _=>"retained"
        };
        await using(var update=db.CreateCommand())
        {
            update.Transaction=tx;
            update.CommandText=action switch {
                "reactivate"=>@"UPDATE website_retention SET state='reactivation_requested',reactivation_requested_by=@actor,reactivation_requested_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "request-purge"=>@"UPDATE website_retention SET state='purge_requested',purge_requested_by=@actor,purge_requested_utc=UTC_TIMESTAMP(6),purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "approve-purge"=>@"UPDATE website_retention SET state='purge_approved',purge_approved_by=@actor,purge_approved_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                _=>@"UPDATE website_retention SET state='retained',purge_requested_by=NULL,purge_requested_utc=NULL,purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site"
            };
            update.Parameters.AddWithValue("@site",site.ToString("D"));
            update.Parameters.AddWithValue("@actor",actor.ToString("D"));
            if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Retention state update failed.");
        }
        if(action=="cancel-purge")
        {
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}
 AND i.storage_key IS NOT NULL
     AND i.size_bytes IS NOT NULL)
 AND NOT EXISTS(SELECT 1 FROM hosting_backup_items bad
     WHERE bad.backup_id=b.backup_id AND
     (bad.state<>'succeeded' OR bad.sha256 IS NULL OR bad.storage_key IS NULL OR bad.size_bytes IS NULL))
ORDER BY b.created_utc DESC,b.backup_id DESC LIMIT 1";
            backup.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await backup.ExecuteReaderAsync(ct);
            if(await reader.ReadAsync(ct))
            {
                backupId=Guid.Parse(reader.GetString(0));
                backupHash=reader.GetString(1);
            }
        }
        int activeSites,activeBackups;
        await using(var ops=db.CreateCommand())
        {
            ops.Transaction=tx;
            ops.CommandText=@"SELECT COUNT(*) FROM website_operations
WHERE site_id=@site AND state IN ('queued','leased','needsAttention')";
            ops.Parameters.AddWithValue("@site",site.ToString("D"));
            activeSites=Convert.ToInt32(await ops.ExecuteScalarAsync(ct));
        }
        await using(var ops=db.CreateCommand())
        {
            ops.Transaction=tx;
            ops.CommandText=@"SELECT COUNT(*) FROM hosting_backup_operations o
JOIN hosting_backup_sets b ON b.backup_id=o.backup_id
WHERE b.site_id=@site AND o.state IN ('queued','leased','needsAttention')";
            ops.Parameters.AddWithValue("@site",site.ToString("D"));
            activeBackups=Convert.ToInt32(await ops.ExecuteScalarAsync(ct));
        }
        var blockers=new List<string>();
        if(!deprovisioned)blockers.Add("site_not_deprovisioned");
        if(state is not ("retained" or "reactivation_requested" or "purge_requested" or "purge_approved"))
            blockers.Add("invalid_retention_state");
        if(backupId is null)blockers.Add("no_ready_files_backup_metadata");
        if(activeSites!=0)blockers.Add("active_website_operations");
        if(activeBackups!=0)blockers.Add("active_backup_operations");
        // Other families (migration/deployment/SSL/etc) and backup bytes are not yet verified.
        blockers.Add("agent_backup_artifact_not_verified");
        blockers.Add("cross_service_jobs_not_verified");
        await tx.CommitAsync(ct);
        return new(site,state!,deprovisioned,backupId,backupHash,backupId is not null,
            activeSites,activeBackups,false,blockers);
    }

    public async Task<WebsiteRetentionView?> GetAsync(Guid actor, Guid session, string tenant, Guid site, CancellationToken ct = default)
    {
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,false,ct)) return null;
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT r.state,r.retain_until_utc,w.deprovisioned_utc,r.purge_requested_utc,
r.purge_approved_utc,r.reactivation_requested_utc
FROM hosting_websites w JOIN website_retention r ON r.site_id=w.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site";
        cmd.Parameters.AddWithValue("@tenant",tenant);
        cmd.Parameters.AddWithValue("@site",site.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new(reader.GetString(0),Utc(reader,1)!.Value,Utc(reader,2),Utc(reader,3),Utc(reader,4),Utc(reader,5),false);
    }

    // Requests only; this method never restores or deletes files, databases, or certificates.
    public async Task<string> RequestAsync(Guid actor, Guid session, string tenant, Guid site, string action, string confirmation, CancellationToken ct = default)
    {
        if (action is not ("reactivate" or "request-purge" or "approve-purge" or "cancel-purge"))
            throw new ArgumentException("Unknown retention action.");
        if (site == Guid.Empty || string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Invalid website.");
        await using var db = new MySqlConnection(connectionString);
        await db.OpenAsync(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        if (!await Authorized(db,tx,actor,session,tenant,action is "request-purge" or "approve-purge" or "cancel-purge",ct))
            return "forbidden";

        string? state = null, requestedBy = null;
        DateTime retainUntil = DateTime.MinValue;
        bool deprovisioned = false;
        await using(var check=db.CreateCommand())
        {
            check.Transaction=tx;
            check.CommandText=@"SELECT r.state,r.retain_until_utc,r.purge_requested_by,(w.deprovisioned_utc IS NOT NULL)
FROM website_retention r JOIN hosting_websites w ON w.site_id=r.site_id
WHERE w.tenant_id=@tenant AND w.site_id=@site FOR UPDATE";
            check.Parameters.AddWithValue("@tenant",tenant);
            check.Parameters.AddWithValue("@site",site.ToString("D"));
            await using var reader=await check.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return "not-found";
            state=reader.GetString(0);
            retainUntil=Utc(reader,1)!.Value;
            requestedBy=reader.IsDBNull(2)?null:reader.GetString(2);
            deprovisioned=reader.GetBoolean(3);
        }
        if(!deprovisioned)return "conflict";
        if(action=="reactivate" && state!="retained")return "conflict";
        if(action=="request-purge" && state!="retained")return "conflict";
        if(action=="approve-purge" && (state!="purge_requested" || requestedBy==actor.ToString("D") ||
            retainUntil>DateTime.UtcNow))return "conflict";
        if(action=="cancel-purge" && state is not ("purge_requested" or "purge_approved"))return "conflict";

        // Require an exact, deliberate phrase. No secret or file paths are accepted.
        string phrase=action switch {
            "reactivate"=>"REACTIVATE "+site.ToString("D"),
            "request-purge"=>"PURGE "+site.ToString("D"),
            "approve-purge"=>"APPROVE PURGE "+site.ToString("D"),
            _=>"CANCEL PURGE "+site.ToString("D")
        };
        if(!string.Equals(confirmation,phrase,StringComparison.Ordinal))return "invalid-confirmation";
        string next=action switch {
            "reactivate"=>"reactivation_requested",
            "request-purge"=>"purge_requested",
            "approve-purge"=>"purge_approved",
            _=>"retained"
        };
        await using(var update=db.CreateCommand())
        {
            update.Transaction=tx;
            update.CommandText=action switch {
                "reactivate"=>@"UPDATE website_retention SET state='reactivation_requested',reactivation_requested_by=@actor,reactivation_requested_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "request-purge"=>@"UPDATE website_retention SET state='purge_requested',purge_requested_by=@actor,purge_requested_utc=UTC_TIMESTAMP(6),purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                "approve-purge"=>@"UPDATE website_retention SET state='purge_approved',purge_approved_by=@actor,purge_approved_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site",
                _=>@"UPDATE website_retention SET state='retained',purge_requested_by=NULL,purge_requested_utc=NULL,purge_approved_by=NULL,purge_approved_utc=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site"
            };
            update.Parameters.AddWithValue("@site",site.ToString("D"));
            update.Parameters.AddWithValue("@actor",actor.ToString("D"));
            if(await update.ExecuteNonQueryAsync(ct)!=1)throw new InvalidOperationException("Retention state update failed.");
        }
        if(action=="cancel-purge")
        {
            // Cancellation invalidates any unstarted execution plan within the same transaction.
            await using var cancel=db.CreateCommand();
            cancel.Transaction=tx;
            cancel.CommandText=@"UPDATE website_retention_executions SET state='cancelled',
updated_utc=UTC_TIMESTAMP(6),finished_utc=UTC_TIMESTAMP(6),error_code='operator_cancelled'
WHERE site_id=@site AND action_kind='purge' AND state='preflight'";
            cancel.Parameters.AddWithValue("@site",site.ToString("D"));
            await cancel.ExecuteNonQueryAsync(ct);
        }
        if(action=="approve-purge")
        {
            // A preflight plan is recorded, never dispatched to a destructive worker.
            var executionId=Guid.NewGuid();
            await using(var plan=db.CreateCommand())
            {
                plan.Transaction=tx;
                plan.CommandText=@"INSERT INTO website_retention_executions
(execution_id,site_id,action_kind,state,initiated_by,approved_by,created_utc,updated_utc)
VALUES(@execution,@site,'purge','preflight',@initiator,@approver,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
                plan.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                plan.Parameters.AddWithValue("@site",site.ToString("D"));
                plan.Parameters.AddWithValue("@initiator",requestedBy!);
                plan.Parameters.AddWithValue("@approver",actor.ToString("D"));
                try { await plan.ExecuteNonQueryAsync(ct); }
                catch(MySqlException ex) when(ex.Number==1062) { return "conflict"; }
            }
            foreach(var resource in new[]{"files","database","certificate","backup"})
            {
                await using var stage=db.CreateCommand();
                stage.Transaction=tx;
                stage.CommandText=@"INSERT INTO website_retention_execution_steps
(execution_id,step_kind,state) VALUES(@execution,@resource,'pending')";
                stage.Parameters.AddWithValue("@execution",executionId.ToString("D"));
                stage.Parameters.AddWithValue("@resource",resource);
                await stage.ExecuteNonQueryAsync(ct);
            }
        }
        await using(var audit=db.CreateCommand())
        {
            audit.Transaction=tx;
            audit.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@id,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@id)";
            audit.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor",actor.ToString("D"));
            audit.Parameters.AddWithValue("@action","website.retention."+action);
            audit.Parameters.AddWithValue("@site",site.ToString("D"));
            await audit.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return next;
    }

    private static DateTime? Utc(MySqlDataReader reader,int index) =>
        reader.IsDBNull(index)?null:DateTime.SpecifyKind(reader.GetDateTime(index),DateTimeKind.Utc);

    private static async Task<bool> Authorized(MySqlConnection db, MySqlTransaction tx, Guid actor, Guid session, string tenant, bool adminOnly, CancellationToken ct)
    {
        if(actor==Guid.Empty||session==Guid.Empty||string.IsNullOrWhiteSpace(tenant)||tenant.Length>128 ||
           !tenant.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"SELECT a.role_name FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@session AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
WHERE a.account_id=@actor AND a.enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));
        cmd.Parameters.AddWithValue("@session",session.ToString("D"));
        var role=await cmd.ExecuteScalarAsync(ct) as string;
        if(role is null || (adminOnly&&role!="Admin"))return false;
        if(role=="Admin")return true;
        if(role is not ("Customer" or "Reseller"))return false;
        await using var member=db.CreateCommand();
        member.Transaction=tx;
        member.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@actor AND tenant_id=@tenant FOR UPDATE";
        member.Parameters.AddWithValue("@actor",actor.ToString("D"));
        member.Parameters.AddWithValue("@tenant",tenant);
        return await member.ExecuteScalarAsync(ct) is not null;
    }
}
