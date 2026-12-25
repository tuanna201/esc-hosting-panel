using Esc.Panel.Core;
using Esc.Panel.Data;

// Move customers to another owner and convert customers to resellers, against a disposable MariaDB.
internal static class CustomerOwnershipSmoke
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    internal static async Task RunAsync(string db, MariaDbAccountStore accounts, Guid admin, Guid adminSession)
    {
        var sessions = new MariaDbSessionStore(db);
        var store = new MariaDbTenantAdminStore(db);
        await using var conn = MariaDbConnections.Create(db);
        await conn.OpenAsync();
        async Task Sql(string sql, params (string Key, object Value)[] args)
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
            foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
            await cmd.ExecuteNonQueryAsync();
        }
        async Task<long> Count(string sql, params (string Key, object Value)[] args)
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
            foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task<(Guid Id, Guid Session)> NewUser(PanelRole role)
        {
            var id = await accounts.CreateAsync("own-" + Guid.NewGuid().ToString("N")[..20], "disposable-owner-password-12345", role, "ownership-tests");
            var session = Guid.NewGuid();
            Check(await sessions.CreateAsync(id, session, DateTime.UtcNow.AddMinutes(10)), "Session fixture failed.");
            return (id, session);
        }
        async Task<string> NewTenant()
        {
            var tenant = "own-" + Guid.NewGuid().ToString("N")[..16];
            await Sql("INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@t,'Ownership test',UTC_TIMESTAMP(6))", ("@t", tenant));
            return tenant;
        }
        async Task Assign(Guid account, string tenant) =>
            await Sql("INSERT INTO account_tenants(account_id,tenant_id) VALUES(@a,@t)", ("@a", account.ToString("D")), ("@t", tenant));
        async Task<bool> Member(Guid account, string tenant) =>
            await Count("SELECT COUNT(*) FROM account_tenants WHERE account_id=@a AND tenant_id=@t", ("@a", account.ToString("D")), ("@t", tenant)) == 1;
        async Task<string> Role(Guid account) =>
            (string)(await Count("SELECT COUNT(*) FROM panel_accounts WHERE account_id=@a AND role_name='Customer'", ("@a", account.ToString("D"))) == 1 ? "Customer"
                : await Count("SELECT COUNT(*) FROM panel_accounts WHERE account_id=@a AND role_name='Reseller'", ("@a", account.ToString("D"))) == 1 ? "Reseller" : "Other");
        async Task<bool> Audited(string action, string target) =>
            await Count("SELECT COUNT(*) FROM audit_events WHERE action_name=@a AND target_id=@t", ("@a", action), ("@t", target)) > 0;

        var (r1, r1Session) = await NewUser(PanelRole.Reseller);
        var (r2, r2Session) = await NewUser(PanelRole.Reseller);
        var (c1, c1Session) = await NewUser(PanelRole.Customer);
        var (c2, c2Session) = await NewUser(PanelRole.Customer);
        var (c3, _) = await NewUser(PanelRole.Customer);
        var (c4, _) = await NewUser(PanelRole.Customer);
        var (loner, _) = await NewUser(PanelRole.Customer);
        var t1 = await NewTenant(); var t2 = await NewTenant(); var shared = await NewTenant();
        await Assign(c1, t1); await Assign(c2, t2); await Assign(c3, shared); await Assign(c4, shared);

        // Move to a reseller: ownership is added, the customer keeps its own access, sessions of the new owner end.
        Check(await store.MoveCustomersAsync(admin, adminSession, [c1], r1) == AccountStateResult.Success, "Move to reseller failed.");
        Check(await Member(r1, t1) && await Member(c1, t1), "Move lost a membership or did not assign the reseller.");
        Check(!await sessions.IsActiveAsync(r1, r1Session), "New owner's old session survived.");
        Check(await sessions.IsActiveAsync(c1, c1Session), "Customer session was needlessly revoked.");
        Check(await Audited("customer.owner.reseller", c1.ToString("D")) && await Audited("customer.owner.move", t1), "Move was not audited.");
        // Re-moving to the same owner is idempotent.
        Check(await store.MoveCustomersAsync(admin, adminSession, [c1], r1) == AccountStateResult.Success && await Member(r1, t1), "Repeated move failed.");

        // Move to another reseller removes the previous owner and revokes both.
        r1Session = Guid.NewGuid(); Check(await sessions.CreateAsync(r1, r1Session, DateTime.UtcNow.AddMinutes(10)), "Session fixture failed.");
        Check(await store.MoveCustomersAsync(admin, adminSession, [c1], r2) == AccountStateResult.Success, "Move to second reseller failed.");
        Check(!await Member(r1, t1) && await Member(r2, t1) && await Member(c1, t1), "Ownership did not switch.");
        Check(!await sessions.IsActiveAsync(r1, r1Session) && !await sessions.IsActiveAsync(r2, r2Session), "Old owner sessions survived the move.");

        // Move to the administrator.
        Check(await store.MoveCustomersAsync(admin, adminSession, [c1], null) == AccountStateResult.Success, "Move to administrator failed.");
        Check(await Count("SELECT COUNT(*) FROM account_tenants m JOIN panel_accounts a ON a.account_id=m.account_id WHERE m.tenant_id=@t AND a.role_name='Reseller'", ("@t", t1)) == 0 && await Member(c1, t1), "Administrator ownership left a reseller.");
        Check(await Audited("customer.owner.admin", c1.ToString("D")), "Move to administrator was not audited.");

        // Rejections: nothing changes.
        r1Session = Guid.NewGuid(); Check(await sessions.CreateAsync(r1, r1Session, DateTime.UtcNow.AddMinutes(10)), "Session fixture failed.");
        Check(await store.MoveCustomersAsync(admin, adminSession, [c1], c2) == AccountStateResult.Conflict, "A customer was accepted as owner.");
        Check(await store.MoveCustomersAsync(admin, adminSession, [c1], Guid.NewGuid()) == AccountStateResult.NotFound, "Unknown owner accepted.");
        await Sql("UPDATE panel_accounts SET enabled=0 WHERE account_id=@a", ("@a", r2.ToString("D")));
        Check(await store.MoveCustomersAsync(admin, adminSession, [c1], r2) == AccountStateResult.Conflict, "Disabled reseller accepted as owner.");
        Check(await store.MoveCustomersAsync(admin, adminSession, [r2], r1) == AccountStateResult.Conflict, "A reseller was moved as a customer.");
        Check(await store.MoveCustomersAsync(admin, adminSession, [loner], r1) == AccountStateResult.Conflict, "A customer without a tenant was moved.");
        Check(await store.MoveCustomersAsync(admin, adminSession, [Guid.NewGuid()], r1) == AccountStateResult.NotFound, "Unknown customer accepted.");
        var (other, otherSession) = await NewUser(PanelRole.Reseller);
        Check(await store.MoveCustomersAsync(other, otherSession, [c1], r1) == AccountStateResult.Forbidden, "A non-admin moved customers.");
        try { await store.MoveCustomersAsync(admin, adminSession, [c1, c1], r1); throw new Exception("Duplicate customers accepted."); } catch (ArgumentException) { }
        try { await store.MoveCustomersAsync(admin, adminSession, [], r1); throw new Exception("Empty selection accepted."); } catch (ArgumentException) { }
        Check(!await Member(r1, t1) && await sessions.IsActiveAsync(r1, r1Session), "A rejected move changed state.");

        // Rollback: the second customer shares a tenant with a customer outside the selection, so the whole batch
        // is refused after the first customer was already changed inside the transaction.
        Check(await store.MoveCustomersAsync(admin, adminSession, [c2, c3], r1) == AccountStateResult.Conflict, "Shared tenant was moved.");
        Check(!await Member(r1, t2) && !await Member(r1, shared), "Batch was not rolled back.");
        Check(await sessions.IsActiveAsync(r1, r1Session) && await Count("SELECT COUNT(*) FROM audit_events WHERE action_name='customer.owner.move' AND target_id IN (@a,@b)", ("@a", t2), ("@b", shared)) == 0, "Rolled-back batch left sessions revoked or audit rows.");
        // Both customers of the shared tenant together are allowed.
        Check(await store.MoveCustomersAsync(admin, adminSession, [c3, c4], r1) == AccountStateResult.Success && await Member(r1, shared), "Moving both customers of a shared tenant failed.");

        // Convert to reseller: same transaction rules; the account keeps its tenant and loses its old reseller owner.
        await Assign(r1, t2);
        Check(await store.ConvertCustomersToResellersAsync(admin, adminSession, [c3]) == AccountStateResult.Conflict && await Role(c3) == "Customer", "Shared tenant customer was converted.");
        Check(await store.ConvertCustomersToResellersAsync(admin, adminSession, [r2]) == AccountStateResult.Conflict, "A reseller was converted.");
        Check(await store.ConvertCustomersToResellersAsync(admin, adminSession, [c2, c3]) == AccountStateResult.Conflict && await Role(c2) == "Customer" && await Member(r1, t2), "Conversion batch was not rolled back.");
        Check(await sessions.IsActiveAsync(c2, c2Session), "Rolled-back conversion revoked a session.");
        Check(await store.ConvertCustomersToResellersAsync(other, otherSession, [c2]) == AccountStateResult.Forbidden, "A non-admin converted a customer.");
        Check(await store.ConvertCustomersToResellersAsync(admin, adminSession, [c2]) == AccountStateResult.Success, "Conversion failed.");
        Check(await Role(c2) == "Reseller" && await Member(c2, t2) && !await Member(r1, t2), "Conversion changed the wrong state.");
        Check(!await sessions.IsActiveAsync(c2, c2Session), "Converted account kept its old session.");
        Check(await Audited("account.role.reseller", c2.ToString("D")), "Conversion was not audited.");
        Check(await store.ConvertCustomersToResellersAsync(admin, adminSession, [c3, c4]) == AccountStateResult.Success && await Role(c3) == "Reseller" && await Role(c4) == "Reseller", "Converting both customers of a shared tenant failed.");
        Console.WriteLine("PASS customer ownership move and customer-to-reseller conversion");
    }
}
