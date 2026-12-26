using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Identity;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Esc.Panel.Data;
using Esc.Panel.Core;
SessionPolicyTests.Run();
SubscriptionPurgeTests.Run();
LoginAsTests.Run();
MfaPolicyTests.Run();
WebLogTests.Run();
PleskImportTests.Run();
ServerServiceTests.Run();
AdminIpAllowlistTests.Run();
DnsCheckTests.Run();
BackupDiskPolicyTests.Run();
AcmeDirectoryTests.Run();
SslHealthTests.Run();
SubUserPolicyTests.Run();
DnsHintsTests.Run();
CertificateUploadTests.Run();
FtpAccountPolicyTests.Run();
ProtectedDirectoryPolicyTests.Run();
DatabaseUserPolicyTests.Run();
if(!AgentRemoteAccess.Allowed("POST","/agent/v1/telemetry",false)||AgentRemoteAccess.Allowed("POST","/agent/v1/jobs/claim",false)||!AgentRemoteAccess.Allowed("POST","/agent/v1/jobs/claim",true))throw new Exception("Remote execution gate failed.");
foreach(var unsafePath in new[]{"/api/v1/admin/servers","/agent/v1/../api","/agent/v1/%2e%2e/api","/agent/v1//jobs","/agent/v1/backup-retention/claim"})
    if(AgentRemoteAccess.Allowed("POST",unsafePath,true))throw new Exception("Unsafe remote route accepted.");
Console.WriteLine("PASS remote management opt-in, route isolation and cleanup denial");
var fileSha=new string('A',64);
var retainedFiles=new[]{new FileContentEvidence("public/index.html",5,fileSha),new FileContentEvidence("private/config",1,fileSha)};
var backupFiles=new[]{new FileContentEvidence("index.html",5,fileSha)};
if(FileManifestComparison.Compare(retainedFiles,backupFiles,"public").Length!=64)throw new Exception("Manifest evidence missing.");
void RejectFiles(IReadOnlyList<FileContentEvidence> expected)
{
    var rejected=false;try{FileManifestComparison.Compare(retainedFiles,expected,"public");}catch(ArgumentException){rejected=true;}catch(InvalidOperationException){rejected=true;}
    if(!rejected)throw new Exception("Unsafe or mismatched manifest accepted.");
}
RejectFiles(new[]{new FileContentEvidence("index.html",6,fileSha)});
RejectFiles(new[]{new FileContentEvidence("index.html",5,new string('B',64))});
RejectFiles(Array.Empty<FileContentEvidence>());
RejectFiles(new[]{new FileContentEvidence("../index.html",5,fileSha)});
RejectFiles(new[]{new FileContentEvidence("index.html",5,fileSha),new FileContentEvidence("INDEX.HTML",5,fileSha)});
Console.WriteLine("PASS retained/backup comparison: content, count, traversal and Windows case collisions");
var healthNow=DateTimeOffset.UtcNow;
var healthy=new AgentTelemetry(new("lab",healthNow,30,new(1000,700),new[]{new DiskSnapshot("C",1000,500)}),new[]{new ServiceSnapshot("W3SVC","running"),new ServiceSnapshot("WAS","running")});
var healthLimits=new PlacementLimits(false,2,500,80,80);
void AssertHealth(string reason,AgentTelemetry? value,DateTimeOffset? received=null,PlacementLimits? limits=null,long count=0)
{
    var result=ServerHealth.Evaluate(true,true,received??healthNow,value,limits??healthLimits,count,healthNow);
    if(result.Eligible||!result.Reasons.Contains(reason))throw new Exception("Missing server health reason: "+reason);
}
if(!ServerHealth.Evaluate(true,true,healthNow,healthy,healthLimits,1,healthNow).Eligible)throw new Exception("Healthy capacity boundary rejected.");
AssertHealth("telemetry-stale",healthy,healthNow.AddSeconds(-121));
AssertHealth("telemetry-stale",healthy,healthNow.AddSeconds(1));
AssertHealth("maintenance",healthy,limits:healthLimits with{Maintenance=true});
AssertHealth("site-capacity",healthy,count:2);
AssertHealth("disk-low",healthy,limits:healthLimits with{MinFreeDiskBytes=501});
AssertHealth("cpu-unknown",healthy with{Host=healthy.Host with{CpuPercent=double.NaN}});
AssertHealth("memory-unknown",healthy with{Host=healthy.Host with{Memory=new(100,101)}});
AssertHealth("WAS-unavailable",healthy with{Services=new[]{new ServiceSnapshot("W3SVC","running")}});
AssertHealth("telemetry-incomplete",null);
Console.WriteLine("PASS server health freshness, capacity, maintenance and incomplete metrics");
var advanced = healthy with { Processes = new[] { new ProcessSummary(12,"w3wp",100,4.2) }, Network = new NetworkSummary(100,200,1) };
if(!AdvancedHostMetrics.IsValid(healthy) || !AdvancedHostMetrics.IsValid(advanced) ||
   AdvancedHostMetrics.IsValid(advanced with { Processes = new[] { new ProcessSummary(12,"w3wp",100,4), new ProcessSummary(12,"duplicate",100,4) } }) ||
   AdvancedHostMetrics.IsValid(advanced with { Processes = new[] { new ProcessSummary(12,"bad",100,double.NaN) } }) ||
   AdvancedHostMetrics.IsValid(advanced with { Network = new NetworkSummary(-1,200,1) }) ||
   advanced.ForTenant().Processes is not null || advanced.ForTenant().Network is not null ||
   advanced.ForHistory().Processes is not null || advanced.ForHistory().Network is null)
    throw new Exception("Advanced telemetry validation or redaction failed.");
if(AdvancedHostMetrics.CounterRate(100,300,2)!=100 || AdvancedHostMetrics.CounterRate(100,0,1)!=null || AdvancedHostMetrics.CounterRate(0,100,0)!=null ||
   AdvancedHostMetrics.IsValid(advanced with { Network = new NetworkSummary(100,200,1){ReceivedBytesPerSecond=-1} }))
    throw new Exception("Network counter rate validation failed.");
Console.WriteLine("PASS advanced telemetry validation, legacy compatibility and redaction");
var tests = new (string Name, SiteRequest Input, bool Valid)[] {
 ("normal", new("demo", "www.example.com", 80), true),
 ("minimum port", new("a", "a.b", 1), true),
 ("maximum port", new("a", "a.b", 65535), true),
 ("port zero", new("a", "a.b", 0), false),
 ("port too large", new("a", "a.b", 65536), false),
 ("path traversal name", new("../demo", "a.b", 80), false),
 ("newline name", new("demo\n", "a.b", 80), false),
 ("underscore host", new("demo", "bad_name.example", 80), false),
 ("hyphen start", new("demo", "-bad.example", 80), false),
 ("empty DNS label", new("demo", "a..example", 80), false),
 ("oversized DNS label", new("demo", new string('a',64)+".example", 80), false),
 ("null values", new(null, null, 80), false)
};
var failed = 0;
foreach (var test in tests) { var valid = SiteValidator.Validate(test.Input).Count == 0; if (valid != test.Valid) { failed++; Console.Error.WriteLine($"FAIL {test.Name}"); } else Console.WriteLine($"PASS {test.Name}"); }
var cpuTests = new (string Name, long[] T, double? Expected)[] {
 ("cpu idle", [0,0,0,100,100,0], 0), ("cpu busy", [0,0,0,0,100,0], 100),
 ("cpu mixed", [0,0,0,25,60,40], 75), ("cpu zero interval", [1,1,1,1,1,1], null),
 ("cpu invalid idle", [0,0,0,101,100,0], null), ("cpu counter reset", [5,5,5,4,6,6], null)
};
foreach (var test in cpuTests) { var t = test.T; var actual = HostMetrics.CalculateCpuPercent(t[0],t[1],t[2],t[3],t[4],t[5]); if (actual != test.Expected) { failed++; Console.Error.WriteLine($"FAIL {test.Name}"); } else Console.WriteLine($"PASS {test.Name}"); }
var assigned = new HashSet<string>(StringComparer.Ordinal) { "tenant-a" };
var admin = new AccessPrincipal("admin", PanelRole.Admin, new HashSet<string>());
var reseller = new AccessPrincipal("reseller", PanelRole.Reseller, assigned);
var customer = new AccessPrincipal("customer", PanelRole.Customer, assigned);
var aclTests = new (string Name, AccessPrincipal? Principal, PanelPermission Permission, string? Tenant, bool Expected)[] {
 ("admin server management", admin, PanelPermission.ServerManage, null, true),
 ("reseller assigned tenant", reseller, PanelPermission.TenantManage, "tenant-a", true),
 ("case mismatch denied", new AccessPrincipal("customer", PanelRole.Customer, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tenant-a" }), PanelPermission.SiteRead, "TENANT-A", false),
 ("reseller other tenant denied", reseller, PanelPermission.TenantManage, "tenant-b", false),
 ("reseller server denied", reseller, PanelPermission.ServerManage, "tenant-a", false),
 ("customer site allowed", customer, PanelPermission.SiteManage, "tenant-a", true),
 ("customer tenant management denied", customer, PanelPermission.TenantManage, "tenant-a", false),
 ("customer audit denied", customer, PanelPermission.AuditRead, "tenant-a", false),
 ("missing tenant denied", customer, PanelPermission.SiteRead, null, false),
 ("unknown permission denied", admin, (PanelPermission)999, null, false),
 ("anonymous denied", null, PanelPermission.SiteRead, "tenant-a", false)
};
foreach (var test in aclTests) { if (AccessControl.CanAccess(test.Principal, test.Permission, test.Tenant) != test.Expected) { failed++; Console.Error.WriteLine($"FAIL {test.Name}"); } else Console.WriteLine($"PASS {test.Name}"); }
var store = new MariaDbAuditStore("Server=127.0.0.1;Database=unused;User ID=unused;Password=unused");
var validEvent = new AuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, "actor", "site.create", "site-a", "success", Guid.NewGuid());
var invalidEvents = new[] { validEvent with { EventId = Guid.Empty }, validEvent with { ActorId = "" }, validEvent with { Action = "bad\nvalue" }, validEvent with { Outcome = "other" }, validEvent with { TargetId = new string('a', 129) } };
foreach (var item in invalidEvents) { try { await store.AppendAsync(item); failed++; Console.Error.WriteLine("FAIL audit rejects invalid input"); } catch (ArgumentException) { Console.WriteLine("PASS audit rejects invalid input"); } }
using var rootKey = RSA.Create(2048);
var rootReq = new CertificateRequest("CN=ESC test root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
using var root = rootReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
using var leafKey = RSA.Create(2048);
var leafReq = new CertificateRequest("CN=test agent", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
leafReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
leafReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, true));
using var leaf = leafReq.Create(root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
var pin = Convert.ToHexString(SHA256.HashData(leaf.RawData));
using var otherKey = RSA.Create(2048);
var otherReq = new CertificateRequest("CN=Other root", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
otherReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
otherReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
using var otherRoot = otherReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
using var noEkuKey = RSA.Create(2048);
var noEkuReq = new CertificateRequest("CN=no EKU", noEkuKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using var noEku = noEkuReq.Create(root, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
var noEkuPin = Convert.ToHexString(SHA256.HashData(noEku.RawData));
var certificateTests = new (string Name, bool Actual, bool Expected)[] {
 ("certificate valid", AgentCertificateValidator.Validate(leaf, root, pin, DateTimeOffset.UtcNow), true),
 ("leaf is not CA", AgentCertificateValidator.Validate(leaf, leaf, pin, DateTimeOffset.UtcNow), false),
 ("certificate wrong root", AgentCertificateValidator.Validate(leaf, otherRoot, pin, DateTimeOffset.UtcNow), false),
 ("certificate no client EKU", AgentCertificateValidator.Validate(noEku, root, noEkuPin, DateTimeOffset.UtcNow), false),
 ("certificate bad pin", AgentCertificateValidator.Validate(leaf, root, new string('0', 64), DateTimeOffset.UtcNow), false),
 ("certificate bad hex", AgentCertificateValidator.Validate(leaf, root, "nothex", DateTimeOffset.UtcNow), false),
 ("certificate missing", AgentCertificateValidator.Validate(null, root, pin, DateTimeOffset.UtcNow), false),
 ("certificate expired", AgentCertificateValidator.Validate(leaf, root, pin, DateTimeOffset.UtcNow.AddDays(2)), false)
};
foreach (var test in certificateTests) { if (test.Actual != test.Expected) { failed++; Console.Error.WriteLine($"FAIL {test.Name}"); } else Console.WriteLine($"PASS {test.Name}"); }
var credentials = new PasswordCredentials();
var passwordHash = credentials.Hash("test-password-long-enough");
var secondHash = credentials.Hash("test-password-long-enough");
var passwordChecks = new (string Name, bool Passed)[] {
 ("password verifies", credentials.Verify(passwordHash, "test-password-long-enough") != PasswordVerificationResult.Failed),
 ("password rejects wrong", credentials.Verify(passwordHash, "incorrect-password") == PasswordVerificationResult.Failed),
 ("password salts differ", passwordHash != secondHash),
 ("password malformed hash rejected", credentials.Verify("not-a-hash", "test-password-long-enough") == PasswordVerificationResult.Failed),
 ("password null rejected", credentials.Verify(null, "test-password-long-enough") == PasswordVerificationResult.Failed)
};
foreach (var check in passwordChecks) { if (!check.Passed) { failed++; Console.Error.WriteLine($"FAIL {check.Name}"); } else Console.WriteLine($"PASS {check.Name}"); }
try { credentials.Hash("short"); failed++; Console.Error.WriteLine("FAIL short password"); } catch (ArgumentException) { Console.WriteLine("PASS short password"); }
var signingKey = RandomNumberGenerator.GetBytes(32);
var tokenService = new SessionTokenService(signingKey, "esc-test", "esc-panel");
var tokenAccount = Guid.NewGuid();
var sessionToken = tokenService.Issue(tokenAccount, TimeSpan.FromMinutes(5));
var expiredToken = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken("esc-test", "esc-panel", new[] { new Claim("sub", tokenAccount.ToString("D")) }, DateTime.UtcNow.AddMinutes(-2), DateTime.UtcNow.AddMinutes(-1), new SigningCredentials(new SymmetricSecurityKey(signingKey), SecurityAlgorithms.HmacSha256)));
var tokenChecks = new (string Name, bool Passed)[] {
 ("token validates", tokenService.Validate(sessionToken) == tokenAccount),
 ("token expired rejected", tokenService.Validate(expiredToken) is null),
 ("token wrong issuer rejected", new SessionTokenService(signingKey, "other", "esc-panel").Validate(sessionToken) is null),
 ("token wrong audience rejected", new SessionTokenService(signingKey, "esc-test", "other").Validate(sessionToken) is null),
 ("token wrong key rejected", new SessionTokenService(RandomNumberGenerator.GetBytes(32), "esc-test", "esc-panel").Validate(sessionToken) is null),
 ("token malformed rejected", tokenService.Validate("not.a.jwt") is null),
 ("token missing rejected", tokenService.Validate(null) is null)
};
foreach (var check in tokenChecks) { if (!check.Passed) { failed++; Console.Error.WriteLine($"FAIL {check.Name}"); } else Console.WriteLine($"PASS {check.Name}"); }
try { tokenService.Issue(tokenAccount, TimeSpan.FromHours(25)); failed++; Console.Error.WriteLine("FAIL long session rejected"); } catch (ArgumentException) { Console.WriteLine("PASS long session rejected"); }
var trace = new List<string>();
var rolledBack = await ProvisioningWorkflow.ExecuteAsync([new FakeProvisioningStep("pool", trace), new FakeProvisioningStep("acl", trace), new FakeProvisioningStep("site", trace, "clean-fail")]);
if (rolledBack.Outcome != ProvisioningOutcome.RolledBack || string.Join(",", trace) != "apply:pool,apply:acl,apply:site,undo:acl,undo:pool") { failed++; Console.Error.WriteLine("FAIL rollback order"); } else Console.WriteLine("PASS rollback order");
trace.Clear();
var ambiguous = await ProvisioningWorkflow.ExecuteAsync([new FakeProvisioningStep("pool", trace), new FakeProvisioningStep("site", trace, "unknown-fail")]);
if (ambiguous.Outcome != ProvisioningOutcome.NeedsAttention || !trace.Contains("undo:pool")) { failed++; Console.Error.WriteLine("FAIL ambiguous operation"); } else Console.WriteLine("PASS ambiguous operation");
trace.Clear();
var undoFailure = await ProvisioningWorkflow.ExecuteAsync([new FakeProvisioningStep("pool", trace, undoFails:true), new FakeProvisioningStep("site", trace, "clean-fail")]);
if (undoFailure.Outcome != ProvisioningOutcome.NeedsAttention || !undoFailure.FailedCompensations.Contains("pool")) { failed++; Console.Error.WriteLine("FAIL failed compensation"); } else Console.WriteLine("PASS failed compensation");
trace.Clear();
var completed = await ProvisioningWorkflow.ExecuteAsync([new FakeProvisioningStep("pool", trace), new FakeProvisioningStep("site", trace)]);
if (completed.Outcome != ProvisioningOutcome.Completed || trace.Any(x => x.StartsWith("undo:"))) { failed++; Console.Error.WriteLine("FAIL successful workflow"); } else Console.WriteLine("PASS successful workflow");
trace.Clear();
var journaled = await ProvisioningWorkflow.ExecuteJournaledAsync([new FakeProvisioningStep("pool", trace)], new FakeJournal(trace));
if (journaled.Outcome != ProvisioningOutcome.Completed || string.Join(",", trace) != "journal:FakeProvisioningStep:starting,apply:pool,journal:FakeProvisioningStep:applied,journal:workflow:completed") { failed++; Console.Error.WriteLine("FAIL journal order"); } else Console.WriteLine("PASS journal order");
trace.Clear();
var failedBefore = await ProvisioningWorkflow.ExecuteJournaledAsync([new FakeProvisioningStep("pool", trace)], new FakeJournal(trace, "starting"));
if (failedBefore.Outcome != ProvisioningOutcome.NeedsAttention || trace.Contains("apply:pool")) { failed++; Console.Error.WriteLine("FAIL journal preflight failure"); } else Console.WriteLine("PASS journal preflight failure");
trace.Clear();
var failedAfter = await ProvisioningWorkflow.ExecuteJournaledAsync([new FakeProvisioningStep("pool", trace)], new FakeJournal(trace, "applied"));
if (failedAfter.Outcome != ProvisioningOutcome.NeedsAttention || !trace.Contains("undo:pool")) { failed++; Console.Error.WriteLine("FAIL journal failure compensation"); } else Console.WriteLine("PASS journal failure compensation");
trace.Clear();
var uncertainJournal = await ProvisioningWorkflow.ExecuteJournaledAsync([new FakeProvisioningStep("pool", trace), new FakeProvisioningStep("site", trace, "unknown-fail")], new FakeJournal(trace));
if (uncertainJournal.Outcome != ProvisioningOutcome.NeedsAttention || trace.Contains("undo:pool") || !uncertainJournal.FailedCompensations.Contains("unknown-step-state")) { failed++; Console.Error.WriteLine("FAIL uncertain step preserves dependencies"); } else Console.WriteLine("PASS uncertain step preserves dependencies");
var sqlPlan = SqlServerPlans.Create(Guid.Parse("11111111-2222-3333-4444-555555555555"));
if (sqlPlan.DatabaseName != "escd_11111111222233334444555555555555" || sqlPlan.LoginName != "escu_11111111222233334444555555555555" || !sqlPlan.CreateLoginSql.Contains("@password") || sqlPlan.CreateUserSql.Contains("db_owner")) { failed++; Console.Error.WriteLine("FAIL SQL provisioning plan"); } else Console.WriteLine("PASS SQL provisioning plan");
try { SqlServerPlans.Create(Guid.Empty); failed++; Console.Error.WriteLine("FAIL empty SQL job ID"); } catch (ArgumentException) { Console.WriteLine("PASS empty SQL job ID"); }
var bindingChecks = new (string Binding, int Port, string Host, bool Conflict)[] {
 ("*:80:example.com", 80, "EXAMPLE.com", true), ("*:80:", 80, "example.com", true),
 ("[::1]:80:example.com", 80, "example.com", true), ("*:80:other.com", 80, "example.com", false),
 ("*:443:example.com", 80, "example.com", false), ("malformed", 80, "example.com", true),
 ("*:80:*.example.com", 80, "test.example.com", true), ("*:80:example.com.", 80, "example.com", true),
 ("*:80:tést.example", 80, "test.example", true), ("*:443:*.example.com", 80, "test.example.com", false)
};
foreach (var check in bindingChecks) { if (IisBindingRules.Conflicts(check.Binding, check.Port, check.Host) != check.Conflict) { failed++; Console.Error.WriteLine("FAIL IIS binding conflict"); } else Console.WriteLine("PASS IIS binding conflict"); }
foreach (var check in new[] { ("net.tcp", "808:*", false), ("net.pipe", "*", false), ("net.msmq", "localhost", false), ("msmq.formatname", "localhost", false), ("unknown", "808:*", true), ("https", "*:80:", true), ("http", "malformed", true) }) { if (IisBindingRules.Conflicts(check.Item1, check.Item2, 80, "example.com") != check.Item3) { failed++; Console.Error.WriteLine("FAIL IIS protocol conflict"); } else Console.WriteLine("PASS IIS protocol conflict"); }
trace.Clear();
var verified = await ProvisioningWorkflow.VerifyAndRemoveAsync([new FakeProvisioningStep("pool", trace), new FakeProvisioningStep("site", trace)]);
if (verified.Outcome != ProvisioningOutcome.VerifiedAndRemoved || string.Join(",", trace) != "apply:pool,apply:site,undo:site,undo:pool") { failed++; Console.Error.WriteLine("FAIL verification cleanup"); } else Console.WriteLine("PASS verification cleanup");
trace.Clear();
var uncertainVerification = await ProvisioningWorkflow.VerifyAndRemoveAsync([
    new FakeProvisioningStep("pool", trace),
    new FakeProvisioningStep("directory", trace),
    new FakeProvisioningStep("site", trace, "unknown-fail")
]);
if (uncertainVerification.Outcome != ProvisioningOutcome.NeedsAttention ||
    !uncertainVerification.FailedCompensations.Contains("unknown-step-state") ||
    string.Join(",", trace) != "apply:pool,apply:directory,apply:site")
{
    failed++;
    Console.Error.WriteLine("FAIL verification preserves resources after an uncertain site change");
}
else Console.WriteLine("PASS verification preserves resources after an uncertain site change");
const string healthHost = "panel.example.invalid";
if (!PublicHealthEndpoint.Allows(healthHost, true, "PANEL.example.invalid", null, "GET", "/api/v1/health") ||
    !PublicHealthEndpoint.Allows(healthHost, true, healthHost, 443, "GET", "/api/v1/health") ||
    PublicHealthEndpoint.Allows(null, true, healthHost, 443, "GET", "/api/v1/health") ||
    PublicHealthEndpoint.Allows(healthHost, false, healthHost, 443, "GET", "/api/v1/health") ||
    PublicHealthEndpoint.Allows(healthHost, true, healthHost, 5000, "GET", "/api/v1/health") ||
    PublicHealthEndpoint.Allows(healthHost, true, "wrong.example.invalid", 443, "GET", "/api/v1/health") ||
    PublicHealthEndpoint.Allows("127.0.0.1", true, "127.0.0.1", 443, "GET", "/api/v1/health") ||
    PublicHealthEndpoint.Allows(healthHost, true, healthHost, 443, "POST", "/api/v1/health") ||
    new[] { "/api/v1/health/", "/api/v1/admin/servers", "/api/v1/validate/site", "/agent/v1/telemetry" }
        .Any(path => PublicHealthEndpoint.Allows(healthHost, true, healthHost, 443, "GET", path)))
{
    failed++;
    Console.Error.WriteLine("FAIL public liveness requires explicit host, HTTPS and exact GET route");
}
else Console.WriteLine("PASS public liveness requires explicit host, HTTPS and exact GET route");

const string signInHost = "panel.example.invalid";
if (!PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "GET", "/") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, 443, "GET", "/assets/index-ab_c.js") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "POST", "/api/v1/auth/login") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, 443, "POST", "/api/v1/auth/reset-password") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, 443, "POST", "/api/v1/auth/change-password") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, 443, "POST", "/api/v1/auth/forgot-password") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, 443, "POST", "/api/v1/auth/reset-password/confirm") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, 443, "POST", "/api/v1/admin/settings/email") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, 443, "POST", "/api/v1/admin/accounts/00000000-0000-0000-0000-000000000001/temporary-password") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "POST", "/api/v1/auth/session/extend") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "POST", "/api/v1/auth/device/resume") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "GET", "/api/v1/auth/devices") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "DELETE", "/api/v1/auth/devices/00000000-0000-0000-0000-000000000001") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "DELETE", "/api/v1/auth/devices/not-a-guid") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "GET", "/api/v1/auth/session/extend") ||
    PublicPanelSignIn.Allows(signInHost, false, signInHost, null, "POST", "/api/v1/auth/device/resume") ||
    PublicPanelSignIn.Allows(signInHost, false, signInHost, 443, "POST", "/api/v1/auth/reset-password") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, 443, "GET", "/api/v1/auth/reset-password") ||
    !PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "DELETE", "/api/v1/auth/sessions/00000000-0000-0000-0000-000000000001") ||
    PublicPanelSignIn.Allows(signInHost, false, signInHost, null, "GET", "/") ||
    PublicPanelSignIn.Allows(signInHost, true, "wrong.example.invalid", null, "GET", "/") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, 5000, "GET", "/") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "GET", "/assets/a/secret.js") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "POST", "/api/v1/auth/mfa/begin") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "GET", "/api/v1/admin/servers") ||
    PublicPanelSignIn.Allows(signInHost, true, signInHost, null, "POST", "/agent/v1/telemetry"))
{
    failed++;
    Console.Error.WriteLine("FAIL public panel sign-in route boundary");
}
else Console.WriteLine("PASS public panel sign-in route boundary");

// Chunked 1 GiB uploads: chunk arithmetic and the integrity proof used between panel, staging disk and agent.
{
    var chunkOk = FileOperationLimits.UploadChunkCount(1) == 1 && FileOperationLimits.UploadChunkCount(FileOperationLimits.UploadChunkBytes) == 1 &&
        FileOperationLimits.UploadChunkCount(FileOperationLimits.UploadChunkBytes + 1) == 2 &&
        FileOperationLimits.UploadChunkCount(FileOperationLimits.UploadBytes) == FileOperationLimits.UploadMaxChunks &&
        FileOperationLimits.UploadChunkLength(FileOperationLimits.UploadBytes, FileOperationLimits.UploadMaxChunks - 1) == FileOperationLimits.UploadChunkBytes &&
        FileOperationLimits.UploadChunkLength(FileOperationLimits.UploadChunkBytes + 7, 1) == 7;
    var total = 0L; for (var i = 0; i < FileOperationLimits.UploadChunkCount(10_000_001); i++) total += FileOperationLimits.UploadChunkLength(10_000_001, i);
    chunkOk &= total == 10_000_001;
    foreach (var bad in new long[] { 0, -1, FileOperationLimits.UploadBytes + 1 })
        try { FileOperationLimits.UploadChunkCount(bad); chunkOk = false; } catch (ArgumentOutOfRangeException) { }
    try { FileOperationLimits.UploadChunkLength(5, 1); chunkOk = false; } catch (ArgumentOutOfRangeException) { }
    if (FileOperationLimits.UploadBytes != 1024L * 1024 * 1024 || FileOperationLimits.TransferBytes != 1024 * 1024) chunkOk = false;
    if (!chunkOk) { failed++; Console.Error.WriteLine("FAIL upload chunk arithmetic"); } else Console.WriteLine("PASS upload chunk arithmetic and 1 GiB ceiling");

    var payload = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 123);
    var proof = Convert.ToHexString(SHA256.HashData(payload));
    async Task<string> Copy(byte[] source, long announced, string sha)
    {
        await using var output = new MemoryStream();
        try { await VerifiedStreamCopy.CopyAsync(new MemoryStream(source), output, announced, sha, CancellationToken.None); return output.Length == announced ? "ok" : "short-output"; }
        catch (InvalidDataException) { return "rejected"; }
    }
    var transferVerified = await Copy(payload, payload.Length, proof) == "ok" &&
        await Copy(payload, payload.Length, proof.ToLowerInvariant()) == "ok" &&
        await Copy(payload, payload.Length - 1, proof) == "rejected" &&      // larger than announced
        await Copy(payload, payload.Length + 1, proof) == "rejected" &&      // shorter than announced
        await Copy(payload, payload.Length, new string('0', 64)) == "rejected"; // wrong checksum
    var flipped = (byte[])payload.Clone(); flipped[^1] ^= 1;
    transferVerified &= await Copy(flipped, flipped.Length, proof) == "rejected";
    foreach (var invalid in new[] { "", "xyz", new string('G', 64) })
        try { await Copy(payload, payload.Length, invalid); transferVerified = false; } catch (ArgumentException) { }
    if (!transferVerified) { failed++; Console.Error.WriteLine("FAIL transferVerified stream copy"); } else Console.WriteLine("PASS verified stream copy rejects oversize, short and corrupted transfers");
}

{
    var ok=ContactProfile.Normalize(new(" Tuấn ","  a@esc.vn ","  ESC  ","+84 (24) 3999-0000","1 Hue\r\nHN","Ha Noi",null,"10000","vn","note","admin"));
    if(ok.ContactName!="Tuấn"||ok.Email!="a@esc.vn"||ok.Country!="VN"||ok.Address!="1 Hue\nHN"||ok.StateProvince is not null)throw new Exception("Contact profile not normalized.");
    foreach(var bad in new[]{"","a@b","a b@c.vn","a@@c.vn","a@c..vn","<a>@c.vn","a@c.vn,b@c.vn",new string('a',250)+"@c.vn"})
        if(ContactProfile.ValidEmail(bad))throw new Exception("Bad e-mail accepted: "+bad);
    void Reject(ContactProfile p){var r=false;try{ContactProfile.Normalize(p);}catch(ArgumentException){r=true;}if(!r)throw new Exception("Invalid contact accepted.");}
    var good=new ContactProfile("N","a@esc.vn",null,null,null,null,null,null,null,null,null);
    Reject(good with{ContactName=null!});Reject(good with{Email="x"});Reject(good with{Phone="abc"});Reject(good with{Country="USA"});
    Reject(good with{Company="a\nb"});Reject(good with{ExtraInfo="a\u0000b"});Reject(good with{City=new string('c',101)});
    Console.WriteLine("PASS contact profile validation, normalization and plain-text limits");
}
{
    var token = new string('a', 43);
    if (PasswordResetEmail.Link("panel.example.invalid", token) != "https://panel.example.invalid/#reset=" + token ||
        PasswordResetEmail.Link(null, token) is not null || PasswordResetEmail.Link("bad host/x", token) is not null ||
        PasswordResetEmail.Link("panel.example.invalid", "short") is not null || PasswordResetEmail.Link("panel.example.invalid", new string('!', 43)) is not null)
    { Console.Error.WriteLine("FAIL reset link must use the configured host and a well-formed token only"); failed++; }
    var mail = PasswordResetEmail.Build("https://panel.example.invalid/#reset=" + token, "<b>x</b>&", 45);
    if (!mail.Text.Contains("45 phút") || mail.Html.Contains("<b>x</b>") || !mail.Html.Contains("&lt;b&gt;") || !mail.Subject.Contains("Đặt lại mật khẩu"))
    { Console.Error.WriteLine("FAIL reset e-mail template (Vietnamese text, HTML escaping)"); failed++; }
    Console.WriteLine("PASS password reset e-mail link host and template");
}
{
    var bad = new[] { (null, "b"), ("", "b"), ("s", ""), (new string('s', 121), "b"), ("a\nb", "b"), ("s", new string('b', 5001)), ("s", "x\u0000y") };
    var ok = NoticeEmail.Validate("Bảo trì", "Dòng 1\r\nDòng 2\n\nĐoạn 2") is null;
    var m = NoticeEmail.Build("Bảo trì", "<b>x</b> & <a href=\"http://e\">l</a>\n\nĐoạn 2");
    if (!ok || bad.Any(b => NoticeEmail.Validate(b.Item1, b.Item2) is null) || m.Html.Contains("<b>") || m.Html.Contains("<a ") || !m.Html.Contains("&lt;b&gt;") || !m.Html.Contains("</p><p>") || !m.Text.Contains("<b>x</b>"))
    { Console.Error.WriteLine("FAIL customer notice e-mail validation and escaping"); failed++; }
    else Console.WriteLine("PASS customer notice e-mail validation and escaping");
}
{
    var good = ScheduledTaskRules.ValidSchedule("interval", "5", false) && ScheduledTaskRules.ValidSchedule("hourly", "59", false) && ScheduledTaskRules.ValidSchedule("daily", "23:59", false)
        && ScheduledTaskRules.ValidSchedule("weekly", "0 03:00", true) && ScheduledTaskRules.ValidSchedule("monthly", "28 03:00", true);
    var bad = ScheduledTaskRules.ValidSchedule("interval", "4", false) || ScheduledTaskRules.ValidSchedule("weekly", "1 03:00", false) || ScheduledTaskRules.ValidSchedule("weekly", "7 03:00", true)
        || ScheduledTaskRules.ValidSchedule("monthly", "29 03:00", true) || ScheduledTaskRules.ValidSchedule("daily", "24:00", false) || ScheduledTaskRules.ValidSchedule("cron", "* * * * *", true);
    var mail = ScheduledTaskRules.FailureMail("<b>x</b>\r\nBcc: a@b.c", "a.example", 22, new DateTime(2026, 12, 26, 8, 0, 0, DateTimeKind.Utc));
    if (!good || bad || ScheduledTaskRules.StatusOf(0) != "success" || ScheduledTaskRules.StatusOf(1) != "failed" || ScheduledTaskRules.ValidNotifyEmail("x") || !ScheduledTaskRules.ValidNotifyEmail("a@b.vn")
        || mail.Subject.Contains('\n') || mail.Html.Contains("<b>") || !mail.Html.Contains("&lt;b&gt;"))
    { Console.Error.WriteLine("FAIL scheduled task rules and failure e-mail"); failed++; }
    else Console.WriteLine("PASS scheduled task rules and failure e-mail");
}
return failed == 0 ? 0 : 1;
