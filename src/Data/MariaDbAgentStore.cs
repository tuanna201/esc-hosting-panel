using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record AgentIdentity(string ServerId, string Platform);
public sealed class MariaDbAgentStore(string connectionString)
{
    public async Task<AgentIdentity?> FindByCertificateAsync(string sha256, CancellationToken token = default)
    {
        if (sha256.Length != 64 || sha256.Any(c => !char.IsAsciiHexDigit(c)) || sha256 != sha256.ToUpperInvariant()) return null;
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT server_id, platform FROM hosting_servers WHERE agent_cert_sha256=@pin AND enabled=1";
        cmd.Parameters.AddWithValue("@pin", sha256);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var server = reader.GetString(0); var platform = reader.GetString(1);
        return platform is "windows" or "linux" ? new(server, platform) : null;
    }
}
