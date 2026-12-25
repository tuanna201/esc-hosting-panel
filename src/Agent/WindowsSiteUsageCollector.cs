using System.Globalization;
using Microsoft.Web.Administration;

namespace Esc.Panel.Agent;

internal sealed record SiteUsageTarget(Guid SiteId,string DocumentRoot);
internal sealed record SiteUsageSnapshot(Guid SiteId,ulong DiskBytes,ulong BandwidthMonthBytes,string BandwidthMonth,DateTime MeasuredUtc);

internal static class WindowsSiteUsageCollector
{
    internal static async Task<SiteUsageSnapshot> CollectAsync(string privateRoot,SiteUsageTarget target,CancellationToken token)
    {
        if(target.SiteId==Guid.Empty||string.IsNullOrWhiteSpace(target.DocumentRoot)||!Path.IsPathFullyQualified(privateRoot))
            throw new ArgumentException("Invalid usage target.");

        var documentRoot=ResolveDocumentRoot(privateRoot,target.SiteId,target.DocumentRoot);
        var disk=await MeasureDiskAsync(documentRoot,token);
        var bandwidth=await MeasureBandwidthAsync(target.SiteId,token);
        var now=DateTime.UtcNow;
        return new(target.SiteId,disk,bandwidth,now.ToString("yyyy-MM",CultureInfo.InvariantCulture),DateTime.SpecifyKind(now,DateTimeKind.Utc));
    }

    private static async Task<ulong> MeasureDiskAsync(string root,CancellationToken token)
    {
        var pending=new Stack<DirectoryInfo>();pending.Push(new DirectoryInfo(root));
        ulong total=0;var files=0;
        while(pending.Count>0)
        {
            token.ThrowIfCancellationRequested();
            var dir=pending.Pop();EnsureNoReparse(dir);
            foreach(var entry in dir.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if((entry.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Reparse point found in website content.");
                if(entry is DirectoryInfo child)pending.Push(child);
                else if(entry is FileInfo file)
                {
                    files++;
                    if(files>1_000_000)throw new InvalidOperationException("Website file count exceeds usage scan limit.");
                    total=checked(total+(ulong)Math.Max(0,file.Length));
                }
            }
        }
        await Task.CompletedTask;
        return total;
    }

    private static async Task<ulong> MeasureBandwidthAsync(Guid siteId,CancellationToken token)
    {
        string logDirectory;long numericSiteId;
        using(var manager=new ServerManager())
        {
            var site=manager.Sites[IisPoolCreateStep.PoolName(siteId)]??throw new InvalidOperationException("Managed IIS site is missing.");
            numericSiteId=site.Id;
            logDirectory=Environment.ExpandEnvironmentVariables(site.LogFile.Directory??"");
        }
        if(string.IsNullOrWhiteSpace(logDirectory)||!Path.IsPathFullyQualified(logDirectory))
            throw new InvalidOperationException("IIS log directory is unavailable.");
        var folder=new DirectoryInfo(Path.Combine(Path.GetFullPath(logDirectory),"W3SVC"+numericSiteId.ToString(CultureInfo.InvariantCulture)));
        if(!folder.Exists)return 0;
        EnsureNoReparse(folder);

        var month=DateTime.UtcNow.ToString("yyyy-MM",CultureInfo.InvariantCulture);
        var files=folder.EnumerateFiles("*.log",SearchOption.TopDirectoryOnly)
            .Where(x=>x.LastWriteTimeUtc>=new DateTime(DateTime.UtcNow.Year,DateTime.UtcNow.Month,1,0,0,0,DateTimeKind.Utc).AddDays(-1))
            .OrderBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ToArray();
        if(files.Length>100)throw new InvalidOperationException("Too many IIS log files for monthly usage scan.");

        ulong total=0;long scannedBytes=0;
        foreach(var file in files)
        {
            token.ThrowIfCancellationRequested();
            if((file.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Unsafe IIS log file.");
            scannedBytes=checked(scannedBytes+file.Length);
            if(scannedBytes>1024L*1024*1024)throw new InvalidOperationException("IIS monthly logs exceed 1 GiB usage scan limit.");

            await using var stream=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,128*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
            using var reader=new StreamReader(stream);
            int dateIndex=-1,scIndex=-1,csIndex=-1;
            while(true)
            {
                token.ThrowIfCancellationRequested();
                var line=await reader.ReadLineAsync(token);
                if(line is null)break;
                if(line.StartsWith("#Fields: ",StringComparison.Ordinal))
                {
                    var fields=line[9..].Split(' ',StringSplitOptions.RemoveEmptyEntries);
                    dateIndex=Array.IndexOf(fields,"date");
                    scIndex=Array.IndexOf(fields,"sc-bytes");
                    csIndex=Array.IndexOf(fields,"cs-bytes");
                    continue;
                }
                if(line.Length==0||line[0]=='#')continue;
                if(dateIndex<0||scIndex<0)continue;
                var values=line.Split(' ',StringSplitOptions.RemoveEmptyEntries);
                var max=Math.Max(dateIndex,Math.Max(scIndex,csIndex));
                if(values.Length<=max||!values[dateIndex].StartsWith(month,StringComparison.Ordinal))continue;
                if(ulong.TryParse(values[scIndex],NumberStyles.None,CultureInfo.InvariantCulture,out var sent))
                    total=checked(total+sent);
                if(csIndex>=0&&ulong.TryParse(values[csIndex],NumberStyles.None,CultureInfo.InvariantCulture,out var received))
                    total=checked(total+received);
            }
        }
        return total;
    }

    private static string ResolveDocumentRoot(string privateRoot,Guid siteId,string relative)
    {
        var siteRoot=Path.GetFullPath(Path.Combine(Path.GetFullPath(privateRoot),IisPoolCreateStep.PoolName(siteId)));
        EnsureNoReparse(new DirectoryInfo(siteRoot));
        if(relative=="."||relative.Length==0)return siteRoot;
        if(Path.IsPathRooted(relative)||relative.Contains('\\')||relative.Contains(':'))throw new InvalidOperationException("Invalid managed Document Root.");
        var target=Path.GetFullPath(relative.Split('/',StringSplitOptions.RemoveEmptyEntries).Aggregate(siteRoot,Path.Combine));
        if(!target.StartsWith(siteRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Document Root escapes site root.");
        EnsurePathNoReparse(siteRoot,target);
        return target;
    }

    private static void EnsureNoReparse(DirectoryInfo directory)
    {
        if(!directory.Exists||(directory.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Unsafe managed directory.");
    }

    private static void EnsurePathNoReparse(string root,string target)
    {
        var rootFull=Path.GetFullPath(root);var current=new DirectoryInfo(Path.GetFullPath(target));
        while(current is not null&&current.FullName.Length>=rootFull.Length)
        {
            if(current.Exists&&(current.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidOperationException("Reparse point in managed path.");
            if(string.Equals(current.FullName,rootFull,StringComparison.OrdinalIgnoreCase))return;
            current=current.Parent;
        }
        throw new InvalidOperationException("Managed path escaped site root.");
    }
}
