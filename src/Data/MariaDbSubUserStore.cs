using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record SubUserRow(Guid AccountId, string Username, string AccessLevel, bool Enabled, DateTime CreatedUtc);

// Customer sub-users. Only the owning customer (a Customer account with no parent, a member of the tenant, with a live session) may manage them.
// A sub-user is a Customer account in the same tenant with parent_account_id and access_level set; SubUserPolicy restricts what it may call.
public sealed class MariaDbSubUserStore(string connectionString)
{
    // Returns the level of an account when it is a sub-user (null for everyone else). Used by the request gate.
    public async Task<string?> LevelAsync(Guid accountId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CASE WHEN parent_account_id IS NULL THEN NULL ELSE COALESCE(access_level,'invalid') END FROM panel_accounts WHERE account_id=@a";
        cmd.Parameters.AddWithValue("@a", accountId.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) as string;
    }

    public async Task<IReadOnlyList<SubUserRow>?> ListAsync(Guid actor, Guid session, string tenantId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await OwnerAsync(conn, tx, actor, session, tenantId, token)) return null;
        var rows = new List<SubUserRow>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT a.account_id,a.username,a.access_level,a.enabled,a.created_utc FROM panel_accounts a
JOIN account_tenants m ON m.account_id=a.account_id AND m.tenant_id=@t WHERE a.parent_account_id=@o ORDER BY a.username";
        cmd.Parameters.AddWithValue("@t", tenantId);
        cmd.Parameters.AddWithValue("@o", actor.ToString("D"));
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                rows.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3), DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return rows;
    }

    public async Task<(AccountStateResult Result, Guid AccountId)> CreateAsync(Guid actor, Guid session, string tenantId, string? username, string? password, string? level, CancellationToken token = default)
    {
        if (!SubUserPolicy.ValidUsername(username) || password is not { Length: >= 12 and <= 1024 } || !SubUserPolicy.ValidLevel(level)) throw new ArgumentException("Invalid sub-user.");
        var hash = new PasswordCredentials().Hash(password);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await OwnerAsync(conn, tx, actor, session, tenantId, token)) return (AccountStateResult.Forbidden, Guid.Empty);
        await using (var count = conn.CreateCommand())
        {
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM panel_accounts WHERE parent_account_id=@o AND enabled=1";
            count.Parameters.AddWithValue("@o", actor.ToString("D"));
            if (Convert.ToInt32(await count.ExecuteScalarAsync(token)) >= SubUserPolicy.MaxPerOwner) return (AccountStateResult.Conflict, Guid.Empty);
        }
        var id = Guid.NewGuid();
        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc,parent_account_id,access_level) VALUES(@id,@u,@h,'Customer',1,UTC_TIMESTAMP(6),@o,@l)";
            insert.Parameters.AddWithValue("@id", id.ToString("D"));
            insert.Parameters.AddWithValue("@u", username);
            insert.Parameters.AddWithValue("@h", hash);
            insert.Parameters.AddWithValue("@o", actor.ToString("D"));
            insert.Parameters.AddWithValue("@l", level);
            try { await insert.ExecuteNonQueryAsync(token); }
            catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        }
        await using (var member = conn.CreateCommand())
        {
            member.Transaction = tx;
            member.CommandText = "INSERT INTO account_tenants(account_id,tenant_id) VALUES(@id,@t)";
            member.Parameters.AddWithValue("@id", id.ToString("D"));
            member.Parameters.AddWithValue("@t", tenantId);
            await member.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn, tx, actor, id, "subuser.create", token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    // Change level, enable/disable, or reset the password; any combination. Disabling or resetting the password revokes live sessions.
    public async Task<AccountStateResult> UpdateAsync(Guid actor, Guid session, string tenantId, Guid target, string? level, bool? enabled, string? newPassword, CancellationToken token = default)
    {
        if (level is not null && !SubUserPolicy.ValidLevel(level)) throw new ArgumentException("Invalid level.");
        if (newPassword is not null && newPassword.Length is < 12 or > 1024) throw new ArgumentException("Invalid password.");
        var hash = newPassword is null ? null : new PasswordCredentials().Hash(newPassword);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await OwnerAsync(conn, tx, actor, session, tenantId, token)) return AccountStateResult.Forbidden;
        if (!await OwnsAsync(conn, tx, actor, tenantId, target, token)) return AccountStateResult.NotFound;
        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE panel_accounts SET access_level=COALESCE(@l,access_level),enabled=COALESCE(@e,enabled),password_hash=COALESCE(@h,password_hash) WHERE account_id=@id AND parent_account_id=@o";
            update.Parameters.AddWithValue("@l", (object?)level ?? DBNull.Value);
            update.Parameters.AddWithValue("@e", enabled is null ? DBNull.Value : enabled.Value ? 1 : 0);
            update.Parameters.AddWithValue("@h", (object?)hash ?? DBNull.Value);
            update.Parameters.AddWithValue("@id", target.ToString("D"));
            update.Parameters.AddWithValue("@o", actor.ToString("D"));
            await update.ExecuteNonQueryAsync(token);
        }
        if (enabled == false || hash is not null) await RevokeSessionsAsync(conn, tx, target, token);
        await AuditAsync(conn, tx, actor, target, "subuser.update", token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    // Removal keeps the account row (audit history refers to it) but disables it, drops tenant access and ends its sessions.
    public async Task<AccountStateResult> RemoveAsync(Guid actor, Guid session, string tenantId, Guid target, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await OwnerAsync(conn, tx, actor, session, tenantId, token)) return AccountStateResult.Forbidden;
        if (!await OwnsAsync(conn, tx, actor, tenantId, target, token)) return AccountStateResult.NotFound;
        await using (var disable = conn.CreateCommand())
        {
            disable.Transaction = tx;
            disable.CommandText = "UPDATE panel_accounts SET enabled=0 WHERE account_id=@id AND parent_account_id=@o";
            disable.Parameters.AddWithValue("@id", target.ToString("D"));
            disable.Parameters.AddWithValue("@o", actor.ToString("D"));
            await disable.ExecuteNonQueryAsync(token);
        }
        await using (var drop = conn.CreateCommand())
        {
            drop.Transaction = tx;
            drop.CommandText = "DELETE FROM account_tenants WHERE account_id=@id";
            drop.Parameters.AddWithValue("@id", target.ToString("D"));
            await drop.ExecuteNonQueryAsync(token);
        }
        await RevokeSessionsAsync(conn, tx, target, token);
        await AuditAsync(conn, tx, actor, target, "subuser.remove", token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    private static async Task<bool> OwnerAsync(MySqlConnection conn, MySqlTransaction tx, Guid actor, Guid session, string tenantId, CancellationToken token)
    {
        if (!MariaDbAutomaticSslStore.ValidId(tenantId)) throw new ArgumentException("Invalid tenant.");
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"SELECT 1 FROM panel_accounts a
JOIN panel_sessions s ON s.account_id=a.account_id AND s.session_id=@s AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6)
JOIN account_tenants m ON m.account_id=a.account_id AND m.tenant_id=@t
WHERE a.account_id=@a AND a.enabled=1 AND a.role_name='Customer' AND a.parent_account_id IS NULL FOR UPDATE";
        cmd.Parameters.AddWithValue("@a", actor.ToString("D"));
        cmd.Parameters.AddWithValue("@s", session.ToString("D"));
        cmd.Parameters.AddWithValue("@t", tenantId);
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    private static async Task<bool> OwnsAsync(MySqlConnection conn, MySqlTransaction tx, Guid owner, string tenantId, Guid target, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM panel_accounts a JOIN account_tenants m ON m.account_id=a.account_id AND m.tenant_id=@t WHERE a.account_id=@id AND a.parent_account_id=@o FOR UPDATE";
        cmd.Parameters.AddWithValue("@t", tenantId);
        cmd.Parameters.AddWithValue("@id", target.ToString("D"));
        cmd.Parameters.AddWithValue("@o", owner.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) is not null;
    }

    private static async Task RevokeSessionsAsync(MySqlConnection conn, MySqlTransaction tx, Guid account, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@a AND revoked_utc IS NULL";
        cmd.Parameters.AddWithValue("@a", account.ToString("D"));
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, Guid actor, Guid target, string action, CancellationToken token)
    {
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@e,UTC_TIMESTAMP(6),@a,@act,@t,'success',@c)";
        audit.Parameters.AddWithValue("@e", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@a", actor.ToString("D"));
        audit.Parameters.AddWithValue("@act", action);
        audit.Parameters.AddWithValue("@t", target.ToString("D"));
        audit.Parameters.AddWithValue("@c", target.ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
    }
}
