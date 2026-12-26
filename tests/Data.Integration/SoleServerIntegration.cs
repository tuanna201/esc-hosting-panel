using Esc.Panel.Data;
using MySqlConnector;

/// <summary>Sole-server auto assignment, checked inside a rolled-back transaction so shared test servers stay untouched.</summary>
internal static class SoleServerIntegration
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL sole-server " + name); }
    private static async Task Exec(MySqlConnection conn, MySqlTransaction tx, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync();
    }
    private static async Task<long> Assigned(MySqlConnection conn, MySqlTransaction tx, string tenant)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx;
        c.CommandText = "SELECT COUNT(*) FROM tenant_servers WHERE tenant_id=@t"; c.Parameters.AddWithValue("@t", tenant);
        return Convert.ToInt64(await c.ExecuteScalarAsync());
    }

    public static async Task RunAsync(MySqlConnection conn)
    {
        await using var tx = await conn.BeginTransactionAsync();
        var sfx = Guid.NewGuid().ToString("N")[..8];
        string fresh = "ss-fresh-" + sfx, other = "ss-other-" + sfx, sole = "ss-server-" + sfx, extra = "ss-extra-" + sfx;
        await Exec(conn, tx, "UPDATE hosting_servers SET enabled=0");
        await Exec(conn, tx, @"INSERT INTO panel_tenants(tenant_id,display_name,created_utc) VALUES(@a,'f',UTC_TIMESTAMP(6)),(@b,'o',UTC_TIMESTAMP(6));
INSERT INTO hosting_servers(server_id,platform,enabled) VALUES(@s,'windows',1)", ("@a", fresh), ("@b", other), ("@s", sole));

        Check(await MariaDbServerPlacement.SoleServerAsync(conn, tx, fresh, default) == sole, "single enabled server is chosen");
        Check(await Assigned(conn, tx, fresh) == 1, "tenant without assignments gets attached");
        Check(await MariaDbServerPlacement.SoleServerAsync(conn, tx, fresh, default) == sole, "repeat is idempotent");
        Check(await Assigned(conn, tx, fresh) == 1, "no duplicate assignment");

        // A tenant that deliberately has other assignments is left alone.
        await Exec(conn, tx, "INSERT INTO hosting_servers(server_id,platform,enabled) VALUES(@e,'windows',0)", ("@e", extra));
        await Exec(conn, tx, "INSERT INTO tenant_servers(tenant_id,server_id) VALUES(@t,@e)", ("@t", other), ("@e", extra));
        Check(await MariaDbServerPlacement.SoleServerAsync(conn, tx, other, default) is null, "tenant with other assignments untouched");
        Check(await Assigned(conn, tx, other) == 1, "other tenant assignments unchanged");

        // With two enabled servers nothing is chosen automatically.
        await Exec(conn, tx, "UPDATE hosting_servers SET enabled=1 WHERE server_id=@e", ("@e", extra));
        await Exec(conn, tx, "DELETE FROM tenant_servers WHERE tenant_id=@t", ("@t", fresh));
        Check(await MariaDbServerPlacement.SoleServerAsync(conn, tx, fresh, default) is null, "two servers: no auto choice");
        Check(await Assigned(conn, tx, fresh) == 0, "two servers: no assignment created");
        await tx.RollbackAsync();
        Console.WriteLine("PASS sole-server automatic assignment (single server, idempotent, isolation, multi-server unchanged)");
    }
}
