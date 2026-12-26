using Esc.Panel.Data;

namespace Esc.Panel.Api;

/// <summary>Advances paced subscription removals: at most one step of one removal per tick.</summary>
internal sealed class SubscriptionRemovalService(MariaDbSubscriptionRemovalStore store,IConfiguration configuration,ILogger<SubscriptionRemovalService> logger,MariaDbResellerRemovalStore? resellerRemovals=null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay=TimeSpan.FromSeconds(Math.Clamp(int.TryParse(configuration["ESC_PANEL_REMOVAL_STEP_DELAY_SECONDS"],out var s)?s:300,5,86400));
        while(!stoppingToken.IsCancellationRequested)
        {
            if(resellerRemovals is{AnyEnabled:true})
            {
                try{var grace=TimeSpan.FromMinutes(Math.Clamp(int.TryParse(configuration["ESC_PANEL_REMOVAL_GRACE_MINUTES"],out var g)?g:0,0,10080));var rr=await resellerRemovals.AdvanceAsync(delay,grace,stoppingToken);if(rr is not null)logger.LogInformation("Reseller removal tick: {Result}",rr);}
                catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}
                catch(Exception ex){logger.LogWarning(ex,"Reseller removal tick failed");}
            }
            try{var result=await store.AdvanceAsync(delay,stoppingToken);if(result is not null)logger.LogInformation("Subscription removal tick: {Result}",result);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning(ex,"Subscription removal tick failed");}
            try{await Task.Delay(TimeSpan.FromSeconds(15),stoppingToken);}catch(OperationCanceledException){break;}
        }
    }
}
