using System.Security.Cryptography;
using System.Text;
using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

if (Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected)
{
    Console.Error.WriteLine("Run in an interactive console on the VM. This setup displays MFA secrets.");
    return 64;
}
var existing = args is ["--enroll-existing", _, _];
if (existing) args = args[1..];
if (args is not [var folder, var username] || !Path.IsPathFullyQualified(folder) ||
    username.Length is < 3 or > 64 ||
    !username.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-'))
{
    Console.Error.WriteLine("Expected the protected credentials directory and a valid administrator username.");
    return 64;
}

try
{
    var connFile = ReadCredential(folder, "panel.db");
    var options = new MySqlConnectionStringBuilder(connFile);
    if (options.Server != "127.0.0.1" || options.Port != 3306 ||
        options.Database != "esc_panel_prod" || options.UserID != "esc_panel_app")
        throw new InvalidOperationException("Unexpected production database configuration.");

    var key = Convert.FromBase64String(ReadCredential(folder, "mfa.key"));
    using var protector = new TotpSecretProtector(key, 1);
    CryptographicOperations.ZeroMemory(key);
    await using var conn = MariaDbConnections.Create(connFile);
    await conn.OpenAsync();
    string? passwordHash = null;
    string? currentPassword = null;
    VerifiedAccount? account = null;
    if (existing)
    {
        if (!await new MariaDbLoginLimiter(connFile).TryReserveAsync(username, default)) return 1;
        currentPassword = ReadPassword("Current administrator password: ");
        account = await new MariaDbAccountStore(connFile).VerifyAsync(username, currentPassword);
        if (account?.Role != PanelRole.Admin)
        {
            Console.Error.WriteLine("Administrator verification failed.");
            return 1;
        }
    }
    else
    {
        if (await HasAdministratorAsync(conn))
        {
            Console.Error.WriteLine("The production database already has an administrator.");
            return 1;
        }
        var password = ReadPassword("New administrator password: ");
        var confirmation = ReadPassword("Re-enter the password: ");
        if (password != confirmation)
        {
            Console.Error.WriteLine("The password confirmation did not match.");
            return 1;
        }
        passwordHash = new PasswordCredentials().Hash(password);
    }
    var secret = TotpAuthenticator.CreateSecret();
    try
    {
        Console.WriteLine($"Add a TOTP account for ESC Hosting Panel ({username}) in your authenticator.");
        Console.WriteLine($"Setup key: {TotpAuthenticator.EncodeSecret(secret)}");
        Console.Write("Enter the current 6-digit code: ");
        var code = Console.ReadLine();
        var counter = TotpAuthenticator.FindMatchingCounter(secret, code, DateTimeOffset.UtcNow, -1);
        if (counter is null)
        {
            Console.Error.WriteLine("The authenticator code did not match. No account was created.");
            return 1;
        }

        await using var acquire = conn.CreateCommand();
        acquire.CommandText = "SELECT GET_LOCK('esc-panel-initial-admin',0)";
        if (Convert.ToInt32(await acquire.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("An administrator setup is already running.");
        var issuedCodes = new List<string>(10);
        try
        {
            if (!existing && await HasAdministratorAsync(conn))
                throw new InvalidOperationException("The production database already has an administrator.");

            var id = (account?.Id ?? Guid.NewGuid()).ToString("D");
            await using var transaction = await conn.BeginTransactionAsync();
            if (existing)
            {
                await using var check = conn.CreateCommand();
                check.Transaction = transaction;
                check.CommandText = """
                    SELECT password_hash FROM panel_accounts a WHERE a.account_id=@id AND enabled=1 AND role_name='Admin'
                    AND NOT EXISTS (SELECT 1 FROM account_totp t WHERE t.account_id=a.account_id)
                    AND NOT EXISTS (SELECT 1 FROM account_recovery_codes r WHERE r.account_id=a.account_id)
                    FOR UPDATE
                    """;
                check.Parameters.AddWithValue("@id", id);
                if (await check.ExecuteScalarAsync() is not string hash ||
                    new PasswordCredentials().Verify(hash, currentPassword) == Microsoft.AspNetCore.Identity.PasswordVerificationResult.Failed)
                    throw new InvalidOperationException("Account changed or MFA already configured.");
                await WriteAsync(conn, transaction, "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@account AND revoked_utc IS NULL", ("@account", id));
            }
            else
            await WriteAsync(conn, transaction, """
                INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc)
                VALUES(@account,@user,@hash,'Admin',1,UTC_TIMESTAMP(6))
                """, ("@account", id), ("@user", username), ("@hash", passwordHash!));
            await WriteAsync(conn, transaction, """
                INSERT INTO account_totp(account_id,encrypted_secret,key_version,enabled,last_counter,created_utc)
                VALUES(@account,@secret,1,1,@counter,UTC_TIMESTAMP(6))
                """, ("@account", id), ("@secret", protector.Protect(Guid.Parse(id), secret)), ("@counter", counter.Value));

            for (var i = 0; i < 10; i++)
            {
                var recovery = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
                await WriteAsync(conn, transaction, """
                    INSERT INTO account_recovery_codes(account_id,code_digest,created_utc)
                    VALUES(@account,@digest,UTC_TIMESTAMP(6))
                    """, ("@account", id), ("@digest", SHA256.HashData(Encoding.ASCII.GetBytes(recovery))));
                issuedCodes.Add(recovery);
            }
            await WriteAsync(conn, transaction, """
                INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
                VALUES(@event,UTC_TIMESTAMP(6),'local-bootstrap',@action,@account,'success',@correlation)
                """, ("@action", existing ? "account.enroll-mfa" : "account.create-mfa"), ("@event", Guid.NewGuid().ToString("D")), ("@account", id), ("@correlation", Guid.NewGuid().ToString("D")));
            await transaction.CommitAsync();
        }
        finally
        {
            await using var release = conn.CreateCommand();
            release.CommandText = "SELECT RELEASE_LOCK('esc-panel-initial-admin')";
            await release.ExecuteScalarAsync();
        }

        Console.WriteLine("Administrator MFA enabled. Save these single-use recovery codes now.");
        foreach (var recovery in issuedCodes) Console.WriteLine(recovery);
    }
    finally { CryptographicOperations.ZeroMemory(secret); }
    return 0;
}
catch (MySqlException ex)
{
    Console.Error.WriteLine($"Administrator setup stopped with MariaDB error {ex.Number}.");
    return 1;
}
catch (Exception)
{
    Console.Error.WriteLine("Administrator setup did not complete. Check the protected configuration and existing accounts.");
    return 1;
}

static async Task<bool> HasAdministratorAsync(MySqlConnection conn)
{
    await using var command = conn.CreateCommand();
    command.CommandText = "SELECT EXISTS(SELECT 1 FROM panel_accounts WHERE role_name='Admin')";
    return Convert.ToBoolean(await command.ExecuteScalarAsync());
}

static async Task WriteAsync(MySqlConnection conn, MySqlTransaction tx, string sql, params (string Name, object Value)[] parameters)
{
    await using var command = conn.CreateCommand();
    command.Transaction = tx;
    command.CommandText = sql;
    foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter.Name, parameter.Value);
    await command.ExecuteNonQueryAsync();
}

static string ReadCredential(string directory, string name)
{
    var path = new FileInfo(Path.Combine(directory, name));
    if (!path.Exists || (path.Attributes & FileAttributes.ReparsePoint) != 0 || path.Length is < 1 or > 16384)
        throw new IOException("Invalid protected credential file.");
    for (var parent = path.Directory; parent is not null; parent = parent.Parent)
        if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Protected credentials must use a regular local path.");
    return File.ReadAllText(path.FullName).TrimEnd('\r', '\n');
}

static string ReadPassword(string label)
{
    Console.Write(label);
    var chars = new char[128];
    var length = 0;
    try
    {
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (length > 0) chars[--length] = '\0';
            }
            else if (!char.IsControl(key.KeyChar))
            {
                if (length == chars.Length) throw new ArgumentException("Password is too long.");
                chars[length++] = key.KeyChar;
            }
        }
        Console.WriteLine();
        return new string(chars, 0, length);
    }
    finally { Array.Clear(chars); }
}
