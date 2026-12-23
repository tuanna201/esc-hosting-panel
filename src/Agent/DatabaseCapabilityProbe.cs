using Esc.Panel.Core;
using Microsoft.Data.SqlClient;
using MySqlConnector;

namespace Esc.Panel.Agent;

// Capabilities come from the Agent's protected local connections, never from
// an administrator typing a hostname or password into the panel.
internal static class DatabaseCapabilityProbe
{
    internal static async Task<IReadOnlyList<DatabaseEngineSnapshot>> CollectAsync(CancellationToken token)
    {
        var found = new List<DatabaseEngineSnapshot>();
        var sql = AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_SQL_CONNECTION", "ESC_SQL_LAB_CONNECTION");
        if (!string.IsNullOrWhiteSpace(sql))
        {
            try
            {
                var options = new SqlConnectionStringBuilder(sql) { ConnectTimeout = 2 };
                if (LocalSql(options.DataSource))
                {
                    await using var connection = new SqlConnection(options.ConnectionString);
                    await connection.OpenAsync(token);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT CONVERT(varchar(32),SERVERPROPERTY('ProductVersion'))";
                    command.CommandTimeout = 2;
                    var version = (await command.ExecuteScalarAsync(token))?.ToString();
                    if (ValidVersion(version)) found.Add(new("sqlserver", version!));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { /* An unavailable engine is not advertised. */ }
        }
        var mysql = AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_MYSQL_CONNECTION", "ESC_MYSQL_LAB_CONNECTION");
        if (!string.IsNullOrWhiteSpace(mysql))
        {
            try
            {
                var options = new MySqlConnectionStringBuilder(mysql) { ConnectionTimeout = 2, DefaultCommandTimeout = 2 };
                if (options.Server is "127.0.0.1" or "localhost")
                {
                    await using var connection = new MySqlConnection(options.ConnectionString);
                    await connection.OpenAsync(token);
                    await using var command = connection.CreateCommand();
                    command.CommandText = "SELECT VERSION()";
                    var version = (await command.ExecuteScalarAsync(token))?.ToString();
                    var normalized = version?.Split('-', 2)[0];
                    if (ValidVersion(normalized)) found.Add(new(version!.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? "mariadb" : "mysql", normalized!));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception) { /* An unavailable engine is not advertised. */ }
        }
        return found;
    }

    private static bool LocalSql(string server) => (server is "." or "(local)" or "localhost" or "127.0.0.1") ||
        (server.StartsWith(@".\", StringComparison.Ordinal) && server.Length > 2) ||
        server.StartsWith(@"localhost\", StringComparison.OrdinalIgnoreCase) ||
        server.StartsWith(@"(local)\", StringComparison.OrdinalIgnoreCase) ||
        server.StartsWith(@"127.0.0.1\", StringComparison.OrdinalIgnoreCase) ||
        server.StartsWith("tcp:127.0.0.1,", StringComparison.OrdinalIgnoreCase);
    private static bool ValidVersion(string? version) => version is { Length: > 0 and <= 32 } &&
        version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}
