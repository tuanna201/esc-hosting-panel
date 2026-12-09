#requires -Version 5.1
[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='High')]
param(
 [Parameter(Mandatory=$true)][string]$SourceDirectory,
 [Parameter(Mandatory=$true)][string]$InstallDirectory,
 [switch]$AcknowledgeDisposableVm
)
$ErrorActionPreference='Stop'
if (-not $AcknowledgeDisposableVm) { throw 'Explicit disposable VM acknowledgement is required.' }
$source=(Resolve-Path -LiteralPath $SourceDirectory).Path
$target=[IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
if ($InstallDirectory -notmatch '^[A-Za-z]:\\' -or $target.StartsWith('\\') -or $target -eq [IO.Path]::GetPathRoot($target).TrimEnd('\')) { throw 'Install directory must be a non-root local absolute path.' }
if (Test-Path -LiteralPath $target) { throw 'Install directory already exists; refusing to overwrite.' }
$parent=Split-Path -Parent $target
if (-not (Test-Path -LiteralPath $parent -PathType Container)) { throw 'Protected parent directory must already exist.' }
if (-not (Test-Path -LiteralPath (Join-Path $source 'Agent.exe') -PathType Leaf)) { throw 'Published Agent.exe was not found.' }
if (Get-Service -Name 'ESCPanelAgentLab' -ErrorAction SilentlyContinue) { throw 'Lab service already exists.' }
foreach ($base in @($source,$parent)) {
 $item=Get-Item -LiteralPath $base -Force
 while ($item) { if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse points are not allowed in source or parent ancestry.' }; $item=$item.Parent }
}
if (Get-ChildItem -LiteralPath $source -Recurse -Force | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint } | Select-Object -First 1) { throw 'Source contains a reparse point.' }
$agentSid=[Security.Principal.WindowsIdentity]::GetCurrent().User
$systemSid=New-Object Security.Principal.SecurityIdentifier ([Security.Principal.WellKnownSidType]::LocalSystemSid,$null)
$adminsSid=New-Object Security.Principal.SecurityIdentifier ([Security.Principal.WellKnownSidType]::BuiltinAdministratorsSid,$null)
$localServiceSid=New-Object Security.Principal.SecurityIdentifier ([Security.Principal.WellKnownSidType]::LocalServiceSid,$null)
$trusted=@($agentSid.Value,$systemSid.Value,$adminsSid.Value)
$parentAcl=Get-Acl -LiteralPath $parent
$owner=$parentAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value
if (-not $parentAcl.AreAccessRulesProtected -or $owner -notin $trusted) { throw 'Parent must have a protected ACL and trusted owner.' }
$writeRights=[Security.AccessControl.FileSystemRights]::Write -bor [Security.AccessControl.FileSystemRights]::Delete -bor [Security.AccessControl.FileSystemRights]::DeleteSubdirectoriesAndFiles -bor [Security.AccessControl.FileSystemRights]::ChangePermissions -bor [Security.AccessControl.FileSystemRights]::TakeOwnership
foreach($rule in $parentAcl.GetAccessRules($true,$true,[Security.Principal.SecurityIdentifier])) {
 if ($rule.IsInherited -or ($rule.AccessControlType -eq 'Allow' -and $rule.IdentityReference.Value -notin $trusted -and ($rule.FileSystemRights -band $writeRights))) { throw 'Parent permits untrusted modification.' }
}
if ($PSCmdlet.ShouldProcess("$target and service ESCPanelAgentLab", 'Install stopped LocalService lab agent')) {
 $principal=New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
 if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as administrator on the disposable VM.' }
 $security=New-Object Security.AccessControl.DirectorySecurity
 $security.SetAccessRuleProtection($true,$false)
 foreach($sid in @($agentSid,$systemSid,$adminsSid)) {
  $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule ($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')))
 }
 $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule ($localServiceSid,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow')))
 try {
  (New-Object IO.DirectoryInfo $target).Create($security)
  Copy-Item -Path (Join-Path $source '*') -Destination $target -Recurse -Force
  $empty=New-Object Security.SecureString
  $credential=New-Object Management.Automation.PSCredential ('NT AUTHORITY\LocalService',$empty)
  $binary='"' + (Join-Path $target 'Agent.exe') + '"'
  New-Service -Name 'ESCPanelAgentLab' -DisplayName 'ESC Hosting Panel Agent (Lab)' -BinaryPathName $binary -StartupType Manual -Credential $credential | Out-Null
  Write-Host 'Installed stopped. No IIS operation or remote worker is enabled.'
 } catch {
  Write-Warning 'Installation failed. Inspect the dedicated directory and ESCPanelAgentLab service before any manual cleanup; the destination was absent at preflight.'
  throw
 }
}
