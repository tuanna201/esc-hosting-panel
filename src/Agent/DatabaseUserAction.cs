using System.Data;
using Esc.Panel.Core;
using Microsoft.Data.SqlClient;
using MySqlConnector;

namespace Esc.Panel.Agent;

/// <summary>
/// Creates, re-grants, resets and drops the engine logins the panel manages for website database users.
/// Names are never taken from the panel as typed: the login must equal "escx_"+user id and every database must equal
/// "escd_"+database id, otherwise nothing is touched. Every operation is safe to repeat.
/// </summary>
internal static class DatabaseUserAction
{
    internal sealed record Grant(Guid DatabaseId, string DatabaseName, string Access);
    internal sealed record Result(bool Success, string? Password, string? ErrorCode);

    internal static async Task<Result> ExecuteAsync(Guid userId, string kind, string engine, string login, IReadOnlyList<Grant> grants, CancellationToken token)
    {
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_DATABASES", "Database user management");
        if (userId == Guid.Empty || !DatabaseUserPolicy.ValidOperationKind(kind) || !DatabaseUserPolicy.ValidEngine(engine) || !DatabaseUserPolicy.LoginMatches(userId, login))
            throw new ArgumentException("Invalid database user request.");
        if (grants.Count > DatabaseUserPolicy.MaxGrantsPerUser || grants.Any(g => g.DatabaseName != DatabaseUserPolicy.DatabaseNameFor(g.DatabaseId) || !DatabaseUserPolicy.ValidAccess(g.Access)) ||
            grants.Select(g => g.DatabaseName).Distinct().Count() != grants.Count)
            throw new ArgumentException("Invalid database access list.");
        var password = kind is "create" or "password" ? DatabaseProvisioningAction.CreatePassword() : null;
        try
        {
            if (engine == "sqlserver")
            {
                if (!AgentExecutionPolicy.Allows("ESC_SQL_LAB_CONFIRM")) return new(false, null, "sqlserver-gate-disabled");
                var connection = AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_SQL_CONNECTION", "ESC_SQL_LAB_CONNECTION");
                if (string.IsNullOrWhiteSpace(connection)) return new(false, null, "sqlserver-connection-missing");
                var builder = SqlServerBuilder(connection);
                if (builder is null) return new(false, null, "sqlserver-not-local");
                await ApplySqlServerAsync(builder, kind, login, password, grants, token);
            }
            else
            {
                if (!AgentExecutionPolicy.Allows("ESC_MYSQL_LAB_CONFIRM")) return new(false, null, "mysql-gate-disabled");
                var connection = AgentExecutionPolicy.Value("ESC_AGENT_PRODUCTION_MYSQL_CONNECTION", "ESC_MYSQL_LAB_CONNECTION");
                if (string.IsNullOrWhiteSpace(connection)) return new(false, null, "mysql-connection-missing");
                var builder = MySqlBuilder(connection);
                if (builder is null) return new(false, null, "mysql-not-local");
                await using var conn = new MySqlConnection(builder.ConnectionString);
                await conn.OpenAsync(token);
                await ApplyMySqlAsync(conn, kind, login, password, grants, token);
            }
            return new(true, password, null);
        }
        catch (DatabaseUserRefusedException ex) { return new(false, null, ex.Code); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return new(false, null, engine == "sqlserver" ? "sqlserver-failed" : "mysql-failed"); }
    }

    internal sealed class DatabaseUserRefusedException(string code) : Exception(code) { public string Code { get; } = code; }

    private static MySqlConnectionStringBuilder? MySqlBuilder(string connection)
    {
        var builder = new MySqlConnectionStringBuilder(connection);
        if (!(builder.Server.Equals("127.0.0.1", StringComparison.Ordinal) || builder.Server.Equals("localhost", StringComparison.OrdinalIgnoreCase)) || builder.Port == 0) return null;
        builder.Database = ""; builder.Pooling = false; builder.ConnectionTimeout = 10; builder.SslMode = MySqlSslMode.Required;
        return builder;
    }

    private static SqlConnectionStringBuilder? SqlServerBuilder(string connection)
    {
        var builder = new SqlConnectionStringBuilder(connection);
        var source = builder.DataSource;
        if (!string.IsNullOrEmpty(builder.AttachDBFilename) || builder.UserInstance ||
            !(source.Equals("localhost", StringComparison.OrdinalIgnoreCase) || source.StartsWith("localhost\\", StringComparison.OrdinalIgnoreCase) || source.Equals("127.0.0.1", StringComparison.Ordinal)))
            return null;
        builder.InitialCatalog = "master"; builder.Encrypt = true; builder.TrustServerCertificate = false; builder.PersistSecurityInfo = false;
        builder.Pooling = false; builder.Enlist = false; builder.MultipleActiveResultSets = false; builder.ConnectTimeout = 10;
        return builder;
    }

    // ---- MySQL / MariaDB ---------------------------------------------------------------------------------------

    /// <summary>Applies one operation on an open connection. Public to the tests; the caller has already validated the names.</summary>
    internal static async Task ApplyMySqlAsync(MySqlConnection conn, string kind, string login, string? password, IReadOnlyList<Grant> grants, CancellationToken token)
    {
        if (!DatabaseUserPolicy.IsManagedLogin(login)) throw new DatabaseUserRefusedException("name_mismatch");
        var account = $"'{login}'@'localhost'";
        if (kind == "drop")
        {
            await RunAsync(conn, $"DROP USER IF EXISTS {account}", token);
            if (await UserCountAsync(conn, login, token) != 0) throw new DatabaseUserRefusedException("mysql-verify-failed");
            return;
        }
        if (kind is "create" or "password")
        {
            if (password is null) throw new DatabaseUserRefusedException("password_missing");
            // CREATE ... IF NOT EXISTS then ALTER: the stored password is always the one just generated, also when this repeats a half-finished run.
            await RunAsync(conn, $"CREATE USER IF NOT EXISTS {account} IDENTIFIED BY @password", token, ("@password", password));
            await RunAsync(conn, $"ALTER USER {account} IDENTIFIED BY @password", token, ("@password", password));
        }
        else if (await UserCountAsync(conn, login, token) != 1) throw new DatabaseUserRefusedException("user_missing");
        if (kind == "password") return;

        var current = new List<string>();
        await using (var existing = conn.CreateCommand())
        {
            existing.CommandText = "SELECT DISTINCT TABLE_SCHEMA FROM information_schema.SCHEMA_PRIVILEGES WHERE GRANTEE=@grantee";
            existing.Parameters.AddWithValue("@grantee", account);
            await using var r = await existing.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) current.Add(r.GetString(0));
        }
        foreach (var schema in current.Where(DatabaseUserPolicy.IsManagedDatabase))
            await RunAsync(conn, $"REVOKE ALL PRIVILEGES ON `{schema}`.* FROM {account}", token);
        foreach (var grant in grants)
        {
            var privileges = grant.Access == DatabaseUserPolicy.Full ? "ALL PRIVILEGES" : "SELECT, SHOW VIEW";
            await RunAsync(conn, $"GRANT {privileges} ON `{grant.DatabaseName}`.* TO {account}", token);
        }
        await VerifyMySqlGrantsAsync(conn, account, grants, token);
    }

    private static async Task VerifyMySqlGrantsAsync(MySqlConnection conn, string account, IReadOnlyList<Grant> grants, CancellationToken token)
    {
        var actual = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT TABLE_SCHEMA,PRIVILEGE_TYPE FROM information_schema.SCHEMA_PRIVILEGES WHERE GRANTEE=@grantee";
        cmd.Parameters.AddWithValue("@grantee", account);
        await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token))
        {
            var schema = r.GetString(0);
            if (!DatabaseUserPolicy.IsManagedDatabase(schema)) continue;
            if (!actual.TryGetValue(schema, out var set)) actual[schema] = set = new(StringComparer.OrdinalIgnoreCase);
            set.Add(r.GetString(1));
        }
        if (actual.Count != grants.Count) throw new DatabaseUserRefusedException("mysql-verify-failed");
        foreach (var grant in grants)
        {
            if (!actual.TryGetValue(grant.DatabaseName, out var set) || !set.Contains("SELECT")) throw new DatabaseUserRefusedException("mysql-verify-failed");
            var canWrite = set.Contains("INSERT") || set.Contains("DELETE") || set.Contains("DROP");
            if (canWrite != (grant.Access == DatabaseUserPolicy.Full)) throw new DatabaseUserRefusedException("mysql-verify-failed");
        }
    }

    private static async Task<long> UserCountAsync(MySqlConnection conn, string login, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM mysql.user WHERE User=@login AND Host='localhost'";
        cmd.Parameters.AddWithValue("@login", login);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
    }

    private static async Task RunAsync(MySqlConnection conn, string sql, CancellationToken token, params (string Name, object Value)[] parameters)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync(token);
    }

    // ---- SQL Server --------------------------------------------------------------------------------------------

    private static async Task ApplySqlServerAsync(SqlConnectionStringBuilder master, string kind, string login, string? password, IReadOnlyList<Grant> grants, CancellationToken token)
    {
        if (!DatabaseUserPolicy.IsManagedLogin(login)) throw new DatabaseUserRefusedException("name_mismatch");
        await using var conn = new SqlConnection(master.ConnectionString);
        await conn.OpenAsync(token);
        // The managed databases that exist on this instance; only these are ever visited. Names are hex only, so they are safe inside brackets.
        var managed = new List<string>();
        await using (var list = conn.CreateCommand())
        {
            list.CommandText = "SELECT name FROM sys.databases WHERE name LIKE N'escd[_]%' AND state=0";
            await using var r = await list.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) if (DatabaseUserPolicy.IsManagedDatabase(r.GetString(0))) managed.Add(r.GetString(0));
        }
        if (kind == "drop")
        {
            foreach (var db in managed) await WithDatabaseAsync(master, db, async tenant => await RunAsync(tenant, $"IF DATABASE_PRINCIPAL_ID(N'{login}') IS NOT NULL DROP USER [{login}]", token), token);
            await RunAsync(conn, $"IF SUSER_ID(N'{login}') IS NOT NULL DROP LOGIN [{login}]", token);
            if (await ScalarAsync(conn, $"SELECT SUSER_ID(N'{login}')", token) is not null) throw new DatabaseUserRefusedException("sqlserver-verify-failed");
            return;
        }
        if (kind is "create" or "password")
        {
            if (password is null) throw new DatabaseUserRefusedException("password_missing");
            // QUOTENAME escapes single quotes inside the dynamic DDL; the password only travels as a parameter.
            var exists = await ScalarAsync(conn, $"SELECT SUSER_ID(N'{login}')", token) is not null;
            var verb = exists ? "ALTER LOGIN" : "CREATE LOGIN";
            var sql = $"DECLARE @quoted nvarchar(258)=QUOTENAME(@password, CHAR(39)); IF @quoted IS NULL THROW 50000, 'Invalid password', 1; DECLARE @sql nvarchar(max)=N'{verb} [{login}] WITH PASSWORD = N' + @quoted + N'{(exists ? "" : ", CHECK_POLICY = ON, CHECK_EXPIRATION = OFF")}'; EXEC sys.sp_executesql @sql;";
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.Add("@password", SqlDbType.NVarChar, 128).Value = password;
            await cmd.ExecuteNonQueryAsync(token);
        }
        else if (await ScalarAsync(conn, $"SELECT SUSER_ID(N'{login}')", token) is null) throw new DatabaseUserRefusedException("user_missing");
        if (kind == "password") return;

        foreach (var grant in grants)
        {
            if (!managed.Contains(grant.DatabaseName)) throw new DatabaseUserRefusedException("database_missing");
            await WithDatabaseAsync(master, grant.DatabaseName, async tenant =>
            {
                await RunAsync(tenant, $"IF DATABASE_PRINCIPAL_ID(N'{login}') IS NULL CREATE USER [{login}] FOR LOGIN [{login}]", token);
                await RunAsync(tenant, $"IF IS_ROLEMEMBER(N'db_datareader',N'{login}')<>1 ALTER ROLE [db_datareader] ADD MEMBER [{login}]", token);
                if (grant.Access == DatabaseUserPolicy.Full)
                {
                    await RunAsync(tenant, $"IF IS_ROLEMEMBER(N'db_datawriter',N'{login}')<>1 ALTER ROLE [db_datawriter] ADD MEMBER [{login}]", token);
                    await RunAsync(tenant, $"IF IS_ROLEMEMBER(N'db_ddladmin',N'{login}')<>1 ALTER ROLE [db_ddladmin] ADD MEMBER [{login}]", token);
                }
                else
                {
                    await RunAsync(tenant, $"IF IS_ROLEMEMBER(N'db_datawriter',N'{login}')=1 ALTER ROLE [db_datawriter] DROP MEMBER [{login}]", token);
                    await RunAsync(tenant, $"IF IS_ROLEMEMBER(N'db_ddladmin',N'{login}')=1 ALTER ROLE [db_ddladmin] DROP MEMBER [{login}]", token);
                }
            }, token);
        }
        // Databases that are no longer granted lose the user, so access really ends.
        foreach (var db in managed.Where(m => grants.All(g => g.DatabaseName != m)))
            await WithDatabaseAsync(master, db, async tenant => await RunAsync(tenant, $"IF DATABASE_PRINCIPAL_ID(N'{login}') IS NOT NULL DROP USER [{login}]", token), token);
        foreach (var grant in grants)
            await WithDatabaseAsync(master, grant.DatabaseName, async tenant =>
            {
                var want = grant.Access == DatabaseUserPolicy.Full ? 1 : 0;
                var state = await ScalarAsync(tenant, $"SELECT CONCAT(IS_ROLEMEMBER(N'db_datareader',N'{login}'),IS_ROLEMEMBER(N'db_datawriter',N'{login}'))", token) as string;
                if (state != "1" + want) throw new DatabaseUserRefusedException("sqlserver-verify-failed");
            }, token);
    }

    private static async Task WithDatabaseAsync(SqlConnectionStringBuilder master, string database, Func<SqlConnection, Task> action, CancellationToken token)
    {
        if (!DatabaseUserPolicy.IsManagedDatabase(database)) throw new DatabaseUserRefusedException("name_mismatch");
        var builder = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = database };
        await using var tenant = new SqlConnection(builder.ConnectionString);
        await tenant.OpenAsync(token);
        await action(tenant);
    }

    private static async Task RunAsync(SqlConnection conn, string sql, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static async Task<object?> ScalarAsync(SqlConnection conn, string sql, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var value = await cmd.ExecuteScalarAsync(token);
        return value is DBNull ? null : value;
    }
}
