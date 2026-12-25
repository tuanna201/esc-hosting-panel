using Esc.Panel.Agent;
using Esc.Panel.Core;
using Esc.Panel.Data;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MySqlConnector;
using Microsoft.Web.Administration;
if (args is ["--ssl-vm-smoke", var sslRoot])
{
    await WebsiteSslVmSmoke.RunAsync(sslRoot);
    return 0;
}

var db = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_DATABASE") ?? throw new Exception("Missing disposable database.");
var options = new MySqlConnectionStringBuilder(db);
var vmRoot = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_IIS_ROOT");
var runIis = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_IIS_VM") == "DISPOSABLE_VM_ONLY" && !string.IsNullOrWhiteSpace(vmRoot) && Path.IsPathFullyQualified(vmRoot);
var firewallTestIp = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_FIREWALL_SITE_IP");
var runFirewall = Environment.GetEnvironmentVariable("ESC_AGENT_LAB_FIREWALL") == "DISPOSABLE_VM_ONLY" &&
    !string.IsNullOrWhiteSpace(firewallTestIp);
var runBackup = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_BACKUP_VM") == "DISPOSABLE_VM_ONLY";
var testPort = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_PORT") == "23317" ? 23317u : 23316u;
if (options.Server != "127.0.0.1" || options.Port != testPort || options.Database != "esc_panel_test" || Environment.GetEnvironmentVariable("ESC_PANEL_DISPOSABLE_DB") != "1") throw new Exception("Disposable database required.");
var rootPath = Path.Combine(Environment.CurrentDirectory, ".tools", "mtls-tests", Guid.NewGuid().ToString("N"));
if (Directory.Exists(rootPath) || File.Exists(rootPath)) throw new Exception("Test certificate directory already exists.");
Directory.CreateDirectory(rootPath);
using var rootKey = RSA.Create(2048);
var rootReq = new CertificateRequest("CN=ESC Test CA", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
using var root = rootReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(2));
using var serverKey = RSA.Create(2048);
var serverReq = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
serverReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
serverReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
serverReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
var san = new SubjectAlternativeNameBuilder(); san.AddIpAddress(IPAddress.Loopback); serverReq.CertificateExtensions.Add(san.Build());
using var serverUnsigned = serverReq.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
using var server = serverUnsigned.CopyWithPrivateKey(serverKey);
using var clientKey = RSA.Create(2048);
using var rogueKey = RSA.Create(2048);
X509Certificate2 MakeClient(RSA key, string name) {
 var req = new CertificateRequest("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
 req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
 req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
 req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.2") }, true));
 using var issued = req.Create(root, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));
 return issued.CopyWithPrivateKey(key);
}
using var clientSource = MakeClient(clientKey, "registered agent");
using var rogueSource = MakeClient(rogueKey, "unregistered agent");
var clientPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
using var client = X509CertificateLoader.LoadPkcs12(clientSource.Export(X509ContentType.Pfx, clientPassword), clientPassword, X509KeyStorageFlags.UserKeySet);
using var rogue = X509CertificateLoader.LoadPkcs12(rogueSource.Export(X509ContentType.Pfx, clientPassword), clientPassword, X509KeyStorageFlags.UserKeySet);
var pin = Convert.ToHexString(SHA256.HashData(client.RawData));
await using (var connection = MariaDbConnections.Create(db)) {
 await connection.OpenAsync();
 await using var command = connection.CreateCommand();
 command.CommandText = "UPDATE hosting_servers SET agent_cert_sha256=@pin WHERE server_id='server-a'; UPDATE panel_accounts SET enabled=1 WHERE username='auth-test'";
 command.Parameters.AddWithValue("@pin", pin);
 if (await command.ExecuteNonQueryAsync() < 1) throw new Exception("Missing test server.");
}
var caPath=Path.Combine(rootPath,"ca.cer"); var serverPath=Path.Combine(rootPath,"server.pfx");
var password=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
File.WriteAllBytes(caPath,root.Export(X509ContentType.Cert)); File.WriteAllBytes(serverPath,server.Export(X509ContentType.Pfx,password));
var dotnet = Environment.GetEnvironmentVariable("ESC_PANEL_TEST_DOTNET") ?? "dotnet";
var api = Path.GetFullPath(Environment.GetEnvironmentVariable("ESC_PANEL_TEST_API_PATH") ?? Path.Combine("src","Api","bin","Debug","net10.0","Api.dll"));
var start = new ProcessStartInfo(dotnet) { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true, RedirectStandardInput=true };
start.ArgumentList.Add(api);
start.Environment["Logging__LogLevel__Microsoft.AspNetCore.Server.Kestrel"]="Debug"; start.Environment["ESC_PANEL_EXPERIMENTAL_AUTH"]="1"; start.Environment["ESC_PANEL_DATABASE"]=db;
if (testPort == 23317) start.Environment["ESC_PANEL_LAB_TEST_PORT"]="23317";
if (runIis) start.Environment["ESC_PANEL_LAB_IIS_SUCCESS"]="DISPOSABLE_VM_ONLY";
if (runFirewall)
{
 start.Environment["ESC_PANEL_LAB_FIREWALL"]="DISPOSABLE_VM_ONLY";
 start.Environment["ESC_PANEL_FIREWALL_SITE_IPS__server-a"]=WebsiteFirewallAddress.Local(firewallTestIp);
}
if (runBackup)
{
 start.Environment["ESC_PANEL_LAB_BACKUP"]="DISPOSABLE_VM_ONLY";
 start.Environment["ESC_PANEL_LAB_RESTORE"]="DISPOSABLE_VM_ONLY";
}
start.Environment["ESC_PANEL_JWT_KEY"]=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
start.Environment["ESC_PANEL_LAB_STDIN_SHUTDOWN"]="1"; start.Environment["ESC_PANEL_EXPERIMENTAL_AGENT_MTLS"]="1"; start.Environment["ESC_PANEL_AGENT_CA"]=caPath;
start.Environment["ESC_PANEL_TLS_PFX"]=serverPath; start.Environment["ESC_PANEL_TLS_PFX_PASSWORD"]=password;
using var process = Process.Start(start) ?? throw new Exception("Cannot start API.");
var stdout=process.StandardOutput.ReadToEndAsync(); var stderr=process.StandardError.ReadToEndAsync();
HttpClient MakeHttp(X509Certificate2? cert) {
 var handler = new HttpClientHandler();
 if (cert is not null) handler.ClientCertificates.Add(cert);
 handler.ServerCertificateCustomValidationCallback = (_, certificate, _, errors) => {
  if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
  using var chain = new X509Chain(); chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust; chain.ChainPolicy.CustomTrustStore.Add(root);
  chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; chain.ChainPolicy.DisableCertificateDownloads = true;
  chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1")); return chain.Build(certificate);
 };
 return new HttpClient(handler) { Timeout=TimeSpan.FromSeconds(5) };
}
try {
 using var health=new HttpClient { Timeout=TimeSpan.FromSeconds(1) };
 var ready=false;
 for(var i=0;i<40;i++) { if(process.HasExited) throw new Exception("mTLS API exited during startup."); try { if((await health.GetAsync("http://127.0.0.1:18575/api/v1/health")).IsSuccessStatusCode){ready=true;break;} } catch(HttpRequestException){} catch(TaskCanceledException){} await Task.Delay(250); }
 if(!ready) throw new Exception("mTLS API not ready.");
 var noTls=await health.PostAsync("http://127.0.0.1:18575/agent/v1/jobs/claim",null);
 if(noTls.StatusCode != HttpStatusCode.Unauthorized) throw new Exception("Agent endpoint allowed HTTP.");
 using var unknown=MakeHttp(rogue);
 try { var denied=await unknown.PostAsync("https://127.0.0.1:18576/agent/v1/jobs/claim",null); if(denied.StatusCode != HttpStatusCode.Unauthorized) throw new Exception("Unregistered certificate accepted."); } catch (HttpRequestException) { /* handshake rejection is also acceptable */ }
 var testQueue = new MariaDbJobQueue(db);
 var firstJob = await testQueue.EnqueueSiteAsync(new QueueSiteRequest("tenant-a", "lab-test", "server-a", "windows",
    "lab-first-claim-" + Guid.NewGuid().ToString("N"), new SiteRequest("mtlsfirst", "mtls-first.example.com", 80)));
 using var good=MakeHttp(client);
 var result=await good.PostAsync("https://127.0.0.1:18576/agent/v1/jobs/claim",null);
 if(result.StatusCode != HttpStatusCode.OK) throw new Exception("Registered agent did not receive a job: " + result.StatusCode);
 using var payload=JsonDocument.Parse(await result.Content.ReadAsStringAsync());
 var jobId=payload.RootElement.GetProperty("jobId").GetGuid(); var lease=payload.RootElement.GetProperty("leaseToken").GetGuid();
 if (jobId != firstJob.JobId) throw new Exception("Registered agent claimed an unexpected fixture job.");
 if (!runIis) {
  var pretend=await good.PostAsJsonAsync($"https://127.0.0.1:18576/agent/v1/jobs/{jobId}/complete",new { leaseToken=lease, verifiedSuccess=true });
  if(pretend.StatusCode != HttpStatusCode.Conflict) throw new Exception("Unverified success accepted.");
 }
 var failure=await good.PostAsJsonAsync($"https://127.0.0.1:18576/agent/v1/jobs/{jobId}/complete",new { leaseToken=lease, verifiedSuccess=false });
 if(failure.StatusCode != HttpStatusCode.OK) throw new Exception("Failed result rejected.");
 Console.WriteLine("PASS local mTLS handshake, certificate enrollment, job claim and fail-closed completion");
 await testQueue.EnqueueSiteAsync(new QueueSiteRequest("tenant-a", "lab-test", "server-a", "windows", "lab-agent-" + Guid.NewGuid().ToString("N"), new SiteRequest("labsite", "lab.example.com", 80)));
 using var agent = new LocalLabAgentClient(client, root);
 await agent.PublishMetricsAsync(new AgentTelemetry(await HostMetrics.CollectAsync(CancellationToken.None), WindowsServiceStatus.Collect()));
 var invalidMetrics=await good.PostAsJsonAsync("https://127.0.0.1:18576/agent/v1/telemetry", new AgentTelemetry(new HostSnapshot("lab", DateTimeOffset.UtcNow, 101, null, Array.Empty<DiskSnapshot>()), WindowsServiceStatus.Collect()));
 if(invalidMetrics.StatusCode != HttpStatusCode.BadRequest) throw new Exception("Invalid telemetry accepted.");
 var invalidService = new AgentTelemetry(await HostMetrics.CollectAsync(CancellationToken.None), [new ServiceSnapshot("W3SVC", "running"), new ServiceSnapshot("Spooler", "running")]);
 if((await good.PostAsJsonAsync("https://127.0.0.1:18576/agent/v1/telemetry", invalidService)).StatusCode != HttpStatusCode.BadRequest) throw new Exception("Unknown service accepted.");
 using var loginResponse=await health.PostAsJsonAsync("http://127.0.0.1:18575/api/v1/auth/login",new { username="admin-test", password="temporary-test-password-1234" });
 if(!loginResponse.IsSuccessStatusCode) throw new Exception("Admin lab login failed.");
 using var loginJson=JsonDocument.Parse(await loginResponse.Content.ReadAsStringAsync());
 var adminToken=loginJson.RootElement.GetProperty("accessToken").GetString();
 if (runFirewall)
 {
  if (Environment.GetEnvironmentVariable("ESC_PANEL_TEST_FIREWALL_SERVICE_VM") == "DISPOSABLE_VM_ONLY")
  {
   var firewallPfx = Path.Combine(rootPath, "firewall-client.pfx");
   await File.WriteAllBytesAsync(firewallPfx, clientSource.Export(X509ContentType.Pfx, clientPassword));
   try
   {
    var serviceStart = new ProcessStartInfo("powershell.exe")
    {
     UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true
    };
    var agentPath = Path.GetFullPath(Path.Combine("src", "Agent", "bin", "Debug", "net10.0-windows", "Agent.dll"));
    foreach (var value in new[] { "-NoProfile", "-NonInteractive", "-File", Path.GetFullPath("tests/Firewall-ServiceVm.ps1"),
        "-CaPath", caPath, "-ClientPath", firewallPfx, "-WebsiteLocalAddress", firewallTestIp!, "-DotnetPath", dotnet, "-AgentPath", agentPath })
     serviceStart.ArgumentList.Add(value);
    serviceStart.Environment["ESC_PANEL_TEST_CLIENT_PFX_PASSWORD"] = clientPassword;
    using var serviceProcess = Process.Start(serviceStart) ?? throw new Exception("Firewall service harness did not start.");
    var serviceErrors = serviceProcess.StandardError.ReadToEndAsync();
    try
    {
     if (await serviceProcess.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)) != "FIREWALL_SERVICE_READY")
      throw new Exception("Firewall QA service did not become ready.");
     await WebsiteFirewallVmSmoke.RunAsync(health, agent, adminToken!, firewallTestIp!, useService: true);
    }
    finally
    {
     if (!serviceProcess.HasExited) await serviceProcess.StandardInput.WriteLineAsync("stop");
     await serviceProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(75));
     if (serviceProcess.ExitCode != 0)
     {
      Console.Error.WriteLine(await serviceErrors);
      throw new Exception("Firewall service setup or cleanup failed.");
     }
    }
   }
   finally { File.Delete(firewallPfx); }
  }
  else await WebsiteFirewallVmSmoke.RunAsync(health, agent, adminToken!, firewallTestIp!);
 }
 using var metricsRequest=new HttpRequestMessage(HttpMethod.Get,"http://127.0.0.1:18575/api/v1/tenants/tenant-a/servers/server-a/metrics");
 metricsRequest.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",adminToken);
 var metricsResponse=await health.SendAsync(metricsRequest);
 if(metricsResponse.StatusCode != HttpStatusCode.OK) throw new Exception("Admin telemetry unavailable.");
 using var otherTenantRequest=new HttpRequestMessage(HttpMethod.Get,"http://127.0.0.1:18575/api/v1/tenants/tenant-b/servers/server-a/metrics");
 otherTenantRequest.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",adminToken);
 if((await health.SendAsync(otherTenantRequest)).StatusCode != HttpStatusCode.NotFound) throw new Exception("Unassigned server telemetry leaked.");
 using var metricJson=JsonDocument.Parse(await metricsResponse.Content.ReadAsStringAsync());
 if(string.IsNullOrEmpty(metricJson.RootElement.GetProperty("snapshot").GetProperty("host").GetProperty("machineName").GetString())) throw new Exception("Telemetry response invalid.");
 using var customerLogin=await health.PostAsJsonAsync("http://127.0.0.1:18575/api/v1/auth/login",new { username="auth-test", password="temporary-test-password-1234" });
 using var customerJson=JsonDocument.Parse(await customerLogin.Content.ReadAsStringAsync());
 using var deniedMetrics=new HttpRequestMessage(HttpMethod.Get,"http://127.0.0.1:18575/api/v1/tenants/tenant-a/servers/server-a/metrics");
 deniedMetrics.Headers.Authorization=new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",customerJson.RootElement.GetProperty("accessToken").GetString());
 if((await health.SendAsync(deniedMetrics)).StatusCode != HttpStatusCode.Forbidden) throw new Exception("Customer received server telemetry.");
 Console.WriteLine("PASS mTLS telemetry and admin-only dashboard authorization");
 if (await agent.CheckOnceAsync() != LabAgentResult.NeedsAttention) throw new Exception("Agent lab transport did not report the unexecuted job.");
 if (await agent.CheckOnceAsync() != LabAgentResult.NoJobs) throw new Exception("Agent returned unexpected additional job.");
 Console.WriteLine("PASS Windows Agent local mTLS client");
 var serviceJob = await testQueue.EnqueueSiteAsync(new QueueSiteRequest("tenant-a", "lab-test", "server-a", "windows", "lab-service-" + Guid.NewGuid().ToString("N"), new SiteRequest("labservice", "service.example.com", 80)));
 var clientPath = Path.Combine(rootPath, "client.pfx");
 File.WriteAllBytes(clientPath, clientSource.Export(X509ContentType.Pfx, clientPassword));
 var workerStart = new ProcessStartInfo(dotnet) { UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true };
 workerStart.ArgumentList.Add(Path.GetFullPath(Path.Combine("src","Agent","bin","Debug","net10.0-windows","Agent.dll")));
 workerStart.Environment["ESC_AGENT_LAB_SERVICE"]="1"; workerStart.Environment["ESC_AGENT_LAB_STDIN_SHUTDOWN"]="1";
 workerStart.Environment["ESC_AGENT_LAB_CLAIM_ONLY"]="1";
 workerStart.Environment["ESC_AGENT_LAB_CLIENT_PFX"]=clientPath; workerStart.Environment["ESC_AGENT_LAB_CLIENT_PFX_PASSWORD"]=clientPassword; workerStart.Environment["ESC_AGENT_LAB_CA"]=caPath;
 using var worker = Process.Start(workerStart) ?? throw new Exception("Cannot start agent worker.");
 var workerOut=worker.StandardOutput.ReadToEndAsync(); var workerErr=worker.StandardError.ReadToEndAsync();
 try {
  var processed=false;
  for (var i=0; i<80; i++) {
   if(worker.HasExited) throw new Exception("Agent worker exited early.");
   await using var checkConn = MariaDbConnections.Create(db); await checkConn.OpenAsync();
   await using var check = checkConn.CreateCommand(); check.CommandText="SELECT state FROM provisioning_jobs WHERE job_id=@id"; check.Parameters.AddWithValue("@id", serviceJob.JobId.ToString("D"));
   if ((string?)await check.ExecuteScalarAsync() == "needsAttention") { processed=true; break; }
   await Task.Delay(250);
  }
  if(!processed) throw new Exception("Agent worker did not process the lab job.");
 } finally {
  if(!worker.HasExited) { await worker.StandardInput.WriteLineAsync("stop"); try { await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch(TimeoutException){ worker.Kill(entireProcessTree:true); await worker.WaitForExitAsync(); } }
  await Task.WhenAll(workerOut,workerErr);
 }
 if(worker.ExitCode != 0) throw new Exception("Agent worker did not stop cleanly.");
 Console.WriteLine("PASS Windows Agent lab polling worker (console host)");
 if (Environment.GetEnvironmentVariable("ESC_PANEL_TEST_SERVICE_VM") == "DISPOSABLE_VM_ONLY")
 {
  var scmJob = await testQueue.EnqueueSiteAsync(new QueueSiteRequest("tenant-a", "lab-test", "server-a", "windows",
      "lab-scm-" + Guid.NewGuid().ToString("N"), new SiteRequest("labscm", "scm.example.com", 80)));
  await VerifyWindowsServiceAsync(db, scmJob.JobId, caPath, clientPath, clientPassword);
  Console.WriteLine("PASS Windows Agent lab polling worker (Windows Service under LocalService)");
 }
 if (runBackup)
 {
  var customerToken=customerJson.RootElement.GetProperty("accessToken").GetString()!;
  await BackupRestoreVmSmoke.RunAsync(db, health, agent, customerToken);
 }
 if (runIis) {
  var host = "esc-" + Guid.NewGuid().ToString("N") + ".invalid";
  using var enqueue = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:18575/api/v1/tenants/tenant-a/jobs");
  enqueue.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", customerJson.RootElement.GetProperty("accessToken").GetString());
  enqueue.Headers.Add("Idempotency-Key", "iis-vm-" + Guid.NewGuid().ToString("N"));
  enqueue.Content = System.Net.Http.Json.JsonContent.Create(new { serverId="server-a", platform="windows", name="vm-site", hostname=host, port=49377 });
  using var queued = await health.SendAsync(enqueue);
  if (queued.StatusCode != HttpStatusCode.Accepted) throw new Exception("IIS VM API enqueue failed: " + queued.StatusCode);
  using var queuedJson = JsonDocument.Parse(await queued.Content.ReadAsStringAsync());
  var vmJobId = queuedJson.RootElement.GetProperty("jobId").GetGuid();
  Console.WriteLine("IIS VM job " + vmJobId);
  var vmStart = new ProcessStartInfo(dotnet) { UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true };
  vmStart.ArgumentList.Add(Path.GetFullPath(Path.Combine("src","Agent","bin","Debug","net10.0-windows","Agent.dll")));
  vmStart.Environment["ESC_AGENT_LAB_SERVICE"]="1"; vmStart.Environment["ESC_AGENT_LAB_STDIN_SHUTDOWN"]="1";
  vmStart.Environment["ESC_AGENT_LAB_EXECUTE_IIS"]="DISPOSABLE_VM_ONLY"; vmStart.Environment["ESC_IIS_LAB_PRIVATE_ROOT"]=vmRoot!;
  vmStart.Environment["ESC_AGENT_LAB_CLIENT_PFX"]=clientPath; vmStart.Environment["ESC_AGENT_LAB_CLIENT_PFX_PASSWORD"]=clientPassword; vmStart.Environment["ESC_AGENT_LAB_CA"]=caPath;
  using var vmWorker = Process.Start(vmStart) ?? throw new Exception("Cannot start IIS lab worker.");
  var vmOut=vmWorker.StandardOutput.ReadToEndAsync(); var vmErr=vmWorker.StandardError.ReadToEndAsync();
  string? state = null;
  try {
   for (var i=0; i<120; i++) {
    if(vmWorker.HasExited) throw new Exception("IIS lab worker exited.");
    await using var checkConn=MariaDbConnections.Create(db); await checkConn.OpenAsync();
    await using var check=checkConn.CreateCommand(); check.CommandText="SELECT state FROM provisioning_jobs WHERE job_id=@id"; check.Parameters.AddWithValue("@id",vmJobId.ToString("D"));
    state=(string?)await check.ExecuteScalarAsync();
    if(state is "succeeded" or "needsAttention") break;
    await Task.Delay(250);
   }
  } finally {
   if(!vmWorker.HasExited) { await vmWorker.StandardInput.WriteLineAsync("stop"); try { await vmWorker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); } catch(TimeoutException){vmWorker.Kill(entireProcessTree:true); await vmWorker.WaitForExitAsync();} }
   await Task.WhenAll(vmOut,vmErr);
  }
  if(state != "succeeded") throw new Exception("IIS VM job did not succeed; inspect job " + vmJobId + ", state=" + state);
  var name=IisPoolCreateStep.PoolName(vmJobId); var directory=Path.Combine(Path.GetFullPath(vmRoot!),name);
  using (var checkHttp = new HttpClient(new HttpClientHandler { UseProxy=false })) {
   using var req = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:49377/index.html"); req.Headers.Host=host;
   using var resultHttp=await checkHttp.SendAsync(req);
   if(!resultHttp.IsSuccessStatusCode || await resultHttp.Content.ReadAsStringAsync()!=LabWelcomePageStep.Body) throw new Exception("IIS test page mismatch.");
  }
  var journal=Path.Combine(vmRoot!,"ESCJOB_"+vmJobId.ToString("N")+".jsonl");
  if (!File.ReadAllText(journal).Contains("\"state\":\"accepted\"",StringComparison.Ordinal)) throw new Exception("Missing completion journal.");
  IisSiteActions.Stop(vmJobId,host,49377,directory);
  using (var manager = new ServerManager()) {
   var site=manager.Sites[name];
   if(!IisSiteCreateStep.Matches(site,name,$"*:49377:{host}",directory)) throw new Exception("Test site changed; manual inspection required.");
   var anonymous=manager.GetApplicationHostConfiguration().GetSection("system.webServer/security/authentication/anonymousAuthentication",name);
   if(!string.Equals(anonymous["userName"] as string,"",StringComparison.Ordinal)) throw new Exception("Test anonymous identity changed.");
   anonymous.RevertToParent();
   manager.Sites.Remove(site!); manager.CommitChanges();
  }
  using (var manager = new ServerManager()) {
   var pool=manager.ApplicationPools[name] ?? throw new Exception("Test pool missing.");
   if(pool.AutoStart || pool.ManagedRuntimeVersion != "" || pool.ProcessModel.IdentityType != ProcessModelIdentityType.ApplicationPoolIdentity) throw new Exception("Test pool changed; manual inspection required.");
   if(string.Equals(manager.ApplicationDefaults.ApplicationPoolName,name,StringComparison.OrdinalIgnoreCase) || manager.Sites.Any(site => string.Equals(site.ApplicationDefaults.ApplicationPoolName,name,StringComparison.OrdinalIgnoreCase) || site.Applications.Any(app => string.Equals(app.ApplicationPoolName,name,StringComparison.OrdinalIgnoreCase)))) throw new Exception("Pool is in use.");
   manager.ApplicationPools.Remove(pool); manager.CommitChanges();
  }
  var page=Path.Combine(directory,"index.html");
  if(File.ReadAllText(page)!=LabWelcomePageStep.Body || (File.GetAttributes(page)&FileAttributes.ReparsePoint)!=0) throw new Exception("Test page changed.");
  File.Delete(page); Directory.Delete(directory,recursive:false);
  Console.WriteLine("PASS IIS VM end-to-end create, HTTP verification, journal and guarded cleanup");
 }
 await using (var disableServer = MariaDbConnections.Create(db)) {
  await disableServer.OpenAsync(); await using var command = disableServer.CreateCommand();
  command.CommandText = "UPDATE hosting_servers SET enabled=0 WHERE server_id='server-a'"; await command.ExecuteNonQueryAsync();
 }
 var disabledAgent=await good.PostAsync("https://127.0.0.1:18576/agent/v1/jobs/claim",null);
 if(disabledAgent.StatusCode != HttpStatusCode.Unauthorized) throw new Exception("Disabled agent server accepted.");
 Console.WriteLine("PASS disabled agent rejected");
} finally {
 if(!process.HasExited){
  await process.StandardInput.WriteLineAsync("stop");
  try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
  catch (TimeoutException) { process.Kill(entireProcessTree:true); await process.WaitForExitAsync(); }
 }
 await Task.WhenAll(stdout,stderr);
 if (Environment.GetEnvironmentVariable("ESC_MTLS_DEBUG") == "1") { Console.Error.WriteLine(await stdout); Console.Error.WriteLine(await stderr); }
 foreach (var file in new[] { "ca.cer", "server.pfx", "client.pfx" }) File.Delete(Path.Combine(rootPath, file));
 Directory.Delete(rootPath, recursive:false);
}

return 0;

static async Task VerifyWindowsServiceAsync(string db, Guid jobId, string caPath, string clientPath, string password)
{
 var start = new ProcessStartInfo("powershell.exe")
 {
  UseShellExecute = false, CreateNoWindow = true,
  RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
 };
 foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File",
     Path.GetFullPath(Path.Combine("tests", "Agent-ServiceMtls.ps1")), "-CaPath", caPath, "-ClientPath", clientPath })
  start.ArgumentList.Add(argument);
 start.Environment["ESC_PANEL_TEST_CLIENT_PFX_PASSWORD"] = password;
 using var helper = Process.Start(start) ?? throw new Exception("Could not start the Windows Service smoke helper.");
 var errorOutput = helper.StandardError.ReadToEndAsync();
 try
 {
  var ready = await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40));
  if (ready != "SERVICE_READY") throw new Exception("Windows Service smoke helper did not become ready.");
  for (var i = 0; i < 120; i++)
  {
   if (helper.HasExited) throw new Exception("Windows Service smoke helper exited early.");
   await using var connection = MariaDbConnections.Create(db);
   await connection.OpenAsync();
   await using var command = connection.CreateCommand();
   command.CommandText = "SELECT state FROM provisioning_jobs WHERE job_id=@id";
   command.Parameters.AddWithValue("@id", jobId.ToString("D"));
   if ((string?)await command.ExecuteScalarAsync() == "needsAttention") return;
   await Task.Delay(250);
  }
  throw new Exception("Agent running under Windows Service did not process the mTLS fixture job.");
 }
 finally
 {
  if (!helper.HasExited)
  {
   try { await helper.StandardInput.WriteLineAsync("stop"); }
   finally { helper.StandardInput.Close(); }
   await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
  }
  var diagnostics = await errorOutput;
  if (helper.ExitCode != 0)
   throw new Exception($"Windows Service smoke helper failed ({helper.ExitCode}). {diagnostics}");
 }
}
