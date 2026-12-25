using MySqlConnector;

namespace Esc.Panel.Data;

public sealed record HostingQuota(
    Guid SubscriptionId,
    Guid PlanId,
    string PlanCode,
    string PlanName,
    int MaxWebsites,
    int MaxDomainsPerSite,
    int MaxDatabasesPerSite,
    int MaxBackupSetsPerSite,
    int MaxScheduledTasksPerSite,
    int MaxTransferAccountsPerSite,
    int DiskQuotaMb,
    int BandwidthQuotaMbMonth,
    int DatabaseQuotaMb,
    int BackupRetentionDays,
    int CpuLimitPercent,
    int PrivateMemoryMb,
    bool AllowPhp,
    bool AllowAspnet,
    bool AllowSsl);

internal static class MariaDbHostingQuota
{
    // Read per call so tests and operators can flip it; off by default.
    internal static bool AddOnsEnabled => Environment.GetEnvironmentVariable("ESC_PANEL_ADDONS")=="1";

    internal static async Task<HostingQuota?> LockSubscriptionAsync(
        MySqlConnection conn, MySqlTransaction tx, string tenantId, Guid subscriptionId, CancellationToken token)
    {
        if (subscriptionId == Guid.Empty) return null;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        // Add-ons (ESC_PANEL_ADDONS=1) raise the plan limits: plan + sum(extra * quantity), capped to the column range; permissions are plan OR any grant.
        string Extra(string column, ulong cap, string plan) => AddOnsEnabled
            ? $"CAST(LEAST({cap},{plan}+COALESCE((SELECT SUM(a.{column}*sa.quantity) FROM subscription_addons sa JOIN service_addons a ON a.addon_id=sa.addon_id AND a.enabled=1 WHERE sa.subscription_id=s.subscription_id),0)) AS UNSIGNED)"
            : plan;
        string Grant(string column, string plan) => AddOnsEnabled
            ? $"({plan} OR EXISTS(SELECT 1 FROM subscription_addons sa JOIN service_addons a ON a.addon_id=sa.addon_id AND a.enabled=1 WHERE sa.subscription_id=s.subscription_id AND a.{column}=1))"
            : plan;
        cmd.CommandText=$@"SELECT s.subscription_id,p.plan_id,p.plan_code,p.display_name,
{Extra("extra_websites",65535,"p.max_websites")},{Extra("extra_domains_per_site",65535,"p.max_domains_per_site")},{Extra("extra_databases_per_site",65535,"p.max_databases_per_site")},{Extra("extra_backup_sets_per_site",65535,"p.max_backup_sets_per_site")},
{Extra("extra_scheduled_tasks_per_site",65535,"p.max_scheduled_tasks_per_site")},{Extra("extra_transfer_accounts_per_site",65535,"p.max_transfer_accounts_per_site")},{Extra("extra_disk_mb",2147483647,"p.disk_quota_mb")},{Extra("extra_bandwidth_mb_month",2147483647,"p.bandwidth_quota_mb_month")},
{Extra("extra_database_mb",2147483647,"p.database_quota_mb")},p.backup_retention_days,p.cpu_limit_percent,p.private_memory_mb,{Grant("grant_php","p.allow_php")},{Grant("grant_aspnet","p.allow_aspnet")},{Grant("grant_ssl","p.allow_ssl")}
FROM hosting_subscriptions s
JOIN hosting_service_plans p ON p.plan_id=s.plan_id AND p.enabled=1
WHERE s.subscription_id=@subscription AND s.tenant_id=@tenant AND s.status='active'
AND s.starts_utc<=UTC_TIMESTAMP(6) AND (s.ends_utc IS NULL OR s.ends_utc>UTC_TIMESTAMP(6))
FOR UPDATE";
        cmd.Parameters.AddWithValue("@subscription",subscriptionId.ToString("D"));cmd.Parameters.AddWithValue("@tenant",tenantId);
        await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return null;
        return new(
            Guid.Parse(r.GetString(0)),Guid.Parse(r.GetString(1)),r.GetString(2),r.GetString(3),
            r.GetUInt16(4),r.GetUInt16(5),r.GetUInt16(6),r.GetUInt16(7),r.GetUInt16(8),r.GetUInt16(9),
            checked((int)r.GetUInt32(10)),checked((int)r.GetUInt32(11)),checked((int)r.GetUInt32(12)),
            r.GetUInt16(13),r.GetByte(14),checked((int)r.GetUInt32(15)),r.GetBoolean(16),r.GetBoolean(17),r.GetBoolean(18));
    }

    internal static async Task<HostingQuota?> LockSiteQuotaAsync(
        MySqlConnection conn,MySqlTransaction tx,string tenantId,Guid siteId,CancellationToken token)
    {
        await using var site=conn.CreateCommand();site.Transaction=tx;
        site.CommandText="SELECT subscription_id FROM hosting_websites WHERE site_id=@site AND tenant_id=@tenant FOR UPDATE";
        site.Parameters.AddWithValue("@site",siteId.ToString("D"));site.Parameters.AddWithValue("@tenant",tenantId);
        var value=await site.ExecuteScalarAsync(token);
        if(value is null||value is DBNull)return null;
        var quota=await LockSubscriptionAsync(conn,tx,tenantId,Guid.Parse((string)value),token);
        if(quota is null)throw new SubscriptionUnavailableException();
        return quota;
    }

    internal static async Task<bool> WithinMeasuredResourceLimitsAsync(MySqlConnection conn,MySqlTransaction tx,HostingQuota quota,CancellationToken token)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText=@"SELECT
COALESCE(SUM(u.disk_bytes),0),
COALESCE(SUM(CASE WHEN u.bandwidth_month=DATE_FORMAT(UTC_TIMESTAMP(),'%Y-%m') THEN u.bandwidth_month_bytes ELSE 0 END),0)
FROM hosting_websites w LEFT JOIN website_resource_usage u ON u.site_id=w.site_id
WHERE w.subscription_id=@subscription";
        cmd.Parameters.AddWithValue("@subscription",quota.SubscriptionId.ToString("D"));
        await using var r=await cmd.ExecuteReaderAsync(token);if(!await r.ReadAsync(token))return true;
        var disk=Convert.ToUInt64(r.GetValue(0));var bandwidth=Convert.ToUInt64(r.GetValue(1));
        var diskLimit=checked((ulong)quota.DiskQuotaMb*1024UL*1024UL);
        var bandwidthLimit=checked((ulong)quota.BandwidthQuotaMbMonth*1024UL*1024UL);
        return disk<=diskLimit&&bandwidth<=bandwidthLimit;
    }

    internal static async Task<bool> CanWriteBytesAsync(MySqlConnection conn,MySqlTransaction tx,HostingQuota quota,ulong additionalBytes,CancellationToken token)
    {
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=@"SELECT COALESCE(SUM(u.disk_bytes),0)
FROM hosting_websites w LEFT JOIN website_resource_usage u ON u.site_id=w.site_id
WHERE w.subscription_id=@subscription";
        cmd.Parameters.AddWithValue("@subscription",quota.SubscriptionId.ToString("D"));
        var current=Convert.ToUInt64(await cmd.ExecuteScalarAsync(token));
        var limit=checked((ulong)quota.DiskQuotaMb*1024UL*1024UL);
        return current<=limit&&additionalBytes<=limit-current;
    }

    internal static async Task<bool> CanAddWebsiteAsync(MySqlConnection conn,MySqlTransaction tx,HostingQuota quota,CancellationToken token)
    {
        if(!await WithinMeasuredResourceLimitsAsync(conn,tx,quota,token))return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="SELECT COUNT(*) FROM hosting_websites WHERE subscription_id=@subscription";
        cmd.Parameters.AddWithValue("@subscription",quota.SubscriptionId.ToString("D"));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token))<quota.MaxWebsites;
    }

    internal static async Task<bool> CanAddDomainAsync(MySqlConnection conn,MySqlTransaction tx,Guid siteId,HostingQuota quota,CancellationToken token)
    {
        if(!await WithinMeasuredResourceLimitsAsync(conn,tx,quota,token))return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT COUNT(*) FROM hosting_domains WHERE site_id=@site";cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token))<quota.MaxDomainsPerSite;
    }

    internal static async Task<bool> CanAddDatabaseAsync(MySqlConnection conn,MySqlTransaction tx,Guid siteId,HostingQuota quota,int requestedQuotaMb,CancellationToken token)
    {
        if(!await WithinMeasuredResourceLimitsAsync(conn,tx,quota,token))return false;
        if(requestedQuotaMb>quota.DatabaseQuotaMb)return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT COUNT(*) FROM website_databases WHERE site_id=@site AND state<>'deleted'";cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token))<quota.MaxDatabasesPerSite;
    }

    internal static async Task<bool> CanAddBackupAsync(MySqlConnection conn,MySqlTransaction tx,Guid siteId,HostingQuota quota,int retentionDays,CancellationToken token)
    {
        if(!await WithinMeasuredResourceLimitsAsync(conn,tx,quota,token))return false;
        if(retentionDays>quota.BackupRetentionDays)return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT COUNT(*) FROM hosting_backup_sets WHERE site_id=@site AND state NOT IN('deleted')";cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token))<quota.MaxBackupSetsPerSite;
    }

    internal static async Task<bool> CanAddScheduledTaskAsync(MySqlConnection conn,MySqlTransaction tx,Guid siteId,HostingQuota quota,CancellationToken token)
    {
        if(!await WithinMeasuredResourceLimitsAsync(conn,tx,quota,token))return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT COUNT(*) FROM website_scheduled_tasks WHERE site_id=@site";cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token))<quota.MaxScheduledTasksPerSite;
    }

    internal static async Task<bool> CanAddTransferAccountAsync(MySqlConnection conn,MySqlTransaction tx,Guid siteId,HostingQuota quota,CancellationToken token)
    {
        if(!await WithinMeasuredResourceLimitsAsync(conn,tx,quota,token))return false;
        await using var cmd=conn.CreateCommand();cmd.Transaction=tx;cmd.CommandText="SELECT COUNT(*) FROM website_transfer_access WHERE site_id=@site";cmd.Parameters.AddWithValue("@site",siteId.ToString("D"));
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token))<quota.MaxTransferAccountsPerSite;
    }
}
