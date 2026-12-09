using System.Diagnostics;
using System.Text;

namespace Esc.Panel.Agent;

internal sealed record FsrmApplyResult(bool Success,string Status,string? ErrorCode);

internal static class FsrmQuotaAction
{
    internal static async Task<FsrmApplyResult> EnsureHardQuotaAsync(string subscriptionRoot,int quotaMb,CancellationToken token)
    {
        if(!OperatingSystem.IsWindows()||quotaMb is <128 or >10_485_760)return new(false,"invalid","invalid-quota");
        if(Environment.GetEnvironmentVariable("ESC_FSRM_LAB_CONFIRM")!="DISPOSABLE_VM_ONLY")
            return new(false,"disabled","fsrm-lab-gate");
        var root=Path.GetFullPath(subscriptionRoot);
        var info=new DirectoryInfo(root);
        if(!info.Exists||(info.Attributes&FileAttributes.ReparsePoint)!=0)return new(false,"invalid","unsafe-path");

        var shell=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),"System32","WindowsPowerShell","v1.0","powershell.exe");
        if(!File.Exists(shell))return new(false,"unavailable","powershell-missing");
        var script=@"$ErrorActionPreference='Stop'
Import-Module FileServerResourceManager -ErrorAction Stop
$p=$env:ESC_FSRM_PATH
$size=[UInt64]::Parse($env:ESC_FSRM_BYTES,[Globalization.CultureInfo]::InvariantCulture)
$q=Get-FsrmQuota -Path $p -ErrorAction SilentlyContinue
if($null -eq $q){ New-FsrmQuota -Path $p -Size $size -ErrorAction Stop | Out-Null }
else { Set-FsrmQuota -Path $p -Size $size -SoftLimit:$false -ErrorAction Stop | Out-Null }
$v=Get-FsrmQuota -Path $p -ErrorAction Stop
if($v.SoftLimit -or [UInt64]$v.Size -ne $size){ exit 32 }
Write-Output ('OK|'+[UInt64]$v.Size)";
        var encoded=Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var psi=new ProcessStartInfo(shell,$"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}")
        {
            UseShellExecute=false,
            RedirectStandardOutput=true,
            RedirectStandardError=true,
            CreateNoWindow=true
        };
        psi.Environment["ESC_FSRM_PATH"]=root;
        psi.Environment["ESC_FSRM_BYTES"]=checked((ulong)quotaMb*1024UL*1024UL).ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var process=Process.Start(psi);
        if(process is null)return new(false,"unavailable","process-start-failed");
        var stdoutTask=process.StandardOutput.ReadToEndAsync(token);
        var stderrTask=process.StandardError.ReadToEndAsync(token);
        try{await process.WaitForExitAsync(token);}
        catch(OperationCanceledException){try{if(!process.HasExited)process.Kill(true);}catch{}throw;}
        var stdout=(await stdoutTask).Trim();
        _=await stderrTask;
        if(process.ExitCode!=0)return new(false,"failed","fsrm-command-failed");
        return stdout.StartsWith("OK|",StringComparison.Ordinal)?new(true,"configured",null):new(false,"failed","fsrm-verification-failed");
    }
}
