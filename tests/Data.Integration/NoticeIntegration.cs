using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Customer announcement audience: only enabled customer owners with a valid contact e-mail, one mail per address, selection or all, cap. Fake data only.</summary>
internal static class NoticeIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); }
    private static async Task Exec(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync();
    }

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        string G() => Guid.NewGuid().ToString("D");
        string a = G(), b = G(), c = G(), d = G(), e = G(), f = G(), sub = G(), res = G();
        await Exec(conn, "DELETE FROM account_contact_profiles WHERE account_id IN(SELECT account_id FROM panel_accounts WHERE role_name='Customer')");
        await Exec(conn, "UPDATE panel_accounts SET enabled=0 WHERE role_name='Customer'");
        await Exec(conn, @"INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES
 (@a,'nt-a','x','Customer',1,UTC_TIMESTAMP(6)),(@b,'nt-b','x','Customer',1,UTC_TIMESTAMP(6)),(@c,'nt-c','x','Customer',1,UTC_TIMESTAMP(6)),(@d,'nt-d','x','Customer',0,UTC_TIMESTAMP(6)),
 (@e,'nt-e','x','Customer',1,UTC_TIMESTAMP(6)),(@res,'nt-res','x','Reseller',1,UTC_TIMESTAMP(6));
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc,parent_account_id,access_level) VALUES (@sub,'nt-sub','x','Customer',1,UTC_TIMESTAMP(6),@a,'readonly');
INSERT INTO account_contact_profiles(account_id,contact_name,email,updated_utc) VALUES
 (@a,'A','a@example.test',UTC_TIMESTAMP(6)),(@b,'B','b@example.test',UTC_TIMESTAMP(6)),(@d,'D','d@example.test',UTC_TIMESTAMP(6)),(@e,'E','A@Example.test',UTC_TIMESTAMP(6)),
 (@sub,'S','sub@example.test',UTC_TIMESTAMP(6)),(@res,'R','r@example.test',UTC_TIMESTAMP(6));",
            ("@a", a), ("@b", b), ("@c", c), ("@d", d), ("@e", e), ("@sub", sub), ("@res", res));
        var store = new MariaDbNoticeStore(connectionString);
        var all = await store.AudienceAsync(true, null);
        Check(all.Recipients.Select(r => r.Username).SequenceEqual(["nt-a", "nt-b"]), "all: enabled customer owners with an e-mail; duplicate address, disabled, sub-user and reseller left out");
        Check(all.WithoutEmail == 1 && !all.TooMany, "customer without e-mail counted, not mailed");
        var picked = await store.AudienceAsync(false, [Guid.Parse(b), Guid.Parse(c), Guid.Parse(res), Guid.Parse(sub)]);
        Check(picked.Recipients.Count == 1 && picked.Recipients[0].Username == "nt-b" && picked.WithoutEmail == 1, "selection: only the chosen eligible customers");
        Check((await store.AudienceAsync(false, [])).Recipients.Count == 0 && (await store.AudienceAsync(false, null)).Recipients.Count == 0, "empty selection sends to nobody");
        Console.WriteLine("PASS customer notice audience: eligibility, de-duplication, selection and counts");
    }
}
