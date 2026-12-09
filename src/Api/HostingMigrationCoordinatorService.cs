using Esc.Panel.Data;

namespace Esc.Panel.Api;

internal sealed class HostingMigrationCoordinatorService(
    MariaDbHostingMigrationStore store,
    ILogger<HostingMigrationCoordinatorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while(!token.IsCancellationRequested)
        {
            try
            {
                var advanced=await store.AdvancePendingAsync(token);
                if(advanced>0)logger.LogInformation("Hosting migrations advanced: {Advanced}",advanced);
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){break;}
            catch(Exception){logger.LogWarning("Hosting migration coordinator iteration failed.");}
            await Task.Delay(TimeSpan.FromSeconds(10),token);
        }
    }
}
