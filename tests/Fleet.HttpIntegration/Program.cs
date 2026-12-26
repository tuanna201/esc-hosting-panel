using Esc.Panel.Core;
using Esc.Panel.Data;
using MySqlConnector;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

var db=Environment.GetEnvironmentVariable("ESC_PANEL_TEST_DATABASE")??throw new Exception("Disposable DB required.");
var options=new MySqlConnectionStringBuilder(db);
if(options.Server!="127.0.0.1"||options.Port!=23316||options.Database!="esc_panel_test"||Environment.GetEnvironmentVariable("ESC_PANEL_DISPOSABLE_DB")!="1")throw new Exception("Disposable DB boundary required.");
void Assert(bool value,string message){if(!value)throw new Exception(message);}
var nonce=Guid.NewGuid().ToString("N");var password="disposable-http-password-1234";
var accounts=new MariaDbAccountStore(db);
var admin=await accounts.CreateAsync("http-admin-"+nonce,password,PanelRole.Admin,"http-tests");
var customer=await accounts.CreateAsync("http-user-"+nonce,password,PanelRole.Customer,"http-tests");
var session=Guid.NewGuid();await new MariaDbSessionStore(db).CreateAsync(admin,session,DateTime.UtcNow.AddMinutes(10));
using var rootKey=RSA.Create(2048);
var rootRequest=new CertificateRequest("CN=Disposable Fleet CA",rootKey,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true,false,0,true));
rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign|X509KeyUsageFlags.CrlSign,true));
using var root=rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddDays(2));
X509Certificate2 Leaf(string name,bool server=false)
{
    using var key=RSA.Create(2048);var request=new CertificateRequest("CN="+name,key,HashAlgorithmName.SHA256,RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false,false,0,true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature|X509KeyUsageFlags.KeyEncipherment,true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection{new(server?"1.3.6.1.5.5.7.3.1":"1.3.6.1.5.5.7.3.2")},true));
    if(server){var san=new SubjectAlternativeNameBuilder();san.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(san.Build());}
    using var issued=request.Create(root,DateTimeOffset.UtcNow.AddMinutes(-1),DateTimeOffset.UtcNow.AddDays(1),RandomNumberGenerator.GetBytes(16));
    using var certificate = issued.CopyWithPrivateKey(key);
    return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
}
using var serverCert=Leaf("localhost",true);using var first=Leaf("agent-one");using var second=Leaf("agent-two");using var replacement=Leaf("replacement");using var unknown=Leaf("unregistered");
var store=new MariaDbWindowsServerStore(db);var firstId="http-a-"+nonce;var secondId="http-b-"+nonce;
foreach(var (id,cert) in new[]{(firstId,first),(secondId,second)})
{
    await store.RegisterAsync(admin,session,id);
    await store.SetValidatedCertificateAsync(admin,session,id,Convert.ToHexString(SHA256.HashData(cert.RawData)),cert.NotAfter.ToUniversalTime());
    await store.SetEnabledAsync(admin,session,id,true);
}
var dir=Path.Combine(Path.GetTempPath(),"esc-http-"+nonce);Directory.CreateDirectory(dir);
var caPath=Path.Combine(dir,"ca.cer");var pfxPath=Path.Combine(dir,"server.pfx");var pfxPassword=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
await File.WriteAllBytesAsync(caPath,root.Export(X509ContentType.Cert));await File.WriteAllBytesAsync(pfxPath,serverCert.Export(X509ContentType.Pfx,pfxPassword));
var start=new ProcessStartInfo(Environment.GetEnvironmentVariable("ESC_PANEL_TEST_DOTNET")??"dotnet"){UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,RedirectStandardInput=true};
start.ArgumentList.Add(Path.GetFullPath("src/Api/bin/Release/net10.0/Api.dll"));
var testBrowser = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_CUSTOMER_BROWSER") == "1";
var testWindowsIis = testBrowser && OperatingSystem.IsWindows() &&
    Environment.GetEnvironmentVariable("ESC_PANEL_TEST_WINDOWS_IIS") == "DISPOSABLE_VM_ONLY";
if (testBrowser)
{
    start.ArgumentList.Add("--webroot");
    start.ArgumentList.Add(Path.GetFullPath("src/Web/dist"));
}
foreach(var name in start.Environment.Keys.Where(k=>k.StartsWith("ESC_",StringComparison.Ordinal)).ToArray())start.Environment.Remove(name);
start.Environment["ESC_PANEL_EXPERIMENTAL_AUTH"]="1";start.Environment["ESC_PANEL_DATABASE"]=db;
start.Environment["ESC_PANEL_JWT_KEY"]=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
start.Environment["ESC_PANEL_EXPERIMENTAL_AGENT_MTLS"]="1";start.Environment["ESC_PANEL_AGENT_CA"]=caPath;start.Environment["ESC_PANEL_TLS_PFX"]=pfxPath;start.Environment["ESC_PANEL_TLS_PFX_PASSWORD"]=pfxPassword;
start.Environment["ESC_PANEL_LAB_STDIN_SHUTDOWN"]="1";
var loginAsMfaKey=RandomNumberGenerator.GetBytes(32);start.Environment["ESC_PANEL_MFA_KEY"]=Convert.ToBase64String(loginAsMfaKey);
if (testWindowsIis) start.Environment["ESC_PANEL_LAB_IIS_SUCCESS"] = "DISPOSABLE_VM_ONLY";
start.Environment["ESC_PANEL_LAB_FIREWALL"]="DISPOSABLE_VM_ONLY";
start.Environment["ESC_PANEL_FIREWALL_SITE_IPS__"+firstId]="198.51.100.12";
using var process=Process.Start(start)??throw new Exception("API did not start.");
var stdout=process.StandardOutput.ReadToEndAsync();var stderr=process.StandardError.ReadToEndAsync();
HttpClient Agent(X509Certificate2 cert)
{
    var handler=new HttpClientHandler{AllowAutoRedirect=false,UseProxy=false};handler.ClientCertificates.Add(cert);
    handler.ServerCertificateCustomValidationCallback=(_,leaf,_,errors)=>
    {
        if(leaf is null||(errors&(SslPolicyErrors.RemoteCertificateNotAvailable|SslPolicyErrors.RemoteCertificateNameMismatch))!=0)return false;
        using var chain=new X509Chain();chain.ChainPolicy.TrustMode=X509ChainTrustMode.CustomRootTrust;chain.ChainPolicy.CustomTrustStore.Add(root);chain.ChainPolicy.RevocationMode=X509RevocationMode.NoCheck;chain.ChainPolicy.DisableCertificateDownloads=true;chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));return chain.Build(leaf);
    };
    return new(handler){BaseAddress=new Uri("https://127.0.0.1:18576"),Timeout=TimeSpan.FromSeconds(10)};
}
using var api=new HttpClient(new HttpClientHandler{UseProxy=false}){BaseAddress=new Uri("http://127.0.0.1:18575"),Timeout=TimeSpan.FromSeconds(2)};
try
{
    var ready=false;
    for(var i=0;i<60;i++){if(process.HasExited)break;try{using var r=await api.GetAsync("/api/v1/health");if(r.IsSuccessStatusCode){ready=true;break;}}catch(HttpRequestException){}catch(TaskCanceledException){}await Task.Delay(100);}
    Assert(ready,"API did not become ready.");
    Assert((await api.GetAsync("/api/v1/admin/servers/fleet")).StatusCode==HttpStatusCode.Unauthorized,"Anonymous fleet access allowed.");
    async Task<string> Login(string username){using var r=await api.PostAsJsonAsync("/api/v1/auth/login",new{username,password});Assert(r.IsSuccessStatusCode,"Login failed.");using var json=JsonDocument.Parse(await r.Content.ReadAsStringAsync());return json.RootElement.GetProperty("accessToken").GetString()!;}
    var customerToken=await Login("http-user-"+nonce);var adminToken=await Login("http-admin-"+nonce);
    api.DefaultRequestHeaders.Authorization=new("Bearer",customerToken);
    Assert((await api.GetAsync("/api/v1/admin/servers/fleet")).StatusCode==HttpStatusCode.Forbidden,"Customer fleet access allowed.");
    Assert((await api.GetAsync("/api/v1/admin/subscriptions")).StatusCode==HttpStatusCode.Forbidden,"Customer subscription administration access allowed.");
    api.DefaultRequestHeaders.Authorization=new("Bearer",adminToken);
    Assert((await api.GetAsync("/api/v1/admin/servers/fleet")).IsSuccessStatusCode,"Admin fleet read failed.");
    var snapshot=new AgentTelemetry(new("http-fixture",DateTimeOffset.UtcNow,20,new(1000,800),new[]{new DiskSnapshot("C",2000,1000)}),new[]{new ServiceSnapshot("W3SVC","running"),new ServiceSnapshot("WAS","running")}) { Processes = new[]{new ProcessSummary(17,"w3wp-fixture",12345,2.1)}, Network = new NetworkSummary(123,456,1) };
    using var agentOne=Agent(first);using var agentTwo=Agent(second);using var rogue=Agent(unknown);using var next=Agent(replacement);
    var firewallId=Guid.NewGuid();
    var firewallUrl=$"/api/v1/admin/servers/{firstId}/website-firewall/{firewallId:D}";
    var firewallChange=new {localAddress="198.51.100.12",remoteAddress="192.0.2.18/28",action="enable"};
    api.DefaultRequestHeaders.Authorization=new("Bearer",customerToken);
    using (var denied=await api.PutAsJsonAsync(firewallUrl,firewallChange))
        Assert(denied.StatusCode==HttpStatusCode.Forbidden,"Customer queued a firewall rule over HTTP.");
    api.DefaultRequestHeaders.Authorization=new("Bearer",adminToken);
    using (var queued=await api.PutAsJsonAsync(firewallUrl,firewallChange))
        Assert(queued.StatusCode==HttpStatusCode.Accepted,"Admin could not queue a firewall rule.");
    using (var rejected=await rogue.PostAsync("/agent/v1/website-firewall/claim",null))
        Assert(rejected.StatusCode==HttpStatusCode.Unauthorized,"Unregistered Agent reached firewall queue.");
    using (var otherClaim=await agentTwo.PostAsync("/agent/v1/website-firewall/claim",null))
        Assert(otherClaim.StatusCode==HttpStatusCode.NoContent,"Wrong server got a firewall rule.");
    using (var ownerClaim=await agentOne.PostAsync("/agent/v1/website-firewall/claim",null))
    {
        Assert(ownerClaim.StatusCode==HttpStatusCode.OK,"Owning Agent could not claim a firewall rule.");
        var lease=await ownerClaim.Content.ReadFromJsonAsync<WebsiteFirewallLease>() ?? throw new Exception("Firewall lease missing.");
        Assert(lease.RuleId==firewallId && lease.RemoteAddress=="192.0.2.16/28","Firewall lease did not match.");
        var complete=new {lease.OperationId,lease.LeaseToken,success=true};
        using var other=await agentTwo.PostAsJsonAsync($"/agent/v1/website-firewall/{firewallId:D}/complete",complete);
        Assert(other.StatusCode==HttpStatusCode.Conflict,"Wrong Agent completed firewall action.");
        using var owner=await agentOne.PostAsJsonAsync($"/agent/v1/website-firewall/{firewallId:D}/complete",complete);
        Assert(owner.StatusCode==HttpStatusCode.NoContent,"Firewall completion failed.");
    }
    using (var listed=await api.GetAsync($"/api/v1/admin/servers/{firstId}/website-firewall"))
    {
        var records=await listed.Content.ReadFromJsonAsync<WebsiteFirewallRule[]>();
        Assert(records?.Single().AppliedAction=="enable","Firewall API did not show acknowledged rule.");
    }
    Console.WriteLine("PASS website firewall API permissions, mTLS ownership and result");
    {
        var body=new {planCode="http-rp-"+nonce,displayName="HTTP reseller plan",enabled=true,limits=new {maxCustomers=3,maxWebsites=(int?)null},overusePolicy="block",permissions=new {createWebsites=true,manageDomains=true,manageDatabases=true,manageFtp=false}};
        api.DefaultRequestHeaders.Authorization=new("Bearer",customerToken);
        Assert((await api.GetAsync("/api/v1/admin/reseller-plans")).StatusCode==HttpStatusCode.Forbidden,"Customer listed reseller plans.");
        Assert((await api.PostAsJsonAsync("/api/v1/admin/reseller-plans",body)).StatusCode==HttpStatusCode.Forbidden,"Customer created a reseller plan.");
        api.DefaultRequestHeaders.Authorization=new("Bearer",adminToken);
        using var created=await api.PostAsJsonAsync("/api/v1/admin/reseller-plans",body);
        Assert(created.StatusCode==HttpStatusCode.Created,"Admin could not create a reseller plan.");
        var planId=(await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("planId").GetGuid();
        Assert((await api.PostAsJsonAsync("/api/v1/admin/reseller-plans",body)).StatusCode==HttpStatusCode.Conflict,"Duplicate reseller plan code accepted.");
        Assert((await api.PostAsJsonAsync("/api/v1/admin/reseller-plans",new {planCode="bad code",displayName="x"})).StatusCode==HttpStatusCode.BadRequest,"Invalid plan code accepted.");
        var listed=JsonDocument.Parse(await api.GetStringAsync("/api/v1/admin/reseller-plans")).RootElement.EnumerateArray().Single(p=>p.GetProperty("planId").GetGuid()==planId);
        Assert(listed.GetProperty("limits").GetProperty("maxCustomers").GetInt32()==3&&listed.GetProperty("limits").GetProperty("maxWebsites").ValueKind==JsonValueKind.Null,"Reseller plan limits did not round-trip (null = unlimited).");
        Assert((await api.PutAsJsonAsync($"/api/v1/admin/resellers/{Guid.NewGuid():D}/plan",new {planId,dryRun=true})).StatusCode==HttpStatusCode.NotFound,"Unknown reseller accepted.");
        Assert((await api.DeleteAsync($"/api/v1/admin/reseller-plans/{planId:D}")).StatusCode==HttpStatusCode.NoContent,"Unused reseller plan was not deleted.");
        Assert((await api.DeleteAsync($"/api/v1/admin/reseller-plans/{planId:D}")).StatusCode==HttpStatusCode.NotFound,"Second delete was not NotFound.");
        Console.WriteLine("PASS reseller plan API: admin-only, validation, null limits and delete");
    }
    Assert((await agentOne.PostAsJsonAsync("/agent/v1/telemetry",snapshot)).IsSuccessStatusCode,"First agent telemetry rejected.");
    Assert((await agentTwo.PostAsJsonAsync("/agent/v1/telemetry",snapshot)).IsSuccessStatusCode,"Second agent telemetry rejected.");
    Assert((await rogue.PostAsJsonAsync("/agent/v1/telemetry",snapshot)).StatusCode==HttpStatusCode.Unauthorized,"Unregistered certificate accepted.");
    Assert((await api.PostAsJsonAsync("/agent/v1/telemetry",snapshot)).StatusCode==HttpStatusCode.Unauthorized,"Plain HTTP agent accepted.");
    if (testBrowser)
    {
        var planCode = "browser-" + nonce;
        using var plan = await api.PostAsJsonAsync("/api/v1/admin/service-plans", new
        {
            planCode, displayName = "Browser Hosting Fixture", enabled = true,
            maxWebsites = 3, maxDomainsPerSite = 2, maxDatabasesPerSite = 1,
            maxBackupSetsPerSite = 1, maxScheduledTasksPerSite = 1, maxTransferAccountsPerSite = 1,
            diskQuotaMb = 1024, bandwidthQuotaMbMonth = 2048, databaseQuotaMb = 128,
            backupRetentionDays = 7, cpuLimitPercent = 0, privateMemoryMb = 0,
            allowPhp = false, allowAspnet = false, allowSsl = false
        });
        Assert(plan.IsSuccessStatusCode, $"Could not seed browser test plan ({plan.StatusCode}).");
        var browserStart = new ProcessStartInfo("node") { UseShellExecute = false };
        browserStart.ArgumentList.Add("src/Web/tests/customer-mariadb.cjs");
        browserStart.Environment["ESC_BROWSER_TEST_ADMIN"] = "http-admin-" + nonce;
        browserStart.Environment["ESC_BROWSER_TEST_PASSWORD"] = password;
        browserStart.Environment["ESC_BROWSER_TEST_NONCE"] = nonce;
        browserStart.Environment["ESC_BROWSER_TEST_PLAN"] = planCode;
        var manifest = Path.Combine(dir, "iis-browser-jobs.json");
        if (testWindowsIis) browserStart.Environment["ESC_BROWSER_IIS_MANIFEST"] = manifest;
        using var browserTest = Process.Start(browserStart) ?? throw new Exception("Browser test could not start.");
        try { await browserTest.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
        finally { if (!browserTest.HasExited) browserTest.Kill(entireProcessTree: true); }
        Assert(browserTest.ExitCode == 0, "Customer browser test failed.");
        if (testWindowsIis)
        {
            var workerPfx = Path.Combine(dir, "worker.pfx");
            var workerPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            try
            {
                await File.WriteAllBytesAsync(workerPfx, first.Export(X509ContentType.Pfx, workerPassword));
                // Quota verification and website files belong on the runner's Windows system volume.
                var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? throw new InvalidOperationException("Missing Windows volume.");
                var iisRoot = Path.Combine(systemRoot, "esc-iis-ci-" + nonce);
                var tenantPath = "/api/v1/tenants/browser-customer-" + nonce;
                using var subs = JsonDocument.Parse(await api.GetStringAsync(tenantPath + "/subscriptions"));
                var subscription = subs.RootElement.EnumerateArray()
                    .Single(row => row.GetProperty("displayName").GetString() == "Browser Customer Fixture Hosting");
                var hostingId = subscription.GetProperty("subscriptionId").GetGuid();
                async Task ChangeHostingStatus(string status)
                {
                    using var response = await api.PutAsJsonAsync($"/api/v1/admin/subscriptions/{hostingId:D}/status", new { status });
                    Assert(response.IsSuccessStatusCode, $"Could not set live IIS subscription to {status}: {response.StatusCode}.");
                }
                await WindowsIisAcceptance.RunAsync(db, iisRoot, manifest, caPath, workerPfx, workerPassword,
                    changeSubscriptionStatus: ChangeHostingStatus,
                    fileManager: new WindowsIisAcceptance.FileManagerFixture(api, "browser-customer-" + nonce, nonce));
                var hostname = "quota-reject-" + nonce + ".example.invalid";
                var site = new { serverId = subscription.GetProperty("serverId").GetString(), platform = "windows",
                    name = "quota-reject-" + nonce, hostname, port = 49377,
                    subscriptionId = subscription.GetProperty("subscriptionId").GetGuid() };
                using var enqueue = new HttpRequestMessage(HttpMethod.Post, tenantPath + "/websites") { Content = JsonContent.Create(site) };
                enqueue.Headers.Add("Idempotency-Key", "quota-reject-" + nonce);
                using var queued = await api.SendAsync(enqueue);
                Assert(queued.StatusCode == HttpStatusCode.Accepted, $"Could not queue FSRM rejection fixture: {queued.StatusCode}.");
                using var queuedJson = JsonDocument.Parse(await queued.Content.ReadAsStringAsync());
                var jobId = queuedJson.RootElement.GetProperty("jobId").GetGuid();
                await File.WriteAllTextAsync(manifest, JsonSerializer.Serialize(new[] { new { jobId, hostname } }));
                await WindowsIisAcceptance.RunAsync(db, iisRoot + "-negative", manifest, caPath, workerPfx, workerPassword, rejectFsrm: true);
                // Restore the fixture consumed by the telemetry assertions after the live worker stops.
                Assert((await agentOne.PostAsJsonAsync("/agent/v1/telemetry", snapshot)).IsSuccessStatusCode,
                    "Could not restore the telemetry fixture after real Agent execution.");
            }
            finally { File.Delete(workerPfx); File.Delete(manifest); }
        }
    }
    using(var fleetJson=JsonDocument.Parse(await api.GetStringAsync("/api/v1/admin/servers/fleet")))
    {
        var agentSnapshot=fleetJson.RootElement.EnumerateArray().Single(x=>x.GetProperty("serverId").GetString()==firstId).GetProperty("snapshot");
        Assert(agentSnapshot.GetProperty("processes")[0].GetProperty("name").GetString()=="w3wp-fixture","Admin process summary missing.");
        Assert(agentSnapshot.GetProperty("network").GetProperty("sentBytes").GetInt64()==456,"Admin network summary missing.");
    }
    using(var historyJson=JsonDocument.Parse(await api.GetStringAsync("/api/v1/admin/servers/"+firstId+"/history?hours=1")))
    {
        Assert(historyJson.RootElement.GetArrayLength()>0,"History missing.");
        foreach(var row in historyJson.RootElement.EnumerateArray())
        {
            var historical=row.GetProperty("snapshot");
            Assert(!historical.TryGetProperty("processes",out var list)||list.ValueKind==JsonValueKind.Null,"Process data persisted in history.");
        }
    }
    Assert((await agentOne.PostAsJsonAsync("/agent/v1/telemetry",snapshot with { Processes = new[]{new ProcessSummary(1,"invalid",-1,1)} })).StatusCode==HttpStatusCode.BadRequest,"Invalid process data accepted.");
    Assert((await api.PutAsJsonAsync("/api/v1/admin/servers/"+firstId+"/certificate",new{certificateBase64=Convert.ToBase64String(replacement.RawData)})).IsSuccessStatusCode,"Public certificate rotation failed.");
    Assert((await agentOne.PostAsJsonAsync("/agent/v1/telemetry",snapshot)).StatusCode==HttpStatusCode.Unauthorized,"Revoked certificate reused an existing TLS connection.");
    Assert((await next.PostAsJsonAsync("/agent/v1/telemetry",snapshot)).StatusCode==HttpStatusCode.Unauthorized,"Replacement activated automatically.");
    Assert((await api.PutAsJsonAsync("/api/v1/admin/servers/"+firstId+"/enabled",new{enabled=true})).IsSuccessStatusCode,"Explicit enable failed.");
    Assert((await next.PostAsJsonAsync("/agent/v1/telemetry",snapshot)).IsSuccessStatusCode,"Replacement telemetry failed.");
    await LoginAsHttp.RunAsync(api,db,accounts,loginAsMfaKey,nonce,password);
    await EmailResetHttp.RunAsync(api,db,accounts,loginAsMfaKey,nonce,password);
    Console.WriteLine("PASS HTTP RBAC, two mTLS agent identities, certificate rotation and rejection on reused TLS connections (no IIS execution)");
}
finally
{
    if(!process.HasExited){await process.StandardInput.WriteLineAsync("stop");try{await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));}catch(TimeoutException){process.Kill(true);await process.WaitForExitAsync();}}
    await Task.WhenAll(stdout,stderr);
    if(process.ExitCode!=0){Console.Error.WriteLine(await stdout);Console.Error.WriteLine(await stderr);}
    File.Delete(caPath);File.Delete(pfxPath);if (!testWindowsIis) Directory.Delete(dir,false);
}
return 0;
