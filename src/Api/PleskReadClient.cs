using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Esc.Panel.Core;

namespace Esc.Panel.Api;

public sealed class PleskImportException(string code) : Exception(code) { public string Code { get; } = code; }

/// <summary>Where the importer may connect. The host must be on an administrator-configured allow-list, so the feature cannot be used to probe
/// other hosts. Plain HTTP is refused unless ESC_PANEL_PLESK_ALLOW_HTTP=1 because the key travels in a header.</summary>
public sealed record PleskTarget(string Host, int Port, bool Https)
{
    public static PleskTarget Parse(string? host, int? port, bool? https, IConfiguration config)
    {
        var h = host?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(h) || h.Length > 128 || !h.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) throw new PleskImportException("invalid_host");
        var allowed = (config["ESC_PANEL_PLESK_ALLOWED_HOSTS"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).ToHashSet();
        if (!allowed.Contains(h)) throw new PleskImportException("host_not_allowed");
        var p = port ?? 8443;
        if (p is < 1 or > 65535) throw new PleskImportException("invalid_port");
        var useHttps = https ?? true;
        if (!useHttps && config["ESC_PANEL_PLESK_ALLOW_HTTP"] != "1") throw new PleskImportException("http_not_allowed");
        return new(h, p, useHttps);
    }
}

/// <summary>Read-only Plesk REST v2 client. It can only issue the fixed requests listed in <see cref="Allowed"/>: GET of three collections and the
/// one read-only CLI call. The API key is held for the lifetime of the request only; it is never logged, stored or put in an error message.</summary>
public sealed class PleskReadClient : IDisposable
{
    private readonly HttpClient http;
    private readonly string key;
    private const int MaxBytes = 20 * 1024 * 1024;
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "GET /api/v2/server", "GET /api/v2/clients", "GET /api/v2/domains", "POST /api/v2/cli/service_plan/call"
    };
    private const string PlanListBody = "{\"params\":[\"--list\"]}";

    public PleskReadClient(PleskTarget target, string apiKey, string? tlsPinSha256, HttpMessageHandler? handler = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > 256 || apiKey.Any(c => c <= ' ' || c > '~')) throw new PleskImportException("invalid_key");
        key = apiKey.Trim();
        handler ??= BuildHandler(tlsPinSha256);
        http = new HttpClient(handler, true)
        {
            BaseAddress = new Uri((target.Https ? "https://" : "http://") + target.Host + ":" + target.Port),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    private static HttpMessageHandler BuildHandler(string? pin)
    {
        var h = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false };
        if (!string.IsNullOrWhiteSpace(pin))
        {
            var expected = pin.Replace(":", "").Trim().ToUpperInvariant();
            // A pinned certificate (typically Plesk's self-signed one) is accepted by SHA-256 fingerprint; everything else needs normal validation.
            h.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, errors) =>
                errors == SslPolicyErrors.None || (cert is not null && Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())) == expected);
        }
        return h;
    }

    private async Task<string> SendAsync(HttpMethod method, string path, string? body, CancellationToken token)
    {
        if (!Allowed.Contains(method.Method + " " + path) || (method == HttpMethod.Post && body != PlanListBody)) throw new InvalidOperationException("Request not allowed.");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("X-API-Key", key);
        request.Headers.Accept.ParseAdd("application/json");
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token); }
        catch (HttpRequestException) { throw new PleskImportException("connect_failed"); }
        catch (TaskCanceledException) when (!token.IsCancellationRequested) { throw new PleskImportException("timeout"); }
        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) throw new PleskImportException("unauthorized");
            if (!response.IsSuccessStatusCode) throw new PleskImportException("bad_response");
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920]; int n;
            while ((n = await stream.ReadAsync(chunk, token)) > 0)
            {
                buffer.Write(chunk, 0, n);
                if (buffer.Length > MaxBytes) throw new PleskImportException("response_too_large");
            }
            return Encoding.UTF8.GetString(buffer.ToArray());
        }
    }

    public async Task<string> TestAsync(CancellationToken token)
    {
        using var doc = Parse(await SendAsync(HttpMethod.Get, "/api/v2/server", null, token));
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("platform", out var p) ? p.GetString() ?? "ok" : "ok";
    }

    public async Task<PleskSnapshot> ReadSnapshotAsync(CancellationToken token)
    {
        var clients = ParseClients(await SendAsync(HttpMethod.Get, "/api/v2/clients", null, token));
        var domains = ParseDomains(await SendAsync(HttpMethod.Get, "/api/v2/domains", null, token));
        IReadOnlyList<string> plans = Array.Empty<string>();
        try { plans = ParsePlanList(await SendAsync(HttpMethod.Post, "/api/v2/cli/service_plan/call", PlanListBody, token)); }
        catch (PleskImportException) { /* plan names also come from the domains; the CLI list is a bonus */ }
        return new(clients, domains, plans);
    }

    private static JsonDocument Parse(string text)
    {
        try { return JsonDocument.Parse(text); } catch (JsonException) { throw new PleskImportException("bad_response"); }
    }

    // Parsers are tolerant: Plesk versions differ in optional fields. Unknown or missing fields become null, never an exception.
    public static IReadOnlyList<PleskClientRecord> ParseClients(string json)
    {
        using var doc = Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new PleskImportException("bad_response");
        var list = new List<PleskClientRecord>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            var id = Int(e, "id"); if (id is null) continue;
            list.Add(new(id.Value, Str(e, "login") ?? "", Str(e, "name") ?? "", Str(e, "email"), Str(e, "company"), Str(e, "phone"),
                Str(e, "type") ?? "", Str(e, "status"), Int(e, "owner_id") ?? NestedInt(e, "owner_client", "id")));
        }
        return list;
    }

    public static IReadOnlyList<PleskDomainRecord> ParseDomains(string json)
    {
        using var doc = Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new PleskImportException("bad_response");
        var list = new List<PleskDomainRecord>();
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            var id = Int(e, "id"); var name = Str(e, "name") ?? Str(e, "ascii_name");
            if (id is null || name is null) continue;
            var plan = Str(e, "plan_name") ?? (e.TryGetProperty("plan", out var p) && p.ValueKind == JsonValueKind.Object ? Str(p, "name") : Str(e, "plan"));
            list.Add(new(id.Value, name, Int(e, "base_domain_id") ?? 0,
                Int(e, "owner_client_id") ?? NestedInt(e, "owner_client", "id") ?? Int(e, "client_id"), plan, Str(e, "status")));
        }
        return list;
    }

    public static IReadOnlyList<string> ParsePlanList(string json)
    {
        using var doc = Parse(json);
        var stdout = doc.RootElement.ValueKind == JsonValueKind.Object ? Str(doc.RootElement, "stdout") : null;
        return (stdout ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.Length <= 200 && !l.Any(char.IsControl)).ToList();
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v.ValueKind switch
        { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null } : null;
    private static long? Int(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var m) ? m : null;
    }
    private static long? NestedInt(JsonElement e, string outer, string inner) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(outer, out var o) && o.ValueKind == JsonValueKind.Object ? Int(o, inner) : null;

    public void Dispose() => http.Dispose();
}
