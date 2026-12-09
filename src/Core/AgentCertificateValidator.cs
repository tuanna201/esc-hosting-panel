using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
namespace Esc.Panel.Core;
public static class AgentCertificateValidator
{
    private const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";
    // The pin is a server-controlled SHA-256 hash of the entire enrolled leaf certificate.
    // Enrollment, revocation policy and TLS handshake remain the host application's responsibility.
    public static bool Validate(X509Certificate2? client, X509Certificate2? trustedRoot, string? expectedSha256, DateTimeOffset now, bool requireOnlineRevocation = false)
    {
        if (client is null || trustedRoot is null || string.IsNullOrWhiteSpace(expectedSha256)) return false;
        var roots = trustedRoot.Extensions.OfType<X509BasicConstraintsExtension>().ToArray();
        if (roots.Length != 1 || !roots[0].CertificateAuthority) return false;
        var rootUsage = trustedRoot.Extensions.OfType<X509KeyUsageExtension>().ToArray();
        if (rootUsage.Length > 1 || (rootUsage.Length == 1 && (rootUsage[0].KeyUsages & X509KeyUsageFlags.KeyCertSign) == 0)) return false;
        byte[] expected;
        try { expected = Convert.FromHexString(expectedSha256); } catch (FormatException) { return false; }
        if (expected.Length != 32 || !CryptographicOperations.FixedTimeEquals(expected, SHA256.HashData(client.RawData))) return false;
        if (now.UtcDateTime < client.NotBefore.ToUniversalTime() || now.UtcDateTime > client.NotAfter.ToUniversalTime()) return false;
        var extensions = client.Extensions.OfType<X509EnhancedKeyUsageExtension>().ToArray();
        if (extensions.Length != 1 || !extensions[0].EnhancedKeyUsages.Cast<Oid>().Any(x => x.Value == ClientAuthenticationOid)) return false;
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(trustedRoot);
        chain.ChainPolicy.VerificationTime = now.UtcDateTime;
        // Disconnected alpha only: check revocation externally before enabling remote communication.
        chain.ChainPolicy.RevocationMode = requireOnlineRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
        chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
        chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(5);
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthenticationOid));
        return chain.Build(client);
    }
}
