using System.Security.Cryptography;
using System.Text;
using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record PartnerApiPrincipal(Guid ClientId,string TenantId,string ClientName,IReadOnlySet<string> Scopes);
public sealed record PartnerApiClientSummary(Guid ClientId,string TenantId,string ClientName,string KeyPrefix,bool Enabled,IReadOnlyList<string> Scopes,DateTime CreatedUtc,DateTime? ExpiresUtc,DateTime? LastUsedUtc);
public sealed record PartnerApiKeyCreated(Guid ClientId,string ApiKey);
public sealed class MariaDbPartnerApiStore(string connectionString)
{
    private static readonly HashSet<string> AllowedScopes=new(StringComparer.Ordinal){"hosting.read","hosting.write"};

    public async Task<PartnerApiPrincipal?> AuthenticateAsync(string? apiKey,CancellationToken token=default)
    {
        if(string.IsNullOrWhiteSpace(apiKey)||!apiKey.StartsWith("escp_",StringComparison.Ordinal)||apiKey.Length is <45 or >80)return null;
        var raw=Encoding.ASCII.GetBytes(apiKey);var hash=SHA256.HashData(raw);CryptographicOperations.ZeroMemory(raw);
        try
        {
            await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
            Guid clientId;string tenant,name;
            await using(var cmd=conn.CreateCommand())
            {
                cmd.Transaction=tx;cmd.CommandText=@"SELECT client_id,tenant_id,client_name FROM partner_api_clients
WHERE key_sha256=@hash AND enabled=1 AND (expires_utc IS NULL OR expires_utc>UTC_TIMESTAMP(6)) FOR UPDATE";
                cmd.Parameters.AddWithValue("@hash",hash);await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;
                clientId=Guid.Parse(r.GetString(0));tenant=r.GetString(1);name=r.GetString(2);
            }
            var scopes=new HashSet<string>(StringComparer.Ordinal);await using(var s=conn.CreateCommand()){s.Transaction=tx;s.CommandText="SELECT scope_name FROM partner_api_scopes WHERE client_id=@id ORDER BY scope_name";s.Parameters.AddWithValue("@id",clientId.ToString("D"));await using var r=await s.ExecuteReaderAsync(token);while(await r.ReadAsync(token))scopes.Add(r.GetString(0));}
            await using(var used=conn.CreateCommand()){used.Transaction=tx;used.CommandText="UPDATE partner_api_clients SET last_used_utc=UTC_TIMESTAMP(6) WHERE client_id=@id";used.Parameters.AddWithValue("@id",clientId.ToString("D"));await used.ExecuteNonQueryAsync(token);}
            await tx.CommitAsync(token);return new(clientId,tenant,name,scopes);
        }
        finally{CryptographicOperations.ZeroMemory(hash);}
    }

    public async Task<IReadOnlyList<PartnerApiClientSummary>?> ListClientsAsync(Guid accountId,Guid sessionId,string? tenantId,CancellationToken token=default)
    {
        if(tenantId is not null&&!ValidId(tenantId,128))throw new ArgumentException("Invalid tenant.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return null;
        var rows=new List<(Guid Id,string Tenant,string Name,string Prefix,bool Enabled,DateTime Created,DateTime? Expires,DateTime? Used)>();
        await using(var cmd=conn.CreateCommand()){cmd.Transaction=tx;cmd.CommandText="SELECT client_id,tenant_id,client_name,key_prefix,enabled,created_utc,expires_utc,last_used_utc FROM partner_api_clients "+(tenantId is null?"":"WHERE tenant_id=@tenant ")+"ORDER BY created_utc DESC";if(tenantId is not null)cmd.Parameters.AddWithValue("@tenant",tenantId);await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))rows.Add((Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),r.GetString(3),r.GetBoolean(4),DateTime.SpecifyKind(r.GetDateTime(5),DateTimeKind.Utc),r.IsDBNull(6)?null:DateTime.SpecifyKind(r.GetDateTime(6),DateTimeKind.Utc),r.IsDBNull(7)?null:DateTime.SpecifyKind(r.GetDateTime(7),DateTimeKind.Utc)));}
        var result=new List<PartnerApiClientSummary>();foreach(var row in rows){var scopes=new List<string>();await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT scope_name FROM partner_api_scopes WHERE client_id=@id ORDER BY scope_name";s.Parameters.AddWithValue("@id",row.Id.ToString("D"));await using var r=await s.ExecuteReaderAsync(token);while(await r.ReadAsync(token))scopes.Add(r.GetString(0));result.Add(new(row.Id,row.Tenant,row.Name,row.Prefix,row.Enabled,scopes,row.Created,row.Expires,row.Used));}
        await tx.CommitAsync(token);return result;
    }

    public async Task<(AccountStateResult Result,PartnerApiKeyCreated? Created)> CreateClientAsync(Guid accountId,Guid sessionId,string? tenantId,string? name,IReadOnlyList<string>? scopes,DateTime? expiresUtc,CancellationToken token=default)
    {
        if(!ValidId(tenantId,128)||string.IsNullOrWhiteSpace(name)||name.Length>128||scopes is null||scopes.Count is <1 or >8||scopes.Distinct(StringComparer.Ordinal).Count()!=scopes.Count||scopes.Any(x=>!AllowedScopes.Contains(x))||(expiresUtc is not null&&expiresUtc<=DateTime.UtcNow))throw new ArgumentException("Invalid partner API client.");
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return(AccountStateResult.Forbidden,null);
        await using(var tenant=conn.CreateCommand()){tenant.Transaction=tx;tenant.CommandText="SELECT tenant_id FROM panel_tenants WHERE tenant_id=@tenant FOR UPDATE";tenant.Parameters.AddWithValue("@tenant",tenantId);if(await tenant.ExecuteScalarAsync(token) is null)return(AccountStateResult.NotFound,null);}
        var random=RandomNumberGenerator.GetBytes(32);var apiKey="escp_"+Convert.ToBase64String(random).TrimEnd('=').Replace('+','-').Replace('/','_');CryptographicOperations.ZeroMemory(random);
        var bytes=Encoding.ASCII.GetBytes(apiKey);var hash=SHA256.HashData(bytes);CryptographicOperations.ZeroMemory(bytes);var id=Guid.NewGuid();var prefix=apiKey[..Math.Min(17,apiKey.Length)];
        try
        {
            await using(var cmd=conn.CreateCommand()){cmd.Transaction=tx;cmd.CommandText=@"INSERT INTO partner_api_clients(client_id,tenant_id,client_name,key_prefix,key_sha256,enabled,created_by,created_utc,expires_utc)
VALUES(@id,@tenant,@name,@prefix,@hash,1,@actor,UTC_TIMESTAMP(6),@expires)";cmd.Parameters.AddWithValue("@id",id.ToString("D"));cmd.Parameters.AddWithValue("@tenant",tenantId);cmd.Parameters.AddWithValue("@name",name.Trim());cmd.Parameters.AddWithValue("@prefix",prefix);cmd.Parameters.AddWithValue("@hash",hash);cmd.Parameters.AddWithValue("@actor",accountId.ToString("D"));cmd.Parameters.AddWithValue("@expires",(object?)expiresUtc?.ToUniversalTime()??DBNull.Value);await cmd.ExecuteNonQueryAsync(token);}
            foreach(var scope in scopes.Order(StringComparer.Ordinal)){await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="INSERT INTO partner_api_scopes(client_id,scope_name) VALUES(@id,@scope)";s.Parameters.AddWithValue("@id",id.ToString("D"));s.Parameters.AddWithValue("@scope",scope);await s.ExecuteNonQueryAsync(token);}
            await AuditAsync(conn,tx,accountId.ToString("D"),"partner.api-client.create",id.ToString("D"),id,token);await tx.CommitAsync(token);return(AccountStateResult.Success,new(id,apiKey));
        }
        finally{CryptographicOperations.ZeroMemory(hash);}
    }

    public async Task<AccountStateResult> SetEnabledAsync(Guid accountId,Guid sessionId,Guid clientId,bool enabled,CancellationToken token=default)
    {
        if(clientId==Guid.Empty)throw new ArgumentException("Invalid partner client.");await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);if(!await AuthorizeAdminAsync(conn,tx,accountId,sessionId,token))return AccountStateResult.Forbidden;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="UPDATE partner_api_clients SET enabled=@enabled WHERE client_id=@id";cmd.Parameters.AddWithValue("@enabled",enabled);cmd.Parameters.AddWithValue("@id",clientId.ToString("D"));if(await cmd.ExecuteNonQueryAsync(token)!=1)return AccountStateResult.NotFound;
        await AuditAsync(conn,tx,accountId.ToString("D"),enabled?"partner.api-client.enable":"partner.api-client.disable",clientId.ToString("D"),clientId,token);await tx.CommitAsync(token);return AccountStateResult.Success;
    }

    public async Task<IReadOnlyList<SubscriptionSummary>> ListSubscriptionsAsync(PartnerApiPrincipal principal,CancellationToken token=default)
    {
        RequireScope(principal,"hosting.read");await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var cmd=conn.CreateCommand();cmd.CommandText=@"SELECT s.subscription_id,s.tenant_id,s.plan_id,p.plan_code,p.display_name,s.display_name,s.status,s.external_source,s.external_service_id,s.starts_utc,s.ends_utc,
(SELECT COUNT(*) FROM hosting_websites w WHERE w.subscription_id=s.subscription_id)
FROM hosting_subscriptions s JOIN hosting_service_plans p ON p.plan_id=s.plan_id WHERE s.tenant_id=@tenant ORDER BY s.created_utc DESC";cmd.Parameters.AddWithValue("@tenant",principal.TenantId);var result=new List<SubscriptionSummary>();await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),Guid.Parse(r.GetString(2)),r.GetString(3),r.GetString(4),r.GetString(5),r.GetString(6),r.IsDBNull(7)?null:r.GetString(7),r.IsDBNull(8)?null:r.GetString(8),DateTime.SpecifyKind(r.GetDateTime(9),DateTimeKind.Utc),r.IsDBNull(10)?null:DateTime.SpecifyKind(r.GetDateTime(10),DateTimeKind.Utc),Convert.ToInt32(r.GetValue(11))));return result;
    }

    public async Task<IReadOnlyList<WebsiteSummary>> ListWebsitesAsync(PartnerApiPrincipal principal,CancellationToken token=default)
    {
        RequireScope(principal,"hosting.read");await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var cmd=conn.CreateCommand();cmd.CommandText=@"SELECT w.site_id,w.site_name,w.server_id,d.hostname,j.port,j.state,(j.state='leased' AND (j.lease_until_utc IS NULL OR j.lease_until_utc<=UTC_TIMESTAMP(6))),w.created_utc
FROM hosting_websites w JOIN provisioning_jobs j ON j.job_id=w.create_job_id JOIN hosting_domains d ON d.site_id=w.site_id AND d.domain_kind='primary'
WHERE w.tenant_id=@tenant ORDER BY w.created_utc DESC,w.site_id DESC LIMIT 200";cmd.Parameters.AddWithValue("@tenant",principal.TenantId);var result=new List<WebsiteSummary>();await using var r=await cmd.ExecuteReaderAsync(token);while(await r.ReadAsync(token))result.Add(new(Guid.Parse(r.GetString(0)),r.GetString(1),r.GetString(2),r.GetString(3),r.GetInt32(4),r.GetString(5),r.GetBoolean(6),DateTime.SpecifyKind(r.GetDateTime(7),DateTimeKind.Utc),r.IsDBNull(8)?null:DateTime.SpecifyKind(r.GetDateTime(8),DateTimeKind.Utc)));return result;
    }

    public static void RequireScope(PartnerApiPrincipal principal,string scope)
    {
        if(!principal.Scopes.Contains(scope))throw new PartnerScopeException();
    }

    private static async Task<bool> AuthorizeAdminAsync(MySqlConnection conn,MySqlTransaction tx,Guid account,Guid session,CancellationToken token){await using var s=conn.CreateCommand();s.Transaction=tx;s.CommandText="SELECT session_id FROM panel_sessions WHERE account_id=@a AND session_id=@s AND revoked_utc IS NULL AND expires_utc>UTC_TIMESTAMP(6) FOR UPDATE";s.Parameters.AddWithValue("@a",account.ToString("D"));s.Parameters.AddWithValue("@s",session.ToString("D"));if(await s.ExecuteScalarAsync(token) is null)return false;await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="SELECT account_id FROM panel_accounts WHERE account_id=@a AND enabled=1 AND role_name='Admin' FOR UPDATE";a.Parameters.AddWithValue("@a",account.ToString("D"));return await a.ExecuteScalarAsync(token) is not null;}
    private static async Task AuditAsync(MySqlConnection conn,MySqlTransaction tx,string actor,string action,string target,Guid correlation,CancellationToken token){await using var a=conn.CreateCommand();a.Transaction=tx;a.CommandText="INSERT INTO audit_events(event_id,occurred_utc,actor_id,action_name,target_id,outcome,correlation_id) VALUES(@e,UTC_TIMESTAMP(6),@a,@action,@target,'success',@c)";a.Parameters.AddWithValue("@e",Guid.NewGuid().ToString("D"));a.Parameters.AddWithValue("@a",actor);a.Parameters.AddWithValue("@action",action);a.Parameters.AddWithValue("@target",target);a.Parameters.AddWithValue("@c",correlation.ToString("D"));await a.ExecuteNonQueryAsync(token);}
    private static bool ValidId(string? value,int max)=>value is {Length:>0}&&value.Length<=max&&value.All(c=>char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.');
}

public sealed class PartnerScopeException() : Exception("Partner API scope denied.");
