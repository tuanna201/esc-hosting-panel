#requires -Version 5.1
[CmdletBinding()]
param([ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]{0,31}$')][string]$Name = 'panel-local')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$web = Join-Path $root 'src\Web'
$api = Join-Path $root 'src\Api\Api.csproj'
$agent = Join-Path $root 'src\Agent\Agent.csproj'
$out = Join-Path (Join-Path $root 'artifacts') $Name
if (Test-Path -LiteralPath $out) { throw "Output already exists: $out. Choose a fresh name." }
foreach ($command in @('node', 'npm.cmd', 'dotnet')) {
    if (-not (Get-Command $command -ErrorAction SilentlyContinue)) { throw "Required build tool missing: $command" }
}
Push-Location $web
try {
    & npm.cmd ci --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw 'npm ci failed.' }
    & npm.cmd run build
    if ($LASTEXITCODE -ne 0) { throw 'Web build failed.' }
} finally { Pop-Location }
& dotnet publish $api -c Release -o $out --nologo
if ($LASTEXITCODE -ne 0) { throw 'API publish failed. Remove incomplete output manually before retrying.' }
& dotnet publish $agent -c Release -o (Join-Path $out 'agent') --nologo
if ($LASTEXITCODE -ne 0) { throw 'Agent publish failed. Remove incomplete output manually before retrying.' }
$wwwroot = Join-Path $out 'wwwroot'
New-Item -ItemType Directory -Force -Path $wwwroot | Out-Null
Copy-Item -Path (Join-Path $web 'dist\*') -Destination $wwwroot -Recurse
Copy-Item -LiteralPath (Join-Path $root 'db') -Destination (Join-Path $out 'db') -Recurse
Write-Host "Local test bundle created: $out"
Write-Host 'This is an unsecure alpha development bundle, not a production installer.'
