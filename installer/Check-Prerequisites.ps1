#requires -Version 5.1
$osName = [Environment]::OSVersion.VersionString
try { $osName = (Get-CimInstance Win32_OperatingSystem -ErrorAction Stop).Caption } catch { Write-Warning 'Cannot read OS caption via CIM; using OS version instead.' }
[pscustomobject]@{ OS=$osName; Build=[Environment]::OSVersion.Version.Build; PowerShell=$PSVersionTable.PSVersion.ToString(); Is64Bit=[Environment]::Is64BitOperatingSystem; Dotnet=[bool](Get-Command dotnet -ErrorAction SilentlyContinue); IIS=[bool](Get-Service W3SVC -ErrorAction SilentlyContinue) } | Format-List
Write-Host 'Read-only check; no system changes.'
