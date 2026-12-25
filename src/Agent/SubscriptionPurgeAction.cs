using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Esc.Panel.Core;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal sealed record PurgeDatabaseItem(Guid DatabaseId, string Engine, string DatabaseName, string LoginName);
internal sealed record PurgeTransferItem(Guid AccessId, string Protocol, string LoginName);
internal sealed record PurgeBackupItem(Guid BackupId, bool OwnsArtifacts, string StorageProvider, string? StorageEndpoint, string? StorageRegion, string? StorageBucket, string StoragePrefix);
internal sealed record PurgeCertificateItem(Guid OrderId, string Hostname, string CertificateSha256, bool SharedElsewhere);
internal sealed record PurgeLease(Guid OperationId, Guid LeaseToken, Guid RemovalId, Guid SiteId, Guid SubscriptionId, int StorageLayoutVersion,
    IReadOnlyList<string> Hostnames, IReadOnlyList<PurgeDatabaseItem> Databases, IReadOnlyList<PurgeTransferItem> Transfer,
    IReadOnlyList<PurgeBackupItem> Backups, IReadOnlyList<PurgeCertificateItem> Certificates, bool LastSiteOfSubscription, DateTime ExpiresUtc);

/// <summary>
/// Irreversible deletion of one website's customer data after its IIS site is gone: transfer accounts, certificates,
/// databases, backups and finally the site folder. Every item is confined to the exact IDs/names in the lease, is
/// idempotent (already gone = "absent"), and reports its own outcome. Nothing runs unless two explicit gates are set:
/// the Agent's production/lab execution policy and ESC_AGENT_SUBSCRIPTION_DATA_DELETION=1.
/// </summary>
internal static class SubscriptionPurgeAction
{
    internal static bool Enabled => Environment.GetEnvironmentVariable("ESC_AGENT_SUBSCRIPTION_DATA_DELETION") == "1" && AgentExecutionPolicy.Allows("ESC_AGENT_LAB_SUBSCRIPTION_PURGE");

    internal static async Task<IReadOnlyList<PurgeItemReport>> ExecuteAsync(string privateRoot, PurgeLease lease, CancellationToken token)
    {
        if (!Enabled) throw new InvalidOperationException("Subscription data deletion is not enabled on this Agent.");
        if (lease.SiteId == Guid.Empty || lease.SubscriptionId == Guid.Empty || lease.RemovalId == Guid.Empty || !Path.IsPathFullyQualified(privateRoot))
            throw new ArgumentException("Invalid purge lease.");
        var reports = new List<PurgeItemReport>();
        var folder = SubscriptionPurgeNames.SiteFolder(lease.SiteId);
        if (IisStillPresent(folder)) return [new("site", lease.SiteId.ToString("D"), PurgeItemReport.Refused, "iis_site_present")];

        var parent = SubscriptionPurgeNames.SiteParent(privateRoot, lease.SubscriptionId, lease.StorageLayoutVersion);
        var siblings = SiblingGuard.Capture(parent, folder, ".esc-identities");
        var delay = TimeSpan.FromMilliseconds(Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("ESC_AGENT_PURGE_ITEM_DELAY_MS"), out var ms) ? ms : 1000, 0, 60000));

        async Task Run(string kind, string id, Func<Task<string>> action)
        {
            token.ThrowIfCancellationRequested();
            try { reports.Add(new(kind, id, await action())); }
            catch (PurgeRefusedException refused) { reports.Add(new(kind, id, PurgeItemReport.Refused, refused.Code)); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) { reports.Add(new(kind, id, PurgeItemReport.Failed, "error_" + error.GetType().Name)); }
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
        }

        foreach (var access in lease.Transfer)
            await Run("transfer", access.AccessId.ToString("D"), () => Task.FromResult(access.Protocol switch
            {
                "ftp" => WindowsFtpAccessAction.Remove(lease.SiteId, parent, access.LoginName),
                "sftp" => WindowsSftpAccessAction.Remove(lease.SiteId, parent, access.LoginName),
                _ => throw new PurgeRefusedException("bad_protocol")
            }));
        foreach (var certificate in lease.Certificates)
            await Run("certificate", certificate.OrderId.ToString("D"), () => Task.FromResult(RemoveCertificate(certificate, lease.Hostnames)));
        foreach (var database in lease.Databases)
            await Run("database", database.DatabaseId.ToString("D"), () => SubscriptionPurgeDatabases.DropAsync(database.DatabaseId, database.Engine, database.DatabaseName, database.LoginName, token));
        foreach (var backup in lease.Backups)
            await Run("backup", backup.BackupId.ToString("D"), () => DeleteBackupAsync(lease.SiteId, backup, token));
        await Run("files", lease.SiteId.ToString("D"), () => Task.FromResult(SafeSiteTreeDeleter.Delete(privateRoot, parent, folder,
            () => { if (delay > TimeSpan.Zero) Thread.Sleep((int)Math.Min(delay.TotalMilliseconds, 5000)); }).Outcome));

        // Consistency check: nothing next to the site folder may have changed.
        await Run("consistency", "siblings", () =>
        {
            SiblingGuard.RequireUnchanged(siblings, parent, folder, ".esc-identities");
            return Task.FromResult(PurgeItemReport.Absent);
        });
        if (lease.LastSiteOfSubscription && lease.StorageLayoutVersion == 2 && reports.All(r => r.IsGone || r.Outcome == PurgeItemReport.Skipped))
            await Run("folders", lease.SubscriptionId.ToString("D"), () => Task.FromResult(SiblingGuard.RemoveEmptySubscriptionFolders(privateRoot, lease.SubscriptionId) > 0 ? PurgeItemReport.Deleted : PurgeItemReport.Absent));
        return reports;
    }

    internal static bool Succeeded(IReadOnlyList<PurgeItemReport> reports) =>
        reports.Count > 0 && reports.All(r => r.IsGone || r.Outcome == PurgeItemReport.Skipped);

    private static bool IisStillPresent(string name)
    {
        using var manager = new ServerManager();
        return manager.Sites[name] is not null || manager.ApplicationPools[name] is not null;
    }

    private static string RemoveCertificate(PurgeCertificateItem item, IReadOnlyList<string> siteHostnames)
    {
        if (item.SharedElsewhere) return PurgeItemReport.Skipped;
        if (item.CertificateSha256.Length != 64 || !item.CertificateSha256.All(char.IsAsciiHexDigit)) throw new PurgeRefusedException("bad_certificate_hash");
        var allowed = new HashSet<string>(siteHostnames.Select(h => h.ToLowerInvariant()), StringComparer.Ordinal);
        if (allowed.Count == 0) throw new PurgeRefusedException("no_site_hostnames");
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        var matches = store.Certificates.Cast<X509Certificate2>()
            .Where(c => string.Equals(Convert.ToHexString(SHA256.HashData(c.RawData)), item.CertificateSha256, StringComparison.OrdinalIgnoreCase)).ToArray();
        try
        {
            if (matches.Length == 0) return PurgeItemReport.Absent;
            foreach (var certificate in matches)
            {
                var names = CertificateNames(certificate);
                if (names.Count == 0 || !names.All(allowed.Contains)) throw new PurgeRefusedException("certificate_names_outside_site");
                using var manager = new ServerManager();
                var hash = certificate.GetCertHash();
                if (manager.Sites.Any(s => s.Bindings.Any(b => b.CertificateHash is { Length: > 0 } h && h.AsSpan().SequenceEqual(hash))))
                    throw new PurgeRefusedException("certificate_in_use");
            }
            foreach (var certificate in matches)
            {
                store.Remove(certificate);
                try { if (certificate.GetRSAPrivateKey() is RSACng cng) cng.Key.Delete(); } catch { /* the key container may not be deletable; the certificate itself is gone */ }
            }
            return PurgeItemReport.Deleted;
        }
        finally { foreach (var certificate in matches) certificate.Dispose(); }
    }

    private static HashSet<string> CertificateNames(X509Certificate2 certificate)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var extension in certificate.Extensions)
            if (extension.Oid?.Value == "2.5.29.17")
                foreach (var dns in new X509SubjectAlternativeNameExtension(extension.RawData, extension.Critical).EnumerateDnsNames()) names.Add(dns.ToLowerInvariant());
        if (names.Count == 0 && certificate.GetNameInfo(X509NameType.DnsName, false) is { Length: > 0 } cn) names.Add(cn.ToLowerInvariant());
        return names;
    }

    private static async Task<string> DeleteBackupAsync(Guid siteId, PurgeBackupItem backup, CancellationToken token)
    {
        if (!backup.OwnsArtifacts) return PurgeItemReport.Absent; // a migration clone only references another set's bytes
        AgentExecutionPolicy.Require("ESC_AGENT_LAB_BACKUP", "Backup deletion");
        var backupRoot = Environment.GetEnvironmentVariable(AgentExecutionPolicy.Variable("ESC_AGENT_PRODUCTION_BACKUP_ROOT", "ESC_AGENT_LAB_BACKUP_ROOT"));
        if (string.IsNullOrWhiteSpace(backupRoot) || !Path.IsPathFullyQualified(backupRoot) || !Directory.Exists(backupRoot)) throw new PurgeRefusedException("backup_root_missing");
        var root = new DirectoryInfo(Path.GetFullPath(backupRoot));
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0) throw new PurgeRefusedException("backup_root_is_link");
        await BackupStorageAction.DeleteSetAsync(new BackupStorageConfig(backup.StorageProvider, backup.StorageEndpoint, backup.StorageRegion, backup.StorageBucket, backup.StoragePrefix),
            root.FullName, siteId, backup.BackupId, token);
        if (backup.StorageProvider == "local")
        {
            var set = Path.Combine(root.FullName, siteId.ToString("N"), backup.BackupId.ToString("N"));
            if (Directory.Exists(set)) throw new InvalidOperationException("Backup set still present.");
            var siteBackups = new DirectoryInfo(Path.Combine(root.FullName, siteId.ToString("N")));
            if (siteBackups.Exists && siteBackups.LinkTarget is null && (siteBackups.Attributes & FileAttributes.ReparsePoint) == 0 && !siteBackups.EnumerateFileSystemInfos().Any()) siteBackups.Delete(false);
        }
        return PurgeItemReport.Deleted;
    }
}
