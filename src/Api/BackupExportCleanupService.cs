using Esc.Panel.Data;

namespace Esc.Panel.Api;

public sealed class BackupExportCleanupService(
    MariaDbBackupAutomationStore store,
    IConfiguration configuration,
    ILogger<BackupExportCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var root=configuration["ESC_PANEL_LAB_EXPORT_ROOT"];
                if(!string.IsNullOrWhiteSpace(root)&&Path.IsPathFullyQualified(root)&&Directory.Exists(root)&&(File.GetAttributes(root)&FileAttributes.ReparsePoint)==0)
                {
                    var fullRoot=Path.GetFullPath(root);
                    foreach(var exportId in await store.ListExpiredExportIdsAsync(100,stoppingToken))
                    {
                        var path=Path.Combine(fullRoot,exportId.ToString("N")+".escbackup.zip");
                        try
                        {
                            if(File.Exists(path))
                            {
                                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Export cache file is a reparse point.");
                                File.Delete(path);
                            }
                            await store.MarkExportExpiredAsync(exportId,stoppingToken);
                        }
                        catch(Exception ex){logger.LogWarning(ex,"Unable to expire backup export {ExportId}",exportId);}
                    }
                }
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning(ex,"Backup export cleanup cycle failed.");}
            await Task.Delay(TimeSpan.FromMinutes(1),stoppingToken);
        }
    }
}
