using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record TenantSummary(string TenantId, string DisplayName, DateTime CreatedUtc);
public sealed record TenantMembership(Guid AccountId, string Username, string Role);
public sealed record AdminCustomerSummary(Guid AccountId, string Username, bool Enabled, DateTime CreatedUtc, string? TenantId, string? CustomerName, string? SubscriptionNames, string? Hostnames, int WebsiteCount, string? ServerIds, string? ResellerNames = null);

public sealed record AdminResellerSummary(Guid AccountId, string Username, bool Enabled, DateTime CreatedUtc, int CustomerCount, int SubscriptionCount, int WebsiteCount, Guid? PlanId = null, string? PlanName = null, int? PlanMaxWebsites = null, int LiveWebsiteCount = 0);
public sealed record AdminResellerCustomer(string TenantId, string DisplayName, DateTime CreatedUtc, int SubscriptionCount, int WebsiteCount);
public sealed record AdminResellerSubscription(string TenantId, string CustomerName, string DisplayName, string Status, DateTime? EndsUtc);
public sealed record AdminResellerDomain(string TenantId, string CustomerName, string Hostname, string Kind);
public sealed record AdminResellerDetail(AdminResellerSummary Reseller, IReadOnlyList<AdminResellerCustomer> Customers, IReadOnlyList<AdminResellerSubscription> Subscriptions, IReadOnlyList<AdminResellerDomain> Domains, ResellerPlanSummary? Plan = null, IReadOnlyList<ResellerUsageLine>? Usage = null);
public sealed record SslOverviewRow(Guid SiteId, string TenantId, string CustomerName, string Hostname, string ServerId, string Mode, int RenewBeforeDays, DateTime? NotAfterUtc, string? LastState, string? LastError, bool HttpsRedirect);
public sealed record AdminDomainRow(Guid DomainId, Guid SiteId, string Hostname, string Kind, string TenantId,
    string CustomerName, string ServerId, string JobState, bool Removed, ulong? DiskBytes, ulong? BandwidthBytes);
public sealed record AdminDomainPage(IReadOnlyList<AdminDomainRow> Items, long Total);

public sealed class MariaDbTenantAdminStore(string connectionString)
{
    public async Task<IReadOnlyList<TenantSummary>?> ListAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT tenant_id,display_name,created_utc FROM panel_tenants ORDER BY tenant_id LIMIT 200";
        var result = new List<TenantSummary>();
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                result.Add(new(rows.GetString(0), rows.GetString(1), DateTime.SpecifyKind(rows.GetDateTime(2), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<AdminDomainPage?> ListDomainsAsync(Guid actorId, Guid sessionId, string search,
        int offset, int size, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;

        const string filter = """
            FROM hosting_domains d
            JOIN hosting_websites w ON w.site_id=d.site_id
            JOIN panel_tenants t ON t.tenant_id=w.tenant_id
            JOIN provisioning_jobs j ON j.job_id=w.create_job_id
            LEFT JOIN website_resource_usage u ON u.site_id=w.site_id
            WHERE @search='' OR LOCATE(LOWER(@search),LOWER(d.hostname))>0
                OR LOCATE(LOWER(@search),LOWER(t.display_name))>0
                OR LOCATE(LOWER(@search),LOWER(t.tenant_id))>0
            """;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@search", search);
        cmd.CommandText = "SELECT COUNT(*) " + filter;
        var total = Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
        cmd.CommandText = """
            SELECT d.domain_id,d.site_id,d.hostname,d.domain_kind,w.tenant_id,t.display_name,
                   w.server_id,j.state,w.deprovisioned_utc IS NOT NULL,
                   CASE WHEN d.domain_kind='primary' AND u.measured_utc IS NOT NULL THEN u.disk_bytes END,
                   CASE WHEN d.domain_kind='primary' AND u.measured_utc IS NOT NULL
                      AND u.bandwidth_month=DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m') THEN u.bandwidth_month_bytes END
            """ + " " + filter + " ORDER BY d.hostname,d.domain_id LIMIT @size OFFSET @offset";
        cmd.Parameters.AddWithValue("@size", size);
        cmd.Parameters.AddWithValue("@offset", offset);
        var items = new List<AdminDomainRow>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                items.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                    reader.GetBoolean(8), reader.IsDBNull(9) ? null : reader.GetUInt64(9),
                    reader.IsDBNull(10) ? null : reader.GetUInt64(10)));
        await tx.CommitAsync(token);
        return new(items, total);
    }

    // Read-only overview of every active website's certificate state. Admin only; capped so one call stays cheap.
    public async Task<IReadOnlyList<SslOverviewRow>?> ListSslOverviewAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT w.site_id,w.tenant_id,t.display_name,d.hostname,w.server_id,
                   COALESCE(p.mode,'off'),COALESCE(p.renew_before_days,30),
                   (SELECT MAX(i.not_after_utc) FROM website_ssl_orders i WHERE i.site_id=w.site_id AND i.state='issued'),
                   (SELECT l.state FROM website_ssl_orders l WHERE l.site_id=w.site_id ORDER BY l.created_utc DESC LIMIT 1),
                   (SELECT l.last_error_code FROM website_ssl_orders l WHERE l.site_id=w.site_id ORDER BY l.created_utc DESC LIMIT 1),
                   EXISTS (SELECT 1 FROM website_http_rules r WHERE r.site_id=w.site_id AND r.rule_kind='httpsRedirect' AND r.enabled=1)
            FROM hosting_websites w
            JOIN panel_tenants t ON t.tenant_id=w.tenant_id
            JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary'
            LEFT JOIN website_ssl_policies p ON p.site_id=w.site_id
            WHERE w.deprovisioned_utc IS NULL
            ORDER BY d.hostname,w.site_id
            LIMIT 1000
            """;
        var rows = new List<SslOverviewRow>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                rows.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetString(5), reader.GetInt32(6),
                    reader.IsDBNull(7) ? null : DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                    reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetInt64(10) == 1));
        await tx.CommitAsync(token);
        return rows;
    }

    // Open notices: not acknowledged, and only for the certificate that is still the newest issued one (a renewal retires its notices).
    public async Task<IReadOnlyList<SslNoticeRow>?> ListSslNoticesAsync(Guid actorId, Guid sessionId, bool includeAcknowledged, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT n.notice_id,n.site_id,w.tenant_id,t.display_name,n.hostname,n.not_after_utc,n.threshold_days,n.created_utc,n.acknowledged_utc
            FROM ssl_expiry_notices n
            JOIN hosting_websites w ON w.site_id=n.site_id AND w.deprovisioned_utc IS NULL
            JOIN panel_tenants t ON t.tenant_id=w.tenant_id
            WHERE (@all=1 OR n.acknowledged_utc IS NULL)
              AND n.not_after_utc=(SELECT MAX(i.not_after_utc) FROM website_ssl_orders i WHERE i.site_id=n.site_id AND i.state='issued')
            ORDER BY n.threshold_days,n.hostname LIMIT 500
            """;
        cmd.Parameters.AddWithValue("@all", includeAcknowledged ? 1 : 0);
        var rows = new List<SslNoticeRow>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                rows.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc), reader.GetInt32(6), DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                    reader.IsDBNull(8) ? null : DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return rows;
    }

    public async Task<IReadOnlyList<PlanNoticeRow>?> ListPlanNoticesAsync(Guid actorId, Guid sessionId, bool includeAcknowledged, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // Only the notice for the subscription's current end date, and only while it is still active: renewing (new end date) retires old notices.
        cmd.CommandText = """
            SELECT n.notice_id,n.subscription_id,s.tenant_id,t.display_name,s.display_name,n.ends_utc,n.threshold_days,n.created_utc,n.acknowledged_utc
            FROM plan_expiry_notices n
            JOIN hosting_subscriptions s ON s.subscription_id=n.subscription_id AND s.status='active' AND s.ends_utc=n.ends_utc
            JOIN panel_tenants t ON t.tenant_id=s.tenant_id
            WHERE (@all=1 OR n.acknowledged_utc IS NULL)
            ORDER BY n.threshold_days,s.display_name LIMIT 500
            """;
        cmd.Parameters.AddWithValue("@all", includeAcknowledged ? 1 : 0);
        var rows = new List<PlanNoticeRow>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                rows.Add(new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc), reader.GetInt32(6), DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc),
                    reader.IsDBNull(8) ? null : DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc)));
        await tx.CommitAsync(token);
        return rows;
    }

    public async Task<AccountStateResult> AcknowledgePlanNoticeAsync(Guid actorId, Guid sessionId, Guid noticeId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE plan_expiry_notices SET acknowledged_utc=UTC_TIMESTAMP(6),acknowledged_by=@actor WHERE notice_id=@id AND acknowledged_utc IS NULL";
        cmd.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        cmd.Parameters.AddWithValue("@id", noticeId.ToString("D"));
        var changed = await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return changed == 1 ? AccountStateResult.Success : AccountStateResult.NotFound;
    }

    public async Task<AccountStateResult> AcknowledgeSslNoticeAsync(Guid actorId, Guid sessionId, Guid noticeId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE ssl_expiry_notices SET acknowledged_utc=UTC_TIMESTAMP(6),acknowledged_by=@actor WHERE notice_id=@id AND acknowledged_utc IS NULL";
        cmd.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        cmd.Parameters.AddWithValue("@id", noticeId.ToString("D"));
        var changed = await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return changed == 1 ? AccountStateResult.Success : AccountStateResult.NotFound;
    }

    public async Task<IReadOnlyList<AdminCustomerSummary>?> ListCustomersAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT a.account_id,a.username,a.enabled,a.created_utc,
                   t.tenant_id,t.display_name,
                   GROUP_CONCAT(DISTINCT CONCAT(hs.display_name,CASE WHEN hs.status='active' THEN '' ELSE CONCAT(' (',hs.status,')') END) ORDER BY hs.display_name SEPARATOR ', '),
                   GROUP_CONCAT(DISTINCT d.hostname ORDER BY d.hostname SEPARATOR ', '),
                   COUNT(DISTINCT w.site_id),
                   COALESCE(GROUP_CONCAT(DISTINCT w.server_id ORDER BY w.server_id SEPARATOR ', '),
                            GROUP_CONCAT(DISTINCT ts.server_id ORDER BY ts.server_id SEPARATOR ', ')),
                   (SELECT GROUP_CONCAT(ra.username ORDER BY ra.username SEPARATOR ', ')
                      FROM account_tenants rm JOIN panel_accounts ra ON ra.account_id=rm.account_id
                     WHERE rm.tenant_id=t.tenant_id AND ra.role_name='Reseller')
            FROM panel_accounts a
            LEFT JOIN account_tenants m ON m.account_id=a.account_id
            LEFT JOIN panel_tenants t ON t.tenant_id=m.tenant_id
            LEFT JOIN hosting_subscriptions hs ON hs.tenant_id=t.tenant_id
            LEFT JOIN hosting_websites w ON w.tenant_id=t.tenant_id
            LEFT JOIN hosting_domains d ON d.site_id=w.site_id
            LEFT JOIN tenant_servers ts ON ts.tenant_id=t.tenant_id
            WHERE a.role_name='Customer'
            GROUP BY a.account_id,a.username,a.enabled,a.created_utc,t.tenant_id,t.display_name
            ORDER BY MAX(COALESCE(t.created_utc,a.created_utc)) DESC,a.username
            LIMIT 500
            """;
        var result = new List<AdminCustomerSummary>();
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token))
                result.Add(new(
                    Guid.Parse(rows.GetString(0)), rows.GetString(1), rows.GetBoolean(2),
                    DateTime.SpecifyKind(rows.GetDateTime(3), DateTimeKind.Utc),
                    rows.IsDBNull(4) ? null : rows.GetString(4),
                    rows.IsDBNull(5) ? null : rows.GetString(5),
                    rows.IsDBNull(6) ? null : rows.GetString(6),
                    rows.IsDBNull(7) ? null : rows.GetString(7),
                    checked((int)rows.GetInt64(8)),
                    rows.IsDBNull(9) ? null : rows.GetString(9),
                    rows.IsDBNull(10) ? null : rows.GetString(10)));
        await tx.CommitAsync(token);
        return result;
    }

    // Read-only reseller views. A reseller's "customers" are the tenants assigned to the
    // reseller account through account_tenants; no ownership or permission is changed here.
    public async Task<IReadOnlyList<AdminResellerSummary>?> ListResellersAsync(Guid actorId, Guid sessionId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = ResellerSummarySql + " GROUP BY a.account_id,a.username,a.enabled,a.created_utc,rl.reseller_plan_id,sp.display_name,sp.max_websites ORDER BY a.username LIMIT 500";
        var result = new List<AdminResellerSummary>();
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token)) result.Add(ReadResellerSummary(rows));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<(bool Authorized, AdminResellerDetail? Detail)> GetResellerAsync(Guid actorId, Guid sessionId, Guid resellerId, CancellationToken token = default)
    {
        if (resellerId == Guid.Empty) throw new ArgumentException("Invalid reseller.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return (false, null);
        AdminResellerSummary? summary = null;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = ResellerSummarySql + " AND a.account_id=@id GROUP BY a.account_id,a.username,a.enabled,a.created_utc,rl.reseller_plan_id,sp.display_name,sp.max_websites";
            cmd.Parameters.AddWithValue("@id", resellerId.ToString("D"));
            await using var rows = await cmd.ExecuteReaderAsync(token);
            if (await rows.ReadAsync(token)) summary = ReadResellerSummary(rows);
        }
        if (summary is null) { await tx.CommitAsync(token); return (true, null); }
        var customers = new List<AdminResellerCustomer>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT t.tenant_id,t.display_name,t.created_utc,
                       (SELECT COUNT(*) FROM hosting_subscriptions hs WHERE hs.tenant_id=t.tenant_id),
                       (SELECT COUNT(*) FROM hosting_websites w WHERE w.tenant_id=t.tenant_id)
                FROM account_tenants m JOIN panel_tenants t ON t.tenant_id=m.tenant_id
                WHERE m.account_id=@id ORDER BY t.display_name,t.tenant_id LIMIT 500
                """;
            cmd.Parameters.AddWithValue("@id", resellerId.ToString("D"));
            await using var rows = await cmd.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
                customers.Add(new(rows.GetString(0), rows.GetString(1), DateTime.SpecifyKind(rows.GetDateTime(2), DateTimeKind.Utc), checked((int)rows.GetInt64(3)), checked((int)rows.GetInt64(4))));
        }
        var subscriptions = new List<AdminResellerSubscription>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT hs.tenant_id,t.display_name,hs.display_name,hs.status,hs.ends_utc
                FROM account_tenants m JOIN panel_tenants t ON t.tenant_id=m.tenant_id
                JOIN hosting_subscriptions hs ON hs.tenant_id=t.tenant_id
                WHERE m.account_id=@id ORDER BY t.display_name,hs.display_name LIMIT 1000
                """;
            cmd.Parameters.AddWithValue("@id", resellerId.ToString("D"));
            await using var rows = await cmd.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
                subscriptions.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), rows.IsDBNull(4) ? null : DateTime.SpecifyKind(rows.GetDateTime(4), DateTimeKind.Utc)));
        }
        var domains = new List<AdminResellerDomain>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT w.tenant_id,t.display_name,d.hostname,d.domain_kind
                FROM account_tenants m JOIN panel_tenants t ON t.tenant_id=m.tenant_id
                JOIN hosting_websites w ON w.tenant_id=t.tenant_id
                JOIN hosting_domains d ON d.site_id=w.site_id
                WHERE m.account_id=@id ORDER BY d.hostname LIMIT 2000
                """;
            cmd.Parameters.AddWithValue("@id", resellerId.ToString("D"));
            await using var rows = await cmd.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token)) domains.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetString(3)));
        }
        ResellerPlanSummary? plan = null;
        if (summary.PlanId is { } linked)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT " + "p.plan_id,p.plan_code,p.display_name,p.enabled,p.max_customers,p.max_subscriptions,p.max_websites,p.max_domains,p.max_databases,p.max_transfer_accounts,p.disk_quota_mb,p.bandwidth_quota_mb_month,p.overuse_policy,p.allow_create_websites,p.allow_manage_domains,p.allow_manage_databases,p.allow_manage_ftp,p.updated_utc FROM reseller_plans p WHERE p.plan_id=@p";
            cmd.Parameters.AddWithValue("@p", linked.ToString("D"));
            await using var rows = await cmd.ExecuteReaderAsync(token);
            if (await rows.ReadAsync(token)) plan = MariaDbResellerPlanStore.Read(rows, 0);
        }
        var usage = MariaDbResellerLimits.Lines(await MariaDbResellerLimits.UsageAsync(conn, tx, resellerId, token), plan?.Limits);
        await tx.CommitAsync(token);
        return (true, new(summary, customers, subscriptions, domains, plan, usage));
    }

    private const string ResellerSummarySql = """
        SELECT a.account_id,a.username,a.enabled,a.created_utc,
               COUNT(DISTINCT m.tenant_id),COUNT(DISTINCT hs.subscription_id),COUNT(DISTINCT w.site_id),
               rl.reseller_plan_id,sp.display_name,sp.max_websites,
               COUNT(DISTINCT CASE WHEN w.deprovisioned_utc IS NULL THEN w.site_id END)
        FROM panel_accounts a
        LEFT JOIN reseller_plan_links rl ON rl.account_id=a.account_id
        LEFT JOIN reseller_plans sp ON sp.plan_id=rl.reseller_plan_id
        LEFT JOIN account_tenants m ON m.account_id=a.account_id
        LEFT JOIN hosting_subscriptions hs ON hs.tenant_id=m.tenant_id
        LEFT JOIN hosting_websites w ON w.tenant_id=m.tenant_id
        WHERE a.role_name='Reseller'
        """;

    private static AdminResellerSummary ReadResellerSummary(System.Data.Common.DbDataReader rows) => new(
        Guid.Parse(rows.GetString(0)), rows.GetString(1), rows.GetBoolean(2),
        DateTime.SpecifyKind(rows.GetDateTime(3), DateTimeKind.Utc),
        checked((int)rows.GetInt64(4)), checked((int)rows.GetInt64(5)), checked((int)rows.GetInt64(6)),
        rows.IsDBNull(7) ? null : Guid.Parse(rows.GetString(7)), rows.IsDBNull(8) ? null : rows.GetString(8),
        rows.IsDBNull(9) ? null : checked((int)rows.GetInt64(9)), checked((int)rows.GetInt64(10)));

    // Assign (or clear, planId null) the reseller plan of a reseller account. Overuse is not confirmed here: use
    // MariaDbResellerPlanStore.AssignAsync (dry run and confirmation) from the API. Kept for callers that only need the state.
    public async Task<AccountStateResult> SetResellerPlanAsync(Guid actorId, Guid sessionId, Guid resellerId, Guid? planId, CancellationToken token = default)
    {
        var result = await new MariaDbResellerPlanStore(connectionString).AssignAsync(actorId, sessionId, resellerId, planId, dryRun: false, confirmOveruse: true, token);
        return result?.Outcome switch
        {
            null => AccountStateResult.Forbidden,
            "changed" or "cleared" or "unchanged" => AccountStateResult.Success,
            "notFound" => AccountStateResult.NotFound,
            _ => AccountStateResult.Conflict
        };
    }

    public async Task<AccountStateResult> CreateAsync(Guid actorId, Guid sessionId, string? tenantId, string? displayName, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || string.IsNullOrWhiteSpace(displayName) || displayName.Length > 200 || displayName.Any(char.IsControl)) throw new ArgumentException("Invalid tenant.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO panel_tenants (tenant_id,display_name,created_utc) VALUES (@tenant,@name,UTC_TIMESTAMP(6))";
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        cmd.Parameters.AddWithValue("@name", displayName.Trim());
        try { await cmd.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return AccountStateResult.Conflict; }
        await AuditAsync(conn, tx, actorId, tenantId!, "tenant.create", token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    public async Task<IReadOnlyList<TenantMembership>?> ListMembersAsync(Guid actorId, Guid sessionId, string tenantId, CancellationToken token = default)
    {
        if (!ValidId(tenantId)) throw new ArgumentException("Invalid tenant.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT a.account_id,a.username,a.role_name FROM account_tenants m JOIN panel_accounts a ON a.account_id=m.account_id WHERE m.tenant_id=@tenant ORDER BY a.username LIMIT 200";
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        var result = new List<TenantMembership>();
        await using (var rows = await cmd.ExecuteReaderAsync(token))
            while (await rows.ReadAsync(token)) result.Add(new(Guid.Parse(rows.GetString(0)),rows.GetString(1),rows.GetString(2)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<AccountStateResult> SetMembershipAsync(Guid actorId, Guid sessionId, string tenantId, Guid targetId, bool assigned, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || targetId == Guid.Empty) throw new ArgumentException("Invalid membership.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        await using var target = conn.CreateCommand();
        target.Transaction = tx;
        target.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@target FOR UPDATE";
        target.Parameters.AddWithValue("@target", targetId.ToString("D"));
        var role = await target.ExecuteScalarAsync(token) as string;
        if (role is null) return AccountStateResult.NotFound;
        if (assigned && role is not ("Reseller" or "Customer")) return AccountStateResult.Conflict;
        await using var tenant = conn.CreateCommand();
        tenant.Transaction = tx;
        tenant.CommandText = "SELECT tenant_id FROM panel_tenants WHERE tenant_id=@tenant FOR UPDATE";
        tenant.Parameters.AddWithValue("@tenant", tenantId);
        if (await tenant.ExecuteScalarAsync(token) is null) return AccountStateResult.NotFound;
        if (assigned && role == "Reseller"
            && await ReadRowAsync(conn, tx, "SELECT 1 FROM account_tenants WHERE account_id=@a AND tenant_id=@t", token, ("@a", targetId.ToString("D")), ("@t", tenantId)) is null
            && !await MariaDbResellerLimits.AllowsCustomersAsync(conn, tx, targetId, 1, token))
            return AccountStateResult.Conflict;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = assigned
            ? "INSERT INTO account_tenants (account_id,tenant_id) VALUES (@target,@tenant) ON DUPLICATE KEY UPDATE tenant_id=VALUES(tenant_id)"
            : "DELETE FROM account_tenants WHERE account_id=@target AND tenant_id=@tenant";
        cmd.Parameters.AddWithValue("@target", targetId.ToString("D"));
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        await cmd.ExecuteNonQueryAsync(token);
        await using var revoke = conn.CreateCommand();
        revoke.Transaction = tx;
        revoke.CommandText = "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@target AND revoked_utc IS NULL";
        revoke.Parameters.AddWithValue("@target", targetId.ToString("D"));
        await revoke.ExecuteNonQueryAsync(token);
        await MariaDbTrustedDeviceStore.RevokeAllAsync(conn, tx, targetId, token);
        await AuditAsync(conn, tx, actorId, tenantId, assigned ? "tenant.member.assign" : "tenant.member.remove", token);
        await AuditAsync(conn, tx, actorId, targetId.ToString("D"), assigned ? "account.tenant.assign" : "account.tenant.remove", token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    // Moves customers to another owner: the administrator (ownerId null) or one reseller. Ownership is the
    // reseller membership of the customer's tenant; the customer's own membership, subscriptions and data
    // are untouched. All customers are changed in one transaction or none are.
    public Task<AccountStateResult> MoveCustomersAsync(Guid actorId, Guid sessionId, IReadOnlyList<Guid> customerIds, Guid? ownerId, CancellationToken token = default)
        => ChangeCustomersAsync(actorId, sessionId, customerIds, ownerId, convert: false, token);

    // Converts customer accounts to reseller accounts. The account keeps its own tenant membership (so its
    // subscriptions stay reachable), becomes administrator-owned and loses any previous reseller owner.
    public Task<AccountStateResult> ConvertCustomersToResellersAsync(Guid actorId, Guid sessionId, IReadOnlyList<Guid> customerIds, CancellationToken token = default)
        => ChangeCustomersAsync(actorId, sessionId, customerIds, null, convert: true, token);

    private async Task<AccountStateResult> ChangeCustomersAsync(Guid actorId, Guid sessionId, IReadOnlyList<Guid> customerIds, Guid? ownerId, bool convert, CancellationToken token)
    {
        var ids = customerIds.Distinct().OrderBy(id => id).ToList();
        if (ids.Count is < 1 or > 50 || ids.Count != customerIds.Count || ids.Contains(Guid.Empty) || ownerId == Guid.Empty) throw new ArgumentException("Invalid customer selection.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, actorId, sessionId, token)) return AccountStateResult.Forbidden;
        if (ownerId is { } owner)
        {
            var row = await ReadRowAsync(conn, tx, "SELECT role_name,enabled FROM panel_accounts WHERE account_id=@a FOR UPDATE", token, ("@a", owner.ToString("D")));
            if (row is null) return AccountStateResult.NotFound;
            if ((string?)row[0] != "Reseller" || !Convert.ToBoolean(row[1])) return AccountStateResult.Conflict;
        }
        foreach (var id in ids)
        {
            var row = await ReadRowAsync(conn, tx, "SELECT role_name FROM panel_accounts WHERE account_id=@a FOR UPDATE", token, ("@a", id.ToString("D")));
            if (row is null) return AccountStateResult.NotFound;
            if ((string?)row[0] != "Customer") return AccountStateResult.Conflict;
        }
        var selected = ids.Select(id => id.ToString("D")).ToHashSet();
        var touched = new HashSet<Guid>();
        foreach (var id in ids)
        {
            var tenants = await ColumnAsync(conn, tx, "SELECT tenant_id FROM account_tenants WHERE account_id=@a ORDER BY tenant_id", token, ("@a", id.ToString("D")));
            if (tenants.Count == 0 && !convert) return AccountStateResult.Conflict;
            foreach (var tenantId in tenants)
            {
                if (await ReadRowAsync(conn, tx, "SELECT tenant_id FROM panel_tenants WHERE tenant_id=@t FOR UPDATE", token, ("@t", tenantId)) is null) return AccountStateResult.NotFound;
                // A tenant shared with a customer outside the selection would leak data to the new owner.
                var customers = await ColumnAsync(conn, tx, "SELECT a.account_id FROM account_tenants m JOIN panel_accounts a ON a.account_id=m.account_id WHERE m.tenant_id=@t AND a.role_name='Customer'", token, ("@t", tenantId));
                if (customers.Any(c => !selected.Contains(c))) return AccountStateResult.Conflict;
                var resellers = await ColumnAsync(conn, tx, "SELECT a.account_id FROM account_tenants m JOIN panel_accounts a ON a.account_id=m.account_id WHERE m.tenant_id=@t AND a.role_name='Reseller' ORDER BY a.account_id", token, ("@t", tenantId));
                foreach (var old in resellers.Where(r => ownerId is null || r != ownerId.Value.ToString("D")))
                {
                    await ExecAsync(conn, tx, "DELETE FROM account_tenants WHERE account_id=@a AND tenant_id=@t", token, ("@a", old), ("@t", tenantId));
                    touched.Add(Guid.Parse(old));
                }
                if (ownerId is { } newOwner && !resellers.Contains(newOwner.ToString("D")))
                {
                    if (!await MariaDbResellerLimits.AllowsCustomersAsync(conn, tx, newOwner, 1, token)) return AccountStateResult.Conflict;
                    await ExecAsync(conn, tx, "INSERT INTO account_tenants (account_id,tenant_id) VALUES (@a,@t) ON DUPLICATE KEY UPDATE tenant_id=VALUES(tenant_id)", token, ("@a", newOwner.ToString("D")), ("@t", tenantId));
                    touched.Add(newOwner);
                }
                await AuditAsync(conn, tx, actorId, tenantId, convert ? "customer.convert.tenant" : "customer.owner.move", token);
            }
            if (convert)
            {
                await ExecAsync(conn, tx, "UPDATE panel_accounts SET role_name='Reseller' WHERE account_id=@a AND role_name='Customer'", token, ("@a", id.ToString("D")));
                touched.Add(id);
                await AuditAsync(conn, tx, actorId, id.ToString("D"), "account.role.reseller", token);
            }
            else await AuditAsync(conn, tx, actorId, id.ToString("D"), ownerId is null ? "customer.owner.admin" : "customer.owner.reseller", token);
        }
        // Old sessions of every affected account are revoked explicitly; permissions changed under them.
        foreach (var account in touched.OrderBy(a => a))
        {
            await ExecAsync(conn, tx, "UPDATE panel_sessions SET revoked_utc=UTC_TIMESTAMP(6) WHERE account_id=@a AND revoked_utc IS NULL", token, ("@a", account.ToString("D")));
            await MariaDbTrustedDeviceStore.RevokeAllAsync(conn, tx, account, token);
        }
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    private static async Task<object?[]?> ReadRowAsync(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string Key, object Value)[] args)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
        await using var rows = await cmd.ExecuteReaderAsync(token);
        if (!await rows.ReadAsync(token)) return null;
        var values = new object?[rows.FieldCount];
        for (var i = 0; i < values.Length; i++) values[i] = rows.IsDBNull(i) ? null : rows.GetValue(i);
        return values;
    }

    private static async Task<List<string>> ColumnAsync(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string Key, object Value)[] args)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
        var result = new List<string>();
        await using var rows = await cmd.ExecuteReaderAsync(token);
        while (await rows.ReadAsync(token)) result.Add(rows.GetString(0));
        return result;
    }

    private static async Task ExecAsync(MySqlConnection conn, MySqlTransaction tx, string sql, CancellationToken token, params (string Key, object Value)[] args)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in args) cmd.Parameters.AddWithValue(key, value);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static async Task<bool> AuthorizeAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid sessionId, CancellationToken token)
    {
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

    private static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, Guid actor, string target, string action, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@id,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@correlation)";
        cmd.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("@actor", actor.ToString("D"));
        cmd.Parameters.AddWithValue("@action", action);
        cmd.Parameters.AddWithValue("@target", target);
        cmd.Parameters.AddWithValue("@correlation", Guid.NewGuid().ToString("D"));
        await cmd.ExecuteNonQueryAsync(token);
    }
}
