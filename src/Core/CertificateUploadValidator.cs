using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Esc.Panel.Core;

// Result of validating a customer-supplied certificate. Pfx/PfxPassword are a normalized re-export (leaf + intermediates, random password)
// so the original upload and its password are never stored. Error is a short stable code, never key material or the uploaded text.
public sealed record CertificateUploadResult(string? Error, byte[]? Pfx = null, string? PfxPassword = null, string? Sha256 = null, DateTime NotAfterUtc = default, string? Subject = null)
{
    public bool Ok => Error is null;
}

public static class CertificateUploadValidator
{
    public const int MaxPfxBytes = 65536;
    public const int MaxPemBytes = 32768;
    public const int MaxPasswordChars = 256;
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string AnyEkuOid = "2.5.29.37.0";

    // Exactly one of (pfx) or (certPem + keyPem [+ chainPem]) must be supplied. customRoots replaces the OS trust store (tests, private labs).
    public static CertificateUploadResult Validate(byte[]? pfx, string? pfxPassword, string? certPem, string? keyPem, string? chainPem,
        string hostname, DateTime nowUtc, X509Certificate2Collection? customRoots = null)
    {
        if (string.IsNullOrWhiteSpace(hostname) || nowUtc.Kind != DateTimeKind.Utc) return new("invalid-request");
        var havePfx = pfx is { Length: > 0 };
        var havePem = !string.IsNullOrWhiteSpace(certPem) || !string.IsNullOrWhiteSpace(keyPem);
        if (havePfx == havePem) return new("invalid-request");
        if (havePfx && pfx!.Length > MaxPfxBytes) return new("too-large");
        if ((certPem?.Length ?? 0) > MaxPemBytes || (keyPem?.Length ?? 0) > MaxPemBytes || (chainPem?.Length ?? 0) > MaxPemBytes) return new("too-large");
        if ((pfxPassword?.Length ?? 0) > MaxPasswordChars) return new("too-large");

        X509Certificate2? leaf = null;
        AsymmetricAlgorithm? key = null;
        var extras = new X509Certificate2Collection();
        var imported = new List<X509Certificate2>();
        try
        {
            if (havePfx)
            {
                X509Certificate2Collection all;
                try { all = X509CertificateLoader.LoadPkcs12Collection(pfx!, pfxPassword ?? "", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet); }
                catch (CryptographicException) { return new("invalid-format"); }
                foreach (var c in all) imported.Add(c);
                leaf = imported.FirstOrDefault(c => c.HasPrivateKey);
                if (leaf is null) return new(imported.Count == 0 ? "invalid-format" : "missing-key");
                key = (AsymmetricAlgorithm?)leaf.GetRSAPrivateKey() ?? leaf.GetECDsaPrivateKey();
                foreach (var c in imported.Where(c => !ReferenceEquals(c, leaf))) extras.Add(c);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(certPem) || string.IsNullOrWhiteSpace(keyPem)) return new("missing-key");
                var certs = ParseCertificates(certPem!);
                if (certs is null || certs.Count == 0) return new("invalid-format");
                imported.AddRange(certs);
                leaf = certs[0];
                var more = string.IsNullOrWhiteSpace(chainPem) ? new List<X509Certificate2>() : ParseCertificates(chainPem!);
                if (more is null) return new("invalid-format");
                imported.AddRange(more);
                foreach (var c in certs.Skip(1).Concat(more)) extras.Add(c);
                key = ParsePrivateKey(keyPem!);
                if (key is null) return new("invalid-format");
                if (!KeyMatches(leaf, key)) return new("key-mismatch");
            }
            if (key is null) return new("invalid-format");

            var error = CheckLeaf(leaf, hostname, nowUtc);
            if (error is not null) return new(error);

            // Chain: build to a trusted root. Revocation is not checked (no outbound calls from the panel); documented in docs/ssl.md.
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationTime = nowUtc;
            chain.ChainPolicy.ExtraStore.AddRange(extras);
            if (customRoots is not null)
            {
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(customRoots);
            }
            if (!chain.Build(leaf)) return new("chain-untrusted");

            var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
            var bundle = new List<X509Certificate2> { leaf };
            for (var i = 1; i < chain.ChainElements.Count - 1; i++) bundle.Add(chain.ChainElements[i].Certificate); // intermediates only, never the root
            var normalized = ExportPkcs12(bundle, key, password);
            return new(null, normalized, password, Convert.ToHexString(SHA256.HashData(leaf.RawData)), leaf.NotAfter.ToUniversalTime(), leaf.Subject);
        }
        catch (CryptographicException) { return new("invalid-format"); }
        finally
        {
            key?.Dispose();
            foreach (var c in imported) c.Dispose();
        }
    }

    // Names: SAN dnsName entries; one leading "*." label matches exactly one label. The CN is not used when SAN exists.
    public static bool NameMatches(X509Certificate2 certificate, string hostname)
    {
        var host = hostname.TrimEnd('.').ToLowerInvariant();
        foreach (var name in DnsNames(certificate))
        {
            var n = name.TrimEnd('.').ToLowerInvariant();
            if (n == host) return true;
            if (n.StartsWith("*.", StringComparison.Ordinal) && n.Length > 2)
            {
                var dot = host.IndexOf('.');
                if (dot > 0 && host[dot..] == n[1..] && !n[2..].Contains('*')) return true;
            }
        }
        return false;
    }

    public static IReadOnlyList<string> DnsNames(X509Certificate2 certificate)
    {
        var names = new List<string>();
        var san = certificate.Extensions["2.5.29.17"];
        if (san is not null)
        {
            var reader = new AsnReader(san.RawData, AsnEncodingRules.DER).ReadSequence();
            while (reader.HasData)
            {
                var tag = reader.PeekTag();
                if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 2)
                    names.Add(Encoding.ASCII.GetString(reader.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 2))));
                else reader.ReadEncodedValue();
            }
        }
        else if (certificate.GetNameInfo(X509NameType.DnsName, false) is { Length: > 0 } cn) names.Add(cn);
        return names;
    }

    private static string? CheckLeaf(X509Certificate2 leaf, string hostname, DateTime nowUtc)
    {
        if (leaf.NotBefore.ToUniversalTime() > nowUtc) return "not-yet-valid";
        // The Agent refuses certificates with less than a day left, so refuse them here with a clear reason.
        if (leaf.NotAfter.ToUniversalTime() <= nowUtc.AddDays(1)) return "expired";
        if (leaf.GetRSAPublicKey() is { } rsa) { if (rsa.KeySize < 2048) return "weak-key"; }
        else if (leaf.GetECDsaPublicKey() is { } ec) { if (ec.KeySize < 256) return "weak-key"; }
        else return "weak-key";
        if (leaf.SignatureAlgorithm.Value is "1.2.840.113549.1.1.4" or "1.2.840.113549.1.1.5" or "1.2.840.113549.1.1.2") return "weak-key"; // md5/sha1 RSA
        foreach (var ext in leaf.Extensions)
        {
            if (ext is X509BasicConstraintsExtension { CertificateAuthority: true }) return "ca-certificate";
            if (ext is X509EnhancedKeyUsageExtension eku &&
                !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value is ServerAuthOid or AnyEkuOid)) return "wrong-usage";
        }
        if (!NameMatches(leaf, hostname)) return "domain-mismatch";
        return null;
    }

    private static List<X509Certificate2>? ParseCertificates(string pem)
    {
        var list = new List<X509Certificate2>();
        var span = pem.AsSpan();
        while (PemEncoding.TryFind(span, out var fields))
        {
            var label = span[fields.Label].ToString();
            if (label == "CERTIFICATE")
            {
                try { list.Add(X509CertificateLoader.LoadCertificate(Convert.FromBase64String(span[fields.Base64Data].ToString()))); }
                catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
            }
            else if (label.Contains("PRIVATE KEY", StringComparison.Ordinal)) return null; // a key inside the certificate/chain field
            span = span[fields.Location.End..];
            if (list.Count > 8) return null;
        }
        return list;
    }

    private static AsymmetricAlgorithm? ParsePrivateKey(string pem)
    {
        try
        {
            var span = pem.AsSpan();
            if (!PemEncoding.TryFind(span, out var fields)) return null;
            var label = span[fields.Label].ToString();
            if (!label.EndsWith("PRIVATE KEY", StringComparison.Ordinal)) return null;
            var der = Convert.FromBase64String(span[fields.Base64Data].ToString());
            if (label == "RSA PRIVATE KEY") { var r = RSA.Create(); r.ImportRSAPrivateKey(der, out _); return r; }
            if (label == "EC PRIVATE KEY") { var e = ECDsa.Create(); e.ImportECPrivateKey(der, out _); return e; }
            if (label == "PRIVATE KEY")
            {
                try { var r = RSA.Create(); r.ImportPkcs8PrivateKey(der, out _); return r; }
                catch (CryptographicException) { var e = ECDsa.Create(); e.ImportPkcs8PrivateKey(der, out _); return e; }
            }
            return null; // encrypted keys are not accepted: ask for an unencrypted PEM or a PFX
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }

    private static bool KeyMatches(X509Certificate2 leaf, AsymmetricAlgorithm key)
    {
        var probe = RandomNumberGenerator.GetBytes(32);
        try
        {
            if (key is RSA rsa && leaf.GetRSAPublicKey() is { } pub)
                return pub.VerifyData(probe, rsa.SignData(probe, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            if (key is ECDsa ec && leaf.GetECDsaPublicKey() is { } epub)
                return epub.VerifyData(probe, ec.SignData(probe, HashAlgorithmName.SHA256), HashAlgorithmName.SHA256);
        }
        catch (CryptographicException) { }
        return false;
    }

    private static byte[] ExportPkcs12(IReadOnlyList<X509Certificate2> certs, AsymmetricAlgorithm key, string password)
    {
        var withKey = certs[0].HasPrivateKey ? null : key is RSA rsa ? certs[0].CopyWithPrivateKey(rsa) : certs[0].CopyWithPrivateKey((ECDsa)key);
        using var _ = withKey;
        var collection = new X509Certificate2Collection { withKey ?? certs[0] };
        for (var i = 1; i < certs.Count; i++) collection.Add(certs[i]);
        return collection.Export(X509ContentType.Pkcs12, password) ?? throw new CryptographicException("Export failed.");
    }
}
