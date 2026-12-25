using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record AgentIdentity(string ServerId, string Platform, string CertificateSha256 = "");
public sealed class MariaDbAgentStore(string connectionString)
{
    public async Task<AgentIdentity?> FindByCertificateAsync(string sha256, CancellationToken token = default)
    {
        if (sha256.Length != 64 || sha256.Any(c => !char.IsAsciiHexDigit(c)) || sha256 != sha256.ToUpperInvariant()) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT server_id, platform FROM hosting_servers WHERE agent_cert_sha256=@pin AND enabled=1 AND platform='windows' AND (agent_cert_not_after_utc IS NULL OR agent_cert_not_after_utc>UTC_TIMESTAMP(6))";
        cmd.Parameters.AddWithValue("@pin", sha256);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var server = reader.GetString(0); var platform = reader.GetString(1);
        return platform == "windows" ? new(server, platform, sha256) : null;
    }

    internal static async Task<bool> LockIdentityAsync(MySqlConnection conn, MySqlTransaction tx, string serverId, string pin, CancellationToken token)
    {
        if (string.IsNullOrEmpty(pin) || pin.Length != 64 || pin.Any(c => !char.IsAsciiHexDigit(c)) || pin != pin.ToUpperInvariant()) return false;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT server_id FROM hosting_servers WHERE server_id=@server AND platform='windows' AND enabled=1 AND agent_cert_sha256=@pin AND (agent_cert_not_after_utc IS NULL OR agent_cert_not_after_utc>UTC_TIMESTAMP(6)) FOR UPDATE";
        cmd.Parameters.AddWithValue("@server", serverId);
        cmd.Parameters.AddWithValue("@pin", pin);
        return await cmd.ExecuteScalarAsync(token) is not null;
    }
}
