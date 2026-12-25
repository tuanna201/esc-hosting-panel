using Esc.Panel.Core;
using Esc.Panel.Data;

// Contact profiles for customers and resellers against a disposable MariaDB: admin-only access, validation,
// upsert, audit rows without values, and rejection for non customer/reseller targets.
internal static class ContactProfileSmoke
{
    private static void Check(bool ok, string message) { if (!ok) throw new Exception(message); }

    internal static async Task RunAsync(string db, MariaDbAccountStore accounts, Guid admin, Guid adminSession)
    {
        var sessions = new MariaDbSessionStore(db);
        var store = new MariaDbContactProfileStore(db);
        await using var conn = MariaDbConnections.Create(db);
        await conn.OpenAsync();
        async Task<long> Count(string sql, params (string Key, object Value)[] args)
        {
            await using var cmd = conn.CreateCommand(); cmd.CommandText = sql;
            foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        async Task<(Guid Id, Guid Session)> NewUser(PanelRole role)
        {
            var id = await accounts.CreateAsync("ct-" + Guid.NewGuid().ToString("N")[..20], "disposable-contact-password-12345", role, "contact-tests");
            var session = Guid.NewGuid();
            Check(await sessions.CreateAsync(id, session, DateTime.UtcNow.AddMinutes(10)), "Session fixture failed.");
            return (id, session);
        }
        var (customer, _) = await NewUser(PanelRole.Customer);
        var (reseller, _) = await NewUser(PanelRole.Reseller);
        var (other, otherSession) = await NewUser(PanelRole.Customer);

        var profile = new ContactProfile("  Nguyễn Văn A ", "a@example.vn", "ESC", "+84 24 3999.0000", "1 Phố Huế\r\nHà Nội", "Hà Nội", "HN", "100000", "vn", "ghi chú", "chỉ admin");
        var (empty, none) = await store.GetAsync(admin, adminSession, customer);
        Check(empty == AccountStateResult.Success && none is null, "A new account should have no contact profile.");
        Check(await store.PutAsync(admin, adminSession, customer, profile) == AccountStateResult.Success, "Customer contact save failed.");
        var (_, saved) = await store.GetAsync(admin, adminSession, customer);
        Check(saved is { ContactName: "Nguyễn Văn A", Country: "VN", Address: "1 Phố Huế\nHà Nội", OwnerDescription: "chỉ admin" }, "Contact readback mismatch.");
        Check(await store.PutAsync(admin, adminSession, customer, profile with { Company = null, ContactName = "B" }) == AccountStateResult.Success, "Contact update failed.");
        var (_, updated) = await store.GetAsync(admin, adminSession, customer);
        Check(updated is { ContactName: "B", Company: null }, "Contact upsert did not replace the row.");
        Check(await Count("SELECT COUNT(*) FROM account_contact_profiles WHERE account_id=@a", ("@a", customer.ToString("D"))) == 1, "Upsert created a duplicate.");
        Check(await store.PutAsync(admin, adminSession, reseller, profile) == AccountStateResult.Success, "Reseller contact save failed.");

        // Non-admin sessions and the admin's own account (not a customer or reseller) are refused; no row is written.
        Check(await store.PutAsync(other, otherSession, customer, profile) == AccountStateResult.Forbidden, "Customer session changed a contact profile.");
        Check((await store.GetAsync(other, otherSession, customer)).Result == AccountStateResult.Forbidden, "Customer session read a contact profile.");
        Check(await store.PutAsync(admin, adminSession, admin, profile) == AccountStateResult.NotFound, "Admin account accepted a contact profile.");
        Check(await store.PutAsync(admin, adminSession, Guid.NewGuid(), profile) == AccountStateResult.NotFound, "Unknown account accepted a contact profile.");
        Check(await store.PutAsync(admin, Guid.NewGuid(), customer, profile) == AccountStateResult.Forbidden, "Unknown session accepted.");

        foreach (var bad in new[] { profile with { Email = "not-an-email" }, profile with { ContactName = " " }, profile with { Phone = "call me" },
                     profile with { Country = "VNM" }, profile with { City = "a\u0007b" }, profile with { ExtraInfo = new string('x', 2001) } })
        {
            var rejected = false; try { await store.PutAsync(admin, adminSession, customer, bad); } catch (ArgumentException) { rejected = true; }
            Check(rejected, "Invalid contact profile accepted.");
        }
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE action_name='customer.contact.update' AND target_id=@a AND actor_id=@u AND outcome='success'", ("@a", customer.ToString("D")), ("@u", admin.ToString("D"))) == 2, "Customer contact audit rows missing.");
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE action_name='reseller.contact.update' AND target_id=@a", ("@a", reseller.ToString("D"))) == 1, "Reseller contact audit row missing.");
        Check(await Count("SELECT COUNT(*) FROM audit_events WHERE target_id=@a AND (action_name LIKE '%a@example%' OR target_id LIKE '%example%')", ("@a", customer.ToString("D"))) == 0, "Audit leaked contact values.");
        Console.WriteLine("PASS contact profiles: admin-only, validation, upsert, audit");
    }
}
