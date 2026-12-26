using System.Security.Cryptography.X509Certificates;
using Esc.Panel.Agent;
using System.Text.Json;
using Esc.Panel.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Web.Administration;

// This manual SQL test creates resources and deliberately never drops them automatically.
if (args.Length == 1 && args[0] == "--sql-vm-smoke")
{
    if (Environment.GetEnvironmentVariable("ESC_SQL_LAB_CONFIRM") != "DISPOSABLE_VM_ONLY") { Console.Error.WriteLine("Disposable VM acknowledgement required."); return 64; }
    var connection = Environment.GetEnvironmentVariable("ESC_SQL_LAB_CONNECTION");
    var password = Environment.GetEnvironmentVariable("ESC_SQL_LAB_LOGIN_PASSWORD");
    if (string.IsNullOrWhiteSpace(connection) || string.IsNullOrEmpty(password)) { Console.Error.WriteLine("Lab connection and test login password required."); return 64; }
    using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
    if (!new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)) { Console.Error.WriteLine("Administrator on disposable VM required."); return 64; }
    var id = Guid.NewGuid();
    var result = await SqlServerLabProvisioner.CreateAsync(id, connection, password, true);
    Console.WriteLine(JsonSerializer.Serialize(new { jobId = id, outcome = result.Outcome.ToString(), result.Stage, result.DatabaseName, result.LoginName }));
    return result.Outcome == SqlLabOutcome.Created ? 0 : 2;
}
// Explicitly gated disposable-VM-only test. Never used by the service or API.
if (args.Length == 1 && args[0] == "--iis-vm-smoke")
{
    if (Environment.GetEnvironmentVariable("ESC_IIS_LAB_CONFIRM") != "DISPOSABLE_VM_ONLY") { Console.Error.WriteLine("Disposable VM acknowledgement required."); return 64; }
    var root = Environment.GetEnvironmentVariable("ESC_IIS_LAB_PRIVATE_ROOT");
    if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) { Console.Error.WriteLine("A presecured absolute lab root is required."); return 64; }
    var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
    var principal = new System.Security.Principal.WindowsPrincipal(identity);
    if (!principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)) { Console.Error.WriteLine("An administrator account on the disposable VM is required."); return 64; }
    var id = Guid.NewGuid();
    try {
        var plan = WindowsSitePlan.Create(id, root, "esc-" + id.ToString("N") + ".invalid", 49377);
        var result = await ProvisioningWorkflow.VerifyAndRemoveAsync(plan);
        Console.WriteLine(JsonSerializer.Serialize(new { jobId = id, result = result.Outcome.ToString(), failedStep = result.FailedStep, failedCompensations = result.FailedCompensations }));
        return result.Outcome == ProvisioningOutcome.VerifiedAndRemoved ? 0 : 2;
    } catch (Exception) { Console.Error.WriteLine("Lab test failed; inspect IIS and the dedicated root for job " + id.ToString("D")); return 2; }
}
// Explicit local test mode: it cannot execute IIS and marks claimed jobs as needing attention.
if (args.Length == 1 && args[0] == "--lab-check")
{
    if (Environment.GetEnvironmentVariable("ESC_AGENT_LAB_ENABLE") != "1") { Console.Error.WriteLine("Local lab mode is disabled."); return 64; }
    var caPath = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_CA");
    if (string.IsNullOrWhiteSpace(caPath)) { Console.Error.WriteLine("Laboratory certificates are not configured."); return 64; }
    try {
        using var cert = AgentCertificateSource.LoadClient();
        using var root = X509CertificateLoader.LoadCertificateFromFile(caPath);
        using var client = new LocalLabAgentClient(cert, root);
        Console.WriteLine(await client.CheckOnceAsync());
        return 0;
    }
    catch (Exception) { Console.Error.WriteLine("Local agent test failed; inspect the test environment."); return 1; }
}
if (args.Length == 1 && args[0] == "--firewall-vm-service")
    return await WebsiteFirewallService.RunAsync();

// Manual, elevated console on the isolated IIS VM.
if (args.Length == 1 && args[0] == "--firewall-vm-once")
    return await WebsiteFirewallLab.RunOnceAsync();

// A local, read-only diagnostic command. It is not exposed over the network.
if (args.Length == 1 && args[0] == "--inventory")
{
    var host = await HostMetrics.CollectAsync(CancellationToken.None);
    var services = WindowsServiceStatus.Collect();
    try
    {
        using var manager = new ServerManager();
        // A configured site may have no runtime object (e.g. IIS 0x800710D8).
        // Keep configuration and runtime reads independent for diagnostics only.
        var sites = manager.Sites.Select(site =>
        {
            var errors = new List<string>();
            T ReadField<T>(string field, Func<T> read, T fallback)
            {
                try { return read(); }
                catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                {
                    errors.Add(field);
                    return fallback;
                }
            }

            return new
            {
                Name = ReadField<string?>("Name", () => site.Name, null),
                Id = ReadField<long?>("Id", () => site.Id, null),
                State = ReadField("State", () => site.State.ToString(), "Unknown"),
                ApplicationPool = ReadField<string?>("ApplicationPool", () => site.Applications["/"]?.ApplicationPoolName, null),
                Bindings = ReadField("Bindings", () => site.Bindings.Select(binding =>
                    new { binding.Protocol, binding.BindingInformation }).ToArray(), []),
                Errors = errors.ToArray()
            };
        }).ToArray();
        var affectedSites = sites.Count(site => site.Errors.Length != 0);
        Console.WriteLine(JsonSerializer.Serialize(new { host, services, iis = new { status = "ok", sites, affectedSites } }));
        return 0;
    }
    catch (Exception)
    {
        // Do not include machine paths or stack traces in diagnostic output.
        Console.WriteLine(JsonSerializer.Serialize(new { host, services, iis = new { status = "unavailable", sites = Array.Empty<object>() } }));
        return 2;
    }
}
if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: Agent [--inventory | --lab-check | --iis-vm-smoke | --sql-vm-smoke | --firewall-vm-once]");
    return 64;
}
var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Services.AddWindowsService(options => options.ServiceName =
    Environment.GetEnvironmentVariable("ESC_AGENT_PRODUCTION_SERVICE") == "1" ? "ESCPanelAgentProduction" : "ESCPanelAgentLab");
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(30));
builder.Services.AddHostedService<Worker>();
var serviceHost = builder.Build();
if (Environment.GetEnvironmentVariable("ESC_AGENT_LAB_SERVICE") == "1" && Environment.GetEnvironmentVariable("ESC_AGENT_LAB_STDIN_SHUTDOWN") == "1")
    _ = Task.Run(async () => { await Console.In.ReadLineAsync(); serviceHost.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication(); });
await serviceHost.RunAsync();
return 0;
sealed class Worker(ILogger<Worker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        var production = Environment.GetEnvironmentVariable("ESC_AGENT_PRODUCTION_SERVICE") == "1";
        var productionExecution = AgentExecutionPolicy.ProductionEnabled;
        var laboratory = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_SERVICE") == "1";
        if (production && laboratory) throw new InvalidOperationException("Choose one Agent service mode.");
        if (!production && !laboratory)
        {
            logger.LogWarning("Agent polling is disabled; no IIS operations are enabled.");
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); } catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            return;
        }
        if (production && Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(key =>
            key.StartsWith("ESC_AGENT_LAB_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("ESC_AGENT_REMOTE_QA", StringComparison.OrdinalIgnoreCase) ||
            key == "ESC_AGENT_REMOTE_EXECUTION"))
            throw new InvalidOperationException("Production Agent cannot use QA configuration.");
        if (production && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ESC_AGENT_CLIENT_CERT_SHA256")))
            throw new InvalidOperationException("Production Agent requires a machine-store client certificate pin.");
        var ca = Environment.GetEnvironmentVariable(production ? "ESC_AGENT_PRODUCTION_CA" : "ESC_AGENT_LAB_CA");
        if (string.IsNullOrWhiteSpace(ca)) { logger.LogError("Lab certificates are missing. Polling is disabled."); return; }
        try
        {
            using var cert = AgentCertificateSource.LoadClient();
            using var root = X509CertificateLoader.LoadCertificateFromFile(ca);
            var remoteEndpoint = Environment.GetEnvironmentVariable("ESC_AGENT_REMOTE_QA_ENDPOINT");
            Uri? remoteUri = null;
            if (!string.IsNullOrWhiteSpace(remoteEndpoint))
            {
                if (Environment.GetEnvironmentVariable("ESC_AGENT_REMOTE_QA") != "ISOLATED_QA_ONLY" ||
                    !Uri.TryCreate(remoteEndpoint, UriKind.Absolute, out remoteUri))
                    throw new InvalidOperationException("Remote QA endpoint requires explicit isolated QA acknowledgement.");
            }
            var remoteExecution=Environment.GetEnvironmentVariable("ESC_AGENT_REMOTE_EXECUTION")=="DISPOSABLE_VM_ONLY";
            using var client = new LocalLabAgentClient(cert, root, remoteUri, remoteExecution, requireOnlineRevocation: production);
            if (production && !productionExecution) logger.LogWarning("Production Agent is telemetry-only; execution is disabled by configuration.");
            var executeIis = productionExecution || (laboratory && Environment.GetEnvironmentVariable("ESC_AGENT_LAB_EXECUTE_IIS") == "DISPOSABLE_VM_ONLY");
            var executeWebsiteOps = productionExecution || (laboratory && Environment.GetEnvironmentVariable("ESC_AGENT_LAB_EXECUTE_WEBSITE_OPS") == "DISPOSABLE_VM_ONLY");
            var executeAcmeStaging = AcmeGate.Enabled;
            // Customer certificate upload: OFF unless ESC_AGENT_SSL_UPLOAD=1 on an execution-enabled agent (and the panel has ESC_PANEL_SSL_UPLOAD=1).
            var executeSslUpload = (productionExecution || laboratory) && Environment.GetEnvironmentVariable("ESC_AGENT_SSL_UPLOAD") == "1";
            var executeFileManager = productionExecution || (laboratory && Environment.GetEnvironmentVariable("ESC_AGENT_LAB_FILE_MANAGER") == "DISPOSABLE_VM_ONLY");
            var executeDatabases = productionExecution || (laboratory && Environment.GetEnvironmentVariable("ESC_AGENT_LAB_DATABASES") == "DISPOSABLE_VM_ONLY");
            var executeBackup = productionExecution || (laboratory && Environment.GetEnvironmentVariable("ESC_AGENT_LAB_BACKUP") == "DISPOSABLE_VM_ONLY");
            var executeRestore = productionExecution || (laboratory && Environment.GetEnvironmentVariable("ESC_AGENT_LAB_RESTORE") == "DISPOSABLE_VM_ONLY");
            var executeRetentionProof = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_RETENTION_VERIFY") == "DISPOSABLE_VM_ONLY";
            var executeRetention = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_RETENTION") == "DISPOSABLE_VM_ONLY";
            var executeSubscriptionPurge = SubscriptionPurgeAction.Enabled;
            var executeExport = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_EXPORT") == "DISPOSABLE_VM_ONLY";
            var collectUsage = productionExecution || Environment.GetEnvironmentVariable("ESC_AGENT_LAB_USAGE") == "DISPOSABLE_VM_ONLY";
            var executeFsrm = productionExecution || Environment.GetEnvironmentVariable("ESC_AGENT_LAB_FSRM") == "DISPOSABLE_VM_ONLY";
            var executeServiceControl = WindowsServiceControl.Enabled && remoteUri is null;
            var executeGithubDeploy = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_GITHUB_DEPLOY") == "DISPOSABLE_VM_ONLY";
            var acmeEmail = Environment.GetEnvironmentVariable(production ? "ESC_AGENT_ACME_EMAIL" : "ESC_ACME_STAGING_EMAIL");
            var acmeKeyFile = Environment.GetEnvironmentVariable(production ? "ESC_AGENT_ACME_ACCOUNT_KEY_FILE" : "ESC_ACME_STAGING_ACCOUNT_KEY_FILE");
            var privateRoot = Environment.GetEnvironmentVariable(production ? "ESC_AGENT_PRODUCTION_PRIVATE_ROOT" : "ESC_IIS_LAB_PRIVATE_ROOT");
            var claimWithoutExecution = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_CLAIM_ONLY") == "1";
            if (remoteUri is not null && !remoteExecution && (executeIis || executeWebsiteOps || executeAcmeStaging || executeSslUpload || executeFileManager || executeDatabases || executeBackup || executeRestore || executeRetentionProof || executeRetention || executeSubscriptionPurge || executeExport || collectUsage || executeFsrm || executeGithubDeploy || claimWithoutExecution))
                throw new InvalidOperationException("Remote QA permits telemetry only.");
            if(remoteExecution&&executeRetention)throw new InvalidOperationException("Remote QA backup deletion remains disabled.");
            if ((executeSubscriptionPurge || executeIis || executeWebsiteOps || executeAcmeStaging || executeFileManager || executeBackup || executeRestore || executeRetentionProof || collectUsage || executeFsrm || executeGithubDeploy) && (string.IsNullOrWhiteSpace(privateRoot) || !Path.IsPathFullyQualified(privateRoot)))
                throw new InvalidOperationException("Private lab root required.");
            if (executeAcmeStaging && (string.IsNullOrWhiteSpace(acmeEmail) || string.IsNullOrWhiteSpace(acmeKeyFile) || !Path.IsPathFullyQualified(acmeKeyFile)))
                throw new InvalidOperationException("ACME staging email and protected account key path are required.");
            if (executeFsrm && !productionExecution && Environment.GetEnvironmentVariable("ESC_FSRM_LAB_CONFIRM") != "DISPOSABLE_VM_ONLY")
                throw new InvalidOperationException("FSRM disposable-VM acknowledgement is required.");
            var nextUsageUtc=DateTime.MinValue;
            var nextFsrmUtc=DateTime.MinValue;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await client.PublishMetricsAsync(new AgentTelemetry(await HostMetrics.CollectAsync(token), WindowsServiceStatus.Collect()) { Processes = AdvancedHostMetrics.CollectProcesses(), Network = await AdvancedHostMetrics.CollectNetworkAsync(token), DatabaseEngines = await DatabaseCapabilityProbe.CollectAsync(token), ServiceCatalog = WindowsServiceStatus.CollectCatalog(), UptimeSeconds = Environment.TickCount64 / 1000 }, token);
                    if(executeFsrm && DateTime.UtcNow>=nextFsrmUtc)
                    {
                        var fsrm=await client.ReconcileFsrmAsync(privateRoot!,token);
                        logger.LogInformation("FSRM hard quotas reconciled: {Configured}; failed: {Failed}",fsrm.Configured,fsrm.Failed);
                        nextFsrmUtc=DateTime.UtcNow.AddMinutes(5);
                    }
                    if (executeIis || claimWithoutExecution)
                    {
                        var result = executeIis ? await client.ProvisionOnceAsync(privateRoot!, token) : await client.CheckOnceAsync(token);
                        logger.LogInformation("Lab provisioning result: {Result}", result);
                    }
                    if (executeWebsiteOps)
                    {
                        var operation = await client.RunWebsiteOperationOnceAsync(privateRoot!, token);
                        logger.LogInformation("Lab website operation result: {Result}", operation);
                    }
                    if (executeServiceControl)
                    {
                        var serviceCommand = await client.RunServiceCommandOnceAsync(token);
                        logger.LogInformation("Service command result: {Result}", serviceCommand);
                    }
                    if (executeGithubDeploy)
                    {
                        var deployment = await client.RunGithubDeploymentOnceAsync(privateRoot!, token);
                        logger.LogInformation("Lab GitHub deployment result: {Result}", deployment);
                    }
                    if (executeDatabases)
                    {
                        var database = await client.RunDatabaseOperationOnceAsync(token);
                        logger.LogInformation("Lab database provisioning result: {Result}", database);
                    }
                    if (executeDatabases && Environment.GetEnvironmentVariable("ESC_AGENT_DATABASE_USERS") == "1")
                    {
                        var databaseUser = await client.RunDatabaseUserOperationOnceAsync(token);
                        logger.LogInformation("Database user operation result: {Result}", databaseUser);
                    }
                    if (executeBackup)
                    {
                        var backup = await client.RunBackupOperationOnceAsync(privateRoot!, token);
                        logger.LogInformation("Lab backup result: {Result}", backup);
                    }
                    if (executeRestore)
                    {
                        var restore = await client.RunRestoreOperationOnceAsync(privateRoot!, token);
                        logger.LogInformation("Lab restore result: {Result}", restore);
                    }
                    if (executeRetentionProof)
                    {
                        var proof=await client.VerifyRetainedBackupOnceAsync(privateRoot!,token);
                        logger.LogInformation("Lab retained backup verification: {Result}",proof);
                    }
                    if (executeRetention)
                    {
                        var cleanup = await client.RunRetentionCleanupOnceAsync(token);
                        logger.LogInformation("Lab retention cleanup result: {Result}", cleanup);
                    }
                    if (executeSubscriptionPurge)
                    {
                        var purge = await client.RunSubscriptionPurgeOnceAsync(privateRoot!, token);
                        logger.LogInformation("Subscription data deletion result: {Result}", purge);
                    }
                    if (executeExport)
                    {
                        var export = await client.RunBackupExportOnceAsync(token);
                        logger.LogInformation("Lab backup export result: {Result}", export);
                    }
                    if (executeAcmeStaging)
                    {
                        var ssl = await client.RunAcmeStagingOnceAsync(privateRoot!, acmeEmail!, acmeKeyFile!, token);
                        logger.LogInformation("ACME staging result: {Result}", ssl);
                    }
                    if (executeSslUpload)
                    {
                        var upload = await client.RunSslUploadOnceAsync(token);
                        logger.LogInformation("Certificate upload result: {Result}", upload);
                    }
                    if (executeFileManager)
                    {
                        var files = await client.RunFileOperationOnceAsync(privateRoot!, token);
                        logger.LogInformation("File Manager result: {Result}", files);
                    }
                    if(collectUsage && DateTime.UtcNow>=nextUsageUtc)
                    {
                        var usage=await client.PublishWebsiteUsageAsync(privateRoot!,token);
                        logger.LogInformation("Website quota usage reported: {Reported}; failed: {Failed}",usage.Reported,usage.Failed);
                        nextUsageUtc=DateTime.UtcNow.AddMinutes(5);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception) { logger.LogWarning("Local lab polling failed; retrying later. Claimed jobs are never automatically replayed."); }
                await Task.Delay(TimeSpan.FromSeconds(10), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { logger.LogError("Lab agent could not initialize; polling is disabled."); }
    }
}
