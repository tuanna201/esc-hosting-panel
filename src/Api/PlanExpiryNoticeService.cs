using Esc.Panel.Core;
using Esc.Panel.Data;

namespace Esc.Panel.Api;

// Creates plan end-date reminders (30/14/7/1 days, expired). Pure database work: it never talks to ACME, IIS or the Agent.
internal sealed class PlanExpiryNoticeService(MariaDbPlanExpiryNotices notices, ILogger<SslExpiryNoticeService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var created = await notices.GenerateAsync(SslHealth.NoticeThreshold, stoppingToken);
                if (created > 0) logger.LogInformation("Created {Count} plan expiry notice(s).", created);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception) { logger.LogWarning("plan expiry notice generation failed; inspect database availability."); }
            try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
