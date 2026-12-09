#requires -Version 5.1
[CmdletBinding()]
param([ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]{0,47}$')][string]$Name='ESC-Agent-Lab-0.1', [string]$WixPath)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
if(-not $WixPath){$WixPath=Join-Path $root '.tools\wix\wix.exe'}
$wix=(Resolve-Path -LiteralPath $WixPath).Path
$dotnet=(Get-Command dotnet -ErrorAction Stop).Source
$oldDotnetRoot=$env:DOTNET_ROOT
$env:DOTNET_ROOT=Split-Path -Parent $dotnet
$version=(& $wix --version | Select-Object -First 1)
if($LASTEXITCODE -ne 0 -or $version -notmatch '^5\.0\.2'){throw 'WiX 5.0.2 is required.'}
$artifacts=Join-Path $root 'artifacts'; New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
$output=Join-Path $artifacts ($Name+'.msi')
if(Test-Path -LiteralPath $output){throw 'MSI output already exists; choose a fresh name.'}
$tools=Join-Path $root '.tools'; New-Item -ItemType Directory -Force -Path $tools | Out-Null
$stage=Join-Path $tools ('msi-build-'+[Guid]::NewGuid().ToString('N'))
try {
 & dotnet publish (Join-Path $root 'src\Agent\Agent.csproj') -c Release -r win-x64 --self-contained false -o $stage --nologo
 if($LASTEXITCODE -ne 0){throw 'Agent publish failed.'}
 & $wix build (Join-Path $root 'installer\AgentLab.wxs') -arch x64 -bindpath "agent=$stage" -out $output -pdbtype none
 if($LASTEXITCODE -ne 0){throw 'MSI build failed.'}
 & powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'tests\Inspect-AgentMsi.ps1') -Path $output
 if($LASTEXITCODE -ne 0){throw 'MSI metadata inspection failed.'}
 Write-Host "Lab MSI built: $output"
} finally {
 $env:DOTNET_ROOT=$oldDotnetRoot
 if(Test-Path -LiteralPath $stage){
  $resolved=(Resolve-Path -LiteralPath $stage).Path; $toolsRoot=(Resolve-Path -LiteralPath $tools).Path; $item=Get-Item -LiteralPath $resolved -Force
  if([IO.Path]::GetDirectoryName($resolved) -eq $toolsRoot -and $item.Name -match '^msi-build-[0-9a-f]{32}$' -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
   $links=Get-ChildItem -LiteralPath $resolved -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | Select-Object -First 1
   if(-not $links){Remove-Item -LiteralPath $resolved -Recurse -Force}else{Write-Warning 'MSI stage contains a reparse point; retained.'}
  }else{Write-Warning 'MSI stage failed cleanup checks; retained.'}
 }
}
