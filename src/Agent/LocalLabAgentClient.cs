using Esc.Panel.Core;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
namespace Esc.Panel.Agent;
public enum LabAgentResult { NoJobs, NeedsAttention, Succeeded }
internal sealed record UsageCollectionResult(int Reported,int Failed);
internal sealed record FsrmReconcileResult(int Configured,int Failed);
// Laboratory transport; IIS execution requires explicit disposable-VM gates.
public sealed partial class LocalLabAgentClient : IDisposable
{
    private readonly HttpClient http;
    private readonly bool telemetryOnly;
    public LocalLabAgentClient(X509Certificate2 clientCertificate, X509Certificate2 trustedRoot, Uri? remoteQaEndpoint = null, bool allowRemoteExecution = false, bool requireOnlineRevocation = false)
    {
        ArgumentNullException.ThrowIfNull(clientCertificate); ArgumentNullException.ThrowIfNull(trustedRoot);
        var rootConstraints = trustedRoot.Extensions.OfType<X509BasicConstraintsExtension>().ToArray();
        if (!clientCertificate.HasPrivateKey || rootConstraints.Length != 1 || !rootConstraints[0].CertificateAuthority) throw new ArgumentException("Invalid laboratory certificates.");
        if(allowRemoteExecution&&(remoteQaEndpoint is null||Environment.GetEnvironmentVariable("ESC_AGENT_REMOTE_EXECUTION")!="DISPOSABLE_VM_ONLY"||Environment.GetEnvironmentVariable("ESC_IIS_LAB_CONFIRM")!="DISPOSABLE_VM_ONLY"))
            throw new InvalidOperationException("Remote execution requires explicit disposable-VM gates.");
        telemetryOnly = remoteQaEndpoint is not null && !allowRemoteExecution;
        if (remoteQaEndpoint is not null &&
            (remoteQaEndpoint.Scheme != "https" || remoteQaEndpoint.Port != 18576 ||
             !string.IsNullOrEmpty(remoteQaEndpoint.UserInfo) || remoteQaEndpoint.AbsolutePath != "/" ||
             !string.IsNullOrEmpty(remoteQaEndpoint.Query) || !string.IsNullOrEmpty(remoteQaEndpoint.Fragment) ||
             !IPAddress.TryParse(remoteQaEndpoint.Host, out var ip) || !PrivateIpv4(ip)))
            throw new ArgumentException("Remote QA requires an explicit private HTTPS IPv4 endpoint.");
        var handler = new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false };
        handler.ClientCertificates.Add(clientCertificate);
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
        {
            if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0) return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(trustedRoot);
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            chain.ChainPolicy.RevocationMode = remoteQaEndpoint is not null || requireOnlineRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
            chain.ChainPolicy.RevocationFlag = X509RevocationFlag.ExcludeRoot;
            chain.ChainPolicy.UrlRetrievalTimeout = TimeSpan.FromSeconds(5);
            chain.ChainPolicy.DisableCertificateDownloads = true;
            return chain.Build(certificate);
        };
        http = new HttpClient(handler) { BaseAddress = remoteQaEndpoint ?? new Uri("https://127.0.0.1:18576"), Timeout = TimeSpan.FromSeconds(10) };
    }
    public async Task PublishMetricsAsync(AgentTelemetry snapshot, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("/agent/v1/telemetry", snapshot, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
    internal async Task<UsageCollectionResult> PublishWebsiteUsageAsync(string privateRoot,CancellationToken cancellationToken=default)
    {
        if(telemetryOnly)throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        if(!Path.IsPathFullyQualified(privateRoot))throw new ArgumentException("Absolute private root required.");
        using var inventory=await http.GetAsync("/agent/v1/usage/sites",cancellationToken);
        inventory.EnsureSuccessStatusCode();
        var sites=await inventory.Content.ReadFromJsonAsync<IReadOnlyList<LabUsageSite>>(cancellationToken)??Array.Empty<LabUsageSite>();
        if(sites.Count>200)throw new InvalidOperationException("Usage inventory exceeds server limit.");
        var reports=new List<SiteUsageSnapshot>();var failed=0;
        foreach(var site in sites)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var siteParent=ManagedStorageLayout.SiteParent(privateRoot,site.SubscriptionId,site.StorageLayoutVersion);
                reports.Add(await WindowsSiteUsageCollector.CollectAsync(siteParent,new SiteUsageTarget(site.SiteId,site.DocumentRoot),cancellationToken));
            }
            catch(OperationCanceledException)when(cancellationToken.IsCancellationRequested){throw;}
            catch{failed++;}
        }
        if(reports.Count>0)
        {
            using var report=await http.PostAsJsonAsync("/agent/v1/usage",reports,cancellationToken);
            report.EnsureSuccessStatusCode();
        }
        return new(reports.Count,failed);
    }
    internal async Task<FsrmReconcileResult> ReconcileFsrmAsync(string privateRoot,CancellationToken cancellationToken=default)
    {
        if(telemetryOnly)throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        if(!Path.IsPathFullyQualified(privateRoot))throw new ArgumentException("Absolute private root required.");
        using var inventory=await http.GetAsync("/agent/v1/fsrm/quotas",cancellationToken);
        inventory.EnsureSuccessStatusCode();
        var quotas=await inventory.Content.ReadFromJsonAsync<IReadOnlyList<LabFsrmQuota>>(cancellationToken)??Array.Empty<LabFsrmQuota>();
        if(quotas.Count>1000)throw new InvalidOperationException("FSRM quota inventory exceeds server limit.");
        var reports=new List<LabFsrmReport>(quotas.Count);var configured=0;var failed=0;
        foreach(var quota in quotas)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FsrmApplyResult result;
            try
            {
                var root=ManagedStorageLayout.SubscriptionRoot(privateRoot,quota.SubscriptionId);
                result=await FsrmQuotaAction.EnsureHardQuotaAsync(root,quota.DiskQuotaMb,cancellationToken);
            }
            catch(OperationCanceledException)when(cancellationToken.IsCancellationRequested){throw;}
            catch{result=new(false,"failed","fsrm-reconcile-failed");}
            if(result.Success)configured++;else failed++;
            reports.Add(new(quota.SubscriptionId,quota.DiskQuotaMb,result.Success,result.Status,result.ErrorCode,DateTime.UtcNow));
        }
        if(reports.Count>0)
        {
            using var report=await http.PostAsJsonAsync("/agent/v1/fsrm/report",reports,cancellationToken);
            report.EnsureSuccessStatusCode();
        }
        return new(configured,failed);
    }
    public async Task<LabAgentResult> CheckOnceAsync(CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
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
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Disposable VM administrator required.");
        if (!Path.IsPathFullyQualified(privateRoot)) throw new ArgumentException("Absolute private root required.");
        using var response = await http.PostAsync("/agent/v1/jobs/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        // Finish reading the claim even if the host starts shutting down after the server awarded it.
        using var claimRead = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var lease = await response.Content.ReadFromJsonAsync<LabLease>(claimRead.Token) ?? throw new InvalidOperationException("Missing job.");
        if (lease.JobId == Guid.Empty || lease.LeaseToken == Guid.Empty)
            throw new InvalidOperationException("Invalid job or lease identity.");
        var valid =
            lease.Platform == "windows" && lease.Site is not null &&
            (lease.SubscriptionId is null || (lease.SubscriptionId!=Guid.Empty && lease.DiskQuotaMb is >=128 and <=10_485_760)) &&
            SiteValidator.Validate(lease.Site).Count == 0 &&
            (AgentExecutionPolicy.ProductionEnabled || (lease.Site.Hostname!.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) && lease.Site.Port == 49377)) &&
            lease.ExpiresUtc.ToUniversalTime() > DateTime.UtcNow.AddSeconds(30);
        var success = false;
        var stage = "validate";
        var failure = valid ? "provisioning-failed" : "invalid-lease";
        LocalJobJournal? journal = null;
        try
        {
            try
            {
                if (valid)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stage = "journal";
                    journal = LocalJobJournal.Create(privateRoot, lease.JobId);
                    stage = "storage";
                    var siteParent = ManagedStorageLayout.SiteParent(privateRoot, lease.SubscriptionId, lease.StorageLayoutVersion);
                    if (lease.StorageLayoutVersion == 2 && lease.SubscriptionId is { } subscriptionId)
                    {
                        stage = "fsrm";
                        if (!AgentExecutionPolicy.Allows("ESC_AGENT_LAB_FSRM"))
                        {
                            failure = "fsrm-execution-disabled";
                            throw new InvalidOperationException("FSRM hard quota is required for subscription provisioning.");
                        }
                        await journal.RecordAsync(stage, "hard-quota-starting", cancellationToken);
                        var quota = await FsrmQuotaAction.EnsureHardQuotaAsync(
                            ManagedStorageLayout.SubscriptionRoot(privateRoot, subscriptionId), lease.DiskQuotaMb!.Value, cancellationToken);
                        if (!quota.Success)
                        {
                            failure = quota.ErrorCode ?? "fsrm-verification-failed";
                            throw new InvalidOperationException("FSRM hard quota could not be verified.");
                        }
                        await journal.RecordAsync(stage, "hard-quota-verified", cancellationToken);
                    }
                    stage = "iis";
                    var name = IisPoolCreateStep.PoolName(lease.JobId);
                    var directory = Path.Combine(Path.GetFullPath(siteParent), name);
                    var steps = WindowsSitePlan.Create(lease.JobId, siteParent, lease.Site!.Hostname!, lease.Site.Port).ToList();
                    steps.Add(new LabWelcomePageStep(directory));
                    steps.Add(new LabSiteStartStep(lease.JobId, lease.Site.Hostname!, lease.Site.Port, directory, journal));
                    var result = await ProvisioningWorkflow.ExecuteJournaledAsync(steps, journal, cancellationToken);
                    success = result.Outcome == ProvisioningOutcome.Completed;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                failure = "agent-stopping";
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Console.Error.WriteLine($"Job {lease.JobId:D}: {stage} failed ({failure}; {error.GetType().Name}).");
            }

            if (!success) await RecordCompletionStageAsync(journal, stage, failure);
            await RecordCompletionStageAsync(journal, "report", "starting");
            // A trusted claim must be completed even if local setup failed or the worker is stopping.
            using var reportDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var report = await http.PostAsJsonAsync($"/agent/v1/jobs/{lease.JobId:D}/complete",
                new { leaseToken = lease.LeaseToken, verifiedSuccess = success }, reportDeadline.Token);
            report.EnsureSuccessStatusCode();
            await RecordCompletionStageAsync(journal, "report", "accepted");
            return success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
        }
        finally { journal?.Dispose(); }
    }
    private static async Task RecordCompletionStageAsync(LocalJobJournal? journal, string stage, string state)
    {
        if (journal is null) return;
        try { await journal.RecordAsync(stage, state, CancellationToken.None); }
        catch (IOException) { Console.Error.WriteLine($"Could not write provisioning journal for {stage}."); }
        catch (UnauthorizedAccessException) { Console.Error.WriteLine($"Could not write provisioning journal for {stage}."); }
    }

    internal async Task<LabAgentResult> VerifyRetainedBackupOnceAsync(string privateRoot,CancellationToken cancellationToken=default)
    {
        if(telemetryOnly)throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        if(Environment.GetEnvironmentVariable("ESC_AGENT_LAB_REACTIVATE")!="DISPOSABLE_VM_ONLY" ||
           Environment.GetEnvironmentVariable("ESC_AGENT_LAB_BACKUP")!="DISPOSABLE_VM_ONLY")
            throw new InvalidOperationException("Disposable VM verification gates are required.");
        using var response=await http.PostAsync("/agent/v1/retention-verifications/claim",null,cancellationToken);
        if(response.StatusCode==HttpStatusCode.NoContent)return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease=await response.Content.ReadFromJsonAsync<LabRetentionVerificationLease>(cancellationToken)
          ??throw new InvalidOperationException("Retention verification lease missing.");
        if(lease.VerificationId==Guid.Empty||lease.LeaseToken==Guid.Empty||lease.SiteId==Guid.Empty||
           lease.BackupId==Guid.Empty||lease.ExpiresUtc.ToUniversalTime()<=DateTime.UtcNow.AddSeconds(20)||
           lease.Artifacts is null||lease.Artifacts.Count is <1 or >101)
            throw new InvalidOperationException("Invalid retention verification lease.");
        bool success=false;string? evidence=null;
        using var work=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var stopHeartbeat=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        int leaseLost=0;
        var heartbeat=RenewLoopAsync();
        async Task RenewLoopAsync()
        {
            try
            {
                while(true)
                {
                    await Task.Delay(TimeSpan.FromSeconds(25),stopHeartbeat.Token);
                    using var renew=await http.PostAsJsonAsync(
                        $"/agent/v1/retention-verifications/{lease.VerificationId:D}/renew",
                        new {leaseToken=lease.LeaseToken},stopHeartbeat.Token);
                    renew.EnsureSuccessStatusCode();
                    var expiry=await renew.Content.ReadFromJsonAsync<RetentionRenewalResult>(stopHeartbeat.Token);
                    if(expiry is null||expiry.ExpiresUtc.ToUniversalTime()<=DateTime.UtcNow.AddSeconds(20))
                        throw new InvalidOperationException("Lease renewal rejected.");
                }
            }
            catch(OperationCanceledException)when(stopHeartbeat.IsCancellationRequested){}
            catch
            {
                Interlocked.Exchange(ref leaseLost,1);
                work.Cancel();
            }
        }
        try
        {
            var storage=new BackupStorageConfig(lease.StorageProvider,lease.StorageEndpoint,
                lease.StorageRegion,lease.StorageBucket,lease.StoragePrefix);
            evidence=await RetentionBackupArtifactVerification.VerifyAsync(
                lease.VerificationId,lease.SiteId,lease.BackupId,lease.BackupManifestSha256,
                ManagedStorageLayout.SiteParent(privateRoot,lease.SubscriptionId,lease.StorageLayoutVersion),lease.DocumentRoot??throw new InvalidOperationException("Missing retained document root."),
                storage,lease.Artifacts.Select(a=>new RetentionBackupArtifactVerification.Artifact(
                    a.ItemId,a.Kind,a.SizeBytes,a.Sha256,a.StorageKey)).ToArray(),work.Token);
            success=true;
        }
        catch(OperationCanceledException)when(cancellationToken.IsCancellationRequested){throw;}
        catch{success=false;}
        finally
        {
            await stopHeartbeat.CancelAsync();
            await heartbeat;
        }
        if(Volatile.Read(ref leaseLost)!=0)return LabAgentResult.NeedsAttention;
        using var completion=await http.PostAsJsonAsync(
          $"/agent/v1/retention-verifications/{lease.VerificationId:D}/complete",
          new {leaseToken=lease.LeaseToken,verified=success,evidenceSha256=evidence},cancellationToken);
        completion.EnsureSuccessStatusCode();
        return success?LabAgentResult.Succeeded:LabAgentResult.NeedsAttention;
    }
    internal async Task<LabAgentResult> RunWebsiteOperationOnceAsync(string privateRoot, CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Disposable VM administrator required.");
        if (!Path.IsPathFullyQualified(privateRoot)) throw new ArgumentException("Absolute private root required.");
        using var response = await http.PostAsync("/agent/v1/website-operations/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabWebsiteOperationLease>(cancellationToken) ?? throw new InvalidOperationException("Missing website operation.");
        var valid = lease.OperationId != Guid.Empty && lease.LeaseToken != Guid.Empty && lease.SiteId != Guid.Empty &&
            lease.Kind is "start" or "stop" or "restart" or "removeIis" or "applySettings" or "applyWebRules" or "syncTransfer" or "syncTasks" or "syncDirAuth" or "runTask" or "pollTasks" && lease.Hostnames is { Count: > 0 and <= 201 } &&
            !string.IsNullOrWhiteSpace(lease.PrimaryHostname) && lease.ExpiresUtc.ToUniversalTime() > DateTime.UtcNow.AddSeconds(20);
        var success = false;
        LocalJobJournal? journal = null;
        try
        {
            if (valid)
            {
                journal = LocalJobJournal.Create(privateRoot, lease.OperationId);
                var siteParent=ManagedStorageLayout.SiteParent(privateRoot,lease.SubscriptionId,lease.StorageLayoutVersion);
                await journal.RecordAsync("website-operation", "starting-" + lease.Kind, cancellationToken);
                if (lease.Kind == "removeIis")
                {
                    ProtectedDirectoriesAction.Cleanup(lease.SiteId, siteParent, lease.DocumentRoot);
                    IisManagedSiteActions.Remove(lease.SiteId, lease.PrimaryHostname, lease.Hostnames, lease.Port, siteParent, lease.DocumentRoot);
                }
                else if (lease.Kind == "applySettings")
                    IisHostingSettingsAction.Apply(lease.SiteId, siteParent, lease.Hostnames, lease.Port, lease.DocumentRoot, lease.RuntimeKind, lease.RuntimeVersion, lease.CpuLimitPercent, lease.PrivateMemoryMb);
                else if (lease.Kind == "applyWebRules")
                    IisWebRulesAction.Apply(lease.SiteId, siteParent, lease.DocumentRoot,
                        lease.HttpRules.Select(r => new IisWebRulesAction.Rule(r.RuleId, r.Kind, r.SourcePath, r.TargetValue, r.StatusCode)).ToArray());
                else if (lease.Kind == "syncTransfer")
                {
                    var sftpRows = lease.TransferAccess.Where(a => a.Protocol == "sftp").ToArray();
                    var ftpRows = lease.TransferAccess.Where(a => a.Protocol == "ftp").ToArray();
                    if (lease.TransferAccess.Count is < 1 or > 52 || sftpRows.Length > 1 || sftpRows.Length + ftpRows.Length != lease.TransferAccess.Count)
                        throw new InvalidOperationException("Invalid transfer profiles.");
                    var sftp = sftpRows.SingleOrDefault();
                    if (sftp is not null)
                        WindowsSftpAccessAction.Apply(lease.SiteId, siteParent, lease.DocumentRoot,
                            [new WindowsSftpAccessAction.Profile(sftp.AccessId, sftp.Protocol, sftp.LoginName, sftp.SshPublicKey, sftp.Enabled)]);
                    if (ftpRows.Length > 0)
                    {
                        var port = ftpRows.Select(a => a.ListenPort).Distinct().ToArray();
                        if (port.Length != 1 || port[0] is null) throw new InvalidOperationException("FTP accounts must share one listen port.");
                        var issued = WindowsFtpAccessAction.Apply(lease.SiteId, lease.PrimaryHostname, siteParent, lease.DocumentRoot, port[0]!.Value,
                            ftpRows.Select(a => new WindowsFtpAccessAction.Account(a.AccessId, a.LoginName, a.HomeDir, a.Permission, a.Enabled, a.IssuePassword, a.Remove)).ToArray());
                        foreach (var ftpResult in issued)
                        {
                            using var secret = await http.PostAsJsonAsync($"/agent/v1/transfer-access/{ftpResult.AccessId:D}/credential",
                                new { operationId = lease.OperationId, leaseToken = lease.LeaseToken, password = ftpResult.Password }, cancellationToken);
                            secret.EnsureSuccessStatusCode();
                        }
                    }
                }
                else if (lease.Kind == "syncDirAuth")
                    ProtectedDirectoriesAction.Apply(lease.SiteId, siteParent, lease.DocumentRoot, lease.RuntimeKind,
                        (lease.ProtectedDirs ?? []).Select(d => new ProtectedDirectoriesAction.Dir(d.DirId, d.Path, d.Realm,
                            d.Users.Select(u => new ProtectedDirectoriesAction.User(u.LoginName, u.PasswordHash)).ToArray())).ToArray());
                else if (lease.Kind == "syncTasks")
                    WindowsScheduledTaskAction.Apply(lease.SiteId, lease.PrimaryHostname, lease.Port, siteParent, lease.DocumentRoot, lease.RuntimeKind, lease.RuntimeVersion,
                        lease.ScheduledTasks.Select(t => new WindowsScheduledTaskAction.TaskDefinition(t.TaskId, t.Name, t.ActionKind, t.ActionValue, t.ScheduleKind, t.ScheduleValue, t.Enabled)).ToArray());
                else if (lease.Kind is "runTask" or "pollTasks")
                {
                    var states = WindowsScheduledTaskAction.RunAndRead(lease.SiteId, lease.ScheduledTasks.Select(t =>
                        (new WindowsScheduledTaskAction.TaskDefinition(t.TaskId, t.Name, t.ActionKind, t.ActionValue, t.ScheduleKind, t.ScheduleValue, t.Enabled), t.RunNow && lease.Kind == "runTask")).ToArray());
                    using var taskReport = await http.PostAsJsonAsync($"/agent/v1/website-operations/{lease.OperationId:D}/task-runs",
                        new { leaseToken = lease.LeaseToken, tasks = states.Select(s => new { taskId = s.TaskId, lastRunUtc = s.LastRunUtc, exitCode = s.ExitCode, running = s.Running }).ToArray() }, cancellationToken);
                    taskReport.EnsureSuccessStatusCode();
                }
                else
                    IisManagedSiteActions.Execute(lease.SiteId, lease.Kind, lease.PrimaryHostname, lease.Hostnames, lease.Port, siteParent, lease.DocumentRoot);
                success = true;
                await RecordCompletionStageAsync(journal, "website-operation", "verified");
            }
        }
        catch (Exception error)
        {
            await RecordCompletionStageAsync(journal, "website-operation", "error-" + error.GetType().Name);
        }

        try
        {
            if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty)
                return LabAgentResult.NeedsAttention;

            await RecordCompletionStageAsync(journal, "report", "starting");
            using var report = await http.PostAsJsonAsync($"/agent/v1/website-operations/{lease.OperationId:D}/complete",
                new { leaseToken = lease.LeaseToken, verifiedSuccess = success }, CancellationToken.None);
            if (!report.IsSuccessStatusCode)
                await RecordCompletionStageAsync(journal, "report", "http-" + (int)report.StatusCode);
            report.EnsureSuccessStatusCode();
            await RecordCompletionStageAsync(journal, "report", "accepted");
            return success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
        }
        finally { journal?.Dispose(); }
    }

    /// <summary>Claims one subscription data-deletion lease and executes it. Never runs unless <see cref="SubscriptionPurgeAction.Enabled"/>.</summary>
    internal async Task<LabAgentResult> RunSubscriptionPurgeOnceAsync(string privateRoot, CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        if (!SubscriptionPurgeAction.Enabled) return LabAgentResult.NoJobs;
        if (!Path.IsPathFullyQualified(privateRoot)) throw new ArgumentException("Absolute private root required.");
        using var response = await http.PostAsync("/agent/v1/subscription-purge/claim", null, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<PurgeLease>(cancellationToken) ?? throw new InvalidOperationException("Missing purge lease.");
        if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty) throw new InvalidOperationException("Invalid purge lease.");
        IReadOnlyList<PurgeItemReport> items;
        try
        {
            if (lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddSeconds(30)) throw new PurgeRefusedException("lease_too_short");
            items = await SubscriptionPurgeAction.ExecuteAsync(privateRoot, lease, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (PurgeRefusedException refused) { items = [new("lease", lease.OperationId.ToString("D"), PurgeItemReport.Refused, refused.Code)]; }
        catch (Exception error) { items = [new("lease", lease.OperationId.ToString("D"), PurgeItemReport.Failed, "error_" + error.GetType().Name)]; }
        var success = SubscriptionPurgeAction.Succeeded(items);
        using var complete = await http.PostAsJsonAsync($"/agent/v1/subscription-purge/{lease.OperationId:D}/complete",
            new { leaseToken = lease.LeaseToken, success, items }, CancellationToken.None);
        complete.EnsureSuccessStatusCode();
        return success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
    }

    internal async Task<LabAgentResult> RunRetentionCleanupOnceAsync(CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var response = await http.PostAsync("/agent/v1/backup-retention/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabRetentionCleanupLease>(cancellationToken) ?? throw new InvalidOperationException("Missing retention cleanup lease.");
        if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.BackupId == Guid.Empty || lease.SiteId == Guid.Empty ||
            lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddSeconds(30))
            throw new InvalidOperationException("Invalid retention cleanup lease.");

        var success = false;
        string? error = null;
        try
        {
            await BackupMaintenanceAction.CleanupExpiredAsync(
                lease.BackupId, lease.SiteId,
                new BackupStorageConfig(lease.StorageProvider,lease.StorageEndpoint,lease.StorageRegion,lease.StorageBucket,lease.StoragePrefix),
                cancellationToken);
            success = true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { error = "retention-cleanup-failed"; }

        using var complete = await http.PostAsJsonAsync($"/agent/v1/backup-retention/{lease.OperationId:D}/complete",
            new { leaseToken = lease.LeaseToken, success, errorCode = error }, cancellationToken);
        complete.EnsureSuccessStatusCode();
        return success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
    }

    internal async Task<LabAgentResult> RunBackupExportOnceAsync(CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var response = await http.PostAsync("/agent/v1/backup-exports/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabBackupExportLease>(cancellationToken) ?? throw new InvalidOperationException("Missing backup export lease.");
        if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.ExportId == Guid.Empty || lease.BackupId == Guid.Empty || lease.SiteId == Guid.Empty ||
            lease.Items is null || lease.Items.Count is < 1 or > 101 || lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddMinutes(2))
            throw new InvalidOperationException("Invalid backup export lease.");

        BackupMaintenanceAction.ExportResult? result = null;
        try
        {
            result = await BackupMaintenanceAction.CreateExportAsync(
                lease.ExportId, lease.BackupId, lease.SiteId, lease.ManifestSha256,
                new BackupStorageConfig(lease.StorageProvider,lease.StorageEndpoint,lease.StorageRegion,lease.StorageBucket,lease.StoragePrefix),
                lease.Items.Select(i => new BackupMaintenanceAction.ExportItem(i.ItemId,i.Kind,i.DatabaseId,i.Engine,i.SizeBytes,i.Sha256,i.StorageKey)).ToArray(),
                cancellationToken);
            await using var input = new FileStream(result.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024*1024, FileOptions.Asynchronous|FileOptions.SequentialScan);
            using var content = new StreamContent(input, 1024*1024);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
            content.Headers.ContentLength = checked((long)result.SizeBytes);
            var url = $"/agent/v1/backup-exports/{lease.ExportId:D}/upload?operationId={lease.OperationId:D}&leaseToken={lease.LeaseToken:D}";
            using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
            using var upload = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            upload.EnsureSuccessStatusCode();
            return LabAgentResult.Succeeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            try
            {
                using var fail = await http.PostAsJsonAsync($"/agent/v1/backup-exports/{lease.ExportId:D}/fail",
                    new { operationId = lease.OperationId, leaseToken = lease.LeaseToken, errorCode = "export-build-or-upload-failed" }, CancellationToken.None);
            }
            catch { }
            return LabAgentResult.NeedsAttention;
        }
        finally
        {
            if (result is not null) BackupMaintenanceAction.DeleteExportFile(result.Path);
        }
    }

    internal async Task<LabAgentResult> RunRestoreOperationOnceAsync(string privateRoot, CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Disposable VM administrator required.");
        if (!Path.IsPathFullyQualified(privateRoot)) throw new ArgumentException("Absolute private root required.");

        using var response = await http.PostAsync("/agent/v1/restore-operations/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabRestoreOperationLease>(cancellationToken) ?? throw new InvalidOperationException("Missing restore operation.");
        if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.BackupId == Guid.Empty || lease.SiteId == Guid.Empty ||
            string.IsNullOrWhiteSpace(lease.ManifestSha256) || lease.Items is null || lease.Items.Count is < 1 or > 101 ||
            lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddMinutes(2))
            throw new InvalidOperationException("Invalid restore operation lease.");

        RestoreExecutionAction.Result result;
        try
        {
            result = await RestoreExecutionAction.ExecuteAsync(
                lease.OperationId, lease.BackupId, lease.SiteId, ManagedStorageLayout.SiteParent(privateRoot,lease.SubscriptionId,lease.StorageLayoutVersion), lease.DocumentRoot, lease.ManifestSha256,
                new BackupStorageConfig(lease.StorageProvider,lease.StorageEndpoint,lease.StorageRegion,lease.StorageBucket,lease.StoragePrefix),
                lease.Items.Select(i => new RestoreExecutionAction.RestoreLeaseItem(
                    i.ItemId,i.Kind,i.DatabaseId,i.Engine,i.DatabaseName,i.LoginName,i.SizeBytes,i.Sha256,i.StorageKey)).ToArray(),
                cancellationToken,lease.ArtifactSiteId,lease.ArtifactBackupId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            result = new(false,"restore-execution-failed");
        }

        using var report = await http.PostAsJsonAsync($"/agent/v1/restore-operations/{lease.OperationId:D}/complete",
            new { leaseToken = lease.LeaseToken, success = result.Success, errorCode = result.ErrorCode }, cancellationToken);
        report.EnsureSuccessStatusCode();
        return result.Success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
    }

    internal async Task<LabAgentResult> RunBackupOperationOnceAsync(string privateRoot, CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Disposable VM administrator required.");
        if (!Path.IsPathFullyQualified(privateRoot)) throw new ArgumentException("Absolute private root required.");

        using var response = await http.PostAsync("/agent/v1/backup-operations/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabBackupOperationLease>(cancellationToken) ?? throw new InvalidOperationException("Missing backup operation.");
        if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.BackupId == Guid.Empty || lease.SiteId == Guid.Empty ||
            lease.Scope is not ("files" or "databases" or "full") || lease.Items is null || lease.Items.Count > 101 ||
            lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddMinutes(1))
            throw new InvalidOperationException("Invalid backup operation lease.");

        var result = await BackupExecutionAction.CreateAsync(
            lease.BackupId, lease.SiteId, ManagedStorageLayout.SiteParent(privateRoot,lease.SubscriptionId,lease.StorageLayoutVersion), lease.DocumentRoot,
            new BackupStorageConfig(lease.StorageProvider,lease.StorageEndpoint,lease.StorageRegion,lease.StorageBucket,lease.StoragePrefix),
            lease.Items.Select(i => new BackupExecutionAction.BackupLeaseItem(i.ItemId,i.Kind,i.DatabaseId,i.Engine,i.DatabaseName)).ToArray(),
            cancellationToken);

        using var report = await http.PostAsJsonAsync($"/agent/v1/backup-operations/{lease.OperationId:D}/complete",
            new {
                leaseToken = lease.LeaseToken,
                success = result.Success,
                totalSizeBytes = result.TotalSizeBytes,
                manifestSha256 = result.ManifestSha256,
                errorCode = result.ErrorCode,
                items = result.Items.Select(i => new {
                    i.ItemId,i.Kind,i.DatabaseId,i.Engine,i.SizeBytes,i.Sha256,i.StorageKey,i.State,i.ErrorCode
                }).ToArray()
            }, cancellationToken);
        report.EnsureSuccessStatusCode();
        return result.Success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
    }

    internal async Task<LabAgentResult> RunDatabaseOperationOnceAsync(CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Disposable VM administrator required.");

        using var response = await http.PostAsync("/agent/v1/database-operations/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabDatabaseOperationLease>(cancellationToken) ?? throw new InvalidOperationException("Missing database operation.");
        if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.DatabaseId == Guid.Empty ||
            lease.Engine is not ("sqlserver" or "mysql" or "mariadb") ||
            lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddSeconds(30))
            throw new InvalidOperationException("Invalid database operation lease.");

        var result = await DatabaseProvisioningAction.ExecuteAsync(
            lease.DatabaseId, lease.Engine, lease.DatabaseName, lease.LoginName, lease.QuotaMb, cancellationToken);

        if (result.Success && result.Password is not null)
        {
            using var secret = await http.PostAsJsonAsync($"/agent/v1/database-operations/{lease.OperationId:D}/credential",
                new { leaseToken = lease.LeaseToken, databaseId = lease.DatabaseId, password = result.Password }, cancellationToken);
            secret.EnsureSuccessStatusCode();
        }

        using var report = await http.PostAsJsonAsync($"/agent/v1/database-operations/{lease.OperationId:D}/complete",
            new { leaseToken = lease.LeaseToken, verifiedSuccess = result.Success, errorCode = result.ErrorCode }, cancellationToken);
        report.EnsureSuccessStatusCode();
        return result.Success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
    }

    /// <summary>Database users (panel flag ESC_PANEL_DATABASE_USERS and Agent flag ESC_AGENT_DATABASE_USERS=1): one queued create, re-grant, password reset or drop.</summary>
    internal async Task<LabAgentResult> RunDatabaseUserOperationOnceAsync(CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Disposable VM administrator required.");

        using var response = await http.PostAsync("/agent/v1/database-user-operations/claim", null, cancellationToken);
        // 404: the panel has the feature switched off. Nothing to do, and it must not stop the other work of this cycle.
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabDatabaseUserLease>(cancellationToken) ?? throw new InvalidOperationException("Missing database user operation.");
        if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.UserId == Guid.Empty ||
            lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddSeconds(30) || lease.Grants is null)
            throw new InvalidOperationException("Invalid database user operation lease.");

        var result = await DatabaseUserAction.ExecuteAsync(lease.UserId, lease.Kind, lease.Engine, lease.LoginName,
            lease.Grants.Select(g => new DatabaseUserAction.Grant(g.DatabaseId, g.DatabaseName, g.Access)).ToArray(), cancellationToken);

        if (result.Success && result.Password is not null)
        {
            using var secret = await http.PostAsJsonAsync($"/agent/v1/database-user-operations/{lease.OperationId:D}/credential",
                new { leaseToken = lease.LeaseToken, userId = lease.UserId, password = result.Password }, cancellationToken);
            secret.EnsureSuccessStatusCode();
        }
        using var report = await http.PostAsJsonAsync($"/agent/v1/database-user-operations/{lease.OperationId:D}/complete",
            new { leaseToken = lease.LeaseToken, verifiedSuccess = result.Success, errorCode = result.ErrorCode }, cancellationToken);
        report.EnsureSuccessStatusCode();
        return result.Success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
    }

    internal async Task<LabAgentResult> RunGithubDeploymentOnceAsync(string privateRoot,CancellationToken cancellationToken=default)
    {
        if(telemetryOnly)throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        if(!Path.IsPathFullyQualified(privateRoot))throw new ArgumentException("Absolute private root required.");
        using var response=await http.PostAsync("/agent/v1/github-deployments/claim",null,cancellationToken);
        if(response.StatusCode==HttpStatusCode.NoContent)return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease=await response.Content.ReadFromJsonAsync<LabGithubDeployLease>(cancellationToken)??throw new InvalidOperationException("Missing GitHub deployment.");
        if(lease.JobId==Guid.Empty||lease.LeaseToken==Guid.Empty||lease.SiteId==Guid.Empty||
           lease.ExpiresUtc.ToUniversalTime()<=DateTime.UtcNow.AddMinutes(1))
            throw new InvalidOperationException("Invalid GitHub deployment lease.");
        GithubDeploymentResult result;
        try
        {
            var siteParent=ManagedStorageLayout.SiteParent(privateRoot,lease.SubscriptionId,lease.StorageLayoutVersion);
            result=await GithubDeploymentAction.ExecuteAsync(lease.JobId,lease.SiteId,siteParent,lease.DocumentRoot,lease.RepoOwner,lease.RepoName,lease.BranchName,lease.RequestedCommit,cancellationToken);
        }
        catch(OperationCanceledException)when(cancellationToken.IsCancellationRequested){throw;}
        catch{result=new(false,null,"github-deploy-failed");}
        using var report=await http.PostAsJsonAsync($"/agent/v1/github-deployments/{lease.JobId:D}/complete",
            new{leaseToken=lease.LeaseToken,success=result.Success,commitSha=result.Commit,errorCode=result.ErrorCode},cancellationToken);
        report.EnsureSuccessStatusCode();
        return result.Success?LabAgentResult.Succeeded:LabAgentResult.NeedsAttention;
    }

    // Allow-listed Windows service start/stop/restart requested by an administrator. Off unless ESC_AGENT_SERVICE_CONTROL=1.
    internal async Task<LabAgentResult> RunServiceCommandOnceAsync(CancellationToken cancellationToken=default)
    {
        if(telemetryOnly)throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var response=await http.PostAsync("/agent/v1/service-commands/claim",null,cancellationToken);
        if(response.StatusCode==HttpStatusCode.NoContent||response.StatusCode==HttpStatusCode.NotFound)return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease=await response.Content.ReadFromJsonAsync<LabServiceCommandLease>(cancellationToken)??throw new InvalidOperationException("Missing service command.");
        if(lease.CommandId==Guid.Empty||lease.LeaseToken==Guid.Empty||lease.ExpiresUtc.ToUniversalTime()<=DateTime.UtcNow.AddSeconds(30))
            throw new InvalidOperationException("Invalid service command lease.");
        ServiceControlResult result;
        try{result=await WindowsServiceControl.ExecuteAsync(lease.Service,lease.Action,cancellationToken);}
        catch(OperationCanceledException)when(cancellationToken.IsCancellationRequested){throw;}
        catch{result=new(false,"unknown","service-command-failed");}
        using var report=await http.PostAsJsonAsync($"/agent/v1/service-commands/{lease.CommandId:D}/complete",
            new{leaseToken=lease.LeaseToken,success=result.Success,resultState=result.State,errorCode=result.ErrorCode},cancellationToken);
        report.EnsureSuccessStatusCode();
        return result.Success?LabAgentResult.Succeeded:LabAgentResult.NeedsAttention;
    }

    internal async Task<LabAgentResult> RunFileOperationOnceAsync(string privateRoot, CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        if (!Path.IsPathFullyQualified(privateRoot)) throw new ArgumentException("Absolute private root required.");
        using var claim = new HttpRequestMessage(HttpMethod.Post, "/agent/v1/file-operations/claim");
        claim.Headers.Add("X-ESC-File-Operations", "3");
        using var response = await http.SendAsync(claim, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabFileOperationLease>(cancellationToken) ?? throw new InvalidOperationException("Missing file operation.");
        if (lease.OperationId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.SiteId == Guid.Empty ||
            (lease.Kind is not ("list" or "read" or "write" or "delete" or "mkdir" or "rename") && !FileOperationLimits.IsExtended(lease.Kind) && !WebLogs.IsLogKind(lease.Kind)) ||
            lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddSeconds(15))
            throw new InvalidOperationException("Invalid file operation lease.");
        byte[]? content = null;
        if (lease.ContentBase64 is not null)
        {
            try { content = Convert.FromBase64String(lease.ContentBase64); }
            catch (FormatException) { content = null; }
        }
        ManagedFileAction.Result result;
        ManagedFileAction.StagedUpload? staged = null;
        if (lease.UploadSha256 is not null && lease.UploadSizeBytes is long stagedSize && lease.Kind == "upload")
            staged = new(stagedSize, lease.UploadSha256, token => OpenStagedUploadAsync(lease, token));
        // A staged upload can outlast the two-minute lease, so the agent keeps renewing it while it streams.
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var renewer = staged is null ? Task.CompletedTask : RenewFileLeaseAsync(lease.OperationId, lease.LeaseToken, execution);
        try
        {
            if (WebLogs.IsLogKind(lease.Kind))
                result = WebLogAction.Execute(lease.SiteId, lease.Kind, lease.RelativePath, lease.DestinationPath);
            else
            {
            var siteParent=ManagedStorageLayout.SiteParent(privateRoot,lease.SubscriptionId,lease.StorageLayoutVersion);
            result = await ManagedFileAction.ExecuteAsync(lease.SiteId, siteParent, lease.DocumentRoot, lease.Kind, lease.RelativePath, lease.DestinationPath, content, execution.Token, staged);
            }
        }
        catch
        {
            result = new(false, null, "file-operation-failed");
        }
        finally
        {
            execution.Cancel();
            try { await renewer; } catch (OperationCanceledException) { }
        }
        var resultBase64 = result.Payload is null ? null : Convert.ToBase64String(result.Payload);
        using var report = await http.PostAsJsonAsync($"/agent/v1/file-operations/{lease.OperationId:D}/complete",
            new { leaseToken = lease.LeaseToken, success = result.Success, resultBase64, errorCode = result.ErrorCode }, cancellationToken);
        report.EnsureSuccessStatusCode();
        return result.Success ? LabAgentResult.Succeeded : LabAgentResult.NeedsAttention;
    }

    private async Task<Stream> OpenStagedUploadAsync(LabFileOperationLease lease, CancellationToken token)
    {
        // Headers only: the 10 second client timeout must not cap how long a large body takes to stream.
        var response = await http.GetAsync($"/agent/v1/file-operations/{lease.OperationId:D}/content?leaseToken={lease.LeaseToken:D}", HttpCompletionOption.ResponseHeadersRead, token);
        try
        {
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength != lease.UploadSizeBytes) throw new InvalidDataException("Staged upload size differs.");
            return new ResponseBodyStream(await response.Content.ReadAsStreamAsync(token), response);
        }
        catch { response.Dispose(); throw; }
    }

    private async Task RenewFileLeaseAsync(Guid operationId, Guid leaseToken, CancellationTokenSource execution)
    {
        var failures = 0;
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), execution.Token);
                try
                {
                    using var response = await http.PostAsJsonAsync($"/agent/v1/file-operations/{operationId:D}/renew", new { leaseToken }, execution.Token);
                    if (response.StatusCode == HttpStatusCode.Conflict) { execution.Cancel(); return; }
                    response.EnsureSuccessStatusCode();
                    failures = 0;
                }
                catch (HttpRequestException) when (++failures < 3) { }
                catch (TaskCanceledException) when (!execution.IsCancellationRequested && ++failures < 3) { }
                catch (HttpRequestException) { execution.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested) { }
    }

    private sealed class ResponseBodyStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { inner.Dispose(); response.Dispose(); } base.Dispose(disposing); }
    }

    internal async Task<LabAgentResult> RunAcmeStagingOnceAsync(string privateRoot, string accountEmail, string protectedAccountKeyFile, CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("Disposable VM administrator required.");
        if (!Path.IsPathFullyQualified(privateRoot) || !Path.IsPathFullyQualified(protectedAccountKeyFile))
            throw new ArgumentException("Absolute lab paths required.");

        using var response = await http.PostAsync("/agent/v1/ssl-orders/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabAcmeOrderLease>(cancellationToken) ?? throw new InvalidOperationException("Missing ACME order.");
        if (lease.OrderId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.SiteId == Guid.Empty ||
            lease.Provider != "acme-http01" || lease.Port != 80 ||
            SiteValidator.Validate(new SiteRequest("ssl", lease.Hostname, 80)).Count != 0 ||
            lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddMinutes(1))
        {
            using var bad = await http.PostAsJsonAsync($"/agent/v1/ssl-orders/{lease.OrderId:D}/fail",
                new { leaseToken = lease.LeaseToken, errorCode = "invalid-acme-lease" }, cancellationToken);
            bad.EnsureSuccessStatusCode();
            return LabAgentResult.NeedsAttention;
        }

        // The panel names the Let's Encrypt environment; the Agent must opt in separately before it will touch production.
        string directoryName;
        try { directoryName = Esc.Panel.Core.AcmeDirectory.Parse(lease.AcmeDirectory); } catch (ArgumentException) { directoryName = "invalid"; }
        if (directoryName == "invalid" ||
            (directoryName == Esc.Panel.Core.AcmeDirectory.Production &&
             (!Esc.Panel.Core.AcmeDirectory.AgentAllowsProduction(Environment.GetEnvironmentVariable("ESC_AGENT_ACME_PRODUCTION")) ||
              !Esc.Panel.Core.AcmeDirectory.ProductionKeyFileName(protectedAccountKeyFile))))
        {
            using var refused = await http.PostAsJsonAsync($"/agent/v1/ssl-orders/{lease.OrderId:D}/fail",
                new { leaseToken = lease.LeaseToken, errorCode = "acme-production-not-allowed" }, cancellationToken);
            refused.EnsureSuccessStatusCode();
            return LabAgentResult.NeedsAttention;
        }
        try
        {
            var issued = await AcmeStagingIssuer.IssueAsync(lease.SiteId, lease.Hostname, ManagedStorageLayout.SiteParent(privateRoot,lease.SubscriptionId,lease.StorageLayoutVersion), lease.DocumentRoot, accountEmail, protectedAccountKeyFile, Esc.Panel.Core.AcmeDirectory.UriFor(directoryName), cancellationToken);
            using var report = await http.PostAsJsonAsync($"/agent/v1/ssl-orders/{lease.OrderId:D}/complete",
                new { leaseToken = lease.LeaseToken, certificateSha256 = issued.Sha256, notAfterUtc = issued.NotAfterUtc }, cancellationToken);
            report.EnsureSuccessStatusCode();
            return LabAgentResult.Succeeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            try
            {
                using var fail = await http.PostAsJsonAsync($"/agent/v1/ssl-orders/{lease.OrderId:D}/fail",
                    new { leaseToken = lease.LeaseToken, errorCode = "acme-staging-failed" }, CancellationToken.None);
            }
            catch { }
            return LabAgentResult.NeedsAttention;
        }
    }

    private sealed record LabSslUploadLease(Guid OrderId, Guid LeaseToken, Guid SiteId, string Hostname, string PfxBase64, string PfxPassword, DateTime ExpiresUtc);

    // Customer-uploaded certificate: claim (the panel deletes its sealed copy on claim), install through the SNI binding action, report.
    // Gated by ESC_AGENT_SSL_UPLOAD=1 in the loop and again inside Install. The PFX bytes and password are never logged or written to disk here.
    internal async Task<LabAgentResult> RunSslUploadOnceAsync(CancellationToken cancellationToken = default)
    {
        if (telemetryOnly) throw new InvalidOperationException("Remote QA transport is telemetry-only.");
        using var response = await http.PostAsync("/agent/v1/ssl-uploads/claim", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NoContent || response.StatusCode == HttpStatusCode.NotFound) return LabAgentResult.NoJobs;
        response.EnsureSuccessStatusCode();
        var lease = await response.Content.ReadFromJsonAsync<LabSslUploadLease>(cancellationToken) ?? throw new InvalidOperationException("Missing upload order.");
        byte[]? pfx = null;
        try
        {
            if (lease.OrderId == Guid.Empty || lease.LeaseToken == Guid.Empty || lease.SiteId == Guid.Empty ||
                SiteValidator.Validate(new SiteRequest("ssl", lease.Hostname, 80)).Count != 0 ||
                lease.ExpiresUtc.ToUniversalTime() <= DateTime.UtcNow.AddMinutes(1))
            {
                await ReportSslFailureAsync(lease.OrderId, lease.LeaseToken, "invalid-upload-lease", cancellationToken);
                return LabAgentResult.NeedsAttention;
            }
            pfx = Convert.FromBase64String(lease.PfxBase64);
            var installed = IisSslBindingAction.Install(lease.SiteId, lease.Hostname, pfx, lease.PfxPassword, uploaded: true);
            using var report = await http.PostAsJsonAsync($"/agent/v1/ssl-orders/{lease.OrderId:D}/complete",
                new { leaseToken = lease.LeaseToken, certificateSha256 = installed.Sha256, notAfterUtc = installed.NotAfterUtc }, cancellationToken);
            report.EnsureSuccessStatusCode();
            return LabAgentResult.Succeeded;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch
        {
            try { await ReportSslFailureAsync(lease.OrderId, lease.LeaseToken, "upload-install-failed", CancellationToken.None); } catch { }
            return LabAgentResult.NeedsAttention;
        }
        finally { if (pfx is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(pfx); }
    }

    private async Task ReportSslFailureAsync(Guid orderId, Guid leaseToken, string code, CancellationToken cancellationToken)
    {
        using var fail = await http.PostAsJsonAsync($"/agent/v1/ssl-orders/{orderId:D}/fail", new { leaseToken, errorCode = code }, cancellationToken);
        fail.EnsureSuccessStatusCode();
    }

    private sealed record LabServiceCommandLease(Guid CommandId,Guid LeaseToken,string Service,string Action,DateTime ExpiresUtc);
    private sealed record LabGithubDeployLease(Guid JobId,Guid LeaseToken,Guid SiteId,Guid? SubscriptionId,int StorageLayoutVersion,string RepoOwner,string RepoName,string BranchName,string? RequestedCommit,string DocumentRoot,DateTime ExpiresUtc);
    private sealed record LabUsageSite(Guid SiteId,Guid? SubscriptionId,int StorageLayoutVersion,string DocumentRoot);
    private sealed record LabFsrmQuota(Guid SubscriptionId,int DiskQuotaMb,string QuotaState);
    private sealed record LabFsrmReport(Guid SubscriptionId,int ConfiguredQuotaMb,bool HardLimit,string Status,string? ErrorCode,DateTime ReportedUtc);
    private sealed record RetentionRenewalResult(DateTime ExpiresUtc);
    private sealed record LabRetentionVerificationArtifact(Guid ItemId,string Kind,ulong SizeBytes,string Sha256,string StorageKey);
    private sealed record LabRetentionVerificationLease(Guid VerificationId,Guid LeaseToken,Guid SiteId,
        Guid BackupId,string BackupManifestSha256,DateTime ExpiresUtc,string StorageProvider,
        string? StorageEndpoint,string? StorageRegion,string? StorageBucket,string StoragePrefix,
        IReadOnlyList<LabRetentionVerificationArtifact> Artifacts,Guid? SubscriptionId=null,int StorageLayoutVersion=0,string? DocumentRoot=null);
    private sealed record LabRetentionCleanupLease(Guid OperationId, Guid LeaseToken, Guid BackupId, Guid SiteId, string StorageProvider, string? StorageEndpoint, string? StorageRegion, string? StorageBucket, string StoragePrefix, DateTime ExpiresUtc);
    private sealed record LabBackupExportItem(Guid ItemId, string Kind, Guid? DatabaseId, string? Engine, ulong SizeBytes, string Sha256, string StorageKey);
    private sealed record LabBackupExportLease(Guid OperationId, Guid LeaseToken, Guid ExportId, Guid BackupId, Guid SiteId, string ManifestSha256, string StorageProvider, string? StorageEndpoint, string? StorageRegion, string? StorageBucket, string StoragePrefix, IReadOnlyList<LabBackupExportItem> Items, DateTime ExpiresUtc);
    private sealed record LabRestoreArtifactLease(Guid ItemId, string Kind, Guid? DatabaseId, string? Engine, string? DatabaseName, string? LoginName, ulong SizeBytes, string Sha256, string StorageKey);
    private sealed record LabRestoreOperationLease(Guid OperationId, Guid LeaseToken, Guid BackupId, Guid SiteId, Guid? SubscriptionId, int StorageLayoutVersion, string DocumentRoot, string ManifestSha256, string StorageProvider, string? StorageEndpoint, string? StorageRegion, string? StorageBucket, string StoragePrefix, IReadOnlyList<LabRestoreArtifactLease> Items, DateTime ExpiresUtc, Guid? ArtifactSiteId=null, Guid? ArtifactBackupId=null);
    private sealed record LabBackupArtifactLease(Guid ItemId, string Kind, Guid? DatabaseId, string? Engine, string? DatabaseName);
    private sealed record LabBackupOperationLease(Guid OperationId, Guid LeaseToken, Guid BackupId, Guid SiteId, Guid? SubscriptionId, int StorageLayoutVersion, string Scope, string DocumentRoot, string StorageProvider, string? StorageEndpoint, string? StorageRegion, string? StorageBucket, string StoragePrefix, IReadOnlyList<LabBackupArtifactLease> Items, DateTime ExpiresUtc);
    private sealed record LabDatabaseUserGrant(Guid DatabaseId, string DatabaseName, string Access);
    private sealed record LabDatabaseUserLease(Guid OperationId, Guid LeaseToken, Guid UserId, Guid SiteId, string Kind, string Engine, string LoginName, List<LabDatabaseUserGrant>? Grants, DateTime ExpiresUtc);
    private sealed record LabDatabaseOperationLease(Guid OperationId, Guid LeaseToken, Guid DatabaseId, Guid SiteId, string Engine, string DatabaseName, string LoginName, int QuotaMb, DateTime ExpiresUtc);
    private sealed record LabFileOperationLease(Guid OperationId, Guid LeaseToken, Guid SiteId, Guid? SubscriptionId, int StorageLayoutVersion, string Kind, string RelativePath, string? DestinationPath, string? ContentBase64, string DocumentRoot, DateTime ExpiresUtc, long? UploadSizeBytes = null, string? UploadSha256 = null);
    private sealed record LabAcmeOrderLease(Guid OrderId, Guid LeaseToken, Guid SiteId, Guid? SubscriptionId, int StorageLayoutVersion, string Hostname, string Provider, string DocumentRoot, int Port, DateTime ExpiresUtc, string? AcmeDirectory = null);
    private sealed record LabWebsiteHttpRuleLease(Guid RuleId, string Kind, string SourcePath, string TargetValue, int? StatusCode);
    private sealed record LabWebsiteTransferLease(Guid AccessId, string Protocol, string LoginName, string? SshPublicKey, int? ListenPort, bool Enabled, string HomeDir = "", string Permission = "readwrite", bool IssuePassword = false, bool Remove = false);
    private sealed record LabProtectedUserLease(string LoginName, string PasswordHash);
    private sealed record LabProtectedDirLease(Guid DirId, string Path, string Realm, IReadOnlyList<LabProtectedUserLease> Users);
    private sealed record LabWebsiteScheduledTaskLease(Guid TaskId, string Name, string ActionKind, string ActionValue, string ScheduleKind, string ScheduleValue, bool Enabled, bool RunNow = false);
    private sealed record LabWebsiteOperationLease(Guid OperationId, Guid LeaseToken, Guid SiteId, Guid? SubscriptionId, int StorageLayoutVersion, string Kind, string PrimaryHostname, IReadOnlyList<string> Hostnames, int Port, string DocumentRoot, string RuntimeKind, string? RuntimeVersion, int CpuLimitPercent, int PrivateMemoryMb, DateTime ExpiresUtc, IReadOnlyList<LabWebsiteHttpRuleLease> HttpRules, IReadOnlyList<LabWebsiteTransferLease> TransferAccess, IReadOnlyList<LabWebsiteScheduledTaskLease> ScheduledTasks, IReadOnlyList<LabProtectedDirLease>? ProtectedDirs = null);
    private sealed record LabLease(Guid JobId, Guid LeaseToken, string Platform, Guid? SubscriptionId, int StorageLayoutVersion, int? DiskQuotaMb, SiteRequest? Site, DateTime ExpiresUtc);
    private static bool PrivateIpv4(IPAddress ip)
    {
        if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
    }
    public void Dispose() => http.Dispose();
}
