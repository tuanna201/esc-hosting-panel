using Esc.Panel.Data;

namespace Esc.Panel.Api;

/// <summary>Advances paced subscription removals: at most one step of one removal per tick.</summary>
internal sealed class SubscriptionRemovalService(MariaDbSubscriptionRemovalStore store,IConfiguration configuration,ILogger<SubscriptionRemovalService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay=TimeSpan.FromSeconds(Math.Clamp(int.TryParse(configuration["ESC_PANEL_REMOVAL_STEP_DELAY_SECONDS"],out var s)?s:300,5,86400));
        while(!stoppingToken.IsCancellationRequested)
        {
            try{var result=await store.AdvanceAsync(delay,stoppingToken);if(result is not null)logger.LogInformation("Subscription removal tick: {Result}",result);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning(ex,"Subscription removal tick failed");}
            try{await Task.Delay(TimeSpan.FromSeconds(15),stoppingToken);}catch(OperationCanceledException){break;}
        }
    }
}
