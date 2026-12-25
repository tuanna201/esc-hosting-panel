#requires -Version 5.1
[CmdletBinding()]
param([switch]$WithMariaDb)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$oldDevCert=$env:DOTNET_GENERATE_ASPNET_CERTIFICATE
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
Push-Location $root
try {
    foreach ($tool in @('dotnet','node','npm.cmd')) { if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { throw "Missing test tool: $tool" } }
    & dotnet run --project tests\Core.Tests
    if ($LASTEXITCODE -ne 0) { throw 'Core tests failed.' }
    & powershell -NoProfile -ExecutionPolicy Bypass -File tests\Api-Smoke.ps1
    if ($LASTEXITCODE -ne 0) { throw 'API tests failed.' }
    & powershell -NoProfile -ExecutionPolicy Bypass -File tests\Agent-Smoke.ps1
    if ($LASTEXITCODE -ne 0) { throw 'Agent tests failed.' }
    if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
        & dotnet run --project tests\WindowsAcl.Tests
        if ($LASTEXITCODE -ne 0) { throw 'Windows ACL tests failed.' }
    } else { Write-Host 'SKIP Windows ACL tests.' }
    & powershell -NoProfile -ExecutionPolicy Bypass -File tests\Installer-WhatIf.ps1
    if ($LASTEXITCODE -ne 0) { throw 'Installer WhatIf test failed.' }
    & powershell -NoProfile -ExecutionPolicy Bypass -File tests\Check-PowerShellSyntax.ps1
    if ($LASTEXITCODE -ne 0) { throw 'PowerShell syntax tests failed.' }
    & npm.cmd run build --prefix src\Web
    if ($LASTEXITCODE -ne 0) { throw 'Web build failed.' }
    if ($WithMariaDb) {
        if ([string]::IsNullOrWhiteSpace($env:ESC_PANEL_TEST_DATABASE)) { throw 'ESC_PANEL_TEST_DATABASE is required for MariaDB integration tests.' }
        & dotnet run --project tests\Data.Integration
        if ($LASTEXITCODE -ne 0) { throw 'MariaDB integration tests failed.' }
        & dotnet run --project tests\Fleet.Integration
        if ($LASTEXITCODE -ne 0) { throw 'Fleet database integration tests failed.' }
        & dotnet run --project tests\Upload.Integration
        if ($LASTEXITCODE -ne 0) { throw 'Chunked upload integration tests failed.' }
    } else { Write-Host 'SKIP MariaDB integration (use -WithMariaDb with a dedicated prepared database).' }
} finally { Pop-Location; $env:DOTNET_GENERATE_ASPNET_CERTIFICATE=$oldDevCert }
