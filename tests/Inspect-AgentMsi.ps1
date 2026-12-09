#requires -Version 5.1
[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Path)
$ErrorActionPreference='Stop'
$absolute=(Resolve-Path -LiteralPath $Path).Path
$installer=New-Object -ComObject WindowsInstaller.Installer
$db=$installer.OpenDatabase($absolute,0)
$service=$db.OpenView('SELECT `Name`,`StartType`,`StartName` FROM `ServiceInstall`'); $service.Execute(); $row=$service.Fetch()
if(-not $row -or $row.StringData(1) -ne 'ESCPanelAgentLab' -or $row.IntegerData(2) -ne 3 -or $row.StringData(3) -ne 'NT AUTHORITY\LocalService'){throw 'Unexpected MSI service settings.'}
if($service.Fetch()){throw 'MSI contains unexpected additional services.'}; $service.Close()
$control=$db.OpenView('SELECT `Name`,`Event`,`Wait` FROM `ServiceControl`'); $control.Execute(); $row=$control.Fetch()
if(-not $row -or $row.StringData(1) -ne 'ESCPanelAgentLab' -or ($row.IntegerData(2) -band 0x80) -eq 0 -or ($row.IntegerData(2) -band 0x11) -ne 0 -or $row.IntegerData(3) -ne 1){throw 'Unexpected MSI service control.'}; $control.Close()
$launch=$db.OpenView('SELECT `Condition` FROM `LaunchCondition`'); $launch.Execute(); $conditions=@(); while($row=$launch.Fetch()){$conditions += $row.StringData(1)}; $launch.Close()
if($conditions -notcontains 'Installed OR (ESCLAB = 1 AND MsiNTProductType <> 1)'){throw 'Lab acknowledgement launch condition missing.'}
if($conditions -notcontains 'Installed OR NOT ESCLABSERVICEEXISTS'){throw 'Existing service guard missing.'}
$view=$db.OpenView('SELECT `FileName` FROM `File`'); $view.Execute(); $files=@(); while($row=$view.Fetch()){$files += ($row.StringData(1) -split '\|')[-1]}; $view.Close()
foreach($name in @('Agent.exe','Agent.dll','Agent.runtimeconfig.json','Microsoft.Web.Administration.dll','Microsoft.Data.SqlClient.dll')){if($files -notcontains $name){throw "Missing MSI file: $name"}}
$key=$db.OpenView("SELECT ``File``.``FileName`` FROM ``File``, ``Component`` WHERE ``File``.``File``=``Component``.``KeyPath`` AND ``Component``.``Component``='LabAgentService'"); $key.Execute(); $row=$key.Fetch()
if(-not $row -or (($row.StringData(1) -split '\|')[-1]) -ne 'Agent.exe'){throw 'Service component key path is not Agent.exe.'}; $key.Close()
Write-Host "PASS MSI metadata: $($files.Count) files, manual LocalService, no auto-start, lab gate"
$search=$db.OpenView("SELECT ``Signature_`` FROM ``AppSearch`` WHERE ``Property``='ESCLABSERVICEEXISTS'"); $search.Execute(); $row=$search.Fetch()
if(-not $row -or $row.StringData(1) -ne 'ExistingLabService'){throw 'Existing-service search missing.'}; $search.Close()
$locator=$db.OpenView("SELECT ``Root``,``Key``,``Name`` FROM ``RegLocator`` WHERE ``Signature_``='ExistingLabService'"); $locator.Execute(); $row=$locator.Fetch()
if(-not $row -or $row.IntegerData(1) -ne 2 -or $row.StringData(2) -ne 'SYSTEM\CurrentControlSet\Services\ESCPanelAgentLab' -or $row.StringData(3) -ne 'Type'){throw 'Existing-service registry lookup is incorrect.'}; $locator.Close()
if($conditions -notcontains 'Installed OR NOT ESCLABSERVICEEXISTS'){throw 'Existing service guard missing.'}
Write-Host 'PASS existing-service installation guard metadata'
