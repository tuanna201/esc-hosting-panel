using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record GithubDeploymentConfig(
    Guid SiteId,string RepoOwner,string RepoName,string BranchName,bool Enabled,string TriggerPrefix,
    string? LastDeployedCommit,DateTime? LastDeployedUtc,DateTime UpdatedUtc);

public sealed record GithubDeployJobSummary(
    Guid JobId,string State,string? RequestedCommit,string? DeployedCommit,string? ErrorCode,DateTime CreatedUtc,DateTime? FinishedUtc);

public sealed record GithubDeploymentView(GithubDeploymentConfig? Config,IReadOnlyList<GithubDeployJobSummary> Jobs);
public sealed record GithubDeploymentConfigured(GithubDeploymentConfig Config,string? TriggerToken);
public sealed record GithubDeployQueued(Guid JobId,bool Existing,string State);

public sealed record GithubDeployLease(
    Guid JobId,Guid LeaseToken,Guid SiteId,Guid? SubscriptionId,int StorageLayoutVersion,
    string RepoOwner,string RepoName,string BranchName,string? RequestedCommit,string DocumentRoot,DateTime ExpiresUtc);

public sealed class GithubDeployConflictException() : Exception("GitHub deployment request conflicts with an existing request.");

public sealed class MariaDbGithubDeploymentStore(string connectionString)
{
    public async Task<GithubDeploymentView?> GetAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,CancellationToken token=default)
    {
        if(!ValidId(tenantId,128)||siteId==Guid.Empty)throw new ArgumentException("Invalid website.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token))return null;
        GithubDeploymentConfig? config=null;
        await using(var cmd=conn.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandText="SELECT repo_owner,repo_name,branch_name,enabled,trigger_prefix,last_deployed_commit,last_deployed_utc,updated_utc FROM website_github_deployments WHERE site_id=@site";
            cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));await using var r=await cmd.ExecuteReaderAsync(token);
            if(await r.ReadAsync(token))config=new(siteId,r.GetString(0),r.GetString(1),r.GetString(2),r.GetBoolean(3),r.GetString(4),r.IsDBNull(5)?null:r.GetString(5),r.IsDBNull(6)?null:DateTime.SpecifyKind(r.GetDateTime(6),DateTimeKind.Utc),DateTime.SpecifyKind(r.GetDateTime(7),DateTimeKind.Utc));
        }
        var jobs=new List<GithubDeployJobSummary>();
        await using(var cmd=conn.CreateCommand())
        {
            cmd.Transaction=tx;cmd.CommandText="SELECT job_id,state,requested_commit,deployed_commit,error_code,created_utc,finished_utc FROM website_github_deploy_jobs WHERE site_id=@site ORDER BY created_utc DESC,job_id DESC LIMIT 50";
            cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));await using var r=await cmd.ExecuteReaderAsync(token);
            while(await r.ReadAsync(token))jobs.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.IsDBNull(2)?null:r.GetString(2),r.IsDBNull(3)?null:r.GetString(3),r.IsDBNull(4)?null:r.GetString(4),DateTime.SpecifyKind(r.GetDateTime(5),DateTimeKind.Utc),r.IsDBNull(6)?null:DateTime.SpecifyKind(r.GetDateTime(6),DateTimeKind.Utc)));
        }
        await tx.CommitAsync(token);return new(config,jobs);
    }

    public async Task<(AccountStateResult Result,GithubDeploymentConfigured? Configured)> ConfigureAsync(
        Guid accountId,Guid sessionId,string tenantId,Guid siteId,string? owner,string? repo,string? branch,bool enabled,bool rotateTrigger,CancellationToken token=default)
    {
        if(!ValidId(tenantId,128)||siteId==Guid.Empty||!ValidRepoPart(owner)||!ValidRepoPart(repo)||!ValidBranch(branch))throw new ArgumentException("Invalid GitHub deployment.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token))return(AccountStateResult.Forbidden,null);

        var existing=false;
        await using(var lockCmd=conn.CreateCommand()){lockCmd.Transaction=tx;lockCmd.CommandText="SELECT site_id FROM website_github_deployments WHERE site_id=@site FOR UPDATE";lockCmd.Parameters.AddWithValue("@site",siteId.ToString("D"));existing=await lockCmd.ExecuteScalarAsync(token) is not null;}

        string? clear=null;string prefix;byte[] hash;
        if(!existing||rotateTrigger)
        {
            clear=CreateToken("escg_");var raw=Encoding.ASCII.GetBytes(clear);hash=SHA256.HashData(raw);CryptographicOperations.ZeroMemory(raw);prefix=clear[..Math.Min(17,clear.Length)];
        }
        else
        {
            await using var current=conn.CreateCommand();current.Transaction=tx;current.CommandText="SELECT trigger_prefix,trigger_sha256 FROM website_github_deployments WHERE site_id=@site";current.Parameters.AddWithValue("@site",siteId.ToString("D"));await using var r=await current.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))throw new InvalidOperationException("Missing deployment config.");prefix=r.GetString(0);hash=(byte[])r.GetValue(1);
        }
        try
        {
            await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"INSERT INTO website_github_deployments(site_id,repo_owner,repo_name,branch_name,enabled,trigger_prefix,trigger_sha256,created_by,created_utc,updated_utc)
VALUES(@site,@owner,@repo,@branch,@enabled,@prefix,@hash,@actor,UTC_TIMESTAMP(6),UTC_TIMESTAMP(6))
ON DUPLICATE KEY UPDATE repo_owner=VALUES(repo_owner),repo_name=VALUES(repo_name),branch_name=VALUES(branch_name),enabled=VALUES(enabled),
trigger_prefix=VALUES(trigger_prefix),trigger_sha256=VALUES(trigger_sha256),updated_utc=UTC_TIMESTAMP(6)";
            cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));cmd.Parameters.AddWithValue("@owner",owner);cmd.Parameters.AddWithValue("@repo",repo);cmd.Parameters.AddWithValue("@branch",branch);cmd.Parameters.AddWithValue("@enabled",enabled);cmd.Parameters.AddWithValue("@prefix",prefix);cmd.Parameters.AddWithValue("@hash",hash);cmd.Parameters.AddWithValue("@actor",accountId.ToString("D"));await cmd.ExecuteNonQueryAsync(token);
            await AuditAsync(conn,tx,accountId.ToString("D"),"github.deployment.configure",siteId.ToString("D"),siteId,token);
            await tx.CommitAsync(token);
            return(AccountStateResult.Success,new(new(siteId,owner!,repo!,branch!,enabled,prefix,null,null,DateTime.UtcNow),clear));
        }
        finally{CryptographicOperations.ZeroMemory(hash);}
    }

    public async Task<GithubDeployQueued> QueueManualAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,string? commit,string? idempotency,CancellationToken token=default)
    {
        if(!ValidId(tenantId,128)||siteId==Guid.Empty||!ValidCommit(commit)||!ValidKey(idempotency))throw new ArgumentException("Invalid GitHub deploy request.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token))throw new UnauthorizedAccessException();
        var result=await QueueCoreAsync(conn,tx,siteId,accountId.ToString("D"),commit,idempotency!,token);
        await AuditAsync(conn,tx,accountId.ToString("D"),"github.deployment.queue",siteId.ToString("D"),result.JobId,token);await tx.CommitAsync(token);return result;
    }

    public async Task<GithubDeployQueued?> QueueExternalAsync(Guid siteId,string? triggerToken,string? commit,string? idempotency,CancellationToken token=default)
    {
        if(siteId==Guid.Empty||string.IsNullOrWhiteSpace(triggerToken)||triggerToken.Length is <45 or >80||!triggerToken.StartsWith("escg_",StringComparison.Ordinal)||!ValidCommit(commit)||!ValidKey(idempotency))return null;
        var raw=Encoding.ASCII.GetBytes(triggerToken);var hash=SHA256.HashData(raw);CryptographicOperations.ZeroMemory(raw);
        try
        {
            await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
            await using(var auth=conn.CreateCommand())
            {
                auth.Transaction=tx;auth.CommandText=@"SELECT d.site_id
FROM website_github_deployments d JOIN hosting_websites w ON w.site_id=d.site_id
LEFT JOIN hosting_subscriptions s ON s.subscription_id=w.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=s.plan_id
WHERE d.site_id=@site AND d.enabled=1 AND d.trigger_sha256=@hash
AND (w.subscription_id IS NULL OR (s.status='active' AND s.quota_state='normal' AND s.starts_utc<=UTC_TIMESTAMP(6)
 AND (s.ends_utc IS NULL OR s.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND s.server_id=w.server_id))
FOR UPDATE";auth.Parameters.AddWithValue("@site",siteId.ToString("D"));auth.Parameters.AddWithValue("@hash",hash);
                if(await auth.ExecuteScalarAsync(token) is null)return null;
            }
            var result=await QueueCoreAsync(conn,tx,siteId,"github-trigger",commit,idempotency!,token);
            await AuditAsync(conn,tx,"github-trigger","github.deployment.queue",siteId.ToString("D"),result.JobId,token);await tx.CommitAsync(token);return result;
        }
        finally{CryptographicOperations.ZeroMemory(hash);}
    }

    public async Task<AccountStateResult> RetryAsync(Guid accountId,Guid sessionId,string tenantId,Guid siteId,Guid jobId,CancellationToken token=default)
    {
        if(!ValidId(tenantId,128)||siteId==Guid.Empty||jobId==Guid.Empty)throw new ArgumentException("Invalid deployment retry.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await AuthorizeSiteAsync(conn,tx,accountId,sessionId,tenantId,siteId,token))return AccountStateResult.Forbidden;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="UPDATE website_github_deploy_jobs SET state='queued',error_code=NULL,lease_token=NULL,lease_until_utc=NULL,finished_utc=NULL WHERE job_id=@job AND site_id=@site AND state='needsAttention'";
        cmd.Parameters.AddWithValue("@job",jobId.ToString("D"));cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));
        if(await cmd.ExecuteNonQueryAsync(token)!=1)return AccountStateResult.Conflict;
        await AuditAsync(conn,tx,accountId.ToString("D"),"github.deployment.retry",siteId.ToString("D"),jobId,token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<GithubDeployLease?> TryClaimAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return null;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return null;
        Guid job,site;Guid? subscription;int layout;string owner,repo,branch,root;string? commit;
        await using(var select=conn.CreateCommand())
        {
            select.Transaction=tx;select.CommandText=@"SELECT j.job_id,j.site_id,w.subscription_id,w.storage_layout_version,d.repo_owner,d.repo_name,d.branch_name,j.requested_commit,s.document_root
FROM website_github_deploy_jobs j
JOIN website_github_deployments d ON d.site_id=j.site_id AND d.enabled=1
JOIN hosting_websites w ON w.site_id=j.site_id AND w.server_id=@server
JOIN provisioning_jobs pj ON pj.job_id=w.create_job_id AND pj.state='succeeded'
JOIN website_hosting_settings s ON s.site_id=w.site_id
LEFT JOIN hosting_subscriptions sub ON sub.subscription_id=w.subscription_id
LEFT JOIN hosting_service_plans p ON p.plan_id=sub.plan_id
WHERE j.state='queued' AND (j.lease_until_utc IS NULL OR j.lease_until_utc<=UTC_TIMESTAMP(6))
AND (w.subscription_id IS NULL OR (sub.status='active' AND sub.quota_state='normal' AND sub.starts_utc<=UTC_TIMESTAMP(6)
 AND (sub.ends_utc IS NULL OR sub.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND sub.server_id=w.server_id))
ORDER BY j.created_utc,j.job_id LIMIT 1 FOR UPDATE SKIP LOCKED";
            select.Parameters.AddWithValue("@server",identity.ServerId);await using var r=await select.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;
            job=Guid.Parse(r.GetString(0));site=Guid.Parse(r.GetString(1));subscription=r.IsDBNull(2)?null:Guid.Parse(r.GetString(2));layout=r.GetByte(3);owner=r.GetString(4);repo=r.GetString(5);branch=r.GetString(6);commit=r.IsDBNull(7)?null:r.GetString(7);root=r.GetString(8);
        }
        var lease=Guid.NewGuid();
        await using(var update=conn.CreateCommand()){update.Transaction=tx;update.CommandText="UPDATE website_github_deploy_jobs SET state='leased',lease_token=@lease,lease_until_utc=DATE_ADD(UTC_TIMESTAMP(6),INTERVAL 15 MINUTE),error_code=NULL WHERE job_id=@id AND state='queued'";update.Parameters.AddWithValue("@lease",lease.ToString("D"));update.Parameters.AddWithValue("@id",job.ToString("D"));if(await update.ExecuteNonQueryAsync(token)!=1)return null;}
        await using var expiry=conn.CreateCommand();expiry.Transaction=tx;expiry.CommandText="SELECT lease_until_utc FROM website_github_deploy_jobs WHERE job_id=@id";expiry.Parameters.AddWithValue("@id",job.ToString("D"));var expires=DateTime.SpecifyKind((DateTime)(await expiry.ExecuteScalarAsync(token)??throw new InvalidOperationException("Missing deploy lease.")),DateTimeKind.Utc);
        await tx.CommitAsync(token);return new(job,lease,site,subscription,layout,owner,repo,branch,commit,root,expires);
    }

    public async Task<bool> CompleteAuthenticatedAsync(AgentIdentity identity,Guid jobId,Guid leaseToken,bool success,string? deployedCommit,string? errorCode,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||jobId==Guid.Empty||leaseToken==Guid.Empty||
           (success&&!ValidCommit(deployedCommit))||(errorCode is not null&&!ValidError(errorCode)))return false;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;
        Guid siteId;
        await using(var verify=conn.CreateCommand()){verify.Transaction=tx;verify.CommandText=@"SELECT j.site_id FROM website_github_deploy_jobs j JOIN hosting_websites w ON w.site_id=j.site_id
WHERE j.job_id=@job AND j.state='leased' AND j.lease_token=@lease AND j.lease_until_utc>UTC_TIMESTAMP(6) AND w.server_id=@server FOR UPDATE";verify.Parameters.AddWithValue("@job",jobId.ToString("D"));verify.Parameters.AddWithValue("@lease",leaseToken.ToString("D"));verify.Parameters.AddWithValue("@server",identity.ServerId);var value=await verify.ExecuteScalarAsync(token) as string;if(value is null)return false;siteId=Guid.Parse(value);}
        await using(var update=conn.CreateCommand()){update.Transaction=tx;update.CommandText=@"UPDATE website_github_deploy_jobs SET state=@state,deployed_commit=@commit,error_code=@error,lease_token=NULL,lease_until_utc=NULL,finished_utc=UTC_TIMESTAMP(6) WHERE job_id=@job";update.Parameters.AddWithValue("@state",success?"succeeded":"needsAttention");update.Parameters.AddWithValue("@commit",(object?)deployedCommit?.ToLowerInvariant()??DBNull.Value);update.Parameters.AddWithValue("@error",(object?)errorCode??DBNull.Value);update.Parameters.AddWithValue("@job",jobId.ToString("D"));await update.ExecuteNonQueryAsync(token);}
        if(success)
        {
            await using var config=conn.CreateCommand();config.Transaction=tx;config.CommandText="UPDATE website_github_deployments SET last_deployed_commit=@commit,last_deployed_utc=UTC_TIMESTAMP(6),updated_utc=UTC_TIMESTAMP(6) WHERE site_id=@site";config.Parameters.AddWithValue("@commit",deployedCommit!.ToLowerInvariant());config.Parameters.AddWithValue("@site",siteId.ToString("D"));await config.ExecuteNonQueryAsync(token);
        }
        await AuditAsync(conn,tx,identity.ServerId,"github.deployment.complete",siteId.ToString("D"),jobId,token);await tx.CommitAsync(token);return true;
    }

    private static async Task<GithubDeployQueued> QueueCoreAsync(MySqlConnection conn,MySqlTransaction tx,Guid siteId,string actor,string? commit,string idempotency,CancellationToken token)
    {
        await using(var config=conn.CreateCommand()){config.Transaction=tx;config.CommandText=@"SELECT d.site_id FROM website_github_deployments d JOIN hosting_websites w ON w.site_id=d.site_id
LEFT JOIN hosting_subscriptions s ON s.subscription_id=w.subscription_id LEFT JOIN hosting_service_plans p ON p.plan_id=s.plan_id
WHERE d.site_id=@site AND d.enabled=1 AND (w.subscription_id IS NULL OR (s.status='active' AND s.quota_state='normal' AND s.starts_utc<=UTC_TIMESTAMP(6) AND (s.ends_utc IS NULL OR s.ends_utc>UTC_TIMESTAMP(6)) AND p.enabled=1 AND s.server_id=w.server_id)) FOR UPDATE";config.Parameters.AddWithValue("@site",siteId.ToString("D"));if(await config.ExecuteScalarAsync(token) is null)throw new GithubDeployConflictException();}
        var id=Guid.NewGuid();await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="INSERT INTO website_github_deploy_jobs(job_id,site_id,actor_id,requested_commit,state,idempotency_key,created_utc) VALUES(@id,@site,@actor,@commit,'queued',@key,UTC_TIMESTAMP(6))";cmd.Parameters.AddWithValue("@id",id.ToString("D"));cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));cmd.Parameters.AddWithValue("@actor",actor);cmd.Parameters.AddWithValue("@commit",(object?)commit?.ToLowerInvariant()??DBNull.Value);cmd.Parameters.AddWithValue("@key",idempotency);
        try{await cmd.ExecuteNonQueryAsync(token);return new(id,false,"queued");}
        catch(MySqlException ex)when(ex.Number==1062)
        {
            await using var existing=conn.CreateCommand();existing.Transaction=tx;existing.CommandText="SELECT job_id,requested_commit,state FROM website_github_deploy_jobs WHERE site_id=@site AND idempotency_key=@key";existing.Parameters.AddWithValue("@site",siteId.ToString("D"));existing.Parameters.AddWithValue("@key",idempotency);await using var r=await existing.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))throw new GithubDeployConflictException();var existingCommit=r.IsDBNull(1)?null:r.GetString(1);if(!string.Equals(existingCommit,commit?.ToLowerInvariant(),StringComparison.Ordinal))throw new GithubDeployConflictException();return new(Guid.Parse(r.GetString(0)),true,r.GetString(2));
        }
    }

    private static async Task<bool> AuthorizeSiteAsync(MySqlConnection conn,MySqlTransaction tx,Guid account,Guid session,string tenant,Guid site,CancellationToken token)
    {
        await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";s.Parameters.AddWithValue("@a",account.ToString("D"));s.Parameters.AddWithValue("@s",session.ToString("D"));if(await s.ExecuteScalarAsync(token) is null)return false;
        await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="SELECT role_name FROM panel_accounts WHERE account_id=@a AND enabled=1 FOR UPDATE";a.Parameters.AddWithValue("@a",account.ToString("D"));var role=await a.ExecuteScalarAsync(token) as string;if(role is not("Admin" or "Reseller" or "Customer"))return false;
        if(role!="Admin"){await using var m=conn.CreateCommand();m.Transaction=tx;m.CommandText="SELECT tenant_id FROM account_tenants WHERE account_id=@a AND tenant_id=@tenant FOR UPDATE";m.Parameters.AddWithValue("@a",account.ToString("D"));m.Parameters.AddWithValue("@tenant",tenant);if(await m.ExecuteScalarAsync(token) is null)return false;}
        await using var w=conn.CreateCommand();w.Transaction=tx;w.CommandText="SELECT site_id FROM hosting_websites WHERE site_id=@site AND tenant_id=@tenant FOR UPDATE";w.Parameters.AddWithValue("@site",site.ToString("D"));w.Parameters.AddWithValue("@tenant",tenant);return await w.ExecuteScalarAsync(token) is not null;
    }
    private static string CreateToken(string prefix){var bytes=RandomNumberGenerator.GetBytes(32);try{return prefix+Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');}finally{CryptographicOperations.ZeroMemory(bytes);}}
    private static bool ValidRepoPart(string? value)=>value is {Length:>=1 and <=100}&&value!="."&&value!=".."&&!value.StartsWith('-')&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool ValidBranch(string? value)=>value is {Length:>=1 and <=100}&&!value.StartsWith('-')&&!value.EndsWith('.')&&!value.EndsWith('/')&&!value.Contains("..",StringComparison.Ordinal)&&!value.Contains("@{",StringComparison.Ordinal)&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.' or '/');
    private static bool ValidCommit(string? value)=>value is null||(value.Length==40&&value.All(char.IsAsciiHexDigit));
    private static bool ValidKey(string? value)=>value is {Length:>=8 and <=128}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool ValidId(string? value,int max)=>value is {Length:>0}&&value.Length<=max&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static bool ValidError(string? value)=>value is {Length:>=1 and <=64}&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,string actor,string action,string target,Guid correlation,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@actor,@action,@target,'success',@c)";a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@actor",actor);a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));await a.ExecuteNonQueryAsync(token);}
}
