using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ProtectedDirUserSummary(Guid UserId, string LoginName, DateTime CreatedUtc);
public sealed record ProtectedDirSummary(Guid DirId, string Path, string Realm, DateTime CreatedUtc, IReadOnlyList<ProtectedDirUserSummary> Users);
public sealed record ProtectedDirsView(IReadOnlyList<ProtectedDirSummary> Dirs, string SyncState);

/// <summary>
/// Password-protected directories (panel-managed Basic authentication, option B). Every method authorizes the caller against the
/// tenant and website in the same transaction, never stores or returns a password (only a salted PBKDF2 hash), and queues one
/// "syncDirAuth" operation so the Agent applies the whole desired state of the website.
/// </summary>
public sealed partial class MariaDbSiteServicesStore
{
    public static bool ProtectedDirsEnabled => Environment.GetEnvironmentVariable("ESC_PANEL_PROTECTED_DIRS") == "1";

    public async Task<ProtectedDirsView?> ListProtectedDirsAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result == AccountStateResult.Forbidden ? null : throw new KeyNotFoundException();

        var users = new Dictionary<Guid, List<ProtectedDirUserSummary>>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT u.dir_id,u.user_id,u.login_name,u.created_utc FROM website_protected_dir_users u JOIN website_protected_dirs d ON d.dir_id=u.dir_id WHERE d.site_id=@site ORDER BY u.login_name,u.user_id";
            cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var dir = Guid.Parse(reader.GetString(0));
                if (!users.TryGetValue(dir, out var list)) users[dir] = list = [];
                list.Add(new(Guid.Parse(reader.GetString(1)), reader.GetString(2), DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)));
            }
        }
        var dirs = new List<ProtectedDirSummary>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT dir_id,dir_path,realm,created_utc FROM website_protected_dirs WHERE site_id=@site ORDER BY dir_path";
            cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var id = Guid.Parse(reader.GetString(0));
                dirs.Add(new(id, reader.GetString(1), reader.GetString(2), DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc), users.TryGetValue(id, out var u) ? u : []));
            }
        }
        // The state of the latest synchronisation tells the panel whether IIS already enforces what is shown.
        await using var state = conn.CreateCommand();
        state.Transaction = tx;
        state.CommandText = "SELECT CASE WHEN state='leased' AND lease_until_utc<=UTC_TIMESTAMP(6) THEN 'needsAttention' ELSE state END FROM website_operations WHERE site_id=@site AND operation_kind=@kind ORDER BY created_utc DESC,operation_id DESC LIMIT 1";
        state.Parameters.AddWithValue("@site", siteId.ToString("D"));
        state.Parameters.AddWithValue("@kind", ProtectedDirectoryPolicy.OperationKind);
        var syncState = await state.ExecuteScalarAsync(token) as string ?? "none";
        await tx.CommitAsync(token);
        return new(dirs, syncState);
    }

    public async Task<(AccountStateResult Result, Guid DirId)> CreateProtectedDirAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId,
        string? path, string? realm, CancellationToken token = default)
    {
        realm = string.IsNullOrWhiteSpace(realm) ? ProtectedDirectoryPolicy.DefaultRealm : realm.Trim();
        if (!ValidId(tenantId) || siteId == Guid.Empty || !ProtectedDirectoryPolicy.TryNormalizeDir(path, out var dir) || !ProtectedDirectoryPolicy.ValidRealm(realm))
            throw new ArgumentException("Invalid protected directory.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, Guid.Empty);

        // Visitors send their password with every request, so a protected folder is only offered once the website has working HTTPS.
        await using (var ssl = conn.CreateCommand())
        {
            ssl.Transaction = tx;
            ssl.CommandText = "SELECT EXISTS (SELECT 1 FROM website_ssl_orders WHERE site_id=@site AND state='issued' AND not_after_utc>UTC_TIMESTAMP(6))";
            ssl.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (Convert.ToInt64(await ssl.ExecuteScalarAsync(token)) != 1) return (AccountStateResult.Conflict, Guid.Empty);
        }
        await using (var count = conn.CreateCommand())
        {
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM website_protected_dirs WHERE site_id=@site FOR UPDATE";
            count.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (Convert.ToInt64(await count.ExecuteScalarAsync(token)) >= ProtectedDirectoryPolicy.MaxDirsPerSite) return (AccountStateResult.Conflict, Guid.Empty);
        }
        var id = Guid.NewGuid();
        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO website_protected_dirs (dir_id,site_id,dir_path,realm,created_utc,updated_utc) VALUES (@id,@site,@path,@realm,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id", id.ToString("D"));
            insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
            insert.Parameters.AddWithValue("@path", dir);
            insert.Parameters.AddWithValue("@realm", realm);
            try { await insert.ExecuteNonQueryAsync(token); }
            catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        }
        // A protected directory without users answers 401 to everybody: protection never relaxes just because nobody is listed.
        if (!await QueueProtectedDirSyncAsync(conn, tx, accountId, siteId, token)) return (AccountStateResult.Conflict, Guid.Empty);
        await AuditAsync(conn, tx, accountId, "protecteddir.create", siteId.ToString("D"), id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    public async Task<AccountStateResult> UpdateProtectedDirAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid dirId, string? realm, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || dirId == Guid.Empty || !ProtectedDirectoryPolicy.ValidRealm(realm?.Trim())) throw new ArgumentException("Invalid protected directory.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE website_protected_dirs SET realm=@realm,updated_utc=UTC_TIMESTAMP(6) WHERE dir_id=@dir AND site_id=@site";
        update.Parameters.AddWithValue("@realm", realm!.Trim());
        update.Parameters.AddWithValue("@dir", dirId.ToString("D"));
        update.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) return AccountStateResult.NotFound;
        if (!await QueueProtectedDirSyncAsync(conn, tx, accountId, siteId, token)) return AccountStateResult.Conflict;
        await AuditAsync(conn, tx, accountId, "protecteddir.update", siteId.ToString("D"), dirId, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    public async Task<AccountStateResult> DeleteProtectedDirAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid dirId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || dirId == Guid.Empty) throw new ArgumentException("Invalid protected directory.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        await using var delete = conn.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = "DELETE FROM website_protected_dirs WHERE dir_id=@dir AND site_id=@site";
        delete.Parameters.AddWithValue("@dir", dirId.ToString("D"));
        delete.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await delete.ExecuteNonQueryAsync(token) != 1) return AccountStateResult.NotFound;
        if (!await QueueProtectedDirSyncAsync(conn, tx, accountId, siteId, token)) return AccountStateResult.Conflict;
        await AuditAsync(conn, tx, accountId, "protecteddir.remove", siteId.ToString("D"), dirId, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    /// <summary>Adds a user, or replaces the password of an existing one. The password is hashed here and never stored, logged or returned.</summary>
    public async Task<(AccountStateResult Result, Guid UserId)> SetProtectedDirUserAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid dirId,
        string? loginName, string? password, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || dirId == Guid.Empty || !ProtectedDirectoryPolicy.ValidLogin(loginName) || !ProtectedDirectoryPolicy.ValidPassword(password))
            throw new ArgumentException("Invalid protected directory user.");
        var hash = ProtectedDirectoryHash.Hash(password!);
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, Guid.Empty);
        await using (var owner = conn.CreateCommand())
        {
            owner.Transaction = tx;
            owner.CommandText = "SELECT dir_id FROM website_protected_dirs WHERE dir_id=@dir AND site_id=@site FOR UPDATE";
            owner.Parameters.AddWithValue("@dir", dirId.ToString("D"));
            owner.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (await owner.ExecuteScalarAsync(token) is null) return (AccountStateResult.NotFound, Guid.Empty);
        }
        Guid userId;
        string audit;
        await using (var existing = conn.CreateCommand())
        {
            existing.Transaction = tx;
            existing.CommandText = "SELECT user_id FROM website_protected_dir_users WHERE dir_id=@dir AND login_name=@login FOR UPDATE";
            existing.Parameters.AddWithValue("@dir", dirId.ToString("D"));
            existing.Parameters.AddWithValue("@login", loginName);
            var found = await existing.ExecuteScalarAsync(token) as string;
            userId = found is null ? Guid.NewGuid() : Guid.Parse(found);
            audit = found is null ? "protecteddir.user.add" : "protecteddir.user.password";
        }
        if (audit == "protecteddir.user.add")
        {
            await using var count = conn.CreateCommand();
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM website_protected_dir_users WHERE dir_id=@dir";
            count.Parameters.AddWithValue("@dir", dirId.ToString("D"));
            if (Convert.ToInt64(await count.ExecuteScalarAsync(token)) >= ProtectedDirectoryPolicy.MaxUsersPerDir) return (AccountStateResult.Conflict, Guid.Empty);
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO website_protected_dir_users (user_id,dir_id,login_name,password_hash,created_utc,updated_utc) VALUES (@id,@dir,@login,@hash,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id", userId.ToString("D"));
            insert.Parameters.AddWithValue("@dir", dirId.ToString("D"));
            insert.Parameters.AddWithValue("@login", loginName);
            insert.Parameters.AddWithValue("@hash", hash);
            await insert.ExecuteNonQueryAsync(token);
        }
        else
        {
            await using var update = conn.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE website_protected_dir_users SET password_hash=@hash,updated_utc=UTC_TIMESTAMP(6) WHERE user_id=@id";
            update.Parameters.AddWithValue("@hash", hash);
            update.Parameters.AddWithValue("@id", userId.ToString("D"));
            await update.ExecuteNonQueryAsync(token);
        }
        if (!await QueueProtectedDirSyncAsync(conn, tx, accountId, siteId, token)) return (AccountStateResult.Conflict, Guid.Empty);
        await AuditAsync(conn, tx, accountId, audit, siteId.ToString("D"), userId, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, userId);
    }

    public async Task<AccountStateResult> DeleteProtectedDirUserAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid dirId, Guid userId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || dirId == Guid.Empty || userId == Guid.Empty) throw new ArgumentException("Invalid protected directory user.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        await using var delete = conn.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = "DELETE u FROM website_protected_dir_users u JOIN website_protected_dirs d ON d.dir_id=u.dir_id WHERE u.user_id=@user AND u.dir_id=@dir AND d.site_id=@site";
        delete.Parameters.AddWithValue("@user", userId.ToString("D"));
        delete.Parameters.AddWithValue("@dir", dirId.ToString("D"));
        delete.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await delete.ExecuteNonQueryAsync(token) != 1) return AccountStateResult.NotFound;
        if (!await QueueProtectedDirSyncAsync(conn, tx, accountId, siteId, token)) return AccountStateResult.Conflict;
        await AuditAsync(conn, tx, accountId, "protecteddir.user.remove", siteId.ToString("D"), userId, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    /// <summary>
    /// A website has one active operation at a time. A sync that is still waiting to be claimed already reads the latest
    /// database state, so a further change rides on it; any other active operation is a conflict.
    /// </summary>
    private static async Task<bool> QueueProtectedDirSyncAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid siteId, CancellationToken token)
    {
        if (await QueueSiteSyncAsync(conn, tx, actorId, siteId, ProtectedDirectoryPolicy.OperationKind, token)) return true;
        await using var waiting = conn.CreateCommand();
        waiting.Transaction = tx;
        waiting.CommandText = "SELECT 1 FROM website_operations WHERE site_id=@site AND operation_kind=@kind AND state='queued' LIMIT 1 FOR UPDATE";
        waiting.Parameters.AddWithValue("@site", siteId.ToString("D"));
        waiting.Parameters.AddWithValue("@kind", ProtectedDirectoryPolicy.OperationKind);
        return await waiting.ExecuteScalarAsync(token) is not null;
    }
}
