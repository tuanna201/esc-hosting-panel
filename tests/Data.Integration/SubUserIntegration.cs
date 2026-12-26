using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Customer sub-users against a disposable MariaDB.</summary>
internal static class SubUserIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL sub-users " + name); }
    private static async Task Exec(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync();
    }
    private static async Task<string?> Scalar(MySqlConnection conn, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        return (await c.ExecuteScalarAsync())?.ToString();
    }
    private static string D(Guid g) => g.ToString("D");

    public static async Task RunAsync(string connectionString, MySqlConnection conn)
    {
        var tA = "su-a-" + Guid.NewGuid().ToString("N")[..8]; var tB = "su-b-" + Guid.NewGuid().ToString("N")[..8];
        var ownerA = Guid.NewGuid(); var sessA = Guid.NewGuid(); var ownerB = Guid.NewGuid(); var sessB = Guid.NewGuid();
        await Exec(conn, @"INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@ta,'SU A',UTC_TIMESTAMP(6)),(@tb,'SU B',UTC_TIMESTAMP(6));
INSERT INTO panel_accounts(account_id,username,password_hash,role_name,enabled,created_utc) VALUES(@a,@au,'x','Customer',1,UTC_TIMESTAMP(6)),(@b,@bu,'x','Customer',1,UTC_TIMESTAMP(6));
INSERT INTO account_tenants(account_id,tenant_id) VALUES(@a,@ta),(@b,@tb);
INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@as,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR)),(@bs,@b,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR));",
            ("@ta", tA), ("@tb", tB), ("@a", D(ownerA)), ("@au", "su-own-" + ownerA.ToString("N")[..8]), ("@b", D(ownerB)), ("@bu", "su-oth-" + ownerB.ToString("N")[..8]), ("@as", D(sessA)), ("@bs", D(sessB)));
        var store = new MariaDbSubUserStore(connectionString);
        const string pw = "a-long-sub-user-password";

        Check(await store.LevelAsync(ownerA) is null, "owner has no level");
        var bad = false; try { await store.CreateAsync(ownerA, sessA, tA, "Bad Name", pw, "readonly"); } catch (ArgumentException) { bad = true; } Check(bad, "invalid username rejected");
        bad = false; try { await store.CreateAsync(ownerA, sessA, tA, "su-short", "short", "readonly"); } catch (ArgumentException) { bad = true; } Check(bad, "short password rejected");
        bad = false; try { await store.CreateAsync(ownerA, sessA, tA, "su-lvl", pw, "admin"); } catch (ArgumentException) { bad = true; } Check(bad, "unknown level rejected");
        Check((await store.CreateAsync(ownerB, sessB, tA, "su-x" + Guid.NewGuid().ToString("N")[..6], pw, "readonly")).Result == AccountStateResult.Forbidden, "other tenant's owner cannot create in tenant A");

        var name = "su-jane-" + Guid.NewGuid().ToString("N")[..6];
        var created = await store.CreateAsync(ownerA, sessA, tA, name, pw, "readonly");
        Check(created.Result == AccountStateResult.Success, "created");
        Check((await store.CreateAsync(ownerA, sessA, tA, name, pw, "manager")).Result == AccountStateResult.Conflict, "duplicate username");
        Check(await store.LevelAsync(created.AccountId) == "readonly", "level readable by the gate");
        Check(await Scalar(conn, "SELECT role_name FROM panel_accounts WHERE account_id=@i", ("@i", D(created.AccountId))) == "Customer", "stored as Customer");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM account_tenants WHERE account_id=@i AND tenant_id=@t", ("@i", D(created.AccountId)), ("@t", tA)) == "1", "member of the owner's tenant only");
        Check(await Scalar(conn, "SELECT password_hash FROM panel_accounts WHERE account_id=@i", ("@i", D(created.AccountId))) is { } h && !h.Contains(pw) && h.Length > 40, "password hashed");

        // Isolation and who may manage.
        Check((await store.ListAsync(ownerA, sessA, tA))!.Single(r => r.AccountId == created.AccountId).AccessLevel == "readonly", "owner lists own sub-user");
        Check(await store.ListAsync(ownerB, sessB, tA) is null, "other owner refused");
        Check((await store.ListAsync(ownerB, sessB, tB))!.Count == 0, "other owner sees nothing of A");
        // A sub-user needs a session to try anything; give it one and prove it cannot manage sub-users.
        var subSession = Guid.NewGuid();
        await Exec(conn, "INSERT INTO panel_sessions(session_id,account_id,created_utc,expires_utc) VALUES(@s,@a,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 1 HOUR))", ("@s", D(subSession)), ("@a", D(created.AccountId)));
        Check(await store.ListAsync(created.AccountId, subSession, tA) is null, "sub-user cannot list sub-users");
        Check((await store.CreateAsync(created.AccountId, subSession, tA, "su-nest" + Guid.NewGuid().ToString("N")[..5], pw, "manager")).Result == AccountStateResult.Forbidden, "sub-user cannot create sub-users");
        Check(await store.UpdateAsync(ownerB, sessB, tB, created.AccountId, "manager", null, null) == AccountStateResult.NotFound, "other owner cannot reach it even with own tenant");
        Check(await store.UpdateAsync(ownerB, sessB, tA, created.AccountId, "manager", null, null) == AccountStateResult.Forbidden, "nor through tenant A");

        // Update: level change, password reset revokes sessions, disable revokes sessions.
        Check(await store.UpdateAsync(ownerA, sessA, tA, created.AccountId, "manager", null, null) == AccountStateResult.Success && await store.LevelAsync(created.AccountId) == "manager", "level changed");
        Check(await Scalar(conn, "SELECT revoked_utc IS NULL FROM panel_sessions WHERE session_id=@s", ("@s", D(subSession))) == "1", "session still live after level change");
        var oldHash = await Scalar(conn, "SELECT password_hash FROM panel_accounts WHERE account_id=@i", ("@i", D(created.AccountId)));
        Check(await store.UpdateAsync(ownerA, sessA, tA, created.AccountId, null, null, "another-long-password-1") == AccountStateResult.Success, "password reset");
        Check(await Scalar(conn, "SELECT password_hash FROM panel_accounts WHERE account_id=@i", ("@i", D(created.AccountId))) != oldHash, "hash replaced");
        Check(await Scalar(conn, "SELECT revoked_utc IS NOT NULL FROM panel_sessions WHERE session_id=@s", ("@s", D(subSession))) == "1", "password reset ends sessions");
        Check(await store.UpdateAsync(ownerA, sessA, tA, created.AccountId, null, false, null) == AccountStateResult.Success && (await store.ListAsync(ownerA, sessA, tA))!.Single(r => r.AccountId == created.AccountId).Enabled == false, "disabled");

        // Limit.
        for (var i = 0; i < SubUserPolicy.MaxPerOwner; i++)
        {
            var r = await store.CreateAsync(ownerA, sessA, tA, "su-bulk" + i + "-" + Guid.NewGuid().ToString("N")[..5], pw, "readonly");
            if (i < SubUserPolicy.MaxPerOwner) Check(r.Result == AccountStateResult.Success, "bulk " + i);
        }
        Check((await store.CreateAsync(ownerA, sessA, tA, "su-over" + Guid.NewGuid().ToString("N")[..5], pw, "readonly")).Result == AccountStateResult.Conflict, "limit reached (disabled ones do not count)");

        // Remove.
        Check(await store.RemoveAsync(ownerB, sessB, tA, created.AccountId) == AccountStateResult.Forbidden, "other owner cannot remove");
        Check(await store.RemoveAsync(ownerA, sessA, tA, created.AccountId) == AccountStateResult.Success, "removed");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM account_tenants WHERE account_id=@i", ("@i", D(created.AccountId))) == "0", "tenant access dropped");
        Check(await Scalar(conn, "SELECT CAST(enabled AS UNSIGNED) FROM panel_accounts WHERE account_id=@i", ("@i", D(created.AccountId))) == "0", "row kept but disabled");
        Check((await store.ListAsync(ownerA, sessA, tA))!.All(r => r.AccountId != created.AccountId), "removed one no longer listed");
        Check(await Scalar(conn, "SELECT COUNT(*) FROM audit_events WHERE action_name IN ('subuser.create','subuser.update','subuser.remove') AND actor_id=@a", ("@a", D(ownerA))) is { } n && int.Parse(n) >= 5, "audited");
        Console.WriteLine("PASS customer sub-users: owner-only management, isolation, levels, session revocation, limit, removal, audit");
    }
}
