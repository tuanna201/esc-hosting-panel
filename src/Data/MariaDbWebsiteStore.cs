using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record WebsiteSummary(Guid SiteId, string SiteName, string ServerId, string Hostname, int Port, string JobState, bool LeaseExpired, DateTime CreatedUtc);
public sealed record WebsiteServer(string ServerId, bool Enabled);

public sealed class MariaDbWebsiteStore(string connectionString)
{
    public async Task<IReadOnlyList<WebsiteSummary>?> ListAsync(Guid accountId, Guid sessionId, string tenantId, CancellationToken token = default)
    {
        if (!ValidId(tenantId)) throw new ArgumentException("Invalid tenant.");
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT w.site_id,w.site_name,w.server_id,d.hostname,j.port,j.state,(j.state='leased' AND (j.lease_until_utc IS NULL OR j.lease_until_utc<=UTC_TIMESTAMP(6))),w.created_utc FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.tenant_id=w.tenant_id AND j.server_id=w.server_id JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary' WHERE w.tenant_id=@tenant ORDER BY w.created_utc DESC,w.site_id DESC LIMIT 200";
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        var result = new List<WebsiteSummary>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetString(5), reader.GetBoolean(6), DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<IReadOnlyList<WebsiteServer>?> ListServersAsync(Guid accountId, Guid sessionId, string tenantId, CancellationToken token = default)
    {
        if (!ValidId(tenantId)) throw new ArgumentException("Invalid tenant.");
        await using var conn = new MySqlConnection(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT s.server_id,s.enabled FROM tenant_servers t JOIN hosting_servers s ON s.server_id=t.server_id WHERE t.tenant_id=@tenant AND s.platform='windows' ORDER BY s.server_id LIMIT 200";
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        var result = new List<WebsiteServer>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) result.Add(new(reader.GetString(0),reader.GetBoolean(1)));
        await tx.CommitAsync(token);
        return result;
    }

    private static bool ValidId(string? value) => value is {Length: > 0 and <= 128} && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static async Task<bool> AuthorizeAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, Guid sessionId, string tenantId, CancellationToken token)
    {
        if (accountId == Guid.Empty || sessionId == Guid.Empty) return false;
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@account AND enabled=1 FOR UPDATE";
        account.Parameters.AddWithValue("@account", accountId.ToString("D"));
        var role = await account.ExecuteScalarAsync(token) as string;
        if (role is not ("Admin" or "Reseller" or "Customer")) return false;
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@account AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@account",accountId.ToString("D"));
        session.Parameters.AddWithValue("@session",sessionId.ToString("D"));
        if (await session.ExecuteScalarAsync(token) is null) return false;
        if (role == "Admin") return true;
        await using var membership = conn.CreateCommand();
        membership.Transaction = tx;
        membership.CommandText = "SELECT tenant_id FROM account_tenants WHERE account_id=@account AND tenant_id=@tenant FOR UPDATE";
        membership.Parameters.AddWithValue("@account",accountId.ToString("D"));
        membership.Parameters.AddWithValue("@tenant",tenantId);
        return await membership.ExecuteScalarAsync(token) is not null;
    }
}
