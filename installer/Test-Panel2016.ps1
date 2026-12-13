#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Report,
    [string]$BeforeReboot,
    [ValidateRange(1,65535)][int]$ApiPort = 18575,
    [ValidatePattern('^(MSSQLSERVER|MSSQL\$[a-zA-Z0-9_]+)$')][string]$SqlService = 'MSSQLSERVER'
)
$ErrorActionPreference = 'Stop'
$os = Get-CimInstance Win32_OperatingSystem
if ($os.ProductType -ne 3 -or $os.BuildNumber -ne '14393' -or ![Environment]::Is64BitOperatingSystem) {
    throw "Expected Windows Server 2016 x64 member or standalone server. Found $($os.Caption) build $($os.BuildNumber)."
}
$boot = $os.LastBootUpTime.ToUniversalTime().ToString('o')
$machine = (Get-CimInstance Win32_ComputerSystemProduct).UUID
$services = @('ESCPanelApiLab','ESCPanelAgentLab','W3SVC','WAS',$SqlService)
$inventory = foreach ($name in $services) {
    $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
    if (!$service) { throw "Missing service: $name" }
    [pscustomobject]@{Name=$name; State=$service.State; StartMode=$service.StartMode}
}
$health = Invoke-RestMethod -Uri "http://127.0.0.1:$ApiPort/api/v1/health" -TimeoutSec 10 -MaximumRedirection 0
if ($health.status -ne 'ok' -or $health.version -ne '1.0.0-rc.1') { throw 'Unexpected API health response.' }
$verifiedReboot = $false
if ($BeforeReboot) {
    $previous = Get-Content -LiteralPath $BeforeReboot -Raw | ConvertFrom-Json
    if (!$machine -or $previous.Machine -ne $machine -or !$previous.BootUtc -or
        ([DateTimeOffset]$previous.BootUtc -ge [DateTimeOffset]$boot) -or
        $previous.Version -ne $health.version -or $previous.SqlService -ne $SqlService -or
        $previous.ApiPort -ne $ApiPort -or $previous.PanelAutomatic -ne $true -or $previous.ServicesReady -ne $true) {
        throw 'Expected a healthy baseline on this VM before its latest reboot.'
    }
    $verifiedReboot = $true
}
$ready = @($inventory | Where-Object { $_.State -ne 'Running' }).Count -eq 0
$automatic = @($inventory | Where-Object { $_.Name -like 'ESCPanel*' -and $_.StartMode -ne 'Auto' }).Count -eq 0
$result = [ordered]@{
    Machine=$machine; OS=$os.Caption; Build=$os.BuildNumber; BootUtc=$boot
    CapturedUtc=[datetime]::UtcNow.ToString('o'); Version=$health.version
    ApiPort=$ApiPort; SqlService=$SqlService; Services=$inventory; ServicesReady=$ready
    PanelAutomatic=$automatic; RebootObserved=$verifiedReboot
}
$path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Report)
$file = [IO.File]::Open($path, 'CreateNew', 'Write', 'None')
try {
    $bytes = [Text.Encoding]::UTF8.GetBytes(($result | ConvertTo-Json -Depth 4))
    $file.Write($bytes, 0, $bytes.Length)
} finally { $file.Dispose() }
if (!$ready -or !$automatic) { throw 'Check service states and panel startup modes in the report.' }
Write-Host "Service checks passed. Reboot observed: $verifiedReboot"
