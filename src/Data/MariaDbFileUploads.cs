using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Esc.Panel.Core;
using MySqlConnector;

namespace Esc.Panel.Data;

// The caller of an upload request. After a ticket check the sign-in session may legitimately have expired
// (browser sessions last 10 minutes); it must still not be revoked.
public sealed record UploadActor(Guid AccountId, Guid SessionId, bool SessionMayHaveExpired = false);

public sealed record FileUploadSession(Guid UploadId, string RelativePath, long SizeBytes, int ChunkBytes, int ChunkCount,
    string State, DateTime ExpiresUtc, IReadOnlyList<int> ReceivedChunks, Guid? OperationId, string? Ticket = null);

public sealed record LeasedUpload(Guid UploadId, long SizeBytes, string Sha256);

// Chunked browser uploads. The database only tracks sessions and received chunks; the bytes live in the
// panel host's staging directory (see the API's UploadStaging) and reach the agent as a stream.
public sealed partial class MariaDbSiteServicesStore
{
    private const int MaxActiveUploadsPerSite = 3;
    private static readonly TimeSpan UploadSessionLifetime = TimeSpan.FromHours(24);

    public async Task<(AccountStateResult Result, FileUploadSession? Session)> CreateUploadAsync(Guid accountId, Guid sessionId, string tenantId,
        Guid siteId, string? relativePath, long sizeBytes, long maxStagedBytes, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || sizeBytes is < 1 or > FileOperationLimits.UploadBytes ||
            !ValidRelativePath(relativePath) || relativePath == "." || !relativePath!.Split('/').All(FileOperationLimits.IsSafeSegment))
            throw new ArgumentException("Invalid upload.");

        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, accountId, sessionId, tenantId, siteId, token);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, null);

        var quota = await MariaDbHostingQuota.LockSiteQuotaAsync(conn, tx, tenantId, siteId, token);
        if (quota is not null && (!await MariaDbHostingQuota.WithinMeasuredResourceLimitsAsync(conn, tx, quota, token) ||
            !await MariaDbHostingQuota.CanWriteBytesAsync(conn, tx, quota, (ulong)sizeBytes, token)))
            return (AccountStateResult.Conflict, null);

        await using (var active = conn.CreateCommand())
        {
            active.Transaction = tx;
            active.CommandText = @"SELECT
 COALESCE(SUM(CASE WHEN site_id=@site AND state='uploading' THEN 1 ELSE 0 END),0),
 COALESCE(SUM(size_bytes),0)
FROM website_file_uploads WHERE state IN ('uploading','queued') FOR UPDATE";
            active.Parameters.AddWithValue("@site", siteId.ToString("D"));
            await using var reader = await active.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            var perSite = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
            var staged = Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture);
            if (perSite >= MaxActiveUploadsPerSite || staged > maxStagedBytes - sizeBytes) return (AccountStateResult.Conflict, null);
        }

        var id = Guid.NewGuid();
        var expires = DateTime.UtcNow.Add(UploadSessionLifetime);
        var ticket = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = @"INSERT INTO website_file_uploads
(upload_id,site_id,actor_id,session_id,ticket_sha256,relative_path,size_bytes,chunk_bytes,state,created_utc,expires_utc)
VALUES (@id,@site,@actor,@session,@ticket,@path,@size,@chunk,'uploading',UTC_TIMESTAMP(6),@expires)";
            insert.Parameters.AddWithValue("@session", sessionId.ToString("D"));
            insert.Parameters.AddWithValue("@ticket", TicketHash(ticket));
            insert.Parameters.AddWithValue("@id", id.ToString("D"));
            insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
            insert.Parameters.AddWithValue("@actor", accountId.ToString("D"));
            insert.Parameters.AddWithValue("@path", relativePath);
            insert.Parameters.AddWithValue("@size", (ulong)sizeBytes);
            insert.Parameters.AddWithValue("@chunk", FileOperationLimits.UploadChunkBytes);
            insert.Parameters.AddWithValue("@expires", expires);
            await insert.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn, tx, accountId, "file.upload.started", siteId.ToString("D"), id, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, new(id, relativePath, sizeBytes, FileOperationLimits.UploadChunkBytes,
            FileOperationLimits.UploadChunkCount(sizeBytes), "uploading", expires, Array.Empty<int>(), null, ticket));
    }

    public async Task<(AccountStateResult Result, FileUploadSession? Session)> GetUploadAsync(UploadActor actor, string tenantId, Guid siteId, Guid uploadId, CancellationToken token = default)
    {
        if (uploadId == Guid.Empty) throw new ArgumentException("Invalid upload.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, actor.AccountId, actor.SessionId, tenantId, siteId, token, actor.SessionMayHaveExpired);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, null);
        var session = await ReadUploadAsync(conn, tx, actor.AccountId, siteId, uploadId, forUpdate: false, token);
        await tx.CommitAsync(token);
        return session is null ? (AccountStateResult.NotFound, null) : (AccountStateResult.Success, session);
    }

    // Authorizes one chunk before any byte is written; RecordUploadChunkAsync stores the proof afterwards.
    public Task<(AccountStateResult Result, FileUploadSession? Session)> BeginUploadChunkAsync(UploadActor actor, string tenantId, Guid siteId, Guid uploadId, int chunkIndex, CancellationToken token = default) =>
        GetActiveUploadAsync(actor, tenantId, siteId, uploadId, chunkIndex, token);

    private async Task<(AccountStateResult Result, FileUploadSession? Session)> GetActiveUploadAsync(UploadActor actor, string tenantId,
        Guid siteId, Guid uploadId, int chunkIndex, CancellationToken token)
    {
        var read = await GetUploadAsync(actor, tenantId, siteId, uploadId, token);
        if (read.Session is null) return read;
        if (read.Session.State != "uploading" || read.Session.ExpiresUtc <= DateTime.UtcNow) return (AccountStateResult.Conflict, null);
        if (chunkIndex < 0 || chunkIndex >= read.Session.ChunkCount) throw new ArgumentException("Invalid chunk.");
        return read;
    }

    public async Task<AccountStateResult> RecordUploadChunkAsync(UploadActor actor, string tenantId, Guid siteId, Guid uploadId,
        int chunkIndex, string sha256, CancellationToken token = default)
    {
        if (sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid chunk checksum.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, actor.AccountId, actor.SessionId, tenantId, siteId, token, actor.SessionMayHaveExpired);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        var session = await ReadUploadAsync(conn, tx, actor.AccountId, siteId, uploadId, forUpdate: true, token);
        if (session is null) return AccountStateResult.NotFound;
        if (session.State != "uploading" || session.ExpiresUtc <= DateTime.UtcNow || chunkIndex < 0 || chunkIndex >= session.ChunkCount)
            return AccountStateResult.Conflict;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"INSERT INTO website_file_upload_chunks (upload_id,chunk_index,sha256,received_utc)
VALUES (@id,@index,@sha,UTC_TIMESTAMP(6)) ON DUPLICATE KEY UPDATE sha256=VALUES(sha256),received_utc=VALUES(received_utc)";
        cmd.Parameters.AddWithValue("@id", uploadId.ToString("D"));
        cmd.Parameters.AddWithValue("@index", chunkIndex);
        cmd.Parameters.AddWithValue("@sha", sha256.ToUpperInvariant());
        await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    // Turns a fully received upload into one file operation. Safe to call again: it returns the same operation.
    public async Task<(AccountStateResult Result, Guid OperationId)> FinishUploadAsync(UploadActor actor, string tenantId, Guid siteId,
        Guid uploadId, string sha256, CancellationToken token = default)
    {
        if (sha256 is not { Length: 64 } || !sha256.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid upload checksum.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, actor.AccountId, actor.SessionId, tenantId, siteId, token, actor.SessionMayHaveExpired);
        if (auth.Result != AccountStateResult.Success) return (auth.Result, Guid.Empty);
        var session = await ReadUploadAsync(conn, tx, actor.AccountId, siteId, uploadId, forUpdate: true, token);
        if (session is null) return (AccountStateResult.NotFound, Guid.Empty);
        if (session.State == "queued" && session.OperationId is Guid existing) return (AccountStateResult.Success, existing);
        if (session.State != "uploading" || session.ExpiresUtc <= DateTime.UtcNow || session.ReceivedChunks.Count != session.ChunkCount)
            return (AccountStateResult.Conflict, Guid.Empty);

        var quota = await MariaDbHostingQuota.LockSiteQuotaAsync(conn, tx, tenantId, siteId, token);
        if (quota is not null && (!await MariaDbHostingQuota.WithinMeasuredResourceLimitsAsync(conn, tx, quota, token) ||
            !await MariaDbHostingQuota.CanWriteBytesAsync(conn, tx, quota, (ulong)session.SizeBytes, token)))
            return (AccountStateResult.Conflict, Guid.Empty);

        var operationId = Guid.NewGuid();
        await using (var insert = conn.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = @"INSERT INTO website_file_operations
(operation_id,site_id,actor_id,operation_kind,relative_path,destination_path,content_payload,upload_id,state,created_utc)
VALUES (@op,@site,@actor,'upload',@path,NULL,NULL,@upload,'queued',UTC_TIMESTAMP(6))";
            insert.Parameters.AddWithValue("@op", operationId.ToString("D"));
            insert.Parameters.AddWithValue("@site", siteId.ToString("D"));
            insert.Parameters.AddWithValue("@actor", actor.AccountId.ToString("D"));
            insert.Parameters.AddWithValue("@path", session.RelativePath);
            insert.Parameters.AddWithValue("@upload", uploadId.ToString("D"));
            await insert.ExecuteNonQueryAsync(token);
        }
        await using (var update = conn.CreateCommand())
        {
            update.Transaction = tx;
            update.CommandText = "UPDATE website_file_uploads SET state='queued',operation_id=@op,sha256=@sha,expires_utc=@expires WHERE upload_id=@id AND state='uploading'";
            update.Parameters.AddWithValue("@op", operationId.ToString("D"));
            update.Parameters.AddWithValue("@sha", sha256.ToUpperInvariant());
            update.Parameters.AddWithValue("@expires", DateTime.UtcNow.Add(UploadSessionLifetime));
            update.Parameters.AddWithValue("@id", uploadId.ToString("D"));
            if (await update.ExecuteNonQueryAsync(token) != 1) return (AccountStateResult.Conflict, Guid.Empty);
        }
        await AuditAsync(conn, tx, actor.AccountId, "file.upload.requested", siteId.ToString("D"), operationId, token);
        await tx.CommitAsync(token);
        return (AccountStateResult.Success, operationId);
    }

    public async Task<AccountStateResult> AbortUploadAsync(UploadActor actor, string tenantId, Guid siteId, Guid uploadId, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        var auth = await AuthorizeSiteAsync(conn, tx, actor.AccountId, actor.SessionId, tenantId, siteId, token, actor.SessionMayHaveExpired);
        if (auth.Result != AccountStateResult.Success) return auth.Result;
        var session = await ReadUploadAsync(conn, tx, actor.AccountId, siteId, uploadId, forUpdate: true, token);
        if (session is null) return AccountStateResult.NotFound;
        if (session.State != "uploading") return AccountStateResult.Conflict;
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE website_file_uploads SET state='aborted' WHERE upload_id=@id AND state='uploading'";
        cmd.Parameters.AddWithValue("@id", uploadId.ToString("D"));
        await cmd.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        return AccountStateResult.Success;
    }

    // Uploads whose staged bytes can be deleted: aborted, abandoned, or already consumed by the agent.
    public async Task<IReadOnlyList<Guid>> ListReleasableUploadsAsync(int limit, CancellationToken token = default)
    {
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT u.upload_id FROM website_file_uploads u
LEFT JOIN website_file_operations o ON o.operation_id=u.operation_id
WHERE u.state='aborted'
 OR (u.state='uploading' AND u.expires_utc<UTC_TIMESTAMP(6))
 OR (u.state='queued' AND o.state IN ('succeeded','failed'))
 OR (u.state='queued' AND u.expires_utc<UTC_TIMESTAMP(6) AND o.state NOT IN ('queued','leased'))
ORDER BY u.created_utc LIMIT @limit";
        cmd.Parameters.AddWithValue("@limit", Math.Clamp(limit, 1, 200));
        var ids = new List<Guid>();
        await using var reader = await cmd.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) ids.Add(Guid.Parse(reader.GetString(0)));
        return ids;
    }

    public async Task ForgetUploadsAsync(IReadOnlyCollection<Guid> uploadIds, CancellationToken token = default)
    {
        if (uploadIds.Count == 0) return;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        foreach (var id in uploadIds)
        {
            await using var cmd = conn.CreateCommand();
            // Only rows that are still releasable may go; a late-claimed operation keeps its record.
            cmd.CommandText = @"DELETE u FROM website_file_uploads u
LEFT JOIN website_file_operations o ON o.operation_id=u.operation_id
WHERE u.upload_id=@id AND (u.state IN ('aborted','uploading') OR o.state IN ('succeeded','failed','needsAttention'))";
            cmd.Parameters.AddWithValue("@id", id.ToString("D"));
            await cmd.ExecuteNonQueryAsync(token);
        }
    }

    private static string TicketHash(string ticket) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ticket)));

    // Lets one upload carry on after the browser's sign-in session has lapsed. The ticket proves possession of this
    // upload only; the account, tenant and site are still authorized by every later call, and a revoked sign-in ends it.
    public async Task<UploadActor?> ResolveUploadTicketAsync(string tenantId, Guid siteId, Guid uploadId, string? ticket, CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || uploadId == Guid.Empty || ticket is not { Length: >= 32 and <= 64 } || !ticket.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT u.actor_id,u.session_id,u.ticket_sha256 FROM website_file_uploads u
JOIN panel_sessions s ON s.session_id=u.session_id AND s.account_id=u.actor_id AND s.revoked_utc IS NULL
WHERE u.upload_id=@id AND u.site_id=@site AND u.expires_utc>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@id", uploadId.ToString("D"));
        cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var stored = Encoding.ASCII.GetBytes(reader.GetString(2));
        if (!CryptographicOperations.FixedTimeEquals(stored, Encoding.ASCII.GetBytes(TicketHash(ticket)))) return null;
        return new(Guid.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)), SessionMayHaveExpired: true);
    }

    private static async Task<FileUploadSession?> ReadUploadAsync(MySqlConnection conn, MySqlTransaction tx, Guid accountId, Guid siteId, Guid uploadId, bool forUpdate, CancellationToken token)
    {
        string path, state; ulong size; uint chunkBytes; DateTime expires; Guid? operationId;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT relative_path,size_bytes,chunk_bytes,state,expires_utc,operation_id FROM website_file_uploads WHERE upload_id=@id AND site_id=@site AND actor_id=@actor" + (forUpdate ? " FOR UPDATE" : "");
            cmd.Parameters.AddWithValue("@id", uploadId.ToString("D"));
            cmd.Parameters.AddWithValue("@site", siteId.ToString("D"));
            cmd.Parameters.AddWithValue("@actor", accountId.ToString("D"));
            await using var reader = await cmd.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            path = reader.GetString(0);
            size = reader.GetUInt64(1);
            chunkBytes = reader.GetUInt32(2);
            state = reader.GetString(3);
            expires = DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc);
            operationId = reader.IsDBNull(5) ? null : Guid.Parse(reader.GetString(5));
        }
        var received = new List<int>();
        await using (var chunks = conn.CreateCommand())
        {
            chunks.Transaction = tx;
            chunks.CommandText = "SELECT chunk_index FROM website_file_upload_chunks WHERE upload_id=@id ORDER BY chunk_index";
            chunks.Parameters.AddWithValue("@id", uploadId.ToString("D"));
            await using var reader = await chunks.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) received.Add(checked((int)reader.GetUInt32(0)));
        }
        return new(uploadId, path, checked((long)size), checked((int)chunkBytes), FileOperationLimits.UploadChunkCount(checked((long)size)), state, expires, received, operationId);
    }
}
