using System.Data;
using Esc.Panel.Core;
using Microsoft.Data.SqlClient;
using MySqlConnector;

namespace Esc.Panel.Agent;

/// <summary>
/// Drops the database and login that the panel created for exactly one recorded website database.
/// The recorded names must equal the names derived from the database ID; nothing else is ever dropped.
/// </summary>
internal static class SubscriptionPurgeDatabases
{
    internal static async Task<string> DropAsync(Guid databaseId, string engine, string recordedDatabase, string recordedLogin, CancellationToken token)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_DATABASES", "Database deletion");
        if (engine is not ("sqlserver" or "mysql" or "mariadb")) throw new PurgeRefusedException("bad_engine");
        if (!SubscriptionPurgeNames.DatabaseNamesMatch(databaseId, recordedDatabase, recordedLogin)) throw new PurgeRefusedException("name_mismatch");
        var database = SubscriptionPurgeNames.DatabaseName(databaseId);
        var login = SubscriptionPurgeNames.DatabaseLogin(databaseId);
        return engine == "sqlserver" ? await DropSqlServerAsync(database, login, token) : await DropMySqlAsync(database, login, token);
    }

    private static async Task<string> DropMySqlAsync(string database, string login, CancellationToken token)
    {
        if (!AgentExecutionPolicy.Allows("ESC_MYSQL_LAB_CONFIRM")) throw new PurgeRefusedException("mysql_gate_disabled");
        var connection = AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_MYSQL_CONNECTION", "ESC_MYSQL_LAB_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection)) throw new PurgeRefusedException("mysql_connection_missing");
        var builder = new MySqlConnectionStringBuilder(connection);
        if (!(builder.Server.Equals("127.0.0.1", StringComparison.Ordinal) || builder.Server.Equals("localhost", StringComparison.OrdinalIgnoreCase)) || builder.Port == 0)
            throw new PurgeRefusedException("mysql_not_local");
        builder.Database = "";
        builder.Pooling = false;
        builder.ConnectionTimeout = 10;
        builder.SslMode = MySqlSslMode.Required;
        await using var conn = new MySqlConnection(builder.ConnectionString);
        await conn.OpenAsync(token);
        var (schemas, users) = await CountMySqlAsync(conn, database, login, token);
        if (schemas == 0 && users == 0) return PurgeItemReport.Absent;
        await using (var drop = conn.CreateCommand()) { drop.CommandText = $"DROP DATABASE IF EXISTS `{database}`"; await drop.ExecuteNonQueryAsync(token); }
        await using (var user = conn.CreateCommand()) { user.CommandText = $"DROP USER IF EXISTS '{login}'@'localhost'"; await user.ExecuteNonQueryAsync(token); }
        (schemas, users) = await CountMySqlAsync(conn, database, login, token);
        if (schemas != 0 || users != 0) throw new InvalidOperationException("MySQL database deletion verification failed.");
        return PurgeItemReport.Deleted;
    }

    private static async Task<(long Schemas, long Users)> CountMySqlAsync(MySqlConnection conn, string database, string login, CancellationToken token)
    {
        await using var check = conn.CreateCommand();
        check.CommandText = "SELECT (SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME=@db),(SELECT COUNT(*) FROM mysql.user WHERE User=@login AND Host='localhost')";
        check.Parameters.AddWithValue("@db", database);
        check.Parameters.AddWithValue("@login", login);
        await using var reader = await check.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    private static async Task<string> DropSqlServerAsync(string database, string login, CancellationToken token)
    {
        if (!AgentExecutionPolicy.Allows("ESC_SQL_LAB_CONFIRM")) throw new PurgeRefusedException("sqlserver_gate_disabled");
        var connection = AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_SQL_CONNECTION", "ESC_SQL_LAB_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection)) throw new PurgeRefusedException("sqlserver_connection_missing");
        var builder = new SqlConnectionStringBuilder(connection);
        var source = builder.DataSource;
        if (!string.IsNullOrEmpty(builder.AttachDBFilename) || builder.UserInstance ||
            !(source.Equals("localhost", StringComparison.OrdinalIgnoreCase) || source.StartsWith("localhost\\", StringComparison.OrdinalIgnoreCase) || source.Equals("127.0.0.1", StringComparison.Ordinal)))
            throw new PurgeRefusedException("sqlserver_not_local");
        builder.InitialCatalog = "master"; builder.Encrypt = true; builder.TrustServerCertificate = false; builder.PersistSecurityInfo = false;
        builder.Pooling = false; builder.Enlist = false; builder.MultipleActiveResultSets = false; builder.ConnectTimeout = 10;
        await using var master = new SqlConnection(builder.ConnectionString);
        await master.OpenAsync(token);
        var (db, principal) = await CountSqlServerAsync(master, database, login, token);
        if (db is null && principal is null) return PurgeItemReport.Absent;
        // Names are the validated managed names (hex only), so they are safe inside brackets.
        if (db is not null)
        {
            await using var single = master.CreateCommand();
            single.CommandText = $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];";
            await single.ExecuteNonQueryAsync(token);
        }
        if (principal is not null)
        {
            await using var dropLogin = master.CreateCommand();
            dropLogin.CommandText = $"DROP LOGIN [{login}];";
            await dropLogin.ExecuteNonQueryAsync(token);
        }
        (db, principal) = await CountSqlServerAsync(master, database, login, token);
        if (db is not null || principal is not null) throw new InvalidOperationException("SQL Server database deletion verification failed.");
        return PurgeItemReport.Deleted;
    }

    private static async Task<(int? Database, int? Login)> CountSqlServerAsync(SqlConnection master, string database, string login, CancellationToken token)
    {
        await using var check = master.CreateCommand();
        check.CommandText = "SELECT DB_ID(@db), SUSER_ID(@login)";
        check.Parameters.Add("@db", SqlDbType.NVarChar, 128).Value = database;
        check.Parameters.Add("@login", SqlDbType.NVarChar, 128).Value = login;
        await using var reader = await check.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.IsDBNull(0) ? null : Convert.ToInt32(reader.GetValue(0)), reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1)));
    }
}
