using MySqlConnector;

namespace Esc.Panel.Data;

public sealed partial class MariaDbHostingMigrationStore
{
    // Administrator attestation records application review; it is not a synthetic HTTP health check.
    public async Task<AccountStateResult> VerifyTargetAsync(Guid actor,Guid session,Guid migration,string? note,CancellationToken token=default)
    {
        if(migration==Guid.Empty||string.IsNullOrWhiteSpace(note)||note.Trim().Length is <10 or >1000||note.Any(char.IsControl))throw new ArgumentException("Application verification note required.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbWindowsServerStore.AuthorizeAsync(conn,tx,actor,session,token))return AccountStateResult.Forbidden;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=@"UPDATE hosting_migrations m
JOIN hosting_backup_operations o ON o.operation_id=m.restore_operation_id AND o.operation_kind='restore' AND o.state='succeeded'
JOIN hosting_websites w ON w.site_id=m.target_site_id AND w.deprovisioned_utc IS NULL
SET m.state='succeeded',m.verified_by=@actor,m.verified_utc=UTC_TIMESTAMP(6),m.verification_note=@note,m.completed_utc=UTC_TIMESTAMP(6),m.updated_utc=UTC_TIMESTAMP(6)
WHERE m.migration_id=@id AND m.state IN ('awaitingVerification','succeeded') AND m.verified_utc IS NULL";
        cmd.Parameters.AddWithValue("@id",migration.ToString("D"));cmd.Parameters.AddWithValue("@actor",actor.ToString("D"));cmd.Parameters.AddWithValue("@note",note.Trim());
        if(await cmd.ExecuteNonQueryAsync(token)!=1)return AccountStateResult.Conflict;
        await AuditAsync(conn,tx,actor.ToString("D"),"hosting.migration.target-verified",migration.ToString("D"),migration,token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<AccountStateResult> RollbackAsync(Guid actor,Guid session,Guid migration,CancellationToken token=default)
    {
        if(migration==Guid.Empty)throw new ArgumentException("Invalid migration.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbWindowsServerStore.AuthorizeAsync(conn,tx,actor,session,token))return AccountStateResult.Forbidden;
        string site;
        await using(var select=conn.CreateCommand())
        {
            select.Transaction=tx;select.CommandText=@"SELECT w.site_id FROM hosting_migrations m
JOIN hosting_websites w ON w.site_id=m.target_site_id AND w.deprovisioned_utc IS NULL
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
JOIN hosting_servers s ON s.server_id=w.server_id AND s.enabled=1
WHERE m.migration_id=@id AND m.state IN ('awaitingVerification','succeeded') FOR UPDATE";
            select.Parameters.AddWithValue("@id",migration.ToString("D"));site=await select.ExecuteScalarAsync(token) as string??"";
            if(site.Length==0)return AccountStateResult.Conflict;
        }
        await using(var check=conn.CreateCommand())
        {
            check.Transaction=tx;check.CommandText=@"SELECT
(SELECT COUNT(*) FROM website_operations WHERE site_id=@site AND state IN ('queued','leased','needsAttention'))+
(SELECT COUNT(*) FROM hosting_backup_operations WHERE site_id=@site AND state IN ('queued','leased','needsAttention'))+
(SELECT COUNT(*) FROM website_file_operations WHERE site_id=@site AND state IN ('queued','leased','needsAttention'))+
(SELECT COUNT(*) FROM website_github_deploy_jobs WHERE site_id=@site AND state IN ('queued','leased','needsAttention'))+
(SELECT COUNT(*) FROM website_retention_verifications WHERE site_id=@site AND state IN ('queued','leased','needsAttention'))+
(SELECT COUNT(*) FROM database_operations o JOIN website_databases d ON d.database_id=o.database_id WHERE d.site_id=@site AND o.state IN ('queued','leased','needsAttention'))+
(SELECT COUNT(*) FROM website_ssl_orders WHERE site_id=@site AND state IN ('queued','validating','finalizing','installing','needsAttention'))";
            check.Parameters.AddWithValue("@site",site);if(Convert.ToInt64(await check.ExecuteScalarAsync(token))!=0)return AccountStateResult.Conflict;
        }
        var operation=Guid.NewGuid().ToString("D");
        await using(var stop=conn.CreateCommand())
        {
            stop.Transaction=tx;stop.CommandText="INSERT INTO website_operations(operation_id,site_id,actor_id,operation_kind,state,idempotency_key,created_utc) VALUES(@op,@site,@actor,'stop','queued',@key,UTC_TIMESTAMP(6)); UPDATE hosting_migrations SET state='rollingBack',rollback_operation_id=@op,updated_utc=UTC_TIMESTAMP(6) WHERE migration_id=@id";
            stop.Parameters.AddWithValue("@op",operation);stop.Parameters.AddWithValue("@site",site);stop.Parameters.AddWithValue("@actor",actor.ToString("D"));stop.Parameters.AddWithValue("@key","migration-rollback-"+migration.ToString("N"));stop.Parameters.AddWithValue("@id",migration.ToString("D"));
            await stop.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn,tx,actor.ToString("D"),"hosting.migration.rollback-requested",migration.ToString("D"),migration,token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    private static async Task<bool> AdvanceRollbackAsync(MySqlConnection conn,MySqlTransaction tx,Guid migration,Guid actor,CancellationToken token)
    {
        string? state;
        await using(var select=conn.CreateCommand())
        {
            select.Transaction=tx;select.CommandText="SELECT o.state FROM hosting_migrations m JOIN website_operations o ON o.operation_id=m.rollback_operation_id AND o.operation_kind='stop' WHERE m.migration_id=@id FOR UPDATE";select.Parameters.AddWithValue("@id",migration.ToString("D"));state=await select.ExecuteScalarAsync(token) as string;
        }
        if(state is "queued" or "leased")return false;
        if(state!="succeeded")return await FailAsync(conn,tx,migration,"rollback-stop-unverified",token);
        await SetStateAsync(conn,tx,migration,"rolledBack",null,token);
        await AuditAsync(conn,tx,actor.ToString("D"),"hosting.migration.rolled-back",migration.ToString("D"),migration,token);return true;
    }
}
