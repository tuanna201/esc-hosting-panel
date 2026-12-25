using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal static class IisSslBindingAction
{
    // uploaded=true is the customer-certificate path: it has its own gate (ESC_AGENT_SSL_UPLOAD=1) and matches the hostname against the
    // certificate's SAN names (wildcards included) instead of the single CN an ACME order produces.
    internal static (string Sha256, DateTime NotAfterUtc) Install(Guid siteId, string hostname, byte[] pfx, string pfxPassword, bool uploaded = false)
    {
        if (uploaded ? Environment.GetEnvironmentVariable("ESC_AGENT_SSL_UPLOAD") != "1"
                     : Environment.GetEnvironmentVariable("ESC_AGENT_LAB_ACME_STAGING") != "DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException(uploaded ? "Certificate upload gate is disabled." : "ACME staging gate is disabled.");
        if (siteId == Guid.Empty || string.IsNullOrWhiteSpace(hostname) || pfx is not { Length: > 0 and <= 131072 })
            throw new ArgumentException("Invalid certificate installation request.");

        using var certificate = X509CertificateLoader.LoadPkcs12(
            pfx, pfxPassword,
            X509KeyStorageFlags.EphemeralKeySet);
        if (!certificate.HasPrivateKey || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow.AddDays(1) ||
            !(uploaded ? Esc.Panel.Core.CertificateUploadValidator.NameMatches(certificate, hostname)
                       : string.Equals(certificate.GetNameInfo(X509NameType.DnsName, false), hostname, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Issued certificate does not match the requested hostname.");

        var sha256 = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var name = IisPoolCreateStep.PoolName(siteId);
        var httpsInfo = "*:443:" + hostname.ToLowerInvariant();
        var hash = certificate.GetCertHash();
        const string storeName = nameof(StoreName.My);
        BindingSnapshot? previous;
        using (var manager = new ServerManager())
        {
            var site = manager.Sites[name] ?? throw new InvalidOperationException("Managed IIS site is missing.");
            if (!site.Bindings.Any(b => string.Equals(b.Protocol, "http", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(b.BindingInformation, "*:80:" + hostname, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Expected HTTP hostname binding is missing.");

            if (manager.Sites.Where(s => !string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                .Any(other => FindHttps(other, httpsInfo) is not null))
                throw new InvalidOperationException("HTTPS SNI hostname is already owned by another site.");

            var binding = FindHttps(site, httpsInfo);
            previous = binding is null ? null : new(binding.CertificateHash?.ToArray(), binding.CertificateStoreName, binding.SslFlags);
            if (previous is not null && previous.Flags != SslFlags.Sni)
                throw new InvalidOperationException("The existing HTTPS binding is not a managed SNI binding.");

            using (var store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadWrite);
                var existing = store.Certificates.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, validOnly: false);
                try
                {
                    if (!existing.Cast<X509Certificate2>().Any(c => c.HasPrivateKey))
                    {
                        using var persistent = X509CertificateLoader.LoadPkcs12(pfx, pfxPassword,
                            X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
                        store.Add(persistent);
                    }
                }
                finally { foreach (var entry in existing) entry.Dispose(); }
            }

            if (binding is null) binding = site.Bindings.Add(httpsInfo, hash, storeName);
            else
            {
                binding.CertificateHash = hash;
                binding.CertificateStoreName = storeName;
            }
            binding.SslFlags = SslFlags.Sni;
            try
            {
                manager.CommitChanges();
                using var verify = new ServerManager();
                var siteAfter = verify.Sites[name];
                var installed = siteAfter is null ? null : FindHttps(siteAfter, httpsInfo);
                if (!Matches(installed, hash, storeName, SslFlags.Sni))
                    throw new InvalidOperationException("The new HTTPS binding could not be verified.");
            }
            catch (Exception installationError)
            {
                try { RestoreBinding(name, httpsInfo, previous, hash, storeName); }
                catch (Exception rollbackError)
                {
                    throw new AggregateException("HTTPS binding update and rollback both require review.",
                        installationError, rollbackError);
                }
                throw;
            }
        }

        return (sha256, certificate.NotAfter.ToUniversalTime());
    }

    private sealed record BindingSnapshot(byte[]? Hash, string? Store, SslFlags Flags);

    private static Binding? FindHttps(Site site, string bindingInfo) =>
        site.Bindings.FirstOrDefault(b => string.Equals(b.Protocol, "https", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.BindingInformation, bindingInfo, StringComparison.OrdinalIgnoreCase));

    private static bool Matches(Binding? binding, byte[]? hash, string? store, SslFlags flags) =>
        binding is not null && binding.SslFlags == flags &&
        string.Equals(binding.CertificateStoreName, store, StringComparison.OrdinalIgnoreCase) &&
        (binding.CertificateHash ?? []).AsSpan().SequenceEqual(hash ?? []);

    private static void RestoreBinding(string siteName, string bindingInfo, BindingSnapshot? previous, byte[] installedHash, string store)
    {
        using var manager = new ServerManager();
        var site = manager.Sites[siteName] ?? throw new InvalidOperationException("Could not find the IIS site to restore.");
        var current = FindHttps(site, bindingInfo);
        if (previous is null && current is null) return;
        if (previous is not null && Matches(current, previous.Hash, previous.Store, previous.Flags)) return;
        if (!Matches(current, installedHash, store, SslFlags.Sni))
            throw new InvalidOperationException("The IIS binding changed during renewal.");
        if (previous is null) site.Bindings.Remove(current!);
        else
        {
            current!.CertificateHash = previous.Hash;
            current.CertificateStoreName = previous.Store;
            current.SslFlags = previous.Flags;
        }
        manager.CommitChanges();
    }
}
