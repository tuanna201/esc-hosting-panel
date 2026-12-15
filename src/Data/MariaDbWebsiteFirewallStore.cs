using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record WebsiteFirewallRule(Guid RuleId, string LocalAddress, string RemoteAddress, string RequestedAction,
    string? AppliedAction, string State, Guid OperationId);

public sealed record WebsiteFirewallLease(Guid RuleId, Guid OperationId, Guid LeaseToken, string LocalAddress,
    string RemoteAddress, string Action);

public sealed class MariaDbWebsiteFirewallStore(string connectionString)
{
    private const string RuleFields = """
        rule_id, local_ip, remote_network, requested_action, applied_action,
        CASE WHEN state='leased' AND lease_until_utc<=UTC_TIMESTAMP(6) THEN 'needsAttention' ELSE state END,
        operation_id
        """;

    public async Task<IReadOnlyList<WebsiteFirewallRule>?> ListAsync(Guid actor, Guid session, string serverId, CancellationToken token)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbWindowsServerStore.AuthorizeAsync(conn, tx, actor, session, token)) return null;

        await using var select = Command(conn, tx, $"SELECT {RuleFields} FROM website_firewall_rules WHERE server_id=@server AND (state<>'applied' OR requested_action<>'remove') ORDER BY rule_id");
        select.Parameters.AddWithValue("@server", serverId);
        var result = new List<WebsiteFirewallRule>();
        await using (var rows = await select.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                result.Add(ReadRule(rows));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<AccountStateResult> QueueAsync(Guid actor, Guid session, string serverId, Guid ruleId,
        string? localAddress, string? remoteAddress, string? action, string? configuredWebsiteAddress, CancellationToken token)
    {
        if (ruleId == Guid.Empty || action is not ("enable" or "disable" or "remove"))
            throw new ArgumentException("Invalid firewall rule or action.");
        var local = WebsiteFirewallAddress.Local(localAddress);
        var remote = WebsiteFirewallAddress.Remote(remoteAddress, local);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbWindowsServerStore.AuthorizeAsync(conn, tx, actor, session, token))
            return AccountStateResult.Forbidden;
        if (action == "enable" && (configuredWebsiteAddress is null ||
            WebsiteFirewallAddress.Local(configuredWebsiteAddress) != local))
            return AccountStateResult.Conflict;

        await using var server = Command(conn, tx, """
            SELECT enabled=1 AND agent_cert_sha256 IS NOT NULL AND
                   (agent_cert_not_after_utc IS NULL OR agent_cert_not_after_utc>UTC_TIMESTAMP(6))
            FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE
            """);
        server.Parameters.AddWithValue("@server", serverId);
        var available = await server.ExecuteScalarAsync(token);
        if (available is null) return AccountStateResult.NotFound;
        if (!Convert.ToBoolean(available)) return AccountStateResult.Conflict;

        await using var select = Command(conn, tx, $"SELECT {RuleFields} FROM website_firewall_rules WHERE server_id=@server AND rule_id=@rule FOR UPDATE");
        select.Parameters.AddWithValue("@server", serverId);
        select.Parameters.AddWithValue("@rule", ruleId.ToString("D"));
        WebsiteFirewallRule? existing;
        await using (var rows = await select.ExecuteReaderAsync(token))
            existing = await rows.ReadAsync(token) ? ReadRule(rows) : null;

        if (existing is null && action != "enable") return AccountStateResult.NotFound;
        if (existing is not null)
        {
            if (existing.LocalAddress != local || existing.RemoteAddress != remote) return AccountStateResult.Conflict;
            if (existing.RequestedAction == action && existing.State is ("queued" or "leased" or "applied"))
                return AccountStateResult.Success;
            if (existing.State is "queued" or "leased" ||
                (existing.State == "needsAttention" && existing.RequestedAction != action) ||
                (existing.State == "applied" && existing.AppliedAction == "remove"))
                return AccountStateResult.Conflict;
        }

        var operation = Guid.NewGuid();
        await using var save = Command(conn, tx, existing is null ? """
            INSERT INTO website_firewall_rules
              (rule_id,server_id,local_ip,remote_network,requested_action,operation_id,state,updated_utc)
            VALUES (@rule,@server,@local,@remote,@action,@op,'queued',UTC_TIMESTAMP(6))
            """ : """
            UPDATE website_firewall_rules SET requested_action=@action,operation_id=@op,state='queued',
                lease_token=NULL,lease_until_utc=NULL,updated_utc=UTC_TIMESTAMP(6)
            WHERE server_id=@server AND rule_id=@rule
            """);
        save.Parameters.AddWithValue("@rule", ruleId.ToString("D"));
        save.Parameters.AddWithValue("@server", serverId);
        save.Parameters.AddWithValue("@local", local);
        save.Parameters.AddWithValue("@remote", remote);
        save.Parameters.AddWithValue("@action", action);
        save.Parameters.AddWithValue("@op", operation.ToString("D"));
        try { await save.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return AccountStateResult.Conflict; }

        await MariaDbWindowsServerStore.AuditAsync(conn, tx, actor, ruleId.ToString("D"),
            "server.firewall.queue." + action, operation, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    public async Task<WebsiteFirewallLease?> ClaimAsync(AgentIdentity identity, CancellationToken token)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token))
            return null;

        await using var select = Command(conn, tx, $"""
            SELECT {RuleFields} FROM website_firewall_rules WHERE server_id=@server AND state='queued'
            ORDER BY updated_utc,rule_id LIMIT 1 FOR UPDATE
            """);
        select.Parameters.AddWithValue("@server", identity.ServerId);
        WebsiteFirewallRule rule;
        await using (var rows = await select.ExecuteReaderAsync(token))
        {
            if (!await rows.ReadAsync(token)) return null;
            rule = ReadRule(rows);
        }
        var lease = Guid.NewGuid();
        await using var update = Command(conn, tx, """
            UPDATE website_firewall_rules SET state='leased',lease_token=@lease,
                lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6), INTERVAL 120 SECOND),updated_utc=UTC_TIMESTAMP(6)
            WHERE server_id=@server AND rule_id=@rule AND state='queued'
            """);
        update.Parameters.AddWithValue("@server", identity.ServerId);
        update.Parameters.AddWithValue("@rule", rule.RuleId.ToString("D"));
        update.Parameters.AddWithValue("@lease", lease.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) return null;
        await tx.CommitAsync(token);
        return new(rule.RuleId, rule.OperationId, lease, rule.LocalAddress, rule.RemoteAddress, rule.RequestedAction);
    }

    public async Task<bool> CompleteAsync(AgentIdentity identity, Guid ruleId, Guid operation, Guid lease, bool success,
        CancellationToken token)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token))
            return false;

        await using var update = Command(conn, tx, """
            UPDATE website_firewall_rules SET state=IF(@success,'applied','failed'),
                applied_action=IF(@success,requested_action,applied_action),updated_utc=UTC_TIMESTAMP(6)
            WHERE server_id=@server AND rule_id=@rule AND operation_id=@op AND state='leased'
                AND lease_token=@lease AND lease_until_utc>UTC_TIMESTAMP(6)
            """);
        update.Parameters.AddWithValue("@server", identity.ServerId);
        update.Parameters.AddWithValue("@rule", ruleId.ToString("D"));
        update.Parameters.AddWithValue("@op", operation.ToString("D"));
        update.Parameters.AddWithValue("@lease", lease.ToString("D"));
        update.Parameters.AddWithValue("@success", success);
        if (await update.ExecuteNonQueryAsync(token) != 1)
        {
            await using var verify = Command(conn, tx, """
                SELECT 1 FROM website_firewall_rules WHERE server_id=@server AND rule_id=@rule
                    AND operation_id=@op AND lease_token=@lease AND state=IF(@success,'applied','failed')
                """);
            foreach (MySqlParameter parameter in update.Parameters)
                verify.Parameters.AddWithValue(parameter.ParameterName, parameter.Value);
            return await verify.ExecuteScalarAsync(token) is not null;
        }

        await using var audit = Command(conn, tx, """
            INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
            VALUES (@id,UTC_TIMESTAMP(6),@server,'server.firewall.complete',@rule,@outcome,@op)
            """);
        audit.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@server", identity.ServerId);
        audit.Parameters.AddWithValue("@rule", ruleId.ToString("D"));
        audit.Parameters.AddWithValue("@outcome", success ? "success" : "failure");
        audit.Parameters.AddWithValue("@op", operation.ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return true;
    }

    private static WebsiteFirewallRule ReadRule(MySqlDataReader rows) => new(rows.GetGuid(0), rows.GetString(1),
        rows.GetString(2), rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4), rows.GetString(5), rows.GetGuid(6));

    private static MySqlCommand Command(MySqlConnection connection, MySqlTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }
}
