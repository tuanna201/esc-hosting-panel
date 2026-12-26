using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record WebsiteHttpRuleLease(Guid RuleId, string Kind, string SourcePath, string TargetValue, int? StatusCode);
public sealed record WebsiteTransferLease(Guid AccessId, string Protocol, string LoginName, string? SshPublicKey, int? ListenPort, bool Enabled,
    string HomeDir = "", string Permission = "readwrite", bool IssuePassword = false, bool Remove = false);
public sealed record WebsiteProtectedUserLease(string LoginName, string PasswordHash);
public sealed record WebsiteProtectedDirLease(Guid DirId, string Path, string Realm, IReadOnlyList<WebsiteProtectedUserLease> Users);
public sealed record WebsiteScheduledTaskLease(Guid TaskId, string Name, string ActionKind, string ActionValue, string ScheduleKind, string ScheduleValue, bool Enabled, bool RunNow = false);
public sealed record WebsiteOperationLease(
    Guid OperationId,
    Guid LeaseToken,
    Guid SiteId,
    Guid? SubscriptionId,
    int StorageLayoutVersion,
    string Kind,
    string PrimaryHostname,
    IReadOnlyList<string> Hostnames,
    int Port,
    string DocumentRoot,
    string RuntimeKind,
    string? RuntimeVersion,
    int CpuLimitPercent,
    int PrivateMemoryMb,
    DateTime ExpiresUtc,
    IReadOnlyList<WebsiteHttpRuleLease> HttpRules,
    IReadOnlyList<WebsiteTransferLease> TransferAccess,
    IReadOnlyList<WebsiteScheduledTaskLease> ScheduledTasks,
    IReadOnlyList<WebsiteProtectedDirLease>? ProtectedDirs = null);

public sealed class MariaDbWebsiteOperationLeases(string connectionString)
{
    public async Task<WebsiteOperationLease?> TryClaimAuthenticatedAsync(AgentIdentity identity, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256)) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;

        Guid operationId, siteId; Guid? subscriptionId; int storageLayoutVersion;
        string kind, primary, documentRoot, runtimeKind;
        string? runtimeVersion;
        int port, cpu, memory;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"SELECT o.operation_id,o.site_id,w.subscription_id,w.storage_layout_version,o.operation_kind,d.hostname,j.port,
 s.document_root,s.runtime_kind,s.runtime_version,s.cpu_limit_percent,s.private_memory_mb
FROM website_operations o
JOIN hosting_websites w ON w.site_id=o.site_id
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.tenant_id=w.tenant_id AND j.server_id=w.server_id
JOIN website_hosting_settings s ON s.site_id=w.site_id
JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary'
JOIN hosting_servers hs ON hs.server_id=w.server_id AND hs.platform='windows' AND hs.enabled=1
JOIN tenant_servers ts ON ts.tenant_id=w.tenant_id AND ts.server_id=w.server_id
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=w.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=sub.plan_id
WHERE w.server_id=@server AND w.deprovisioned_utc IS NULL AND o.state='queued' AND j.state='succeeded' AND o.operation_kind IN ('start','stop','restart','removeIis','applySettings','applyWebRules','syncTransfer','syncTasks','syncDirAuth','runTask','pollTasks')
AND (w.subscription_id IS NULL OR o.operation_kind IN ('stop','removeIis') OR
 (sub.status='active' AND sub.quota_state='normal' AND sub.starts_utc<=UTC_TIMESTAMP(6) AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND sub.server_id=w.server_id))
ORDER BY o.created_utc,o.operation_id
LIMIT 1 FOR UPDATE SKIP LOCKED";
            select.Parameters.AddWithValue("@server", identity.ServerId);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            operationId = Guid.Parse(reader.GetString(0));
            siteId = Guid.Parse(reader.GetString(1));
            subscriptionId = reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2));
            storageLayoutVersion = reader.GetByte(3);
            kind = reader.GetString(4);
            primary = reader.GetString(5);
            port = reader.GetInt32(6);
            documentRoot = reader.GetString(7);
            runtimeKind = reader.GetString(8);
            runtimeVersion = reader.IsDBNull(9) ? null : reader.GetString(9);
            cpu = reader.GetInt32(10);
            memory = checked((int)reader.GetUInt32(11));
        }

        var hosts = new List<string>();
        await using (var domains = conn.CreateCommand())
        {
            domains.Transaction = tx;
            domains.CommandText = "SELECT hostname FROM hosting_domains WHERE site_id=@site AND domain_kind='primary' LIMIT 1";
            domains.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var reader = await domains.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) hosts.Add(reader.GetString(0));
        }
        if (hosts.Count == 0 || !hosts.Contains(primary, StringComparer.OrdinalIgnoreCase)) return null;

        var rules = new List<WebsiteHttpRuleLease>();
        if (kind == "applyWebRules")
        {
            await using var ruleCmd = conn.CreateCommand();
            ruleCmd.Transaction = tx;
            ruleCmd.CommandText = "SELECT rule_id,rule_kind,source_path,target_value,status_code FROM website_http_rules WHERE site_id=@site AND enabled=1 ORDER BY created_utc,rule_id";
            ruleCmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var ruleReader = await ruleCmd.ExecuteReaderAsync(token);
            while (await ruleReader.ReadAsync(token))
                rules.Add(new(Guid.Parse(ruleReader.GetString(0)), ruleReader.GetString(1), ruleReader.GetString(2), ruleReader.GetString(3), ruleReader.IsDBNull(4) ? null : ruleReader.GetInt32(4)));
        }

        var transfer = new List<WebsiteTransferLease>();
        if (kind == "syncTransfer")
        {
            // Stamp the removals this lease carries, so completion deletes exactly those and not a later request.
            await using var stamp = conn.CreateCommand();
            stamp.Transaction = tx;
            stamp.CommandText = "UPDATE website_transfer_access SET removal_operation_id=@operation WHERE site_id=@site AND removal_requested_utc IS NOT NULL";
            stamp.Parameters.AddWithValue("@operation", operationId.ToString("D"));
            stamp.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await stamp.ExecuteNonQueryAsync(token);
            await using var transferCmd = conn.CreateCommand();
            transferCmd.Transaction = tx;
            transferCmd.CommandText = "SELECT access_id,protocol,login_name,ssh_public_key,listen_port,enabled,home_dir,permission,password_pending,removal_requested_utc IS NOT NULL FROM website_transfer_access WHERE site_id=@site ORDER BY protocol,created_utc,access_id";
            transferCmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var transferReader = await transferCmd.ExecuteReaderAsync(token);
            while (await transferReader.ReadAsync(token))
                transfer.Add(new(Guid.Parse(transferReader.GetString(0)), transferReader.GetString(1), transferReader.GetString(2),
                    transferReader.IsDBNull(3) ? null : transferReader.GetString(3), transferReader.IsDBNull(4) ? null : transferReader.GetInt32(4), transferReader.GetBoolean(5),
                    transferReader.GetString(6), transferReader.GetString(7), transferReader.GetBoolean(8) && transferReader.GetBoolean(5), transferReader.GetBoolean(9)));
        }

        var scheduledTasks = new List<WebsiteScheduledTaskLease>();
        if (kind is "syncTasks" or "runTask" or "pollTasks")
        {
            await using var taskCmd = conn.CreateCommand();
            taskCmd.Transaction = tx;
            taskCmd.CommandText = "SELECT task_id,task_name,action_kind,action_value,schedule_kind,schedule_value,enabled,(run_requested_utc IS NOT NULL) FROM website_scheduled_tasks WHERE site_id=@site ORDER BY task_name,task_id";
            taskCmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var taskReader = await taskCmd.ExecuteReaderAsync(token);
            while (await taskReader.ReadAsync(token))
                scheduledTasks.Add(new(Guid.Parse(taskReader.GetString(0)), taskReader.GetString(1), taskReader.GetString(2), taskReader.GetString(3),
                    taskReader.GetString(4), taskReader.GetString(5), taskReader.GetBoolean(6), kind == "runTask" && taskReader.GetBoolean(7)));
        }

        var protectedDirs = new List<WebsiteProtectedDirLease>();
        if (kind == ProtectedDirectoryPolicy.OperationKind)
        {
            var users = new Dictionary<Guid, List<WebsiteProtectedUserLease>>();
            await using (var userCmd = conn.CreateCommand())
            {
                userCmd.Transaction = tx;
                userCmd.CommandText = "SELECT u.dir_id,u.login_name,u.password_hash FROM website_protected_dir_users u JOIN website_protected_dirs d ON d.dir_id=u.dir_id WHERE d.site_id=@site ORDER BY u.login_name";
                userCmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
                await using var userReader = await userCmd.ExecuteReaderAsync(token);
                while (await userReader.ReadAsync(token))
                {
                    var dirId = Guid.Parse(userReader.GetString(0));
                    if (!users.TryGetValue(dirId, out var list)) users[dirId] = list = [];
                    list.Add(new(userReader.GetString(1), userReader.GetString(2)));
                }
            }
            await using var dirCmd = conn.CreateCommand();
            dirCmd.Transaction = tx;
            dirCmd.CommandText = "SELECT dir_id,dir_path,realm FROM website_protected_dirs WHERE site_id=@site ORDER BY dir_path";
            dirCmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var dirReader = await dirCmd.ExecuteReaderAsync(token);
            while (await dirReader.ReadAsync(token))
            {
                var dirId = Guid.Parse(dirReader.GetString(0));
                protectedDirs.Add(new(dirId, dirReader.GetString(1), dirReader.GetString(2), users.TryGetValue(dirId, out var u) ? u : []));
            }
        }

        var lease = Guid.NewGuid();
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE website_operations SET state='leased',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 2 MINUTE) WHERE operation_id=@id AND state='queued'";
        update.Parameters.AddWithValue("@lease", lease.ToString("D"));
        update.Parameters.AddWithValue("@id", operationId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) return null;

        await using var expiry = conn.CreateCommand();
        expiry.Transaction = tx;
        expiry.CommandText = "SELECT lease_until_utc FROM website_operations WHERE operation_id=@id";
        expiry.Parameters.AddWithValue("@id", operationId.ToString("D"));
        var expires = DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing operation lease expiry.")), DateTimeKind.Utc);

        await AuditAsync(conn, tx, identity.ServerId, "website.operation.claim", operationId, "success", token);
        await tx.CommitAsync(token);
        return new(operationId, lease, siteId, subscriptionId, storageLayoutVersion, kind, primary, hosts, port, documentRoot, runtimeKind, runtimeVersion, cpu, memory, expires, rules, transfer, scheduledTasks, protectedDirs);
    }

    public async Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity, Guid operationId, Guid leaseToken, bool verifiedSuccess, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || operationId == Guid.Empty || leaseToken == Guid.Empty) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return false;

        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = @"UPDATE website_operations o
SET o.state=@state,o.lease_token=NULL,o.lease_until_utc=NULL,o.finished_utc=CASE WHEN @verified=1 THEN UTC_TIMESTAMP(6) ELSE NULL END
WHERE o.operation_id=@id AND o.state='leased'
  AND EXISTS (SELECT 1 FROM hosting_websites w WHERE w.site_id=o.site_id AND w.server_id=@server)
  AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6)";
        update.Parameters.AddWithValue("@state", verifiedSuccess ? "succeeded" : "needsAttention");
        update.Parameters.AddWithValue("@verified", verifiedSuccess ? 1 : 0);
        update.Parameters.AddWithValue("@id", operationId.ToString("D"));
        update.Parameters.AddWithValue("@server", identity.ServerId);
        update.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) return false;

        if (verifiedSuccess)
        {
            await using var removal = conn.CreateCommand();
            removal.Transaction = tx;
            removal.CommandText = @"UPDATE hosting_websites w
SET w.deprovisioned_utc=UTC_TIMESTAMP(6)
WHERE w.server_id=@server AND EXISTS (
 SELECT 1 FROM website_operations o WHERE o.operation_id=@operation AND o.site_id=w.site_id AND o.operation_kind='removeIis')";
            removal.Parameters.AddWithValue("@operation", operationId.ToString("D"));
            removal.Parameters.AddWithValue("@server", identity.ServerId);
            await removal.ExecuteNonQueryAsync(token);

            // A finished FTP sync also finishes the removals it was asked to carry out: the Windows account, its
            // authorization rule and its folder permissions are gone, so the panel row (and its login) can go too.
            await using var ftpRemoval = conn.CreateCommand();
            ftpRemoval.Transaction = tx;
            ftpRemoval.CommandText = @"DELETE a FROM website_transfer_access a
JOIN website_operations o ON o.site_id=a.site_id
WHERE o.operation_id=@operation AND o.operation_kind='syncTransfer' AND a.removal_operation_id=o.operation_id AND a.removal_requested_utc IS NOT NULL";
            ftpRemoval.Parameters.AddWithValue("@operation", operationId.ToString("D"));
            await ftpRemoval.ExecuteNonQueryAsync(token);

            await using var retention = conn.CreateCommand();
            retention.Transaction = tx;
            retention.CommandText = @"INSERT INTO website_retention(site_id,state,retain_until_utc,updated_utc)
SELECT site_id,'retained',DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 30 DAY),UTC_TIMESTAMP(6)
FROM website_operations WHERE operation_id=@operation AND operation_kind='removeIis'
ON DUPLICATE KEY UPDATE site_id=VALUES(site_id)";
            retention.Parameters.AddWithValue("@operation", operationId.ToString("D"));
            await retention.ExecuteNonQueryAsync(token);
        }

        await AuditAsync(conn, tx, identity.ServerId, "website.operation.complete", operationId, verifiedSuccess ? "success" : "failure", token);
        await tx.CommitAsync(token);
        return true;
    }

    private static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, string actor, string action, Guid operationId, string outcome, CancellationToken token)
    {
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,@action,@target,@outcome,@correlation)";
        audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", actor);
        audit.Parameters.AddWithValue("@action", action);
        audit.Parameters.AddWithValue("@target", operationId.ToString("D"));
        audit.Parameters.AddWithValue("@outcome", outcome);
        audit.Parameters.AddWithValue("@correlation", operationId.ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
    }
}
