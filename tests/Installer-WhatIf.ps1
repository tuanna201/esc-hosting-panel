#requires -Version 5.1
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$workspace=Join-Path $root ('.tools\installer-test-' + [Guid]::NewGuid().ToString('N'))
$source=Join-Path $workspace 'source'
$parent=Join-Path $workspace 'parent'
$target=Join-Path $parent 'agent'
if (Get-Service -Name ESCPanelAgentLab -ErrorAction SilentlyContinue) { throw 'Lab service already exists; refusing installer test.' }
New-Item -ItemType Directory -Path $workspace -ErrorAction Stop | Out-Null
try {
& dotnet publish (Join-Path $root 'src\Agent\Agent.csproj') -c Release -o $source --nologo
if($LASTEXITCODE -ne 0){throw 'Agent publish failed.'}
$sid=[Security.Principal.WindowsIdentity]::GetCurrent().User
$system=New-Object Security.Principal.SecurityIdentifier ([Security.Principal.WellKnownSidType]::LocalSystemSid,$null)
$admins=New-Object Security.Principal.SecurityIdentifier ([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid,$null)
$security=New-Object Security.AccessControl.DirectorySecurity
$security.SetAccessRuleProtection($true,$false)
foreach($id in @($sid,$system,$admins)) { $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule ($id,'FullControl','ContainerInherit,ObjectInherit','None','Allow'))) }
(New-Object IO.DirectoryInfo $parent).Create($security)
& (Join-Path $root 'installer\Install-AgentLab.ps1') -SourceDirectory $source -InstallDirectory $target -AcknowledgeDisposableVm -WhatIf
if(Test-Path -LiteralPath $target){throw 'WhatIf created an installation directory.'}
if(Get-Service -Name ESCPanelAgentLab -ErrorAction SilentlyContinue){throw 'WhatIf created a Windows service.'}
Write-Host 'PASS installer WhatIf made no service or installation directory'

} finally {
 if ((Test-Path -LiteralPath $workspace) -and -not (Test-Path -LiteralPath $target) -and -not (Get-Service -Name ESCPanelAgentLab -ErrorAction SilentlyContinue)) {
  $resolved=(Resolve-Path -LiteralPath $workspace).Path
  $tools=(Resolve-Path -LiteralPath (Join-Path $root '.tools')).Path
  $item=Get-Item -LiteralPath $resolved -Force
  if ([IO.Path]::GetDirectoryName($resolved) -eq $tools -and $item.Name -match '^installer-test-[0-9a-f]{32}$' -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
   $links=Get-ChildItem -LiteralPath $resolved -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | Select-Object -First 1
   if (-not $links) { Remove-Item -LiteralPath $resolved -Recurse -Force } else { Write-Warning 'Test directory contains a reparse point; retained.' }
  } else { Write-Warning 'Test directory failed cleanup checks; retained.' }
 }
}
