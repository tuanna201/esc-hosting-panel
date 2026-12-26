using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record ScheduledTaskRunSummary(Guid RunId, DateTime StartedUtc, string Status, int? ExitCode, string Trigger);
public sealed record ScheduledTaskView(IReadOnlyList<ScheduledTaskSummary> Tasks, string SyncState);

// Scheduled-task manager: edit, delete, "run now", refresh of the last-run state and the run history.
// Everything goes through AuthorizeSiteAsync (role, live session, tenant membership, site on the tenant's server)
// and the same Agent operation queue as the original create; no new execution surface.
public sealed partial class MariaDbSiteServicesStore
{
    public const string RunTaskOperation = "runTask";
    public const string PollTasksOperation = "pollTasks";

    public async Task<AccountStateResult> UpdateScheduledTaskAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid taskId,
        string? name, string? actionKind, string? actionValue, string? scheduleKind, string? scheduleValue, bool enabled,
        bool notifyOnFailure, string? notifyEmail, bool extendedSchedules, CancellationToken token = default)
    {
        notifyEmail = string.IsNullOrWhiteSpace(notifyEmail) ? null : notifyEmail.Trim();
        if (!ValidId(tenantId) || siteId == Guid.Empty || taskId == Guid.Empty || string.IsNullOrWhiteSpace(name) || name.Length > 96 ||
            actionKind is not ("httpGet" or "phpScript") || !ValidAction(actionKind, actionValue) ||
            !ScheduledTaskRules.ValidSchedule(scheduleKind, scheduleValue, extendedSchedules) ||
            !ScheduledTaskRules.ValidNotifyEmail(notifyEmail) || (notifyOnFailure && notifyEmail is null))
            throw new ArgumentException("Invalid scheduled task.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"UPDATE website_scheduled_tasks SET task_name=@name,action_kind=@kind,action_value=@value,schedule_kind=@scheduleKind,schedule_value=@scheduleValue,
enabled=@enabled,notify_on_failure=@notify,notify_email=@email,updated_utc=UTC_TIMESTAMP(6) WHERE task_id=@id AND site_id=@site";
        cmd.Parameters.AddWithValue("@id", taskId.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        cmd.Parameters.AddWithValue("@name", name.Trim());
        cmd.Parameters.AddWithValue("@kind", actionKind);
        cmd.Parameters.AddWithValue("@value", actionValue);
        cmd.Parameters.AddWithValue("@scheduleKind", scheduleKind);
        cmd.Parameters.AddWithValue("@scheduleValue", scheduleValue);
        cmd.Parameters.AddWithValue("@enabled", enabled);
        cmd.Parameters.AddWithValue("@notify", notifyOnFailure);
        cmd.Parameters.AddWithValue("@email", (object?)notifyEmail ?? DBNull.Value);
        int changed;
        try { changed = await cmd.ExecuteNonQueryAsync(token); }
        catch (MySqlException ex) when (ex.Number == 1062) { return AccountStateResult.Conflict; }
        if (changed != 1 && !await TaskExistsAsync(conn, tx, siteId, taskId, token)) return AccountStateResult.NotFound;
        if (!await QueueSiteSyncAsync(conn, tx, accountId, siteId, "syncTasks", token)) return AccountStateResult.Conflict;
        await AuditAsync(conn, tx, accountId, "website.task.update", siteId.ToString("D"), taskId, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    public async Task<AccountStateResult> DeleteScheduledTaskAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid taskId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || taskId == Guid.Empty) throw new ArgumentException("Invalid scheduled task.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM website_scheduled_tasks WHERE task_id=@id AND site_id=@site";
        cmd.Parameters.AddWithValue("@id", taskId.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (await cmd.ExecuteNonQueryAsync(token) != 1) return AccountStateResult.NotFound;
        // The sync lists the remaining tasks; the Agent deletes the registered task that is no longer in the list.
        if (!await QueueSiteSyncAsync(conn, tx, accountId, siteId, "syncTasks", token)) return AccountStateResult.Conflict;
        await AuditAsync(conn, tx, accountId, "website.task.delete", siteId.ToString("D"), taskId, token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    // "Run now" (taskId set) or "refresh status" (taskId null): one Agent operation per site at a time.
    public async Task<AccountStateResult> RequestTaskAgentWorkAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid? taskId, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty) throw new ArgumentException("Invalid scheduled task.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        if (taskId is { } id)
        {
            await using var mark = conn.CreateCommand();
            mark.Transaction = tx;
            mark.CommandText = "UPDATE website_scheduled_tasks SET run_requested_utc=UTC_TIMESTAMP(6) WHERE task_id=@id AND site_id=@site AND enabled=1";
            mark.Parameters.AddWithValue("@id", id.ToString("D"));
            mark.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (await mark.ExecuteNonQueryAsync(token) != 1)
                return await TaskExistsAsync(conn, tx, siteId, id, token) ? AccountStateResult.Conflict : AccountStateResult.NotFound;
        }
        await using var busy = conn.CreateCommand();
        busy.Transaction = tx;
        busy.CommandText = "SELECT COUNT(*) FROM website_operations WHERE site_id=@site AND operation_kind IN ('runTask','pollTasks') AND state IN ('queued','leased') AND created_utc>DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE)";
        busy.Parameters.AddWithValue("@site", siteId.ToString("D"));
        if (Convert.ToInt64(await busy.ExecuteScalarAsync(token)) > 0) return AccountStateResult.Conflict;
        var kind = taskId is null ? PollTasksOperation : RunTaskOperation;
        if (!await QueueSiteSyncAsync(conn, tx, accountId, siteId, kind, token)) return AccountStateResult.Conflict;
        await AuditAsync(conn, tx, accountId, taskId is null ? "website.task.refresh" : "website.task.run", siteId.ToString("D"), taskId ?? Guid.NewGuid(), token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    public async Task<IReadOnlyList<ScheduledTaskRunSummary>?> ListScheduledTaskRunsAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid taskId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return auth.Result == AccountStateResult.Forbidden ? null : throw new KeyNotFoundException();
        if (!await TaskExistsAsync(conn, tx, siteId, taskId, token)) throw new KeyNotFoundException();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT run_id,started_utc,status,exit_code,trigger_kind FROM website_task_runs WHERE task_id=@id ORDER BY started_utc DESC LIMIT {ScheduledTaskRules.MaxRunsListed}";
        cmd.Parameters.AddWithValue("@id", taskId.ToString("D"));
        var rows = new List<ScheduledTaskRunSummary>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token))
                rows.Add(new(Guid.Parse(reader.GetString(0)), DateTime.SpecifyKind(reader.GetDateTime(1), DateTimeKind.Utc), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetInt32(3), reader.GetString(4)));
        await tx.CommitAsync(token);
        return rows;
    }

    // Sync state of the latest Agent operation that touched the task list.
    public async Task<string> ScheduledTaskSyncStateAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return "none";
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT CASE WHEN state='leased' AND lease_until_utc<=UTC_TIMESTAMP(6) THEN 'needsAttention' ELSE state END FROM website_operations WHERE site_id=@site AND operation_kind='syncTasks' ORDER BY created_utc DESC,operation_id DESC LIMIT 1";
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        var state = await cmd.ExecuteScalarAsync(token) as string ?? "none";
        await tx.CommitAsync(token);
        return state;
    }

    private static async Task<bool> TaskExistsAsync(MySqlConnection conn, MySqlTransaction tx, Guid siteId, Guid taskId, CancellationToken token)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM website_scheduled_tasks WHERE task_id=@id AND site_id=@site";
        cmd.Parameters.AddWithValue("@id", taskId.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        return await cmd.ExecuteScalarAsync(token) is not null;
    }
}
