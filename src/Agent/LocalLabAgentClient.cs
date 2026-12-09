using Esc.Panel.Core;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
namespace Esc.Panel.Agent;
public enum LabAgentResult { NoJobs, NeedsAttention, Succeeded }
// Local test transport only; IIS execution requires explicit disposable-VM gates.
public sealed class LocalLabAgentClient : IDisposable
{
    private readonly HttpClient http;
    public LocalLabAgentClient(X509Certificate2 clientCertificate, X509Certificate2 trustedRoot)
    {
        ArgumentNullException.ThrowIfNull(clientCertificate); ArgumentNullException.ThrowIfNull(trustedRoot);
        var rootConstraints = trustedRoot.Extensions.OfType<X509BasicConstraintsExtension>().ToArray();
        if (!clientCertificate.HasPrivateKey || rootConstraints.Length != 1 || !rootConstraints[0].CertificateAuthority) throw new ArgumentException("Invalid laboratory certificates.");
        var handler = new HttpClientHandler();
        handler.ClientCertificates.Add(clientCertificate);
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0) return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(trustedRoot);
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            return chain.Build(certificate);
        };
        http = new HttpClient(handler) { BaseAddress = new Uri("https://127.0.0.1:18576"), Timeout = TimeSpan.FromSeconds(10) };
    }
    public async Task PublishMetricsAsync(AgentTelemetry snapshot, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("/agent/v1/telemetry", snapshot, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
    public async Task<LabAgentResult> CheckOnceAsync(CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsync("/agent/v1/jobs/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(cancellationToken));
        var id = json.RootElement.GetProperty("jobId").GetGuid();
        var lease = json.RootElement.GetProperty("leaseToken").GetGuid();
        using var report = await http.PostAsJsonAsync($"/agent/v1/jobs/{id:D}/complete", new { leaseToken = lease, verifiedSuccess = false }, cancellationToken);
        report.EnsureSuccessStatusCode();
        return LabAgentResult.NeedsAttention;
    }
    internal async Task<LabAgentResult> ProvisionOnceAsync(string privateRoot, CancellationToken cancellationToken = default)
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Disposable VM administrator required.");
        if (!Path.IsPathFullyQualified(privateRoot)) throw new ArgumentException("Absolute private root required.");
        using var response = await http.PostAsync("/agent/v1/jobs/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabLease>(cancellationToken) ?? throw new InvalidOperationException("Missing job.");
        var valid = lease.JobId != Guid.Empty && lease.LeaseToken != Guid.Empty &&
            lease.Platform == "windows" && lease.Site is not null &&
            SiteValidator.Validate(lease.Site).Count == 0 &&
            lease.Site.Hostname!.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) &&
            lease.Site.Port == 49377 && lease.ExpiresUtc.ToUniversalTime() > DateTime.UtcNow.AddSeconds(30);
        var success = false;
        LocalJobJournal? journal = null;
        try
        {
            if (valid)
            {
                journal = LocalJobJournal.Create(privateRoot, lease.JobId);
                var name = IisPoolCreateStep.PoolName(lease.JobId);
                var directory = Path.Combine(Path.GetFullPath(privateRoot), name);
                var steps = WindowsSitePlan.Create(lease.JobId, privateRoot, lease.Site!.Hostname!, lease.Site.Port).ToList();
                steps.Add(new LabWelcomePageStep(directory));
                steps.Add(new LabSiteStartStep(lease.JobId, lease.Site.Hostname!, lease.Site.Port, directory, journal));
                var result = await ProvisioningWorkflow.ExecuteJournaledAsync(steps, journal, cancellationToken);
                success = result.Outcome == ProvisioningOutcome.Completed;
            }
            if (journal is not null) await journal.RecordAsync("report", "starting", CancellationToken.None);
            using var report = await http.PostAsJsonAsync($"/agent/v1/jobs/{lease.JobId:D}/complete", new { leaseToken = lease.LeaseToken, verifiedSuccess = success }, cancellationToken);
            report.EnsureSuccessStatusCode();
            if (journal is not null) await journal.RecordAsync("report", "accepted", CancellationToken.None);
            return success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
        }
        finally { journal?.Dispose(); }
    }
    private sealed record LabLease(Guid JobId, Guid LeaseToken, string Platform, SiteRequest? Site, DateTime ExpiresUtc);
    public void Dispose() => http.Dispose();
}
