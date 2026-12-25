using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Plesk import against a disposable MariaDB: apply, idempotent re-plan, tenant creation, rollback keeping used customers. Fake data only.</summary>
internal static class PleskImportIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); }
    private static async Task<string?> Scalar(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        return (await c.ExecuteScalarAsync())?.ToString();
    }
    private static async Task Exec(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync();
    }

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        var admin = Guid.NewGuid(); var session = Guid.NewGuid(); var customer = Guid.NewGuid(); var customerSession = Guid.NewGuid();
        await Exec(conn, @"INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,'pl-admin','x','Admin',1,UTC_TIMESTAMP(6)),(@c,'pl-customer','x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@s,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@cs,@c,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR))",
            ("@a", admin.ToString("D")), ("@c", customer.ToString("D")), ("@s", session.ToString("D")), ("@cs", customerSession.ToString("D")));
        var store = new MariaDbPleskImportStore(connectionString);
        Check(await store.LoadExistingAsync(customer, customerSession) is null, "non-admin refused");

        var snapshot = new PleskSnapshot(
            [new(2, "plr", "Reseller", "r@example.test", null, null, "reseller", "0", 1),
             new(3, "plc", "Cust", "c@example.test", null, null, "customer", "0", 2),
             new(4, "pld", "Cust D", null, null, null, "customer", "0", 2)],
            [new(10, "plc.example.test", 0, 3, "Gold", "0"), new(11, "pld.example.test", 0, 4, "Gold", "0")], ["Gold"]);
        var existing = (await store.LoadExistingAsync(admin, session))!;
        var plan = PleskImportPlanner.Plan(snapshot, existing, "plesk.test");
        var result = (await store.ApplyAsync(admin, session, "plesk.test", plan))!.Value;
        Check(result.Failed == 0 && result.Created == 8, "created reseller, 2 customers, assignments x2, plan, 2 subscriptions");
        Check(await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE username='plc'") == "False" || await Scalar(conn, "SELECT enabled FROM panel_accounts WHERE username='plc'") == "0", "imported accounts are disabled");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM account_tenants WHERE tenant_id='plesk-plc'") == "2", "customer + reseller on the tenant");
        Check(await Scalar(conn, "SELECT enabled FROM hosting_service_plans WHERE plan_code='plesk-gold'") is "False" or "0", "plan created disabled");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM account_contact_profiles p JOIN panel_accounts a ON a.account_id=p.account_id WHERE a.username IN ('plc','plr')") == "2", "contact profiles");

        var again = PleskImportPlanner.Plan(snapshot, (await store.LoadExistingAsync(admin, session))!, "plesk.test");
        Check(!again.Items.Any(i => i.Action == "create"), "re-plan after import creates nothing");
        var second = (await store.ApplyAsync(admin, session, "plesk.test", again))!.Value;
        Check(second.Created == 0, "idempotent second run");

        // A website-free tenant is removed; a customer that gained a dependency is kept.
        await Exec(conn, "INSERT INTO account_tenants(account_id,tenant_id) VALUES(@c,'plesk-pld')", ("@c", customer.ToString("D")));
        var (rolled, items) = await store.RollbackAsync(admin, session, result.RunId);
        Check(rolled == AccountStateResult.Success, "rollback ok");
        Check(items.Any(i => i.Kind == "customer" && i.Outcome == "kept"), "customer with another member is kept");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_accounts WHERE username='plc'") == "0", "unused customer removed");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_tenants WHERE tenant_id='plesk-plc'") == "0", "its tenant removed");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM hosting_subscriptions WHERE external_source='plesk' AND external_service_id='plesk.test-d10'") == "0", "subscription removed");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM panel_accounts WHERE username='pl-customer'") == "1", "foreign accounts untouched");
        Check((await store.RollbackAsync(admin, session, result.RunId)).Result == AccountStateResult.NotFound, "second rollback refused");
        Console.WriteLine("PASS plesk import: apply, idempotence, disabled accounts, rollback keeps used objects");
    }
}
