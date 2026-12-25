using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record WindowsServerSummary(string ServerId, bool Enabled, bool CertificateAssigned, DateTime? LastSeenUtc, string AgentStatus);
public sealed partial class MariaDbWindowsServerStore(string connectionString)
{
    // A registry entry is not an enrolled agent. New entries start disabled.
    public async Task<IReadOnlyList<WindowsServerSummary>?> ListAsync(Guid actor, Guid session, string? tenantId = null, CancellationToken token = default)
    {
        if (tenantId is not null && !ValidId(tenantId)) throw new ArgumentException("Invalid tenant ID.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actor, session, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = tenantId is null
            ? "SELECT s.server_id,s.enabled,s.agent_cert_sha256 IS NOT NULL,t.received_utc,CASE WHEN s.enabled=0 THEN 'disabled' WHEN s.agent_cert_sha256 IS NULL THEN 'unenrolled' WHEN t.received_utc IS NULL THEN 'neverSeen' WHEN t.received_utc >= DATE_SUB(UTC_TIMESTAMP(6), INTERVAL 120 SECOND) THEN 'online' ELSE 'offline' END FROM hosting_servers s LEFT JOIN server_telemetry t ON t.server_id=s.server_id WHERE s.platform='windows' ORDER BY s.server_id LIMIT 200"
            : "SELECT s.server_id,s.enabled,s.agent_cert_sha256 IS NOT NULL,t.received_utc,CASE WHEN s.enabled=0 THEN 'disabled' WHEN s.agent_cert_sha256 IS NULL THEN 'unenrolled' WHEN t.received_utc IS NULL THEN 'neverSeen' WHEN t.received_utc >= DATE_SUB(UTC_TIMESTAMP(6), INTERVAL 120 SECOND) THEN 'online' ELSE 'offline' END FROM hosting_servers s JOIN tenant_servers a ON a.server_id=s.server_id LEFT JOIN server_telemetry t ON t.server_id=s.server_id WHERE s.platform='windows' AND a.tenant_id=@tenant ORDER BY s.server_id LIMIT 200";
        if (tenantId is not null) cmd.Parameters.AddWithValue("@tenant", tenantId);
        var result = new List<WindowsServerSummary>();
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                result.Add(new(rows.GetString(0), rows.GetBoolean(1), rows.GetBoolean(2), rows.IsDBNull(3) ? null : DateTime.SpecifyKind(rows.GetDateTime(3), DateTimeKind.Utc), rows.GetString(4)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<AccountStateResult> RegisterAsync(Guid actor, Guid session, string? serverId, CancellationToken token = default)
    {
        if (!ValidId(serverId)) throw new ArgumentException("Invalid server ID.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actor, session, token)) return AccountStateResult.Forbidden;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO hosting_servers (server_id,platform,enabled) VALUES (@server,'windows',0)";
        cmd.Parameters.AddWithValue("@server", serverId);
        try { await cmd.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return AccountStateResult.Conflict; }
        await AuditAsync(conn, tx, actor, serverId!, "server.register", Guid.NewGuid(), token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    // Remove only an unused registry mistake. A pinned Agent identity or any
    // provisioning history must remain available for audit and reconciliation.
    public async Task<AccountStateResult> DeleteUnusedAsync(Guid actor, Guid session, string? serverId, CancellationToken token = default)
    {
        if (!ValidId(serverId)) throw new ArgumentException("Invalid server ID.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actor, session, token)) return AccountStateResult.Forbidden;
        await using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT enabled,agent_cert_sha256 FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE";
            check.Parameters.AddWithValue("@server", serverId);
            await using var rows = await check.ExecuteReaderAsync(token);
            if (!await rows.ReadAsync(token)) return AccountStateResult.NotFound;
            if (rows.GetBoolean(0) || !rows.IsDBNull(1)) return AccountStateResult.Conflict;
        }
        foreach (var table in new[] { "provisioning_jobs", "hosting_websites", "hosting_subscriptions",
            "server_runtime_catalog", "server_database_catalog", "server_backup_storage" })
        {
            await using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = $"SELECT 1 FROM {table} WHERE server_id=@server LIMIT 1 FOR UPDATE";
            check.Parameters.AddWithValue("@server", serverId);
            if (await check.ExecuteScalarAsync(token) is not null) return AccountStateResult.Conflict;
        }
        await using (var assignments = conn.CreateCommand())
        {
            assignments.Transaction = tx;
            assignments.CommandText = "DELETE FROM tenant_servers WHERE server_id=@server";
            assignments.Parameters.AddWithValue("@server", serverId);
            await assignments.ExecuteNonQueryAsync(token);
        }
        await using (var remove = conn.CreateCommand())
        {
            remove.Transaction = tx;
            remove.CommandText = "DELETE FROM hosting_servers WHERE server_id=@server AND enabled=0 AND agent_cert_sha256 IS NULL";
            remove.Parameters.AddWithValue("@server", serverId);
            try { if (await remove.ExecuteNonQueryAsync(token) != 1) return AccountStateResult.Conflict; }
            catch (MySqlException ex) when (ex.Number == 1451) { return AccountStateResult.Conflict; }
        }
        await AuditAsync(conn, tx, actor, serverId!, "server.delete-unused", Guid.NewGuid(), token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    public async Task<AccountStateResult> SetAssignmentAsync(Guid actor, Guid session, string tenantId, string serverId, bool assigned, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || !ValidId(serverId)) throw new ArgumentException("Invalid assignment.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actor, session, token)) return AccountStateResult.Forbidden;
        await using var server = conn.CreateCommand();
        server.Transaction = tx;
        server.CommandText = "SELECT server_id FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE";
        server.Parameters.AddWithValue("@server", serverId);
        if (await server.ExecuteScalarAsync(token) is null) return AccountStateResult.NotFound;
        await using var tenant = conn.CreateCommand();
        tenant.Transaction = tx;
        tenant.CommandText = "SELECT tenant_id FROM panel_tenants WHERE tenant_id=@tenant FOR UPDATE";
        tenant.Parameters.AddWithValue("@tenant", tenantId);
        if (await tenant.ExecuteScalarAsync(token) is null) return AccountStateResult.NotFound;
        // Do not detach a server with any recorded provisioning job until
        // migration/reconciliation can prove that its resources are safe to detach.
        if (!assigned)
        {
            await using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT job_id FROM provisioning_jobs WHERE server_id=@server AND tenant_id=@tenant LIMIT 1 FOR UPDATE";
            check.Parameters.AddWithValue("@server", serverId);
            check.Parameters.AddWithValue("@tenant", tenantId);
            if (await check.ExecuteScalarAsync(token) is not null) return AccountStateResult.Conflict;
        }
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = assigned
            ? "INSERT INTO tenant_servers (tenant_id,server_id) VALUES (@tenant,@server) ON DUPLICATE KEY UPDATE server_id=VALUES(server_id)"
            : "DELETE FROM tenant_servers WHERE tenant_id=@tenant AND server_id=@server";
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        cmd.Parameters.AddWithValue("@server", serverId);
        await cmd.ExecuteNonQueryAsync(token);
        var correlation = Guid.NewGuid();
        await AuditAsync(conn, tx, actor, serverId, assigned ? "server.tenant.assign" : "server.tenant.remove", correlation, token);
        await AuditAsync(conn, tx, actor, tenantId, assigned ? "tenant.server.assign" : "tenant.server.remove", correlation, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    // The caller must validate the public certificate against the configured lab CA.
    // A new or rotated pin always leaves the server disabled until explicit activation.
    public Task<AccountStateResult> SetCertificateAsync(Guid actor, Guid session, string serverId, string? pin, CancellationToken token = default)
    {
        if (pin is not null && (pin.Length != 64 || pin.Any(c => !char.IsAsciiHexDigit(c)) || pin != pin.ToUpperInvariant())) throw new ArgumentException("Invalid certificate fingerprint.");
        return ChangeIdentityAsync(actor, session, serverId, true, pin, false, token);
    }

    public Task<AccountStateResult> SetValidatedCertificateAsync(Guid actor,Guid session,string serverId,string pin,DateTime notAfterUtc,CancellationToken token=default)
    {
        if(notAfterUtc.Kind!=DateTimeKind.Utc || notAfterUtc<=DateTime.UtcNow || pin.Length!=64 || pin.Any(c=>!char.IsAsciiHexDigit(c)) || pin!=pin.ToUpperInvariant())
            throw new ArgumentException("Invalid public certificate metadata.");
        return ChangeIdentityAsync(actor,session,serverId,true,pin,false,token,notAfterUtc);
    }

    public Task<AccountStateResult> SetEnabledAsync(Guid actor, Guid session, string serverId, bool enabled, CancellationToken token = default)
        => ChangeIdentityAsync(actor, session, serverId, false, null, enabled, token);

    private async Task<AccountStateResult> ChangeIdentityAsync(Guid actor, Guid session, string serverId, bool changeCertificate, string? pin, bool enabled, CancellationToken token, DateTime? notAfterUtc = null)
    {
        if (!ValidId(serverId)) throw new ArgumentException("Invalid server ID.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actor, session, token)) return AccountStateResult.Forbidden;
        await using var server = conn.CreateCommand();
        server.Transaction = tx;
        server.CommandText = "SELECT enabled,agent_cert_sha256,(agent_cert_not_after_utc IS NULL OR agent_cert_not_after_utc>UTC_TIMESTAMP(6)) FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE";
        server.Parameters.AddWithValue("@server", serverId);
        bool previousEnabled;
        bool certificateTimeValid;
        string? previousPin;
        await using (var reader = await server.ExecuteReaderAsync(token))
        {
            if (!await reader.ReadAsync(token)) return AccountStateResult.NotFound;
            previousEnabled = reader.GetBoolean(0);
            certificateTimeValid = reader.GetBoolean(2);
            previousPin = reader.IsDBNull(1) ? null : reader.GetString(1);
        }
        if (!changeCertificate && enabled && (previousPin is null || !certificateTimeValid)) return AccountStateResult.Conflict;
        if (changeCertificate && string.Equals(previousPin, pin, StringComparison.Ordinal)) return AccountStateResult.Success;
        if (!changeCertificate && previousEnabled == enabled) return AccountStateResult.Success;
        if(changeCertificate && pin is not null)
        {
            await using var revoked=conn.CreateCommand();revoked.Transaction=tx;
            revoked.CommandText="SELECT certificate_sha256 FROM revoked_agent_certificates WHERE certificate_sha256=@pin";
            revoked.Parameters.AddWithValue("@pin",pin);
            if(await revoked.ExecuteScalarAsync(token)is not null)return AccountStateResult.Conflict;
        }
        if(changeCertificate && previousPin is not null)
        {
            await using var revoke=conn.CreateCommand();revoke.Transaction=tx;
            revoke.CommandText="INSERT INTO revoked_agent_certificates(certificate_sha256,server_id,revoked_utc,revoked_by) VALUES(@pin,@server,UTC_TIMESTAMP(6),@actor)";
            revoke.Parameters.AddWithValue("@pin",previousPin);revoke.Parameters.AddWithValue("@server",serverId);revoke.Parameters.AddWithValue("@actor",actor.ToString("D"));
            await revoke.ExecuteNonQueryAsync(token);
        }
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = changeCertificate
            ? "UPDATE hosting_servers SET agent_cert_sha256=@pin,agent_cert_not_after_utc=@expiry,enabled=0 WHERE server_id=@server"
            : "UPDATE hosting_servers SET enabled=@enabled WHERE server_id=@server";
        update.Parameters.AddWithValue("@server", serverId);
        if (changeCertificate) { update.Parameters.AddWithValue("@pin", (object?)pin ?? DBNull.Value); update.Parameters.AddWithValue("@expiry",(object?)notAfterUtc??DBNull.Value); }
        else update.Parameters.AddWithValue("@enabled", enabled);
        try { await update.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return AccountStateResult.Conflict; }
        if (changeCertificate || !enabled)
        {
            await using var telemetry = conn.CreateCommand();
            telemetry.Transaction = tx;
            telemetry.CommandText = "DELETE FROM server_telemetry WHERE server_id=@server";
            telemetry.Parameters.AddWithValue("@server", serverId);
            await telemetry.ExecuteNonQueryAsync(token);
            // Quarantine every leased queue before a replacement identity can be enabled.
            await MariaDbAgentQuarantine.QuarantineAsync(conn,tx,actor,serverId,false,token);
        }
        var action = changeCertificate ? (pin is null ? "server.certificate.revoke" : "server.certificate.assign") : (enabled ? "server.enable" : "server.disable");
        await AuditAsync(conn, tx, actor, serverId, action, Guid.NewGuid(), token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    public async Task<IReadOnlyList<ServerTelemetry>?> HistoryAsync(Guid actor,Guid session,string serverId,int hours,CancellationToken token=default)
    {
        if(!ValidId(serverId)||hours is <1 or >168)throw new ArgumentException("Invalid history request.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);
        await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAsync(conn,tx,actor,session,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=@"SELECT h.received_utc,h.snapshot_json FROM server_telemetry_history h
JOIN hosting_servers s ON s.server_id=h.server_id AND s.platform='windows'
WHERE h.server_id=@server AND h.bucket_utc>=TIMESTAMPADD(HOUR,-@hours,UTC_TIMESTAMP())
ORDER BY h.bucket_utc DESC LIMIT 10080";
        cmd.Parameters.AddWithValue("@server",serverId);cmd.Parameters.AddWithValue("@hours",hours);
        var result=new List<ServerTelemetry>();
        await using(var r=await cmd.ExecuteReaderAsync(token))
            while(await r.ReadAsync(token))
            {
                var snapshot=System.Text.Json.JsonSerializer.Deserialize<Esc.Panel.Core.AgentTelemetry>(r.GetString(1),new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
                    ??throw new InvalidOperationException("Invalid telemetry history.");
                result.Add(new(DateTime.SpecifyKind(r.GetDateTime(0),DateTimeKind.Utc),snapshot));
            }
        await tx.CommitAsync(token);result.Reverse();return result;
    }

    public async Task<AccountStateResult> SetPlacementPolicyAsync(Guid actor,Guid session,string serverId,string group,bool maintenance,int maxSites,ulong minFreeDiskBytes,int maxCpuPercent,int maxMemoryPercent,CancellationToken token=default)
    {
        if(!ValidId(serverId)||!ValidId(group)||group.Length>64||maxSites is <1 or >100000||
           maxCpuPercent is <1 or >100||maxMemoryPercent is <1 or >100||minFreeDiskBytes>long.MaxValue)
            throw new ArgumentException("Invalid placement policy.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);
        await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeAsync(conn,tx,actor,session,token))return AccountStateResult.Forbidden;
        await using(var check=conn.CreateCommand())
        {
            check.Transaction=tx;check.CommandText="SELECT server_id FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE";
            check.Parameters.AddWithValue("@server",serverId);
            if(await check.ExecuteScalarAsync(token)is null)return AccountStateResult.NotFound;
        }
        await using(var cmd=conn.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandText=@"INSERT INTO server_placement_policy
(server_id,group_code,maintenance,max_sites,min_free_disk_bytes,max_cpu_percent,max_memory_percent,updated_utc)
VALUES(@server,@group,@maintenance,@sites,@disk,@cpu,@ram,UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE group_code=VALUES(group_code),maintenance=VALUES(maintenance),max_sites=VALUES(max_sites),
min_free_disk_bytes=VALUES(min_free_disk_bytes),max_cpu_percent=VALUES(max_cpu_percent),max_memory_percent=VALUES(max_memory_percent),updated_utc=VALUES(updated_utc)";
            cmd.Parameters.AddWithValue("@server",serverId);cmd.Parameters.AddWithValue("@group",group);
            cmd.Parameters.AddWithValue("@maintenance",maintenance);cmd.Parameters.AddWithValue("@sites",maxSites);
            cmd.Parameters.AddWithValue("@disk",minFreeDiskBytes);cmd.Parameters.AddWithValue("@cpu",maxCpuPercent);
            cmd.Parameters.AddWithValue("@ram",maxMemoryPercent);await cmd.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn,tx,actor,serverId,"server.placement.policy",Guid.NewGuid(),token);
        await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    private static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    internal static async Task<bool> AuthorizeAsync(MySqlConnection conn, MySqlTransaction tx, Guid actor, Guid session, CancellationToken token)
    {
        if (actor == Guid.Empty || session == Guid.Empty) return false;
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@actor AND enabled=1 AND role_name='Admin' FOR UPDATE";
        account.Parameters.AddWithValue("@actor", actor.ToString("D"));
        if (await account.ExecuteScalarAsync(token) is null) return false;
        await using var active = conn.CreateCommand();
        active.Transaction = tx;
        active.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@actor AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        active.Parameters.AddWithValue("@actor", actor.ToString("D"));
        active.Parameters.AddWithValue("@session", session.ToString("D"));
        return await active.ExecuteScalarAsync(token) is not null;
    }

    internal static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, Guid actor, string target, string action, Guid correlation, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@id,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@correlation)";
        cmd.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("@actor", actor.ToString("D"));
        cmd.Parameters.AddWithValue("@action", action);
        cmd.Parameters.AddWithValue("@target", target);
        cmd.Parameters.AddWithValue("@correlation", correlation.ToString("D"));
        await cmd.ExecuteNonQueryAsync(token);
    }
}
