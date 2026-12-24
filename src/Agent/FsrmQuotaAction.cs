using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Esc.Panel.Agent;

internal sealed record FsrmApplyResult(bool Success, string Status, string? ErrorCode);

internal static class FsrmQuotaAction
{
    private const string QuotaScript = """
        $ErrorActionPreference = 'Stop'
        try {
            Import-Module FileServerResourceManager -ErrorAction Stop
            $p = $env:ESC_FSRM_PATH
            $size = [UInt64]::Parse($env:ESC_FSRM_BYTES, [Globalization.CultureInfo]::InvariantCulture)
            $q = Get-FsrmQuota -Path $p -ErrorAction SilentlyContinue
            if ($null -eq $q) {
                New-FsrmQuota -Path $p -Size $size -ErrorAction Stop | Out-Null
            } elseif ($q.SoftLimit -or $q.Disabled -or [UInt64]$q.Size -ne $size) {
                Set-FsrmQuota -Path $p -Size $size -SoftLimit:$false -Disabled:$false -ErrorAction Stop | Out-Null
            }
            $verified = Get-FsrmQuota -Path $p -ErrorAction Stop
            if ($null -eq $verified -or $verified.SoftLimit -or $verified.Disabled -or [UInt64]$verified.Size -ne $size) { exit 32 }
            Write-Output ('OK|' + $size.ToString([Globalization.CultureInfo]::InvariantCulture))
        } catch {
            $current = $_.Exception
            while ($null -ne $current.InnerException) { $current = $current.InnerException }
            $qualified = $_.FullyQualifiedErrorId
            $code = $current.HResult.ToString('X8', [Globalization.CultureInfo]::InvariantCulture)
            if ($qualified -match '0[xX]([0-9a-fA-F]{8})') { $code = $Matches[1] }
            Write-Output ('ERROR|' + $code)
            exit 31
        }
        """;

    internal static async Task<FsrmApplyResult> EnsureHardQuotaAsync(string subscriptionRoot, int quotaMb, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || quotaMb is <128 or >10_485_760) return new(false, "invalid", "invalid-quota");
        if (!AgentExecutionPolicy.Allows("ESC_FSRM_LAB_CONFIRM")) return new(false, "disabled", "fsrm-lab-gate");
        var root = Path.GetFullPath(subscriptionRoot);
        var info = new DirectoryInfo(root);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return new(false, "invalid", "unsafe-path");

        var shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(shell)) return new(false, "unavailable", "powershell-missing");

        var size = checked((ulong)quotaMb * 1024UL * 1024UL).ToString(System.Globalization.CultureInfo.InvariantCulture);
        for (var attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var result = await TryApplyAsync(shell, root, size, token);
            if (result.Success || result.Status != "failed" || attempt == 3) return result;
            // A partially successful invocation is safe to retry: each call reads and verifies the actual quota.
            await Task.Delay(TimeSpan.FromSeconds(attempt), token);
        }
    }

    private static async Task<FsrmApplyResult> TryApplyAsync(string shell, string root, string size, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(QuotaScript));
        var start = new ProcessStartInfo(shell, $"-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment["ESC_FSRM_PATH"] = root;
        start.Environment["ESC_FSRM_BYTES"] = size;
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return new(false, "unavailable", "process-start-failed");
        }
        catch (Win32Exception)
        {
            return new(false, "unavailable", "process-start-failed");
        }
        var stdoutTask = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            try { await Task.WhenAll(stdoutTask, stderrTask); }
            catch (OperationCanceledException) { }
            token.ThrowIfCancellationRequested();
            return new(false, "failed", "fsrm-timeout");
        }

        var stdout = (await stdoutTask).Trim();
        if (process.ExitCode == 0 && stdout == "OK|" + size) return new(true, "configured", null);
        if (stdout.Length == 14 && stdout.StartsWith("ERROR|", StringComparison.Ordinal) && stdout[6..].All(char.IsAsciiHexDigit))
            return new(false, "failed", "fsrm-" + stdout[6..].ToLowerInvariant());
        return new(false, "failed", process.ExitCode == 32 ? "fsrm-verification-failed" : "fsrm-command-failed");
    }
}
