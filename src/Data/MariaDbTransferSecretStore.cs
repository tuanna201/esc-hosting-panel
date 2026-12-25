using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed class MariaDbTransferSecretStore(string connectionString, TransferSecretProtector protector)
{
    public async Task<bool> StoreGeneratedCredentialAuthenticatedAsync(
        AgentIdentity identity,
        Guid operationId,
        Guid leaseToken,
        Guid accessId,
        string password,
        CancellationToken token = default)
    {
        if (identity.Platform != "windows" || string.IsNullOrEmpty(identity.CertificateSha256) ||
            operationId == Guid.Empty || leaseToken == Guid.Empty || accessId == Guid.Empty ||
            string.IsNullOrWhiteSpace(password) || password.Length is < 12 or > 128 || password.Any(char.IsControl))
            return false;

        var clear = Encoding.UTF8.GetBytes(password);
        byte[]? encrypted = null;
        try
        {
            encrypted = protector.Protect(accessId, clear);
            await using var conn = MariaDbConnections.Create(connectionString);
            await conn.OpenAsync(token);
            await using var tx = await conn.BeginTransactionAsync(token);
            if (!await MariaDbAgentStore.LockIdentityAsync(conn, tx, identity.ServerId, identity.CertificateSha256, token)) return false;

            await using var verify = conn.CreateCommand();
            verify.Transaction = tx;
            verify.CommandText = @"SELECT a.access_id
FROM website_transfer_access a
JOIN hosting_websites w ON w.site_id=a.site_id AND w.server_id=@server
JOIN website_operations o ON o.site_id=w.site_id
WHERE a.access_id=@access AND a.protocol='ftp' AND a.enabled=1
  AND o.operation_id=@operation AND o.operation_kind='syncTransfer'
  AND o.state='leased' AND o.lease_token=@lease AND o.lease_until_utc>UTC_TIMESTAMP(6)
FOR UPDATE";
            verify.Parameters.AddWithValue("@server", identity.ServerId);
            verify.Parameters.AddWithValue("@access", accessId.ToString("D"));
            verify.Parameters.AddWithValue("@operation", operationId.ToString("D"));
            verify.Parameters.AddWithValue("@lease", leaseToken.ToString("D"));
            if (await verify.ExecuteScalarAsync(token) is null) return false;

            await using var upsert = conn.CreateCommand();
            upsert.Transaction = tx;
            upsert.CommandText = @"INSERT INTO transfer_one_time_secrets
(access_id,encrypted_secret,key_version,created_utc,expires_utc,consumed_utc)
VALUES (@access,@secret,@version,UTC_TIMESTAMP(6),DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 15 MINUTE),NULL)
ON DUPLICATE KEY UPDATE encrypted_secret=VALUES(encrypted_secret),key_version=VALUES(key_version),
 created_utc=VALUES(created_utc),expires_utc=VALUES(expires_utc),consumed_utc=NULL";
            upsert.Parameters.AddWithValue("@access", accessId.ToString("D"));
            upsert.Parameters.AddWithValue("@secret", encrypted);
            upsert.Parameters.AddWithValue("@version", protector.KeyVersion);
            await upsert.ExecuteNonQueryAsync(token);
            await using var issued = conn.CreateCommand();
            issued.Transaction = tx;
            issued.CommandText = "UPDATE website_transfer_access SET password_pending=0,password_issued_utc=UTC_TIMESTAMP(6) WHERE access_id=@access";
            issued.Parameters.AddWithValue("@access", accessId.ToString("D"));
            await issued.ExecuteNonQueryAsync(token);
            await tx.CommitAsync(token);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    public async Task<(AccountStateResult Result, string? Password)> RevealOnceAsync(
        Guid accountId,
        Guid sessionId,
        string tenantId,
        Guid siteId,
        Guid accessId,
        CancellationToken token = default)
    {
        if (!ValidId(tenantId) || siteId == Guid.Empty || accessId == Guid.Empty) throw new ArgumentException("Invalid FTP credential request.");
        await using var conn = MariaDbConnections.Create(connectionString);
        await conn.OpenAsync(token);
        await using var tx = await conn.BeginTransactionAsync(token);

        var authorized = await AuthorizeAsync(conn, tx, accountId, sessionId, tenantId, siteId, accessId, token);
        if (authorized != AccountStateResult.Success) return (authorized, null);

        byte[] encrypted;
        ushort keyVersion;
        await using (var select = conn.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = @"SELECT encrypted_secret,key_version
FROM transfer_one_time_secrets
WHERE access_id=@access AND consumed_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6)
FOR UPDATE";
            select.Parameters.AddWithValue("@access", accessId.ToString("D"));
            await using var reader = await select.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return (AccountStateResult.NotFound, null);
            encrypted = (byte[])reader.GetValue(0);
            keyVersion = reader.GetUInt16(1);
        }

        byte[] clear;
        try { clear = protector.Unprotect(accessId, encrypted, keyVersion); }
        catch (CryptographicException) { return (AccountStateResult.Conflict, null); }

        try
        {
            var password = new UTF8Encoding(false, true).GetString(clear);
            await using var consume = conn.CreateCommand();
            consume.Transaction = tx;
            consume.CommandText = "UPDATE transfer_one_time_secrets SET consumed_utc=UTC_TIMESTAMP(6) WHERE access_id=@access AND consumed_utc IS NULL";
            consume.Parameters.AddWithValue("@access", accessId.ToString("D"));
            if (await consume.ExecuteNonQueryAsync(token) != 1) return (AccountStateResult.Conflict, null);

            await using var audit = conn.CreateCommand();
            audit.Transaction = tx;
            audit.CommandText = "INSERT INTO audit_events (event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES (@event,UTC_TIMESTAMP(6),@actor,'transfer.ftp.credential.reveal',@access,'success',@correlation)";
            audit.Parameters.AddWithValue("@event", Guid.NewGuid().ToString("D"));
            audit.Parameters.AddWithValue("@actor", accountId.ToString("D"));
            audit.Parameters.AddWithValue("@access", accessId.ToString("D"));
            audit.Parameters.AddWithValue("@correlation", accessId.ToString("D"));
            await audit.ExecuteNonQueryAsync(token);

            await tx.CommitAsync(token);
            return (AccountStateResult.Success, password);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
            CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    private static async Task<AccountStateResult> AuthorizeAsync(
        MySqlConnection conn,
        MySqlTransaction tx,
        Guid accountId,
        Guid sessionId,
        string tenantId,
        Guid siteId,
        Guid accessId,
        CancellationToken token)
    {
        await using var account = conn.CreateCommand();
        account.Transaction = tx;
        account.CommandText = "SELECT role_name FROM panel_accounts WHERE account_id=@account AND enabled=1 FOR UPDATE";
        account.Parameters.AddWithValue("@account", accountId.ToString("D"));
        var role = await account.ExecuteScalarAsync(token) as string;
        if (role is not ("Admin" or "Reseller" or "Customer")) return AccountStateResult.Forbidden;

        await using var session = conn.CreateCommand();
        session.Transaction = tx;
        session.CommandText = "SELECT session_id FROM panel_sessions WHERE account_id=@account AND session_id=@session AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";
        session.Parameters.AddWithValue("@account", accountId.ToString("D"));
        session.Parameters.AddWithValue("@session", sessionId.ToString("D"));
        if (await session.ExecuteScalarAsync(token) is null) return AccountStateResult.Forbidden;

        if (role != "Admin")
        {
            await using var membership = conn.CreateCommand();
            membership.Transaction = tx;
            membership.CommandText = "SELECT tenant_id FROM account_tenants WHERE account_id=@account AND tenant_id=@tenant FOR UPDATE";
            membership.Parameters.AddWithValue("@account", accountId.ToString("D"));
            membership.Parameters.AddWithValue("@tenant", tenantId);
            if (await membership.ExecuteScalarAsync(token) is null) return AccountStateResult.Forbidden;
        }

        await using var access = conn.CreateCommand();
        access.Transaction = tx;
        access.CommandText = @"SELECT a.access_id
FROM website_transfer_access a
JOIN hosting_websites w ON w.site_id=a.site_id
WHERE a.access_id=@access AND a.site_id=@site AND w.tenant_id=@tenant AND a.protocol='ftp' AND a.enabled=1
FOR UPDATE";
        access.Parameters.AddWithValue("@access", accessId.ToString("D"));
        access.Parameters.AddWithValue("@site", siteId.ToString("D"));
        access.Parameters.AddWithValue("@tenant", tenantId);
        return await access.ExecuteScalarAsync(token) is null ? AccountStateResult.NotFound : AccountStateResult.Success;
    }

    private static bool ValidId(string? value) =>
        value is { Length: > 0 and <= 128 } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
