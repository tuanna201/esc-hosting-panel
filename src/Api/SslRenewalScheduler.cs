using Esc.Panel.Data;

namespace Esc.Panel.Api;

internal sealed class SslRenewalScheduler(MariaDbAutomaticSslStore store, ILogger<SslRenewalScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Scheduler only creates renewal orders. ACME issuance and certificate
        // installation remain separate workers and must be independently gated.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var queued = await store.ScheduleRenewalsAsync(stoppingToken);
                if (queued > 0) logger.LogInformation("Queued {Count} automatic SSL renewal order(s).", queued);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogError(ex, "Automatic SSL renewal scheduling failed.");
            }

            try { await Task.Delay(TimeSpan.FromHours(6), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
