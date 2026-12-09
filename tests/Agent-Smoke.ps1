#requires -Version 5.1
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\src\Agent\Agent.csproj'
& dotnet build $project --nologo
if ($LASTEXITCODE -ne 0) { throw 'Agent build failed.' }
$dll = Join-Path $PSScriptRoot '..\src\Agent\bin\Debug\net10.0-windows\Agent.dll'
$raw = & dotnet $dll --inventory
$code = $LASTEXITCODE
if ($code -notin @(0, 2)) { throw "Inventory returned unexpected exit code $code." }
$result = $raw | ConvertFrom-Json
if (-not $result.host.MachineName -or @($result.services).Count -ne 2 -or $result.iis.status -notin @('ok', 'unavailable')) { throw 'Invalid inventory output.' }
if (($code -eq 0) -ne ($result.iis.status -eq 'ok')) { throw 'Inventory status disagrees with exit code.' }
Write-Host "PASS read-only inventory: IIS $($result.iis.status)"
$ErrorActionPreference = 'Continue'
& dotnet $dll --invalid 2>&1 | Out-Null
$invalidCode = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($invalidCode -ne 64) { throw 'Agent must reject unrecognized arguments.' }
Write-Host 'PASS unknown argument rejected'
$oldLab = $env:ESC_AGENT_LAB_ENABLE
try {
 $env:ESC_AGENT_LAB_ENABLE='0'
 $ErrorActionPreference = 'Continue'
 & dotnet $dll --lab-check 2>&1 | Out-Null
 $labCode=$LASTEXITCODE
 $ErrorActionPreference = 'Stop'
 if ($labCode -ne 64) { throw 'Agent lab mode must be disabled by default.' }
 Write-Host 'PASS lab mode disabled'
} finally { $env:ESC_AGENT_LAB_ENABLE=$oldLab; $ErrorActionPreference='Stop' }

$oldIisConfirm=$env:ESC_IIS_LAB_CONFIRM
try {
 $env:ESC_IIS_LAB_CONFIRM='0'
 $ErrorActionPreference='Continue'
 & dotnet $dll --iis-vm-smoke 2>&1 | Out-Null
 $iisCode=$LASTEXITCODE
 $ErrorActionPreference='Stop'
 if($iisCode -ne 64){throw 'IIS smoke must be disabled by default.'}
 Write-Host 'PASS IIS VM smoke explicitly gated'
} finally { $env:ESC_IIS_LAB_CONFIRM=$oldIisConfirm; $ErrorActionPreference='Stop' }

$oldSqlConfirm=$env:ESC_SQL_LAB_CONFIRM
try {
 $env:ESC_SQL_LAB_CONFIRM='0'
 $ErrorActionPreference='Continue'
 & dotnet $dll --sql-vm-smoke 2>&1 | Out-Null
 $sqlCode=$LASTEXITCODE
 $ErrorActionPreference='Stop'
 if($sqlCode -ne 64){throw 'SQL VM smoke must be disabled by default.'}
 Write-Host 'PASS SQL VM smoke explicitly gated'
} finally { $env:ESC_SQL_LAB_CONFIRM=$oldSqlConfirm; $ErrorActionPreference='Stop' }
