using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal static class IisSslBindingAction
{
    internal static (string Sha256, DateTime NotAfterUtc) Install(Guid siteId, string hostname, byte[] pfx, string pfxPassword)
    {
        if (Environment.GetEnvironmentVariable("ESC_AGENT_LAB_ACME_STAGING") != "DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("ACME staging gate is disabled.");
        if (siteId == Guid.Empty || string.IsNullOrWhiteSpace(hostname) || pfx is not { Length: > 0 and <= 131072 })
            throw new ArgumentException("Invalid certificate installation request.");

        using var certificate = X509CertificateLoader.LoadPkcs12(
            pfx, pfxPassword,
            X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet);
        if (!certificate.HasPrivateKey || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow.AddDays(1) ||
            !string.Equals(certificate.GetNameInfo(X509NameType.DnsName, false), hostname, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Issued certificate does not match the requested hostname.");

        var sha256 = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        using (var store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
        {
            store.Open(OpenFlags.ReadWrite);
            var existing = store.Certificates.Cast<X509Certificate2>()
                .FirstOrDefault(c => CryptographicOperations.FixedTimeEquals(SHA256.HashData(c.RawData), SHA256.HashData(certificate.RawData)));
            if (existing is null) store.Add(certificate);
            else existing.Dispose();
        }

        var name = IisPoolCreateStep.PoolName(siteId);
        var httpsInfo = "*:443:" + hostname.ToLowerInvariant();
        using (var manager = new ServerManager())
        {
            var site = manager.Sites[name] ?? throw new InvalidOperationException("Managed IIS site is missing.");
            if (!site.Bindings.Any(b => string.Equals(b.Protocol, "http", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(b.BindingInformation, "*:80:" + hostname, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Expected HTTP hostname binding is missing.");

            if (manager.Sites.Where(s => !string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(s => s.Bindings)
                .Any(b => string.Equals(b.Protocol, "https", StringComparison.OrdinalIgnoreCase) &&
                          string.Equals(b.BindingInformation, httpsInfo, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("HTTPS SNI hostname is already owned by another site.");

            var binding = site.Bindings.FirstOrDefault(b =>
                string.Equals(b.Protocol, "https", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(b.BindingInformation, httpsInfo, StringComparison.OrdinalIgnoreCase));

            if (binding is null)
            {
                binding = site.Bindings.Add(httpsInfo, certificate.GetCertHash(), StoreName.My.ToString());
                binding.SslFlags = SslFlags.Sni;
            }
            else
            {
                binding.CertificateHash = certificate.GetCertHash();
                binding.CertificateStoreName = StoreName.My.ToString();
                binding.SslFlags = SslFlags.Sni;
            }
            manager.CommitChanges();
        }

        using var verify = new ServerManager();
        var verified = verify.Sites[name]?.Bindings.FirstOrDefault(b =>
            string.Equals(b.Protocol, "https", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(b.BindingInformation, httpsInfo, StringComparison.OrdinalIgnoreCase));
        if (verified is null || verified.SslFlags != SslFlags.Sni ||
            !CryptographicOperations.FixedTimeEquals(verified.CertificateHash, certificate.GetCertHash()))
            throw new InvalidOperationException("HTTPS binding verification failed; inspect IIS manually.");

        return (sha256, certificate.NotAfter.ToUniversalTime());
    }
}
