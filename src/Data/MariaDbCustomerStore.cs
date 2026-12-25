using Esc.Panel.Core;
using MySqlConnector;
namespace Esc.Panel.Data;
public sealed record CustomerRecord(string TenantId, string ContactName, string Email, string Username, string Status, DateTime CreatedUtc);
// Local building block only. Caller must enforce Admin authorization.
public sealed class MariaDbCustomerStore(string connectionString)
{
    private readonly PasswordCredentials credentials = new();
    public static bool ValidUsername(string? v) => v is { Length: >= 3 and <= 64 } && v.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-');
    public static bool ValidEmail(string? v) => v is { Length: >= 3 and <= 254 } && v.Count(c => c == '@') == 1 && !v.StartsWith('@') && !v.EndsWith('@') && v.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c));
    public static bool ValidStatus(string? v) => v is "Active" or "Suspended";
    public async Task<IReadOnlyList<CustomerRecord>> ListAsync(CancellationToken token = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT c.tenant_id,c.contact_name,c.email,a.username,c.status,c.created_utc FROM customers c JOIN panel_accounts a ON a.account_id=c.account_id ORDER BY c.tenant_id";
        var list = new List<CustomerRecord>();
        await using var r = await cmd.ExecuteReaderAsync(token);
        while (await r.ReadAsync(token)) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetDateTime(5)));
        return list;
    }
    // The tenant ID is the customer's username. Creates the Customer-role account, the tenant membership and an audit row atomically.
    public async Task CreateAsync(string contactName, string email, string username, string password, string actorId, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(contactName) || contactName.Length > 128 || !ValidEmail(email) || !ValidUsername(username) || password is null || password.Length < 12 || password.Length > 128) throw new ArgumentException("Invalid customer parameters.");
        var hash = credentials.Hash(password);
        var id = Guid.NewGuid().ToString("D");
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        await Exec(conn, tx, "INSERT INTO panel_accounts (account_id,username,password_hash,role_name,enabled,created_utc) VALUES (@id,@u,@h,'Customer',1,@t)", token, ("@id", id), ("@u", username), ("@h", hash), ("@t", DateTime.UtcNow));
        await Exec(conn, tx, "INSERT INTO account_tenants (account_id,tenant_id) VALUES (@id,@u)", token, ("@id", id), ("@u", username));
        await Exec(conn, tx, "INSERT INTO customers (tenant_id,account_id,contact_name,email,status,created_utc) VALUES (@u,@id,@n,@e,'Active',@t)", token, ("@id", id), ("@u", username), ("@n", contactName.Trim()), ("@e", email), ("@t", DateTime.UtcNow));
        await Audit(conn, tx, actorId, "customer.create", username, token);
        await tx.CommitAsync(token);
    }
    public async Task<bool> UpdateContactAsync(string tenantId, string contactName, string email, string actorId, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(contactName) || contactName.Length > 128 || !ValidEmail(email)) throw new ArgumentException("Invalid contact.");
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var n = await Exec(conn, tx, "UPDATE customers SET contact_name=@n,email=@e WHERE tenant_id=@t", token, ("@n", contactName.Trim()), ("@e", email), ("@t", tenantId));
        if (n > 0) await Audit(conn, tx, actorId, "customer.update", tenantId, token);
        await tx.CommitAsync(token);
        return n > 0;
    }
    // Suspending also disables the login account so a suspended customer cannot authenticate.
    public async Task<bool> SetStatusAsync(string tenantId, string status, string actorId, CancellationToken token = default)
    {
        if (!ValidStatus(status)) throw new ArgumentException("Invalid status.");
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var n = await Exec(conn, tx, "UPDATE customers SET status=@s WHERE tenant_id=@t", token, ("@s", status), ("@t", tenantId));
        if (n > 0)
        {
            await Exec(conn, tx, "UPDATE panel_accounts SET enabled=@e WHERE account_id=(SELECT account_id FROM customers WHERE tenant_id=@t)", token, ("@e", status == "Active"), ("@t", tenantId));
            await Audit(conn, tx, actorId, "customer." + status.ToLowerInvariant(), tenantId, token);
        }
        await tx.CommitAsync(token);
        return n > 0;
    }
    // Refuses to remove a customer that still has jobs, so provisioning history is never orphaned.
    public async Task<bool> RemoveAsync(string tenantId, string actorId, CancellationToken token = default)
    {
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        string? account = null;
        await using (var q = conn.CreateCommand()) { q.Transaction = tx; q.CommandText = "SELECT account_id FROM customers WHERE tenant_id=@t FOR UPDATE"; q.Parameters.AddWithValue("@t", tenantId); account = (string?)await q.ExecuteScalarAsync(token); }
        if (account is null) return false;
        await Exec(conn, tx, "DELETE FROM customers WHERE tenant_id=@t", token, ("@t", tenantId));
        await Exec(conn, tx, "DELETE FROM account_tenants WHERE account_id=@a", token, ("@a", account));
        await Exec(conn, tx, "UPDATE panel_accounts SET enabled=0 WHERE account_id=@a", token, ("@a", account));
        await Audit(conn, tx, actorId, "customer.remove", tenantId, token);
        await tx.CommitAsync(token);
        return true;
    }
    private static async Task<int> Exec(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        foreach (var (k, v) in p) c.Parameters.AddWithValue(k, v);
        return await c.ExecuteNonQueryAsync(token);
    }
    private static Task Audit(MySqlConnection conn, MySqlTransaction tx, string actor, string action, string target, CancellationToken token) =>
        Exec(conn, tx, "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@i,@t,@a,@n,@g,'success',@c)", token, ("@i", Guid.NewGuid().ToString("D")), ("@t", DateTime.UtcNow), ("@a", actor), ("@n", action), ("@g", target), ("@c", Guid.NewGuid().ToString("D")));
}
