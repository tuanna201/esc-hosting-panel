#requires -Version 5.1
$files = @('installer/Sign-PanelMsi.ps1', 'installer/Test-Panel2016.ps1', 'installer/Build-PanelRC.ps1', 'installer/Check-Prerequisites.ps1', 'src/Agent/Scripts/Get-IisInventory.ps1', 'tests/Api-Smoke.ps1', 'tests/Agent-Smoke.ps1', 'installer/Build-Local.ps1', 'tests/Run-All.ps1', 'tests/Auth-Smoke.ps1', 'tests/Run-DisposableMariaDb.ps1', 'installer/Install-AgentLab.ps1', 'tests/Installer-WhatIf.ps1', 'tests/Inspect-AgentMsi.ps1', 'installer/Build-AgentMsi.ps1')
$failed = $false
foreach ($file in $files) {
    $tokens = $null; $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile((Resolve-Path $file), [ref]$tokens, [ref]$errors)
    if ($errors.Count -gt 0) { $failed = $true; $errors | ForEach-Object { Write-Error $_ } } else { Write-Host "PASS $file" }
}
if ($failed) { exit 1 }

