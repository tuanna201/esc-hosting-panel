using Esc.Panel.Data;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

internal static class WindowsIisAcceptance
{
    private sealed record Site(Guid JobId, string Hostname);
    internal sealed record FileManagerFixture(HttpClient Api, string TenantId, string Nonce);

    private static async Task<bool> ServesWelcomePageAsync(HttpClient http, string hostname)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:49377/index.html");
        request.Headers.Host = hostname;
        try
        {
            using var response = await http.SendAsync(request);
            return response.StatusCode == HttpStatusCode.OK &&
                await response.Content.ReadAsStringAsync() == "ESC hosting lab test";
        }
        catch (HttpRequestException) { return false; }
    }

    internal static async Task RunAsync(string db, string root, string manifest, string ca, string pfx, string password,
        bool rejectFsrm = false, Func<string, Task>? changeSubscriptionStatus = null, FileManagerFixture? fileManager = null)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new InvalidOperationException("An elevated disposable Windows runner is required.");

        var sid = identity.User ?? throw new InvalidOperationException("Missing test identity.");
        var security = new DirectorySecurity();
        security.SetOwner(sid);
        security.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { sid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                     new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(root).Create(security);
        var sites = JsonSerializer.Deserialize<Site[]>(await File.ReadAllTextAsync(manifest), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        if (sites?.Length != (rejectFsrm ? 1 : 2) || sites.Any(site => site.JobId == Guid.Empty ||
                !site.Hostname.EndsWith(".example.invalid", StringComparison.Ordinal)))
            throw new InvalidOperationException("Expected two isolated browser jobs.");

        var start = new ProcessStartInfo("dotnet") {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(Path.GetFullPath("src/Agent/bin/Release/net10.0-windows/Agent.dll"));
        foreach (var name in start.Environment.Keys.Where(key => key.StartsWith("ESC_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        start.Environment["ESC_AGENT_LAB_SERVICE"] = "1";
        start.Environment["ESC_AGENT_LAB_STDIN_SHUTDOWN"] = "1";
        start.Environment["ESC_AGENT_LAB_EXECUTE_IIS"] = "DISPOSABLE_VM_ONLY";
        if (changeSubscriptionStatus is not null)
        {
            start.Environment["ESC_AGENT_LAB_EXECUTE_WEBSITE_OPS"] = "DISPOSABLE_VM_ONLY";
            start.Environment["ESC_IIS_LAB_CONFIRM"] = "DISPOSABLE_VM_ONLY";
        }
        if (!rejectFsrm)
        {
            start.Environment["ESC_AGENT_LAB_FSRM"] = "DISPOSABLE_VM_ONLY";
            start.Environment["ESC_FSRM_LAB_CONFIRM"] = "DISPOSABLE_VM_ONLY";
        }
        if (fileManager is not null) start.Environment["ESC_AGENT_LAB_FILE_MANAGER"] = "DISPOSABLE_VM_ONLY";
        start.Environment["ESC_IIS_LAB_PRIVATE_ROOT"] = root;
        start.Environment["ESC_AGENT_LAB_CLIENT_PFX"] = pfx;
        start.Environment["ESC_AGENT_LAB_CLIENT_PFX_PASSWORD"] = password;
        start.Environment["ESC_AGENT_LAB_CA"] = ca;
        using var agent = Process.Start(start) ?? throw new InvalidOperationException("Agent did not start.");
        var output = agent.StandardOutput.ReadToEndAsync();
        var errors = agent.StandardError.ReadToEndAsync();
        try
        {
            await using var connection = MariaDbConnections.Create(db);
            await connection.OpenAsync();
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false });
            http.Timeout = TimeSpan.FromSeconds(5);
            foreach (var site in sites)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT CASE WHEN state IN ('succeeded','needsAttention') AND (lease_token IS NOT NULL OR lease_until_utc IS NOT NULL)
                           THEN 'uncleared-lease' ELSE state END
                    FROM provisioning_jobs WHERE job_id=@job AND hostname=@host
                    """;
                command.Parameters.AddWithValue("@job", site.JobId.ToString("D"));
                command.Parameters.AddWithValue("@host", site.Hostname);
                string? state = null;
                for (var attempt = 0; attempt < 120; attempt++)
                {
                    if (agent.HasExited) throw new InvalidOperationException("Agent exited early.");
                    state = (string?)await command.ExecuteScalarAsync();
                    if (state is not ("queued" or "leased")) break;
                    await Task.Delay(1000);
                }
                var expected = rejectFsrm ? "needsAttention" : "succeeded";
                if (state != expected) throw new InvalidOperationException($"Expected {expected} for {site.Hostname}: {state}");
                var journal = Path.Combine(root, $"ESCJOB_{site.JobId:N}.jsonl");
                string receipt = "";
                for (var attempt = 0; attempt < 20; attempt++)
                {
                    receipt = await File.ReadAllTextAsync(journal);
                    if (receipt.Contains("\"state\":\"accepted\"", StringComparison.Ordinal)) break;
                    await Task.Delay(100);
                }
                if (!receipt.Contains("\"state\":\"accepted\"", StringComparison.Ordinal))
                    throw new InvalidOperationException("Agent completion receipt is missing.");
                if (rejectFsrm)
                {
                    if (!receipt.Contains("fsrm-execution-disabled", StringComparison.Ordinal) ||
                        receipt.Contains("site-started", StringComparison.Ordinal))
                        throw new InvalidOperationException("FSRM rejection did not stop IIS setup.");
                    Console.WriteLine($"PASS Agent reports needsAttention and clears lease after FSRM rejection for {site.Hostname}");
                    continue;
                }
                if (!await ServesWelcomePageAsync(http, site.Hostname))
                    throw new InvalidOperationException($"IIS response mismatch for {site.Hostname}.");
                Console.WriteLine($"PASS Windows Agent succeeded and IIS HTTP 200 for {site.Hostname}");
            }

            if (changeSubscriptionStatus is not null)
            {
                foreach (var (status, operation, shouldServe) in new[]
                         { ("suspended", "stop", false), ("active", "start", true) })
                {
                    await changeSubscriptionStatus(status);
                    foreach (var site in sites)
                    {
                        await using var command = connection.CreateCommand();
                        command.CommandText = """
                            SELECT state FROM website_operations
                            WHERE site_id=@site AND operation_kind=@operation ORDER BY created_utc DESC LIMIT 1
                            """;
                        command.Parameters.AddWithValue("@site", site.JobId.ToString("D"));
                        command.Parameters.AddWithValue("@operation", operation);
                        string? state = null;
                        for (var attempt = 0; attempt < 90; attempt++)
                        {
                            if (agent.HasExited) throw new InvalidOperationException("Agent exited early.");
                            state = (string?)await command.ExecuteScalarAsync();
                            if (state is "succeeded" or "needsAttention") break;
                            await Task.Delay(1000);
                        }
                        if (state != "succeeded") throw new InvalidOperationException($"Expected IIS {operation} for {site.Hostname}: {state}.");
                        if (await ServesWelcomePageAsync(http, site.Hostname) != shouldServe)
                            throw new InvalidOperationException($"IIS HTTP did not reflect {operation} for {site.Hostname}.");
                        Console.WriteLine($"PASS subscription {status}: Agent {operation} and IIS HTTP verified for {site.Hostname}");
                    }
                }
            }

            if (fileManager is not null)
            {
                if (sites.Length < 2) throw new InvalidOperationException("File Manager isolation needs two sites.");
                await RunFileManagerAsync(connection, http, agent, fileManager, sites[0], sites[1]);
            }
        }
        catch
        {
            foreach (var path in Directory.EnumerateFiles(root, "ESCJOB_*.jsonl"))
                Console.Error.WriteLine(await File.ReadAllTextAsync(path));
            throw;
        }
        finally
        {
            if (!agent.HasExited)
            {
                await agent.StandardInput.WriteLineAsync("stop");
                try { await agent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
                catch (TimeoutException) { agent.Kill(entireProcessTree: true); await agent.WaitForExitAsync(); }
            }
            Console.WriteLine(await output);
            Console.Error.WriteLine(await errors);
        }
    }

    private static async Task RunFileManagerAsync(MySqlConnector.MySqlConnection connection, HttpClient http, Process agent,
        FileManagerFixture fixture, Site siteA, Site siteB)
    {
        var siteIdA = await SiteIdAsync(connection, siteA.JobId);
        var siteIdB = await SiteIdAsync(connection, siteB.JobId);
        var filesPath = (Guid site) => $"/api/v1/tenants/{fixture.TenantId}/websites/{site:D}/files";
        var dir = "fm-" + fixture.Nonce[..8];

        // Binary payload covers every byte value, so any text re-encoding or newline translation fails the digest.
        var blob = new byte[64 * 1024];
        RandomNumberGenerator.Fill(blob);
        for (var i = 0; i < 256; i++) blob[i] = (byte)i;
        var empty = Array.Empty<byte>();
        var note = Encoding.UTF8.GetBytes("Xin ch\u00e0o ESC\r\n\u0000end");

        async Task<(HttpStatusCode Status, Guid Id)> Queue(Guid site, string kind, string path, string? destination = null, byte[]? content = null)
        {
            using var response = await fixture.Api.PostAsJsonAsync(filesPath(site), new
            {
                kind, relativePath = path, destinationPath = destination,
                contentBase64 = content is null ? null : Convert.ToBase64String(content)
            });
            if (response.StatusCode != HttpStatusCode.Accepted) return (response.StatusCode, Guid.Empty);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return (response.StatusCode, json.RootElement.GetProperty("operationId").GetGuid());
        }

        async Task<(string State, string? Error)> Wait(Guid id)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT state,error_code FROM website_file_operations WHERE operation_id=@id";
            command.Parameters.AddWithValue("@id", id.ToString("D"));
            // The lab Agent claims one file job per 10-second polling cycle.
            for (var attempt = 0; attempt < 180; attempt++)
            {
                if (agent.HasExited) throw new InvalidOperationException("Agent exited early.");
                await using var reader = await command.ExecuteReaderAsync();
                if (!await reader.ReadAsync()) throw new InvalidOperationException("File operation row is missing.");
                var state = reader.GetString(0);
                if (state is not ("queued" or "leased")) return (state, reader.IsDBNull(1) ? null : reader.GetString(1));
                await reader.CloseAsync();
                await Task.Delay(1000);
            }
            throw new TimeoutException($"File operation {id:D} did not finish.");
        }

        async Task Succeed(string kind, string path, string? destination = null, byte[]? content = null)
        {
            var (status, id) = await Queue(siteIdA, kind, path, destination, content);
            if (status != HttpStatusCode.Accepted) throw new InvalidOperationException($"{kind} {path} was not queued: {status}.");
            var (state, error) = await Wait(id);
            if (state != "succeeded") throw new InvalidOperationException($"{kind} {path} ended {state}/{error}.");
        }

        async Task<byte[]> Download(string path)
        {
            var (status, id) = await Queue(siteIdA, "read", path);
            if (status != HttpStatusCode.Accepted) throw new InvalidOperationException($"read {path} was not queued: {status}.");
            var (state, error) = await Wait(id);
            if (state != "succeeded") throw new InvalidOperationException($"read {path} ended {state}/{error}.");
            using var response = await fixture.Api.GetAsync(filesPath(siteIdA) + $"/{id:D}/result");
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var value = json.RootElement.GetProperty("contentBase64");
            return value.ValueKind == JsonValueKind.Null ? Array.Empty<byte>() : Convert.FromBase64String(value.GetString()!);
        }

        async Task<(HttpStatusCode Status, byte[] Body)> Http(string path)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:49377/" + path);
            request.Headers.Host = siteA.Hostname;
            using var response = await http.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsByteArrayAsync());
        }

        async Task SameBytes(string path, byte[] expected, string label)
        {
            if (!SHA256.HashData(await Download(path)).AsSpan().SequenceEqual(SHA256.HashData(expected)))
                throw new InvalidOperationException($"Agent download digest mismatch: {label}.");
            var (status, body) = await Http(path);
            if (status != HttpStatusCode.OK || !body.AsSpan().SequenceEqual(expected))
                throw new InvalidOperationException($"IIS response mismatch: {label} ({status}).");
        }

        async Task Rejected(string kind, string path, string? destination, byte[]? content, string error, string label)
        {
            var (status, id) = await Queue(siteIdA, kind, path, destination, content);
            if (status != HttpStatusCode.Accepted) throw new InvalidOperationException($"{label} was not queued: {status}.");
            var (state, code) = await Wait(id);
            if (state != "failed" || code != error) throw new InvalidOperationException($"{label}: expected failed/{error}, got {state}/{code}.");
            using var result = await fixture.Api.GetAsync(filesPath(siteIdA) + $"/{id:D}/result");
            if (result.StatusCode != HttpStatusCode.Conflict) throw new InvalidOperationException($"{label} exposed a result: {result.StatusCode}.");
        }

        await Succeed("mkdir", dir);
        await Succeed("mkdir", dir + "/src");
        await Succeed("mkdir", dir + "/src/sub");
        await Succeed("upload", dir + "/src/blob.png", content: blob);
        await Succeed("upload", dir + "/src/empty.txt", content: empty);
        await Succeed("upload", dir + "/src/sub/note.txt", content: note);
        await SameBytes(dir + "/src/blob.png", blob, "uploaded binary");
        await SameBytes(dir + "/src/empty.txt", empty, "uploaded empty file");
        await SameBytes(dir + "/src/sub/note.txt", note, "uploaded UTF-8 note");
        Console.WriteLine($"PASS File Manager upload/download byte-for-byte round trip and IIS HTTP for {siteA.Hostname}");

        await Succeed("copy", dir + "/src/blob.png", dir + "/copy.png");
        await SameBytes(dir + "/copy.png", blob, "copied file");
        await Succeed("copy", dir + "/src", dir + "/src-copy");
        await SameBytes(dir + "/src-copy/blob.png", blob, "copied tree binary");
        await SameBytes(dir + "/src-copy/empty.txt", empty, "copied tree empty file");
        await SameBytes(dir + "/src-copy/sub/note.txt", note, "copied tree note");
        Console.WriteLine($"PASS File Manager file and tree copy match the source over IIS for {siteA.Hostname}");

        await Succeed("compress", dir + "/src", dir + "/src.zip");
        var archiveBytes = await Download(dir + "/src.zip");
        using (var archive = new ZipArchive(new MemoryStream(archiveBytes), ZipArchiveMode.Read))
        {
            var entries = archive.Entries.Where(e => !e.FullName.EndsWith('/')).ToDictionary(e => e.FullName);
            var expected = new Dictionary<string, byte[]> { ["src/blob.png"] = blob, ["src/empty.txt"] = empty, ["src/sub/note.txt"] = note };
            if (!entries.Keys.Order().SequenceEqual(expected.Keys.Order())) throw new InvalidOperationException("ZIP entry names differ.");
            foreach (var (name, bytes) in expected)
            {
                await using var stream = entries[name].Open();
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                if (!copy.ToArray().AsSpan().SequenceEqual(bytes)) throw new InvalidOperationException($"ZIP entry bytes differ: {name}.");
            }
        }
        await Succeed("extract", dir + "/src.zip", dir + "/unzipped");
        await SameBytes(dir + "/unzipped/src/blob.png", blob, "extracted binary");
        await SameBytes(dir + "/unzipped/src/empty.txt", empty, "extracted empty file");
        await SameBytes(dir + "/unzipped/src/sub/note.txt", note, "extracted note");
        Console.WriteLine($"PASS File Manager ZIP compress and extract into a new directory match the source over IIS for {siteA.Hostname}");

        // Destination collisions must fail without touching the existing target.
        await Rejected("copy", dir + "/src/empty.txt", dir + "/copy.png", null, "io-conflict", "copy over existing file");
        await Rejected("upload", dir + "/copy.png", null, note, "io-conflict", "upload over existing file");
        await Rejected("extract", dir + "/src.zip", dir + "/unzipped", null, "io-conflict", "extract into existing directory");
        await Rejected("compress", dir + "/src", dir + "/src.zip", null, "io-conflict", "compress over existing ZIP");
        var (afterStatus, afterBody) = await Http(dir + "/copy.png");
        if (afterStatus != HttpStatusCode.OK || !afterBody.AsSpan().SequenceEqual(blob))
            throw new InvalidOperationException("A rejected overwrite changed the existing target.");
        Console.WriteLine("PASS File Manager overwrite attempts fail with io-conflict and keep the existing target");

        // A result belongs to its own tenant and site, and only a succeeded job has one.
        var (_, readId) = await Queue(siteIdA, "read", dir + "/src/sub/note.txt");
        if ((await Wait(readId)).State != "succeeded") throw new InvalidOperationException("Probe read did not succeed.");
        using (var wrongSite = await fixture.Api.GetAsync(filesPath(siteIdB) + $"/{readId:D}/result"))
            if (wrongSite.StatusCode != HttpStatusCode.NotFound) throw new InvalidOperationException($"Result was readable from another site: {wrongSite.StatusCode}.");
        using (var wrongTenant = await fixture.Api.GetAsync($"/api/v1/tenants/other-{fixture.Nonce[..8]}/websites/{siteIdA:D}/files/{readId:D}/result"))
            if (wrongTenant.StatusCode is HttpStatusCode.OK) throw new InvalidOperationException("Result was readable through another tenant.");
        using (var listing = await fixture.Api.GetAsync(filesPath(siteIdB)))
        {
            listing.EnsureSuccessStatusCode();
            if ((await listing.Content.ReadAsStringAsync()).Contains(readId.ToString("D"), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Another site's file history exposed the operation.");
        }
        Console.WriteLine("PASS File Manager results are isolated by tenant and site; failed jobs expose no result");

        // Request validation stops these before the queue.
        foreach (var (kind, path, destination, content, label) in new (string, string, string?, byte[]?, string)[]
        {
            ("upload", dir + "/too-big.png", null, new byte[1024 * 1024 + 1], "upload above 1 MiB"),
            ("copy", dir + "/src", "../escape", null, "copy outside the Document Root"),
            ("extract", dir + "/copy.png", dir + "/not-zip", null, "extract a non-ZIP source"),
            ("compress", dir + "/src", dir + "/archive.txt", null, "compress to a non-ZIP name"),
            ("upload", dir + "/CON.txt", null, empty, "reserved Windows device name")
        })
        {
            var (status, _) = await Queue(siteIdA, kind, path, destination, content);
            if (status != HttpStatusCode.BadRequest) throw new InvalidOperationException($"Expected 400 for {label}, got {status}.");
        }
        Console.WriteLine("PASS File Manager API rejects oversized, escaping and malformed requests before queueing");

        await Succeed("delete", dir + "/unzipped");
        await Succeed("delete", dir + "/src-copy");
        var (goneStatus, _) = await Http(dir + "/unzipped/src/blob.png");
        if (goneStatus != HttpStatusCode.NotFound) throw new InvalidOperationException($"Deleted tree still served: {goneStatus}.");
        Console.WriteLine("PASS File Manager delete removes extracted and copied trees from IIS");
    }

    private static async Task<Guid> SiteIdAsync(MySqlConnector.MySqlConnection connection, Guid jobId)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT site_id FROM hosting_websites WHERE create_job_id=@job";
        command.Parameters.AddWithValue("@job", jobId.ToString("D"));
        return Guid.Parse((string?)await command.ExecuteScalarAsync() ?? throw new InvalidOperationException("Site row is missing."));
    }
}
