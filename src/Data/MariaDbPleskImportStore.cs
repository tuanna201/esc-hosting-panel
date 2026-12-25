using System.Security.Cryptography;
using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record PleskImportRunSummary(Guid RunId, string SourceHost, string Status, int CreatedCount, int SkippedCount, DateTime StartedUtc, DateTime? RolledBackUtc);
public sealed record PleskRollbackItem(string Kind, string PanelRef, string Outcome);

// Metadata-only Plesk import. Every write happens in one transaction and is recorded in plesk_import_items, so
// re-runs are idempotent and a rollback removes only what a run created. Imported accounts are created disabled
// with a random password nobody knows: the owner must go through the password reset flow.
public sealed class MariaDbPleskImportStore(string connectionString)
{
    public async Task<PleskExisting?> LoadExistingAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        var existing = await ReadExistingAsync(conn, tx, token);
        await tx.CommitAsync(token);
        return existing;
    }

    private static async Task<PleskExisting> ReadExistingAsync(MySqlConnection conn, MySqlTransaction tx, CancellationToken token)
    {
        async Task<HashSet<string>> Column(string sql)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx; cmd.CommandText = sql;
            await using var rows = await cmd.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) set.Add(rows.GetString(0));
            return set;
        }
        return new(await Column("SELECT username FROM panel_accounts"),
            await Column("SELECT tenant_id FROM panel_tenants"),
            await Column("SELECT plan_code FROM hosting_service_plans"),
            await Column("SELECT external_service_id FROM hosting_subscriptions WHERE external_source='plesk' AND external_service_id IS NOT NULL"),
            await Column("SELECT CONCAT(i.kind,'|',i.plesk_ref) FROM plesk_import_items i JOIN plesk_import_runs r ON r.run_id=i.run_id WHERE r.rolled_back_utc IS NULL AND i.outcome='created'"));
    }

    /// <summary>Applies the create items of a plan. Returns null when the actor is not an administrator.</summary>
    public async Task<(Guid RunId, int Created, int Failed)?> ApplyAsync(Guid actorId, Guid sessionId, string sourceHost, PleskImportPlan plan, CancellationToken token = default)
    {
        var runId = Guid.NewGuid();
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        // Re-read inside the transaction so a concurrent run or manual change cannot be overwritten.
        var current = await ReadExistingAsync(conn, tx, token);
        await Exec(conn, tx, "INSERT INTO plesk_import_runs(run_id,actor_id,source_host,status,started_utc) VALUES(@r,@a,@h,'running',UTC_TIMESTAMP(6))",
            token, ("@r", runId.ToString("D")), ("@a", actorId.ToString("D")), ("@h", sourceHost));

        var accounts = new Dictionary<string, string>(); // pleskRef -> account id
        var plans = new Dictionary<string, string>();    // pleskRef -> plan id
        var tenants = new Dictionary<string, string>();  // customer pleskRef -> tenant id
        int created = 0, failed = 0;

        // Accounts and plans first, then subscriptions and assignments that reference them.
        foreach (var item in plan.Items.Where(i => i.Action == PleskImportPlanner.Create && i.Kind is PleskKinds.Reseller or PleskKinds.Customer))
        {
            var accountId = Guid.NewGuid().ToString("D");
            var hash = new PasswordCredentials().Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(36)));
            var role = item.Kind == PleskKinds.Reseller ? "Reseller" : "Customer";
            if (current.Usernames.Contains(item.Username!) || (item.TenantId is not null && current.TenantIds.Contains(item.TenantId))) { failed++; continue; }
            await Exec(conn, tx, "INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@i,@u,@h,@r,0,UTC_TIMESTAMP(6))",
                token, ("@i", accountId), ("@u", item.Username!), ("@h", hash), ("@r", role));
            accounts[item.PleskRef] = accountId;
            await Ledger(conn, tx, runId, item, accountId, token);
            if (item.TenantId is not null)
            {
                await Exec(conn, tx, "INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,@n,UTC_TIMESTAMP(6))", token, ("@t", item.TenantId), ("@n", item.ContactName ?? item.Username!));
                await Exec(conn, tx, "INSERT INTO account_tenants(account_id,tenant_id) VALUES(@a,@t)", token, ("@a", accountId), ("@t", item.TenantId));
                tenants[item.PleskRef] = item.TenantId;
            }
            if (item.Email is not null)
            {
                try
                {
                    var p = ContactProfile.Normalize(new(item.ContactName ?? item.Username!, item.Email, item.Company, item.Phone, null, null, null, null, null,
                        "Nhập từ Plesk (run " + runId.ToString("D") + ")", null));
                    await Exec(conn, tx, "INSERT INTO account_contact_profiles(account_id,contact_name,email,company,phone,extra_info,updated_utc) VALUES(@a,@n,@e,@c,@p,@x,UTC_TIMESTAMP(6))",
                        token, ("@a", accountId), ("@n", p.ContactName), ("@e", p.Email), ("@c", (object?)p.Company ?? DBNull.Value), ("@p", (object?)p.Phone ?? DBNull.Value), ("@x", (object?)p.ExtraInfo ?? DBNull.Value));
                }
                catch (ArgumentException) { /* contact is optional; the report already warned */ }
            }
            created++;
        }
        foreach (var item in plan.Items.Where(i => i.Action == PleskImportPlanner.Create && i.Kind == PleskKinds.Plan))
        {
            var id = Guid.NewGuid().ToString("D");
            // Placeholder limits; the plan is created DISABLED so it cannot be used for new subscriptions until an administrator sets real limits.
            await Exec(conn, tx, @"INSERT INTO hosting_service_plans(plan_id,plan_code,display_name,enabled,max_websites,max_domains_per_site,max_databases_per_site,max_backup_sets_per_site,max_scheduled_tasks_per_site,max_transfer_accounts_per_site,disk_quota_mb,bandwidth_quota_mb_month,database_quota_mb,backup_retention_days,cpu_limit_percent,private_memory_mb,allow_php,allow_aspnet,allow_ssl,created_utc,updated_utc)
VALUES(@i,@c,@n,0,1,10,5,5,5,5,1024,10240,256,7,10,256,1,1,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))", token,
                ("@i", id), ("@c", item.PlanCode!), ("@n", Truncate("Plesk: " + item.Name, 128)));
            plans[item.PleskRef] = id;
            await Ledger(conn, tx, runId, item, id, token);
            created++;
        }
        foreach (var item in plan.Items.Where(i => i.Action == PleskImportPlanner.Create && i.Kind == PleskKinds.Subscription))
        {
            var tenantId = await ResolveTenantAsync(conn, tx, tenants, item.ParentRef, token);
            string? planId = null;
            if (item.PlanRef is not null && !plans.TryGetValue(item.PlanRef, out planId)) planId = await LedgerPanelRef(conn, tx, PleskKinds.Plan, item.PlanRef, token);
            if (tenantId is null || planId is null) { failed++; continue; }
            var subId = Guid.NewGuid().ToString("D");
            await Exec(conn, tx, @"INSERT INTO hosting_subscriptions(subscription_id,tenant_id,plan_id,display_name,status,external_source,external_service_id,starts_utc,created_utc,updated_utc)
VALUES(@i,@t,@p,@n,@s,'plesk',@x,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))", token,
                ("@i", subId), ("@t", tenantId), ("@p", planId), ("@n", Truncate(item.Name, 128)), ("@s", item.SubscriptionStatus ?? "active"), ("@x", item.ServiceId!));
            await Ledger(conn, tx, runId, item, subId, token);
            created++;
        }
        foreach (var item in plan.Items.Where(i => i.Action == PleskImportPlanner.Create && i.Kind == PleskKinds.Assignment))
        {
            string? resellerId = null;
            if (item.ParentRef is not null && !accounts.TryGetValue(item.ParentRef, out resellerId)) resellerId = await LedgerPanelRef(conn, tx, PleskKinds.Reseller, item.ParentRef, token);
            if (item.TenantId is null || resellerId is null) { failed++; continue; }
            await Exec(conn, tx, "INSERT INTO account_tenants(account_id,tenant_id) VALUES(@a,@t)", token, ("@a", resellerId), ("@t", item.TenantId));
            await Ledger(conn, tx, runId, item, resellerId + "|" + item.TenantId, token);
            created++;
        }

        var skipped = plan.Items.Count(i => i.Action != PleskImportPlanner.Create) + failed;
        await Exec(conn, tx, "UPDATE plesk_import_runs SET status='completed',created_count=@c,skipped_count=@s WHERE run_id=@r", token,
            ("@c", created), ("@s", skipped), ("@r", runId.ToString("D")));
        await Audit(conn, tx, actorId, "plesk.import.run", runId, token);
        await tx.CommitAsync(token);
        return (runId, created, failed);
    }

    public async Task<IReadOnlyList<PleskImportRunSummary>?> ListRunsAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT run_id,source_host,status,created_count,skipped_count,started_utc,rolled_back_utc FROM plesk_import_runs ORDER BY started_utc DESC LIMIT 50";
        var list = new List<PleskImportRunSummary>();
        await using (var r = await cmd.ExecuteReaderAsync(token))
            while (await r.ReadAsync(token))
                list.Add(new(Guid.Parse(r.GetString(0)), r.GetString(1), r.GetString(2), (int)r.GetUInt32(3), (int)r.GetUInt32(4),
                    DateTime.SpecifyKind(r.GetDateTime(5), DateTimeKind.Utc), r.IsDBNull(6) ? null : DateTime.SpecifyKind(r.GetDateTime(6), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return list;
    }

    /// <summary>Deletes only objects recorded for this run, newest kinds first. Anything that gained dependants since the import (websites,
    /// other members, sessions) is kept and reported, never force-deleted.</summary>
    public async Task<(AccountStateResult Result, IReadOnlyList<PleskRollbackItem> Items)> RollbackAsync(Guid actorId, Guid sessionId, Guid runId, CancellationToken token = default)
    {
        var report = new List<PleskRollbackItem>();
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return (AccountStateResult.Forbidden, report);
        string? status;
        await using (var s = conn.CreateCommand())
        {
            s.Transaction = tx; s.CommandText = "SELECT status FROM plesk_import_runs WHERE run_id=@r AND rolled_back_utc IS NULL FOR UPDATE";
            s.Parameters.AddWithValue("@r", runId.ToString("D"));
            status = await s.ExecuteScalarAsync(token) as string;
        }
        if (status is null) return (AccountStateResult.NotFound, report);
        var items = new List<(string Kind, string Ref)>();
        await using (var c = conn.CreateCommand())
        {
            c.Transaction = tx; c.CommandText = "SELECT kind,panel_ref FROM plesk_import_items WHERE run_id=@r AND outcome='created'";
            c.Parameters.AddWithValue("@r", runId.ToString("D"));
            await using var r = await c.ExecuteReaderAsync(token);
            while (await r.ReadAsync(token)) items.Add((r.GetString(0), r.GetString(1)));
        }
        async Task Try(string kind, string panelRef, params string[] sqls)
        {
            await Exec(conn, tx, "SAVEPOINT plesk_item", token);
            try
            {
                foreach (var sql in sqls) await Exec(conn, tx, sql, token, ("@x", panelRef), ("@a", panelRef.Split('|')[0]), ("@t", panelRef.Contains('|') ? panelRef.Split('|')[1] : ""));
                report.Add(new(kind, panelRef, "removed"));
            }
            catch (MySqlException ex) when (ex.Number is 1451 or 1217)
            {
                await Exec(conn, tx, "ROLLBACK TO SAVEPOINT plesk_item", token);
                report.Add(new(kind, panelRef, "kept"));
            }
        }
        async Task<bool> InUse(string accountId)
        {
            // A customer is kept when anything beyond the import itself now depends on its tenant.
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"SELECT (SELECT COUNT(*) FROM account_tenants m JOIN account_tenants own ON own.tenant_id=m.tenant_id AND own.account_id=@a WHERE m.account_id<>@a)
 + (SELECT COUNT(*) FROM hosting_websites w JOIN account_tenants own ON own.tenant_id=w.tenant_id AND own.account_id=@a)
 + (SELECT COUNT(*) FROM hosting_subscriptions s JOIN account_tenants own ON own.tenant_id=s.tenant_id AND own.account_id=@a)";
            cmd.Parameters.AddWithValue("@a", accountId);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) > 0;
        }
        foreach (var i in items.Where(i => i.Kind == PleskKinds.Subscription))
            await Try(i.Kind, i.Ref, "DELETE FROM hosting_subscriptions WHERE subscription_id=@x AND external_source='plesk'");
        foreach (var i in items.Where(i => i.Kind == PleskKinds.Assignment))
            await Try(i.Kind, i.Ref, "DELETE FROM account_tenants WHERE account_id=@a AND tenant_id=@t");
        foreach (var i in items.Where(i => i.Kind is PleskKinds.Reseller or PleskKinds.Customer))
        {
            if (i.Kind == PleskKinds.Customer && await InUse(i.Ref)) { report.Add(new(i.Kind, i.Ref, "kept")); continue; }
            await Try(i.Kind, i.Ref,
                "DELETE FROM account_tenants WHERE account_id=@x",
                "DELETE FROM account_contact_profiles WHERE account_id=@x",
                // The tenant of a customer is removed with it; a tenant that still has websites or subscriptions fails the FK and is kept.
                "DELETE t FROM panel_tenants t WHERE t.tenant_id=(SELECT CONCAT('plesk-',username) FROM panel_accounts WHERE account_id=@x AND role_name='Customer')",
                "DELETE FROM panel_accounts WHERE account_id=@x");
        }
        foreach (var i in items.Where(i => i.Kind == PleskKinds.Plan))
            await Try(i.Kind, i.Ref, "DELETE FROM hosting_service_plans WHERE plan_id=@x");
        await Exec(conn, tx, "UPDATE plesk_import_runs SET status='rolled-back',rolled_back_utc=UTC_TIMESTAMP(6) WHERE run_id=@r", token, ("@r", runId.ToString("D")));
        await Audit(conn, tx, actorId, "plesk.import.rollback", runId, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, report);
    }

    private static async Task<string?> ResolveTenantAsync(MySqlConnection conn, MySqlTransaction tx, Dictionary<string, string> tenants, string? customerRef, CancellationToken token)
    {
        if (customerRef is null) return null;
        if (tenants.TryGetValue(customerRef, out var known)) return known;
        var account = await LedgerPanelRef(conn, tx, PleskKinds.Customer, customerRef, token);
        var user = account is null ? null : await UsernameOf(conn, tx, account, token);
        return user is null ? null : "plesk-" + user;
    }

    private static string Truncate(string v, int max) => v.Length > max ? v[..max] : v;

    private static async Task<string?> LedgerPanelRef(MySqlConnection conn, MySqlTransaction tx, string kind, string? pleskRef, CancellationToken token)
    {
        if (pleskRef is null) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT i.panel_ref FROM plesk_import_items i JOIN plesk_import_runs r ON r.run_id=i.run_id WHERE i.kind=@k AND i.plesk_ref=@p AND r.rolled_back_utc IS NULL AND i.outcome='created' LIMIT 1";
        cmd.Parameters.AddWithValue("@k", kind); cmd.Parameters.AddWithValue("@p", pleskRef);
        return await cmd.ExecuteScalarAsync(token) as string;
    }
    private static async Task<string?> UsernameOf(MySqlConnection conn, MySqlTransaction tx, string accountId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx; cmd.CommandText = "SELECT username FROM panel_accounts WHERE account_id=@a";
        cmd.Parameters.AddWithValue("@a", accountId);
        return await cmd.ExecuteScalarAsync(token) as string;
    }
    private static Task Ledger(MySqlConnection conn, MySqlTransaction tx, Guid runId, PleskImportItem item, string panelRef, CancellationToken token) =>
        Exec(conn, tx, "INSERT INTO plesk_import_items(run_id,kind,plesk_ref,panel_ref,outcome,created_utc) VALUES(@r,@k,@p,@x,'created',UTC_TIMESTAMP(6))", token,
            ("@r", runId.ToString("D")), ("@k", item.Kind), ("@p", item.PleskRef), ("@x", panelRef));
    private static Task Audit(MySqlConnection conn, MySqlTransaction tx, Guid actor, string action, Guid run, CancellationToken token) =>
        Exec(conn, tx, "INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@n,@t,'success',@c)", token,
            ("@e", Guid.NewGuid().ToString("D")), ("@a", actor.ToString("D")), ("@n", action), ("@t", run.ToString("D")), ("@c", Guid.NewGuid().ToString("D")));

    private static async Task Exec(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string Name, object Value)[] args)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static async Task<bool> AuthorizeAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid sessionId, CancellationToken token)
    {
        if (actorId == Guid.Empty || sessionId == Guid.Empty) return false;
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT account_id FROM panel_accounts WHERE account_id=@actor AND enabled=1 AND role_name='Admin' FOR UPDATE";
        account.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        if (await account.ExecuteScalarAsync(token) is null) return false;
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@actor AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        return await session.ExecuteScalarAsync(token) is not null;
    }
}
