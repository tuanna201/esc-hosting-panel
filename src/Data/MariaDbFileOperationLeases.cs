using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record FileOperationLease(
    Guid OperationId,
    Guid LeaseToken,
    Guid SiteId,
    Guid? SubscriptionId,
    int StorageLayoutVersion,
    string Kind,
    string RelativePath,
    string? DestinationPath,
    byte[]? ContentPayload,
    string DocumentRoot,
    DateTime ExpiresUtc,
    Guid? UploadId = null,
    long? UploadSizeBytes = null,
    string? UploadSha256 = null);

public sealed class MariaDbFileOperationLeases(string connectionString)
{
    public async Task<FileOperationLease?> TryClaimAuthenticatedAsync(AgentIdentity identity, CancellationToken token = default, bool extended = false, bool stagedUploads = false)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256)) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;

        Guid operationId, siteId; Guid? subscriptionId; int storageLayoutVersion;
        string kind, path, documentRoot;
        string? destination;
        byte[]? content;
        Guid? uploadId = null; long? uploadSize = null; string? uploadSha = null;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"SELECT f.operation_id,f.site_id,w.subscription_id,w.storage_layout_version,f.operation_kind,f.relative_path,f.destination_path,f.content_payload,s.document_root,f.upload_id,u.size_bytes,u.sha256
FROM website_file_operations f
JOIN hosting_websites w ON w.site_id=f.site_id AND w.server_id=@server
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
JOIN website_hosting_settings s ON s.site_id=w.site_id
LEFT JOIN website_file_uploads u ON u.upload_id=f.upload_id
JOIN hosting_servers hs ON hs.server_id=w.server_id AND hs.platform='windows' AND hs.enabled=1
JOIN tenant_servers ts ON ts.tenant_id=w.tenant_id AND ts.server_id=w.server_id
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=w.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=sub.plan_id
WHERE f.state='queued' AND w.deprovisioned_utc IS NULL
AND (@extended=1 OR f.operation_kind IN ('list','read','write','delete','mkdir','rename'))
AND (f.upload_id IS NULL OR (@staged=1 AND u.state='queued'))
AND (w.subscription_id IS NULL OR
 (sub.status='active' AND sub.starts_utc<=UTC_TIMESTAMP(6) AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6))
  AND p.enabled=1 AND sub.server_id=w.server_id AND (sub.quota_state='normal' OR f.operation_kind IN('list','read','delete','logs-list','logs-read'))))
ORDER BY f.created_utc,f.operation_id
LIMIT 1 FOR UPDATE SKIP LOCKED";
            select.Parameters.AddWithValue("@server", identity.ServerId);
            select.Parameters.AddWithValue("@extended", extended);
            select.Parameters.AddWithValue("@staged", stagedUploads);
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return null;
            operationId = Guid.Parse(reader.GetString(0));
            siteId = Guid.Parse(reader.GetString(1));
            subscriptionId = reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2));
            storageLayoutVersion = reader.GetByte(3);
            kind = reader.GetString(4);
            path = reader.GetString(5);
            destination = reader.IsDBNull(6) ? null : reader.GetString(6);
            content = reader.IsDBNull(7) ? null : (byte[])reader.GetValue(7);
            documentRoot = reader.GetString(8);
            if (!reader.IsDBNull(9))
            {
                uploadId = Guid.Parse(reader.GetString(9));
                uploadSize = reader.IsDBNull(10) ? null : checked((long)reader.GetUInt64(10));
                uploadSha = reader.IsDBNull(11) ? null : reader.GetString(11);
            }
        }

        var lease = Guid.NewGuid();
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = "UPDATE website_file_operations SET state='leased',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 2 MINUTE),error_code=NULL WHERE operation_id=@id AND state='queued'";
        update.Parameters.AddWithValue("@lease", lease.ToString("D"));
        update.Parameters.AddWithValue("@id", operationId.ToString("D"));
        try
        {
            if (await update.ExecuteNonQueryAsync(token) != 1) return null;
        }
        catch (MySqlException ex) when (ex.Number == 1062)
        {
            return null;
        }

        await using var expiry = conn.CreateCommand();
        expiry.Transaction = tx;
        expiry.CommandText = "SELECT lease_until_utc FROM website_file_operations WHERE operation_id=@id";
        expiry.Parameters.AddWithValue("@id", operationId.ToString("D"));
        var expires = DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing file lease expiry.")), DateTimeKind.Utc);
        await tx.CommitAsync(token);
        return new(operationId, lease, siteId, subscriptionId, storageLayoutVersion, kind, path, destination, content, documentRoot, expires, uploadId, uploadSize, uploadSha);
    }

    public async Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity, Guid operationId, Guid leaseToken, bool success, byte[]? resultPayload, string? errorCode, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || operationId == Guid.Empty || leaseToken == Guid.Empty) return false;
        if (resultPayload is { Length: > 1_048_576 }) return false;
        if (errorCode is not null && (errorCode.Length is < 1 or > 64 || !errorCode.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))) return false;

        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return false;

        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = @"UPDATE website_file_operations f
JOIN hosting_websites w ON w.site_id=f.site_id
SET f.state=@state,f.result_payload=@result,f.error_code=@error,f.lease_token=NULL,f.lease_until_utc=NULL,f.finished_utc=UTC_TIMESTAMP(6)
WHERE f.operation_id=@id AND f.state='leased' AND f.lease_token=@lease AND f.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server";
        update.Parameters.AddWithValue("@state", success ? "succeeded" : "failed");
        update.Parameters.AddWithValue("@result", (object?)resultPayload ?? DBNull.Value);
        update.Parameters.AddWithValue("@error", (object?)errorCode ?? DBNull.Value);
        update.Parameters.AddWithValue("@id", operationId.ToString("D"));
        update.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        update.Parameters.AddWithValue("@server", identity.ServerId);
        if (await update.ExecuteNonQueryAsync(token) != 1) return false;
        await tx.CommitAsync(token);
        return true;
    }

    // Long uploads keep their lease alive; an agent that stops renewing loses it after two minutes as before.
    public async Task<DateTime?> RenewAuthenticatedAsync(AgentIdentity identity, Guid operationId, Guid leaseToken, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || operationId == Guid.Empty || leaseToken == Guid.Empty) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;
        await using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = @"UPDATE website_file_operations f
JOIN hosting_websites w ON w.site_id=f.site_id
SET f.lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 2 MINUTE)
WHERE f.operation_id=@id AND f.state='leased' AND f.lease_token=@lease AND f.lease_until_utc>UTC_TIMESTAMP(6) AND f.upload_id IS NOT NULL AND w.server_id=@server";
        update.Parameters.AddWithValue("@id", operationId.ToString("D"));
        update.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        update.Parameters.AddWithValue("@server", identity.ServerId);
        if (await update.ExecuteNonQueryAsync(token) != 1) return null;
        await using var read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT lease_until_utc FROM website_file_operations WHERE operation_id=@id";
        read.Parameters.AddWithValue("@id", operationId.ToString("D"));
        var expires = DateTime.SpecifyKind((DateTime)(await read.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Missing file lease expiry.")), DateTimeKind.Utc);
        await tx.CommitAsync(token);
        return expires;
    }

    // Identifies the staged bytes an agent may download: only while it holds the live lease of an upload operation.
    public async Task<LeasedUpload?> FindLeasedUploadAuthenticatedAsync(AgentIdentity identity, Guid operationId, Guid leaseToken, CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) || operationId == Guid.Empty || leaseToken == Guid.Empty) return null;
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);
        if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return null;
        await using var select = conn.CreateCommand();
        select.Transaction = tx;
        select.CommandText = @"SELECT u.upload_id,u.size_bytes,u.sha256 FROM website_file_operations f
JOIN website_file_uploads u ON u.upload_id=f.upload_id
JOIN hosting_websites w ON w.site_id=f.site_id
WHERE f.operation_id=@id AND f.state='leased' AND f.lease_token=@lease AND f.lease_until_utc>UTC_TIMESTAMP(6)
AND f.operation_kind='upload' AND u.state='queued' AND u.sha256 IS NOT NULL AND w.server_id=@server";
        select.Parameters.AddWithValue("@id", operationId.ToString("D"));
        select.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
        select.Parameters.AddWithValue("@server", identity.ServerId);
        await using var reader = await select.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new(Guid.Parse(reader.GetString(0)), checked((long)reader.GetUInt64(1)), reader.GetString(2));
    }
}
