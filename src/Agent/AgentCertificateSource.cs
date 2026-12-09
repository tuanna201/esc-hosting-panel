using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Esc.Panel.Agent;

// Prefer a non-exportable private key in LocalMachine/My. The service identity
// receives read access to that key through Windows certificate management.
internal static class AgentCertificateSource
{
    internal static X509Certificate2 LoadClient()
    {
        var pin = Environment.GetEnvironmentVariable("ESC_AGENT_CLIENT_CERT_SHA256");
        var path = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_CLIENT_PFX");
        var password = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_CLIENT_PFX_PASSWORD");
        if (!string.IsNullOrWhiteSpace(pin))
        {
            if (!string.IsNullOrEmpty(path) || !string.IsNullOrEmpty(password))
                throw new InvalidOperationException("Choose one certificate source.");
            if (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit))
                throw new InvalidOperationException("Invalid certificate fingerprint.");
            var expected = Convert.FromHexString(pin);
            using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
            store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
            var certificates = store.Certificates;
            try
            {
                var matches = certificates.Cast<X509Certificate2>().Where(c =>
                    CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(c.RawData))).ToArray();
                if (matches.Length != 1 || !matches[0].HasPrivateKey ||
                    DateTime.UtcNow < matches[0].NotBefore.ToUniversalTime() ||
                    DateTime.UtcNow > matches[0].NotAfter.ToUniversalTime())
                    throw new InvalidOperationException("Client certificate unavailable.");
                return new X509Certificate2(matches[0]);
            }
            finally { foreach (var cert in certificates) cert.Dispose(); }
        }
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrEmpty(password) || !Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Lab certificate configuration missing.");
        return X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.UserKeySet);
    }
}
