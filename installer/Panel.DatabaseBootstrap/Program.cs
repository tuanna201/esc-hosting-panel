using System.Security.Cryptography;
using System.Text;
using Esc.Panel.Data;
using MySqlConnector;

// Separate operator-only upgrade mode: do not create accounts or rotate application secrets.
if (args is ["--upgrade-existing", var upgradeAdminFile, var upgradeMigrations])
    return await UpgradeExistingAsync(upgradeAdminFile, upgradeMigrations);

if (args is not [var administratorFile, var secretsDirectory, var migrationsDirectory])
{
    Console.Error.WriteLine("Expected the administrator connection file, protected output directory and migration directory.");
    return 64;
}

const string schema = "esc_panel_prod";
const string schemaGrant = @"esc\_panel\_prod";
const string applicationUser = "esc_panel_app";
var phase = "preflight";
try
{
    RequireRegularPath(administratorFile, directory: false);
    RequireRegularPath(secretsDirectory, directory: true);
    if (Directory.EnumerateFileSystemEntries(secretsDirectory).Any())
        throw new InvalidOperationException("Credential output directory is not empty.");

    var source = new FileInfo(administratorFile);
    if (source.Length is < 1 or > 16384) throw new InvalidOperationException("Invalid connection file.");
    var administrator = new MySqlConnectionStringBuilder(File.ReadAllText(administratorFile).TrimEnd('\r', '\n'));
    if (administrator.Server != "127.0.0.1" || administrator.Port == 0 ||
        string.IsNullOrEmpty(administrator.UserID) || string.IsNullOrEmpty(administrator.Password))
        throw new InvalidOperationException("Expected a password-protected administrator connection to local MariaDB.");

    var migrationFiles = Directory.GetFiles(migrationsDirectory, "*.sql");
    if (migrationFiles.Length == 0) throw new InvalidOperationException("No migrations found.");

    administrator.Database = "";
    administrator.Pooling = false;
    await using var conn = MariaDbConnections.Create(administrator.ConnectionString);
    await conn.OpenAsync();
    var locked = false;
    try
    {
        locked = Convert.ToInt32(await ScalarAsync(conn, "SELECT GET_LOCK('esc-panel-prod-bootstrap',0)")) == 1;
        if (!locked) throw new InvalidOperationException("Another Panel database bootstrap is running.");

        if (Convert.ToInt64(await ScalarAsync(conn, $"SELECT COUNT(*) FROM information_schema.schemata WHERE schema_name='{schema}'")) != 0 ||
            Convert.ToInt64(await ScalarAsync(conn, $"SELECT COUNT(*) FROM mysql.user WHERE User='{applicationUser}'")) != 0)
            throw new InvalidOperationException("Existing Panel database or account requires inspection.");

        phase = "create dedicated database";
        await ExecuteAsync(conn, $"CREATE DATABASE {schema} CHARACTER SET utf8mb4 COLLATE utf8mb4_bin");
        phase = "apply Panel database migrations";
        administrator.Database = schema;
        await new MariaDbMigrationRunner(administrator.ConnectionString).ApplyAsync(migrationsDirectory);

        phase = "create loopback-only application account";
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var verifier = NativePasswordVerifier(password);
        await ExecuteAsync(conn, $"CREATE USER '{applicationUser}'@'127.0.0.1' IDENTIFIED BY PASSWORD '{verifier}'");
        await ExecuteAsync(conn, $"GRANT SELECT, INSERT, UPDATE, DELETE ON `{schemaGrant}`.* TO '{applicationUser}'@'127.0.0.1'");

        phase = "verify application connection and migration count";
        var application = new MySqlConnectionStringBuilder
        {
            Server = "127.0.0.1",
            Port = administrator.Port,
            Database = schema,
            UserID = applicationUser,
            Password = password,
            SslMode = administrator.SslMode,
            Pooling = false
        };
        await using (var app = MariaDbConnections.Create(application.ConnectionString))
        {
            await app.OpenAsync();
            const string query = "SELECT COUNT(*) FROM schema_migrations WHERE state='completed'";
            if (Convert.ToInt32(await ScalarAsync(app, query)) != migrationFiles.Length)
                throw new InvalidOperationException("Application account cannot verify the migrated schema.");
        }

        phase = "write protected application configuration";
        WriteNew(secretsDirectory, "jwt.key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WriteNew(secretsDirectory, "mfa.key", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WriteNew(secretsDirectory, "panel.db", application.ConnectionString);
        Console.WriteLine($"PASS schema {schema}, {migrationFiles.Length} migrations and loopback-only application account.");
        Console.WriteLine("PASS application credentials and independent authentication keys written to protected files.");
    }
    finally
    {
        if (locked) await ScalarAsync(conn, "SELECT RELEASE_LOCK('esc-panel-prod-bootstrap')");
    }
}
catch (MySqlException e)
{
    Console.Error.WriteLine($"Database setup stopped during {phase}. MariaDB error {e.Number}.");
    return 1;
}
catch (Exception)
{
    Console.Error.WriteLine($"Database setup stopped during {phase}. Inspect the new schema and protected directory before retrying.");
    return 1;
}
return 0;

static async Task<int> UpgradeExistingAsync(string adminFile, string migrations)
{
    const string schema = "esc_panel_prod";
    try
    {
        RequireRegularPath(adminFile, directory: false);
        RequireRegularPath(migrations, directory: true);
        if (new FileInfo(adminFile).Length is <1 or >16384)
            throw new InvalidOperationException("Invalid connection file.");
        var admin = new MySqlConnectionStringBuilder(File.ReadAllText(adminFile).TrimEnd('\r','\n'));
        if (admin.Server != "127.0.0.1" || admin.Port == 0 || string.IsNullOrEmpty(admin.UserID)
            || string.IsNullOrEmpty(admin.Password) || admin.UserID.Equals("esc_panel_app",StringComparison.OrdinalIgnoreCase)
            || (!string.IsNullOrEmpty(admin.Database) && admin.Database != schema))
            throw new InvalidOperationException("Expected a dedicated local database administrator connection.");
        admin.Database=schema;admin.Pooling=false;
        await using var conn=MariaDbConnections.Create(admin.ConnectionString);
        await conn.OpenAsync();
        var locked=Convert.ToInt32(await ScalarAsync(conn,"SELECT GET_LOCK('esc-panel-prod-bootstrap',0)"))==1;
        if(!locked)throw new InvalidOperationException("Database maintenance already running.");
        try
        {
            // Refuse an empty or unrelated schema. MigrationRunner validates every existing checksum
            // and stops on a non-completed record; DDL is not retried automatically.
            if(Convert.ToInt64(await ScalarAsync(conn,"SELECT COUNT(*) FROM schema_migrations WHERE state='completed'"))<46)
                throw new InvalidOperationException("Existing supported schema required.");
            if(Convert.ToInt64(await ScalarAsync(conn,"SELECT COUNT(*) FROM schema_migrations WHERE state<>'completed'"))!=0)
                throw new InvalidOperationException("Incomplete migration requires administrator inspection.");
            await new MariaDbMigrationRunner(admin.ConnectionString).ApplyAsync(migrations);
            if(Convert.ToInt32(await ScalarAsync(conn,"SELECT COUNT(*) FROM schema_migrations WHERE state='completed'"))!=Directory.GetFiles(migrations,"*.sql").Length)
                throw new InvalidOperationException("Migration completion count mismatch.");
            Console.WriteLine("PASS existing Panel schema migrations; accounts and secrets unchanged.");
        }
        finally { await ScalarAsync(conn,"SELECT RELEASE_LOCK('esc-panel-prod-bootstrap')"); }
        return 0;
    }
    catch(MySqlException e) { Console.Error.WriteLine($"Existing schema upgrade stopped. MariaDB error {e.Number}; inspect migration state before retry.");return 1; }
    catch(Exception) { Console.Error.WriteLine("Existing schema upgrade stopped; inspect protected backup and migration state before retry.");return 1; }
}

static void RequireRegularPath(string path, bool directory)
{
    if (!Path.IsPathFullyQualified(path)) throw new IOException("An absolute path is required.");
    FileSystemInfo item = directory ? new DirectoryInfo(path) : new FileInfo(path);
    if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
        throw new IOException("Expected a regular local path.");
    for (var parent = directory ? ((DirectoryInfo)item).Parent : ((FileInfo)item).Directory;
        parent is not null; parent = parent.Parent)
        if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Unexpected reparse point.");
}

static string NativePasswordVerifier(string password)
{
    // MariaDB's native account plugin expects a double SHA-1 verifier.
    var clear = Encoding.ASCII.GetBytes(password);
    var first = SHA1.HashData(clear);
    try { return "*" + Convert.ToHexString(SHA1.HashData(first)); }
    finally
    {
        CryptographicOperations.ZeroMemory(clear);
        CryptographicOperations.ZeroMemory(first);
    }
}

static void WriteNew(string directory, string name, string value)
{
    using var stream = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
    using var writer = new StreamWriter(stream, new UTF8Encoding(false));
    writer.Write(value);
}

static async Task<object?> ScalarAsync(MySqlConnection connection, string sql)
{
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    return await command.ExecuteScalarAsync();
}

static async Task ExecuteAsync(MySqlConnection connection, string sql)
{
    await using var command = connection.CreateCommand();
    command.CommandText = sql;
    await command.ExecuteNonQueryAsync();
}
