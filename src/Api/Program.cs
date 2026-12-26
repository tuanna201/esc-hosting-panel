using Esc.Panel.Api;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using System.Security.Cryptography.X509Certificates;
using MySqlConnector;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Http.Features;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Esc.Panel.Core;
using Esc.Panel.Data;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName =
    Environment.GetEnvironmentVariable("ESC_PANEL_PRODUCTION_AGENT_MTLS") == "1"
        ? "ESCPanelApiProduction"
        : "ESCPanelApiLab");
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 65536);
builder.Services.AddRateLimiter(options => {
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Per client address, so one caller cannot lock everyone else out of the reset pages.
    options.AddPolicy("password-reset", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("forgot-password", context => RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown", _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(10), QueueLimit = 0 }));
    options.AddFixedWindowLimiter("local-login", limiter => { limiter.PermitLimit = 5; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
    options.AddFixedWindowLimiter("dns-check", limiter => { limiter.PermitLimit = 30; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
    options.AddFixedWindowLimiter("login-as", limiter => { limiter.PermitLimit = 20; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
    options.AddFixedWindowLimiter("device-resume", limiter => { limiter.PermitLimit = 30; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
    options.AddFixedWindowLimiter("partner-api", limiter => { limiter.PermitLimit = 120; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
});
var config = builder.Configuration;
var experimentalAuth = config["ESC_PANEL_EXPERIMENTAL_AUTH"] == "1";
var productionAgentMtls = config["ESC_PANEL_PRODUCTION_AGENT_MTLS"] == "1";
var productionAgentExecution = config["ESC_PANEL_PRODUCTION_AGENT_EXECUTION"] == "1";
// Backup management slice (delete, pre-restore safety snapshot, subscription backup, admin overview, global schedule). OFF unless =1; see docs/backup-management.md.
var backupManage = config["ESC_PANEL_BACKUP_MANAGE"] == "1";
// Scheduled-task manager (default off): weekly/monthly schedules, "Run now", Agent run reports and failure e-mails.
var taskManager = config["ESC_PANEL_TASK_MANAGER"] == "1";
var signInHost = config["ESC_PANEL_SIGNIN_HTTPS_HOST"];
var productionSignIn = !string.IsNullOrEmpty(signInHost);
var productionAdmin = config["ESC_PANEL_PRODUCTION_ADMIN"] == "1";
if (productionAdmin && !productionSignIn)
    throw new InvalidOperationException("Public administration requires the production sign-in host.");
if (productionAgentExecution && !productionAgentMtls)
    throw new InvalidOperationException("Production Agent execution requires the production mTLS listener.");
if (productionAgentMtls && (productionSignIn || experimentalAuth ||
    config["ESC_PANEL_EXPERIMENTAL_AGENT_MTLS"] == "1" ||
    !string.IsNullOrWhiteSpace(config["ESC_PANEL_REMOTE_AGENT_LAB"]) ||
    config.AsEnumerable().Any(entry => entry.Key.StartsWith("ESC_PANEL_LAB_", StringComparison.OrdinalIgnoreCase) &&
        !string.IsNullOrWhiteSpace(entry.Value))))
    throw new InvalidOperationException("Production Agent requires a separate service without public or QA modes.");
if (productionSignIn &&
    (!PublicPanelSignIn.IsHost(signInHost!) || experimentalAuth ||
     config["ESC_PANEL_EXPERIMENTAL_AGENT_MTLS"] == "1" ||
     !string.IsNullOrWhiteSpace(config["ESC_PANEL_REMOTE_AGENT_LAB"]) ||
     !string.IsNullOrWhiteSpace(config["ESC_PANEL_REMOTE_AGENT_EXECUTION"]) ||
     config.AsEnumerable().Any(entry => entry.Key.StartsWith("ESC_PANEL_LAB_", StringComparison.OrdinalIgnoreCase) &&
         !string.IsNullOrWhiteSpace(entry.Value))))
    throw new InvalidOperationException("Public sign-in requires a dedicated HTTPS host and configuration without lab modes.");
var accountAuthentication = experimentalAuth || productionSignIn || productionAgentMtls;
MariaDbAccountStore? accounts = null;
MariaDbAccountAdminStore? accountAdmin = null;
MariaDbSubUserStore? subUsers = null;
MariaDbAddonStore? addons = null;
var addOnsEnabled = Environment.GetEnvironmentVariable("ESC_PANEL_ADDONS") == "1";
MariaDbMailSettingsStore? mailSettings = null;
MariaDbPasswordResetStore? passwordResets = null;
SecretBox? settingsBox = null;
IMailSender mailSender = new SmtpMailSender();
MariaDbTenantAdminStore? tenantAdmin = null;
MariaDbContactProfileStore? contactProfiles = null;
MariaDbNoticeStore? notices = null;
MariaDbWindowsServerStore? windowsServers = null;
MariaDbAlertStore? alerts = null;
MariaDbLoginLimiter? loginLimiter = null;
MariaDbPrincipalStore? principals = null;
MariaDbAuditStore? audit = null;
MariaDbTelemetryStore? telemetry = null;
MariaDbJobQueue? jobs = null;
MariaDbWebsiteStore? websites = null;
MariaDbSiteServicesStore? siteServices = null;
UploadStaging? uploadStaging = null;
var uploadSweepLock = new SemaphoreSlim(1, 1);
MariaDbServerRuntimeStore? serverRuntimes = null;
MariaDbAutomaticSslStore? automaticSsl = null;
MariaDbSslUploadStore? sslUploads = null;
SslUploadProtector? sslUploadProtector = null;
MariaDbJobRecoveryStore? recovery = null;
SessionTokenService? tokens = null;
MariaDbSessionStore? sessions = null;
MariaDbTrustedDeviceStore? devices = null;
var sessionPolicy = SessionPolicy.FromConfiguration(name => builder.Configuration[name]);
MariaDbTotpStore? totp = null;
MariaDbImpersonationStore? impersonation = null;
var mfaPolicy = MfaPolicy.FromConfiguration(name => builder.Configuration[name]);
var mfaDisabled = mfaPolicy.Disabled;
// Log in as customer needs a fresh authenticator code, so it stays off while MFA is switched off.
var loginAsPolicy = LoginAsPolicy.FromConfiguration(name => builder.Configuration[name]);
TotpSecretProtector? totpProtector = null;
TransferSecretProtector? transferProtector = null;
MariaDbTransferSecretStore? transferSecrets = null;
DatabaseSecretProtector? databaseProtector = null;
MariaDbWebsiteDatabaseStore? websiteDatabases = null;
MariaDbDatabaseUserStore? databaseUsers = null;
MariaDbBackupStore? backups = null;
MariaDbBackupAutomationStore? backupAutomation = null;
MariaDbServicePlanStore? servicePlans = null;
MariaDbResellerPlanStore? resellerPlans = null;
MariaDbPleskImportStore? pleskImport = null; // OFF unless ESC_PANEL_PLESK_IMPORT=1 (docs/plesk-migration.md)
MariaDbSubscriptionRemovalStore? subscriptionRemovals = null;
MariaDbSubscriptionOwnerStore? subscriptionOwners = null;
MariaDbResellerRemovalStore? resellerRemovals = null;
MariaDbSubscriptionPurgeStore? subscriptionPurge = null;
MariaDbWebsiteUsageStore? websiteUsage = null;
MariaDbMemberIntegrationStore? memberIntegration = null;
MariaDbPartnerApiStore? partnerApi = null;
MariaDbFsrmQuotaStore? fsrmQuotas = null;
MariaDbHostingMigrationStore? hostingMigrations = null;
MariaDbWebsiteRetentionStore? websiteRetention = null;
MariaDbRetentionVerificationLeases? retentionVerificationLeases = null;
MariaDbGithubDeploymentStore? githubDeployments = null;
MariaDbServerServiceStore? serviceCommands = null;
byte[]? memberWebhookKey = null;
if (accountAuthentication)
{
    if (productionSignIn || productionAgentMtls)
    {
        foreach (var setting in new[] { "ESC_PANEL_DATABASE_FILE", "ESC_PANEL_JWT_KEY_FILE", "ESC_PANEL_MFA_KEY_FILE" })
            if (string.IsNullOrWhiteSpace(config[setting]))
                throw new InvalidOperationException("Public sign-in requires protected credential files.");
    }

    var db = PanelSecretSource.Read(config, "ESC_PANEL_DATABASE");
    var secret = PanelSecretSource.Read(config, "ESC_PANEL_JWT_KEY");
    if (string.IsNullOrWhiteSpace(db) || string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Experimental authentication requires database and JWT key configuration.");
    byte[] key;
    try { key = Convert.FromBase64String(secret); } catch (FormatException) { throw new InvalidOperationException("Invalid JWT key encoding."); }
    if (productionSignIn || productionAgentMtls)
    {
        var database = new MySqlConnectionStringBuilder(db);
        if (string.IsNullOrWhiteSpace(database.Database) ||
            !string.Equals(database.Database, config["ESC_PANEL_SIGNIN_DATABASE"], StringComparison.Ordinal) ||
            new[] { "esc_panel_test", "mysql", "sys", "information_schema", "performance_schema" }
                .Contains(database.Database, StringComparer.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(database.UserID) ||
            string.Equals(database.UserID, "root", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Public sign-in requires a dedicated panel database and application account.");
    }
    var tokenScope = productionSignIn || productionAgentMtls ? "esc-panel-signin" : "esc-panel-alpha";
    tokens = new SessionTokenService(key, tokenScope, tokenScope);
    try
    {
        var mfaKeyConfig = PanelSecretSource.Read(config, "ESC_PANEL_MFA_KEY");
        if (!string.IsNullOrWhiteSpace(mfaKeyConfig))
        {
            byte[] mfaKey;
            try { mfaKey = Convert.FromBase64String(mfaKeyConfig); }
            catch (FormatException) { throw new InvalidOperationException("Invalid MFA key encoding."); }
            try
            {
                if (CryptographicOperations.FixedTimeEquals(key, mfaKey))
                    throw new InvalidOperationException("MFA key must be distinct from JWT key.");
                totpProtector = new TotpSecretProtector(mfaKey, 1);
                settingsBox = SecretBox.FromMasterKey(mfaKey);
            }
            finally { CryptographicOperations.ZeroMemory(mfaKey); }
        }
        totp = new MariaDbTotpStore(db, totpProtector);
        var settingsKeyConfig = PanelSecretSource.Read(config, "ESC_PANEL_SETTINGS_KEY");
        if (!string.IsNullOrWhiteSpace(settingsKeyConfig))
        {
            byte[] settingsKey;
            try { settingsKey = Convert.FromBase64String(settingsKeyConfig); }
            catch (FormatException) { throw new InvalidOperationException("Invalid settings key encoding."); }
            try { settingsBox = new SecretBox(settingsKey); }
            finally { CryptographicOperations.ZeroMemory(settingsKey); }
        }
        mailSettings = new MariaDbMailSettingsStore(db, settingsBox);
        passwordResets = new MariaDbPasswordResetStore(db);

        var transferKeyConfig = PanelSecretSource.Read(config, "ESC_PANEL_TRANSFER_KEY");
        if (!string.IsNullOrWhiteSpace(transferKeyConfig))
        {
            byte[] transferKey;
            try { transferKey = Convert.FromBase64String(transferKeyConfig); }
            catch (FormatException) { throw new InvalidOperationException("Invalid transfer key encoding."); }
            try
            {
                if (transferKey.Length != 32) throw new InvalidOperationException("Transfer key must decode to 32 bytes.");
                if (CryptographicOperations.FixedTimeEquals(key, transferKey))
                    throw new InvalidOperationException("Transfer key must be distinct from JWT key.");
                if (!string.IsNullOrWhiteSpace(mfaKeyConfig))
                {
                    byte[] compareMfa;
                    try { compareMfa = Convert.FromBase64String(mfaKeyConfig); }
                    catch (FormatException) { throw new InvalidOperationException("Invalid MFA key encoding."); }
                    try
                    {
                        if (compareMfa.Length == transferKey.Length && CryptographicOperations.FixedTimeEquals(compareMfa, transferKey))
                            throw new InvalidOperationException("Transfer key must be distinct from MFA key.");
                    }
                    finally { CryptographicOperations.ZeroMemory(compareMfa); }
                }
                transferProtector = new TransferSecretProtector(transferKey, 1);
                transferSecrets = new MariaDbTransferSecretStore(db, transferProtector);
            }
            finally { CryptographicOperations.ZeroMemory(transferKey); }
        }

        var databaseKeyConfig = PanelSecretSource.Read(config, "ESC_PANEL_DATABASE_CREDENTIAL_KEY");
        if (!string.IsNullOrWhiteSpace(databaseKeyConfig))
        {
            byte[] databaseKey;
            try { databaseKey = Convert.FromBase64String(databaseKeyConfig); }
            catch (FormatException) { throw new InvalidOperationException("Invalid database credential key encoding."); }
            try
            {
                if (databaseKey.Length != 32) throw new InvalidOperationException("Database credential key must decode to 32 bytes.");
                if (CryptographicOperations.FixedTimeEquals(key, databaseKey))
                    throw new InvalidOperationException("Database credential key must be distinct from JWT key.");
                if (!string.IsNullOrWhiteSpace(mfaKeyConfig))
                {
                    var compare = Convert.FromBase64String(mfaKeyConfig);
                    try { if (compare.Length == databaseKey.Length && CryptographicOperations.FixedTimeEquals(compare,databaseKey)) throw new InvalidOperationException("Database credential key must be distinct from MFA key."); }
                    finally { CryptographicOperations.ZeroMemory(compare); }
                }
                if (!string.IsNullOrWhiteSpace(transferKeyConfig))
                {
                    var compare = Convert.FromBase64String(transferKeyConfig);
                    try { if (compare.Length == databaseKey.Length && CryptographicOperations.FixedTimeEquals(compare,databaseKey)) throw new InvalidOperationException("Database credential key must be distinct from transfer key."); }
                    finally { CryptographicOperations.ZeroMemory(compare); }
                }
                databaseProtector = new DatabaseSecretProtector(databaseKey, 1);
            }
            finally { CryptographicOperations.ZeroMemory(databaseKey); }
        }
        var memberKeyConfig = PanelSecretSource.Read(config, "ESC_PANEL_MEMBER_WEBHOOK_KEY");
        if (!string.IsNullOrWhiteSpace(memberKeyConfig))
        {
            byte[] memberKey;
            try { memberKey = Convert.FromBase64String(memberKeyConfig); }
            catch (FormatException) { throw new InvalidOperationException("Invalid member webhook key encoding."); }
            try
            {
                if (memberKey.Length != 32) throw new InvalidOperationException("Member webhook key must decode to 32 bytes.");
                if (CryptographicOperations.FixedTimeEquals(key, memberKey))
                    throw new InvalidOperationException("Member webhook key must be distinct from JWT key.");
                foreach (var otherConfig in new[] { mfaKeyConfig, transferKeyConfig, databaseKeyConfig })
                {
                    if (string.IsNullOrWhiteSpace(otherConfig)) continue;
                    byte[] compare;
                    try { compare = Convert.FromBase64String(otherConfig); }
                    catch (FormatException) { continue; }
                    try
                    {
                        if (compare.Length == memberKey.Length && CryptographicOperations.FixedTimeEquals(compare, memberKey))
                            throw new InvalidOperationException("Member webhook key must be distinct from other panel keys.");
                    }
                    finally { CryptographicOperations.ZeroMemory(compare); }
                }
                memberWebhookKey = (byte[])memberKey.Clone();
            }
            finally { CryptographicOperations.ZeroMemory(memberKey); }
        }
    }
    finally { CryptographicOperations.ZeroMemory(key); }
    accounts = new MariaDbAccountStore(db);
    accountAdmin = new MariaDbAccountAdminStore(db);
    subUsers = new MariaDbSubUserStore(db);
    addons = new MariaDbAddonStore(db);
    tenantAdmin = new MariaDbTenantAdminStore(db);
    contactProfiles = new MariaDbContactProfileStore(db);
    notices = new MariaDbNoticeStore(db);
    alerts = new MariaDbAlertStore(db);
    if(config["ESC_PANEL_ALERT_CENTER"]=="1")
    {
        AlertSmtpOptions? smtp=null;
        if(config["ESC_PANEL_ALERT_EMAIL"]=="1")
        {
            var host=config["ESC_PANEL_ALERT_SMTP_HOST"];
            if(string.IsNullOrWhiteSpace(host)||!int.TryParse(config["ESC_PANEL_ALERT_SMTP_PORT"]??"587",out var smtpPort)||smtpPort is <1 or >65535)
                throw new InvalidOperationException("Invalid alert SMTP configuration.");
            var from=new System.Net.Mail.MailAddress(config["ESC_PANEL_ALERT_FROM"]??throw new InvalidOperationException("Missing alert sender."));
            var to=new System.Net.Mail.MailAddress(config["ESC_PANEL_ALERT_TO"]??throw new InvalidOperationException("Missing alert recipient."));
            var smtpUser=config["ESC_PANEL_ALERT_SMTP_USER"];
            smtp=new(host,smtpPort,from.Address,to.Address,smtpUser,PanelSecretSource.Read(config,"ESC_PANEL_ALERT_SMTP_PASSWORD"));
        }
        var alertStore=alerts;
        var smtpOptions=smtp;
        builder.Services.AddHostedService<AlertCenterService>(sp=>new AlertCenterService(alertStore,smtpOptions,sp.GetRequiredService<ILogger<AlertCenterService>>()));
    }
    windowsServers = new MariaDbWindowsServerStore(db);
    loginLimiter = new MariaDbLoginLimiter(db);
    sessions = new MariaDbSessionStore(db);
    impersonation = new MariaDbImpersonationStore(db);
    devices = new MariaDbTrustedDeviceStore(db);
    principals = new MariaDbPrincipalStore(db);
    audit = new MariaDbAuditStore(db);
    telemetry = new MariaDbTelemetryStore(db);
    jobs = new MariaDbJobQueue(db);
    websites = new MariaDbWebsiteStore(db);
    siteServices = new MariaDbSiteServicesStore(db);
    uploadStaging = UploadStaging.TryCreate(config["ESC_PANEL_UPLOAD_STAGING_ROOT"], config["ESC_PANEL_UPLOAD_STAGING_MAX_BYTES"]);
    websiteDatabases = new MariaDbWebsiteDatabaseStore(db, databaseProtector);
    databaseUsers = new MariaDbDatabaseUserStore(db, databaseProtector);
    backups = new MariaDbBackupStore(db);
    backupAutomation = new MariaDbBackupAutomationStore(db);
    servicePlans = new MariaDbServicePlanStore(db);
    resellerPlans = new MariaDbResellerPlanStore(db);
    if (config["ESC_PANEL_PLESK_IMPORT"] == "1") pleskImport = new MariaDbPleskImportStore(db);
    // Irreversible deletion of customer data stays OFF unless ESC_PANEL_SUBSCRIPTION_DATA_DELETION=1 (see docs/subscription-removal.md).
    var subscriptionDataDeletion = config["ESC_PANEL_SUBSCRIPTION_DATA_DELETION"] == "1";
    subscriptionRemovals = new MariaDbSubscriptionRemovalStore(db, subscriptionDataDeletion);
    // Catalog-only owner change; OFF unless ESC_PANEL_SUBSCRIPTION_OWNER_CHANGE=1 (see docs/subscription-owner-change.md).
    subscriptionOwners = new MariaDbSubscriptionOwnerStore(db, config["ESC_PANEL_SUBSCRIPTION_OWNER_CHANGE"] == "1");
    subscriptionPurge = subscriptionDataDeletion ? new MariaDbSubscriptionPurgeStore(db) : null;
    // Reseller removal is OFF unless ESC_PANEL_RESELLER_REMOVAL=1 (customer removal: ESC_PANEL_CUSTOMER_REMOVAL=1, docs/customer-removal.md) and needs the subscription removal worker (see docs/reseller-removal.md).
    var subscriptionRemovalWorker = config["ESC_PANEL_SUBSCRIPTION_REMOVAL"] != "0";
    resellerRemovals = new MariaDbResellerRemovalStore(db, subscriptionRemovals, config["ESC_PANEL_RESELLER_REMOVAL"] == "1" && subscriptionRemovalWorker, config["ESC_PANEL_CUSTOMER_REMOVAL"] == "1" && subscriptionRemovalWorker);
    if (subscriptionRemovalWorker)
    {
        builder.Services.AddSingleton(subscriptionRemovals);
        builder.Services.AddSingleton(resellerRemovals);
        builder.Services.AddHostedService<SubscriptionRemovalService>();
    }
    websiteUsage = new MariaDbWebsiteUsageStore(db);
    memberIntegration = new MariaDbMemberIntegrationStore(db);
    partnerApi = new MariaDbPartnerApiStore(db);
    fsrmQuotas = new MariaDbFsrmQuotaStore(db);
    hostingMigrations = new MariaDbHostingMigrationStore(db);
    websiteRetention = new MariaDbWebsiteRetentionStore(db);
    retentionVerificationLeases = new MariaDbRetentionVerificationLeases(db);
    githubDeployments = new MariaDbGithubDeploymentStore(db);
    serviceCommands = new MariaDbServerServiceStore(db);
    if (config["ESC_PANEL_MIGRATION_COORDINATOR"] == "1")
    {
        builder.Services.AddSingleton(hostingMigrations!);
        builder.Services.AddHostedService<HostingMigrationCoordinatorService>();
    }
    if (config["ESC_PANEL_LAB_EXPORT"] == "DISPOSABLE_VM_ONLY")
    {
        builder.Services.AddSingleton(backupAutomation);
        builder.Services.AddHostedService<BackupExportCleanupService>();
    }
    serverRuntimes = new MariaDbServerRuntimeStore(db);
    automaticSsl = new MariaDbAutomaticSslStore(db);
    // Customer certificate upload: OFF unless ESC_PANEL_SSL_UPLOAD=1 and a dedicated 32-byte key (base64) protects the transient bundle.
    if (config["ESC_PANEL_SSL_UPLOAD"] == "1")
    {
        var uploadKeyConfig = PanelSecretSource.Read(config, "ESC_PANEL_SSL_UPLOAD_KEY");
        byte[] uploadKey;
        try { uploadKey = Convert.FromBase64String(uploadKeyConfig ?? ""); }
        catch (FormatException) { throw new InvalidOperationException("Invalid ESC_PANEL_SSL_UPLOAD_KEY encoding."); }
        if (uploadKey.Length != 32) throw new InvalidOperationException("ESC_PANEL_SSL_UPLOAD_KEY must decode to 32 bytes.");
        sslUploadProtector = new SslUploadProtector(uploadKey, 1);
        CryptographicOperations.ZeroMemory(uploadKey);
        sslUploads = new MariaDbSslUploadStore(db, sslUploadProtector);
    }
    if (config["ESC_PANEL_SSL_RENEWAL_SCHEDULER"] == "1")
    {
        builder.Services.AddSingleton(automaticSsl);
        builder.Services.AddHostedService<SslRenewalScheduler>();
    }
    // Expiry notices are database-only and on by default; ESC_PANEL_SSL_EXPIRY_NOTICES=0 turns the worker off.
    if (config["ESC_PANEL_SSL_EXPIRY_NOTICES"] != "0")
    {
        builder.Services.AddSingleton(new MariaDbSslNotices(db));
        builder.Services.AddHostedService<SslExpiryNoticeService>();
    }
    // Plan end-date reminders: same shape, database-only, in-panel only. ESC_PANEL_PLAN_EXPIRY_NOTICES=0 turns the worker off.
    if (config["ESC_PANEL_PLAN_EXPIRY_NOTICES"] != "0")
    {
        builder.Services.AddSingleton(new MariaDbPlanExpiryNotices(db));
        builder.Services.AddHostedService<PlanExpiryNoticeService>();
    }
    recovery = new MariaDbJobRecoveryStore(db);
}
var agentMtls = config["ESC_PANEL_EXPERIMENTAL_AGENT_MTLS"] == "1" || productionAgentMtls;
// Optional isolated multi-VM QA transport. Telemetry is the default; operations
// require a separate disposable-VM flag, explicit private peers and lab mTLS.
var remoteAgentLab = config["ESC_PANEL_REMOTE_AGENT_LAB"] == "ISOLATED_QA_ONLY";
var remoteAgentExecution = config["ESC_PANEL_REMOTE_AGENT_EXECUTION"] == "DISPOSABLE_VM_ONLY";
if(remoteAgentExecution&&!remoteAgentLab)throw new InvalidOperationException("Remote execution requires the isolated two-VM QA transport.");
IPAddress agentBind = IPAddress.Loopback;
var allowedAgentIps = new HashSet<IPAddress>();
if (remoteAgentLab)
{
    if (!agentMtls || !IPAddress.TryParse(config["ESC_PANEL_AGENT_BIND_IP"], out var bindIp) || !PrivateIpv4(bindIp))
        throw new InvalidOperationException("Remote QA requires an explicit private bind address and lab mTLS.");
    var singlePeer=config["ESC_PANEL_AGENT_ALLOWED_IP"];
    var peerList=config["ESC_PANEL_AGENT_ALLOWED_IPS"];
    if(!string.IsNullOrWhiteSpace(singlePeer)&&!string.IsNullOrWhiteSpace(peerList))throw new InvalidOperationException("Conflicting remote peer configuration.");
    var peers=(peerList??singlePeer??"").Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);
    if(peers.Length is <1 or >32)throw new InvalidOperationException("Remote QA requires 1 to 32 explicit private peers.");
    foreach(var peer in peers)
        if(!IPAddress.TryParse(peer,out var ip)||!PrivateIpv4(ip)||bindIp.Equals(ip)||!allowedAgentIps.Add(ip))
            throw new InvalidOperationException("Invalid or duplicate remote QA peer.");
    agentBind = bindIp;
}
MariaDbAgentStore? agents = null;
MariaDbJobLeases? leases = null;
MariaDbWebsiteOperationLeases? websiteOperationLeases = null;
MariaDbScheduledTaskReports? taskReports = null;
MariaDbFileOperationLeases? fileOperationLeases = null;
MariaDbDatabaseOperationLeases? databaseOperationLeases = null;
if (agentMtls)
{
    if (!accountAuthentication) throw new InvalidOperationException("Agent authentication configuration is required.");
    var db = PanelSecretSource.Read(config, "ESC_PANEL_DATABASE")!;
    var database = new MySqlConnectionStringBuilder(db);
    var labPort = config["ESC_PANEL_LAB_TEST_PORT"] == "23317" ? 23317u : 23316u;
    if (productionAgentMtls)
    {
        if (database.Server != "127.0.0.1" || database.Database != config["ESC_PANEL_SIGNIN_DATABASE"] || database.Database == "esc_panel_test")
            throw new InvalidOperationException("Production Agent requires the dedicated local panel database.");
    }
    else if (database.Server != "127.0.0.1" || database.Port != labPort || database.Database != "esc_panel_test")
        throw new InvalidOperationException("Agent mTLS is limited to the disposable local test database.");
    var rootPath = config["ESC_PANEL_AGENT_CA"] ?? throw new InvalidOperationException("Missing agent CA.");
    var rootCert = X509CertificateLoader.LoadCertificateFromFile(rootPath);
    X509Certificate2 serverCert;
    if (productionAgentMtls)
    {
        var configuredPin = config["ESC_PANEL_TLS_CERT_SHA256"];
        if (string.IsNullOrWhiteSpace(configuredPin) || configuredPin.Length != 64 || !configuredPin.All(char.IsAsciiHexDigit))
            throw new InvalidOperationException("Production Agent requires a machine-store TLS certificate fingerprint.");
        var expectedPin = Convert.FromHexString(configuredPin);
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var matches = store.Certificates.Cast<X509Certificate2>()
            .Where(candidate => candidate.HasPrivateKey &&
                CryptographicOperations.FixedTimeEquals(expectedPin, SHA256.HashData(candidate.RawData)) &&
                DateTime.UtcNow >= candidate.NotBefore.ToUniversalTime() && DateTime.UtcNow <= candidate.NotAfter.ToUniversalTime())
            .ToArray();
        try
        {
            if (matches.Length != 1)
                throw new InvalidOperationException("Production Agent TLS certificate is unavailable.");
            serverCert = new X509Certificate2(matches[0]);
        }
        finally { foreach (var candidate in matches) candidate.Dispose(); }
    }
    else
    {
        var serverPath = config["ESC_PANEL_TLS_PFX"] ?? throw new InvalidOperationException("Missing local TLS certificate.");
        var serverPassword = PanelSecretSource.Read(config, "ESC_PANEL_TLS_PFX_PASSWORD") ?? throw new InvalidOperationException("Missing local TLS certificate password.");
        serverCert = X509CertificateLoader.LoadPkcs12FromFile(serverPath, serverPassword, X509KeyStorageFlags.UserKeySet);
    }
    builder.Services.AddSingleton(new LabCertificates(rootCert, serverCert));
    agents = new MariaDbAgentStore(db);
    leases = new MariaDbJobLeases(db);
    websiteOperationLeases = new MariaDbWebsiteOperationLeases(db);
    taskReports = new MariaDbScheduledTaskReports(db);
    fileOperationLeases = new MariaDbFileOperationLeases(db);
    databaseOperationLeases = new MariaDbDatabaseOperationLeases(db);
    builder.WebHost.ConfigureKestrel(options => {
        options.Listen(IPAddress.Loopback, 18575);
        options.Listen(agentBind, 18576, listen => listen.UseHttps(https => {
            https.ServerCertificate = serverCert;
            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation = (certificate, _, _) => certificate is not null && AgentCertificateValidator.Validate(certificate, rootCert, Convert.ToHexString(SHA256.HashData(certificate.RawData)), DateTimeOffset.UtcNow, remoteAgentLab || productionAgentMtls);
        }));
    });
}
var app = builder.Build();
if (mfaDisabled && accountAuthentication)
    app.Logger.LogCritical("SECURITY WARNING: {Setting}=1. Two-factor authentication is switched OFF; every account, administrators included, signs in with the password alone and log in as customer is disabled. Remove the setting to restore MFA (stored authenticator secrets are untouched).", MfaPolicy.Setting);
// The public IIS deployment serves the compiled Panel SPA from wwwroot.  API
// routes remain explicit below; this only handles static assets and client-side
// navigation after a successful production sign-in deployment.
app.UseDefaultFiles();
app.UseStaticFiles();
if (totpProtector is not null) app.Lifetime.ApplicationStopped.Register(totpProtector.Dispose);
if (transferProtector is not null) app.Lifetime.ApplicationStopped.Register(transferProtector.Dispose);
if (sslUploadProtector is not null) app.Lifetime.ApplicationStopped.Register(sslUploadProtector.Dispose);
if (databaseProtector is not null) app.Lifetime.ApplicationStopped.Register(databaseProtector.Dispose);
if (memberWebhookKey is { } memberKeyToClear) app.Lifetime.ApplicationStopped.Register(() => CryptographicOperations.ZeroMemory(memberKeyToClear));
if (agentMtls) _ = app.Services.GetRequiredService<LabCertificates>();
var expected = PanelSecretSource.Read(config, "ESC_PANEL_DEV_KEY");
var publicHealthHost = config["ESC_PANEL_PUBLIC_HEALTH_HOST"];
// Optional administrator IP allowlist. Off unless ESC_PANEL_ADMIN_IP_ALLOWLIST is set. Env-only on purpose: a wrong value is fixed by
// editing the environment and restarting, never locked in through the web UI. An invalid value stops startup rather than guessing.
if (!AdminIpAllowlist.TryParse(config["ESC_PANEL_ADMIN_IP_ALLOWLIST"], out var adminIpAllowlist))
    throw new InvalidOperationException("ESC_PANEL_ADMIN_IP_ALLOWLIST contains an invalid address or range.");
// Behind a local reverse proxy the socket peer is loopback; only then, and only when asked for, the last X-Forwarded-For hop is used.
var adminIpTrustForwarded = config["ESC_PANEL_ADMIN_IP_TRUST_FORWARDED"] == "1";
if (adminIpAllowlist is not null)
{
    app.Use(async (context, next) =>
    {
        if (!AdminIpAllowlist.IsAdminPath(context.Request.Path.Value) || (productionAgentMtls && context.Connection.LocalPort == 18576)) { await next(); return; }
        var client = context.Connection.RemoteIpAddress;
        if (adminIpTrustForwarded && client is not null && IPAddress.IsLoopback(client) &&
            context.Request.Headers["X-Forwarded-For"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault() is { } hop &&
            IPAddress.TryParse(hop, out var forwarded)) client = forwarded;
        if (adminIpAllowlist.Allows(client)) { await next(); return; }
        try { await LogDecision("anonymous", "admin.ip-allowlist", "denied", context.RequestAborted); } catch { /* denial must not depend on the audit store */ }
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
    });
}
// ACME environment the panel asks Agents to use. Default staging; production also needs ESC_AGENT_ACME_PRODUCTION=1 on the Agent.
var acmeIssuanceOn = AcmeDirectory.IssuanceEnabled(config["ESC_PANEL_LAB_ACME_STAGING"], productionAgentExecution, config["ESC_PANEL_ACME_ISSUANCE"]);
string acmeDirectory;
try { acmeDirectory = AcmeDirectory.Parse(config["ESC_PANEL_ACME_DIRECTORY"]); }
catch (ArgumentException) { throw new InvalidOperationException("ESC_PANEL_ACME_DIRECTORY must be 'staging' or 'production'."); }
app.Use(async (context, next) =>
{
    var remote = context.Connection.RemoteIpAddress;
    if (remote?.IsIPv4MappedToIPv6 == true) remote = remote.MapToIPv4();
    var panelAdminAuthorized = false;
    if (productionAgentMtls && context.Connection.LocalPort == 18576)
    {
        if (remote is null || !IPAddress.IsLoopback(remote) || !context.Request.IsHttps ||
            !AgentRemoteAccess.Allowed(context.Request.Method, context.Request.Path.Value ?? "", true))
        { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
    }
    else if (productionSignIn)
    {
        if (remote is not null && PublicHealthEndpoint.Allows(signInHost, context.Request.IsHttps,
            context.Request.Host.Host, context.Request.Host.Port, context.Request.Method, context.Request.Path.Value))
        {
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(new { status = "ok", signInOnly = !productionAdmin, mfaDisabled, deviceTrustDays = (int)sessionPolicy.DeviceTrust.TotalDays }, context.RequestAborted);
            return;
        }
        // Include early denials and responses from endpoints without a cache policy.
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.OnStarting(() =>
            {
                context.Response.Headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
        }
        var allowedSignIn = PublicPanelSignIn.Allows(signInHost!, context.Request.IsHttps,
            context.Request.Host.Host, context.Request.Host.Port, context.Request.Method, context.Request.Path.Value);
        var adminRoute = context.Request.Path.StartsWithSegments("/api/v1/admin");
        var tenantRoute = context.Request.Path.StartsWithSegments("/api/v1/tenants");
        var adminUtilityRoute = context.Request.Path.StartsWithSegments("/api/v1/metrics") ||
            context.Request.Path.Value == "/api/v1/validate/site";
        var adminHost = context.Request.IsHttps &&
            string.Equals(context.Request.Host.Host, signInHost, StringComparison.OrdinalIgnoreCase) &&
            context.Request.Host.Port is null or 443;
        if (remote is null || (!allowedSignIn && !(productionAdmin && adminHost && (adminRoute || tenantRoute || adminUtilityRoute))))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (adminRoute || tenantRoute || adminUtilityRoute)
        {
            var session = await ActiveSession(context, context.RequestAborted);
            if (session is null)
            { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
            if (adminRoute || adminUtilityRoute)
            {
                var principal = await principals!.LoadAsync(session.AccountId, context.RequestAborted);
                if (principal?.Role != PanelRole.Admin)
                { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
                panelAdminAuthorized = true;
            }
        }
    }
    else if (remoteAgentLab && context.Connection.LocalPort == 18576)
    {
        if (remote is null || !allowedAgentIps.Contains(remote) || !context.Request.IsHttps ||
            !AgentRemoteAccess.Allowed(context.Request.Method,context.Request.Path.Value??"",remoteAgentExecution))
        { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
    }
    else if (remote is null || !IPAddress.IsLoopback(remote))
    {
        if (remote is not null && PublicHealthEndpoint.Allows(publicHealthHost, context.Request.IsHttps,
            context.Request.Host.Host, context.Request.Host.Port, context.Request.Method, context.Request.Path.Value))
        {
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsJsonAsync(new { status = "ok" }, context.RequestAborted);
        }
        else context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    if (!panelAdminAuthorized && (context.Request.Path.StartsWithSegments("/api/v1/validate") || context.Request.Path.StartsWithSegments("/api/v1/metrics")))
    {
        var supplied = context.Request.Headers["X-ESC-Dev-Key"].ToString();
        if (string.IsNullOrEmpty(expected) || expected.Length < 32 || !KeyMatches(expected, supplied))
        { app.Logger.LogWarning("Validation denied. TraceId={TraceId}", context.TraceIdentifier); context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
    }
    await next();
});
// "Log in as" sessions: refuse credential/key routes and audit every state-changing request with both identities.
app.Use(async (context, next) =>
{
    var authorization = context.Request.Headers.Authorization.ToString();
    var actor = impersonation is not null && context.Request.Path.StartsWithSegments("/api") && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? tokens?.ValidateSession(authorization[7..]) : null;
    if (actor?.ImpersonatorId is not { } admin) { await next(); return; }
    var method = context.Request.Method;
    var path = context.Request.Path.Value ?? "";
    var target = actor.AccountId.ToString("D");
    if (LoginAsPolicy.IsBlocked(method, path))
    {
        await LoginAsAudit(admin, target, method, path, "denied", context.RequestAborted);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { code = LoginAsPolicy.BlockedCode });
        return;
    }
    await next();
    if (LoginAsPolicy.IsAudited(method) && !path.Equals(LoginAsPolicy.StopPath, StringComparison.OrdinalIgnoreCase))
    {
        var status = context.Response.StatusCode;
        await LoginAsAudit(admin, target, method, path, status < 400 ? "success" : status is 401 or 403 ? "denied" : "failure", CancellationToken.None);
    }
});
// Sub-user gate: a sub-user's access level (readonly / manager) is enforced on every API call. Owners and admins are not affected.
var subUserLevels = new System.Collections.Concurrent.ConcurrentDictionary<Guid, (string? Level, DateTime At)>();
app.Use(async (context, next) =>
{
    var authorization = context.Request.Headers.Authorization.ToString();
    var actor = subUsers is not null && context.Request.Path.StartsWithSegments("/api") && authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? tokens?.ValidateSession(authorization[7..]) : null;
    if (actor is null) { await next(); return; }
    if (!subUserLevels.TryGetValue(actor.AccountId, out var cached) || DateTime.UtcNow - cached.At > TimeSpan.FromSeconds(10))
    {
        cached = (await subUsers!.LevelAsync(actor.AccountId, context.RequestAborted), DateTime.UtcNow);
        if (subUserLevels.Count > 5000) subUserLevels.Clear();
        subUserLevels[actor.AccountId] = cached;
    }
    if (SubUserPolicy.Blocks(cached.Level, context.Request.Method, context.Request.Path.Value ?? ""))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { code = "sub_user_restricted" });
        return;
    }
    await next();
});
app.UseRateLimiter();
app.Use(async (context,next) =>
{
    try { await next(); }
    catch (SubscriptionUnavailableException)
    {
        if (context.Response.HasStarted) throw;
        context.Response.StatusCode=StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { code="subscription_unavailable" });
    }
    catch (ResellerPlanQuotaExceededException)
    {
        if (context.Response.HasStarted) throw;
        context.Response.StatusCode=StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { code="reseller_plan_quota_exceeded" });
    }
    catch (SubscriptionQuotaExceededException)
    {
        if (context.Response.HasStarted) throw;
        context.Response.StatusCode=StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { code="subscription_quota_exceeded" });
    }
    catch (SubscriptionStorageMigrationRequiredException)
    {
        if (context.Response.HasStarted) throw;
        context.Response.StatusCode=StatusCodes.Status409Conflict;
        await context.Response.WriteAsJsonAsync(new { code="subscription_storage_migration_required" });
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();
var labFirewallEnabled = agentMtls && config["ESC_PANEL_LAB_FIREWALL"] == "DISPOSABLE_VM_ONLY";
app.MapGet("/api/v1/health", () => Results.Ok(new { status = "ok", version = "1.1.0", provisioning = false, websiteFirewall = labFirewallEnabled, signInOnly = productionSignIn && !productionAdmin, mfaRequired = productionSignIn && !mfaDisabled, mfaDisabled }));
app.MapGet("/api/v1/metrics/services", () => Results.Ok(WindowsServiceStatus.Collect()));
app.MapGet("/api/v1/metrics/host", async (CancellationToken token) => Results.Ok(await HostMetrics.CollectAsync(token)));
app.MapPost("/api/v1/validate/site", (SiteRequest request, HttpContext context, ILogger<Program> log) =>
{
    var errors = SiteValidator.Validate(request);
    log.LogInformation("Site validation completed. TraceId={TraceId} Valid={Valid}", context.TraceIdentifier, errors.Count == 0);
    return errors.Count == 0 ? Results.Ok(new { valid = true }) : Results.ValidationProblem(errors);
});
if (accountAuthentication)
{
    app.MapPost("/api/v1/auth/reset-password", async (PasswordResetRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var id = await totp!.ResetPasswordAsync(request.Username, request.RecoveryCode, request.TotpCode, request.NewPassword, token);
        if (id is null)
        {
            await LogDecision("anonymous", "auth.password.reset", "denied", token);
            return Results.Unauthorized();
        }
        if (productionSignIn) context.Response.Cookies.Delete(MariaDbTrustedDeviceStore.Cookie, DeviceCookieOptions(null));
        return Results.NoContent();
    }).RequireRateLimiting("password-reset");
    // ---- Forgot password by e-mail -------------------------------------------------------------------------------
    // The answer is always identical. Lookup, token creation and mail delivery run after the response, so neither
    // content nor timing says whether the account exists, has an e-mail address or is enabled.
    app.MapPost("/api/v1/auth/forgot-password", (ForgotPasswordRequest request, HttpContext context) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var identifier = request.Identifier;
        _ = Task.Run(() => SendResetLinksAsync(identifier, false, null));
        return Results.Accepted(value: new { status = "accepted" });
    }).RequireRateLimiting("forgot-password");
    app.MapPost("/api/v1/auth/reset-password/check", async (ResetTokenRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var info = await passwordResets!.InspectAsync(request.Token, token);
        return Results.Ok(new { valid = info.Valid, needsMfa = info.Valid && info.NeedsMfa && !mfaDisabled });
    }).RequireRateLimiting("password-reset");
    app.MapPost("/api/v1/auth/reset-password/confirm", async (ResetConfirmRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var id = await totp!.ResetPasswordWithTokenAsync(request.Token, request.TotpCode, request.NewPassword, mfaDisabled, token);
        if (id is null)
        {
            await LogDecision("anonymous", "auth.password.reset_email", "denied", token);
            return Results.Unauthorized();
        }
        if (productionSignIn) context.Response.Cookies.Delete(MariaDbTrustedDeviceStore.Cookie, DeviceCookieOptions(null));
        return Results.NoContent();
    }).RequireRateLimiting("password-reset");
    app.MapPost("/api/v1/auth/login", async (LoginRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!await loginLimiter!.TryReserveAsync(request.Username, token))
        {
            await LogDecision("anonymous", "auth.attempt.limit", "denied", token);
            return Results.Unauthorized();
        }
        var account = await accounts!.VerifyAsync(request.Username, request.Password, token);
        if (account is null)
        {
            await LogDecision("anonymous", "auth.login", "denied", token);
            return Results.Unauthorized();
        }
        var issued = tokens!.IssueSession(account.Id, sessionPolicy.MaxLifetime, sessionPolicy.Idle);
        var trustedHost = productionSignIn && context.Request.IsHttps;
        long? counter = null;
        if (!await totp!.CreateLoginSessionAsync(account.Id, issued, request.TotpCode, token, request.RecoveryCode, requireMfa: productionSignIn && !mfaDisabled, skipMfa: mfaDisabled,
            login: account, verified: (step, _) => counter = step))
        {
            await LogDecision(account.Id.ToString("D"), "auth.login", "denied", token);
            return Results.Unauthorized();
        }
        await LogDecision(account.Id.ToString("D"), "auth.login", "success", token);
        if (mfaDisabled && (await principals!.LoadAsync(account.Id, token))?.Role == PanelRole.Admin)
        {
            // Loud trail for the temporary switch: one security event and one warning per password-only administrator sign-in.
            await LogDecision(account.Id.ToString("D"), "auth.login.mfa_bypassed", "success", token);
            app.Logger.LogWarning("SECURITY: administrator {AccountId} signed in with the password only because {Setting}=1.", account.Id, MfaPolicy.Setting);
        }
        // Only a full password + authenticator-code login (not a recovery code) can start the MFA window of a trusted device.
        DateTimeOffset? deviceUntil = null;
        if (trustedHost && request.RememberBrowser && counter.HasValue && SameOrigin(context))
        {
            var principal = await principals!.LoadAsync(account.Id, token);
            var window = sessionPolicy.DeviceWindow(principal?.Role == PanelRole.Admin);
            var grant = window > TimeSpan.Zero
                ? await devices!.CreateAsync(account.Id, issued.SessionId, window, DeviceLabel.From(context.Request.Headers.UserAgent.ToString()), context.Request.Cookies[MariaDbTrustedDeviceStore.Cookie], token)
                : null;
            if (grant is not null)
            {
                await LogDecision(account.Id.ToString("D"), "auth.device.remember", "success", token);
                context.Response.Cookies.Append(MariaDbTrustedDeviceStore.Cookie, grant.Cookie, DeviceCookieOptions(window));
                deviceUntil = grant.ExpiresUtc;
            }
        }
        return Results.Ok(SessionResponse(issued, account.Id, deviceUntil, account.MustChangePassword));
    }).RequireRateLimiting("local-login");
    // Silent sign-in from a remembered device: no password, no authenticator code, but only inside the
    // device's MFA window. The cookie is HttpOnly + SameSite=Strict and the request must come from the panel origin.
    app.MapPost("/api/v1/auth/device/resume", async (HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var cookie = context.Request.Cookies[MariaDbTrustedDeviceStore.Cookie];
        if (!productionSignIn || !context.Request.IsHttps || cookie is null || !SameOrigin(context) || sessionPolicy.DeviceTrust <= TimeSpan.Zero)
            return Results.Unauthorized();
        var resumed = await devices!.ResumeAsync(cookie, tokens!, sessionPolicy, requireMfa: true, token);
        if (resumed is null)
        {
            // An expired or revoked device is dropped so the browser stops sending it.
            context.Response.Cookies.Delete(MariaDbTrustedDeviceStore.Cookie, DeviceCookieOptions(null));
            return Results.Unauthorized();
        }
        await LogDecision(resumed.AccountId.ToString("D"), "auth.device.resume", "success", token);
        return Results.Ok(SessionResponse(resumed.Session, resumed.AccountId, new DateTimeOffset(resumed.DeviceExpiresUtc, TimeSpan.Zero)));
    }).RequireRateLimiting("device-resume");
    // Sliding extension: while the user is active the web app calls this; a session never outlives the hard cap.
    app.MapPost("/api/v1/auth/session/extend", async (HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSessionCore(context, token, true);
        if (session is null) return Results.Unauthorized();
        var extended = await sessions!.ExtendAsync(session.AccountId, session.SessionId, sessionPolicy, token);
        if (extended is null) return Results.Unauthorized();
        return Results.Ok(new { expiresIn = (int)Math.Max(0, (extended.ExpiresUtc - DateTime.UtcNow).TotalSeconds), expiresUtc = extended.ExpiresUtc, maxExpiresUtc = extended.MaxUtc, canExtend = extended.ExpiresUtc < extended.MaxUtc });
    });
    // Log in as customer/reseller. Admin only; needs a fresh authenticator code (step-up) on every start. The new
    // session belongs to the target (so the target's tenant isolation applies), lasts a fixed time, is never extended
    // and is not a trusted device. Nested use is impossible: an impersonation session cannot reach this route.
    app.MapPost(LoginAsPolicy.StartPath, async (LoginAsRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var adminId = session.AccountId.ToString("D");
        var targetText = request.TargetAccountId?.ToString("D") ?? "unknown";
        if (!loginAsPolicy.Enabled || session.ImpersonatorId is not null || request.TargetAccountId is not { } targetId)
        {
            await LogDecision(adminId, "loginas.start", "denied", token, targetText);
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var admin = await principals!.LoadAsync(session.AccountId, token);
        var targetPrincipal = await principals.LoadAsync(targetId, token);
        if (admin is null || targetPrincipal is null || !LoginAsPolicy.CanImpersonate(admin.Role, targetPrincipal.Role, session.AccountId, targetId))
        {
            await LogDecision(adminId, "loginas.start", "denied", token, targetText);
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        // Step-up: the administrator must have MFA and prove it again now. Code guesses share the sign-in attempt budget.
        var adminName = await impersonation!.UsernameAsync(session.AccountId, token);
        if (adminName is null || !await loginLimiter!.TryReserveAsync(adminName, token))
        {
            await LogDecision(adminId, "loginas.start", "denied", token, targetText);
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        // With MFA hidden (ESC_PANEL_MFA_DISABLED=1) the step-up is the administrator's own password instead of a fresh code.
        var confirmed = mfaDisabled
            ? await accounts!.VerifyPasswordAsync(session.AccountId, request.AdminPassword, token)
            : await totp!.ConsumeStepUpAsync(session.AccountId, request.TotpCode, token);
        if (!confirmed)
        {
            await LogDecision(adminId, "loginas.start", "denied", token, targetText);
            return Results.Json(new { code = mfaDisabled ? "password_required" : "mfa_required" }, statusCode: StatusCodes.Status403Forbidden);
        }
        var issued = tokens!.IssueSession(targetId, loginAsPolicy.Lifetime, impersonatorId: session.AccountId);
        var grant = await impersonation.StartAsync(session.AccountId, session.SessionId, targetId, issued, token);
        if (grant is null)
        {
            await LogDecision(adminId, "loginas.start", "denied", token, targetText);
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        await LogDecision(adminId, "loginas.start", "success", token, targetText);
        return Results.Ok(new { session = SessionResponse(issued, targetId, null), target = new { id = grant.TargetId, username = grant.TargetUsername, role = grant.TargetRole.ToString() }, administrator = new { id = session.AccountId, username = grant.AdminUsername } });
    }).RequireRateLimiting("login-as");
    // "Thoát": ends only the impersonation session; the administrator's own session and device cookie are untouched.
    app.MapPost(LoginAsPolicy.StopPath, async (HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token);
        if (session?.ImpersonatorId is not { } adminId) return Results.Unauthorized();
        await impersonation!.StopAsync(session.AccountId, session.SessionId, token);
        await LogDecision(adminId.ToString("D"), "loginas.stop", "success", token, session.AccountId.ToString("D"));
        return Results.NoContent();
    });
    app.MapGet("/api/v1/auth/devices", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        MariaDbTrustedDeviceStore.TryParse(context.Request.Cookies[MariaDbTrustedDeviceStore.Cookie], out var currentDevice, out _);
        var list = await devices!.ListAsync(session.AccountId, token);
        return Results.Ok(list.Select(d => new { d.DeviceId, d.Label, d.CreatedUtc, d.LastUsedUtc, d.ExpiresUtc, current = d.DeviceId == currentDevice }));
    });
    app.MapDelete("/api/v1/auth/devices/{deviceId:guid}", async (Guid deviceId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!await devices!.RevokeAsync(session.AccountId, deviceId, token)) return Results.NotFound();
        if (MariaDbTrustedDeviceStore.TryParse(context.Request.Cookies[MariaDbTrustedDeviceStore.Cookie], out var currentDevice, out _) && currentDevice == deviceId)
            context.Response.Cookies.Delete(MariaDbTrustedDeviceStore.Cookie, DeviceCookieOptions(null));
        await LogDecision(session.AccountId.ToString("D"), "auth.device.revoke", "success", token);
        return Results.NoContent();
    });
    // Enrollment is explicitly opt-in and restricted to the existing local lab boundary.
    if (totpProtector is not null)
    {
        app.MapPost("/api/v1/auth/mfa/begin", async (MfaEnrollmentRequest request, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var session = await ActiveSession(context, token);
            if (session is null) return Results.Unauthorized();
            if (mfaDisabled) return Results.Json(new { code = "mfa_disabled" }, statusCode: StatusCodes.Status409Conflict);
            if (!await loginLimiter!.TryReserveAsync(request.Username, token))
        {
            await LogDecision("anonymous", "auth.attempt.limit", "denied", token);
            return Results.Unauthorized();
        }
        var account = await accounts!.VerifyAsync(request.Username, request.Password, token);
            if (account is null || account.Id != session.AccountId) return Results.Unauthorized();
            var secret = await totp!.BeginAsync(account.Id, session.SessionId, token);
            if (secret is null) return Results.Conflict();
            await LogDecision(account.Id.ToString("D"), "auth.mfa.begin", "success", token);
            return Results.Ok(new { secret, issuer = "ESC Hosting Panel", account = account.Username, algorithm = "SHA1", digits = 6, period = 30 });
        }).RequireRateLimiting("local-login");
        app.MapPost("/api/v1/auth/mfa/confirm", async (MfaEnrollmentRequest request, HttpContext context, CancellationToken token) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var session = await ActiveSession(context, token);
            if (session is null) return Results.Unauthorized();
            if (mfaDisabled) return Results.Json(new { code = "mfa_disabled" }, statusCode: StatusCodes.Status409Conflict);
            if (!await loginLimiter!.TryReserveAsync(request.Username, token))
        {
            await LogDecision("anonymous", "auth.attempt.limit", "denied", token);
            return Results.Unauthorized();
        }
        var account = await accounts!.VerifyAsync(request.Username, request.Password, token);
            if (account is null || account.Id != session.AccountId) return Results.Unauthorized();
            var recoveryCodes = await totp!.ConfirmAsync(account.Id, session.SessionId, request.TotpCode, token);
            if (recoveryCodes is null)
            {
                await LogDecision(account.Id.ToString("D"), "auth.mfa.confirm", "denied", token);
                return Results.BadRequest();
            }
            await LogDecision(account.Id.ToString("D"), "auth.mfa.confirm", "success", token);
            return Results.Ok(new { recoveryCodes });
        }).RequireRateLimiting("local-login");
    }
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/github-deployment", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{var result=await githubDeployments!.GetAsync(session.AccountId,session.SessionId,tenantId,siteId,token);return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/github-deployment", async (string tenantId, Guid siteId, GithubDeploymentRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();context.Response.Headers.CacheControl="no-store";
        try
        {
            var result=await githubDeployments!.ConfigureAsync(session.AccountId,session.SessionId,tenantId,siteId,request.Owner,request.Repository,request.Branch,request.Enabled,request.RotateTrigger,token);
            return result.Result==AccountStateResult.Success?Results.Ok(new{config=result.Configured!.Config,triggerToken=result.Configured.TriggerToken}):Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        catch(ArgumentException){return Results.BadRequest();}
        catch(MySqlException ex) when(ex.Number==1062){return Results.Conflict(new{code="github_trigger_conflict"});}
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/github-deployment/jobs", async (string tenantId, Guid siteId, GithubDeployRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        var key=context.Request.Headers["Idempotency-Key"].ToString();
        try
        {
            var result=await githubDeployments!.QueueManualAsync(session.AccountId,session.SessionId,tenantId,siteId,request.CommitSha,key,token);
            return Results.Json(new{jobId=result.JobId,state=result.State,existing=result.Existing},statusCode:result.Existing?StatusCodes.Status200OK:StatusCodes.Status202Accepted);
        }
        catch(UnauthorizedAccessException){return Results.StatusCode(StatusCodes.Status403Forbidden);}
        catch(GithubDeployConflictException){return Results.Conflict(new{code="github_deploy_conflict"});}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/github-deployment/jobs/{jobId:guid}/retry", async (string tenantId, Guid siteId, Guid jobId, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{return ServerStateResponse(await githubDeployments!.RetryAsync(session.AccountId,session.SessionId,tenantId,siteId,jobId,token));}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/tenants/{tenantId}/subscriptions", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{var result=await servicePlans!.ListSubscriptionsAsync(session.AccountId,session.SessionId,tenantId,token);return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/tenants/{tenantId}/subscriptions/{subscriptionId:guid}/usage", async (string tenantId, Guid subscriptionId, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{var result=await servicePlans!.GetUsageAsync(session.AccountId,session.SessionId,tenantId,subscriptionId,token);return result is null?Results.NotFound():Results.Ok(result);}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backup-schedule", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var result = await backupAutomation!.GetScheduleAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
        return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backup-schedule", async (string tenantId, Guid siteId, BackupScheduleRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (request.KeepCount is not null && !backupManage) return Results.NotFound();
        try
        {
            return ServerStateResponse(await backupAutomation!.SetScheduleAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Scope, request.Cadence, request.DayOfWeek, request.TimeUtc, request.RetentionDays, request.Enabled, token, request.KeepCount));
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await backups!.ListAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups/{backupId:guid}/items", async (string tenantId, Guid siteId, Guid backupId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await backups!.ListItemsAsync(session.AccountId, session.SessionId, tenantId, siteId, backupId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups", async (string tenantId, Guid siteId, BackupCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await backups!.RequestCreateAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Scope, request.RetentionDays, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { backupId = result.BackupId, operationId = result.OperationId }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups/{backupId:guid}/exports", async (string tenantId, Guid siteId, Guid backupId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var result = await backupAutomation!.RequestExportAsync(session.AccountId, session.SessionId, tenantId, siteId, backupId, token);
        return result.Result switch
        {
            AccountStateResult.Success => (IResult)Results.Json(new { exportId = result.ExportId, operationId = result.OperationId }, statusCode: StatusCodes.Status202Accepted),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            AccountStateResult.NotFound => Results.NotFound(),
            _ => Results.Conflict()
        };
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups/{backupId:guid}/exports", async (string tenantId, Guid siteId, Guid backupId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var result = await backupAutomation!.ListExportsAsync(session.AccountId, session.SessionId, tenantId, siteId, backupId, token);
        return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups/{backupId:guid}/exports/{exportId:guid}/download-ticket", async (string tenantId, Guid siteId, Guid backupId, Guid exportId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var issued = await backupAutomation!.IssueExportDownloadTicketAsync(session.AccountId, session.SessionId, tenantId, siteId, backupId, exportId, token);
        return issued.Result switch
        {
            AccountStateResult.Success => (IResult)Results.Ok(new { ticket = issued.Ticket }),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => Results.NotFound()
        };
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups/{backupId:guid}/exports/{exportId:guid}/download", async (string tenantId, Guid siteId, Guid backupId, Guid exportId, string? ticket, CancellationToken token) =>
    {
        var root = config["ESC_PANEL_LAB_EXPORT_ROOT"];
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) || !Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            return Results.NotFound();
        var file = Path.Combine(Path.GetFullPath(root), exportId.ToString("N") + ".escbackup.zip");
        if (!File.Exists(file) || (File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) return Results.NotFound();
        var authorization = await backupAutomation!.ConsumeExportDownloadTicketAsync(siteId, backupId, exportId, ticket, token);
        if (authorization.Result != AccountStateResult.Success) return Results.NotFound();
        var info = new FileInfo(file);
        if (authorization.Size is null || checked((ulong)info.Length) != authorization.Size.Value) return Results.Conflict();
        return Results.File(file, "application/zip", "esc-backup-" + backupId.ToString("N") + ".escbackup.zip", enableRangeProcessing: false);
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups/{backupId:guid}/restore", async (string tenantId, Guid siteId, Guid backupId, BackupRestoreRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!request.Confirm) return Results.BadRequest(new { code = "restore_confirmation_required" });
        // Partial restore (only files or only databases) is part of the backup-management switch; "all" is the old behaviour.
        var components = request.Components is null or "" or "all" ? null : request.Components;
        if (components is not null && (components is not ("files" or "databases"))) return Results.BadRequest(new { code = "restore_components_invalid" });
        if (components is not null && !backupManage) return Results.NotFound();
        try
        {
            if (backupManage && request.SafetySnapshot)
            {
                var safe = await backups!.RequestRestoreWithSafetyAsync(session.AccountId, session.SessionId, tenantId, siteId, backupId, token, components);
                return safe.Result switch
                {
                    AccountStateResult.Success => (IResult)Results.Json(new { operationId = safe.OperationId, safetyBackupId = safe.SafetyBackupId }, statusCode: StatusCodes.Status202Accepted),
                    AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    AccountStateResult.NotFound => Results.NotFound(),
                    _ => Results.Conflict()
                };
            }
            var result = await backups!.RequestRestoreAsync(session.AccountId, session.SessionId, tenantId, siteId, backupId, token, components);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { operationId = result.OperationId }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    // Plesk-style single list of every backup of a tenant (optionally one website). Read-only; same tenant check as the other backup calls.
    app.MapGet("/api/v1/tenants/{tenantId}/backups", async (string tenantId, Guid? siteId, int? limit, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var rows = await backups!.ListTenantAsync(session.AccountId, session.SessionId, tenantId, siteId, limit ?? 100, token);
        return rows is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(rows);
    });
    app.MapGet("/api/v1/backup/features", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        return session is null ? Results.Unauthorized() : Results.Ok(new { manage = backupManage });
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/backups/{backupId:guid}/delete", async (string tenantId, Guid siteId, Guid backupId, BackupDeleteRequest request, HttpContext context, CancellationToken token) =>
    {
        if (!backupManage) return Results.NotFound();
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!request.Confirm) return Results.BadRequest(new { code = "delete_confirmation_required" });
        try { return ServerStateResponse(await backups!.RequestDeleteAsync(session.AccountId, session.SessionId, tenantId, siteId, backupId, token)); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/subscriptions/{subscriptionId:guid}/backups", async (string tenantId, Guid subscriptionId, BackupCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        if (!backupManage) return Results.NotFound();
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await backups!.RequestSubscriptionBackupAsync(session.AccountId, session.SessionId, tenantId, subscriptionId, request.Scope, request.RetentionDays, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Json(result, statusCode: StatusCodes.Status202Accepted);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/backups/overview", async (string? tenantId, string? state, int? limit, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await backupAutomation!.GetOverviewAsync(session.AccountId, session.SessionId, string.IsNullOrWhiteSpace(tenantId) ? null : tenantId, string.IsNullOrWhiteSpace(state) ? null : state, limit ?? 50, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/backup-schedule", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var result = await backupAutomation!.GetGlobalScheduleAsync(session.AccountId, session.SessionId, token);
        return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(new { schedule = result, manage = backupManage });
    });
    app.MapPut("/api/v1/admin/backup-schedule", async (BackupScheduleRequest request, HttpContext context, CancellationToken token) =>
    {
        if (!backupManage) return Results.NotFound();
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try { return ServerStateResponse(await backupAutomation!.SetGlobalScheduleAsync(session.AccountId, session.SessionId, request.Scope, request.Cadence, request.DayOfWeek, request.TimeUtc, request.RetentionDays, request.Enabled, token)); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/database-engines", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await websiteDatabases!.ListEnginesAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/databases", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await websiteDatabases!.ListAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/databases", async (string tenantId, Guid siteId, DatabaseCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (databaseProtector is null) return Results.Conflict(new { code = "database_credential_key_missing" });
        try
        {
            var result = await websiteDatabases!.RequestCreateAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Engine, request.QuotaMb, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { databaseId = result.DatabaseId, operationId = result.OperationId }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/databases/{databaseId:guid}/credential/reveal", async (string tenantId, Guid siteId, Guid databaseId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var result = await websiteDatabases!.RevealPasswordOnceAsync(session.AccountId, session.SessionId, tenantId, siteId, databaseId, token);
        return result.Result switch
        {
            AccountStateResult.Success => (IResult)Results.Ok(new { password = result.Password }),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            AccountStateResult.NotFound => Results.NotFound(),
            _ => Results.Conflict()
        };
    });
    // Database users (ESC_PANEL_DATABASE_USERS=1, default off). Passwords are generated by the Agent and revealed once; the panel never accepts one.
    IResult DatabaseUserResult(AccountStateResult result, Guid userId, Guid operationId) => result switch
    {
        AccountStateResult.Success => Results.Json(new { userId, operationId }, statusCode: StatusCodes.Status202Accepted),
        AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
        AccountStateResult.NotFound => Results.NotFound(),
        _ => Results.Conflict(new { code = "database_user_conflict" })
    };
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/database-users", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbDatabaseUserStore.Enabled) return Results.Json(new { enabled = false }, statusCode: StatusCodes.Status501NotImplemented);
        try
        {
            var result = await databaseUsers!.ListAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(new { enabled = true, users = result });
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/database-users", async (string tenantId, Guid siteId, DatabaseUserCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbDatabaseUserStore.Enabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        if (databaseProtector is null) return Results.Conflict(new { code = "database_credential_key_missing" });
        try
        {
            var result = await databaseUsers!.CreateAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Label, request.Engine, request.Grants, token);
            return DatabaseUserResult(result.Result, result.UserId, result.OperationId);
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "database_user_invalid" }); }
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/database-users/{userId:guid}/grants", async (string tenantId, Guid siteId, Guid userId, DatabaseUserGrantsRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbDatabaseUserStore.Enabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            var result = await databaseUsers!.SetGrantsAsync(session.AccountId, session.SessionId, tenantId, siteId, userId, request.Grants, token);
            return DatabaseUserResult(result.Result, userId, result.OperationId);
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "database_user_invalid" }); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/database-users/{userId:guid}/password", async (string tenantId, Guid siteId, Guid userId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbDatabaseUserStore.Enabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        if (databaseProtector is null) return Results.Conflict(new { code = "database_credential_key_missing" });
        var result = await databaseUsers!.ResetPasswordAsync(session.AccountId, session.SessionId, tenantId, siteId, userId, token);
        return DatabaseUserResult(result.Result, userId, result.OperationId);
    });
    app.MapDelete("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/database-users/{userId:guid}", async (string tenantId, Guid siteId, Guid userId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbDatabaseUserStore.Enabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        var result = await databaseUsers!.RemoveAsync(session.AccountId, session.SessionId, tenantId, siteId, userId, token);
        return DatabaseUserResult(result.Result, userId, result.OperationId);
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/database-users/{userId:guid}/credential/reveal", async (string tenantId, Guid siteId, Guid userId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbDatabaseUserStore.Enabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        var result = await databaseUsers!.RevealPasswordOnceAsync(session.AccountId, session.SessionId, tenantId, siteId, userId, token);
        return result.Result switch
        {
            AccountStateResult.Success => (IResult)Results.Ok(new { password = result.Password }),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            AccountStateResult.NotFound => Results.NotFound(),
            _ => Results.Conflict()
        };
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/files", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.ListFileOperationsAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/files", async (string tenantId, Guid siteId, FileOperationRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.QueueFileOperationAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Kind, request.RelativePath, request.DestinationPath, request.ContentBase64, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { operationId = result.OperationId }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/files/uploads", async (string tenantId, Guid siteId, UploadStartRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (uploadStaging is null) return Results.Json(new { code = "upload_staging_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        if (request.SizeBytes > FileOperationLimits.UploadBytes) return Results.Json(new { code = "upload_too_large" }, statusCode: StatusCodes.Status413PayloadTooLarge);
        try
        {
            var created = await siteServices!.CreateUploadAsync(session.AccountId, session.SessionId, tenantId, siteId, request.RelativePath, request.SizeBytes, uploadStaging.MaxStagedBytes, token);
            if (created.Result != AccountStateResult.Success || created.Session is null)
                return created.Result switch
                {
                    AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    AccountStateResult.NotFound => Results.NotFound(),
                    _ => Results.Conflict()
                };
            var upload = created.Session;
            try
            {
                if (!uploadStaging.HasRoomFor(upload.SizeBytes)) throw new IOException("Staging disk is full.");
                uploadStaging.Allocate(upload.UploadId, upload.SizeBytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await siteServices.AbortUploadAsync(new UploadActor(session.AccountId, session.SessionId), tenantId, siteId, upload.UploadId, CancellationToken.None);
                return Results.Json(new { code = "upload_staging_full" }, statusCode: StatusCodes.Status507InsufficientStorage);
            }
            await SweepUploadsAsync();
            return Results.Json(UploadView(upload, includeTicket: true), statusCode: StatusCodes.Status201Created);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/files/uploads/{uploadId:guid}", async (string tenantId, Guid siteId, Guid uploadId, HttpContext context, CancellationToken token) =>
    {
        var actor = await UploadCaller(context, tenantId, siteId, uploadId, token);
        if (actor is null) return Results.Unauthorized();
        try
        {
            var read = await siteServices!.GetUploadAsync(actor, tenantId, siteId, uploadId, token);
            return read.Session is not null ? Results.Ok(UploadView(read.Session)) : read.Result == AccountStateResult.Forbidden
                ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.NotFound();
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/files/uploads/{uploadId:guid}/chunks/{index:int}", async (string tenantId, Guid siteId, Guid uploadId, int index, HttpContext context, CancellationToken token) =>
    {
        // The global body limit is tiny on purpose; only this route accepts one fixed-size chunk.
        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is not null && !sizeFeature.IsReadOnly) sizeFeature.MaxRequestBodySize = FileOperationLimits.UploadChunkBytes;
        var actor = await UploadCaller(context, tenantId, siteId, uploadId, token);
        if (actor is null) return Results.Unauthorized();
        if (uploadStaging is null) return Results.Json(new { code = "upload_staging_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var claimed = context.Request.Headers["X-Chunk-Sha256"].ToString();
        if (claimed.Length != 64 || !claimed.All(Uri.IsHexDigit)) return Results.BadRequest();
        try
        {
            var begin = await siteServices!.BeginUploadChunkAsync(actor, tenantId, siteId, uploadId, index, token);
            if (begin.Session is null)
                return begin.Result switch
                {
                    AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                    AccountStateResult.NotFound => Results.NotFound(),
                    _ => Results.Conflict()
                };
            var expected = FileOperationLimits.UploadChunkLength(begin.Session.SizeBytes, index);
            if (context.Request.ContentLength != expected) return Results.BadRequest();
            string? actual;
            try { actual = await uploadStaging.WriteChunkAsync(uploadId, index, expected, context.Request.Body, token); }
            catch (FileNotFoundException) { return Results.Conflict(); }
            if (actual is null || !string.Equals(actual, claimed, StringComparison.OrdinalIgnoreCase))
                return Results.Json(new { code = "chunk_corrupt" }, statusCode: StatusCodes.Status422UnprocessableEntity);
            return await siteServices.RecordUploadChunkAsync(actor, tenantId, siteId, uploadId, index, actual, token) == AccountStateResult.Success
                ? Results.NoContent() : Results.Conflict();
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/files/uploads/{uploadId:guid}/complete", async (string tenantId, Guid siteId, Guid uploadId, HttpContext context, CancellationToken token) =>
    {
        var actor = await UploadCaller(context, tenantId, siteId, uploadId, token);
        if (actor is null) return Results.Unauthorized();
        if (uploadStaging is null) return Results.Json(new { code = "upload_staging_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        try
        {
            var read = await siteServices!.GetUploadAsync(actor, tenantId, siteId, uploadId, token);
            if (read.Session is null)
                return read.Result == AccountStateResult.Forbidden ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.NotFound();
            if (read.Session.State == "queued" && read.Session.OperationId is Guid queued)
                return Results.Json(new { operationId = queued }, statusCode: StatusCodes.Status202Accepted);
            if (read.Session.State != "uploading" || read.Session.ReceivedChunks.Count != read.Session.ChunkCount)
                return Results.Json(new { code = "upload_incomplete" }, statusCode: StatusCodes.Status409Conflict);
            string sha;
            try { sha = await uploadStaging.HashAsync(uploadId, read.Session.SizeBytes, token); }
            catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException) { return Results.Conflict(); }
            var result = await siteServices.FinishUploadAsync(actor, tenantId, siteId, uploadId, sha, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { operationId = result.OperationId }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapDelete("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/files/uploads/{uploadId:guid}", async (string tenantId, Guid siteId, Guid uploadId, HttpContext context, CancellationToken token) =>
    {
        var actor = await UploadCaller(context, tenantId, siteId, uploadId, token);
        if (actor is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.AbortUploadAsync(actor, tenantId, siteId, uploadId, token);
            if (result == AccountStateResult.Success) { uploadStaging?.Delete(uploadId); await SweepUploadsAsync(); }
            return result switch
            {
                AccountStateResult.Success => Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/files/{operationId:guid}/result", async (string tenantId, Guid siteId, Guid operationId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.ReadFileOperationResultAsync(session.AccountId, session.SessionId, tenantId, siteId, operationId, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Ok(new { contentBase64 = result.ResultBase64 }),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/logs", async (string tenantId, Guid siteId, WebLogRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.QueueWebLogAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Name, request.Range, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { operationId = result.OperationId }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/logs/{operationId:guid}", async (string tenantId, Guid siteId, Guid operationId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.ReadWebLogResultAsync(session.AccountId, session.SessionId, tenantId, siteId, operationId, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Ok(new { state = result.State, errorCode = result.ErrorCode, contentBase64 = result.ResultBase64 }),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/transfer-access", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.ListTransferAccessAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/transfer-access", async (string tenantId, Guid siteId, TransferAccessRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            if (request.Protocol == "ftp" && request.Enabled && transferSecrets is null)
                return Results.Conflict(new { code = "ftp_secret_key_missing" });
            var result = await siteServices!.SetTransferAccessAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Protocol, request.LoginName, request.SshPublicKey, request.ListenPort, request.Enabled, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Ok(new { accessId = result.AccessId }),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = request.Protocol == "ftp" && request.Enabled ? "ftp_credential_channel_pending" : "conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/transfer-access/{accessId:guid}/credential/reveal", async (string tenantId, Guid siteId, Guid accessId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (transferSecrets is null) return Results.Conflict(new { code = "ftp_secret_key_missing" });
        try
        {
            var result = await transferSecrets.RevealOnceAsync(session.AccountId, session.SessionId, tenantId, siteId, accessId, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Ok(new { password = result.Password }),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/ftp-accounts", async (string tenantId, Guid siteId, FtpAccountRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            if (request.Enabled && transferSecrets is null) return Results.Conflict(new { code = "ftp_secret_key_missing" });
            var result = await siteServices!.CreateFtpAccountAsync(session.AccountId, session.SessionId, tenantId, siteId, request.LoginName, request.HomeDir, request.Permission, request.Enabled, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Ok(new { accessId = result.AccessId }),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "ftp_account_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "ftp_account_invalid" }); }
    });
    app.MapPatch("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/ftp-accounts/{accessId:guid}", async (string tenantId, Guid siteId, Guid accessId, FtpAccountUpdateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.UpdateFtpAccountAsync(session.AccountId, session.SessionId, tenantId, siteId, accessId, request.HomeDir, request.Permission, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "ftp_account_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "ftp_account_invalid" }); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/ftp-accounts/bulk", async (string tenantId, Guid siteId, FtpBulkRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            if (request.Action is "enable" or "resetPassword" && transferSecrets is null) return Results.Conflict(new { code = "ftp_secret_key_missing" });
            var result = await siteServices!.ApplyFtpBulkAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Action, request.AccessIds, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Ok(result.Items),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "ftp_account_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "ftp_account_invalid" }); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/http-rules", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.ListHttpRulesAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/http-rules", async (string tenantId, Guid siteId, HttpRuleRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.AddHttpRuleAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Kind, request.SourcePath, request.TargetValue, request.StatusCode, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { ruleId = result.RuleId }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    // Password-protected directories (ESC_PANEL_PROTECTED_DIRS=1, default off): users and PBKDF2 hashes in the panel database, enforced by an IIS module.
    // A password only ever travels in the request body of the user POST; it is hashed immediately and never stored, logged or returned.
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/protected-dirs", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbSiteServicesStore.ProtectedDirsEnabled) return Results.Json(new { enabled = false }, statusCode: StatusCodes.Status501NotImplemented);
        try
        {
            var result = await siteServices!.ListProtectedDirsAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(new { enabled = true, dirs = result.Dirs, syncState = result.SyncState });
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/protected-dirs", async (string tenantId, Guid siteId, ProtectedDirRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbSiteServicesStore.ProtectedDirsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            var result = await siteServices!.CreateProtectedDirAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Path, request.Realm, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { dirId = result.DirId }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "protected_dir_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "protected_dir_invalid" }); }
    });
    app.MapPatch("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/protected-dirs/{dirId:guid}", async (string tenantId, Guid siteId, Guid dirId, ProtectedDirRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbSiteServicesStore.ProtectedDirsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            var result = await siteServices!.UpdateProtectedDirAsync(session.AccountId, session.SessionId, tenantId, siteId, dirId, request.Realm, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "protected_dir_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "protected_dir_invalid" }); }
    });
    app.MapDelete("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/protected-dirs/{dirId:guid}", async (string tenantId, Guid siteId, Guid dirId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbSiteServicesStore.ProtectedDirsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            var result = await siteServices!.DeleteProtectedDirAsync(session.AccountId, session.SessionId, tenantId, siteId, dirId, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "protected_dir_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "protected_dir_invalid" }); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/protected-dirs/{dirId:guid}/users", async (string tenantId, Guid siteId, Guid dirId, ProtectedDirUserRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbSiteServicesStore.ProtectedDirsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            var result = await siteServices!.SetProtectedDirUserAsync(session.AccountId, session.SessionId, tenantId, siteId, dirId, request.LoginName, request.Password, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Ok(new { userId = result.UserId }),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "protected_dir_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "protected_dir_user_invalid" }); }
    });
    app.MapDelete("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/protected-dirs/{dirId:guid}/users/{userId:guid}", async (string tenantId, Guid siteId, Guid dirId, Guid userId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!MariaDbSiteServicesStore.ProtectedDirsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            var result = await siteServices!.DeleteProtectedDirUserAsync(session.AccountId, session.SessionId, tenantId, siteId, dirId, userId, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "protected_dir_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(new { code = "protected_dir_user_invalid" }); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/scheduled-tasks", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.ListScheduledTasksAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/scheduled-tasks", async (string tenantId, Guid siteId, ScheduledTaskRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await siteServices!.AddScheduledTaskAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Name, request.ActionKind, request.ActionValue, request.ScheduleKind, request.ScheduleValue, request.Enabled, token, request.NotifyOnFailure, request.NotifyEmail, taskManager);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { taskId = result.TaskId }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/scheduled-tasks/features", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        return session is null ? Results.Unauthorized() : Results.Ok(new { manage = taskManager });
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/scheduled-tasks/state", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        return Results.Ok(new { syncState = await siteServices!.ScheduledTaskSyncStateAsync(session.AccountId, session.SessionId, tenantId, siteId, token) });
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/scheduled-tasks/{taskId:guid}", async (string tenantId, Guid siteId, Guid taskId, ScheduledTaskRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            return await siteServices!.UpdateScheduledTaskAsync(session.AccountId, session.SessionId, tenantId, siteId, taskId, request.Name, request.ActionKind, request.ActionValue,
                request.ScheduleKind, request.ScheduleValue, request.Enabled, request.NotifyOnFailure, request.NotifyEmail, taskManager, token) switch
            {
                AccountStateResult.Success => Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapDelete("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/scheduled-tasks/{taskId:guid}", async (string tenantId, Guid siteId, Guid taskId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            return await siteServices!.DeleteScheduledTaskAsync(session.AccountId, session.SessionId, tenantId, siteId, taskId, token) switch
            {
                AccountStateResult.Success => Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/scheduled-tasks/{taskId:guid}/run", async (string tenantId, Guid siteId, Guid taskId, HttpContext context, CancellationToken token) =>
    {
        if (!taskManager) return Results.NotFound();
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            return await siteServices!.RequestTaskAgentWorkAsync(session.AccountId, session.SessionId, tenantId, siteId, taskId, token) switch
            {
                AccountStateResult.Success => Results.Accepted(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/scheduled-tasks/refresh", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        if (!taskManager) return Results.NotFound();
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            return await siteServices!.RequestTaskAgentWorkAsync(session.AccountId, session.SessionId, tenantId, siteId, null, token) switch
            {
                AccountStateResult.Success => Results.Accepted(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/scheduled-tasks/{taskId:guid}/runs", async (string tenantId, Guid siteId, Guid taskId, HttpContext context, CancellationToken token) =>
    {
        if (!taskManager) return Results.NotFound();
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var runs = await siteServices!.ListScheduledTaskRunsAsync(session.AccountId, session.SessionId, tenantId, siteId, taskId, token);
            return runs is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(runs);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/ssl", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await automaticSsl!.GetAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/ssl", async (string tenantId, Guid siteId, AutomaticSslRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await automaticSsl!.SetAutomaticAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Enabled, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Ok(new { enabled = request.Enabled, orderId = result.OrderId }),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    // Customer certificate upload. Everything is refused (501) unless ESC_PANEL_SSL_UPLOAD=1. The private key is validated, re-sealed with a random
    // password, stored encrypted for at most an hour, and deleted when the Agent claims it. Nothing from the body is ever logged or audited.
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/ssl-upload", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { available = sslUploads is not null, maxBytes = CertificateUploadValidator.MaxPfxBytes });
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/ssl-upload", async (string tenantId, Guid siteId, SslUploadRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        if (sslUploads is null) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        if (context.Request.ContentLength is null or > 262144) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        try
        {
            var target = await sslUploads.GetTargetAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            if (target is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            byte[]? pfx = null;
            if (!string.IsNullOrEmpty(request.PfxBase64))
            {
                if (request.PfxBase64.Length > CertificateUploadValidator.MaxPfxBytes * 4 / 3 + 8) return Results.BadRequest(new { error = "too-large" });
                try { pfx = Convert.FromBase64String(request.PfxBase64); }
                catch (FormatException) { return Results.BadRequest(new { error = "invalid-format" }); }
            }
            var checkedBundle = CertificateUploadValidator.Validate(pfx, request.PfxPassword, request.CertificatePem, request.PrivateKeyPem, request.ChainPem, target.Hostname, DateTime.UtcNow);
            if (!checkedBundle.Ok)
            {
                await LogDecision(session.AccountId.ToString("D"), "ssl.upload.validate", "denied:" + checkedBundle.Error, token, siteId.ToString("D"));
                return Results.BadRequest(new { error = checkedBundle.Error });
            }
            var queued = await sslUploads.QueueAsync(session.AccountId, session.SessionId, tenantId, siteId, target.Hostname, checkedBundle.Pfx!, checkedBundle.PfxPassword!, token);
            return queued.Result switch
            {
                AccountStateResult.Success => Results.Json(new { orderId = queued.OrderId, hostname = target.Hostname, sha256 = checkedBundle.Sha256, notAfterUtc = checkedBundle.NotAfterUtc }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapDelete("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/ssl-upload", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (sslUploads is null) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            return await sslUploads.CancelAsync(session.AccountId, session.SessionId, tenantId, siteId, token) switch
            {
                AccountStateResult.Success => Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    // Read-only DNS hints for a customer's website: which records to create at their DNS provider. Nothing is written anywhere.
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/dns-hints", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var host = await automaticSsl!.GetPrimaryHostnameAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            if (host is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var hints = DnsHints.For(host, DnsCheck.ParseExpected(config["ESC_PANEL_DNS_EXPECTED_IPS"]));
            return Results.Ok(new { hostname = host, records = hints, configured = hints.Any(h => h.Type is "A" or "AAAA") });
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    // HTTPS redirect (one reserved rule in the web-rule pipeline). Enabling is OFF unless ESC_PANEL_HTTPS_REDIRECT=1 and the Agent has
    // ESC_AGENT_HTTPS_REDIRECT=1. Disabling is always allowed. Enabling also needs an issued, unexpired certificate for the site.
    var httpsRedirectEnabled = config["ESC_PANEL_HTTPS_REDIRECT"] == "1";
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/https-redirect", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var on = await siteServices!.GetHttpsRedirectAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return on is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(new { enabled = on, available = httpsRedirectEnabled });
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/https-redirect", async (string tenantId, Guid siteId, AutomaticSslRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        if (request.Enabled && !httpsRedirectEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            return await siteServices!.SetHttpsRedirectAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Enabled, token) switch
            {
                AccountStateResult.Success => Results.Ok(new { enabled = request.Enabled }),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/ssl-notices", async (bool? all, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var rows = await tenantAdmin!.ListSslNoticesAsync(session.AccountId, session.SessionId, all == true, token);
        return rows is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(rows);
    });
    app.MapPost("/api/v1/admin/ssl-notices/{noticeId:guid}/acknowledge", async (Guid noticeId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var result = await tenantAdmin!.AcknowledgeSslNoticeAsync(session.AccountId, session.SessionId, noticeId, token);
        if (result == AccountStateResult.Success) await LogDecision(session.AccountId.ToString("D"), "ssl.notice.acknowledge", "success", token, noticeId.ToString("D"));
        return result switch { AccountStateResult.Success => Results.NoContent(), AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden), _ => Results.NotFound() };
    });
    // Customer sub-users: only the owning customer may list, create, change or remove them.
    app.MapGet("/api/v1/tenants/{tenantId}/sub-users", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try { var rows = await subUsers!.ListAsync(session.AccountId, session.SessionId, tenantId, token); return rows is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(rows); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/sub-users", async (string tenantId, SubUserCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await subUsers!.CreateAsync(session.AccountId, session.SessionId, tenantId, request.Username, request.Password, request.AccessLevel, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { accountId = result.AccountId }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/tenants/{tenantId}/sub-users/{accountId:guid}", async (string tenantId, Guid accountId, SubUserUpdateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await subUsers!.UpdateAsync(session.AccountId, session.SessionId, tenantId, accountId, request.AccessLevel, request.Enabled, request.NewPassword, token);
            subUserLevels.TryRemove(accountId, out _);
            return result switch { AccountStateResult.Success => Results.NoContent(), AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden), _ => Results.NotFound() };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapDelete("/api/v1/tenants/{tenantId}/sub-users/{accountId:guid}", async (string tenantId, Guid accountId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await subUsers!.RemoveAsync(session.AccountId, session.SessionId, tenantId, accountId, token);
            subUserLevels.TryRemove(accountId, out _);
            return result switch { AccountStateResult.Success => Results.NoContent(), AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden), _ => Results.NotFound() };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    async Task<IResult> SaveAddon(ValidatedSession session, Guid? addonId, AddonRequest b, CancellationToken token)
    {
        try
        {
            var limits = new AddonLimits(b.ExtraWebsites, b.ExtraDomainsPerSite, b.ExtraDatabasesPerSite, b.ExtraBackupSetsPerSite, b.ExtraScheduledTasksPerSite, b.ExtraTransferAccountsPerSite,
                b.ExtraDiskMb, b.ExtraBandwidthMbMonth, b.ExtraDatabaseMb, b.GrantPhp, b.GrantAspnet, b.GrantSsl);
            var (result, id) = await addons!.SaveAsync(session.AccountId, session.SessionId, addonId, b.AddonCode, b.DisplayName, b.Enabled ?? true, limits, token);
            return result switch { AccountStateResult.Success => Results.Ok(new { addonId = id }), AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden), AccountStateResult.Conflict => Results.Conflict(), _ => Results.NotFound() };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    }
    // Add-on services (ESC_PANEL_ADDONS=1, default off): catalog and per-subscription assignment, admin only.
    app.MapGet("/api/v1/admin/addons", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        if (!addOnsEnabled) return Results.Ok(new { enabled = false, items = Array.Empty<AddonSummary>() });
        var rows = await addons!.ListAsync(session.AccountId, session.SessionId, token);
        return rows is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(new { enabled = true, items = rows });
    });
    app.MapPost("/api/v1/admin/addons", async (AddonRequest body, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!addOnsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        return await SaveAddon(session, null, body, token);
    });
    app.MapPut("/api/v1/admin/addons/{addonId:guid}", async (Guid addonId, AddonRequest body, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!addOnsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        return await SaveAddon(session, addonId, body, token);
    });
    app.MapGet("/api/v1/admin/subscriptions/{subscriptionId:guid}/addons", async (Guid subscriptionId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        if (!addOnsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        var rows = await addons!.ForSubscriptionAsync(session.AccountId, session.SessionId, subscriptionId, token);
        return rows is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(rows);
    });
    app.MapPut("/api/v1/admin/subscriptions/{subscriptionId:guid}/addons", async (Guid subscriptionId, SubscriptionAddonsRequest body, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!addOnsEnabled) return Results.StatusCode(StatusCodes.Status501NotImplemented);
        try
        {
            var result = await addons!.SetForSubscriptionAsync(session.AccountId, session.SessionId, subscriptionId, (body.Items ?? []).Select(i => new SubscriptionAddon(i.AddonId, i.Quantity)).ToList(), token);
            return result switch { AccountStateResult.Success => Results.NoContent(), AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden), AccountStateResult.Conflict => Results.Conflict(), _ => Results.NotFound() };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/plan-expiry-notices", async (bool? all, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var rows = await tenantAdmin!.ListPlanNoticesAsync(session.AccountId, session.SessionId, all == true, token);
        return rows is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(rows);
    });
    app.MapPost("/api/v1/admin/plan-expiry-notices/{noticeId:guid}/acknowledge", async (Guid noticeId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var result = await tenantAdmin!.AcknowledgePlanNoticeAsync(session.AccountId, session.SessionId, noticeId, token);
        if (result == AccountStateResult.Success) await LogDecision(session.AccountId.ToString("D"), "plan.notice.acknowledge", "success", token, noticeId.ToString("D"));
        return result switch { AccountStateResult.Success => Results.NoContent(), AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden), _ => Results.NotFound() };
    });
    app.MapGet("/api/v1/admin/ssl-overview", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var rows = await tenantAdmin!.ListSslOverviewAsync(session.AccountId, session.SessionId, token);
        if (rows is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var now = DateTime.UtcNow;
        var items = rows.Select(r =>
        {
            var status = SslHealth.Classify(r.NotAfterUtc, r.RenewBeforeDays, r.LastState, r.LastError, now);
            return new { r.SiteId, r.TenantId, r.CustomerName, r.Hostname, r.ServerId, autoRenew = r.Mode == "automatic", r.RenewBeforeDays, r.NotAfterUtc,
                daysLeft = SslHealth.DaysLeft(r.NotAfterUtc, now), status, r.LastError, r.HttpsRedirect };
        }).OrderBy(i => SslHealth.Severity(i.status)).ThenBy(i => i.daysLeft ?? int.MaxValue).ThenBy(i => i.Hostname).ToList();
        return Results.Ok(new { generatedUtc = now, acmeDirectory, items,
            counts = items.GroupBy(i => i.status).ToDictionary(g => g.Key, g => g.Count()) });
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/runtimes", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.ListRuntimeOptionsAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/settings", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.GetSettingsAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPut("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/settings", async (string tenantId, Guid siteId, WebsiteHostingSettingsRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var desired = new WebsiteHostingSettings(request.DocumentRoot ?? "", request.RuntimeKind ?? "", request.RuntimeVersion, request.CpuLimitPercent, request.PrivateMemoryMb, DateTime.UtcNow);
            var result = await websites!.UpdateSettingsAsync(session.AccountId, session.SessionId, tenantId, siteId, desired, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { operationId = result.OperationId, state = "queued" }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/retention/preflight", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);
        if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        var preflight=await websiteRetention!.PreflightAsync(session.AccountId,session.SessionId,tenantId,siteId,token);
        return preflight is null?Results.NotFound():Results.Ok(preflight);
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/retention", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);
        if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        var retention=await websiteRetention!.GetAsync(session.AccountId,session.SessionId,tenantId,siteId,token);
        return retention is null?Results.NotFound():Results.Ok(retention);
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/retention/{action}", async (string tenantId, Guid siteId, string action, RetentionConfirmation request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);
        if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        try
        {
            var state=await websiteRetention!.RequestAsync(session.AccountId,session.SessionId,tenantId,siteId,action,request.Confirmation??"",token);
            return state switch
            {
                "forbidden" => Results.StatusCode(StatusCodes.Status403Forbidden),
                "not-found" => Results.NotFound(),
                "conflict" => Results.Conflict(new {code="retention_state_conflict"}),
                "invalid-confirmation" => Results.BadRequest(new {code="confirmation_mismatch"}),
                _ => Results.Accepted(value:new {state,execution="manual_review_only",purgeExecutorEnabled=false})
            };
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/operations", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.ListOperationsAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/operations", async (string tenantId, Guid siteId, WebsiteOperationRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.QueueOperationAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Kind, context.Request.Headers["Idempotency-Key"].ToString(), token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { operationId = result.OperationId }, statusCode: StatusCodes.Status202Accepted),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/domains", async (string tenantId, Guid siteId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.ListDomainsAsync(session.AccountId, session.SessionId, tenantId, siteId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/domains", async (string tenantId, Guid siteId, DomainReserveRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.ReserveDomainAsync(session.AccountId, session.SessionId, tenantId, siteId, request.Hostname, request.Kind, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { domainId = result.DomainId, bindingState = "pending" }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapDelete("/api/v1/tenants/{tenantId}/websites/{siteId:guid}/domains/{domainId:guid}", async (string tenantId, Guid siteId, Guid domainId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.RemoveDomainAsync(session.AccountId, session.SessionId, tenantId, siteId, domainId, token);
            return result switch
            {
                AccountStateResult.Success => Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/websites", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.ListAsync(session.AccountId, session.SessionId, tenantId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/website-servers", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await websites!.ListServersAsync(session.AccountId, session.SessionId, tenantId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/websites", async (string tenantId, SiteCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        if (request.Platform is not (null or "windows")) return Results.BadRequest();
        var input = new QueueSiteRequest(tenantId, session.AccountId.ToString("D"), request.ServerId ?? "", "windows", context.Request.Headers["Idempotency-Key"].ToString(), new SiteRequest(request.Name, request.Hostname, request.Port), request.SubscriptionId);
        try
        {
            var result = await jobs!.EnqueueWebsiteAsync(input, session.AccountId, session.SessionId, token);
            return Results.Json(new { siteId = result.JobId, result.JobId, result.Existing, result.State }, statusCode: StatusCodes.Status202Accepted);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (AuthorizationRevokedException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
        catch (ServerNotAssignedException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
        catch (IdempotencyConflictException) { return Results.Conflict(new { code = "idempotency_conflict" }); }
        catch (WebsiteConflictException) { return Results.Conflict(new { code = "website_conflict" }); }
        catch (SubscriptionUnavailableException) { return Results.Conflict(new { code = "subscription_unavailable" }); }
        catch (ResellerPlanQuotaExceededException) { return Results.Conflict(new { code = "reseller_plan_quota_exceeded" }); }
        catch (SubscriptionQuotaExceededException) { return Results.Conflict(new { code = "website_quota_exceeded" }); }
        catch (SubscriptionServerConflictException) { return Results.Conflict(new { code = "subscription_server_conflict" }); }
        catch (FtpPortUnavailableException) { return Results.Conflict(new { code = "ftp_port_unavailable" }); }
    });
    app.MapPost("/api/v1/tenants/{tenantId}/jobs", (string tenantId) =>
        Results.Conflict(new { code = "direct_provisioning_disabled", use = "/api/v1/tenants/{tenantId}/websites" }));
    app.MapGet("/api/v1/tenants/{tenantId}/jobs", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var id = (await ActiveSession(context, token))?.AccountId;
        if (id is null) { await LogDecision("anonymous", "jobs.access", "denied", token); return Results.Unauthorized(); }
        var principal = await principals!.LoadAsync(id.Value, token);
        if (principal is null) { await LogDecision(id.Value.ToString("D"), "jobs.access", "denied", token); return Results.Unauthorized(); }
        if (!AccessControl.CanAccess(principal, PanelPermission.SiteRead, tenantId)) { await LogDecision(principal.SubjectId, "jobs.read", "denied", token); return Results.StatusCode(StatusCodes.Status403Forbidden); }
        try { var result = await jobs!.GetRecentAsync(tenantId, token); await LogDecision(principal.SubjectId, "jobs.read", "success", token); return Results.Ok(result); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/jobs/{jobId:guid}", async (string tenantId, Guid jobId, HttpContext context, CancellationToken token) =>
    {
        var id = (await ActiveSession(context, token))?.AccountId;
        if (id is null) { await LogDecision("anonymous", "job.read", "denied", token); return Results.Unauthorized(); }
        var principal = await principals!.LoadAsync(id.Value, token);
        if (principal is null) { await LogDecision(id.Value.ToString("D"), "job.read", "denied", token); return Results.Unauthorized(); }
        if (!AccessControl.CanAccess(principal, PanelPermission.SiteRead, tenantId)) { await LogDecision(principal.SubjectId, "job.read", "denied", token); return Results.StatusCode(StatusCodes.Status403Forbidden); }
        try
        {
            var result = await jobs!.GetAsync(tenantId, jobId, token);
            await LogDecision(principal.SubjectId, "job.read", result is null ? "failure" : "success", token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/servers/{serverId}/metrics", async (string tenantId, string serverId, HttpContext context, CancellationToken token) =>
    {
        var id = (await ActiveSession(context, token))?.AccountId;
        if (id is null) { await LogDecision("anonymous", "telemetry.read", "denied", token); return Results.Unauthorized(); }
        var principal = await principals!.LoadAsync(id.Value, token);
        if (principal is null) { await LogDecision(id.Value.ToString("D"), "telemetry.read", "denied", token); return Results.Unauthorized(); }
        if (!AccessControl.CanAccess(principal, PanelPermission.ServerRead)) { await LogDecision(principal.SubjectId, "telemetry.read", "denied", token); return Results.StatusCode(StatusCodes.Status403Forbidden); }
        try {
            var result = await telemetry!.GetForTenantAsync(tenantId, serverId, token);
            await LogDecision(principal.SubjectId, "telemetry.read", result is null ? "failure" : "success", token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        } catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/admin/accounts", async (AccountCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!TryAccountRole(request.Role, out var role)) return Results.BadRequest();
        try
        {
            var result = await accountAdmin!.CreateAsync(session.AccountId, session.SessionId, request.Username, request.Password, role, token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { accountId = result.AccountId }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/admin/accounts/{accountId:guid}/role", async (Guid accountId, AccountRoleRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!TryAccountRole(request.Role, out var role)) return Results.BadRequest();
        var result = await accountAdmin!.SetRoleAsync(session.AccountId, session.SessionId, accountId, role, token);
        return result switch
        {
            AccountStateResult.Success => (IResult)Results.NoContent(),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            AccountStateResult.NotFound => Results.NotFound(),
            _ => Results.Conflict()
        };
    });
    // Public certificate enrollment is available only in the existing disposable mTLS lab.
    if (agentMtls)
    {
        app.MapPut("/api/v1/admin/servers/{serverId}/certificate", async (string serverId, ServerCertificateRequest request, HttpContext context, CancellationToken token) =>
        {
            var session = await ActiveSession(context, token);
            if (session is null) return Results.Unauthorized();
            var principal = await principals!.LoadAsync(session.AccountId, token);
            if (principal?.Role != PanelRole.Admin) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (string.IsNullOrWhiteSpace(request.CertificateBase64) || request.CertificateBase64.Length > 32768) return Results.BadRequest();
            try
            {
                var bytes = Convert.FromBase64String(request.CertificateBase64);
                using var cert = X509CertificateLoader.LoadCertificate(bytes);
                var pin = Convert.ToHexString(SHA256.HashData(cert.RawData));
                var root = app.Services.GetRequiredService<LabCertificates>().Root;
                if (!AgentCertificateValidator.Validate(cert, root, pin, DateTimeOffset.UtcNow, remoteAgentLab || productionAgentMtls)) return Results.BadRequest();
                var result = await windowsServers!.SetValidatedCertificateAsync(session.AccountId, session.SessionId, serverId, pin, cert.NotAfter.ToUniversalTime(), token);
                return ServerStateResponse(result);
            }
            catch (FormatException) { return Results.BadRequest(); }
            catch (CryptographicException) { return Results.BadRequest(); }
            catch (ArgumentException) { return Results.BadRequest(); }
        });
    }
    app.MapDelete("/api/v1/admin/servers/{serverId}/certificate", async (string serverId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try { return ServerStateResponse(await windowsServers!.SetCertificateAsync(session.AccountId, session.SessionId, serverId, null, token)); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/admin/servers/{serverId}/enabled", async (string serverId, AccountStateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (request.Enabled is null) return Results.BadRequest();
        if (request.Enabled.Value && !agentMtls) return Results.Conflict();
        try { return ServerStateResponse(await windowsServers!.SetEnabledAsync(session.AccountId, session.SessionId, serverId, request.Enabled.Value, token)); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/audit", async (string? action, string? outcome, int? limit, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var events = await audit!.ListAsync(session.AccountId, session.SessionId, action, outcome, limit ?? 100, token);
            if (events is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(events);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/admin/jobs/recover-expired", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var result = await recovery!.QuarantineExpiredAsync(session.AccountId, session.SessionId, token);
        if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(result);
    });
    app.MapPost("/api/v1/admin/migrations/{migrationId:guid}/verify",async(Guid migrationId,MigrationVerificationRequest request,HttpContext context,CancellationToken token)=>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{return ServerStateResponse(await hostingMigrations!.VerifyTargetAsync(session.AccountId,session.SessionId,migrationId,request.Note,token));}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPost("/api/v1/admin/migrations/{migrationId:guid}/rollback",async(Guid migrationId,HttpContext context,CancellationToken token)=>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{return ServerStateResponse(await hostingMigrations!.RollbackAsync(session.AccountId,session.SessionId,migrationId,token));}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/migrations", async (HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        var result=await hostingMigrations!.ListAsync(session.AccountId,session.SessionId,token);
        return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);
    });
    app.MapPost("/api/v1/admin/migrations/advance", async (HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        var principal=await principals!.LoadAsync(session.AccountId,token);if(principal?.Role!=PanelRole.Admin)return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(new{advanced=await hostingMigrations!.AdvancePendingAsync(token)});
    });
    app.MapPost("/api/v1/admin/migrations", async (HostingMigrationRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        HostingMigrationPrepared? prepared=null;
        try
        {
            var p=await hostingMigrations!.PrepareAsync(session.AccountId,session.SessionId,request.SourceTenantId??"",request.SourceSiteId,request.SourceBackupId,request.TargetSubscriptionId,request.TargetServerId,request.TargetSiteName,request.TargetHostname,request.TargetPort,token);
            if(p.Result!=AccountStateResult.Success||p.Prepared is null)
                return p.Result switch{AccountStateResult.Forbidden=>(IResult)Results.StatusCode(StatusCodes.Status403Forbidden),AccountStateResult.NotFound=>Results.NotFound(),_=>Results.Conflict()};
            prepared=p.Prepared;
            var queue=new QueueSiteRequest(prepared.TargetTenantId,session.AccountId.ToString("D"),request.TargetServerId??"","windows","migration-"+prepared.MigrationId.ToString("N"),new SiteRequest(request.TargetSiteName,request.TargetHostname,request.TargetPort),request.TargetSubscriptionId);
            var site=await jobs!.EnqueueWebsiteAsync(queue,session.AccountId,session.SessionId,token);
            var attached=await hostingMigrations.AttachTargetAsync(session.AccountId,session.SessionId,prepared.MigrationId,site.JobId,token);
            if(attached!=AccountStateResult.Success)return Results.Conflict(new{code="migration_attach_failed",migrationId=prepared.MigrationId,siteId=site.JobId});
            return Results.Json(new{migrationId=prepared.MigrationId,targetSiteId=site.JobId,state="provisioning",existingSiteJob=site.Existing},statusCode:StatusCodes.Status202Accepted);
        }
        catch(SubscriptionUnavailableException){if(prepared is not null)await hostingMigrations!.MarkPreparationFailedAsync(session.AccountId,session.SessionId,prepared.MigrationId,"subscription-unavailable",token);return Results.Conflict(new{code="subscription_unavailable"});}
        catch(SubscriptionQuotaExceededException){if(prepared is not null)await hostingMigrations!.MarkPreparationFailedAsync(session.AccountId,session.SessionId,prepared.MigrationId,"quota-exceeded",token);return Results.Conflict(new{code="subscription_quota_exceeded"});}
        catch(SubscriptionServerConflictException){if(prepared is not null)await hostingMigrations!.MarkPreparationFailedAsync(session.AccountId,session.SessionId,prepared.MigrationId,"server-conflict",token);return Results.Conflict(new{code="subscription_server_conflict"});}
        catch(SubscriptionStorageMigrationRequiredException){if(prepared is not null)await hostingMigrations!.MarkPreparationFailedAsync(session.AccountId,session.SessionId,prepared.MigrationId,"storage-migration-required",token);return Results.Conflict(new{code="subscription_storage_migration_required"});}
        catch(ServerNotAssignedException){if(prepared is not null)await hostingMigrations!.MarkPreparationFailedAsync(session.AccountId,session.SessionId,prepared.MigrationId,"server-not-assigned",token);return Results.Conflict(new{code="server_not_assigned"});}
        catch(WebsiteConflictException){if(prepared is not null)await hostingMigrations!.MarkPreparationFailedAsync(session.AccountId,session.SessionId,prepared.MigrationId,"website-conflict",token);return Results.Conflict(new{code="website_conflict"});}
        catch(IdempotencyConflictException){if(prepared is not null)await hostingMigrations!.MarkPreparationFailedAsync(session.AccountId,session.SessionId,prepared.MigrationId,"idempotency-conflict",token);return Results.Conflict(new{code="idempotency_conflict"});}
        catch(AuthorizationRevokedException){return Results.StatusCode(StatusCodes.Status403Forbidden);}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/partner-clients", async (string? tenantId, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{var result=await partnerApi!.ListClientsAsync(session.AccountId,session.SessionId,tenantId,token);return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPost("/api/v1/admin/partner-clients", async (PartnerApiClientCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        try
        {
            var result=await partnerApi!.CreateClientAsync(session.AccountId,session.SessionId,request.TenantId,request.Name,request.Scopes,request.ExpiresUtc,token);
            return result.Result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new{clientId=result.Created!.ClientId,apiKey=result.Created.ApiKey},statusCode:StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPut("/api/v1/admin/partner-clients/{clientId:guid}/enabled", async (Guid clientId, PartnerApiClientStateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{return ServerStateResponse(await partnerApi!.SetEnabledAsync(session.AccountId,session.SessionId,clientId,request.Enabled,token));}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/integrations/member/products", async (HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        var result=await memberIntegration!.ListMappingsAsync(session.AccountId,session.SessionId,token);
        return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);
    });
    app.MapPut("/api/v1/admin/integrations/member/products", async (MemberProductMapRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{return ServerStateResponse(await memberIntegration!.UpsertMappingAsync(session.AccountId,session.SessionId,request.ProductId,request.PlanId,request.Enabled,token));}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/service-plans", async (HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        var result=await servicePlans!.ListPlansAsync(session.AccountId,session.SessionId,true,token);
        return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);
    });
    app.MapPost("/api/v1/admin/service-plans", async (ServicePlanRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try
        {
            var limits=request.ToLimits();var result=await servicePlans!.CreatePlanAsync(session.AccountId,session.SessionId,request.PlanCode,request.DisplayName,limits,token);
            return result.Result switch{AccountStateResult.Success=>(IResult)Results.Json(new{planId=result.PlanId},statusCode:StatusCodes.Status201Created),AccountStateResult.Forbidden=>Results.StatusCode(StatusCodes.Status403Forbidden),_=>Results.Conflict()};
        }
        catch(ArgumentException){return Results.BadRequest();}
        catch(InvalidOperationException){return Results.Conflict(new{code="plan_code_conflict"});}
    });
    app.MapPut("/api/v1/admin/service-plans/{planId:guid}", async (Guid planId, ServicePlanRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{return ServerStateResponse(await servicePlans!.UpdatePlanAsync(session.AccountId,session.SessionId,planId,request.PlanCode,request.DisplayName,request.ToLimits(),request.Enabled,token));}
        catch(ArgumentException){return Results.BadRequest();}
        catch(InvalidOperationException){return Results.Conflict(new{code="plan_code_conflict"});}
    });
    app.MapPost("/api/v1/admin/tenants/{tenantId}/subscriptions", async (string tenantId, SubscriptionCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try
        {
            var result=await servicePlans!.CreateSubscriptionAsync(session.AccountId,session.SessionId,tenantId,request.PlanId,request.DisplayName,request.ExternalSource,request.ExternalServiceId,request.EndsUtc,token);
            return result.Result switch{AccountStateResult.Success=>(IResult)Results.Json(new{subscriptionId=result.SubscriptionId},statusCode:StatusCodes.Status201Created),AccountStateResult.Forbidden=>Results.StatusCode(StatusCodes.Status403Forbidden),AccountStateResult.NotFound=>Results.NotFound(),_=>Results.Conflict()};
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/subscriptions", async (string? q, string? status, string? name, Guid? planId, string? usage, string? removal, string? provider, string? subscriber, int? offset, int? size, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var search = q?.Trim() ?? "";
        var filter = status ?? "";
        var extra = new AdminSubscriptionFilter(name?.Trim() ?? "", planId, usage ?? "", removal ?? "", provider?.Trim() ?? "", subscriber?.Trim() ?? "");
        if (extra.Name.Length > 200 || extra.Provider.Length > 200 || extra.Subscriber.Length > 200 ||
            extra.Usage is not ("" or "over" or "within") || extra.Removal is not ("" or "removing" or "none")) return Results.BadRequest();
        var skip = offset ?? 0;
        var take = size ?? 25;
        if (search.Length > 200 || filter is not ("" or "active" or "expired" or "suspended" or "cancelled") ||
            skip < 0 || take is < 1 or > 100) return Results.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        var page = await servicePlans!.ListAdminSubscriptionsAsync(session.AccountId, session.SessionId, search, filter, skip, take, token, extra);
        return page is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(page);
    });
    app.MapPut("/api/v1/admin/subscriptions/{subscriptionId:guid}/status", async (Guid subscriptionId, SubscriptionStatusRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{return ServerStateResponse(await servicePlans!.SetSubscriptionStatusAsync(session.AccountId,session.SessionId,subscriptionId,request.Status,token));}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPost("/api/v1/admin/subscriptions/remove", async (SubscriptionRemoveRequest request, HttpContext context, IConfiguration cfg, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        if(request.SubscriptionIds is null||request.Confirm!=true)return Results.BadRequest();
        try
        {
            context.Response.Headers.CacheControl="no-store";
            var grace=TimeSpan.FromMinutes(Math.Clamp(int.TryParse(cfg["ESC_PANEL_REMOVAL_GRACE_MINUTES"],out var g)?g:0,0,10080));
            var results=await subscriptionRemovals!.RequestRemovalAsync(session.AccountId,session.SessionId,request.SubscriptionIds,grace,token);
            return results is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(new{results});
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/subscriptions/owner-change", async (HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        return Results.Ok(new{enabled=subscriptionOwners!.Enabled});
    });
    app.MapPost("/api/v1/admin/subscriptions/{subscriptionId:guid}/change-owner", async (Guid subscriptionId, SubscriptionOwnerRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        if(request.Confirm!=true)return Results.BadRequest();
        try
        {
            context.Response.Headers.CacheControl="no-store";
            var result=await subscriptionOwners!.ChangeOwnerAsync(session.AccountId,session.SessionId,subscriptionId,request.TenantId,token);
            if(result is null)return Results.StatusCode(StatusCodes.Status403Forbidden);
            return result.Outcome switch
            {
                "changed"=>Results.Ok(result),
                "notFound" or "tenantNotFound"=>Results.NotFound(new{code=result.Outcome}),
                _=>Results.Conflict(new{code="owner_change_"+result.Outcome})
            };
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPost("/api/v1/admin/subscriptions/change-plan", async (SubscriptionPlanChangeRequest request, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        if(request.SubscriptionIds is null)return Results.BadRequest();
        try
        {
            context.Response.Headers.CacheControl="no-store";
            var results=await servicePlans!.ChangeSubscriptionPlansAsync(session.AccountId,session.SessionId,request.PlanId,request.SubscriptionIds,request.DryRun,token);
            return results is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(new{dryRun=request.DryRun,results});
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/servers/{serverId}/backup-storage", async (string serverId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await backupAutomation!.GetStorageAsync(session.AccountId, session.SessionId, serverId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/admin/servers/{serverId}/backup-storage", async (string serverId, BackupStorageRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            return ServerStateResponse(await backupAutomation!.SetStorageAsync(session.AccountId, session.SessionId, serverId, request.Provider, request.Endpoint, request.Region, request.Bucket, request.Prefix, request.Enabled, token));
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/servers/{serverId}/database-engines", async (string serverId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await websiteDatabases!.ListAdminEnginesAsync(session.AccountId, session.SessionId, serverId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/admin/servers/{serverId}/database-engines", async (string serverId, DatabaseEngineRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try { return ServerStateResponse(await websiteDatabases!.UpsertEngineAsync(session.AccountId, session.SessionId, serverId, request.Engine, request.Version, request.Enabled, token)); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapDelete("/api/v1/admin/servers/{serverId}/database-engines/{engine}", async (string serverId, string engine, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await websiteDatabases!.DeleteUnusedEngineAsync(session.AccountId, session.SessionId, serverId, engine, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "database_engine_in_use" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/servers/{serverId}/runtimes", async (string serverId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await serverRuntimes!.ListAsync(session.AccountId, session.SessionId, serverId, token);
            return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/admin/servers/{serverId}/runtimes", async (string serverId, ServerRuntimeRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            return ServerStateResponse(await serverRuntimes!.UpsertAsync(session.AccountId, session.SessionId, serverId, request.Kind, request.Version, request.Enabled, token));
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/alerts",async(HttpContext context,CancellationToken token)=>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        var result=await alerts!.ListAsync(session.AccountId,session.SessionId,token);
        return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);
    });
    app.MapPost("/api/v1/admin/alerts/{alertId:guid}/acknowledge",async(Guid alertId,HttpContext context,CancellationToken token)=>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        try{return ServerStateResponse(await alerts!.AcknowledgeAsync(session.AccountId,session.SessionId,alertId,token));}
        catch(ArgumentException){return Results.BadRequest();}
    });
    // Server management: the fixed service allow-list and, only when ESC_PANEL_SERVICE_CONTROL=1, queued start/stop/restart.
    app.MapGet("/api/v1/admin/server-services", async (HttpContext context,CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        if(await windowsServers!.FleetAsync(session.AccountId,session.SessionId,token) is null)return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl="no-store";
        return Results.Ok(new{controlEnabled=config["ESC_PANEL_SERVICE_CONTROL"]=="1",services=ServerServiceCatalog.All.Select(x=>new{name=x.Name,display=x.Display,start=x.AllowStart,stop=x.AllowStop,restart=x.AllowRestart})});
    });
    // Read-only view of how alert notifications are configured (environment settings). No secrets are returned.
    app.MapGet("/api/v1/admin/ip-allowlist", async (HttpContext context,CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        if(await windowsServers!.FleetAsync(session.AccountId,session.SessionId,token) is null)return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl="no-store";
        return Results.Ok(new{enabled=adminIpAllowlist is not null,entries=adminIpAllowlist?.Count??0,trustForwarded=adminIpTrustForwarded});
    });
    // Read-only DNS diagnostics: resolves A/AAAA of a hostname with a short timeout. Admin only, rate limited, never writes DNS.
    app.MapGet("/api/v1/admin/dns-check", async (string? host, HttpContext context, CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        if(await windowsServers!.FleetAsync(session.AccountId,session.SessionId,token) is null)return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl="no-store";
        host=host?.Trim().ToLowerInvariant();
        if(!DnsCheck.IsValidHostname(host))return Results.BadRequest();
        var expected=DnsCheck.ParseExpected(config["ESC_PANEL_DNS_EXPECTED_IPS"]);
        IPAddress[] found;
        using(var timeout=CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            try{found=await Dns.GetHostAddressesAsync(host!,timeout.Token);}
            catch(System.Net.Sockets.SocketException){found=Array.Empty<IPAddress>();}
            catch(OperationCanceledException) when(!token.IsCancellationRequested){found=Array.Empty<IPAddress>();}
        }
        var addresses=found.Select(x=>x.IsIPv4MappedToIPv6?x.MapToIPv4():x).Distinct().Take(16).ToList();
        return Results.Ok(new{host,status=DnsCheck.Evaluate(addresses,expected),addresses=addresses.Select(x=>x.ToString()),expected=expected.Select(x=>x.ToString())});
    }).RequireRateLimiting("dns-check");
    app.MapGet("/api/v1/admin/server-notifications", async (HttpContext context,CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        if(await windowsServers!.FleetAsync(session.AccountId,session.SessionId,token) is null)return Results.StatusCode(StatusCodes.Status403Forbidden);
        context.Response.Headers.CacheControl="no-store";
        var to=config["ESC_PANEL_ALERT_TO"];string? masked=null;
        if(config["ESC_PANEL_ALERT_EMAIL"]=="1"&&!string.IsNullOrWhiteSpace(to)&&to.Contains('@'))
        {var at=to.IndexOf('@');masked=(at>0?to[0].ToString():"")+"***"+to[at..];}
        return Results.Ok(new{alertCenter=config["ESC_PANEL_ALERT_CENTER"]=="1",email=config["ESC_PANEL_ALERT_EMAIL"]=="1",recipient=masked});
    });
    app.MapGet("/api/v1/admin/servers/{serverId}/service-commands", async (string serverId,HttpContext context,CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        try{var result=await serviceCommands!.ListAsync(session.AccountId,session.SessionId,serverId,token);return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);}
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPost("/api/v1/admin/servers/{serverId}/service-commands", async (string serverId,ServiceCommandRequest request,HttpContext context,CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);if(session is null)return Results.Unauthorized();
        if(config["ESC_PANEL_SERVICE_CONTROL"]!="1")return Results.StatusCode(StatusCodes.Status403Forbidden);
        // The administrator must type the service name again; this is checked on the server, not only in the page.
        if(request is null||!string.Equals(request.Confirm,request.Service,StringComparison.Ordinal))return Results.BadRequest();
        try
        {
            var queued=await serviceCommands!.QueueAsync(session.AccountId,session.SessionId,serverId,request.Service??"",request.Action??"",request.Reason,token);
            return queued.Result==AccountStateResult.Success?Results.Accepted(null,new{commandId=queued.CommandId}):ServerStateResponse(queued.Result);
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/servers/fleet", async (HttpContext context,CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);
        if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        var result=await windowsServers!.FleetAsync(session.AccountId,session.SessionId,token);
        return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);
    });
    app.MapGet("/api/v1/admin/servers/{serverId}/history", async (string serverId,int? hours,HttpContext context,CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);
        if(session is null)return Results.Unauthorized();
        context.Response.Headers.CacheControl="no-store";
        try
        {
            var result=await windowsServers!.HistoryAsync(session.AccountId,session.SessionId,serverId,hours??24,token);
            return result is null?Results.StatusCode(StatusCodes.Status403Forbidden):Results.Ok(result);
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapPut("/api/v1/admin/servers/{serverId}/placement-policy", async (string serverId,ServerPlacementPolicyRequest request,HttpContext context,CancellationToken token) =>
    {
        var session=await ActiveSession(context,token);
        if(session is null)return Results.Unauthorized();
        if(request.Group is null||request.Maintenance is null||request.MaxSites is null||
           request.MinFreeDiskBytes is null||request.MaxCpuPercent is null||request.MaxMemoryPercent is null)return Results.BadRequest();
        try
        {
            return ServerStateResponse(await windowsServers!.SetPlacementPolicyAsync(session.AccountId,session.SessionId,serverId,
                request.Group,request.Maintenance.Value,request.MaxSites.Value,request.MinFreeDiskBytes.Value,
                request.MaxCpuPercent.Value,request.MaxMemoryPercent.Value,token));
        }
        catch(ArgumentException){return Results.BadRequest();}
    });
    app.MapGet("/api/v1/admin/servers", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var result = await windowsServers!.ListAsync(session.AccountId, session.SessionId, null, token);
        if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(result);
    });
    app.MapPost("/api/v1/admin/servers", async (WindowsServerCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await windowsServers!.RegisterAsync(session.AccountId, session.SessionId, request.ServerId, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { serverId = request.ServerId, platform = "windows", enabled = false }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapDelete("/api/v1/admin/servers/{serverId}", async (string serverId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await windowsServers!.DeleteUnusedAsync(session.AccountId, session.SessionId, serverId, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict(new { code = "server_in_use" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/tenants/{tenantId}/servers", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await windowsServers!.ListAsync(session.AccountId, session.SessionId, tenantId, token);
            if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/admin/tenants/{tenantId}/servers/{serverId}", async (string tenantId, string serverId, TenantMembershipRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (request.Assigned is null) return Results.BadRequest();
        try
        {
            var result = await windowsServers!.SetAssignmentAsync(session.AccountId, session.SessionId, tenantId, serverId, request.Assigned.Value, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/tenants", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var result = await tenantAdmin!.ListAsync(session.AccountId, session.SessionId, token);
        if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(result);
    });
    app.MapPost("/api/v1/admin/tenants", async (TenantCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await tenantAdmin!.CreateAsync(session.AccountId, session.SessionId, request.TenantId, request.DisplayName, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { tenantId = request.TenantId }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/tenants/{tenantId}/members", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await tenantAdmin!.ListMembersAsync(session.AccountId, session.SessionId, tenantId, token);
            if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/admin/tenants/{tenantId}/members/{accountId:guid}", async (string tenantId, Guid accountId, TenantMembershipRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (request.Assigned is null) return Results.BadRequest();
        try
        {
            var result = await tenantAdmin!.SetMembershipAsync(session.AccountId, session.SessionId, tenantId, accountId, request.Assigned.Value, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/domains", async (string? q, int? offset, int? size, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var search = q?.Trim() ?? "";
        var skip = offset ?? 0;
        var take = size ?? 25;
        if (search.Length > 253 || skip < 0 || take is < 1 or > 100) return Results.BadRequest();
        context.Response.Headers.CacheControl = "no-store";
        var domains = await tenantAdmin!.ListDomainsAsync(session.AccountId, session.SessionId, search, skip, take, token);
        return domains is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(domains);
    });
    app.MapGet("/api/v1/admin/customers", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var result = await tenantAdmin!.ListCustomersAsync(session.AccountId, session.SessionId, token);
        if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(result);
    });
    // Customer ownership changes. Admin-only; each call is one database transaction. Only the "custom" plan exists.
    app.MapPost("/api/v1/admin/customers/move", async (CustomerMoveRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (request.AccountIds is null || !TryCustomerOwner(request.OwnerId, out var owner) || !(request.Plan is null or "custom")) return Results.BadRequest();
        try
        {
            var result = await tenantAdmin!.MoveCustomersAsync(session.AccountId, session.SessionId, request.AccountIds, owner, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/admin/customers/convert-to-reseller", async (CustomerConvertRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (request.AccountIds is null || !(request.Plan is null or "custom")) return Results.BadRequest();
        try
        {
            var result = await tenantAdmin!.ConvertCustomersToResellersAsync(session.AccountId, session.SessionId, request.AccountIds, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                AccountStateResult.NotFound => Results.NotFound(),
                _ => Results.Conflict()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    // Plesk import (admin only, OFF unless ESC_PANEL_PLESK_IMPORT=1). The Plesk API key is read from the request body, used once and dropped.
    async Task<IResult> PleskImportCall(HttpContext context, PleskImportRequest request, string action, bool apply, CancellationToken token)
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (pleskImport is null) return Results.NotFound(new { code = "plesk_import_disabled" });
        context.Response.Headers.CacheControl = "no-store";
        var actor = session.AccountId.ToString("D");
        try
        {
            if (apply && request.Confirm != true) return Results.BadRequest(new { code = "confirm_required" });
            var target = PleskTarget.Parse(request.Host, request.Port, request.Https, app.Configuration);
            using var client = new PleskReadClient(target, request.ApiKey ?? "", app.Configuration["ESC_PANEL_PLESK_TLS_SHA256"]);
            if (action == "plesk.import.test")
            {
                var platform = await client.TestAsync(token);
                await LogDecision(actor, action, "success", token);
                return Results.Ok(new { ok = true, platform });
            }
            var existing = await pleskImport.LoadExistingAsync(session.AccountId, session.SessionId, token);
            if (existing is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var snapshot = await client.ReadSnapshotAsync(token);
            var plan = PleskImportPlanner.Plan(snapshot, existing, PleskImportPlanner.HostKey(target.Host));
            if (!apply)
            {
                await LogDecision(actor, action, "success", token);
                return Results.Ok(new { dryRun = true, summary = plan.Summary, items = plan.Items.Select(PleskItemView).ToList() });
            }
            var result = await pleskImport.ApplyAsync(session.AccountId, session.SessionId, PleskImportPlanner.HostKey(target.Host), plan, token);
            if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return Results.Ok(new { dryRun = false, runId = result.Value.RunId, created = result.Value.Created, failed = result.Value.Failed, summary = plan.Summary, items = plan.Items.Select(PleskItemView).ToList() });
        }
        catch (PleskImportException ex)
        {
            await LogDecision(actor, action, "failure", token);
            return Results.Json(new { code = ex.Code }, statusCode: StatusCodes.Status422UnprocessableEntity);
        }
    }
    static object PleskItemView(PleskImportItem i) => new { kind = i.Kind, pleskRef = i.PleskRef, name = i.Name, action = i.Action, reason = i.Reason, warning = i.Warning, username = i.Username };
    app.MapPost("/api/v1/admin/plesk-import/test", (PleskImportRequest request, HttpContext context, CancellationToken token) => PleskImportCall(context, request, "plesk.import.test", false, token));
    app.MapPost("/api/v1/admin/plesk-import/preview", (PleskImportRequest request, HttpContext context, CancellationToken token) => PleskImportCall(context, request, "plesk.import.preview", false, token));
    app.MapPost("/api/v1/admin/plesk-import/run", (PleskImportRequest request, HttpContext context, CancellationToken token) => PleskImportCall(context, request, "plesk.import.run", true, token));
    app.MapGet("/api/v1/admin/plesk-import/runs", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (pleskImport is null) return Results.NotFound(new { code = "plesk_import_disabled" });
        context.Response.Headers.CacheControl = "no-store";
        var runs = await pleskImport.ListRunsAsync(session.AccountId, session.SessionId, token);
        return runs is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(runs);
    });
    app.MapPost("/api/v1/admin/plesk-import/runs/{runId:guid}/rollback", async (Guid runId, PleskRollbackRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (pleskImport is null) return Results.NotFound(new { code = "plesk_import_disabled" });
        if (request.Confirm != true) return Results.BadRequest(new { code = "confirm_required" });
        context.Response.Headers.CacheControl = "no-store";
        var (result, items) = await pleskImport.RollbackAsync(session.AccountId, session.SessionId, runId, token);
        return result switch
        {
            AccountStateResult.Success => (IResult)Results.Ok(new { items }),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => Results.NotFound()
        };
    });
    app.MapGet("/api/v1/admin/resellers", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var result = await tenantAdmin!.ListResellersAsync(session.AccountId, session.SessionId, token);
        if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(result);
    });
    // Assigns or clears the reseller plan. dryRun previews the overuse; a plan below current usage needs confirmOveruse.
    app.MapPut("/api/v1/admin/resellers/{accountId:guid}/plan", async (Guid accountId, ResellerPlanRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        try
        {
            var result = await resellerPlans!.AssignAsync(session.AccountId, session.SessionId, accountId, request.PlanId, request.DryRun, request.ConfirmOveruse, token);
            return result?.Outcome switch
            {
                null => Results.StatusCode(StatusCodes.Status403Forbidden),
                "notFound" => Results.NotFound(),
                "notReseller" or "planUnavailable" => Results.Conflict(new { code = result.Outcome }),
                _ => Results.Ok(result)
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/reseller-plans", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var result = await resellerPlans!.ListAsync(session.AccountId, session.SessionId, token);
        return result is null ? Results.StatusCode(StatusCodes.Status403Forbidden) : Results.Ok(result);
    });
    app.MapPost("/api/v1/admin/reseller-plans", async (ResellerPlanBody request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var (result, id) = await resellerPlans!.CreateAsync(session.AccountId, session.SessionId, request.PlanCode, request.DisplayName, request.Limits ?? new(null, null, null, null, null, null, null, null), request.OverusePolicy ?? "block", request.Permissions ?? new(true, true, true, true), token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.Json(new { planId = id }, statusCode: StatusCodes.Status201Created),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                _ => Results.Conflict(new { code = "plan_code_conflict" })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/admin/reseller-plans/{planId:guid}", async (Guid planId, ResellerPlanBody request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            return ServerStateResponse(await resellerPlans!.UpdateAsync(session.AccountId, session.SessionId, planId, request.PlanCode, request.DisplayName, request.Enabled ?? true, request.Limits ?? new(null, null, null, null, null, null, null, null), request.OverusePolicy ?? "block", request.Permissions ?? new(true, true, true, true), token));
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapDelete("/api/v1/admin/reseller-plans/{planId:guid}", async (Guid planId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try { return ServerStateResponse(await resellerPlans!.DeleteAsync(session.AccountId, session.SessionId, planId, token)); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    // Reseller removal (docs/reseller-removal.md). Admin only, typed username, fresh authenticator code while MFA is on.
    app.MapGet("/api/v1/admin/resellers/removal-support", async (HttpContext context, IConfiguration cfg, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { enabled = resellerRemovals!.Enabled, mfaRequired = !mfaDisabled, dataDeletion = cfg["ESC_PANEL_SUBSCRIPTION_DATA_DELETION"] == "1" });
    });
    app.MapGet("/api/v1/admin/resellers/{accountId:guid}/removal", async (Guid accountId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var preview = await resellerRemovals!.PreviewAsync(session.AccountId, session.SessionId, accountId, token);
        if (preview is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var (_, status) = await resellerRemovals.StatusAsync(session.AccountId, session.SessionId, accountId, token);
        return Results.Ok(new { enabled = resellerRemovals.Enabled, mfaRequired = !mfaDisabled, preview, status });
    });
    app.MapPost("/api/v1/admin/resellers/{accountId:guid}/removal", async (Guid accountId, ResellerRemovalRequest request, HttpContext context, IConfiguration cfg, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        if (request.Confirm != true || string.IsNullOrEmpty(request.ConfirmUsername)) return Results.BadRequest();
        if (!resellerRemovals!.Enabled) return Results.Conflict(new { code = "reseller_removal_disabled" });
        if (session.ImpersonatorId is not null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!mfaDisabled)
        {
            var adminName = await impersonation!.UsernameAsync(session.AccountId, token);
            if (adminName is null || !await loginLimiter!.TryReserveAsync(adminName, token)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            if (!await totp!.ConsumeStepUpAsync(session.AccountId, request.TotpCode, token)) return Results.Json(new { code = "mfa_required" }, statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            var grace = TimeSpan.FromMinutes(Math.Clamp(int.TryParse(cfg["ESC_PANEL_REMOVAL_GRACE_MINUTES"], out var g) ? g : 0, 0, 10080));
            var result = await resellerRemovals.RequestAsync(session.AccountId, session.SessionId, accountId, request.ConfirmUsername, grace, token);
            if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return result.Outcome switch
            {
                "requested" => Results.Ok(result),
                "notFound" => Results.NotFound(new { code = result.Outcome }),
                "confirmMismatch" => Results.BadRequest(new { code = result.Outcome }),
                _ => Results.Conflict(new { code = "reseller_removal_" + result.Outcome })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/admin/resellers/{accountId:guid}/removal/cancel", async (Guid accountId, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        var result = await resellerRemovals!.CancelAsync(session.AccountId, session.SessionId, accountId, token);
        return result switch
        {
            null => Results.StatusCode(StatusCodes.Status403Forbidden),
            "cancelled" => Results.Ok(new { outcome = result }),
            "notFound" => Results.NotFound(new { code = "reseller_removal_notFound" }),
            _ => Results.Conflict(new { code = "reseller_removal_" + result })
        };
    });
    // Customer removal (docs/customer-removal.md). Same rules and worker as reseller removal; its own switch ESC_PANEL_CUSTOMER_REMOVAL.
    app.MapGet("/api/v1/admin/customers/removal-support", async (HttpContext context, IConfiguration cfg, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new { enabled = resellerRemovals!.CustomerEnabled, mfaRequired = !mfaDisabled, dataDeletion = cfg["ESC_PANEL_SUBSCRIPTION_DATA_DELETION"] == "1" });
    });
    app.MapGet("/api/v1/admin/customers/{accountId:guid}/removal", async (Guid accountId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var preview = await resellerRemovals!.PreviewCustomerAsync(session.AccountId, session.SessionId, accountId, token);
        if (preview is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var (_, status) = await resellerRemovals.StatusAsync(session.AccountId, session.SessionId, accountId, token);
        return Results.Ok(new { enabled = resellerRemovals.CustomerEnabled, mfaRequired = !mfaDisabled, preview, status });
    });
    app.MapPost("/api/v1/admin/customers/{accountId:guid}/removal", async (Guid accountId, ResellerRemovalRequest request, HttpContext context, IConfiguration cfg, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        if (request.Confirm != true || string.IsNullOrEmpty(request.ConfirmUsername)) return Results.BadRequest();
        if (!resellerRemovals!.CustomerEnabled) return Results.Conflict(new { code = "customer_removal_disabled" });
        if (session.ImpersonatorId is not null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!mfaDisabled)
        {
            var adminName = await impersonation!.UsernameAsync(session.AccountId, token);
            if (adminName is null || !await loginLimiter!.TryReserveAsync(adminName, token)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            if (!await totp!.ConsumeStepUpAsync(session.AccountId, request.TotpCode, token)) return Results.Json(new { code = "mfa_required" }, statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            var grace = TimeSpan.FromMinutes(Math.Clamp(int.TryParse(cfg["ESC_PANEL_REMOVAL_GRACE_MINUTES"], out var g) ? g : 0, 0, 10080));
            var result = await resellerRemovals.RequestCustomerAsync(session.AccountId, session.SessionId, accountId, request.ConfirmUsername, grace, token);
            if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
            return result.Outcome switch
            {
                "requested" => Results.Ok(result),
                "notFound" => Results.NotFound(new { code = result.Outcome }),
                "confirmMismatch" => Results.BadRequest(new { code = result.Outcome }),
                _ => Results.Conflict(new { code = "customer_removal_" + result.Outcome })
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/api/v1/admin/customers/{accountId:guid}/removal/cancel", async (Guid accountId, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        var result = await resellerRemovals!.CancelAsync(session.AccountId, session.SessionId, accountId, token);
        return result switch
        {
            null => Results.StatusCode(StatusCodes.Status403Forbidden),
            "cancelled" => Results.Ok(new { outcome = result }),
            "notFound" => Results.NotFound(new { code = "customer_removal_notFound" }),
            _ => Results.Conflict(new { code = "customer_removal_" + result })
        };
    });
    app.MapGet("/api/v1/admin/resellers/{accountId:guid}", async (Guid accountId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var (authorized, detail) = await tenantAdmin!.GetResellerAsync(session.AccountId, session.SessionId, accountId, token);
        if (!authorized) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return detail is null ? Results.NotFound() : Results.Ok(detail);
    });
    // Contact details of a customer or reseller account. Admin-only; values are never written to logs or audit rows.
    app.MapGet("/api/v1/admin/accounts/{accountId:guid}/contact", async (Guid accountId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var (result, profile) = await contactProfiles!.GetAsync(session.AccountId, session.SessionId, accountId, token);
        return result switch
        {
            AccountStateResult.Success => profile is null ? Results.NoContent() : (IResult)Results.Ok(profile),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            _ => Results.NotFound()
        };
    });
    app.MapPut("/api/v1/admin/accounts/{accountId:guid}/contact", async (Guid accountId, ContactProfile request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        try
        {
            var result = await contactProfiles!.PutAsync(session.AccountId, session.SessionId, accountId, request, token);
            return result switch
            {
                AccountStateResult.Success => (IResult)Results.NoContent(),
                AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
                _ => Results.NotFound()
            };
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/admin/accounts", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var result = await accountAdmin!.ListAsync(session.AccountId, session.SessionId, token);
        if (result is null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        return Results.Ok(result);
    });
    // Administrator issues a temporary password for another account (customer, reseller or admin). Step-up: a fresh
    // authenticator code, or the administrator's own password while ESC_PANEL_MFA_DISABLED=1 (no code exists then).
    app.MapPost("/api/v1/admin/accounts/{accountId:guid}/temporary-password", async (Guid accountId, TemporaryPasswordRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        var adminId = session.AccountId.ToString("D");
        var target = accountId.ToString("D");
        if (session.ImpersonatorId is not null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var adminName = await impersonation!.UsernameAsync(session.AccountId, token);
        if (adminName is null || !await loginLimiter!.TryReserveAsync(adminName, token))
        {
            await LogDecision(adminId, "account.password.temporary", "denied", token, target);
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        var confirmed = mfaDisabled
            ? await accounts!.VerifyPasswordAsync(session.AccountId, request.AdminPassword, token)
            : totp is not null && await totp.ConsumeStepUpAsync(session.AccountId, request.TotpCode, token);
        if (!confirmed)
        {
            await LogDecision(adminId, "account.password.temporary", "denied", token, target);
            return Results.Json(new { code = mfaDisabled ? "password_required" : "mfa_required" }, statusCode: StatusCodes.Status403Forbidden);
        }
        var (result, issued) = await accountAdmin!.IssueTemporaryPasswordAsync(session.AccountId, session.SessionId, accountId, request.EnableAccount == true, token);
        return result switch
        {
            AccountStateResult.Success => Results.Json(new { username = issued!.Username, temporaryPassword = issued.Password }),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            AccountStateResult.NotFound => Results.NotFound(),
            _ => Results.Conflict()
        };
    }).RequireRateLimiting("local-login");
    // ---- Outgoing mail settings (administrators only) --------------------------------------------------------------
    app.MapGet("/api/v1/admin/settings/email", async (HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!await accountAdmin!.IsAdminAsync(session.AccountId, session.SessionId, token)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var (effective, source) = await EffectiveMailAsync(token);
        return Results.Ok(new
        {
            configured = effective is not null, source, canStorePassword = mailSettings!.CanStorePassword, linkHost = signInHost,
            settings = await mailSettings.GetAsync(token),
            effective = effective is null ? null : new { effective.Host, effective.Port, effective.TlsMode, effective.Username, effective.FromAddress, effective.FromName }
        });
    });
    app.MapPut("/api/v1/admin/settings/email", async (MailSettingsRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!await accountAdmin!.IsAdminAsync(session.AccountId, session.SessionId, token)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var next = new MailSettings(request.Host?.Trim() ?? "", request.Port ?? 587, request.TlsMode ?? "starttls", string.IsNullOrWhiteSpace(request.Username) ? null : request.Username.Trim(), null, request.FromAddress?.Trim() ?? "", request.FromName?.Trim());
        if (next.Validate() is { } bad) return Results.Json(new { code = "invalid_" + bad }, statusCode: StatusCodes.Status400BadRequest);
        if (!string.IsNullOrEmpty(request.Password) && !mailSettings!.CanStorePassword) return Results.Json(new { code = "no_settings_key" }, statusCode: StatusCodes.Status409Conflict);
        if (!await mailSettings!.SaveAsync(session.AccountId, next, request.Password, token)) return Results.Json(new { code = "invalid_password" }, statusCode: StatusCodes.Status400BadRequest);
        return Results.NoContent();
    }).RequireRateLimiting("local-login");
    app.MapPost("/api/v1/admin/settings/email/test", async (MailTestRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!await accountAdmin!.IsAdminAsync(session.AccountId, session.SessionId, token)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (!MailSettings.ValidAddress(request.To)) return Results.Json(new { code = "invalid_to" }, statusCode: StatusCodes.Status400BadRequest);
        var (effective, _) = await EffectiveMailAsync(token);
        if (effective is null) return Results.Json(new { code = "not_configured" }, statusCode: StatusCodes.Status409Conflict);
        var message = PasswordResetEmail.BuildTest();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await mailSender.SendAsync(effective, request.To!, message.Subject, message.Text, message.Html, timeout.Token);
            await LogDecision(session.AccountId.ToString("D"), "settings.mail.test", "success", token);
            return Results.Ok(new { sent = true });
        }
        catch (Exception ex) when (ex is System.Net.Mail.SmtpException or IOException or OperationCanceledException or ArgumentException or System.Net.Sockets.SocketException)
        {
            // Only the exception type is reported; the message can echo server banners or credentials hints.
            await LogDecision(session.AccountId.ToString("D"), "settings.mail.test", "failure", token);
            return Results.Json(new { code = "send_failed", error = ex.GetType().Name }, statusCode: StatusCodes.Status502BadGateway);
        }
    }).RequireRateLimiting("local-login");
    // Customer announcements by e-mail (docs/customer-notices.md). OFF unless ESC_PANEL_BULK_NOTICE=1. Admin only, typed count, fresh authenticator code while MFA is on.
    app.MapGet("/api/v1/admin/notices/support", async (HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        if (!await accountAdmin!.IsAdminAsync(session.AccountId, session.SessionId, token)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var (effective, _) = await EffectiveMailAsync(token);
        return Results.Ok(new { enabled = config["ESC_PANEL_BULK_NOTICE"] == "1", mfaRequired = !mfaDisabled, mailConfigured = effective is not null, max = NoticeEmail.MaxRecipients });
    });
    app.MapPost("/api/v1/admin/notices/preview", async (NoticeAudienceRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        if (!await accountAdmin!.IsAdminAsync(session.AccountId, session.SessionId, token)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (config["ESC_PANEL_BULK_NOTICE"] != "1") return Results.Conflict(new { code = "notice_disabled" });
        var audience = await notices!.AudienceAsync(request.All == true, ParseIds(request.AccountIds), token);
        return Results.Ok(new { recipients = audience.Recipients.Count, withoutEmail = audience.WithoutEmail, tooMany = audience.TooMany, max = NoticeEmail.MaxRecipients });
    });
    app.MapPost("/api/v1/admin/notices/send", async (NoticeSendRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token); if (session is null) return Results.Unauthorized();
        if (!await accountAdmin!.IsAdminAsync(session.AccountId, session.SessionId, token)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (config["ESC_PANEL_BULK_NOTICE"] != "1") return Results.Conflict(new { code = "notice_disabled" });
        if (session.ImpersonatorId is not null) return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (NoticeEmail.Validate(request.Subject, request.Body) is { } bad) return Results.Json(new { code = "invalid_" + bad }, statusCode: StatusCodes.Status400BadRequest);
        if (!mfaDisabled)
        {
            var adminName = await impersonation!.UsernameAsync(session.AccountId, token);
            if (adminName is null || !await loginLimiter!.TryReserveAsync(adminName, token)) return Results.StatusCode(StatusCodes.Status429TooManyRequests);
            if (!await totp!.ConsumeStepUpAsync(session.AccountId, request.TotpCode, token)) return Results.Json(new { code = "mfa_required" }, statusCode: StatusCodes.Status403Forbidden);
        }
        var (effective, _) = await EffectiveMailAsync(token);
        if (effective is null) return Results.Json(new { code = "not_configured" }, statusCode: StatusCodes.Status409Conflict);
        var audience = await notices!.AudienceAsync(request.All == true, ParseIds(request.AccountIds), token);
        if (audience.TooMany) return Results.Json(new { code = "too_many", max = NoticeEmail.MaxRecipients }, statusCode: StatusCodes.Status409Conflict);
        if (audience.Recipients.Count == 0) return Results.Json(new { code = "no_recipients" }, statusCode: StatusCodes.Status409Conflict);
        // The administrator confirms the exact number they were shown; a changed audience is refused.
        if (request.ExpectedCount != audience.Recipients.Count) return Results.Json(new { code = "count_changed", recipients = audience.Recipients.Count }, statusCode: StatusCodes.Status409Conflict);
        var message = NoticeEmail.Build(request.Subject!, request.Body!);
        int sent = 0, failed = 0;
        using var overall = CancellationTokenSource.CreateLinkedTokenSource(token); overall.CancelAfter(TimeSpan.FromMinutes(10));
        foreach (var recipient in audience.Recipients)
        {
            try
            {
                using var one = CancellationTokenSource.CreateLinkedTokenSource(overall.Token); one.CancelAfter(TimeSpan.FromSeconds(30));
                await mailSender.SendAsync(effective, recipient.Email, message.Subject, message.Text, message.Html, one.Token);
                sent++;
            }
            catch (Exception ex) when (ex is System.Net.Mail.SmtpException or IOException or OperationCanceledException or ArgumentException or System.Net.Sockets.SocketException) { failed++; }
        }
        // One audit row per send; neither addresses nor the text are stored.
        await LogDecision(session.AccountId.ToString("D"), "notice.bulk.sent." + sent + "of" + (sent + failed), sent > 0 ? "success" : "failure", token);
        return Results.Ok(new { sent, failed });
    }).RequireRateLimiting("local-login");
    // Administrator sends the "set your password" mail to an enabled account that has a contact e-mail (invite after
    // a Plesk import, or help for a locked-out customer). The link is never shown to the administrator.
    app.MapPost("/api/v1/admin/accounts/{accountId:guid}/reset-email", async (Guid accountId, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!await accountAdmin!.IsAdminAsync(session.AccountId, session.SessionId, token)) return Results.StatusCode(StatusCodes.Status403Forbidden);
        var (effective, _) = await EffectiveMailAsync(token);
        if (effective is null || PasswordResetEmail.Link(signInHost, new string('a', 43)) is null) return Results.Json(new { code = "not_configured" }, statusCode: StatusCodes.Status409Conflict);
        var name = await impersonation!.UsernameAsync(accountId, token);
        if (name is null) return Results.NotFound();
        var sent = await SendResetLinksAsync(name, true, session.AccountId);
        return sent ? Results.NoContent() : Results.Json(new { code = "no_email_or_disabled" }, statusCode: StatusCodes.Status409Conflict);
    }).RequireRateLimiting("local-login");
    app.MapPut("/api/v1/admin/accounts/{accountId:guid}/enabled", async (Guid accountId, AccountStateRequest request, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (request.Enabled is null) return Results.BadRequest();
        var result = await accountAdmin!.SetEnabledAsync(session.AccountId, session.SessionId, accountId, request.Enabled.Value, token);
        return result switch
        {
            AccountStateResult.Success => (IResult)Results.NoContent(),
            AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
            AccountStateResult.NotFound => Results.NotFound(),
            _ => Results.Conflict()
        };
    });
    app.MapGet("/api/v1/auth/sessions", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var active = await sessions!.ListActiveAsync(session.AccountId, token);
        return Results.Ok(active.Select(s => new { s.SessionId, s.CreatedUtc, s.ExpiresUtc, current = s.SessionId == session.SessionId }));
    });
    app.MapDelete("/api/v1/auth/sessions/{sessionId:guid}", async (Guid sessionId, HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSession(context, token);
        if (session is null) return Results.Unauthorized();
        if (!await sessions!.RevokeAsync(session.AccountId, sessionId, token)) return Results.NotFound();
        await LogDecision(session.AccountId.ToString("D"), "auth.session.revoke", "success", token);
        return Results.NoContent();
    });
    // Owner picks a new password: finishes an administrator-issued temporary password, or a voluntary change.
    app.MapPost("/api/v1/auth/change-password", async (ChangePasswordRequest request, HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var session = await ActiveSessionCore(context, token, true);
        if (session is null) return Results.Unauthorized();
        var id = session.AccountId.ToString("D");
        if (session.ImpersonatorId is not null)
        {
            await LogDecision(id, "auth.password.change", "denied", token);
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var name = await impersonation!.UsernameAsync(session.AccountId, token);
        if (name is null || !await loginLimiter!.TryReserveAsync(name, token))
        {
            await LogDecision(id, "auth.password.change", "denied", token);
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        }
        if (!await accounts!.ChangePasswordAsync(session.AccountId, session.SessionId, request.CurrentPassword, request.NewPassword, token))
        {
            await LogDecision(id, "auth.password.change", "denied", token);
            return Results.Unauthorized();
        }
        if (productionSignIn) context.Response.Cookies.Delete(MariaDbTrustedDeviceStore.Cookie, DeviceCookieOptions(null));
        return Results.NoContent();
    }).RequireRateLimiting("local-login");
    app.MapPost("/api/v1/auth/logout", async (HttpContext context, CancellationToken token) =>
    {
        var session = await ActiveSessionCore(context, token, true);
        if (session is null) return Results.Unauthorized();
        // Signing out on purpose also forgets this browser, otherwise the next page load would sign in again.
        if (productionSignIn && context.Request.Cookies[MariaDbTrustedDeviceStore.Cookie] is { } deviceCookie)
        {
            await devices!.RevokeByCookieAsync(session.AccountId, deviceCookie, token);
            context.Response.Cookies.Delete(MariaDbTrustedDeviceStore.Cookie, DeviceCookieOptions(null));
            await LogDecision(session.AccountId.ToString("D"), "auth.device.forget", "success", token);
        }
        await sessions!.RevokeAsync(session.AccountId, session.SessionId, token);
        if (await impersonation!.RevokeForAdminSessionAsync(session.SessionId, token) > 0)
            await LogDecision(session.AccountId.ToString("D"), "loginas.stop", "success", token);
        await LogDecision(session.AccountId.ToString("D"), "auth.logout", "success", token);
        return Results.NoContent();
    });
    app.MapGet("/api/v1/auth/me", async (HttpContext context, CancellationToken token) =>
    {
        var id = (await ActiveSessionCore(context, token, true))?.AccountId;
        if (id is null) return Results.Unauthorized();
        var principal = await principals!.LoadAsync(id.Value, token);
        return principal is null ? Results.Unauthorized() : Results.Ok(new { id = principal.SubjectId, role = principal.Role.ToString(), tenants = principal.TenantIds, signInOnly = productionSignIn && !productionAdmin, mfaDisabled, mustChangePassword = await accounts!.MustChangePasswordAsync(id.Value, token) });
    });
}
if (agentMtls)
{
    app.MapPost("/agent/v1/telemetry", async (AgentTelemetry snapshot, HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        try { return await telemetry!.PutAuthenticatedAsync(identity, snapshot, token) ? Results.NoContent() : Results.Unauthorized(); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/agent/v1/service-commands/claim", async (HttpContext context, CancellationToken token) =>
    {
        if(config["ESC_PANEL_SERVICE_CONTROL"]!="1")return Results.NotFound();
        var identity=await FindAgent(context,token);if(identity is null)return Results.Unauthorized();
        var lease=await serviceCommands!.TryClaimAuthenticatedAsync(identity,token);
        return lease is null?Results.NoContent():Results.Ok(lease);
    });
    app.MapPost("/agent/v1/service-commands/{commandId:guid}/complete", async (Guid commandId, AgentServiceCommandCompletion request, HttpContext context, CancellationToken token) =>
    {
        if(config["ESC_PANEL_SERVICE_CONTROL"]!="1")return Results.NotFound();
        var identity=await FindAgent(context,token);if(identity is null)return Results.Unauthorized();
        return await serviceCommands!.CompleteAuthenticatedAsync(identity,commandId,request.LeaseToken,request.Success,request.ResultState,request.ErrorCode,token)?Results.NoContent():Results.Conflict();
    });
    app.MapPost("/agent/v1/github-deployments/claim", async (HttpContext context, CancellationToken token) =>
    {
        if(config["ESC_PANEL_LAB_GITHUB_DEPLOY"]!="DISPOSABLE_VM_ONLY")return Results.NotFound();
        var identity=await FindAgent(context,token);if(identity is null)return Results.Unauthorized();
        var lease=await githubDeployments!.TryClaimAuthenticatedAsync(identity,token);
        return lease is null?Results.NoContent():Results.Ok(lease);
    });
    app.MapPost("/agent/v1/github-deployments/{jobId:guid}/complete", async (Guid jobId, AgentGithubDeployCompletion request, HttpContext context, CancellationToken token) =>
    {
        if(config["ESC_PANEL_LAB_GITHUB_DEPLOY"]!="DISPOSABLE_VM_ONLY")return Results.NotFound();
        var identity=await FindAgent(context,token);if(identity is null)return Results.Unauthorized();
        return await githubDeployments!.CompleteAuthenticatedAsync(identity,jobId,request.LeaseToken,request.Success,request.CommitSha,request.ErrorCode,token)?Results.NoContent():Results.Conflict();
    });
    app.MapGet("/agent/v1/fsrm/quotas", async (HttpContext context, CancellationToken token) =>
    {
        var identity=await FindAgent(context,token);if(identity is null)return Results.Unauthorized();
        var result=await fsrmQuotas!.ListAuthenticatedAsync(identity,token);
        return result is null?Results.Unauthorized():Results.Ok(result);
    });
    app.MapPost("/agent/v1/fsrm/report", async (IReadOnlyList<AgentFsrmReport> reports, HttpContext context, CancellationToken token) =>
    {
        var identity=await FindAgent(context,token);if(identity is null)return Results.Unauthorized();
        return await fsrmQuotas!.ReportAuthenticatedAsync(identity,reports,token)?Results.NoContent():Results.BadRequest();
    });
    app.MapGet("/agent/v1/usage/sites", async (HttpContext context, CancellationToken token) =>
    {
        var identity=await FindAgent(context,token);if(identity is null)return Results.Unauthorized();
        var result=await websiteUsage!.ListSitesAuthenticatedAsync(identity,token);
        return result is null?Results.Unauthorized():Results.Ok(result);
    });
    app.MapPost("/agent/v1/usage", async (IReadOnlyList<AgentSiteUsage> usage, HttpContext context, CancellationToken token) =>
    {
        var identity=await FindAgent(context,token);if(identity is null)return Results.Unauthorized();
        return await websiteUsage!.PutAuthenticatedAsync(identity,usage,token)?Results.NoContent():Results.BadRequest();
    });
    app.MapPost("/agent/v1/jobs/claim", async (HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await leases!.TryClaimAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/ssl-orders/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (!acmeIssuanceOn) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await automaticSsl!.TryClaimAuthenticatedAsync(identity, token);
        if (lease is null) return Results.NoContent();
        if (acmeDirectory == AcmeDirectory.Production)
        {
            var (issued, failed) = await automaticSsl.RecentOrderCountsAsync(lease.Hostname, token);
            if (AcmeDirectory.RateLimitReason(acmeDirectory, issued, failed) is { } reason)
            {
                // Fail the order here instead of calling Let's Encrypt: a refused order costs nothing, a rejected one counts against the limits.
                await automaticSsl.FailAuthenticatedAsync(identity, lease.OrderId, lease.LeaseToken, reason, token);
                return Results.NoContent();
            }
        }
        return Results.Ok(lease with { AcmeDirectory = acmeDirectory });
    });
    app.MapPost("/agent/v1/ssl-uploads/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (sslUploads is null) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        context.Response.Headers.CacheControl = "no-store";
        var lease = await sslUploads.TryClaimAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/ssl-orders/{orderId:guid}/complete", async (Guid orderId, AgentSslComplete request, HttpContext context, CancellationToken token) =>
    {
        if (!acmeIssuanceOn && sslUploads is null) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        if (request.LeaseToken == Guid.Empty || string.IsNullOrWhiteSpace(request.CertificateSha256) || request.NotAfterUtc.Kind != DateTimeKind.Utc)
            return Results.BadRequest();
        return await automaticSsl!.CompleteIssuedAuthenticatedAsync(identity, orderId, request.LeaseToken, request.CertificateSha256, request.NotAfterUtc, token)
            ? Results.Ok(new { state = "issued" }) : Results.Conflict();
    });
    app.MapPost("/agent/v1/ssl-orders/{orderId:guid}/fail", async (Guid orderId, AgentSslFailure request, HttpContext context, CancellationToken token) =>
    {
        if (!acmeIssuanceOn && sslUploads is null) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await automaticSsl!.FailAuthenticatedAsync(identity, orderId, request.LeaseToken, request.ErrorCode ?? "acme-failed", token)
            ? Results.Ok(new { state = "failed" }) : Results.Conflict();
    });
    app.MapPost("/agent/v1/transfer-access/{accessId:guid}/credential", async (Guid accessId, AgentTransferCredential request, HttpContext context, CancellationToken token) =>
    {
        if (config["ESC_PANEL_LAB_FTP"] != "DISPOSABLE_VM_ONLY" || transferSecrets is null) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await transferSecrets.StoreGeneratedCredentialAuthenticatedAsync(identity, request.OperationId, request.LeaseToken, accessId, request.Password ?? "", token)
            ? Results.NoContent() : Results.Conflict();
    });
    app.MapPost("/agent/v1/backup-operations/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (!productionAgentExecution && config["ESC_PANEL_LAB_BACKUP"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        await backupAutomation!.EnqueueDueSchedulesAuthenticatedAsync(identity, token);
        var lease = await backups!.TryClaimAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/backup-operations/{operationId:guid}/complete", async (Guid operationId, AgentBackupCompletion request, HttpContext context, CancellationToken token) =>
    {
        if (!productionAgentExecution && config["ESC_PANEL_LAB_BACKUP"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var items = (request.Items ?? Array.Empty<AgentBackupItemResult>())
            .Select(i => new BackupItemResult(i.ItemId,i.Kind ?? "",i.DatabaseId,i.Engine,i.SizeBytes,i.Sha256 ?? "",i.StorageKey ?? "",i.State ?? "",i.ErrorCode))
            .ToArray();
        return await backups!.CompleteAuthenticatedAsync(identity, operationId, request.LeaseToken, items, request.TotalSizeBytes, request.ManifestSha256 ?? "", request.Success, request.ErrorCode, token)
            ? Results.NoContent() : Results.Conflict();
    });
    app.MapPost("/agent/v1/restore-operations/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (!productionAgentExecution && config["ESC_PANEL_LAB_RESTORE"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await backups!.TryClaimRestoreAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/restore-operations/{operationId:guid}/complete", async (Guid operationId, AgentRestoreCompletion request, HttpContext context, CancellationToken token) =>
    {
        if (!productionAgentExecution && config["ESC_PANEL_LAB_RESTORE"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await backups!.CompleteRestoreAuthenticatedAsync(identity, operationId, request.LeaseToken, request.Success, request.ErrorCode, token)
            ? Results.NoContent() : Results.Conflict();
    });
    app.MapPost("/agent/v1/backup-retention/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (config["ESC_PANEL_LAB_RETENTION"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await backupAutomation!.TryClaimRetentionCleanupAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/backup-retention/{operationId:guid}/complete", async (Guid operationId, AgentRetentionCompletion request, HttpContext context, CancellationToken token) =>
    {
        if (config["ESC_PANEL_LAB_RETENTION"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await backupAutomation!.CompleteRetentionCleanupAuthenticatedAsync(identity, operationId, request.LeaseToken, request.Success, request.ErrorCode, token)
            ? Results.NoContent() : Results.Conflict();
    });
    app.MapPost("/agent/v1/backup-exports/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (config["ESC_PANEL_LAB_EXPORT"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await backupAutomation!.TryClaimExportAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/backup-exports/{exportId:guid}/fail", async (Guid exportId, AgentExportFailure request, HttpContext context, CancellationToken token) =>
    {
        if (config["ESC_PANEL_LAB_EXPORT"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await backupAutomation!.FailExportAuthenticatedAsync(identity, request.OperationId, request.LeaseToken, exportId, request.ErrorCode ?? "export-failed", token)
            ? Results.NoContent() : Results.Conflict();
    });
    app.MapPut("/agent/v1/backup-exports/{exportId:guid}/upload", async (Guid exportId, Guid operationId, Guid leaseToken, HttpContext context, CancellationToken token) =>
    {
        if (config["ESC_PANEL_LAB_EXPORT"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        if (!await backupAutomation!.ValidateExportUploadAuthenticatedAsync(identity, operationId, leaseToken, exportId, token)) return Results.Conflict();

        var root = config["ESC_PANEL_LAB_EXPORT_ROOT"];
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root) || !Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            return Results.Conflict(new { code = "export_root_unavailable" });

        const long maxBytes = 100L * 1024 * 1024 * 1024;
        var sizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (sizeFeature is not null && !sizeFeature.IsReadOnly) sizeFeature.MaxRequestBodySize = maxBytes;
        if (context.Request.ContentLength is long contentLength && (contentLength <= 0 || contentLength > maxBytes)) return Results.BadRequest();

        var finalPath = Path.Combine(Path.GetFullPath(root), exportId.ToString("N") + ".escbackup.zip");
        var partialPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".partial";
        long total = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            await using (var output = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[1024 * 1024];
                while (true)
                {
                    var read = await context.Request.Body.ReadAsync(buffer.AsMemory(), token);
                    if (read == 0) break;
                    total = checked(total + read);
                    if (total > maxBytes) return Results.BadRequest();
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                }
            }
            if (total == 0) return Results.BadRequest();
            var sha = Convert.ToHexString(hash.GetHashAndReset());
            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(partialPath, finalPath);
            if (!await backupAutomation.CompleteExportUploadAuthenticatedAsync(identity, operationId, leaseToken, exportId, checked((ulong)total), sha, token))
            {
                File.Delete(finalPath);
                return Results.Conflict();
            }
            return Results.NoContent();
        }
        finally
        {
            try { if (File.Exists(partialPath)) File.Delete(partialPath); } catch { }
        }
    });
    app.MapPost("/agent/v1/database-operations/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (!productionAgentExecution && config["ESC_PANEL_LAB_DATABASES"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await databaseOperationLeases!.TryClaimAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/database-operations/{operationId:guid}/credential", async (Guid operationId, AgentDatabaseCredential request, HttpContext context, CancellationToken token) =>
    {
        if ((!productionAgentExecution && config["ESC_PANEL_LAB_DATABASES"] != "DISPOSABLE_VM_ONLY") || databaseProtector is null) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await websiteDatabases!.StoreGeneratedPasswordAuthenticatedAsync(identity, operationId, request.LeaseToken, request.DatabaseId, request.Password ?? "", token)
            ? Results.NoContent() : Results.Conflict();
    });
    app.MapPost("/agent/v1/database-operations/{operationId:guid}/complete", async (Guid operationId, AgentDatabaseCompletion request, HttpContext context, CancellationToken token) =>
    {
        if (!productionAgentExecution && config["ESC_PANEL_LAB_DATABASES"] != "DISPOSABLE_VM_ONLY") return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await databaseOperationLeases!.CompleteAuthenticatedAsync(identity, operationId, request.LeaseToken, request.VerifiedSuccess, request.ErrorCode, token)
            ? Results.Ok(new { state = request.VerifiedSuccess ? "succeeded" : "needsAttention" }) : Results.Conflict();
    });
    // Database users: the Agent claims queued operations. Off unless the panel flag is on (the Agent then gets 404 and idles).
    app.MapPost("/agent/v1/database-user-operations/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (!MariaDbDatabaseUserStore.Enabled || (!productionAgentExecution && config["ESC_PANEL_LAB_DATABASES"] != "DISPOSABLE_VM_ONLY")) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await databaseUsers!.TryClaimAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/database-user-operations/{operationId:guid}/credential", async (Guid operationId, AgentDatabaseUserCredential request, HttpContext context, CancellationToken token) =>
    {
        if (!MariaDbDatabaseUserStore.Enabled || (!productionAgentExecution && config["ESC_PANEL_LAB_DATABASES"] != "DISPOSABLE_VM_ONLY") || databaseProtector is null) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await databaseUsers!.StoreGeneratedPasswordAuthenticatedAsync(identity, operationId, request.LeaseToken, request.UserId, request.Password ?? "", token)
            ? Results.NoContent() : Results.Conflict();
    });
    app.MapPost("/agent/v1/database-user-operations/{operationId:guid}/complete", async (Guid operationId, AgentDatabaseCompletion request, HttpContext context, CancellationToken token) =>
    {
        if (!MariaDbDatabaseUserStore.Enabled || (!productionAgentExecution && config["ESC_PANEL_LAB_DATABASES"] != "DISPOSABLE_VM_ONLY")) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await databaseUsers!.CompleteAuthenticatedAsync(identity, operationId, request.LeaseToken, request.VerifiedSuccess, request.ErrorCode, token)
            ? Results.Ok(new { state = request.VerifiedSuccess ? "succeeded" : "needsAttention" }) : Results.Conflict();
    });
    app.MapPost("/agent/v1/file-operations/claim", async (HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var fileOperationsVersion = context.Request.Headers["X-ESC-File-Operations"].ToString();
        var lease = await fileOperationLeases!.TryClaimAuthenticatedAsync(identity, token,
            extended: fileOperationsVersion is "2" or "3", stagedUploads: fileOperationsVersion == "3" && uploadStaging is not null);
        return lease is null ? Results.NoContent() : Results.Ok(new {
            lease.OperationId, lease.LeaseToken, lease.SiteId, lease.SubscriptionId, lease.StorageLayoutVersion, lease.Kind, lease.RelativePath, lease.DestinationPath,
            contentBase64 = lease.ContentPayload is null ? null : Convert.ToBase64String(lease.ContentPayload),
            lease.DocumentRoot, lease.ExpiresUtc,
            uploadSizeBytes = lease.UploadSizeBytes, uploadSha256 = lease.UploadSha256
        });
    });
    app.MapPost("/agent/v1/file-operations/{operationId:guid}/complete", async (Guid operationId, AgentFileCompletion request, HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        byte[]? resultBytes = null;
        if (request.ResultBase64 is not null)
        {
            if (request.ResultBase64.Length > 1_500_000) return Results.BadRequest();
            try { resultBytes = Convert.FromBase64String(request.ResultBase64); }
            catch (FormatException) { return Results.BadRequest(); }
        }
        var completed = await fileOperationLeases!.CompleteAuthenticatedAsync(identity, operationId, request.LeaseToken, request.Success, resultBytes, request.ErrorCode, token);
        if (completed) await SweepUploadsAsync();
        return completed ? Results.NoContent() : Results.Conflict();
    });
    app.MapGet("/agent/v1/file-operations/{operationId:guid}/content", async (Guid operationId, Guid leaseToken, HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        if (uploadStaging is null) return Results.Json(new { code = "upload_staging_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable);
        var upload = await fileOperationLeases!.FindLeasedUploadAuthenticatedAsync(identity, operationId, leaseToken, token);
        if (upload is null) return Results.Conflict();
        FileStream stream;
        try { stream = uploadStaging.OpenRead(upload.UploadId); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return Results.StatusCode(StatusCodes.Status410Gone); }
        if (stream.Length != upload.SizeBytes) { await stream.DisposeAsync(); return Results.StatusCode(StatusCodes.Status410Gone); }
        context.Response.ContentLength = upload.SizeBytes;
        return Results.File(stream, "application/octet-stream", enableRangeProcessing: false);
    });
    app.MapPost("/agent/v1/file-operations/{operationId:guid}/renew", async (Guid operationId, AgentLeaseRenewal request, HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var expires = await fileOperationLeases!.RenewAuthenticatedAsync(identity, operationId, request.LeaseToken, token);
        return expires is null ? Results.Conflict() : Results.Ok(new { expiresUtc = expires });
    });
    // Non-destructive artifact proof only. No IIS reconstruction or purge endpoint is exposed.
    app.MapPost("/agent/v1/retention-verifications/claim", async (HttpContext context, CancellationToken token) =>
    {
        var identity=await FindAgent(context,token);
        if(identity is null)return Results.Unauthorized();
        if(config["ESC_PANEL_LAB_RETENTION_VERIFY"]!="DISPOSABLE_VM_ONLY")return Results.NoContent();
        var lease=await retentionVerificationLeases!.TryClaimAuthenticatedAsync(identity,token);
        return lease is null?Results.NoContent():Results.Ok(lease);
    });
    app.MapPost("/agent/v1/retention-verifications/{verificationId:guid}/renew", async (Guid verificationId, RetentionVerificationRenewal request, HttpContext context, CancellationToken token) =>
    {
        var identity=await FindAgent(context,token);
        if(identity is null)return Results.Unauthorized();
        if(config["ESC_PANEL_LAB_RETENTION_VERIFY"]!="DISPOSABLE_VM_ONLY")return Results.Conflict();
        var expires=await retentionVerificationLeases!.RenewAuthenticatedAsync(identity,verificationId,request.LeaseToken,token);
        context.Response.Headers.CacheControl="no-store";
        return expires is null?Results.Conflict():Results.Ok(new { expiresUtc=expires.Value });
    });
    app.MapPost("/agent/v1/retention-verifications/{verificationId:guid}/complete", async (Guid verificationId, RetentionVerificationCompletion request, HttpContext context, CancellationToken token) =>
    {
        var identity=await FindAgent(context,token);
        if(identity is null)return Results.Unauthorized();
        if(config["ESC_PANEL_LAB_RETENTION_VERIFY"]!="DISPOSABLE_VM_ONLY")return Results.Conflict();
        return await retentionVerificationLeases!.CompleteAuthenticatedAsync(identity,verificationId,request.LeaseToken,request.Verified,request.EvidenceSha256,token)
            ?Results.NoContent():Results.Conflict();
    });
    app.MapPost("/agent/v1/subscription-purge/claim", async (HttpContext context, CancellationToken token) =>
    {
        if (subscriptionPurge is null) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await subscriptionPurge.TryClaimAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/subscription-purge/{operationId:guid}/complete", async (Guid operationId, AgentSubscriptionPurgeCompletion request, HttpContext context, CancellationToken token) =>
    {
        if (subscriptionPurge is null) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        return await subscriptionPurge.CompleteAuthenticatedAsync(identity, operationId, request.LeaseToken, request.Success, request.Items, token) ? Results.NoContent() : Results.Conflict();
    });
    app.MapPost("/agent/v1/website-operations/claim", async (HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await websiteOperationLeases!.TryClaimAuthenticatedAsync(identity, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/website-operations/{operationId:guid}/task-runs", async (Guid operationId, AgentTaskReport request, HttpContext context, CancellationToken token) =>
    {
        if (!taskManager) return Results.NotFound();
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var states = (request.Tasks ?? []).Select(t => new AgentTaskState(t.TaskId, t.LastRunUtc, t.ExitCode, t.Running)).ToList();
        var notices = await taskReports!.RecordAsync(identity, operationId, request.LeaseToken, states, token);
        if (notices is null) return Results.Conflict();
        foreach (var notice in notices)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var (effective, _) = await EffectiveMailAsync(cts.Token);
                if (effective is null) { app.Logger.LogWarning("Scheduled task failed but no mail settings are configured."); break; }
                var mail = ScheduledTaskRules.FailureMail(notice.TaskName, notice.Hostname, notice.ExitCode, notice.RunUtc);
                await mailSender.SendAsync(effective, notice.Email, mail.Subject, mail.Text, mail.Html, cts.Token);
            }
            catch (Exception ex) { app.Logger.LogWarning("Scheduled task failure mail failed ({Type}).", ex.GetType().Name); }
        }
        return Results.Ok(new { recorded = states.Count });
    });
    app.MapPost("/agent/v1/website-operations/{operationId:guid}/complete", async (Guid operationId, AgentCompletion request, HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        if (request.VerifiedSuccess && !productionAgentExecution && config["ESC_PANEL_LAB_IIS_SUCCESS"] != "DISPOSABLE_VM_ONLY") return Results.Conflict();
        return await websiteOperationLeases!.CompleteAuthenticatedAsync(identity, operationId, request.LeaseToken, request.VerifiedSuccess, token)
            ? Results.Ok(new { state = request.VerifiedSuccess ? "succeeded" : "needsAttention" }) : Results.Conflict();
    });
    app.MapPost("/agent/v1/jobs/{jobId:guid}/complete", async (Guid jobId, AgentCompletion request, HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        // Success is only enabled for an explicit local, disposable-VM lab.
        if (request.VerifiedSuccess && !productionAgentExecution && config["ESC_PANEL_LAB_IIS_SUCCESS"] != "DISPOSABLE_VM_ONLY") return Results.Conflict();
        return await leases!.CompleteAuthenticatedAsync(identity, jobId, request.LeaseToken, request.VerifiedSuccess, token)
            ? Results.Ok(new { state = request.VerifiedSuccess ? "succeeded" : "needsAttention" }) : Results.Conflict();
    });
}
if (experimentalAuth && githubDeployments is not null)
{
    app.MapPost("/api/v1/github/deploy/{siteId:guid}", async (Guid siteId, GithubDeployRequest request, HttpContext context, CancellationToken token) =>
    {
        var authorization=context.Request.Headers.Authorization.ToString();
        var trigger=authorization.StartsWith("Bearer escg_",StringComparison.Ordinal)?authorization[7..]:null;
        var idempotency=context.Request.Headers["Idempotency-Key"].ToString();
        try
        {
            var result=await githubDeployments.QueueExternalAsync(siteId,trigger,request.CommitSha,idempotency,token);
            if(result is null)return Results.Unauthorized();
            return Results.Json(new{jobId=result.JobId,state=result.State,existing=result.Existing},statusCode:result.Existing?StatusCodes.Status200OK:StatusCodes.Status202Accepted);
        }
        catch(GithubDeployConflictException){return Results.Conflict(new{code="github_deploy_conflict"});}
    }).RequireRateLimiting("partner-api");
}

if (experimentalAuth && partnerApi is not null)
{
    app.MapGet("/partner/v1/me", async (HttpContext context, CancellationToken token) =>
    {
        var principal=await PartnerPrincipal(context,token);return principal is null?Results.Unauthorized():Results.Ok(new{clientId=principal.ClientId,tenantId=principal.TenantId,name=principal.ClientName,scopes=principal.Scopes});
    }).RequireRateLimiting("partner-api");

    app.MapGet("/partner/v1/subscriptions", async (HttpContext context, CancellationToken token) =>
    {
        var principal=await PartnerPrincipal(context,token);if(principal is null)return Results.Unauthorized();
        try{return Results.Ok(await partnerApi.ListSubscriptionsAsync(principal,token));}
        catch(PartnerScopeException){return Results.StatusCode(StatusCodes.Status403Forbidden);}
    }).RequireRateLimiting("partner-api");

    app.MapGet("/partner/v1/websites", async (HttpContext context, CancellationToken token) =>
    {
        var principal=await PartnerPrincipal(context,token);if(principal is null)return Results.Unauthorized();
        try{return Results.Ok(await partnerApi.ListWebsitesAsync(principal,token));}
        catch(PartnerScopeException){return Results.StatusCode(StatusCodes.Status403Forbidden);}
    }).RequireRateLimiting("partner-api");

    app.MapPost("/partner/v1/websites", async (PartnerWebsiteCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var principal=await PartnerPrincipal(context,token);if(principal is null)return Results.Unauthorized();
        try
        {
            MariaDbPartnerApiStore.RequireScope(principal,"hosting.write");
            var suppliedKey=context.Request.Headers["Idempotency-Key"].ToString();
            if(string.IsNullOrWhiteSpace(suppliedKey)||suppliedKey.Length>128||suppliedKey.Any(char.IsControl))return Results.BadRequest(new{code="idempotency_key_required"});
            var hash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(suppliedKey)));
            var idempotency="p-"+principal.ClientId.ToString("N")+"-"+hash;
            var queue=new QueueSiteRequest(principal.TenantId,"partner-"+principal.ClientId.ToString("N"),request.ServerId??"","windows",idempotency,new SiteRequest(request.Name,request.Hostname,request.Port),request.SubscriptionId);
            var created=await jobs!.EnqueuePartnerWebsiteAsync(queue,token);
            return Results.Json(new{siteId=created.JobId,jobId=created.JobId,existing=created.Existing},statusCode:created.Existing?StatusCodes.Status200OK:StatusCodes.Status202Accepted);
        }
        catch(PartnerScopeException){return Results.StatusCode(StatusCodes.Status403Forbidden);}
        catch(SubscriptionUnavailableException){return Results.Conflict(new{code="subscription_unavailable"});}
        catch(SubscriptionQuotaExceededException){return Results.Conflict(new{code="subscription_quota_exceeded"});}
        catch(SubscriptionServerConflictException){return Results.Conflict(new{code="subscription_server_conflict"});}
        catch(ServerNotAssignedException){return Results.Conflict(new{code="server_not_assigned"});}
        catch(WebsiteConflictException){return Results.Conflict(new{code="website_conflict"});}
        catch(IdempotencyConflictException){return Results.Conflict(new{code="idempotency_conflict"});}
        catch(ArgumentException){return Results.BadRequest();}
    }).RequireRateLimiting("partner-api");
}

var configuredMemberWebhookKey = memberWebhookKey;
if (experimentalAuth && configuredMemberWebhookKey is not null && memberIntegration is not null)
{
    app.MapPost("/api/v1/integrations/member/services/sync", async (HttpContext context, CancellationToken token) =>
    {
        context.Response.Headers.CacheControl = "no-store";
        var timestampText=context.Request.Headers["X-ESC-Member-Timestamp"].ToString();
        var signatureText=context.Request.Headers["X-ESC-Member-Signature"].ToString();
        if(!long.TryParse(timestampText,out var unixSeconds)||signatureText.Length!=64||!signatureText.All(char.IsAsciiHexDigit))
            return Results.Unauthorized();
        DateTimeOffset timestamp;
        try{timestamp=DateTimeOffset.FromUnixTimeSeconds(unixSeconds);}catch(ArgumentOutOfRangeException){return Results.Unauthorized();}
        if(Math.Abs((DateTimeOffset.UtcNow-timestamp).TotalMinutes)>5)return Results.Unauthorized();

        byte[] body;
        await using(var memory=new MemoryStream())
        {
            await context.Request.Body.CopyToAsync(memory,token);
            if(memory.Length is <=0 or >65536)return Results.BadRequest();
            body=memory.ToArray();
        }
        byte[] supplied;
        try{supplied=Convert.FromHexString(signatureText);}catch(FormatException){return Results.Unauthorized();}
        var timestampBytes=Encoding.ASCII.GetBytes(timestampText+"\n");
        var canonical=new byte[timestampBytes.Length+body.Length];
        Buffer.BlockCopy(timestampBytes,0,canonical,0,timestampBytes.Length);
        Buffer.BlockCopy(body,0,canonical,timestampBytes.Length,body.Length);
        var expectedSignature=HMACSHA256.HashData(configuredMemberWebhookKey,canonical);
        var signatureOk=supplied.Length==expectedSignature.Length&&CryptographicOperations.FixedTimeEquals(supplied,expectedSignature);
        CryptographicOperations.ZeroMemory(supplied);CryptographicOperations.ZeroMemory(expectedSignature);CryptographicOperations.ZeroMemory(canonical);
        if(!signatureOk){CryptographicOperations.ZeroMemory(body);return Results.Unauthorized();}

        MemberServiceSyncRequest? request;
        try{request=System.Text.Json.JsonSerializer.Deserialize<MemberServiceSyncRequest>(body,new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));}
        catch(System.Text.Json.JsonException){CryptographicOperations.ZeroMemory(body);return Results.BadRequest();}
        var requestHash=SHA256.HashData(body);CryptographicOperations.ZeroMemory(body);
        if(request is null){CryptographicOperations.ZeroMemory(requestHash);return Results.BadRequest();}
        try
        {
            var sync=new MemberServiceSync(request.EventId??"",request.ServiceId??"",request.ProductId??"",request.TenantId??"",request.DisplayName??"",request.State??"",request.ServerId,request.SiteName,request.Hostname,request.Port);
            var result=await memberIntegration.SyncServiceAsync(sync,requestHash,token);
            if(result is null)return Results.Conflict(new{code="member_mapping_or_tenant_unavailable"});

            Guid? siteId=null;Guid? jobId=null;bool? existingJob=null;
            if(result.Status=="active"&&!string.IsNullOrWhiteSpace(request.ServerId)&&!string.IsNullOrWhiteSpace(request.SiteName)&&!string.IsNullOrWhiteSpace(request.Hostname))
            {
                var idempotencyHash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.ServiceId??"")));
                var queue=new QueueSiteRequest(request.TenantId??"","member.esc.vn",request.ServerId!,"windows","member-"+idempotencyHash,new SiteRequest(request.SiteName,request.Hostname,request.Port),result.SubscriptionId);
                var created=await jobs!.EnqueueMemberWebsiteAsync(queue,token);
                siteId=created.JobId;jobId=created.JobId;existingJob=created.Existing;
            }
            return Results.Ok(new{subscriptionId=result.SubscriptionId,status=result.Status,existingEvent=result.ExistingEvent,siteId,jobId,existingJob});
        }
        catch(MemberEventConflictException){return Results.Conflict(new{code="member_event_conflict"});}
        catch(SubscriptionUnavailableException){return Results.Conflict(new{code="subscription_unavailable"});}
        catch(SubscriptionQuotaExceededException){return Results.Conflict(new{code="subscription_quota_exceeded"});}
        catch(ServerNotAssignedException){return Results.Conflict(new{code="server_not_assigned"});}
        catch(WebsiteConflictException){return Results.Conflict(new{code="website_conflict"});}
        catch(IdempotencyConflictException){return Results.Conflict(new{code="idempotency_conflict"});}
        catch(AuthorizationRevokedException){return Results.StatusCode(StatusCodes.Status403Forbidden);}
        catch(InvalidOperationException){return Results.Conflict(new{code="member_sync_busy"});}
        catch(ArgumentException){return Results.BadRequest();}
        finally{CryptographicOperations.ZeroMemory(requestHash);}
    });
}

if (agentMtls && config["ESC_PANEL_LAB_STDIN_SHUTDOWN"] == "1")
    _ = Task.Run(async () => { await Console.In.ReadLineAsync(); app.Lifetime.StopApplication(); });
if (labFirewallEnabled)
{
    var firewallDb = PanelSecretSource.Read(config, "ESC_PANEL_DATABASE")!;
    WebsiteFirewallEndpoints.Map(app, new MariaDbWebsiteFirewallStore(firewallDb), ActiveSession, FindAgent);
}
app.Run();
object UploadView(FileUploadSession upload, bool includeTicket = false) => new
{
    ticket = includeTicket ? upload.Ticket : null,
    uploadId = upload.UploadId, relativePath = upload.RelativePath, sizeBytes = upload.SizeBytes, chunkBytes = upload.ChunkBytes,
    chunkCount = upload.ChunkCount, state = upload.State, expiresUtc = upload.ExpiresUtc, receivedChunks = upload.ReceivedChunks, operationId = upload.OperationId
};
// Frees staged bytes of aborted, abandoned and finished uploads. Best effort: a failure only delays cleanup.
async Task SweepUploadsAsync()
{
    if (uploadStaging is null || siteServices is null || !await uploadSweepLock.WaitAsync(0)) return;
    try
    {
        var releasable = await siteServices.ListReleasableUploadsAsync(50);
        foreach (var id in releasable) uploadStaging.Delete(id);
        await siteServices.ForgetUploadsAsync(releasable);
    }
    catch (Exception ex) when (ex is MySqlException or IOException or InvalidOperationException) { }
    finally { uploadSweepLock.Release(); }
}
// Chunk, status, complete and cancel calls use the per-upload ticket so a 10 minute sign-in session cannot cut a long upload short.
async Task<UploadActor?> UploadCaller(HttpContext context, string tenantId, Guid siteId, Guid uploadId, CancellationToken token)
{
    var ticket = context.Request.Headers["X-Upload-Ticket"].ToString();
    if (ticket.Length > 0) return await siteServices!.ResolveUploadTicketAsync(tenantId, siteId, uploadId, ticket, token);
    var session = await ActiveSession(context, token);
    return session is null ? null : new UploadActor(session.AccountId, session.SessionId);
}
bool SameOrigin(HttpContext context) =>
    signInHost is not null && string.Equals(context.Request.Headers.Origin.ToString(), "https://" + signInHost, StringComparison.OrdinalIgnoreCase);
CookieOptions DeviceCookieOptions(TimeSpan? maxAge) =>
    new() { Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Strict, MaxAge = maxAge };
// Environment override, then the admin-edited row, then the alert SMTP variables (reuse of the existing sender setup).
static List<Guid> ParseIds(string[]? ids) => (ids ?? []).Take(NoticeEmail.MaxRecipients + 1).Select(i => Guid.TryParse(i, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList();
async Task<(MailSettings? Settings, string Source)> EffectiveMailAsync(CancellationToken token)
{
    var host = config["ESC_PANEL_SMTP_HOST"];
    if (!string.IsNullOrWhiteSpace(host))
    {
        var env = new MailSettings(host.Trim(), int.TryParse(config["ESC_PANEL_SMTP_PORT"], out var p) ? p : 587, (config["ESC_PANEL_SMTP_TLS"] ?? "starttls").Trim().ToLowerInvariant(),
            config["ESC_PANEL_SMTP_USER"], PanelSecretSource.Read(config, "ESC_PANEL_SMTP_PASSWORD"), config["ESC_PANEL_SMTP_FROM"] ?? "", config["ESC_PANEL_SMTP_FROM_NAME"]);
        return env.Validate() is null ? (env, "env") : (null, "env_invalid");
    }
    if (mailSettings is not null && await mailSettings.LoadForSendAsync(token) is { } stored) return (stored, "db");
    var alertHost = config["ESC_PANEL_ALERT_SMTP_HOST"];
    if (!string.IsNullOrWhiteSpace(alertHost) && !string.IsNullOrWhiteSpace(config["ESC_PANEL_ALERT_FROM"]))
    {
        var alert = new MailSettings(alertHost.Trim(), int.TryParse(config["ESC_PANEL_ALERT_SMTP_PORT"], out var ap) ? ap : 587, "starttls", config["ESC_PANEL_ALERT_SMTP_USER"], PanelSecretSource.Read(config, "ESC_PANEL_ALERT_SMTP_PASSWORD"), config["ESC_PANEL_ALERT_FROM"]!, null);
        if (alert.Validate() is null) return (alert, "alert");
    }
    return (null, "none");
}
// Returns true when at least one mail was handed to the SMTP server. Never throws; failures are logged without addresses.
async Task<bool> SendResetLinksAsync(string? identifier, bool ignoreHourlyCap, Guid? requestedBy)
{
    try
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var (effective, _) = await EffectiveMailAsync(cts.Token);
        if (effective is null || signInHost is null)
        {
            app.Logger.LogWarning("Password reset requested but no mail settings or {Setting} are configured.", "ESC_PANEL_SIGNIN_HTTPS_HOST");
            return false;
        }
        var links = await passwordResets!.IssueAsync(identifier, ignoreHourlyCap, cts.Token);
        var delivered = false;
        foreach (var link in links)
        {
            var url = PasswordResetEmail.Link(signInHost, link.Token);
            if (url is null) continue;
            var message = PasswordResetEmail.Build(url, link.Username, (int)MariaDbPasswordResetStore.Lifetime.TotalMinutes);
            await mailSender.SendAsync(effective, link.Email, message.Subject, message.Text, message.Html, cts.Token);
            delivered = true;
            await audit!.AppendAsync(new AuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, (requestedBy ?? link.AccountId).ToString("D"), "auth.password.reset_mail", link.AccountId.ToString("D"), "success", Guid.NewGuid()), cts.Token);
        }
        return delivered;
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning("Password reset mail failed ({Type}).", ex.GetType().Name);
        return false;
    }
}
object SessionResponse(IssuedSession issued, Guid accountId, DateTimeOffset? deviceUntil, bool mustChangePassword = false) => new
{
    mustChangePassword,
    accessToken = issued.AccessToken,
    expiresIn = (int)Math.Max(0, (issued.ExpiresUtc - DateTime.UtcNow).TotalSeconds),
    expiresUtc = issued.ExpiresUtc,
    maxExpiresUtc = issued.TokenExpiresUtc,
    deviceUntil
};
Task<ValidatedSession?> ActiveSession(HttpContext context, CancellationToken token) => ActiveSessionCore(context, token, false);
async Task<ValidatedSession?> ActiveSessionCore(HttpContext context, CancellationToken token, bool allowPasswordChange)
{
    var authorization = context.Request.Headers.Authorization.ToString();
    var session = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? tokens!.ValidateSession(authorization[7..]) : null;
    return session is not null && await sessions!.IsActiveAsync(session.AccountId, session.SessionId, session.ImpersonatorId is not null, allowPasswordChange, token) ? session : null;
}
async Task<PartnerApiPrincipal?> PartnerPrincipal(HttpContext context,CancellationToken token)
{
    var authorization=context.Request.Headers.Authorization.ToString();
    if(!authorization.StartsWith("Bearer escp_",StringComparison.Ordinal))return null;
    return await partnerApi!.AuthenticateAsync(authorization[7..],token);
}
async Task<AgentIdentity?> FindAgent(HttpContext context, CancellationToken token)
{
    if (!context.Request.IsHttps || context.Connection.LocalPort != 18576) return null;
    var cert = await context.Connection.GetClientCertificateAsync(token);
    if (cert is null) return null;
    var pin = Convert.ToHexString(SHA256.HashData(cert.RawData));
    var root = app.Services.GetRequiredService<LabCertificates>().Root;
    if (!AgentCertificateValidator.Validate(cert, root, pin, DateTimeOffset.UtcNow, remoteAgentLab || productionAgentMtls))
    {
        await LogDecision("anonymous", "agent.auth", "denied", token);
        return null;
    }
    var identity = await agents!.FindByCertificateAsync(pin, token);
    if (identity is null) await LogDecision("anonymous", "agent.auth", "denied", token);
    return identity;
}
async Task LogDecision(string actor, string action, string outcome, CancellationToken token, string? target = null) => await audit!.AppendAsync(new AuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, actor, action, target, outcome, Guid.NewGuid()), token);
// Audit row for a request made through a "log in as" session: actor = the administrator, target = the account acted as.
async Task LoginAsAudit(Guid admin, string target, string method, string path, string outcome, CancellationToken token)
{
    var text = new string(("loginas." + method.ToUpperInvariant() + " " + path).Where(c => !char.IsControl(c)).ToArray());
    await audit!.AppendAsync(new AuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, admin.ToString("D"), text.Length > 96 ? text[..96] : text, target, outcome, Guid.NewGuid()), token);
}
static IResult ServerStateResponse(AccountStateResult result) => result switch
{
    AccountStateResult.Success => Results.NoContent(),
    AccountStateResult.Forbidden => Results.StatusCode(StatusCodes.Status403Forbidden),
    AccountStateResult.NotFound => Results.NotFound(),
    _ => Results.Conflict()
};
static bool PrivateIpv4(IPAddress ip)
{
    if (ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) return false;
    var b = ip.GetAddressBytes();
    return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168);
}
static bool TryAccountRole(string? value, out PanelRole role) =>
    Enum.TryParse(value, false, out role) && Enum.IsDefined(role) && string.Equals(value, role.ToString(), StringComparison.Ordinal);
static bool TryCustomerOwner(string? value, out Guid? owner)
{
    owner = null;
    if (value == "admin") return true;
    if (!Guid.TryParseExact(value, "D", out var id) || id == Guid.Empty) return false;
    owner = id;
    return true;
}
static bool KeyMatches(string expected, string actual) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(actual)));
public sealed class LabCertificates(X509Certificate2 root, X509Certificate2 server) : IDisposable
{
    public X509Certificate2 Root => root;
    public void Dispose() { server.Dispose(); root.Dispose(); }
}
public record DatabaseEngineRequest(string? Engine, string? Version, bool Enabled);
public record ServerRuntimeRequest(string? Kind, string? Version, bool Enabled);
public record ServerCertificateRequest(string? CertificateBase64);
public record WindowsServerCreateRequest(string? ServerId);
public record TenantCreateRequest(string? TenantId, string? DisplayName);
public record TenantMembershipRequest(bool? Assigned);
public record CustomerMoveRequest(List<Guid>? AccountIds, string? OwnerId, string? Plan);
public record CustomerConvertRequest(List<Guid>? AccountIds, string? Plan);
public record AccountStateRequest(bool? Enabled);
public sealed record ServiceCommandRequest(string? Service,string? Action,string? Confirm,string? Reason);
public sealed record AgentServiceCommandCompletion(Guid LeaseToken,bool Success,string? ResultState,string? ErrorCode);
public record AccountCreateRequest(string? Username, string? Password, string? Role);
public record AccountRoleRequest(string? Role);
public record AgentExportFailure(Guid OperationId, Guid LeaseToken, string? ErrorCode);
public record AgentRetentionCompletion(Guid LeaseToken, bool Success, string? ErrorCode);
public record AgentRestoreCompletion(Guid LeaseToken, bool Success, string? ErrorCode);
public record AgentBackupItemResult(Guid ItemId, string? Kind, Guid? DatabaseId, string? Engine, ulong SizeBytes, string? Sha256, string? StorageKey, string? State, string? ErrorCode);
public record AgentBackupCompletion(Guid LeaseToken, bool Success, ulong TotalSizeBytes, string? ManifestSha256, string? ErrorCode, IReadOnlyList<AgentBackupItemResult>? Items);
public record AgentDatabaseCredential(Guid LeaseToken, Guid DatabaseId, string? Password);
public record AgentDatabaseUserCredential(Guid LeaseToken, Guid UserId, string? Password);
public record AgentDatabaseCompletion(Guid LeaseToken, bool VerifiedSuccess, string? ErrorCode);
public record AgentTransferCredential(Guid OperationId, Guid LeaseToken, string? Password);
public record UploadStartRequest(string? RelativePath, long SizeBytes);
public record AgentLeaseRenewal(Guid LeaseToken);
public record AgentFileCompletion(Guid LeaseToken, bool Success, string? ResultBase64, string? ErrorCode);
public record SslUploadRequest(string? PfxBase64, string? PfxPassword, string? CertificatePem, string? PrivateKeyPem, string? ChainPem);
public record SubUserCreateRequest(string? Username, string? Password, string? AccessLevel);
public record SubUserUpdateRequest(string? AccessLevel, bool? Enabled, string? NewPassword);
public record AgentSslComplete(Guid LeaseToken, string? CertificateSha256, DateTime NotAfterUtc);
public record AgentSslFailure(Guid LeaseToken, string? ErrorCode);
public record AgentCompletion(Guid LeaseToken, bool VerifiedSuccess);
public record AgentSubscriptionPurgeCompletion(Guid LeaseToken, bool Success, IReadOnlyList<Esc.Panel.Core.PurgeItemReport>? Items);
public record ForgotPasswordRequest(string? Identifier);
public record ResetTokenRequest(string? Token);
public record ResetConfirmRequest(string? Token, string? TotpCode, string? NewPassword);
public record MailSettingsRequest(string? Host, int? Port, string? TlsMode, string? Username, string? Password, string? FromAddress, string? FromName);
public record MailTestRequest(string? To);
public record ChangePasswordRequest(string? CurrentPassword, string? NewPassword);
public record TemporaryPasswordRequest(string? TotpCode, string? AdminPassword, bool? EnableAccount);
public record PasswordResetRequest(string? Username, string? RecoveryCode, string? TotpCode, string? NewPassword);
public record LoginAsRequest(Guid? TargetAccountId, string? TotpCode = null, string? AdminPassword = null);
public record LoginRequest(string? Username, string? Password, string? TotpCode = null, string? RecoveryCode = null, bool RememberBrowser = false);
public record MfaEnrollmentRequest(string? Username, string? Password, string? TotpCode = null);
public record AgentGithubDeployCompletion(Guid LeaseToken,bool Success,string? CommitSha,string? ErrorCode);
public record GithubDeploymentRequest(string? Owner,string? Repository,string? Branch,bool Enabled,bool RotateTrigger);
public record GithubDeployRequest(string? CommitSha);
public record HostingMigrationRequest(string? SourceTenantId,Guid SourceSiteId,Guid SourceBackupId,Guid TargetSubscriptionId,string? TargetServerId,string? TargetSiteName,string? TargetHostname,int TargetPort=80);
public record PartnerApiClientCreateRequest(string? TenantId,string? Name,IReadOnlyList<string>? Scopes,DateTime? ExpiresUtc);
public record PartnerApiClientStateRequest(bool Enabled);
public record PartnerWebsiteCreateRequest(Guid SubscriptionId,string? ServerId,string? Name,string? Hostname,int Port=80);
public record MemberProductMapRequest(string? ProductId, Guid PlanId, bool Enabled);
public record MemberServiceSyncRequest(string? EventId,string? ServiceId,string? ProductId,string? TenantId,string? DisplayName,string? State,string? ServerId,string? SiteName,string? Hostname,int Port=80);
public sealed record ServicePlanRequest(string? PlanCode,string? DisplayName,bool Enabled,int MaxWebsites,int MaxDomainsPerSite,int MaxDatabasesPerSite,int MaxBackupSetsPerSite,int MaxScheduledTasksPerSite,int MaxTransferAccountsPerSite,int DiskQuotaMb,int BandwidthQuotaMbMonth,int DatabaseQuotaMb,int BackupRetentionDays,int CpuLimitPercent,int PrivateMemoryMb,bool AllowPhp,bool AllowAspnet,bool AllowSsl)
{
    public ServicePlanLimits ToLimits()=>new(MaxWebsites,MaxDomainsPerSite,MaxDatabasesPerSite,MaxBackupSetsPerSite,MaxScheduledTasksPerSite,MaxTransferAccountsPerSite,DiskQuotaMb,BandwidthQuotaMbMonth,DatabaseQuotaMb,BackupRetentionDays,CpuLimitPercent,PrivateMemoryMb,AllowPhp,AllowAspnet,AllowSsl);
}
public record SubscriptionCreateRequest(Guid PlanId,string? DisplayName,string? ExternalSource,string? ExternalServiceId,DateTime? EndsUtc);
public record SubscriptionStatusRequest(string? Status);
public record ResellerPlanRequest(Guid? PlanId, bool DryRun = false, bool ConfirmOveruse = false);
public sealed record ResellerPlanBody(string? PlanCode, string? DisplayName, bool? Enabled, ResellerPlanLimits? Limits, string? OverusePolicy, ResellerPlanPermissions? Permissions);
public record SubscriptionOwnerRequest(string? TenantId, bool? Confirm);
public record PleskImportRequest(string? Host,int? Port,bool? Https,string? ApiKey,bool? Confirm);
public record PleskRollbackRequest(bool? Confirm);
public record NoticeAudienceRequest(bool? All,string[]? AccountIds);
public record NoticeSendRequest(bool? All,string[]? AccountIds,string? Subject,string? Body,int? ExpectedCount,string? TotpCode);
public record ResellerRemovalRequest(bool? Confirm,string? ConfirmUsername,string? TotpCode);
public record SubscriptionRemoveRequest(List<Guid>? SubscriptionIds,bool? Confirm);
public record SubscriptionPlanChangeRequest(Guid PlanId,List<Guid>? SubscriptionIds,bool DryRun=false);
public record BackupStorageRequest(string? Provider, string? Endpoint, string? Region, string? Bucket, string? Prefix, bool Enabled);
public record BackupScheduleRequest(string? Scope, string? Cadence, int? DayOfWeek, string? TimeUtc, int RetentionDays, bool Enabled, int? KeepCount = null);
public record BackupRestoreRequest(bool Confirm, bool SafetySnapshot = true, string? Components = null);
public record BackupDeleteRequest(bool Confirm);
public record BackupCreateRequest(string? Scope, int RetentionDays);
public record DatabaseCreateRequest(string? Engine, int QuotaMb);
public record DatabaseUserCreateRequest(string? Label, string? Engine, List<DatabaseUserGrantRequest>? Grants);
public record DatabaseUserGrantsRequest(List<DatabaseUserGrantRequest>? Grants);
public record WebLogRequest(string? Name, string? Range);
public record FileOperationRequest(string? Kind, string? RelativePath, string? DestinationPath, string? ContentBase64);
public record FtpAccountRequest(string? LoginName, string? HomeDir, string? Permission, bool Enabled);
public record FtpAccountUpdateRequest(string? HomeDir, string? Permission);
public record FtpBulkRequest(string? Action, List<Guid>? AccessIds);
public record TransferAccessRequest(string? Protocol, string? LoginName, string? SshPublicKey, int? ListenPort, bool Enabled);
public record ProtectedDirRequest(string? Path, string? Realm);
public record ProtectedDirUserRequest(string? LoginName, string? Password);
public record HttpRuleRequest(string? Kind, string? SourcePath, string? TargetValue, int? StatusCode);
public record ScheduledTaskRequest(string? Name, string? ActionKind, string? ActionValue, string? ScheduleKind, string? ScheduleValue, bool Enabled, bool NotifyOnFailure = false, string? NotifyEmail = null);
public record AgentTaskReportItem(Guid TaskId, DateTime? LastRunUtc, int? ExitCode, bool Running);
public record AgentTaskReport(Guid LeaseToken, List<AgentTaskReportItem>? Tasks);
public record AutomaticSslRequest(bool Enabled);
public record WebsiteHostingSettingsRequest(string? DocumentRoot, string? RuntimeKind, string? RuntimeVersion, int CpuLimitPercent, int PrivateMemoryMb);
public record WebsiteOperationRequest(string? Kind);
public record DomainReserveRequest(string? Hostname, string? Kind);
public record SiteCreateRequest(string? ServerId, string? Platform, string? Name, string? Hostname, int Port, Guid? SubscriptionId);
public partial class Program;

internal sealed record RetentionConfirmation(string? Confirmation);

internal sealed record RetentionVerificationCompletion(Guid LeaseToken,bool Verified,string? EvidenceSha256);

internal sealed record RetentionVerificationRenewal(Guid LeaseToken);

internal sealed record ServerPlacementPolicyRequest(string? Group,bool? Maintenance,int? MaxSites,ulong? MinFreeDiskBytes,int? MaxCpuPercent,int? MaxMemoryPercent);

internal sealed record MigrationVerificationRequest(string? Note);
internal sealed record AddonRequest(string? AddonCode, string? DisplayName, bool? Enabled, int ExtraWebsites, int ExtraDomainsPerSite, int ExtraDatabasesPerSite, int ExtraBackupSetsPerSite,
    int ExtraScheduledTasksPerSite, int ExtraTransferAccountsPerSite, long ExtraDiskMb, long ExtraBandwidthMbMonth, long ExtraDatabaseMb, bool GrantPhp, bool GrantAspnet, bool GrantSsl);
internal sealed record SubscriptionAddonItem(Guid AddonId, int Quantity);
internal sealed record SubscriptionAddonsRequest(List<SubscriptionAddonItem>? Items);
