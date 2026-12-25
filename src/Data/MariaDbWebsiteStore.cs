using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record WebsiteSummary(Guid SiteId, string SiteName, string ServerId, string Hostname, int Port, string JobState, bool LeaseExpired, DateTime CreatedUtc, DateTime? DeprovisionedUtc, Guid? SubscriptionId = null);
public sealed record WebsiteServer(string ServerId, bool Enabled);
public sealed record WebsiteRuntimeOption(string Kind, string Version);
public sealed record WebsiteOperation(Guid OperationId, string Kind, string State, DateTime CreatedUtc, bool LeaseExpired);
public sealed record WebsiteDomain(Guid DomainId, string Hostname, string Kind, string BindingState, DateTime CreatedUtc);
public sealed record WebsiteHostingSettings(string DocumentRoot, string RuntimeKind, string? RuntimeVersion, int CpuLimitPercent, int PrivateMemoryMb, DateTime UpdatedUtc);

public sealed class MariaDbWebsiteStore(string connectionString)
{
    public async Task<IReadOnlyList<WebsiteSummary>?> ListAsync(Guid accountId, Guid sessionId, string tenantId, CancellationToken token = default)
    {
        if (!ValidId(tenantId)) throw new ArgumentException("Invalid tenant.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT w.site_id,w.site_name,w.server_id,d.hostname,j.port,j.state,(j.state='leased' AND (j.lease_until_utc IS NULL OR j.lease_until_utc<=UTC_TIMESTAMP(6))),w.created_utc,w.deprovisioned_utc,w.subscription_id FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.tenant_id=w.tenant_id AND j.server_id=w.server_id JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary' WHERE w.tenant_id=@tenant ORDER BY w.created_utc DESC,w.site_id DESC LIMIT 200";
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        var result = new List<WebsiteSummary>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetString(5), reader.GetBoolean(6), DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc), reader.IsDBNull(8) ? null : DateTime.SpecifyKind(reader.GetDateTime(8), DateTimeKind.Utc), reader.IsDBNull(9) ? null : Guid.Parse(reader.GetString(9))));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<IReadOnlyList<WebsiteServer>?> ListServersAsync(Guid accountId, Guid sessionId, string tenantId, CancellationToken token = default)
    {
        if (!ValidId(tenantId)) throw new ArgumentException("Invalid tenant.");
        await using var conn = MariaDbConnections.Create(connectionString);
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

    public async Task<IReadOnlyList<WebsiteDomain>?> ListDomainsAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        if (await LockPrimaryAsync(conn, tx, tenantId, siteId, token) is null) throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT domain_id,hostname,domain_kind,created_utc FROM hosting_domains WHERE site_id=@site ORDER BY domain_kind='primary' DESC,hostname LIMIT 201";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var result = new List<WebsiteDomain>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
            {
                var kind = reader.GetString(2);
                result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), kind, kind == "primary" ? "seeWebsiteJob" : "pending", DateTime.SpecifyKind(reader.GetDateTime(3), DateTimeKind.Utc)));
            }
        await tx.CommitAsync(token);
        return result;
    }

    // Reservations only: no DNS writes, IIS changes, or proof of domain ownership.
    // Subdomains in this catalog refer to the same website, not isolated sites.
    public async Task<(AccountStateResult Result, Guid DomainId)> ReserveDomainAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, string? hostname, string? kind, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || kind is not ("alias" or "subdomain") ||
            SiteValidator.Validate(new SiteRequest("domain", hostname, 80)).Count != 0)
            throw new ArgumentException("Invalid domain reservation.");
        var host = hostname!.ToLowerInvariant();
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return (AccountStateResult.Forbidden, Guid.Empty);
        var primary = await LockPrimaryAsync(conn, tx, tenantId, siteId, token);
        if (primary is null) return (AccountStateResult.NotFound, Guid.Empty);
        var domainQuota = await MariaDbHostingQuota.LockSiteQuotaAsync(conn, tx, tenantId, siteId, token);
        if (domainQuota is not null && !await MariaDbHostingQuota.CanAddDomainAsync(conn, tx, siteId, domainQuota, token))
            return (AccountStateResult.Conflict, Guid.Empty);
        if (!await MariaDbResellerLimits.AllowsAsync(conn, tx, tenantId, ResellerResource.Domains, accountId, token))
            return (AccountStateResult.Conflict, Guid.Empty);
        if (string.Equals(primary, host, StringComparison.OrdinalIgnoreCase) ||
            (kind == "subdomain" && !host.EndsWith("." + primary.ToLowerInvariant(), StringComparison.Ordinal)))
            throw new ArgumentException("Invalid hostname for selected website.");
        await using var count = conn.CreateCommand();
        count.Transaction = tx;
        count.CommandText = "SELECT COUNT(*) FROM hosting_domains WHERE site_id=@site";
        count.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (Convert.ToInt64(await count.ExecuteScalarAsync(token)) >= 201) return (AccountStateResult.Conflict, Guid.Empty);
        var id = Guid.NewGuid();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO hosting_domains (domain_id,site_id,hostname,domain_kind,created_utc) VALUES (@id,@site,@host,@kind,UTC_TIMESTAMP(6))";
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@host", host);
        cmd.Parameters.AddWithValue("@kind", kind);
        try { await cmd.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,'domain.reserve',@domain,'success',@site)";
        audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", accountId.ToString("D"));
        audit.Parameters.AddWithValue("@domain", id.ToString("D"));
        audit.Parameters.AddWithValue("@site", siteId.ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    // Removes one reserved alias or subdomain from the catalog. Reservations never create IIS bindings, DNS records
    // or certificates (see ReserveDomainAsync), so there is nothing to clean up on the server. The primary domain
    // is the website's identity and can only go away with the website itself (subscription removal).
    public async Task<AccountStateResult> RemoveDomainAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid domainId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || domainId == Guid.Empty) throw new ArgumentException("Invalid domain.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return AccountStateResult.Forbidden;
        if (await LockPrimaryAsync(conn, tx, tenantId, siteId, token) is null) return AccountStateResult.NotFound;
        await using var find = conn.CreateCommand();
        find.Transaction = tx;
        find.CommandText = "SELECT domain_kind FROM hosting_domains WHERE domain_id=@id AND site_id=@site FOR UPDATE";
        find.Parameters.AddWithValue("@id", domainId.ToString("D"));
        find.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await find.ExecuteScalarAsync(token) is not string kind) return AccountStateResult.NotFound;
        if (kind == "primary") return AccountStateResult.Conflict;
        await using var delete = conn.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = "DELETE FROM hosting_domains WHERE domain_id=@id AND site_id=@site AND domain_kind<>'primary'";
        delete.Parameters.AddWithValue("@id", domainId.ToString("D"));
        delete.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await delete.ExecuteNonQueryAsync(token) != 1) return AccountStateResult.Conflict;
        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,'domain.remove',@domain,'success',@site)";
        audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", accountId.ToString("D"));
        audit.Parameters.AddWithValue("@domain", domainId.ToString("D"));
        audit.Parameters.AddWithValue("@site", siteId.ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    private static async Task<string?> LockPrimaryAsync(MySqlConnection conn, MySqlTransaction tx, string tenantId, Guid siteId, CancellationToken token)
    {
        await using var site = conn.CreateCommand();
        site.Transaction = tx;
        site.CommandText = "SELECT site_id FROM hosting_websites WHERE site_id=@site AND tenant_id=@tenant FOR UPDATE";
        site.Parameters.AddWithValue("@site", siteId.ToString("D"));
        site.Parameters.AddWithValue("@tenant", tenantId);
        if (await site.ExecuteScalarAsync(token) is null) return null;
        await using var primary = conn.CreateCommand();
        primary.Transaction = tx;
        primary.CommandText = "SELECT hostname FROM hosting_domains WHERE site_id=@site AND domain_kind='primary' FOR UPDATE";
        primary.Parameters.AddWithValue("@site", siteId.ToString("D"));
        return await primary.ExecuteScalarAsync(token) as string;
    }

    public async Task<IReadOnlyList<WebsiteOperation>?> ListOperationsAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        if (await LockPrimaryAsync(conn, tx, tenantId, siteId, token) is null) throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT operation_id,operation_kind,state,created_utc,(state='leased' AND (lease_until_utc IS NULL OR lease_until_utc<=UTC_TIMESTAMP(6))) FROM website_operations WHERE site_id=@site ORDER BY created_utc DESC,operation_id DESC LIMIT 100";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var result = new List<WebsiteOperation>();
        await using (var r = await cmd.ExecuteReaderAsync(token))
            while (await r.ReadAsync(token)) result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),DateTime.SpecifyKind(r.GetDateTime(3),DateTimeKind.Utc),r.GetBoolean(4)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<(AccountStateResult Result, Guid OperationId)> QueueOperationAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, string? kind, string key, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || kind is not ("start" or "stop" or "restart" or "removeIis") || !ValidId(key) || key.Length < 8)
            throw new ArgumentException("Invalid operation.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return (AccountStateResult.Forbidden, Guid.Empty);
        if (await LockPrimaryAsync(conn, tx, tenantId, siteId, token) is null) return (AccountStateResult.NotFound, Guid.Empty);
        await using var prior = conn.CreateCommand();
        prior.Transaction = tx;
        prior.CommandText = "SELECT operation_id,operation_kind,actor_id FROM website_operations WHERE site_id=@site AND idempotency_key=@key";
        prior.Parameters.AddWithValue("@site",siteId.ToString("D"));
        prior.Parameters.AddWithValue("@key",key);
        await using (var r = await prior.ExecuteReaderAsync(token))
            if (await r.ReadAsync(token))
                return r.GetString(1)==kind && r.GetString(2)==accountId.ToString("D")
                    ? (AccountStateResult.Success,Guid.Parse(r.GetString(0))) : (AccountStateResult.Conflict,Guid.Empty);
        await using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT j.job_id FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.tenant_id=w.tenant_id AND j.server_id=w.server_id JOIN hosting_servers s ON s.server_id=w.server_id JOIN tenant_servers t ON t.server_id=w.server_id AND t.tenant_id=w.tenant_id WHERE w.site_id=@site AND w.tenant_id=@tenant AND w.deprovisioned_utc IS NULL AND j.state='succeeded' AND s.platform='windows' AND s.enabled=1 FOR UPDATE";
        check.Parameters.AddWithValue("@site",siteId.ToString("D"));
        check.Parameters.AddWithValue("@tenant",tenantId);
        if (await check.ExecuteScalarAsync(token) is null) return (AccountStateResult.Conflict,Guid.Empty);
        var id=Guid.NewGuid();
        await using var insert=conn.CreateCommand();
        insert.Transaction=tx;
        insert.CommandText="INSERT INTO website_operations (operation_id,site_id,actor_id,operation_kind,state,idempotency_key,created_utc) VALUES (@id,@site,@actor,@kind,'queued',@key,UTC_TIMESTAMP(6))";
        insert.Parameters.AddWithValue("@id",id.ToString("D"));
        insert.Parameters.AddWithValue("@site",siteId.ToString("D"));
        insert.Parameters.AddWithValue("@actor",accountId.ToString("D"));
        insert.Parameters.AddWithValue("@kind",kind);
        insert.Parameters.AddWithValue("@key",key);
        try { await insert.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number==1062) { return (AccountStateResult.Conflict,Guid.Empty); }
        await using var audit=conn.CreateCommand();
        audit.Transaction=tx;
        audit.CommandText="INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,@action,@site,'success',@operation)";
        audit.Parameters.AddWithValue("@event",Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor",accountId.ToString("D"));
        audit.Parameters.AddWithValue("@action", kind == "removeIis" ? "website.deprovision.requested" : "website."+kind+".requested");
        audit.Parameters.AddWithValue("@site",siteId.ToString("D"));
        audit.Parameters.AddWithValue("@operation",id.ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success,id);
    }

    public async Task<IReadOnlyList<WebsiteRuntimeOption>?> ListRuntimeOptionsAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        if (await LockPrimaryAsync(conn, tx, tenantId, siteId, token) is null) throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT r.runtime_kind,r.runtime_version FROM hosting_websites w JOIN server_runtime_catalog r ON r.server_id=w.server_id AND r.enabled=1 WHERE w.site_id=@site AND w.tenant_id=@tenant ORDER BY r.runtime_kind,r.runtime_version";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@tenant", tenantId);
        var result = new List<WebsiteRuntimeOption> { new("static", "") };
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) result.Add(new(reader.GetString(0), reader.GetString(1)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<WebsiteHostingSettings?> GetSettingsAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return null;
        if (await LockPrimaryAsync(conn, tx, tenantId, siteId, token) is null) throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT document_root,runtime_kind,runtime_version,cpu_limit_percent,private_memory_mb,updated_utc FROM website_hosting_settings WHERE site_id=@site";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new InvalidOperationException("Missing hosting settings.");
        var result = new WebsiteHostingSettings(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt32(3), checked((int)reader.GetUInt32(4)), DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<(AccountStateResult Result, Guid OperationId)> UpdateSettingsAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, WebsiteHostingSettings settings, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!ValidId(tenantId) || siteId == Guid.Empty || !ValidDocumentRoot(settings.DocumentRoot) ||
            !ValidRuntime(settings.RuntimeKind, settings.RuntimeVersion) || settings.CpuLimitPercent is < 0 or > 100 ||
            (settings.PrivateMemoryMb != 0 && settings.PrivateMemoryMb is < 128 or > 32768))
            throw new ArgumentException("Invalid hosting settings.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, token)) return (AccountStateResult.Forbidden, Guid.Empty);
        if (await LockPrimaryAsync(conn, tx, tenantId, siteId, token) is null) return (AccountStateResult.NotFound, Guid.Empty);
        var hostingQuota = await MariaDbHostingQuota.LockSiteQuotaAsync(conn, tx, tenantId, siteId, token);
        if (hostingQuota is not null)
        {
            if (settings.CpuLimitPercent > hostingQuota.CpuLimitPercent ||
                (hostingQuota.PrivateMemoryMb != 0 && settings.PrivateMemoryMb > hostingQuota.PrivateMemoryMb) ||
                (settings.RuntimeKind == "php" && !hostingQuota.AllowPhp) ||
                (settings.RuntimeKind is "aspnet48" or "aspnetcore" && !hostingQuota.AllowAspnet))
                return (AccountStateResult.Conflict, Guid.Empty);
        }

        await using var ready = conn.CreateCommand();
        ready.Transaction = tx;
        ready.CommandText = "SELECT w.server_id FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.tenant_id=w.tenant_id AND j.server_id=w.server_id JOIN hosting_servers s ON s.server_id=w.server_id JOIN tenant_servers t ON t.server_id=w.server_id AND t.tenant_id=w.tenant_id WHERE w.site_id=@site AND w.tenant_id=@tenant AND w.deprovisioned_utc IS NULL AND j.state='succeeded' AND s.platform='windows' AND s.enabled=1 FOR UPDATE";
        ready.Parameters.AddWithValue("@site", siteId.ToString("D"));
        ready.Parameters.AddWithValue("@tenant", tenantId);
        var runtimeServer = await ready.ExecuteScalarAsync(token) as string;
        if (runtimeServer is null) return (AccountStateResult.Conflict, Guid.Empty);
        if (!await MariaDbServerRuntimeStore.AvailableAsync(conn, tx, runtimeServer, settings.RuntimeKind, settings.RuntimeVersion, token))
            return (AccountStateResult.Conflict, Guid.Empty);

        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE website_hosting_settings SET document_root=@root,runtime_kind=@runtime,runtime_version=@version,cpu_limit_percent=@cpu,private_memory_mb=@memory,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site";
        update.Parameters.AddWithValue("@root", settings.DocumentRoot);
        update.Parameters.AddWithValue("@runtime", settings.RuntimeKind);
        update.Parameters.AddWithValue("@version", (object?)settings.RuntimeVersion ?? DBNull.Value);
        update.Parameters.AddWithValue("@cpu", settings.CpuLimitPercent);
        update.Parameters.AddWithValue("@memory", settings.PrivateMemoryMb);
        update.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await update.ExecuteNonQueryAsync(token) != 1) throw new InvalidOperationException("Missing hosting settings.");

        var operationId = Guid.NewGuid();
        await using var operation = conn.CreateCommand();
        operation.Transaction = tx;
        operation.CommandText = "INSERT INTO website_operations (operation_id,site_id,actor_id,operation_kind,state,idempotency_key,created_utc) VALUES (@id,@site,@actor,'applySettings','queued',@key,UTC_TIMESTAMP(6))";
        operation.Parameters.AddWithValue("@id", operationId.ToString("D"));
        operation.Parameters.AddWithValue("@site", siteId.ToString("D"));
        operation.Parameters.AddWithValue("@actor", accountId.ToString("D"));
        operation.Parameters.AddWithValue("@key", "settings-" + operationId.ToString("N"));
        try { await operation.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }

        await using var audit = conn.CreateCommand();
        audit.Transaction = tx;
        audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,'website.settings.requested',@site,'success',@operation)";
        audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
        audit.Parameters.AddWithValue("@actor", accountId.ToString("D"));
        audit.Parameters.AddWithValue("@site", siteId.ToString("D"));
        audit.Parameters.AddWithValue("@operation", operationId.ToString("D"));
        await audit.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, operationId);
    }

    private static bool ValidDocumentRoot(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 240 || Path.IsPathRooted(value) || value.Contains('\\')) return false;
        if (value == ".") return true;
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length is >= 1 and <= 8 && parts.All(p => p is not ("." or "..") && p.Length <= 63 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));
    }

    private static bool ValidRuntime(string kind, string? version)
    {
        if (kind is "static" or "aspnet48" or "aspnetcore") return version is null;
        if (kind != "php" || string.IsNullOrWhiteSpace(version) || version.Length > 16 || version[0] == '.' || version[^1] == '.') return false;
        var parts = version.Split('.');
        return parts.Length is 2 or 3 && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit));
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
