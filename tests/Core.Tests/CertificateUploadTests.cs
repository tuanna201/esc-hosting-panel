using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Esc.Panel.Core;

internal static class CertificateUploadTests
{
    private static void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL cert-upload " + name); }
    private static readonly DateTime Now = DateTime.UtcNow;

    private static (X509Certificate2 Ca, RSA CaKey) MakeCa(string name = "CN=Esc Test CA")
    {
        var key = RSA.Create(2048);
        var req = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        return (req.CreateSelfSigned(Now.AddDays(-30), Now.AddDays(3000)), key);
    }

    private static (X509Certificate2 Leaf, AsymmetricAlgorithm Key) MakeLeaf(X509Certificate2 ca, RSA caKey, string dns, int days = 90, int bits = 2048, bool isCa = false, bool ec = false, string? eku = null, int startDays = -1)
    {
        AsymmetricAlgorithm key = ec ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : RSA.Create(bits);
        var req = ec
            ? new CertificateRequest("CN=" + dns, (ECDsa)key, HashAlgorithmName.SHA256)
            : new CertificateRequest("CN=" + dns, (RSA)key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName(dns);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(isCa, false, 0, false));
        if (eku is not null) req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(eku)], false));
        var serial = RandomNumberGenerator.GetBytes(8);
        using var signed = req.Create(ca.SubjectName, X509SignatureGenerator.CreateForRSA(caKey, RSASignaturePadding.Pkcs1), Now.AddDays(startDays), Now.AddDays(startDays + days), serial);
        return (X509CertificateLoader.LoadCertificate(signed.RawData), key);
    }

    private static string Pem(X509Certificate2 c) => c.ExportCertificatePem();
    private static string KeyPem(AsymmetricAlgorithm k) => k is RSA r ? r.ExportPkcs8PrivateKeyPem() : ((ECDsa)k).ExportPkcs8PrivateKeyPem();
    private static byte[] Pfx(X509Certificate2 leaf, AsymmetricAlgorithm k, string pw)
    {
        using var withKey = k is RSA r ? leaf.CopyWithPrivateKey(r) : leaf.CopyWithPrivateKey((ECDsa)k);
        return withKey.Export(X509ContentType.Pkcs12, pw);
    }

    public static void Run()
    {
        var (ca, caKey) = MakeCa();
        var roots = new X509Certificate2Collection(ca);
        var host = "shop.example.test";
        CertificateUploadResult V(string? pem, string? key, string h = "shop.example.test", string? chain = null, byte[]? pfx = null, string? pw = null, X509Certificate2Collection? trust = null)
            => CertificateUploadValidator.Validate(pfx, pw, pem, key, chain, h, DateTime.UtcNow, trust ?? roots);

        var (leaf, key) = MakeLeaf(ca, caKey, host);
        var ok = V(Pem(leaf), KeyPem(key));
        Check(ok.Ok && ok.Pfx is { Length: > 0 } && ok.PfxPassword is { Length: >= 24 } && ok.Sha256 is { Length: 64 }, "valid PEM accepted");
        Check(ok.Sha256 == Convert.ToHexString(SHA256.HashData(leaf.RawData)) && ok.NotAfterUtc > DateTime.UtcNow.AddDays(80), "sha256 and expiry reported");
        using (var back = X509CertificateLoader.LoadPkcs12(ok.Pfx!, ok.PfxPassword, X509KeyStorageFlags.EphemeralKeySet))
            Check(back.HasPrivateKey && back.Thumbprint == leaf.Thumbprint, "normalized PFX round-trips with key");
        Check(CertificateUploadValidator.Validate(ok.Pfx, "wrong", null, null, null, host, DateTime.UtcNow, roots).Error == "invalid-format", "wrong password rejected");

        var pfxOk = V(null, null, pfx: Pfx(leaf, key, "pw1"), pw: "pw1");
        Check(pfxOk.Ok && pfxOk.PfxPassword != "pw1", "PFX upload accepted and re-protected with a new password");
        Check(V(null, null, pfx: Pfx(leaf, key, "pw1"), pw: "nope").Error == "invalid-format", "PFX wrong password");

        // fullchain with an intermediate
        var inter = RSA.Create(2048);
        var ireq = new CertificateRequest("CN=Esc Test Intermediate", inter, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        ireq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var iss = ireq.Create(ca.SubjectName, X509SignatureGenerator.CreateForRSA(caKey, RSASignaturePadding.Pkcs1), Now.AddDays(-20), Now.AddDays(2000), RandomNumberGenerator.GetBytes(8));
        var interCert = X509CertificateLoader.LoadCertificate(iss.RawData);
        var (leaf2, key2) = MakeLeaf(interCert, inter, host);
        Check(V(Pem(leaf2), KeyPem(key2)).Error == "chain-untrusted", "missing intermediate is untrusted");
        Check(V(Pem(leaf2), KeyPem(key2), chain: Pem(interCert)).Ok, "intermediate supplied separately");
        Check(V(Pem(leaf2) + "\n" + Pem(interCert), KeyPem(key2)).Ok, "fullchain PEM accepted");

        var (other, otherKey) = MakeLeaf(ca, caKey, host);
        Check(V(Pem(leaf), KeyPem(otherKey)).Error == "key-mismatch", "key mismatch");
        Check(V(Pem(leaf), KeyPem(key), h: "other.example.test").Error == "domain-mismatch", "domain mismatch");
        var (wild, wildKey) = MakeLeaf(ca, caKey, "*.example.test");
        Check(V(Pem(wild), KeyPem(wildKey)).Ok && V(Pem(wild), KeyPem(wildKey), h: "a.b.example.test").Error == "domain-mismatch" && V(Pem(wild), KeyPem(wildKey), h: "example.test").Error == "domain-mismatch", "wildcard matches exactly one label");
        var (expired, expKey) = MakeLeaf(ca, caKey, host, days: 10, startDays: -20);
        Check(V(Pem(expired), KeyPem(expKey)).Error == "expired", "expired");
        var (soon, soonKey) = MakeLeaf(ca, caKey, host, days: 20, startDays: -11);
        Check(V(Pem(soon), KeyPem(soonKey)).Ok, "9-days-left cert accepted");
        var (future, futKey) = MakeLeaf(ca, caKey, host, days: 90, startDays: 5);
        Check(V(Pem(future), KeyPem(futKey)).Error == "not-yet-valid", "not yet valid");
        var (weak, weakKey) = MakeLeaf(ca, caKey, host, bits: 1024);
        Check(V(Pem(weak), KeyPem(weakKey)).Error == "weak-key", "1024-bit RSA rejected");
        var (asCa, asCaKey) = MakeLeaf(ca, caKey, host, isCa: true);
        Check(V(Pem(asCa), KeyPem(asCaKey)).Error == "ca-certificate", "CA certificate rejected as site cert");
        var (clientOnly, clientKey) = MakeLeaf(ca, caKey, host, eku: "1.3.6.1.5.5.7.3.2");
        Check(V(Pem(clientOnly), KeyPem(clientKey)).Error == "wrong-usage", "client-auth-only rejected");
        var (ecLeaf, ecKey) = MakeLeaf(ca, caKey, host, ec: true);
        Check(V(Pem(ecLeaf), KeyPem(ecKey)).Ok, "EC P-256 accepted");

        var (_, strangerKey) = (0, MakeCa("CN=Stranger"));
        Check(V(Pem(leaf), KeyPem(key), trust: new X509Certificate2Collection(strangerKey.Item1)).Error == "chain-untrusted", "unknown CA rejected");
        var (selfSigned, selfKey) = MakeLeaf(ca, caKey, host);
        using (var rsa = RSA.Create(2048))
        {
            var req = new CertificateRequest("CN=" + host, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder(); san.AddDnsName(host); req.CertificateExtensions.Add(san.Build());
            using var ss = req.CreateSelfSigned(Now.AddDays(-1), Now.AddDays(90));
            Check(V(Pem(ss), KeyPem(rsa)).Error == "chain-untrusted", "self-signed rejected");
        }

        Check(CertificateUploadValidator.Validate(new byte[CertificateUploadValidator.MaxPfxBytes + 1], "x", null, null, null, host, DateTime.UtcNow, roots).Error == "too-large", "oversize PFX");
        Check(V(new string('A', CertificateUploadValidator.MaxPemBytes + 1), KeyPem(key)).Error == "too-large", "oversize PEM");
        Check(V("not a certificate", KeyPem(key)).Error == "invalid-format", "garbage cert");
        Check(V(Pem(leaf), "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----").Error == "invalid-format", "garbage key");
        Check(V(Pem(leaf), null).Error == "missing-key", "missing key");
        Check(V(Pem(leaf) + "\n" + KeyPem(key), KeyPem(key)).Error == "invalid-format", "key pasted into certificate field");
        Check(CertificateUploadValidator.Validate(null, null, null, null, null, host, DateTime.UtcNow, roots).Error == "invalid-request", "empty request");
        Check(CertificateUploadValidator.Validate(Pfx(leaf, key, "p"), "p", Pem(leaf), KeyPem(key), null, host, DateTime.UtcNow, roots).Error == "invalid-request", "both PFX and PEM refused");
        // The error codes must never echo key material.
        Check(!(V(Pem(leaf), KeyPem(otherKey)).Error ?? "").Contains("PRIVATE"), "errors carry no key text");
        Console.WriteLine("PASS certificate upload validation");
    }
}
