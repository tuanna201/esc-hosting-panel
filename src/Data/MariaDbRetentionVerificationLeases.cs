using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record RetentionVerificationLease(Guid VerificationId,Guid LeaseToken,Guid SiteId,
    Guid BackupId,string BackupManifestSha256,DateTime ExpiresUtc);

/// <summary>
/// mTLS-authenticated short lived proof lease. Verifications never authorize
/// reactivation or physical deletion; a separate review is always required.
/// </summary>
public sealed class MariaDbRetentionVerificationLeases(string connectionString)
{
    public async Task<RetentionVerificationLease?> TryClaimAuthenticatedAsync(AgentIdentity identity,CancellationToken ct=default)
    {
        if(identity.Platform!="windows" || string.IsNullOrWhiteSpace(identity.CertificateSha256))return null;
        await using var db=new MySqlConnection(connectionString);await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        if(!await MariaDbAgentStore.LockIdentityAsync(db,tx,identity.ServerId,identity.CertificateSha256,ct))return null;
        Guid verificationId,siteId,backupId;
        string manifest;
        await using(var cmd=db.CreateCommand())
        {
            cmd.Transaction=tx;
            cmd.CommandText=@"SELECT v.verification_id,v.site_id,v.backup_id,b.manifest_sha256
FROM website_retention_verifications v
JOIN hosting_websites w ON w.site_id=v.site_id AND w.server_id=@server AND w.deprovisioned_utc IS NOT NULL
JOIN website_retention r ON r.site_id=w.site_id AND r.state='reactivation_requested'
JOIN hosting_backup_sets b ON b.backup_id=v.backup_id AND b.site_id=w.site_id
  AND b.state='ready' AND b.retention_until_utc>UTC_TIMESTAMP(6)
JOIN hosting_servers hs ON hs.server_id=w.server_id AND hs.platform='windows' AND hs.enabled=1
WHERE v.state='queued' AND b.manifest_sha256 REGEXP '^[0-9A-Fa-f]{64}$'
 AND NOT EXISTS(SELECT 1 FROM website_operations o WHERE o.site_id=w.site_id AND o.state IN ('queued','leased','needsAttention'))
 AND NOT EXISTS(SELECT 1 FROM hosting_backup_operations o
 JOIN hosting_backup_sets s ON s.backup_id=o.backup_id
 WHERE s.site_id=w.site_id AND o.state IN ('queued','leased','needsAttention'))
ORDER BY v.created_utc,v.verification_id LIMIT 1 FOR UPDATE SKIP LOCKED";
            cmd.Parameters.AddWithValue("@server",identity.ServerId);
            await using var reader=await cmd.ExecuteReaderAsync(ct);
            if(!await reader.ReadAsync(ct))return null;
            verificationId=Guid.Parse(reader.GetString(0));
            siteId=Guid.Parse(reader.GetString(1));
            backupId=Guid.Parse(reader.GetString(2));
            manifest=reader.GetString(3);
        }
        var lease=Guid.NewGuid();
        await using(var cmd=db.CreateCommand())
        {
            cmd.Transaction=tx;
            cmd.CommandText=@"UPDATE website_retention_verifications SET state='leased',
lease_token=@token,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 2 MINUTE)
WHERE verification_id=@id AND state='queued'";
            cmd.Parameters.AddWithValue("@token",lease.ToString("D"));
            cmd.Parameters.AddWithValue("@id",verificationId.ToString("D"));
            if(await cmd.ExecuteNonQueryAsync(ct)!=1)return null;
        }
        DateTime expires;
        await using(var cmd=db.CreateCommand())
        {
            cmd.Transaction=tx;
            cmd.CommandText="SELECT lease_until_utc FROM website_retention_verifications WHERE verification_id=@id";
            cmd.Parameters.AddWithValue("@id",verificationId.ToString("D"));
            expires=DateTime.SpecifyKind((DateTime)(await cmd.ExecuteScalarAsync(ct)??throw new InvalidOperationException("Lease missing")),DateTimeKind.Utc);
        }
        await Audit(db,tx,identity.ServerId,"website.retention.verify.claim",verificationId,ct);
        await tx.CommitAsync(ct);
        return new(verificationId,lease,siteId,backupId,manifest,expires);
    }

    public async Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity,Guid verificationId,Guid lease,
        bool verified,string? evidenceSha256,CancellationToken ct=default)
    {
        if(identity.Platform!="windows" || string.IsNullOrEmpty(identity.CertificateSha256) ||
           verificationId==Guid.Empty || lease==Guid.Empty)return false;
        // A client-provided hash by itself is not proof of correct backup verification.
        // A separate control-plane review remains mandatory.
        if(verified && (evidenceSha256 is null || evidenceSha256.Length!=64 ||
           !evidenceSha256.All(Uri.IsHexDigit)))return false;
        await using var db=new MySqlConnection(connectionString);await db.OpenAsync(ct);
        await using var tx=await db.BeginTransactionAsync(ct);
        if(!await MariaDbAgentStore.LockIdentityAsync(db,tx,identity.ServerId,identity.CertificateSha256,ct))return false;
        await using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText=@"UPDATE website_retention_verifications v
JOIN hosting_websites w ON w.site_id=v.site_id
JOIN website_retention r ON r.site_id=w.site_id
SET v.state=@state,v.evidence_sha256=@hash,v.error_code=@error,
v.finished_utc=UTC_TIMESTAMP(6),v.lease_token=NULL,v.lease_until_utc=NULL
WHERE v.verification_id=@id AND w.server_id=@server AND w.deprovisioned_utc IS NOT NULL
AND r.state='reactivation_requested'
AND v.state='leased' AND v.lease_token=@lease AND v.lease_until_utc>UTC_TIMESTAMP(6)";
        cmd.Parameters.AddWithValue("@state",verified?"verified":"needsAttention");
        cmd.Parameters.AddWithValue("@hash",verified?(object)evidenceSha256!:DBNull.Value);
        cmd.Parameters.AddWithValue("@error",verified?DBNull.Value:"verification_failed");
        cmd.Parameters.AddWithValue("@id",verificationId.ToString("D"));
        cmd.Parameters.AddWithValue("@server",identity.ServerId);
        cmd.Parameters.AddWithValue("@lease",lease.ToString("D"));
        if(await cmd.ExecuteNonQueryAsync(ct)!=1)return false;
        await Audit(db,tx,identity.ServerId,verified?"website.retention.verify.report":"website.retention.verify.failed",verificationId,ct);
        await tx.CommitAsync(ct);
        return true;
    }

    private static async Task Audit(MySqlConnection db,MySqlTransaction tx,string actor,string action,Guid id,CancellationToken ct)
    {
        await using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=@"INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id)
VALUES(@event,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@target)";
        cmd.Parameters.AddWithValue("@event",Guid.NewGuid().ToString("D"));
        cmd.Parameters.AddWithValue("@actor",actor);
        cmd.Parameters.AddWithValue("@action",action);
        cmd.Parameters.AddWithValue("@target",id.ToString("D"));
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
