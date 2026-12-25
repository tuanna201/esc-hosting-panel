using System.Net;
using System.Text;
using Esc.Panel.Core;
namespace Esc.Panel.Agent;

// These steps are enabled only by the explicitly gated disposable-VM lab worker.
internal sealed class LabWelcomePageStep(string directory) : IProvisioningStep
{
    internal static string Body => AgentExecutionPolicy.ProductionEnabled ? "ESC hosting site ready" : "ESC hosting lab test";
    public Task<IProvisioningCompensation> ApplyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = Path.Combine(directory, "index.html");
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = Encoding.UTF8.GetBytes(Body);
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        return Task.FromResult<IProvisioningCompensation>(new Undo(file));
    }
    private sealed class Undo(string file) : IProvisioningCompensation
    {
        public string Name => "lab-welcome-page";
        public Task UndoAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!File.Exists(file)) return Task.CompletedTask;
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 || File.ReadAllText(file) != Body)
                throw new InvalidOperationException("Test page changed; manual inspection required.");
            File.Delete(file);
            return Task.CompletedTask;
        }
    }
}
internal sealed class LabSiteStartStep(Guid jobId, string host, int port, string directory, IProvisioningJournal journal) : IProvisioningStep
{
    public async Task<IProvisioningCompensation> ApplyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var started = false;
        try
        {
        IisSiteActions.Start(jobId, host, port, directory);
        started = true;
        await journal.RecordAsync("iis-probe", "site-started", token);
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4096 };
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"http://127.0.0.1:{port}/index.html"));
                request.Headers.Host = host;
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                await journal.RecordAsync("iis-probe", "http-" + (int)response.StatusCode, token);
                if (response.StatusCode == HttpStatusCode.OK && response.Content.Headers.ContentLength is <= 4096 && await response.Content.ReadAsStringAsync(token) == LabWelcomePageStep.Body)
                    return new Undo(jobId, host, port, directory);
                if (response.StatusCode != HttpStatusCode.ServiceUnavailable) break;
            }
            catch (HttpRequestException error) when (attempt < 19)
            {
                await journal.RecordAsync("iis-probe", "network-" + error.HttpRequestError, token);
            }
            await Task.Delay(500, token);
        }
        throw new InvalidOperationException("Test page was not verified; inspect IIS manually.");
        }
        catch (Exception error)
        {
            try { await journal.RecordAsync("iis-probe", "error-" + error.GetType().Name, CancellationToken.None); } catch { }
            if (started) IisSiteActions.Stop(jobId, host, port, directory);
            throw;
        }
    }
    private sealed class Undo(Guid jobId, string host, int port, string directory) : IProvisioningCompensation
    {
        public string Name => "iis-start";
        public Task UndoAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            IisSiteActions.Stop(jobId, host, port, directory);
            return Task.CompletedTask;
        }
    }
}
