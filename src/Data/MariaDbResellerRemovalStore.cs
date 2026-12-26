using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ResellerRemovalTenant(string TenantId, string DisplayName, string Mode, int SubscriptionCount);
public sealed record ResellerRemovalPreview(string Username, bool Enabled, IReadOnlyList<ResellerRemovalTenant> Tenants, int SubscriptionCount, int WebsiteCount, int AccountsDeleted, int AccountsUnlinked);
public sealed record ResellerRemovalStatus(Guid RemovalId, string State, string? ErrorCode, DateTime CreatedUtc, DateTime? FinishedUtc, int SubscriptionsTotal, int SubscriptionsDone, int SubscriptionsWaitingData, int SubscriptionsFailed, bool CanCancel, int DataPending);
public sealed record ResellerRemovalRequestResult(string Outcome, Guid? RemovalId = null, int Subscriptions = 0, int Tenants = 0, int SkippedTenants = 0, int Accounts = 0);

/// <summary>
/// Admin-only reseller removal (docs/reseller-removal.md). Requesting disables the reseller and the customers' logins, revokes
/// their sessions and records one item per subscription. <see cref="AdvanceAsync"/> hands each subscription to the existing paced
/// subscription removal (no backup, slow, audited); once all are handed over and finished (or only waiting for data deletion,
/// which stays OFF unless its own switches are on) the accounts and assignments are deleted in one transaction.
/// Tenants shared with another reseller or an administrator are never removed: only this reseller's link is dropped.
/// </summary>
public sealed class MariaDbResellerRemovalStore(string connectionString, MariaDbSubscriptionRemovalStore subscriptions, bool enabled = false, bool customerEnabled = false)
{
    public bool Enabled => enabled;
    /// <summary>Customer removal (docs/customer-removal.md) has its own switch but shares the tables and the worker.</summary>
    public bool CustomerEnabled => customerEnabled;
    public bool AnyEnabled => enabled || customerEnabled;
    public const int MaxAttempts = 20;
    private const int BatchSize = 20;

    // ---- preview ----------------------------------------------------------------------------------------------

    public Task<ResellerRemovalPreview?> PreviewAsync(Guid actorId, Guid sessionId, Guid resellerId, CancellationToken token = default) => PreviewCoreAsync(actorId, sessionId, resellerId, false, token);
    public Task<ResellerRemovalPreview?> PreviewCustomerAsync(Guid actorId, Guid sessionId, Guid customerId, CancellationToken token = default) => PreviewCoreAsync(actorId, sessionId, customerId, true, token);

    private async Task<ResellerRemovalPreview?> PreviewCoreAsync(Guid actorId, Guid sessionId, Guid resellerId, bool customer, CancellationToken token)
    {
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await IsActiveAdminAsync(conn, tx, actorId, sessionId, token)) return null;
        var row = await RowAsync(conn, tx, "SELECT username,enabled FROM panel_accounts WHERE account_id=@a AND " + RoleFilter(customer), token, ("@a", resellerId.ToString("D")));
        if (row is null) { await tx.CommitAsync(token); return new ResellerRemovalPreview("", false, [], 0, 0, 0, 0); }
        var plan = await PlanAsync(conn, tx, resellerId, false, customer, token);
        await tx.CommitAsync(token);
        return new ResellerRemovalPreview((string)row[0]!, Convert.ToBoolean(row[1]), plan.Tenants, plan.Subscriptions.Count, plan.WebsiteCount, plan.AccountsDeleted.Count, plan.AccountsUnlinked.Count);
    }

    // ---- request ----------------------------------------------------------------------------------------------

    public Task<ResellerRemovalRequestResult?> RequestAsync(Guid actorId, Guid sessionId, Guid resellerId, string confirmUsername, TimeSpan grace, CancellationToken token = default) => RequestCoreAsync(actorId, sessionId, resellerId, confirmUsername, grace, false, token);
    public Task<ResellerRemovalRequestResult?> RequestCustomerAsync(Guid actorId, Guid sessionId, Guid customerId, string confirmUsername, TimeSpan grace, CancellationToken token = default) => RequestCoreAsync(actorId, sessionId, customerId, confirmUsername, grace, true, token);

    private async Task<ResellerRemovalRequestResult?> RequestCoreAsync(Guid actorId, Guid sessionId, Guid resellerId, string confirmUsername, TimeSpan grace, bool customer, CancellationToken token)
    {
        if (resellerId == Guid.Empty || grace < TimeSpan.Zero || grace > TimeSpan.FromDays(7)) throw new ArgumentException("Invalid removal.");
        if (!(customer ? customerEnabled : enabled)) return new("disabled");
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await IsActiveAdminAsync(conn, tx, actorId, sessionId, token)) return null;
        var row = await RowAsync(conn, tx, "SELECT username,enabled FROM panel_accounts WHERE account_id=@a AND " + RoleFilter(customer) + " FOR UPDATE", token, ("@a", resellerId.ToString("D")));
        if (row is null) return new("notFound");
        var username = (string)row[0]!;
        if (!string.Equals(username, confirmUsername, StringComparison.Ordinal)) return new("confirmMismatch");
        if (await RowAsync(conn, tx, "SELECT removal_id FROM reseller_removals WHERE reseller_id=@a AND is_active=1", token, ("@a", resellerId.ToString("D"))) is not null) return new("alreadyRemoving");
        var plan = await PlanAsync(conn, tx, resellerId, true, customer, token);
        // Blocking rule: no running provisioning job or website operation on anything that will be removed.
        foreach (var sub in plan.Subscriptions)
        {
            var busy = await RowAsync(conn, tx, @"SELECT (SELECT COUNT(*) FROM provisioning_jobs WHERE subscription_id=@s AND state IN('queued','leased'))
+(SELECT COUNT(*) FROM website_operations o JOIN hosting_websites w ON w.site_id=o.site_id WHERE w.subscription_id=@s AND o.state IN('queued','leased','needsAttention'))", token, ("@s", sub.SubscriptionId));
            if (Convert.ToInt64(busy![0]) != 0) return new("conflict");
        }
        var removal = Guid.NewGuid(); var correlation = removal;
        await ExecAsync(conn, tx, @"INSERT INTO reseller_removals(removal_id,reseller_id,reseller_username,reseller_was_enabled,requested_by,state,not_before_utc,created_utc,updated_utc)
VALUES(@r,@a,@u,@e,@by,'queued',DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @grace MICROSECOND),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))", token,
            ("@r", removal.ToString("D")), ("@a", resellerId.ToString("D")), ("@u", username), ("@e", Convert.ToBoolean(row[1])), ("@by", actorId.ToString("D")), ("@grace", (long)grace.TotalMilliseconds * 1000));
        var no = 0;
        async Task Item(string kind, string refId, string? tenant, string state, bool? wasEnabled) =>
            await ExecAsync(conn, tx, "INSERT INTO reseller_removal_items(removal_id,item_no,kind,ref_id,tenant_id,state,was_enabled,not_before_utc) VALUES(@r,@n,@k,@ref,@t,@s,@w,UTC_TIMESTAMP(6))", token,
                ("@r", removal.ToString("D")), ("@n", ++no), ("@k", kind), ("@ref", refId), ("@t", (object?)tenant ?? DBNull.Value), ("@s", state), ("@w", wasEnabled is null ? DBNull.Value : (object)wasEnabled.Value));
        if (customer) await Item("customerRoot", resellerId.ToString("D"), null, "skipped", null);
        foreach (var t in plan.Tenants) await Item(t.Mode == "remove" ? "tenant" : "skipTenant", t.TenantId, t.TenantId, t.Mode == "remove" ? "pending" : "skipped", null);
        foreach (var s in plan.Subscriptions) await Item("subscription", s.SubscriptionId, s.TenantId, "pending", null);
        foreach (var a in plan.AccountsUnlinked) await Item("accountUnlink", a, null, "pending", null);
        foreach (var a in plan.AccountsDeleted)
        {
            var enabledNow = Convert.ToBoolean((await RowAsync(conn, tx, "SELECT enabled FROM panel_accounts WHERE account_id=@a FOR UPDATE", token, ("@a", a)))![0]);
            await Item("account", a, null, "pending", enabledNow);
        }
        // Access goes immediately: the reseller and the customers that will be deleted cannot sign in and every session is revoked.
        foreach (var account in plan.AccountsDeleted.Append(resellerId.ToString("D")))
        {
            await ExecAsync(conn, tx, "UPDATE panel_accounts SET enabled=0 WHERE account_id=@a", token, ("@a", account));
            await ExecAsync(conn, tx, "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@a AND revoked_utc IS NULL", token, ("@a", account));
            await MariaDbTrustedDeviceStore.RevokeAllAsync(conn, tx, Guid.Parse(account), token);
        }
        await AuditAsync(conn, tx, actorId.ToString("D"), customer ? "customer.removal.requested" : "reseller.removal.requested", resellerId.ToString("D"), correlation, token);
        await tx.CommitAsync(token);
        return new("requested", removal, plan.Subscriptions.Count, plan.Tenants.Count(t => t.Mode == "remove"), plan.Tenants.Count(t => t.Mode != "remove"), plan.AccountsDeleted.Count);
    }

    // ---- status and cancel --------------------------------------------------------------------------------------

    public async Task<(bool Authorized, ResellerRemovalStatus? Status)> StatusAsync(Guid actorId, Guid sessionId, Guid resellerId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await IsActiveAdminAsync(conn, tx, actorId, sessionId, token)) return (false, null);
        var status = await ReadStatusAsync(conn, tx, resellerId.ToString("D"), token);
        await tx.CommitAsync(token);
        return (true, status);
    }

    private static async Task<ResellerRemovalStatus?> ReadStatusAsync(MySqlConnection conn, MySqlTransaction tx, string reseller, CancellationToken token)
    {
        var r = await RowAsync(conn, tx, @"SELECT removal_id,state,error_code,created_utc,finished_utc,data_pending FROM reseller_removals WHERE reseller_id=@a ORDER BY created_utc DESC LIMIT 1", token, ("@a", reseller));
        if (r is null) return null;
        var id = (string)r[0]!;
        var c = await RowAsync(conn, tx, @"SELECT COUNT(*),COALESCE(SUM(state='done'),0),COALESCE(SUM(state='waitingData'),0),COALESCE(SUM(state='failed'),0),COALESCE(SUM(state<>'pending' OR subscription_removal_id IS NOT NULL),0)
FROM reseller_removal_items WHERE removal_id=@r AND kind='subscription'", token, ("@r", id));
        var state = (string)r[1]!;
        var started = Convert.ToInt64(c![4]) > 0;
        return new(Guid.Parse(id), state, r[2] as string, DateTime.SpecifyKind((DateTime)r[3]!, DateTimeKind.Utc), r[4] is DateTime f ? DateTime.SpecifyKind(f, DateTimeKind.Utc) : null,
            checked((int)Convert.ToInt64(c[0])), checked((int)Convert.ToInt64(c[1])), checked((int)Convert.ToInt64(c[2])), checked((int)Convert.ToInt64(c[3])),
            state is "queued" or "running" && !started, checked((int)Convert.ToInt64(r[5])));
    }

    /// <summary>Cancel is possible only until the first subscription has been handed to the removal queue.</summary>
    public async Task<string?> CancelAsync(Guid actorId, Guid sessionId, Guid resellerId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await IsActiveAdminAsync(conn, tx, actorId, sessionId, token)) return null;
        var r = await RowAsync(conn, tx, "SELECT removal_id,state,reseller_was_enabled FROM reseller_removals WHERE reseller_id=@a AND is_active=1 FOR UPDATE", token, ("@a", resellerId.ToString("D")));
        if (r is null) return "notFound";
        var id = (string)r[0]!;
        var started = await RowAsync(conn, tx, "SELECT COUNT(*) FROM reseller_removal_items WHERE removal_id=@r AND kind='subscription' AND (state<>'pending' OR subscription_removal_id IS NOT NULL)", token, ("@r", id));
        if ((string)r[1]! is not ("queued" or "running") || Convert.ToInt64(started![0]) != 0) return "conflict";
        await ExecAsync(conn, tx, "UPDATE panel_accounts SET enabled=@e WHERE account_id=@a", token, ("@e", Convert.ToBoolean(r[2])), ("@a", resellerId.ToString("D")));
        await ExecAsync(conn, tx, "UPDATE panel_accounts a JOIN reseller_removal_items i ON i.ref_id=a.account_id AND i.kind='account' SET a.enabled=COALESCE(i.was_enabled,1) WHERE i.removal_id=@r", token, ("@r", id));
        await ExecAsync(conn, tx, "UPDATE reseller_removals SET state='cancelled',is_active=NULL,finished_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE removal_id=@r", token, ("@r", id));
        await AuditAsync(conn, tx, actorId.ToString("D"), await IsCustomerRemovalAsync(conn, tx, id, token) ? "customer.removal.cancelled" : "reseller.removal.cancelled", resellerId.ToString("D"), Guid.Parse(id), token);
        await tx.CommitAsync(token);
        return "cancelled";
    }

    /// <summary>True while an account is being removed; enabling it again is refused by the account store.</summary>
    internal static async Task<bool> IsUnderRemovalAsync(MySqlConnection conn, MySqlTransaction tx, string accountId, CancellationToken token)
    {
        var r = await RowAsync(conn, tx, @"SELECT 1 FROM reseller_removals WHERE reseller_id=@a AND is_active=1
UNION SELECT 1 FROM reseller_removal_items i JOIN reseller_removals r ON r.removal_id=i.removal_id AND r.is_active=1 WHERE i.kind='account' AND i.ref_id=@a LIMIT 1", token, ("@a", accountId));
        return r is not null;
    }

    // ---- worker -----------------------------------------------------------------------------------------------

    /// <summary>Advances one reseller removal by one step. Returns what happened, or null when nothing was due.</summary>
    public async Task<string?> AdvanceAsync(TimeSpan retryDelay, TimeSpan grace, CancellationToken token = default)
    {
        if (!AnyEnabled) return null;
        string id, reseller, by;
        await using var conn = MariaDbConnections.Create(connectionString); await conn.OpenAsync(token);
        await using (var tx = await conn.BeginTransactionAsync(token))
        {
            var r = await RowAsync(conn, tx, @"SELECT removal_id,reseller_id,requested_by FROM reseller_removals WHERE state IN('queued','running') AND not_before_utc<=UTC_TIMESTAMP(6)
ORDER BY created_utc LIMIT 1 FOR UPDATE SKIP LOCKED", token);
            if (r is null) return null;
            id = (string)r[0]!; reseller = (string)r[1]!; by = (string)r[2]!;
            await ExecAsync(conn, tx, "UPDATE reseller_removals SET state='running',updated_utc=UTC_TIMESTAMP(6) WHERE removal_id=@r", token, ("@r", id));
            await tx.CommitAsync(token);
        }
        // 1. Hand pending subscriptions to the paced subscription removal. Marking the item first makes cancelling impossible from here on.
        List<(int No, string Sub, int Attempts)> due = [];
        await using (var tx = await conn.BeginTransactionAsync(token))
        {
            if (await RowAsync(conn, tx, "SELECT 1 FROM reseller_removals WHERE removal_id=@r AND state='running' FOR UPDATE", token, ("@r", id)) is null) { await tx.RollbackAsync(token); return "cancelled"; }
            await using var q = conn.CreateCommand(); q.Transaction = tx;
            q.CommandText = "SELECT item_no,ref_id,attempts FROM reseller_removal_items WHERE removal_id=@r AND kind='subscription' AND (state='pending' OR (state='queued' AND subscription_removal_id IS NULL)) AND not_before_utc<=UTC_TIMESTAMP(6) ORDER BY item_no LIMIT " + BatchSize;
            q.Parameters.AddWithValue("@r", id);
            await using (var rows = await q.ExecuteReaderAsync(token)) while (await rows.ReadAsync(token)) due.Add((rows.GetInt32(0), rows.GetString(1), rows.GetInt32(2)));
            foreach (var d in due) await ExecAsync(conn, tx, "UPDATE reseller_removal_items SET state='queued' WHERE removal_id=@r AND item_no=@n", token, ("@r", id), ("@n", d.No));
            await tx.CommitAsync(token);
        }
        var worked = due.Count;
        foreach (var d in due)
        {
            var result = await subscriptions.RequestForResellerRemovalAsync(Guid.Parse(by), Guid.Parse(d.Sub), grace, Guid.Parse(id), token);
            await using var tx = await conn.BeginTransactionAsync(token);
            switch (result?.Outcome)
            {
                case "requested":
                    await ExecAsync(conn, tx, "UPDATE reseller_removal_items SET state='queued',subscription_removal_id=@s,error_code=NULL WHERE removal_id=@r AND item_no=@n", token, ("@s", result.RemovalId!.Value.ToString("D")), ("@r", id), ("@n", d.No));
                    break;
                case "alreadyRemoving":
                    var existing = await RowAsync(conn, tx, "SELECT removal_id FROM subscription_removals WHERE subscription_id=@s AND is_active=1", token, ("@s", d.Sub));
                    if (existing is null) goto default;
                    await ExecAsync(conn, tx, "UPDATE reseller_removal_items SET state='queued',subscription_removal_id=@s WHERE removal_id=@r AND item_no=@n", token, ("@s", (string)existing[0]!), ("@r", id), ("@n", d.No));
                    break;
                case "notFound": // already removed or deleted: nothing left to do for this item
                    await ExecAsync(conn, tx, "UPDATE reseller_removal_items SET state='done',error_code=NULL WHERE removal_id=@r AND item_no=@n", token, ("@r", id), ("@n", d.No));
                    break;
                default: // conflict (jobs/operations active) or not yet possible: try again later, give up after MaxAttempts
                    var attempts = d.Attempts + 1;
                    await ExecAsync(conn, tx, "UPDATE reseller_removal_items SET state=@s,attempts=@a,error_code=@e,not_before_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL @d MICROSECOND) WHERE removal_id=@r AND item_no=@n", token,
                        ("@s", attempts >= MaxAttempts ? "failed" : "pending"), ("@a", attempts), ("@e", result?.Outcome ?? "request_failed"), ("@d", (long)(retryDelay.TotalMilliseconds * 1000 * attempts)), ("@r", id), ("@n", d.No));
                    break;
            }
            await tx.CommitAsync(token);
        }
        // 2. Follow the subscription removals.
        await using (var tx = await conn.BeginTransactionAsync(token))
        {
            worked += await ExecAsync(conn, tx, @"UPDATE reseller_removal_items i JOIN subscription_removals s ON s.removal_id=i.subscription_removal_id
SET i.state=CASE s.state WHEN 'completed' THEN 'done' WHEN 'waitingData' THEN 'waitingData' WHEN 'needsAttention' THEN 'failed' ELSE 'queued' END,
 i.error_code=CASE WHEN s.state='needsAttention' THEN 'subscription_removal_failed' ELSE NULL END
WHERE i.removal_id=@r AND i.kind='subscription' AND i.state IN('queued','waitingData') AND i.state<>CASE s.state WHEN 'completed' THEN 'done' WHEN 'waitingData' THEN 'waitingData' WHEN 'needsAttention' THEN 'failed' ELSE 'queued' END", token, ("@r", id));
            var c = await RowAsync(conn, tx, "SELECT COALESCE(SUM(state IN('pending','queued')),0),COALESCE(SUM(state='failed'),0),COALESCE(SUM(state='waitingData'),0) FROM reseller_removal_items WHERE removal_id=@r AND kind='subscription'", token, ("@r", id));
            var open = Convert.ToInt64(c![0]); var failed = Convert.ToInt64(c[1]); var waiting = Convert.ToInt64(c[2]);
            if (open > 0 || failed > 0)
            {
                if (failed > 0 && open == 0)
                {
                    await ExecAsync(conn, tx, "UPDATE reseller_removals SET state='needsAttention',error_code='step_failed',updated_utc=UTC_TIMESTAMP(6) WHERE removal_id=@r", token, ("@r", id));
                    await AuditAsync(conn, tx, "system", await IsCustomerRemovalAsync(conn, tx, id, token) ? "customer.removal.needs_attention" : "reseller.removal.needs_attention", reseller, Guid.Parse(id), token);
                    await tx.CommitAsync(token); return "needsAttention";
                }
                await tx.CommitAsync(token); return worked > 0 ? "progress" : null;
            }
            // 3. Everything handed over: delete the accounts and assignments in one transaction.
            await FinalizeAsync(conn, tx, id, reseller, waiting, token);
            await tx.CommitAsync(token);
            return "completed";
        }
    }

    private static async Task FinalizeAsync(MySqlConnection conn, MySqlTransaction tx, string removal, string reseller, long waiting, CancellationToken token)
    {
        var accounts = await ColumnAsync(conn, tx, "SELECT ref_id FROM reseller_removal_items WHERE removal_id=@r AND kind='account' ORDER BY item_no", token, ("@r", removal));
        var unlink = await ColumnAsync(conn, tx, "SELECT ref_id FROM reseller_removal_items WHERE removal_id=@r AND kind='accountUnlink' ORDER BY item_no", token, ("@r", removal));
        var tenants = await ColumnAsync(conn, tx, "SELECT ref_id FROM reseller_removal_items WHERE removal_id=@r AND kind='tenant' ORDER BY item_no", token, ("@r", removal));
        var customerRemoval = await IsCustomerRemovalAsync(conn, tx, removal, token);
        foreach (var t in tenants)
        {
            await ExecAsync(conn, tx, "UPDATE partner_api_clients SET enabled=0 WHERE tenant_id=@t", token, ("@t", t));
            // A removed customer's tenant leaves no owner links behind (reseller, administrator), so it no longer shows in anyone's list.
            if (customerRemoval) await ExecAsync(conn, tx, "DELETE FROM account_tenants WHERE tenant_id=@t", token, ("@t", t));
            foreach (var a in unlink) await ExecAsync(conn, tx, "DELETE FROM account_tenants WHERE account_id=@a AND tenant_id=@t", token, ("@a", a), ("@t", t));
        }
        foreach (var a in accounts.Append(reseller)) await DeleteAccountAsync(conn, tx, a, token);
        await ExecAsync(conn, tx, "UPDATE reseller_removal_items SET state='done' WHERE removal_id=@r AND state='pending'", token, ("@r", removal));
        await ExecAsync(conn, tx, "UPDATE reseller_removals SET state='completed',is_active=NULL,data_pending=@w,finished_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6),error_code=NULL WHERE removal_id=@r", token, ("@w", waiting), ("@r", removal));
        await AuditAsync(conn, tx, "system", customerRemoval ? "customer.removal.completed" : "reseller.removal.completed", reseller, Guid.Parse(removal), token);
    }

    private static async Task DeleteAccountAsync(MySqlConnection conn, MySqlTransaction tx, string account, CancellationToken token)
    {
        // Sessions, MFA, recovery codes, login limits and trusted devices cascade; the rest is removed explicitly.
        foreach (var sql in new[] { "DELETE FROM reseller_plan_links WHERE account_id=@a", "DELETE FROM reseller_plan_assignments WHERE account_id=@a",
                                    "DELETE FROM account_contact_profiles WHERE account_id=@a", "DELETE FROM account_tenants WHERE account_id=@a", "DELETE FROM panel_accounts WHERE account_id=@a" })
            await ExecAsync(conn, tx, sql, token, ("@a", account));
    }

    // ---- planning ---------------------------------------------------------------------------------------------

    private sealed record PlannedSubscription(string SubscriptionId, string TenantId);
    private sealed record Plan(List<ResellerRemovalTenant> Tenants, List<PlannedSubscription> Subscriptions, int WebsiteCount, List<string> AccountsDeleted, List<string> AccountsUnlinked);

    private static async Task<bool> IsCustomerRemovalAsync(MySqlConnection conn, MySqlTransaction tx, string removal, CancellationToken token)
        => await RowAsync(conn, tx, "SELECT 1 FROM reseller_removal_items WHERE removal_id=@r AND kind='customerRoot' LIMIT 1", token, ("@r", removal)) is not null;

    private static string RoleFilter(bool customer) => customer ? "role_name='Customer' AND parent_account_id IS NULL" : "role_name='Reseller'";

    private static async Task<Plan> PlanAsync(MySqlConnection conn, MySqlTransaction tx, Guid reseller, bool lockRows, bool customer, CancellationToken token)
    {
        var lockSql = lockRows ? " FOR UPDATE" : "";
        var rows = new List<(string Id, string Name)>();
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT t.tenant_id,t.display_name FROM account_tenants m JOIN panel_tenants t ON t.tenant_id=m.tenant_id WHERE m.account_id=@a ORDER BY t.tenant_id" + lockSql;
            q.Parameters.AddWithValue("@a", reseller.ToString("D"));
            await using var r = await q.ExecuteReaderAsync(token); while (await r.ReadAsync(token)) rows.Add((r.GetString(0), r.GetString(1)));
        }
        var tenants = new List<ResellerRemovalTenant>(); var subs = new List<PlannedSubscription>(); var websites = 0;
        var removable = new HashSet<string>();
        foreach (var (id, name) in rows)
        {
            // Shared with another reseller or an administrator: never removed, only this reseller's link goes.
            // Customer removal: a tenant that another customer owner also belongs to is kept; the reseller or administrator that owns the customer does not count.
            var sharedSql = customer
                ? "SELECT 1 FROM account_tenants m JOIN panel_accounts a ON a.account_id=m.account_id WHERE m.tenant_id=@t AND m.account_id<>@a AND a.role_name='Customer' AND (a.parent_account_id IS NULL OR a.parent_account_id<>@a) LIMIT 1"
                : "SELECT 1 FROM account_tenants m JOIN panel_accounts a ON a.account_id=m.account_id WHERE m.tenant_id=@t AND m.account_id<>@a AND a.role_name IN('Reseller','Admin') LIMIT 1";
            var shared = await RowAsync(conn, tx, sharedSql, token, ("@t", id), ("@a", reseller.ToString("D")));
            var tenantSubs = await ColumnAsync(conn, tx, "SELECT subscription_id FROM hosting_subscriptions WHERE tenant_id=@t AND removed_utc IS NULL ORDER BY subscription_id" + lockSql, token, ("@t", id));
            tenants.Add(new(id, name, shared is null ? "remove" : "keep", tenantSubs.Count));
            if (shared is not null) continue;
            removable.Add(id);
            subs.AddRange(tenantSubs.Select(s => new PlannedSubscription(s, id)));
            websites += checked((int)Convert.ToInt64((await RowAsync(conn, tx, "SELECT COUNT(*) FROM hosting_websites WHERE tenant_id=@t AND deprovisioned_utc IS NULL", token, ("@t", id)))![0]));
        }
        var deleted = new List<string>(); var unlinked = new List<string>();
        if (customer)
        {
            // The owner is the removal target; its sub-users go with it.
            deleted.AddRange(await ColumnAsync(conn, tx, "SELECT account_id FROM panel_accounts WHERE parent_account_id=@a ORDER BY account_id", token, ("@a", reseller.ToString("D"))));
            return new(tenants, subs, websites, deleted, unlinked);
        }
        var customers = new HashSet<string>();
        foreach (var t in removable)
            foreach (var c in await ColumnAsync(conn, tx, "SELECT a.account_id FROM account_tenants m JOIN panel_accounts a ON a.account_id=m.account_id WHERE m.tenant_id=@t AND a.role_name='Customer'", token, ("@t", t))) customers.Add(c);
        foreach (var c in customers.Order(StringComparer.Ordinal))
        {
            var memberships = await ColumnAsync(conn, tx, "SELECT tenant_id FROM account_tenants WHERE account_id=@a", token, ("@a", c));
            (memberships.All(removable.Contains) ? deleted : unlinked).Add(c);
        }
        return new(tenants, subs, websites, deleted, unlinked);
    }

    // ---- helpers ----------------------------------------------------------------------------------------------

    private static async Task<bool> IsActiveAdminAsync(MySqlConnection conn, MySqlTransaction tx, Guid account, Guid session, CancellationToken token)
        => await RowAsync(conn, tx, @"SELECT a.account_id FROM panel_accounts a JOIN panel_sessions s ON s.account_id=a.account_id
WHERE a.account_id=@a AND a.role_name='Admin' AND a.enabled=1 AND s.session_id=@s AND s.revoked_utc IS NULL AND s.expires_utc>UTC_TIMESTAMP(6) FOR UPDATE", token, ("@a", account.ToString("D")), ("@s", session.ToString("D"))) is not null;

    private static async Task<object?[]?> RowAsync(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await using var r = await c.ExecuteReaderAsync(token);
        if (!await r.ReadAsync(token)) return null;
        var row = new object?[r.FieldCount]; for (var i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
        return row;
    }

    private static async Task<List<string>> ColumnAsync(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        var list = new List<string>(); await using var r = await c.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) list.Add(r.GetString(0));
        return list;
    }

    private static async Task<int> ExecAsync(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        return await c.ExecuteNonQueryAsync(token);
    }

    private static Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, string actor, string action, string target, Guid correlation, CancellationToken token)
        => ExecAsync(conn, tx, "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@action,@t,'success',@c)", token,
            ("@e", Guid.NewGuid().ToString("D")), ("@a", actor), ("@action", action), ("@t", target), ("@c", correlation.ToString("D")));
}
