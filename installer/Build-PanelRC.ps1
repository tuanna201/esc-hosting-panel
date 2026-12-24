#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CandidateZip,
    [Parameter(Mandatory)][string]$WixPath
)
$ErrorActionPreference = 'Stop'
$zip = (Resolve-Path -LiteralPath $CandidateZip).Path
$wix = (Resolve-Path -LiteralPath $WixPath).Path
$output = [IO.Path]::ChangeExtension($zip, '.msi')
if (Test-Path -LiteralPath $output) { throw 'MSI output already exists.' }
$work = Join-Path ([IO.Path]::GetTempPath()) ('esc-rc-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    $source = Join-Path $work 'source'
    Expand-Archive -LiteralPath $zip -DestinationPath $source
    $manifest = Get-Content -LiteralPath (Join-Path $source 'manifest.json') -Raw | ConvertFrom-Json
    $head = git -C $PSScriptRoot rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $manifest.commit -ne $head -or $manifest.runtime -ne 'win-x64') {
        throw 'Candidate must match this win-x64 checkout.'
    }
    $api = Join-Path $source 'Api'
    $agent = Join-Path $source 'Agent'
    $msi = Join-Path $work 'panel.msi'
    $env:DOTNET_ROOT = Split-Path -Parent (Get-Command dotnet).Source
    & $wix build (Join-Path $PSScriptRoot 'PanelRC.wxs') -arch x64 -bindpath "agent=$agent" -bindpath "api=$api" -out $msi -pdbtype none
    if ($LASTEXITCODE -ne 0) { throw 'WiX package build failed.' }

    # Extract an administrative image without registering or starting any services.
    $image = Join-Path $work 'image'
    $process = Start-Process msiexec.exe -ArgumentList "/a `"$msi`" /qn TARGETDIR=`"$image`" ESCLAB=1" -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "Administrative extraction failed: $($process.ExitCode)" }
    $executables = @(Get-ChildItem -LiteralPath $image -Recurse -Filter Api.exe -File)
    if ($executables.Count -ne 1) { throw 'Expected one API executable.' }
    $root = $executables[0].Directory.Parent.FullName
    $expected = @($manifest.sha256.PSObject.Properties | Where-Object { $_.Name -match '^(Api|Agent)/' })
    $actual = @(Get-ChildItem -LiteralPath (Join-Path $root 'Api'),(Join-Path $root 'Agent') -Recurse -File -Force)
    if (!$expected.Count -or $expected.Count -ne $actual.Count) { throw 'MSI payload count mismatch.' }
    foreach ($entry in $expected) {
        $path = Join-Path $root $entry.Name
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $entry.Value) {
            throw "MSI payload mismatch: $($entry.Name)"
        }
    }
    Write-Host "PASS MSI payload: $($expected.Count) files verified against SHA-256 manifest"
    foreach ($component in @('Api','Agent')) {
        $runtimeFile = Join-Path $root "$component\$component.runtimeconfig.json"
        $runtime = Get-Content -LiteralPath $runtimeFile -Raw | ConvertFrom-Json
        $framework = @($runtime.runtimeOptions.includedFrameworks | Where-Object Name -eq 'Microsoft.NETCore.App')
        if ($framework.Count -ne 1 -or $framework[0].version -ne '10.0.16') {
            throw "Unexpected bundled .NET runtime in $component"
        }
        Write-Host "PASS $component runtime $($framework[0].version)"
    }
    [IO.File]::Copy($msi, $output, $false)
    Get-FileHash -LiteralPath $output -Algorithm SHA256 | Format-List
} finally {
    Remove-Item -LiteralPath $work -Recurse -Force
}
