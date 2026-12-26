using System.Text;
using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record FileOperationSummary(Guid OperationId, string Kind, string RelativePath, string? DestinationPath, string State, DateTime CreatedUtc, string? ErrorCode);
public sealed record TransferAccessSummary(Guid AccessId, string Protocol, string LoginName, int? ListenPort, bool Enabled, bool HasSshKey, DateTime UpdatedUtc,
    string HomeDir = "", string Permission = "readwrite", DateTime? CreatedUtc = null, bool PasswordPending = false, bool PasswordIssued = false, bool Removing = false);
public sealed record HttpRuleSummary(Guid RuleId, string Kind, string SourcePath, string TargetValue, int? StatusCode, bool Enabled);
public sealed record ScheduledTaskSummary(Guid TaskId, string Name, string ActionKind, string ActionValue, string ScheduleKind, string ScheduleValue, bool Enabled,
    bool NotifyOnFailure = false, string? NotifyEmail = null, DateTime? LastRunUtc = null, string? LastStatus = null, int? LastExitCode = null);

public sealed partial class MariaDbSiteServicesStore(string connectionString)
{
    public async Task<(AccountStateResult Result, Guid OperationId)> QueueFileOperationAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId,
        string? kind, string? relativePath, string? destinationPath, string? contentBase64, CancellationToken token = default)
    {
        var extended = FileOperationLimits.IsExtended(kind);
        var needsDestination = kind is "rename" or "copy" or "compress" or "extract";
        if (!ValidId(tenantId) || siteId == Guid.Empty ||
            (!extended && kind is not ("list" or "read" or "write" or "delete" or "mkdir" or "rename")) ||
            !ValidRelativePath(relativePath) || (relativePath == "." && kind != "list") ||
            (needsDestination ? !ValidRelativePath(destinationPath) || destinationPath == "." : destinationPath is not null) ||
            (extended && (!relativePath!.Split('/').All(FileOperationLimits.IsSafeSegment) ||
                (needsDestination && !destinationPath!.Split('/').All(FileOperationLimits.IsSafeSegment)))) ||
            (kind == "compress" && !destinationPath!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ||
            (kind == "extract" && !relativePath!.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Invalid file operation.");
        byte[]? payload = null;
        if (kind is "write" or "upload")
        {
            if (contentBase64 is null || contentBase64.Length > 1_500_000) throw new ArgumentException("Invalid file payload.");
            try { payload = Convert.FromBase64String(contentBase64); }
            catch (FormatException) { throw new ArgumentException("Invalid file payload."); }
            if (payload.Length > FileOperationLimits.TransferBytes) throw new ArgumentException("File payload exceeds 1 MiB.");
        }
        else if (contentBase64 is not null) throw new ArgumentException("Unexpected file payload.");

        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var server = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (server.Result != AccountStateResult.Success) return (server.Result, Guid.Empty);
        ulong? additionalBytes = kind switch
        {
            "write" or "upload" => (ulong)payload!.Length,
            "compress" => FileOperationLimits.ArchiveBytes,
            "copy" or "extract" => FileOperationLimits.TreeBytes,
            _ => null
        };
        if (additionalBytes is ulong bytes)
        {
            var quota=await MariaDbHostingQuota.LockSiteQuotaAsync(conn,tx,tenantId,siteId,token);
            if(quota is not null&&(!await MariaDbHostingQuota.WithinMeasuredResourceLimitsAsync(conn,tx,quota,token)||
                !await MariaDbHostingQuota.CanWriteBytesAsync(conn,tx,quota,bytes,token)))
                return(AccountStateResult.Conflict,Guid.Empty);
        }

        var id = Guid.NewGuid();
        await using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = @"INSERT INTO website_file_operations
(operation_id,site_id,actor_id,operation_kind,relative_path,destination_path,content_payload,state,created_utc)
VALUES (@id,@site,@actor,@kind,@path,@destination,@content,'queued',UTC_TIMESTAMP(6))";
        insert.Parameters.AddWithValue("@id", id.ToString("D"));
        insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
        insert.Parameters.AddWithValue("@actor", accountId.ToString("D"));
        insert.Parameters.AddWithValue("@kind", kind);
        insert.Parameters.AddWithValue("@path", relativePath);
        insert.Parameters.AddWithValue("@destination", (object?)destinationPath ?? DBNull.Value);
        insert.Parameters.AddWithValue("@content", (object?)payload ?? DBNull.Value);
        await insert.ExecuteNonQueryAsync(token);
        await AuditAsync(conn, tx, accountId, "file." + kind + ".requested", siteId.ToString("D"), id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    public async Task<IReadOnlyList<FileOperationSummary>?> ListFileOperationsAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result == AccountStateResult.Forbidden ? null : throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT operation_id,operation_kind,relative_path,destination_path,state,created_utc,error_code FROM website_file_operations WHERE site_id=@site AND operation_kind NOT IN ('logs-list','logs-read') ORDER BY created_utc DESC,operation_id DESC LIMIT 100";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var result = new List<FileOperationSummary>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetString(4),
                    DateTime.SpecifyKind(reader.GetDateTime(5), DateTimeKind.Utc), reader.IsDBNull(6) ? null : reader.GetString(6)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<(AccountStateResult Result, string? ResultBase64)> ReadFileOperationResultAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid operationId, CancellationToken token = default)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Invalid file operation.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, null);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT state,result_payload FROM website_file_operations WHERE operation_id=@id AND site_id=@site";
        cmd.Parameters.AddWithValue("@id", operationId.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return (AccountStateResult.NotFound, null);
        if (reader.GetString(0) != "succeeded") return (AccountStateResult.Conflict, null);
        if (reader.IsDBNull(1)) return (AccountStateResult.Success, null);
        var bytes = (byte[])reader.GetValue(1);
        return (AccountStateResult.Success, Convert.ToBase64String(bytes));
    }

    public async Task<(AccountStateResult Result, Guid AccessId)> SetTransferAccessAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId,
        string? protocol, string? loginName, string? sshPublicKey, int? listenPort, bool enabled, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || protocol is not ("sftp" or "ftp") || !ValidLogin(loginName))
            throw new ArgumentException("Invalid transfer access.");
        if (protocol == "sftp" && enabled && !ValidSshPublicKey(sshPublicKey)) throw new ArgumentException("SFTP requires a valid SSH public key.");
        if (protocol == "sftp" && listenPort is not null) throw new ArgumentException("SFTP port is server-managed.");
        if (protocol == "ftp" && (sshPublicKey is not null || listenPort is < 20000 or > 29999)) throw new ArgumentException("FTP requires a dedicated port 20000-29999.");

        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, Guid.Empty);

        var transferQuota = await MariaDbHostingQuota.LockSiteQuotaAsync(conn, tx, tenantId, siteId, token);
        Guid id;
        var creatingTransfer = false;
        await using (var existing = conn.CreateCommand())
        {
            existing.Transaction = tx;
            // A site may now hold several FTPS accounts: the legacy call addresses one of them by login and
            // may only create the very first one (further accounts go through the FTP account API).
            existing.CommandText = "SELECT access_id,login_name FROM website_transfer_access WHERE site_id=@site AND protocol=@protocol AND removal_requested_utc IS NULL" + (protocol == "ftp" ? " AND login_name=@login" : "") + " FOR UPDATE";
            existing.Parameters.AddWithValue("@site", siteId.ToString("D"));
            existing.Parameters.AddWithValue("@protocol", protocol);
            existing.Parameters.AddWithValue("@login", loginName);
            await using var reader = await existing.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
            {
                if (!string.Equals(reader.GetString(1), loginName, StringComparison.OrdinalIgnoreCase))
                    return (AccountStateResult.Conflict, Guid.Empty);
                id = Guid.Parse(reader.GetString(0));
            }
            else { id = Guid.NewGuid(); creatingTransfer = true; }
        }
        if (creatingTransfer && protocol == "ftp")
        {
            await using var any = conn.CreateCommand();
            any.Transaction = tx;
            any.CommandText = "SELECT COUNT(*) FROM website_transfer_access WHERE site_id=@site AND protocol='ftp'";
            any.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (Convert.ToInt64(await any.ExecuteScalarAsync(token)) > 0) return (AccountStateResult.Conflict, Guid.Empty);
        }
        if (creatingTransfer && transferQuota is not null &&
            !await MariaDbHostingQuota.CanAddTransferAccountAsync(conn, tx, siteId, transferQuota, token))
            return (AccountStateResult.Conflict, Guid.Empty);
        if (creatingTransfer && !await MariaDbResellerLimits.AllowsAsync(conn, tx, tenantId, ResellerResource.TransferAccounts, accountId, token))
            return (AccountStateResult.Conflict, Guid.Empty);
        if (protocol == "ftp")
        {
            await using var portCheck = conn.CreateCommand();
            portCheck.Transaction = tx;
            portCheck.CommandText = @"SELECT a.access_id
FROM website_transfer_access a
JOIN hosting_websites w ON w.site_id=a.site_id
WHERE a.protocol='ftp' AND a.listen_port=@port AND w.server_id=@server AND a.access_id<>@access
LIMIT 1 FOR UPDATE";
            portCheck.Parameters.AddWithValue("@port", listenPort!.Value);
            portCheck.Parameters.AddWithValue("@server", auth.ServerId);
            portCheck.Parameters.AddWithValue("@access", id.ToString("D"));
            if (await portCheck.ExecuteScalarAsync(token) is not null) return (AccountStateResult.Conflict, Guid.Empty);
        }
        await using var upsert = conn.CreateCommand();
        upsert.Transaction = tx;
        upsert.CommandText = @"INSERT INTO website_transfer_access
(access_id,site_id,protocol,login_name,ssh_public_key,listen_port,enabled,password_pending,created_utc,updated_utc)
VALUES (@id,@site,@protocol,@login,@key,@port,@enabled,@pending,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE login_name=VALUES(login_name),ssh_public_key=VALUES(ssh_public_key),listen_port=VALUES(listen_port),enabled=VALUES(enabled),password_pending=VALUES(password_pending),updated_utc=UTC_TIMESTAMP(6)";
        upsert.Parameters.AddWithValue("@pending", protocol == "ftp" && enabled);
        upsert.Parameters.AddWithValue("@id", id.ToString("D"));
        upsert.Parameters.AddWithValue("@site", siteId.ToString("D"));
        upsert.Parameters.AddWithValue("@protocol", protocol);
        upsert.Parameters.AddWithValue("@login", loginName);
        upsert.Parameters.AddWithValue("@key", (object?)sshPublicKey ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@port", (object?)listenPort ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@enabled", enabled);
        try { await upsert.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        if (!await QueueSiteSyncAsync(conn, tx, accountId, siteId, "syncTransfer", token))
            return (AccountStateResult.Conflict, Guid.Empty);
        await AuditAsync(conn, tx, accountId, "transfer." + protocol + ".update", siteId.ToString("D"), id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    public async Task<IReadOnlyList<TransferAccessSummary>?> ListTransferAccessAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result == AccountStateResult.Forbidden ? null : throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT access_id,protocol,login_name,listen_port,enabled,ssh_public_key IS NOT NULL,updated_utc,home_dir,permission,created_utc,password_pending,password_issued_utc IS NOT NULL,removal_requested_utc IS NOT NULL FROM website_transfer_access WHERE site_id=@site ORDER BY protocol,created_utc,login_name";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var result = new List<TransferAccessSummary>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.GetBoolean(4), reader.GetBoolean(5), DateTime.SpecifyKind(reader.GetDateTime(6), DateTimeKind.Utc),
                    reader.GetString(7), reader.GetString(8), DateTime.SpecifyKind(reader.GetDateTime(9), DateTimeKind.Utc), reader.GetBoolean(10), reader.GetBoolean(11), reader.GetBoolean(12)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<(AccountStateResult Result, Guid RuleId)> AddHttpRuleAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId,
        string? kind, string? sourcePath, string? targetValue, int? statusCode, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || kind is not ("redirect" or "errorPage") || !ValidWebPath(sourcePath))
            throw new ArgumentException("Invalid HTTP rule.");
        if (kind == "redirect")
        {
            if (statusCode is not (301 or 302 or 307) || !ValidRedirectTarget(targetValue)) throw new ArgumentException("Invalid redirect.");
        }
        else
        {
            if (statusCode is < 400 or > 599 || !ValidRelativePath(targetValue)) throw new ArgumentException("Invalid error page.");
        }
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, Guid.Empty);
        var id = Guid.NewGuid();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO website_http_rules (rule_id,site_id,rule_kind,source_path,target_value,status_code,enabled,created_utc,updated_utc) VALUES (@id,@site,@kind,@source,@target,@status,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@kind", kind);
        cmd.Parameters.AddWithValue("@source", sourcePath);
        cmd.Parameters.AddWithValue("@target", targetValue);
        cmd.Parameters.AddWithValue("@status", statusCode);
        await cmd.ExecuteNonQueryAsync(token);
        if (!await QueueSiteSyncAsync(conn, tx, accountId, siteId, "applyWebRules", token)) return (AccountStateResult.Conflict, Guid.Empty);
        await AuditAsync(conn, tx, accountId, "website." + kind + ".create", siteId.ToString("D"), id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    // HTTPS redirect is one reserved rule row (kind httpsRedirect) in the existing rule pipeline: no new table.
    public async Task<bool?> GetHttpsRedirectAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result == AccountStateResult.Forbidden ? null : throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM website_http_rules WHERE site_id=@site AND rule_kind='httpsRedirect' AND enabled=1)";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var on = Convert.ToInt64(await cmd.ExecuteScalarAsync(token)) == 1;
        await tx.CommitAsync(token);
        return on;
    }

    // Enabling needs a certificate that was really issued and is still valid; otherwise visitors would be sent to a broken HTTPS site.
    public async Task<AccountStateResult> SetHttpsRedirectAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, bool enabled, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid website.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        if (enabled)
        {
            await using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT EXISTS (SELECT 1 FROM website_ssl_orders WHERE site_id=@site AND state='issued' AND not_after_utc>UTC_TIMESTAMP(6))";
            check.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (Convert.ToInt64(await check.ExecuteScalarAsync(token)) != 1) return AccountStateResult.Conflict;
        }
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE website_http_rules SET enabled=@enabled,updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site AND rule_kind='httpsRedirect'";
        update.Parameters.AddWithValue("@enabled", enabled);
        update.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var changed = await update.ExecuteNonQueryAsync(token);
        if (changed == 0 && enabled)
        {
            await using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO website_http_rules (rule_id,site_id,rule_kind,source_path,target_value,status_code,enabled,created_utc,updated_utc) VALUES (@id,@site,'httpsRedirect','/','https',301,1,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@id", Guid.NewGuid().ToString("D"));
            insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await insert.ExecuteNonQueryAsync(token);
        }
        else if (changed == 0) { await tx.CommitAsync(token); return AccountStateResult.Success; }
        if (!await QueueSiteSyncAsync(conn, tx, accountId, siteId, "applyWebRules", token)) return AccountStateResult.Conflict;
        await AuditAsync(conn, tx, accountId, enabled ? "website.https-redirect.enable" : "website.https-redirect.disable", siteId.ToString("D"), siteId, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    public async Task<IReadOnlyList<HttpRuleSummary>?> ListHttpRulesAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result == AccountStateResult.Forbidden ? null : throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT rule_id,rule_kind,source_path,target_value,status_code,enabled FROM website_http_rules WHERE site_id=@site ORDER BY created_utc,rule_id";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var result = new List<HttpRuleSummary>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.GetBoolean(5)));
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<(AccountStateResult Result, Guid TaskId)> AddScheduledTaskAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId,
        string? name, string? actionKind, string? actionValue, string? scheduleKind, string? scheduleValue, bool enabled, CancellationToken token = default,
        bool notifyOnFailure = false, string? notifyEmail = null, bool extendedSchedules = false)
    {
        notifyEmail = string.IsNullOrWhiteSpace(notifyEmail) ? null : notifyEmail.Trim();
        if (!ValidId(tenantId) || siteId == Guid.Empty || string.IsNullOrWhiteSpace(name) || name.Length > 96 ||
            actionKind is not ("httpGet" or "phpScript") || !ValidAction(actionKind, actionValue) ||
            !ScheduledTaskRules.ValidSchedule(scheduleKind, scheduleValue, extendedSchedules) ||
            !ScheduledTaskRules.ValidNotifyEmail(notifyEmail) || (notifyOnFailure && notifyEmail is null))
            throw new ArgumentException("Invalid scheduled task.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, Guid.Empty);
        var taskQuota = await MariaDbHostingQuota.LockSiteQuotaAsync(conn, tx, tenantId, siteId, token);
        if (taskQuota is not null && !await MariaDbHostingQuota.CanAddScheduledTaskAsync(conn, tx, siteId, taskQuota, token))
            return (AccountStateResult.Conflict, Guid.Empty);
        var id = Guid.NewGuid();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO website_scheduled_tasks (task_id,site_id,task_name,action_kind,action_value,schedule_kind,schedule_value,enabled,notify_on_failure,notify_email,created_utc,updated_utc) VALUES (@id,@site,@name,@kind,@value,@scheduleKind,@scheduleValue,@enabled,@notify,@notifyEmail,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))";
        cmd.Parameters.AddWithValue("@notify", notifyOnFailure);
        cmd.Parameters.AddWithValue("@notifyEmail", (object?)notifyEmail ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@name", name.Trim());
        cmd.Parameters.AddWithValue("@kind", actionKind);
        cmd.Parameters.AddWithValue("@value", actionValue);
        cmd.Parameters.AddWithValue("@scheduleKind", scheduleKind);
        cmd.Parameters.AddWithValue("@scheduleValue", scheduleValue);
        cmd.Parameters.AddWithValue("@enabled", enabled);
        try { await cmd.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return (AccountStateResult.Conflict, Guid.Empty); }
        if (!await QueueSiteSyncAsync(conn, tx, accountId, siteId, "syncTasks", token))
            return (AccountStateResult.Conflict, Guid.Empty);
        await AuditAsync(conn, tx, accountId, "website.task.create", siteId.ToString("D"), id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    public async Task<IReadOnlyList<ScheduledTaskSummary>?> ListScheduledTasksAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result == AccountStateResult.Forbidden ? null : throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT task_id,task_name,action_kind,action_value,schedule_kind,schedule_value,enabled,notify_on_failure,notify_email,last_run_utc,last_status,last_exit_code FROM website_scheduled_tasks WHERE site_id=@site ORDER BY task_name";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var result = new List<ScheduledTaskSummary>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                result.Add(new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5), reader.GetBoolean(6),
                    reader.GetBoolean(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : DateTime.SpecifyKind(reader.GetDateTime(9), DateTimeKind.Utc),
                    reader.IsDBNull(10) ? null : reader.GetString(10), reader.IsDBNull(11) ? null : reader.GetInt32(11)));
        await tx.CommitAsync(token);
        return result;
    }

    private static async Task<(AccountStateResult Result, string? ServerId)> AuthorizeSiteAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token, bool sessionMayHaveExpired = false)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || accountId == Guid.Empty || sessionId == Guid.Empty) return (AccountStateResult.Forbidden, null);
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@account AND enabled=1 FOR UPDATE";
        account.Parameters.AddWithValue("@account", accountId.ToString("D"));
        var role = await account.ExecuteScalarAsync(token) as string;
        if (role is not ("Admin" or "Reseller" or "Customer")) return (AccountStateResult.Forbidden, null);
        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@account AND session_id=@session AND revoked_utc IS NULL AND (expires_utc>UTC_TIMESTAMP(6) OR @lapsed=1) FOR UPDATE";
        session.Parameters.AddWithValue("@lapsed", sessionMayHaveExpired);
        session.Parameters.AddWithValue("@account", accountId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        if (await session.ExecuteScalarAsync(token) is null) return (AccountStateResult.Forbidden, null);
        if (role != "Admin")
        {
            await using var membership = conn.CreateCommand();
            membership.Transaction = tx;
            membership.CommandText = "SELECT tenant_id FROM account_tenants WHERE account_id=@account AND tenant_id=@tenant FOR UPDATE";
            membership.Parameters.AddWithValue("@account", accountId.ToString("D"));
            membership.Parameters.AddWithValue("@tenant", tenantId);
            if (await membership.ExecuteScalarAsync(token) is null) return (AccountStateResult.Forbidden, null);
        }
        await using var site = conn.CreateCommand();
        site.Transaction = tx;
        site.CommandText = @"SELECT w.server_id FROM hosting_websites w
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
JOIN hosting_servers s ON s.server_id=w.server_id AND s.platform='windows' AND s.enabled=1
JOIN tenant_servers t ON t.tenant_id=w.tenant_id AND t.server_id=w.server_id
WHERE w.site_id=@site AND w.tenant_id=@tenant FOR UPDATE";
        site.Parameters.AddWithValue("@site", siteId.ToString("D"));
        site.Parameters.AddWithValue("@tenant", tenantId);
        var server = await site.ExecuteScalarAsync(token) as string;
        return server is null ? (AccountStateResult.NotFound, null) : (AccountStateResult.Success, server);
    }

    private static async Task<bool> QueueSiteSyncAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, Guid siteId, string kind, CancellationToken token)
    {
        var id = Guid.NewGuid();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO website_operations (operation_id,site_id,actor_id,operation_kind,state,idempotency_key,created_utc) VALUES (@id,@site,@actor,@kind,'queued',@key,UTC_TIMESTAMP(6))";
        cmd.Parameters.AddWithValue("@id", id.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        cmd.Parameters.AddWithValue("@kind", kind);
        cmd.Parameters.AddWithValue("@key", kind + "-" + id.ToString("N"));
        try { return await cmd.ExecuteNonQueryAsync(token) == 1; }
        catch (MySqlException ex) when (ex.Number == 1062) { return false; }
    }

    private static async Task AuditAsync(MySqlConnection conn, MySqlTransaction tx, Guid actorId, string action, string target, Guid correlation, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@correlation)";
        cmd.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("@actor", actorId.ToString("D"));
        cmd.Parameters.AddWithValue("@action", action);
        cmd.Parameters.AddWithValue("@target", target);
        cmd.Parameters.AddWithValue("@correlation", correlation.ToString("D"));
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static bool ValidRelativePath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 512 || Path.IsPathRooted(value) || value.Contains('\\')) return false;
        if (value == ".") return true;
        var parts = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length is >= 1 and <= 32 && parts.All(p => p is not ("." or "..") && p.Length <= 128 && p.All(c => !char.IsControl(c) && c is not '/' and not '\\' and not ':'));
    }

    private static bool ValidWebPath(string? value) => value is { Length: >= 1 and <= 256 } && value[0] == '/' && !value.Contains('\\') && !value.Contains("..", StringComparison.Ordinal);
    private static bool ValidRedirectTarget(string? value) => value is { Length: >= 1 and <= 2048 } && (value[0] == '/' || Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https");
    private static bool ValidLogin(string? value) => value is { Length: >= 3 and <= 32 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
    private static bool ValidSshPublicKey(string? value) => value is { Length: >= 32 and <= 2048 } &&
        (value.StartsWith("ssh-ed25519 ", StringComparison.Ordinal) || value.StartsWith("ecdsa-sha2-nistp256 ", StringComparison.Ordinal) || value.StartsWith("ssh-rsa ", StringComparison.Ordinal)) &&
        !value.Any(c => c is '\r' or '\n' or '\0');
    private static bool ValidAction(string kind, string? value) => kind == "httpGet"
        ? value is { Length: >= 1 and <= 512 } && value[0] == '/' && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.')
        : ValidRelativePath(value) && value!.EndsWith(".php", StringComparison.OrdinalIgnoreCase);
    private static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
