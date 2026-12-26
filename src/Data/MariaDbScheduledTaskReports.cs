using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

/// <summary>One task as the Agent read it from Windows Task Scheduler. ExitCode is the Task Scheduler result (0 = success).</summary>
public sealed record AgentTaskState(Guid TaskId, DateTime? LastRunUtc, int? ExitCode, bool Running);
public sealed record TaskFailureNotice(string TaskName, string Email, string Hostname, int ExitCode, DateTime RunUtc);

// Records what the Agent saw after a "runTask" or "pollTasks" operation. The lease (operation id + token + server) proves the report
// belongs to a live Agent operation for a website of that server; only tasks of that website are touched.
public sealed class MariaDbScheduledTaskReports(string connectionString)
{
    public async Task<IReadOnlyList<TaskFailureNotice>?> RecordAsync(AgentIdentity identity, Guid operationId, Guid leaseToken, IReadOnlyList<AgentTaskState> states, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || operationId == Guid.Empty || leaseToken == Guid.Empty || states.Count > 100) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;
        string? siteId, hostname;
        await using (var op = conn.CreateCommand())
        {
            op.Transaction = tx;
            op.CommandText = @"SELECT o.site_id,(SELECT d.hostname FROM hosting_domains d WHERE d.site_id=o.site_id AND d.domain_kind='primary' LIMIT 1)
FROM website_operations o JOIN hosting_websites w ON w.site_id=o.site_id AND w.server_id=@server
WHERE o.operation_id=@id AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6) AND o.operation_kind IN ('runTask','pollTasks') FOR UPDATE";
            op.Parameters.AddWithValue("@id", operationId.ToString("D"));
            op.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
            op.Parameters.AddWithValue("@server", identity.ServerId);
            await using var reader = await op.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            siteId = reader.GetString(0); hostname = reader.IsDBNull(1) ? "" : reader.GetString(1);
        }

        var notices = new List<TaskFailureNotice>();
        foreach (var state in states)
        {
            string name, status = "", email = ""; bool notify; DateTime? previous = null, notified = null, requested = null;
            await using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT task_name,notify_on_failure,IFNULL(notify_email,''),last_run_utc,notified_run_utc,run_requested_utc FROM website_scheduled_tasks WHERE task_id=@id AND site_id=@site FOR UPDATE";
                read.Parameters.AddWithValue("@id", state.TaskId.ToString("D"));
                read.Parameters.AddWithValue("@site", siteId);
                await using var r = await read.ExecuteReaderAsync(token);
                if (!await r.ReadAsync(token)) continue;
                name = r.GetString(0); notify = r.GetBoolean(1); email = r.GetString(2);
                previous = r.IsDBNull(3) ? null : r.GetDateTime(3); notified = r.IsDBNull(4) ? null : r.GetDateTime(4); requested = r.IsDBNull(5) ? null : r.GetDateTime(5);
            }
            if (state.Running)
            {
                await Exec(conn, tx, "UPDATE website_scheduled_tasks SET last_status='running' WHERE task_id=@id", ("@id", state.TaskId.ToString("D")));
                continue;
            }
            if (state.LastRunUtc is not { } run || state.ExitCode is not { } exit) continue;
            run = new DateTime(run.Ticks - run.Ticks % 10, DateTimeKind.Utc); // DATETIME(6) keeps microseconds only
            if (run > DateTime.UtcNow.AddMinutes(5)) continue; // clock nonsense from the Agent is ignored
            status = ScheduledTaskRules.StatusOf(exit);
            if (previous is { } prev && run <= DateTime.SpecifyKind(prev, DateTimeKind.Utc))
            {
                // Nothing newer than what is stored; just make sure a stale "running" is cleared.
                await Exec(conn, tx, "UPDATE website_scheduled_tasks SET last_status=IF(last_status='running',@status,last_status) WHERE task_id=@id", ("@id", state.TaskId.ToString("D")), ("@status", status));
                continue;
            }
            var trigger = requested is { } req && run >= DateTime.SpecifyKind(req, DateTimeKind.Utc).AddSeconds(-2) ? "manual" : "schedule";
            await Exec(conn, tx, "INSERT IGNORE INTO website_task_runs(run_id,task_id,started_utc,status,exit_code,trigger_kind) VALUES(@run,@id,@started,@status,@exit,@trigger)",
                ("@run", Guid.NewGuid().ToString("D")), ("@id", state.TaskId.ToString("D")), ("@started", run), ("@status", status), ("@exit", exit), ("@trigger", trigger));
            await Exec(conn, tx, $"DELETE FROM website_task_runs WHERE task_id=@id AND started_utc<(SELECT m.t FROM (SELECT started_utc t FROM website_task_runs WHERE task_id=@id ORDER BY started_utc DESC LIMIT 1 OFFSET {ScheduledTaskRules.MaxRunsKept - 1}) m)", ("@id", state.TaskId.ToString("D")));
            var isNotice = exit != 0 && notify && email.Length > 0 && (notified is null || run > DateTime.SpecifyKind(notified.Value, DateTimeKind.Utc));
            await Exec(conn, tx, "UPDATE website_scheduled_tasks SET last_run_utc=@run,last_status=@status,last_exit_code=@exit,run_requested_utc=IF(@trigger='manual',NULL,run_requested_utc),notified_run_utc=IF(@notice=1,@run,notified_run_utc) WHERE task_id=@id",
                ("@id", state.TaskId.ToString("D")), ("@run", run), ("@status", status), ("@exit", exit), ("@trigger", trigger), ("@notice", isNotice ? 1 : 0));
            if (isNotice) notices.Add(new(name, email, hostname, exit, run));
        }
        await tx.CommitAsync(token);
        return notices;
    }

    private static async Task Exec(MySqlConnection conn, MySqlTransaction tx, string sql, params (string, object)[] p)
    {
        await using var c = conn.CreateCommand(); c.Transaction = tx; c.CommandText = sql;
        foreach (var (n, v) in p) c.Parameters.AddWithValue(n, v);
        await c.ExecuteNonQueryAsync();
    }
}
