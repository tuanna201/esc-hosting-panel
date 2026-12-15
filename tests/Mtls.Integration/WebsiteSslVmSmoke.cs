using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Web.Administration;
using Esc.Panel.Agent;

internal static class WebsiteSslVmSmoke
{
    internal static async Task RunAsync(string privateRoot)
    {
        if (Environment.GetEnvironmentVariable("ESC_AGENT_LAB_ACME_STAGING") != "DISPOSABLE_VM_ONLY" ||
            !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || Environment.OSVersion.Version.Build != 14393)
            throw new InvalidOperationException("An isolated Windows Server 2016 IIS VM is required.");

        var siteId = Guid.NewGuid();
        var name = IisPoolCreateStep.PoolName(siteId);
        var hostname = $"esc-ssl-{siteId:N}.invalid";
        var siteRoot = Path.Combine(privateRoot, name);
        Directory.CreateDirectory(siteRoot);
        const string keyAuth = "esc_http01_qa.token-proof";
        using var first = CreateCertificate(hostname);
        using var renewed = CreateCertificate(hostname);
        using var invalid = CreateCertificate("different-host.invalid");
        try
        {
            using (var setup = new ServerManager())
            {
                var pool = setup.ApplicationPools.Add(name);
                pool.ManagedRuntimeVersion = "";
                var site = setup.Sites.Add(name, "http", "*:80:" + hostname, siteRoot);
                site.ServerAutoStart = false;
                site.Applications["/"].ApplicationPoolName = name;
                setup.CommitChanges();
            }
            await WaitForSiteStartAsync(name);

            var token = "esc-qa-" + siteId.ToString("N");
            var path = Path.Combine(siteRoot, ".well-known", "acme-challenge", token);
            await IisHttp01ChallengeAction.PlaceAndVerifyAsync(siteId, privateRoot, ".", hostname, token, keyAuth, CancellationToken.None);
            IisHttp01ChallengeAction.Cleanup(siteId, privateRoot, ".", hostname, token, keyAuth);
            if (File.Exists(path)) throw new InvalidOperationException("HTTP-01 token was not removed.");
            Console.WriteLine("PASS managed IIS Agent placed, served and removed an extensionless HTTP-01 token");

            Install(first);
            await VerifyTlsAsync(hostname, first);
            Install(renewed);
            await VerifyTlsAsync(hostname, renewed);
            try
            {
                Install(invalid);
                throw new Exception("Mismatched certificate was accepted.");
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("does not match", StringComparison.Ordinal)) { }
            await VerifyTlsAsync(hostname, renewed);
            Console.WriteLine("PASS IIS served the initial SNI certificate and the renewed certificate; mismatched replacement left renewal active");
        }
        finally
        {
            using (var cleanup = new ServerManager())
            {
                var site = cleanup.Sites[name];
                if (site is not null) cleanup.Sites.Remove(site);
                var pool = cleanup.ApplicationPools[name];
                if (pool is not null) cleanup.ApplicationPools.Remove(pool);
                cleanup.CommitChanges();
            }
            using (var store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadWrite);
                foreach (var certificate in new[] { first, renewed, invalid })
                foreach (var installed in store.Certificates.Find(X509FindType.FindByThumbprint, certificate.Thumbprint, false))
                {
                    using (installed)
                    using (var key = installed.GetRSAPrivateKey())
                    {
                        store.Remove(installed);
                        if (key is RSACng cng && cng.Key.IsMachineKey) cng.Key.Delete();
                        else if (key is RSACryptoServiceProvider capi) capi.PersistKeyInCsp = false;
                    }
                }
            }
            if (Directory.Exists(siteRoot)) Directory.Delete(siteRoot, recursive: true);
            using var verify = new ServerManager();
            if (verify.Sites[name] is not null || verify.ApplicationPools[name] is not null)
                throw new InvalidOperationException("QA IIS objects remain.");
        }

        void Install(X509Certificate2 candidate)
        {
            var pass = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            var pfx = candidate.Export(X509ContentType.Pfx, pass);
            try { IisSslBindingAction.Install(siteId, hostname, pfx, pass); }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
    }

    private static async Task WaitForSiteStartAsync(string name)
    {
        const int appHostNotReady = unchecked((int)0x800710D8);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            using var manager = new ServerManager();
            var site = manager.Sites[name];
            if (site?.State == ObjectState.Started) return;
            if (site is not null && site.State == ObjectState.Stopped)
            {
                try { site.Start(); }
                catch (System.Runtime.InteropServices.COMException e) when (e.HResult == appHostNotReady)
                {
                    // IIS can read the committed config before WAS registers the new site.
                }
            }
            await Task.Delay(500);
        }
        throw new InvalidOperationException("QA IIS site did not start.");
    }

    private static X509Certificate2 CreateCertificate(string hostname)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + hostname, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(hostname);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(14));
    }

    private static async Task VerifyTlsAsync(string hostname, X509Certificate2 expected)
    {
        using var connection = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await connection.ConnectAsync("127.0.0.1", 443, timeout.Token);
        using var tls = new SslStream(connection.GetStream(), false, (_, presented, _, errors) =>
            presented is not null && (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 &&
            presented.GetRawCertData().AsSpan().SequenceEqual(expected.RawData));
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = hostname }, timeout.Token);
    }
}