using Esc.Panel.Core;
using Microsoft.AspNetCore.Identity;
using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record VerifiedAccount(Guid Id, string Username, PanelRole Role, bool PasswordNeedsRehash)
{
    public bool MustChangePassword { get; init; }
    internal string? VerifiedHash { get; init; }
}
// Local building block only. Caller must enforce authorization and abuse protection.
public sealed class MariaDbAccountStore(string connectionString)
{
    private readonly PasswordCredentials credentials = new();
    private readonly string dummyHash = new PasswordCredentials().Hash("not-a-real-account-password");
    public async Task<Guid> CreateAsync(string username, string password, PanelRole role, string actorId, CancellationToken token = default)
    {
        if (!ValidUsername(username) || !Enum.IsDefined(role) || !ValidActor(actorId)) throw new ArgumentException("Invalid account parameters.");
        var hash = credentials.Hash(password);
        var id = Guid.NewGuid();
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "INSERT INTO panel_accounts (account_id,username,password_hash,role_name,enabled,created_utc) VALUES (@id,@user,@hash,@role,1,@time)";
        command.Parameters.AddWithValue("@id", id.ToString("D"));
        command.Parameters.AddWithValue("@user", username);
        command.Parameters.AddWithValue("@hash", hash);
        command.Parameters.AddWithValue("@role", role.ToString());
        command.Parameters.AddWithValue("@time", DateTime.UtcNow);
        await command.ExecuteNonQueryAsync(token);
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@id,@time,@actor,'account.create',@target,'success',@correlation)";
        audit.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@time", DateTime.UtcNow);
        audit.Parameters.AddWithValue("@actor", actorId);
        audit.Parameters.AddWithValue("@target", id.ToString("D"));
        audit.Parameters.AddWithValue("@correlation", Guid.NewGuid().ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return id;
    }
    public async Task<VerifiedAccount?> VerifyAsync(string? username, string? password, CancellationToken token = default)
    {
        string hash = dummyHash;
        Guid id = Guid.Empty;
        string? accountUsername = null, role = null;
        bool enabled = false, mustChange = false;
        if (ValidUsername(username))
        {
            await using var conn = MariaDbConnections.Create(connectionString);
            await conn.OpenAsync(token);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT account_id,username,password_hash,role_name,enabled,must_change_password FROM panel_accounts WHERE username=@username";
            cmd.Parameters.AddWithValue("@username", username);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token)) { id = reader.GetGuid(0); accountUsername = reader.GetString(1); hash = reader.GetString(2); role = reader.GetString(3); enabled = reader.GetBoolean(4); mustChange = reader.GetBoolean(5); }
        }
        var result = credentials.Verify(hash, password);
        if (!enabled || accountUsername is null || !Enum.TryParse<PanelRole>(role, false, out var parsed) || !Enum.IsDefined(parsed) || !string.Equals(role, parsed.ToString(), StringComparison.Ordinal) || result == PasswordVerificationResult.Failed) return null;
        return new(id, accountUsername, parsed, result == PasswordVerificationResult.SuccessRehashNeeded) { VerifiedHash = hash, MustChangePassword = mustChange };
    }

    public async Task<bool> MustChangePasswordAsync(Guid accountId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT must_change_password FROM panel_accounts WHERE account_id=@id AND enabled=1";
        cmd.Parameters.AddWithValue("@id", accountId.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) is { } v && Convert.ToInt32(v) == 1;
    }

    // Re-checks the password of an already signed-in account (administrator step-up when MFA is switched off).
    public async Task<bool> VerifyPasswordAsync(Guid accountId, string? password, CancellationToken token = default)
    {
        string hash = dummyHash;
        bool found = false;
        await using (var conn = MariaDbConnections.Create(connectionString))
        {
            await conn.OpenAsync(token);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT password_hash FROM panel_accounts WHERE account_id=@id AND enabled=1";
            cmd.Parameters.AddWithValue("@id", accountId.ToString("D"));
            if (await cmd.ExecuteScalarAsync(token) is string h) { hash = h; found = true; }
        }
        return credentials.Verify(hash, password) != PasswordVerificationResult.Failed && found;
    }

    public const int MinPasswordLength = 12;

    // Self-service password change for the signed-in account (also finishes a temporary password).
    // Other sessions and all remembered devices are revoked; the current session stays.
    public async Task<bool> ChangePasswordAsync(Guid accountId, Guid sessionId, string? current, string? next, CancellationToken token = default)
    {
        if (next is not { Length: >= MinPasswordLength and <= 1024 } || string.IsNullOrWhiteSpace(next) || current is null || next == current) return false;
        if (!await VerifyPasswordAsync(accountId, current, token)) return false;
        var hash = credentials.Hash(next);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@id", accountId.ToString("D"));
        cmd.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        cmd.Parameters.AddWithValue("@hash", hash);
        cmd.CommandText = "UPDATE panel_accounts SET password_hash=@hash,must_change_password=0 WHERE account_id=@id AND enabled=1";
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return false;
        cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@id AND session_id<>@session AND revoked_utc IS NULL";
        await cmd.ExecuteNonQueryAsync(token);
        await MariaDbTrustedDeviceStore.RevokeAllAsync(conn, tx, accountId, token);
        cmd.CommandText = "DELETE FROM account_login_limits WHERE account_id=@id";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (UUID(),UTC_TIMESTAMP(6),@id,'auth.password.change',@id,'success',UUID())";
        await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return true;
    }
    internal static bool ValidUsername(string? value) => value is { Length: >= 3 and <= 64 } && value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-');
    private static bool ValidActor(string? value) => value is { Length: >= 1 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
