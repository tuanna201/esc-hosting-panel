using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record AgentUsageSite(Guid SiteId,Guid? SubscriptionId,int StorageLayoutVersion,string DocumentRoot);
public sealed record AgentSiteUsage(Guid SiteId,ulong DiskBytes,ulong BandwidthMonthBytes,string BandwidthMonth,DateTime MeasuredUtc);

public sealed class MariaDbWebsiteUsageStore(string connectionString)
{
    public async Task<IReadOnlyList<AgentUsageSite>?> ListSitesAuthenticatedAsync(AgentIdentity identity,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256))return null;
        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"SELECT w.site_id,w.subscription_id,w.storage_layout_version,s.document_root
FROM hosting_websites w
JOIN website_hosting_settings s ON s.site_id=w.site_id
JOIN provisioning_jobs j ON j.job_id=w.create_job_id AND j.state='succeeded'
WHERE w.server_id=@server
ORDER BY w.site_id LIMIT 200";cmd.Parameters.AddWithValue("@server",identity.ServerId);
        var result = new List<AgentUsageSite>();
        await using (var reader = await cmd.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
                result.Add(new(Guid.Parse(reader.GetString(0)),
                    reader.IsDBNull(1) ? null : Guid.Parse(reader.GetString(1)),
                    reader.GetByte(2), reader.GetString(3)));
        }
        await tx.CommitAsync(token);return result;
    }

    public async Task<bool> PutAuthenticatedAsync(AgentIdentity identity,IReadOnlyList<AgentSiteUsage> usage,CancellationToken token=default)
    {
        if(identity.Platform!="windows"||string.IsNullOrEmpty(identity.CertificateSha256)||usage is null||usage.Count>200)return false;
        var now=DateTime.UtcNow;
        foreach(var item in usage)
        {
            if(item.SiteId==Guid.Empty||item.MeasuredUtc.Kind!=DateTimeKind.Utc||item.MeasuredUtc<now.AddMinutes(-15)||item.MeasuredUtc>now.AddMinutes(2)||
               item.BandwidthMonth.Length!=7||item.BandwidthMonth[4]!='-'||!int.TryParse(item.BandwidthMonth[..4],out var year)||!int.TryParse(item.BandwidthMonth[5..],out var month)||
               year is <2020 or >2200||month is <1 or >12)
                return false;
        }
        if(usage.Select(x=>x.SiteId).Distinct().Count()!=usage.Count)return false;

        await using var conn=MariaDbConnections.Create(connectionString);await conn.OpenAsync(token);await using var tx=await conn.BeginTransactionAsync(token);
        if(!await MariaDbAgentStore.LockIdentityAsync(conn,tx,identity.ServerId,identity.CertificateSha256,token))return false;

        var touchedSubscriptions=new HashSet<Guid>();
        foreach(var item in usage)
        {
            await using(var site=conn.CreateCommand())
            {
                site.Transaction=tx;site.CommandText="SELECT subscription_id FROM hosting_websites WHERE site_id=@site AND server_id=@server FOR UPDATE";
                site.Parameters.AddWithValue("@site",item.SiteId.ToString("D"));site.Parameters.AddWithValue("@server",identity.ServerId);
                var value=await site.ExecuteScalarAsync(token);if(value is null)return false;
                if(value is string subscription)touchedSubscriptions.Add(Guid.Parse(subscription));
            }
            await using(var upsert=conn.CreateCommand()){upsert.Transaction=tx;upsert.CommandText=@"INSERT INTO website_resource_usage(site_id,disk_bytes,bandwidth_month_bytes,bandwidth_month,measured_utc)
VALUES(@site,@disk,@bandwidth,@month,@measured)
ON DUPLICATE KEY UPDATE disk_bytes=VALUES(disk_bytes),bandwidth_month_bytes=VALUES(bandwidth_month_bytes),bandwidth_month=VALUES(bandwidth_month),measured_utc=VALUES(measured_utc)";
                upsert.Parameters.AddWithValue("@site",item.SiteId.ToString("D"));upsert.Parameters.AddWithValue("@disk",item.DiskBytes);upsert.Parameters.AddWithValue("@bandwidth",item.BandwidthMonthBytes);upsert.Parameters.AddWithValue("@month",item.BandwidthMonth);upsert.Parameters.AddWithValue("@measured",item.MeasuredUtc);await upsert.ExecuteNonQueryAsync(token);}
            await using(var sample=conn.CreateCommand()){sample.Transaction=tx;sample.CommandText="INSERT INTO website_usage_samples(sample_id,site_id,disk_bytes,bandwidth_month_bytes,bandwidth_month,measured_utc) VALUES(@id,@site,@disk,@bandwidth,@month,@measured)";sample.Parameters.AddWithValue("@id",Guid.NewGuid().ToString("D"));sample.Parameters.AddWithValue("@site",item.SiteId.ToString("D"));sample.Parameters.AddWithValue("@disk",item.DiskBytes);sample.Parameters.AddWithValue("@bandwidth",item.BandwidthMonthBytes);sample.Parameters.AddWithValue("@month",item.BandwidthMonth);sample.Parameters.AddWithValue("@measured",item.MeasuredUtc);await sample.ExecuteNonQueryAsync(token);}
        }
        foreach(var subscriptionId in touchedSubscriptions)
            await MariaDbQuotaSuspension.ReconcileAsync(conn,tx,subscriptionId,identity.ServerId,token);
        await tx.CommitAsync(token);return true;
    }
}
