using Microsoft.AspNetCore.Server.Kestrel.Https;
using System.Security.Cryptography.X509Certificates;
using MySqlConnector;
using Microsoft.AspNetCore.RateLimiting;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Esc.Panel.Core;
using Esc.Panel.Data;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 65536);
builder.Services.AddRateLimiter(options => {
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("local-login", limiter => { limiter.PermitLimit = 5; limiter.Window = TimeSpan.FromMinutes(1); limiter.QueueLimit = 0; });
});
var config = builder.Configuration;
var experimentalAuth = config["ESC_PANEL_EXPERIMENTAL_AUTH"] == "1";
MariaDbAccountStore? accounts = null;
MariaDbPrincipalStore? principals = null;
MariaDbAuditStore? audit = null;
MariaDbTelemetryStore? telemetry = null;
MariaDbJobQueue? jobs = null;
MariaDbCustomerStore? customerStore = null;
SessionTokenService? tokens = null;
if (experimentalAuth)
{
    var db = config["ESC_PANEL_DATABASE"];
    var secret = config["ESC_PANEL_JWT_KEY"];
    if (string.IsNullOrWhiteSpace(db) || string.IsNullOrWhiteSpace(secret)) throw new InvalidOperationException("Experimental authentication requires database and JWT key configuration.");
    byte[] key;
    try { key = Convert.FromBase64String(secret); } catch (FormatException) { throw new InvalidOperationException("Invalid JWT key encoding."); }
    tokens = new SessionTokenService(key, "esc-panel-alpha", "esc-panel-alpha");
    CryptographicOperations.ZeroMemory(key);
    accounts = new MariaDbAccountStore(db);
    principals = new MariaDbPrincipalStore(db);
    audit = new MariaDbAuditStore(db);
    telemetry = new MariaDbTelemetryStore(db);
    jobs = new MariaDbJobQueue(db);
    customerStore = new MariaDbCustomerStore(db);
}
var agentMtls = config["ESC_PANEL_EXPERIMENTAL_AGENT_MTLS"] == "1";
MariaDbAgentStore? agents = null;
MariaDbJobLeases? leases = null;
if (agentMtls)
{
    if (!experimentalAuth) throw new InvalidOperationException("Local agent test requires experimental authentication configuration.");
    var db = config["ESC_PANEL_DATABASE"]!;
    var database = new MySqlConnectionStringBuilder(db);
    var labPort = config["ESC_PANEL_LAB_TEST_PORT"] == "23317" ? 23317u : 23316u;
    if (database.Server != "127.0.0.1" || database.Port != labPort || database.Database != "esc_panel_test") throw new InvalidOperationException("Agent mTLS is limited to the disposable local test database.");
    var rootPath = config["ESC_PANEL_AGENT_CA"] ?? throw new InvalidOperationException("Missing agent test CA.");
    var serverPath = config["ESC_PANEL_TLS_PFX"] ?? throw new InvalidOperationException("Missing local TLS certificate.");
    var serverPassword = config["ESC_PANEL_TLS_PFX_PASSWORD"] ?? throw new InvalidOperationException("Missing local TLS certificate password.");
    var rootCert = X509CertificateLoader.LoadCertificateFromFile(rootPath);
    var serverCert = X509CertificateLoader.LoadPkcs12FromFile(serverPath, serverPassword, X509KeyStorageFlags.UserKeySet);
    builder.Services.AddSingleton(new LabCertificates(rootCert, serverCert));
    agents = new MariaDbAgentStore(db);
    leases = new MariaDbJobLeases(db);
    builder.WebHost.ConfigureKestrel(options => {
        options.Listen(IPAddress.Loopback, 18575);
        options.Listen(IPAddress.Loopback, 18576, listen => listen.UseHttps(https => {
            https.ServerCertificate = serverCert;
            https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
            https.ClientCertificateValidation = (certificate, _, _) => certificate is not null && AgentCertificateValidator.Validate(certificate, rootCert, Convert.ToHexString(SHA256.HashData(certificate.RawData)), DateTimeOffset.UtcNow);
        }));
    });
}
var app = builder.Build();
if (agentMtls) _ = app.Services.GetRequiredService<LabCertificates>();
var expected = config["ESC_PANEL_DEV_KEY"];
app.Use(async (context, next) =>
{
    var remote = context.Connection.RemoteIpAddress;
    if (remote is null || !IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote))
    { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
    if (context.Request.Path.StartsWithSegments("/api/v1/validate") || context.Request.Path.StartsWithSegments("/api/v1/metrics"))
    {
        var supplied = context.Request.Headers["X-ESC-Dev-Key"].ToString();
        if (string.IsNullOrEmpty(expected) || expected.Length < 32 || !KeyMatches(expected, supplied))
        { app.Logger.LogWarning("Validation denied. TraceId={TraceId}", context.TraceIdentifier); context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
    }
    await next();
});
app.UseRateLimiter();
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapGet("/api/v1/health", () => Results.Ok(new { status = "ok", version = "0.1.0-alpha", provisioning = false }));
app.MapGet("/api/v1/metrics/services", () => Results.Ok(WindowsServiceStatus.Collect()));
app.MapGet("/api/v1/metrics/host", async (CancellationToken token) => Results.Ok(await HostMetrics.CollectAsync(token)));
app.MapPost("/api/v1/validate/site", (SiteRequest request, HttpContext context, ILogger<Program> log) =>
{
    var errors = SiteValidator.Validate(request);
    log.LogInformation("Site validation completed. TraceId={TraceId} Valid={Valid}", context.TraceIdentifier, errors.Count == 0);
    return errors.Count == 0 ? Results.Ok(new { valid = true }) : Results.ValidationProblem(errors);
});
if (experimentalAuth)
{
    app.MapPost("/api/v1/auth/login", async (LoginRequest request, CancellationToken token) =>
    {
        var account = await accounts!.VerifyAsync(request.Username, request.Password, token);
        await audit!.AppendAsync(new AuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, account?.Id.ToString("D") ?? "anonymous", "auth.login", null, account is null ? "denied" : "success", Guid.NewGuid()), token);
        return account is null ? Results.Unauthorized() : Results.Ok(new { accessToken = tokens!.Issue(account.Id, TimeSpan.FromMinutes(10)), expiresIn = 600 });
    }).RequireRateLimiting("local-login");
    app.MapPost("/api/v1/tenants/{tenantId}/jobs", async (string tenantId, SiteCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var id = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? tokens!.Validate(authorization[7..]) : null;
        if (id is null) { await LogDecision("anonymous", "jobs.access", "denied", token); return Results.Unauthorized(); }
        var principal = await principals!.LoadAsync(id.Value, token);
        if (principal is null) { await LogDecision(id.Value.ToString("D"), "jobs.access", "denied", token); return Results.Unauthorized(); }
        if (!AccessControl.CanAccess(principal, PanelPermission.SiteManage, tenantId)) { await LogDecision(principal.SubjectId, "jobs.create", "denied", token); return Results.StatusCode(StatusCodes.Status403Forbidden); }
        var input = new QueueSiteRequest(tenantId, principal.SubjectId, request.ServerId ?? "", request.Platform ?? "", context.Request.Headers["Idempotency-Key"].ToString(), new SiteRequest(request.Name, request.Hostname, request.Port));
        try {
            var result = await jobs!.EnqueueAuthorizedSiteAsync(input, id.Value, token);
            return Results.Json(new { result.JobId, result.Existing, result.State }, statusCode: StatusCodes.Status202Accepted);
        }
        catch (ArgumentException) { await LogDecision(principal.SubjectId, "jobs.create", "failure", token); return Results.BadRequest(); }
        catch (AuthorizationRevokedException) { await LogDecision(principal.SubjectId, "jobs.create", "denied", token); return Results.StatusCode(StatusCodes.Status403Forbidden); }
        catch (ServerNotAssignedException) { await LogDecision(principal.SubjectId, "jobs.create", "denied", token); return Results.StatusCode(StatusCodes.Status403Forbidden); }
        catch (IdempotencyConflictException) { await LogDecision(principal.SubjectId, "jobs.create", "failure", token); return Results.Conflict(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/jobs", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var id = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? tokens!.Validate(authorization[7..]) : null;
        if (id is null) { await LogDecision("anonymous", "jobs.access", "denied", token); return Results.Unauthorized(); }
        var principal = await principals!.LoadAsync(id.Value, token);
        if (principal is null) { await LogDecision(id.Value.ToString("D"), "jobs.access", "denied", token); return Results.Unauthorized(); }
        if (!AccessControl.CanAccess(principal, PanelPermission.SiteRead, tenantId)) { await LogDecision(principal.SubjectId, "jobs.read", "denied", token); return Results.StatusCode(StatusCodes.Status403Forbidden); }
        try { var result = await jobs!.GetRecentAsync(tenantId, token); await LogDecision(principal.SubjectId, "jobs.read", "success", token); return Results.Ok(result); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/jobs/{jobId:guid}", async (string tenantId, Guid jobId, HttpContext context, CancellationToken token) =>
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var id = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? tokens!.Validate(authorization[7..]) : null;
        if (id is null) { await LogDecision("anonymous", "job.read", "denied", token); return Results.Unauthorized(); }
        var principal = await principals!.LoadAsync(id.Value, token);
        if (principal is null) { await LogDecision(id.Value.ToString("D"), "job.read", "denied", token); return Results.Unauthorized(); }
        if (!AccessControl.CanAccess(principal, PanelPermission.SiteRead, tenantId)) { await LogDecision(principal.SubjectId, "job.read", "denied", token); return Results.StatusCode(StatusCodes.Status403Forbidden); }
        try
        {
            var result = await jobs!.GetAsync(tenantId, jobId, token);
            await LogDecision(principal.SubjectId, "job.read", result is null ? "not_found" : "success", token);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapGet("/api/v1/tenants/{tenantId}/servers/{serverId}/metrics", async (string tenantId, string serverId, HttpContext context, CancellationToken token) =>
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var id = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? tokens!.Validate(authorization[7..]) : null;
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
    async Task<AccessPrincipal?> AdminOnly(HttpContext context, string action, CancellationToken token)
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var id = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? tokens!.Validate(authorization[7..]) : null;
        if (id is null) { await LogDecision("anonymous", action, "denied", token); context.Items["status"] = 401; return null; }
        var principal = await principals!.LoadAsync(id.Value, token);
        if (principal is null) { await LogDecision(id.Value.ToString("D"), action, "denied", token); context.Items["status"] = 401; return null; }
        if (principal.Role != PanelRole.Admin) { await LogDecision(principal.SubjectId, action, "denied", token); context.Items["status"] = 403; return null; }
        return principal;
    }
    IResult Denied(HttpContext context) => Results.StatusCode((int)(context.Items["status"] ?? 401));
    app.MapGet("/api/v1/customers", async (HttpContext context, CancellationToken token) =>
    {
        var admin = await AdminOnly(context, "customers.read", token); if (admin is null) return Denied(context);
        return Results.Ok((await customerStore!.ListAsync(token)).Select(c => new { tenantId = c.TenantId, contactName = c.ContactName, email = c.Email, username = c.Username, status = c.Status, createdUtc = c.CreatedUtc }));
    });
    app.MapPost("/api/v1/customers", async (CustomerCreateRequest request, HttpContext context, CancellationToken token) =>
    {
        var admin = await AdminOnly(context, "customer.create", token); if (admin is null) return Denied(context);
        try { await customerStore!.CreateAsync(request.ContactName ?? "", request.Email ?? "", request.Username ?? "", request.Password ?? "", admin.SubjectId, token); return Results.Created("/api/v1/customers/" + request.Username, new { tenantId = request.Username }); }
        catch (ArgumentException) { return Results.BadRequest(); }
        catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.DuplicateKeyEntry) { return Results.Conflict(); }
    });
    app.MapPut("/api/v1/customers/{tenantId}", async (string tenantId, CustomerContactRequest request, HttpContext context, CancellationToken token) =>
    {
        var admin = await AdminOnly(context, "customer.update", token); if (admin is null) return Denied(context);
        try { return await customerStore!.UpdateContactAsync(tenantId, request.ContactName ?? "", request.Email ?? "", admin.SubjectId, token) ? Results.NoContent() : Results.NotFound(); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPut("/api/v1/customers/{tenantId}/status", async (string tenantId, CustomerStatusRequest request, HttpContext context, CancellationToken token) =>
    {
        var admin = await AdminOnly(context, "customer.status", token); if (admin is null) return Denied(context);
        try { return await customerStore!.SetStatusAsync(tenantId, request.Status ?? "", admin.SubjectId, token) ? Results.NoContent() : Results.NotFound(); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapDelete("/api/v1/customers/{tenantId}", async (string tenantId, HttpContext context, CancellationToken token) =>
    {
        var admin = await AdminOnly(context, "customer.remove", token); if (admin is null) return Denied(context);
        return await customerStore!.RemoveAsync(tenantId, admin.SubjectId, token) ? Results.NoContent() : Results.NotFound();
    });
    app.MapGet("/api/v1/auth/me", async (HttpContext context, CancellationToken token) =>
    {
        var authorization = context.Request.Headers.Authorization.ToString();
        var id = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? tokens!.Validate(authorization[7..]) : null;
        if (id is null) return Results.Unauthorized();
        var principal = await principals!.LoadAsync(id.Value, token);
        return principal is null ? Results.Unauthorized() : Results.Ok(new { id = principal.SubjectId, role = principal.Role.ToString(), tenants = principal.TenantIds });
    });
}
if (agentMtls)
{
    app.MapPost("/agent/v1/telemetry", async (AgentTelemetry snapshot, HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        try { return await telemetry!.PutAsync(identity.ServerId, snapshot, token) ? Results.NoContent() : Results.Unauthorized(); }
        catch (ArgumentException) { return Results.BadRequest(); }
    });
    app.MapPost("/agent/v1/jobs/claim", async (HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        var lease = await leases!.TryClaimAsync(identity.ServerId, identity.Platform, token);
        return lease is null ? Results.NoContent() : Results.Ok(lease);
    });
    app.MapPost("/agent/v1/jobs/{jobId:guid}/complete", async (Guid jobId, AgentCompletion request, HttpContext context, CancellationToken token) =>
    {
        var identity = await FindAgent(context, token);
        if (identity is null) return Results.Unauthorized();
        // Success is only enabled for an explicit local, disposable-VM lab.
        if (request.VerifiedSuccess && config["ESC_PANEL_LAB_IIS_SUCCESS"] != "DISPOSABLE_VM_ONLY") return Results.Conflict();
        return await leases!.CompleteAsync(identity.ServerId, jobId, request.LeaseToken, request.VerifiedSuccess, token)
            ? Results.Ok(new { state = request.VerifiedSuccess ? "succeeded" : "needsAttention" }) : Results.Conflict();
    });
}
if (agentMtls && config["ESC_PANEL_LAB_STDIN_SHUTDOWN"] == "1")
    _ = Task.Run(async () => { await Console.In.ReadLineAsync(); app.Lifetime.StopApplication(); });
app.Run();
async Task<AgentIdentity?> FindAgent(HttpContext context, CancellationToken token)
{
    if (!context.Request.IsHttps || context.Connection.LocalPort != 18576) return null;
    var cert = await context.Connection.GetClientCertificateAsync(token);
    if (cert is null) return null;
    var identity = await agents!.FindByCertificateAsync(Convert.ToHexString(SHA256.HashData(cert.RawData)), token);
    if (identity is null) await LogDecision("anonymous", "agent.auth", "denied", token);
    return identity;
}
async Task LogDecision(string actor, string action, string outcome, CancellationToken token) => await audit!.AppendAsync(new AuditEvent(Guid.NewGuid(), DateTimeOffset.UtcNow, actor, action, null, outcome, Guid.NewGuid()), token);
static bool KeyMatches(string expected, string actual) => CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(actual)));
public sealed class LabCertificates(X509Certificate2 root, X509Certificate2 server) : IDisposable
{
    public void Dispose() { server.Dispose(); root.Dispose(); }
}
public record AgentCompletion(Guid LeaseToken, bool VerifiedSuccess);
public record CustomerCreateRequest(string? ContactName, string? Email, string? Username, string? Password);
public record CustomerContactRequest(string? ContactName, string? Email);
public record CustomerStatusRequest(string? Status);
public record LoginRequest(string? Username, string? Password);
public record SiteCreateRequest(string? ServerId, string? Platform, string? Name, string? Hostname, int Port);
public partial class Program;
