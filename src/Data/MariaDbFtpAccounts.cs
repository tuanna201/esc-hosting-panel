using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record FtpBulkResult(Guid AccessId, string Outcome);

/// <summary>
/// Several FTPS accounts per website (Plesk "FTP Access"). Every method authorizes the caller against the tenant and
/// the website in the same transaction, never accepts or returns a password (the Agent generates it and the panel
/// reveals it once), and queues a single "syncTransfer" operation so the Agent applies the whole desired state.
/// </summary>
public sealed partial class MariaDbSiteServicesStore
{
    public const string FtpEnable = "enable", FtpDisable = "disable", FtpRemove = "remove", FtpResetPassword = "resetPassword";

    public async Task<(AccountStateResult Result, Guid AccessId)> CreateFtpAccountAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId,
        string? loginName, string? homeDir, string? permission, bool enabled, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || !FtpAccountPolicy.ValidLogin(loginName) || !FtpAccountPolicy.ValidPermission(permission) ||
            !FtpAccountPolicy.TryNormalizeHome(homeDir, out var home))
            throw new ArgumentException("Invalid FTP account.");

        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, Guid.Empty);
        var quota = await MariaDbHostingQuota.LockSiteQuotaAsync(conn, tx, tenantId, siteId, token);

        // The FTPS port belongs to the website: every account of it shares the one already reserved.
        int? port = null; var count = 0L;
        await using (var existing = conn.CreateCommand())
        {
            existing.Transaction = tx;
            existing.CommandText = "SELECT listen_port FROM website_transfer_access WHERE site_id=@site AND protocol='ftp' FOR UPDATE";
            existing.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var reader = await existing.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) { count++; if (!reader.IsDBNull(0)) port ??= reader.GetInt32(0); }
        }
        if (count >= FtpAccountPolicy.MaxAccountsPerSite) return (AccountStateResult.Conflict, Guid.Empty);
        if (quota is not null && !await MariaDbHostingQuota.CanAddTransferAccountAsync(conn, tx, siteId, quota, token)) return (AccountStateResult.Conflict, Guid.Empty);
        if (!await MariaDbResellerLimits.AllowsAsync(conn, tx, tenantId, ResellerResource.TransferAccounts, accountId, token)) return (AccountStateResult.Conflict, Guid.Empty);
        if (port is null)
        {
            var used = new HashSet<int>();
            await using (var ports = conn.CreateCommand())
            {
                ports.Transaction = tx;
                ports.CommandText = @"SELECT a.listen_port FROM website_transfer_access a JOIN hosting_websites w ON w.site_id=a.site_id
WHERE w.server_id=@server AND a.protocol='ftp' AND a.listen_port IS NOT NULL FOR UPDATE";
                ports.Parameters.AddWithValue("@server", auth.ServerId);
                await using var rows = await ports.ExecuteReaderAsync(token);
                while (await rows.ReadAsync(token)) used.Add(rows.GetInt32(0));
            }
            var free = Enumerable.Range(20000, 10000).FirstOrDefault(p => !used.Contains(p));
            if (free == 0) return (AccountStateResult.Conflict, Guid.Empty);
            port = free;
        }

        var id = Guid.NewGuid();
        await using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = @"INSERT INTO website_transfer_access
(access_id,site_id,protocol,login_name,ssh_public_key,listen_port,enabled,home_dir,permission,password_pending,created_utc,updated_utc)
VALUES (@id,@site,'ftp',@login,NULL,@port,@enabled,@home,@permission,@enabled,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
        insert.Parameters.AddWithValue("@id", id.ToString("D"));
        insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
        insert.Parameters.AddWithValue("@login", loginName!);
        insert.Parameters.AddWithValue("@port", port);
        insert.Parameters.AddWithValue("@enabled", enabled);
        insert.Parameters.AddWithValue("@home", home);
        insert.Parameters.AddWithValue("@permission", permission!);
        try { await insert.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        if (!await QueueTransferSyncAsync(conn, tx, accountId, siteId, token)) return (AccountStateResult.Conflict, Guid.Empty);
        await AuditAsync(conn, tx, accountId, "ftp.account.create", siteId.ToString("D"), id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    /// <summary>Changes the home directory and/or permission of one FTPS account; the login is immutable.</summary>
    public async Task<AccountStateResult> UpdateFtpAccountAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid accessId,
        string? homeDir, string? permission, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || accessId == Guid.Empty || !FtpAccountPolicy.ValidPermission(permission) ||
            !FtpAccountPolicy.TryNormalizeHome(homeDir, out var home))
            throw new ArgumentException("Invalid FTP account.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE website_transfer_access SET home_dir=@home,permission=@permission,updated_utc=UTC_TIMESTAMP(6) WHERE access_id=@id AND site_id=@site AND protocol='ftp' AND removal_requested_utc IS NULL";
        update.Parameters.AddWithValue("@home", home);
        update.Parameters.AddWithValue("@permission", permission!);
        update.Parameters.AddWithValue("@id", accessId.ToString("D"));
        update.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) == 0)
        {
            // MariaDB reports 0 changed rows when the values are identical: tell "nothing to change" from "not found".
            await using var exists = conn.CreateCommand();
            exists.Transaction = tx;
            exists.CommandText = "SELECT 1 FROM website_transfer_access WHERE access_id=@id AND site_id=@site AND protocol='ftp' AND removal_requested_utc IS NULL";
            exists.Parameters.AddWithValue("@id", accessId.ToString("D"));
            exists.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (await exists.ExecuteScalarAsync(token) is null) return AccountStateResult.NotFound;
        }
        if (!await QueueTransferSyncAsync(conn, tx, accountId, siteId, token)) return AccountStateResult.Conflict;
        await AuditAsync(conn, tx, accountId, "ftp.account.update", siteId.ToString("D"), accessId, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    /// <summary>
    /// Bulk action over the FTPS accounts of one website, all-or-nothing per call (one transaction, one Agent sync):
    /// enable, disable, remove or request a new generated password. Accounts of other websites are never touched.
    /// </summary>
    public async Task<(AccountStateResult Result, IReadOnlyList<FtpBulkResult> Items)> ApplyFtpBulkAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId,
        string? action, IReadOnlyList<Guid>? accessIds, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || action is not (FtpEnable or FtpDisable or FtpRemove or FtpResetPassword) ||
            accessIds is not { Count: >= 1 and <= 100 } || accessIds.Any(i => i == Guid.Empty) || accessIds.Distinct().Count() != accessIds.Count)
            throw new ArgumentException("Invalid FTP bulk request.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, []);

        var results = new List<FtpBulkResult>();
        var changed = false;
        foreach (var id in accessIds)
        {
            bool enabled, issued, removing;
            await using (var select = conn.CreateCommand())
            {
                select.Transaction = tx;
                select.CommandText = "SELECT enabled,password_issued_utc IS NOT NULL,removal_requested_utc IS NOT NULL FROM website_transfer_access WHERE access_id=@id AND site_id=@site AND protocol='ftp' FOR UPDATE";
                select.Parameters.AddWithValue("@id", id.ToString("D"));
                select.Parameters.AddWithValue("@site", siteId.ToString("D"));
                await using var reader = await select.ExecuteReaderAsync(token);
                if (!await reader.ReadAsync(token)) { results.Add(new(id, "notFound")); continue; }
                enabled = reader.GetBoolean(0); issued = reader.GetBoolean(1); removing = reader.GetBoolean(2);
            }
            if (removing) { results.Add(new(id, "removing")); continue; }

            string sql;
            switch (action)
            {
                case FtpEnable:
                    if (enabled) { results.Add(new(id, "unchanged")); continue; }
                    // A new password is only issued the first time; later the account keeps the one it has.
                    sql = "UPDATE website_transfer_access SET enabled=1,password_pending=IF(password_issued_utc IS NULL,1,password_pending),updated_utc=UTC_TIMESTAMP(6) WHERE access_id=@id";
                    break;
                case FtpDisable:
                    if (!enabled) { results.Add(new(id, "unchanged")); continue; }
                    sql = "UPDATE website_transfer_access SET enabled=0,updated_utc=UTC_TIMESTAMP(6) WHERE access_id=@id";
                    break;
                case FtpResetPassword:
                    if (!enabled) { results.Add(new(id, "disabled")); continue; }
                    sql = "UPDATE website_transfer_access SET password_pending=1,updated_utc=UTC_TIMESTAMP(6) WHERE access_id=@id";
                    break;
                default:
                    sql = "UPDATE website_transfer_access SET enabled=0,password_pending=0,removal_requested_utc=UTC_TIMESTAMP(6),removal_operation_id=NULL,updated_utc=UTC_TIMESTAMP(6) WHERE access_id=@id";
                    break;
            }
            await using (var update = conn.CreateCommand())
            {
                update.Transaction = tx;
                update.CommandText = sql;
                update.Parameters.AddWithValue("@id", id.ToString("D"));
                await update.ExecuteNonQueryAsync(token);
            }
            if (action is FtpRemove or FtpDisable or FtpResetPassword)
            {
                // A pending one-time password of a removed, suspended or replaced account must not stay revealable.
                await using var secret = conn.CreateCommand();
                secret.Transaction = tx;
                secret.CommandText = "DELETE FROM transfer_one_time_secrets WHERE access_id=@id";
                secret.Parameters.AddWithValue("@id", id.ToString("D"));
                await secret.ExecuteNonQueryAsync(token);
            }
            changed = true;
            results.Add(new(id, "queued"));
            await AuditAsync(conn, tx, accountId, "ftp.account." + (action == FtpResetPassword ? "password.reset" : action), siteId.ToString("D"), id, token);
        }
        if (changed && !await QueueTransferSyncAsync(conn, tx, accountId, siteId, token)) return (AccountStateResult.Conflict, []);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, results);
    }

    /// <summary>
    /// A website has one active operation at a time. When a transfer sync is still waiting to be claimed it already
    /// reads the latest database state, so a further change simply rides on it; any other active operation is a conflict.
    /// </summary>
    private static async Task<bool> QueueTransferSyncAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid siteId, CancellationToken token)
    {
        if (await QueueSiteSyncAsync(conn, tx, actorId, siteId, "syncTransfer", token)) return true;
        await using var waiting = conn.CreateCommand();
        waiting.Transaction = tx;
        waiting.CommandText = "SELECT 1 FROM website_operations WHERE site_id=@site AND operation_kind='syncTransfer' AND state='queued' LIMIT 1 FOR UPDATE";
        waiting.Parameters.AddWithValue("@site", siteId.ToString("D"));
        return await waiting.ExecuteScalarAsync(token) is not null;
    }
}
