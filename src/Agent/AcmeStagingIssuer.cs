using Certes;
using System.Net.Mail;
using System.Security.Cryptography;

namespace Esc.Panel.Agent;

internal static class AcmeStagingIssuer
{
    internal sealed record IssuedCertificate(string Sha256, DateTime NotAfterUtc);

    internal static async Task<IssuedCertificate> IssueAsync(Guid siteId, string hostname, string privateRoot, string documentRoot, string accountEmail, string protectedAccountKeyFile, CancellationToken token)
    {
        if (Environment.GetEnvironmentVariable("ESC_AGENT_LAB_ACME_STAGING") != "DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("ACME staging gate is disabled.");
        if (siteId == Guid.Empty || string.IsNullOrWhiteSpace(hostname) || !Path.IsPathFullyQualified(privateRoot))
            throw new ArgumentException("Invalid ACME staging request.");
        _ = new MailAddress(accountEmail);

        var savedPem = AcmeAccountKeyStore.Load(protectedAccountKeyFile);
        AcmeContext acme;
        if (savedPem is null)
        {
            acme = new AcmeContext(WellKnownServers.LetsEncryptStagingV2);
            await acme.NewAccount(new[] { "mailto:" + accountEmail }, true, cancellationToken: token);
            AcmeAccountKeyStore.SaveNew(protectedAccountKeyFile, acme.AccountKey.ToPem());
        }
        else
        {
            acme = new AcmeContext(WellKnownServers.LetsEncryptStagingV2, KeyFactory.FromPem(savedPem));
            await acme.Account(token);
        }

        var order = await acme.NewOrder(new[] { hostname }, cancellationToken: token);
        var authorizations = await order.Authorizations(token);
        if (authorizations.Count != 1) throw new InvalidOperationException("Unexpected ACME authorization count.");
        var challenge = await authorizations[0].Http(token);
        var challengeToken = challenge.Token;
        var keyAuthorization = challenge.KeyAuthz;
        if (string.IsNullOrWhiteSpace(challengeToken) || string.IsNullOrWhiteSpace(keyAuthorization))
            throw new InvalidOperationException("ACME HTTP-01 challenge is unavailable.");

        var challengePlaced = false;
        try
        {
            await IisHttp01ChallengeAction.PlaceAndVerifyAsync(siteId, privateRoot, documentRoot, hostname, challengeToken, keyAuthorization, token);
            challengePlaced = true;
            await challenge.Validate(token);

            var certificateKey = KeyFactory.NewKey(KeyAlgorithm.ES256);
            var chain = await order.Generate(new CsrInfo { CommonName = hostname }, certificateKey, cancellationToken: token);
            var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(18));
            var pfx = chain.ToPfx(certificateKey).Build("ESC-" + siteId.ToString("N"), password);
            try
            {
                var installed = IisSslBindingAction.Install(siteId, hostname, pfx, password);
                return new(installed.Sha256, installed.NotAfterUtc);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(pfx);
            }
        }
        finally
        {
            if (challengePlaced)
            {
                try { IisHttp01ChallengeAction.Cleanup(siteId, privateRoot, documentRoot, hostname, challengeToken, keyAuthorization); }
                catch { }
            }
        }
    }
}
