using Esc.Panel.Data;
using System.Diagnostics;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

internal static class WindowsIisAcceptance
{
    private sealed record Site(Guid JobId, string Hostname);

    internal static async Task RunAsync(string db, string root, string manifest, string ca, string pfx, string password)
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
        if (sites?.Length != 2 || sites.Any(site => site.JobId == Guid.Empty ||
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
        start.Environment["ESC_AGENT_LAB_FSRM"] = "DISPOSABLE_VM_ONLY";
        start.Environment["ESC_FSRM_LAB_CONFIRM"] = "DISPOSABLE_VM_ONLY";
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
                command.CommandText = "SELECT state FROM provisioning_jobs WHERE job_id=@job AND hostname=@host";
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
                if (state != "succeeded") throw new InvalidOperationException($"Agent did not succeed for {site.Hostname}: {state}");
                var journal = Path.Combine(root, $"ESCJOB_{site.JobId:N}.jsonl");
                if (!(await File.ReadAllTextAsync(journal)).Contains("\"state\":\"accepted\"", StringComparison.Ordinal))
                    throw new InvalidOperationException("Agent completion receipt is missing.");
                using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:49377/index.html");
                request.Headers.Host = site.Hostname;
                using var response = await http.SendAsync(request);
                if (response.StatusCode != HttpStatusCode.OK || await response.Content.ReadAsStringAsync() != "ESC hosting lab test")
                    throw new InvalidOperationException($"IIS response mismatch for {site.Hostname}: {response.StatusCode}");
                Console.WriteLine($"PASS Windows Agent succeeded and IIS HTTP 200 for {site.Hostname}");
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
}
