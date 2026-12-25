using Esc.Panel.Core;

namespace Esc.Panel.Data;

// Customer web logs. Requests reuse the website file-operation queue (kinds logs-list / logs-read), so they inherit the
// same account, session, tenant-membership and site authorization as the File Manager; no new table is needed.
public sealed partial class MariaDbSiteServicesStore
{
    private const int MaxPendingLogRequests = 10;

    public async Task<(AccountStateResult Result, Guid OperationId)> QueueWebLogAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId,
        string? fileName, string? range, CancellationToken token = default)
    {
        var listing = string.IsNullOrEmpty(fileName);
        if (!ValidId(tenantId) || siteId == Guid.Empty ||
            (listing ? range is not null : !WebLogs.IsValidFileName(fileName) || !WebLogs.IsValidRange(range ?? "tail")))
            throw new ArgumentException("Invalid log request.");
        var kind = listing ? WebLogs.ListKind : WebLogs.ReadKind;
        var path = listing ? "." : fileName!;
        var rangeValue = listing ? null : range ?? "tail";

        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var server = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (server.Result != AccountStateResult.Success) return (server.Result, Guid.Empty);

        // Log results are throw-away pages: forget finished ones after ten minutes and requests nobody collected after five.
        await using (var cleanup = conn.CreateCommand())
        {
            cleanup.Transaction = tx;
            cleanup.CommandText = @"DELETE FROM website_file_operations WHERE site_id=@site AND operation_kind IN ('logs-list','logs-read') AND
((state IN ('succeeded','failed') AND finished_utc<DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 10 MINUTE)) OR (state='queued' AND created_utc<DATE_SUB(UTC_TIMESTAMP(6),INTERVAL 5 MINUTE)))";
            cleanup.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await cleanup.ExecuteNonQueryAsync(token);
        }
        await using (var pending = conn.CreateCommand())
        {
            pending.Transaction = tx;
            pending.CommandText = "SELECT COUNT(*) FROM website_file_operations WHERE site_id=@site AND operation_kind IN ('logs-list','logs-read') AND state IN ('queued','leased')";
            pending.Parameters.AddWithValue("@site", siteId.ToString("D"));
            if (Convert.ToInt64(await pending.ExecuteScalarAsync(token)) >= MaxPendingLogRequests) return (AccountStateResult.Conflict, Guid.Empty);
        }

        var id = Guid.NewGuid();
        await using var insert = conn.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = @"INSERT INTO website_file_operations
(operation_id,site_id,actor_id,operation_kind,relative_path,destination_path,content_payload,state,created_utc)
VALUES (@id,@site,@actor,@kind,@path,@range,NULL,'queued',UTC_TIMESTAMP(6))";
        insert.Parameters.AddWithValue("@id", id.ToString("D"));
        insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
        insert.Parameters.AddWithValue("@actor", accountId.ToString("D"));
        insert.Parameters.AddWithValue("@kind", kind);
        insert.Parameters.AddWithValue("@path", path);
        insert.Parameters.AddWithValue("@range", (object?)rangeValue ?? DBNull.Value);
        await insert.ExecuteNonQueryAsync(token);
        await AuditAsync(conn, tx, accountId, "website.logs.read", siteId.ToString("D"), id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, id);
    }

    // Reads one log result; the operation must be a log operation of this site, so file-manager results are never served from here.
    public async Task<(AccountStateResult Result, string? State, string? ErrorCode, string? ResultBase64)> ReadWebLogResultAsync(Guid accountId, Guid sessionId, string tenantId, Guid siteId, Guid operationId, CancellationToken token = default)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("Invalid log request.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, null, null, null);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT state,error_code,result_payload FROM website_file_operations WHERE operation_id=@id AND site_id=@site AND operation_kind IN ('logs-list','logs-read')";
        cmd.Parameters.AddWithValue("@id", operationId.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return (AccountStateResult.NotFound, null, null, null);
        var state = reader.GetString(0);
        var error = reader.IsDBNull(1) ? null : reader.GetString(1);
        var payload = reader.IsDBNull(2) ? null : Convert.ToBase64String((byte[])reader.GetValue(2));
        return (AccountStateResult.Success, state, error, state == "succeeded" ? payload : null);
    }
}
