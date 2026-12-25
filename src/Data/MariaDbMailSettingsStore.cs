using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record MailSettingsView(string Host, int Port, string TlsMode, string? Username, bool PasswordSet, string FromAddress, string? FromName, DateTime UpdatedUtc);

// One row of outgoing mail settings. The password never leaves this class except through LoadForSendAsync.
public sealed class MariaDbMailSettingsStore(string connectionString, SecretBox? box)
{
    private const string Purpose = "mail_settings.smtp_password";
    public bool CanStorePassword => box is not null;

    public async Task<MailSettingsView?> GetAsync(CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT smtp_host,smtp_port,tls_mode,smtp_username,smtp_password_enc IS NOT NULL,from_address,from_name,updated_utc FROM mail_settings WHERE settings_id=1";
        await using var r = await cmd.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) return null;
        return new(r.GetString(0), (int)r.GetUInt32(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetBoolean(4), r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6), DateTime.SpecifyKind(r.GetDateTime(7), DateTimeKind.Utc));
    }

    public async Task<MailSettings?> LoadForSendAsync(CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT smtp_host,smtp_port,tls_mode,smtp_username,smtp_password_enc,from_address,from_name FROM mail_settings WHERE settings_id=1";
        await using var r = await cmd.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) return null;
        string? password = null;
        if (!r.IsDBNull(4))
        {
            if (box is null) return null;
            password = box.Unprotect(Purpose, (byte[])r["smtp_password_enc"]);
            if (password is null) return null;
        }
        return new(r.GetString(0), (int)r.GetUInt32(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), password, r.GetString(5), r.IsDBNull(6) ? null : r.GetString(6));
    }

    // password: null keeps the stored one, "" removes it, anything else replaces it.
    public async Task<bool> SaveAsync(Guid actor, MailSettings settings, string? password, CancellationToken token = default)
    {
        if (settings.Validate() is not null) return false;
        if (!string.IsNullOrEmpty(password) && (box is null || password.Length > 512 || password.Any(char.IsControl))) return false;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@host", settings.Host); cmd.Parameters.AddWithValue("@port", settings.Port);
        cmd.Parameters.AddWithValue("@tls", settings.TlsMode); cmd.Parameters.AddWithValue("@user", string.IsNullOrEmpty(settings.Username) ? DBNull.Value : settings.Username);
        cmd.Parameters.AddWithValue("@from", settings.FromAddress); cmd.Parameters.AddWithValue("@name", string.IsNullOrWhiteSpace(settings.FromName) ? DBNull.Value : settings.FromName);
        cmd.Parameters.AddWithValue("@actor", actor.ToString("D"));
        var passwordSql = password is null ? "smtp_password_enc" : "@pw";
        if (password is not null) cmd.Parameters.AddWithValue("@pw", password.Length == 0 ? DBNull.Value : box!.Protect(Purpose, password));
        // Clearing the username also clears a stored password: a password without a login name is meaningless.
        cmd.CommandText = "INSERT INTO mail_settings(settings_id,smtp_host,smtp_port,tls_mode,smtp_username,smtp_password_enc,from_address,from_name,updated_utc,updated_by) VALUES(1,@host,@port,@tls,@user," + (password is null ? "NULL" : "@pw") + ",@from,@name,UTC_TIMESTAMP(6),@actor) " +
            "ON DUPLICATE KEY UPDATE smtp_host=@host,smtp_port=@port,tls_mode=@tls,smtp_username=@user,smtp_password_enc=IF(@user IS NULL,NULL," + passwordSql + "),from_address=@from,from_name=@name,updated_utc=UTC_TIMESTAMP(6),updated_by=@actor";
        await cmd.ExecuteNonQueryAsync(token);
        cmd.CommandText = "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (UUID(),UTC_TIMESTAMP(6),@actor,'settings.mail.update','mail_settings','success',UUID())";
        await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return true;
    }
}
