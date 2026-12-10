using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ServerRuntimeCapability(string ServerId, string RuntimeKind, string RuntimeVersion, bool Enabled, DateTime UpdatedUtc);

public sealed class MariaDbServerRuntimeStore(string connectionString)
{
    public async Task<IReadOnlyList<ServerRuntimeCapability>?> ListAsync(Guid actorId, Guid sessionId, string serverId, CancellationToken token = default)
    {
        if (!ValidId(serverId)) throw new ArgumentException("Invalid server.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT server_id,runtime_kind,runtime_version,enabled,updated_utc FROM server_runtime_catalog WHERE server_id=@server ORDER BY runtime_kind,runtime_version";
        cmd.Parameters.AddWithValue("@server", serverId);
        var result = new List<ServerRuntimeCapability>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                result.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<AccountStateResult> UpsertAsync(Guid actorId, Guid sessionId, string serverId, string? kind, string? version, bool enabled, CancellationToken token = default)
    {
        if (!ValidId(serverId) || !ValidRuntime(kind, version)) throw new ArgumentException("Invalid runtime.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAdminAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        await using var server = conn.CreateCommand();
        server.Transaction = tx;
        server.CommandText = "SELECT server_id FROM hosting_servers WHERE server_id=@server AND platform='windows' FOR UPDATE";
        server.Parameters.AddWithValue("@server", serverId);
        if (await server.ExecuteScalarAsync(token) is null) return AccountStateResult.NotFound;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO server_runtime_catalog (server_id,runtime_kind,runtime_version,enabled,updated_utc) VALUES (@server,@kind,@version,@enabled,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE enabled=VALUES(enabled),updated_utc=VALUES(updated_utc)";
        cmd.Parameters.AddWithValue("@server", serverId);
        cmd.Parameters.AddWithValue("@kind", kind);
        cmd.Parameters.AddWithValue("@version", version ?? "");
        cmd.Parameters.AddWithValue("@enabled", enabled);
        await cmd.ExecuteNonQueryAsync(token);
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@id,UTC_TIMESTAMP(6),@actor,'server.runtime.update',@target,'success',@correlation)";
        audit.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        audit.Parameters.AddWithValue("@target", serverId + ":" + kind + ":" + (version ?? ""));
        audit.Parameters.AddWithValue("@correlation", Guid.NewGuid().ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    internal static async Task<bool> AvailableAsync(MySqlConnection conn, MySqlTransaction tx, string serverId, string kind, string? version, CancellationToken token)
    {
        if (kind == "static") return true;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT server_id FROM server_runtime_catalog WHERE server_id=@server AND runtime_kind=@kind AND runtime_version=@version AND enabled=1 FOR UPDATE";
        cmd.Parameters.AddWithValue("@server", serverId);
        cmd.Parameters.AddWithValue("@kind", kind);
        cmd.Parameters.AddWithValue("@version", version ?? "");
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    private static bool ValidRuntime(string? kind, string? version)
    {
        if (kind is "aspnet48" or "aspnetcore") return string.IsNullOrEmpty(version);
        if (kind != "php" || string.IsNullOrWhiteSpace(version) || version.Length > 16 || version[0]=='.' || version[^1]=='.') return false;
        var parts = version.Split('.');
        return parts.Length is 2 or 3 && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit));
    }

    private static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static async Task<bool> AuthorizeAdminAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid sessionId, CancellationToken token)
    {
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@actor AND enabled=1 AND role_name='Admin' FOR UPDATE";
        account.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        if (await account.ExecuteScalarAsync(token) is null) return false;
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@actor AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        return await session.ExecuteScalarAsync(token) is not null;
    }
}
