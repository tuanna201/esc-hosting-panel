#requires -Version 5.1
[CmdletBinding()]
param(
 [Parameter(Mandatory)][string]$CaPath,
 [Parameter(Mandatory)][string]$ClientPath
)
$ErrorActionPreference='Stop'
if ($env:ESC_PANEL_TEST_SERVICE_VM -ne 'DISPOSABLE_VM_ONLY' -or
    [Environment]::OSVersion.Version.Build -ne 14393 -or
    (Get-CimInstance Win32_OperatingSystem).ProductType -ne 3) {
 throw 'This check requires an explicitly acknowledged Windows Server 2016 lab VM.'
}
$principal=New-Object Security.Principal.WindowsPrincipal ([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Administrator is required.' }
$name='ESCPanelAgentLab'
$service=Get-CimInstance Win32_Service -Filter "Name='$name'"
$expected=Join-Path $env:ProgramFiles 'ESC\HostingPanelLab\Agent\Agent.exe'
if (!$service -or $service.State -ne 'Running' -or $service.StartMode -ne 'Auto' -or
    $service.StartName -ne 'NT AUTHORITY\LocalService' -or $service.PathName.Trim('"') -ne $expected) {
 throw 'Expected a running, automatically started ESC MSI lab Agent under LocalService.'
}
$serviceKey="HKLM:\SYSTEM\CurrentControlSet\Services\$name"
if ((Get-Item -LiteralPath $serviceKey).GetValueNames() -contains 'Environment') {
 throw 'The lab Agent already has service-specific environment settings.'
}

$root=Join-Path $env:ProgramData ('EscAgentServiceSmoke-'+[Guid]::NewGuid().ToString('N'))
$ca=Join-Path $root 'qa-ca.cer'
$admins=New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'
$system=New-Object Security.Principal.SecurityIdentifier 'S-1-5-18'
$localService=New-Object Security.Principal.SecurityIdentifier 'S-1-5-19'
$acl=New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true,$false)
$acl.SetOwner($admins)
foreach ($sid in $admins,$system) {
 $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($sid,'FullControl','ContainerInherit,ObjectInherit','None','Allow')))
}
$acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($localService,'ReadAndExecute','ContainerInherit,ObjectInherit','None','Allow')))
$cert=$null
$privateKey=$null
$changedStartup=$false
$wroteEnvironment=$false
try {
 (New-Object IO.DirectoryInfo $root).Create($acl)
 Copy-Item -LiteralPath $CaPath -Destination $ca
 if (!$env:ESC_PANEL_TEST_CLIENT_PFX_PASSWORD) { throw 'A disposable client PFX password is required.' }
 $password=ConvertTo-SecureString $env:ESC_PANEL_TEST_CLIENT_PFX_PASSWORD -AsPlainText -Force
 Remove-Item Env:ESC_PANEL_TEST_CLIENT_PFX_PASSWORD
 try {
  $cert=Import-PfxCertificate -FilePath $ClientPath -CertStoreLocation 'Cert:\LocalMachine\My' -Password $password
 } finally { $password.Dispose() }
 $privateKey=[Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
 if ($privateKey -isnot [Security.Cryptography.RSACng] -or !$privateKey.Key.IsMachineKey) { throw 'Expected a CNG machine private key.' }
 $keyPath=Join-Path (Join-Path $env:ProgramData 'Microsoft\Crypto\Keys') $privateKey.Key.UniqueName
 $keyFile=Get-Item -LiteralPath $keyPath -Force
 if ($keyFile.PSIsContainer -or ($keyFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unexpected CNG key storage.' }
 $keyAcl=Get-Acl -LiteralPath $keyPath
 $keyAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($localService,'Read','Allow')))
 Set-Acl -LiteralPath $keyPath -AclObject $keyAcl
 $hash=[Security.Cryptography.SHA256]::Create()
 try { $pin=[BitConverter]::ToString($hash.ComputeHash($cert.RawData)).Replace('-','') } finally { $hash.Dispose() }
 $config=@('ESC_AGENT_LAB_SERVICE=1','ESC_AGENT_LAB_CLAIM_ONLY=1',"ESC_AGENT_LAB_CA=$ca","ESC_AGENT_CLIENT_CERT_SHA256=$pin")
 Set-Service -Name $name -StartupType Manual
 $changedStartup=$true
 Stop-Service -Name $name
 New-ItemProperty -LiteralPath $serviceKey -Name Environment -PropertyType MultiString -Value $config | Out-Null
 $wroteEnvironment=$true
 Start-Service -Name $name
 [Console]::WriteLine('SERVICE_READY')
 [void][Console]::ReadLine()
} finally {
 try {
  if ($changedStartup) {
   Stop-Service -Name $name -ErrorAction Stop
   if ($wroteEnvironment) { Remove-ItemProperty -LiteralPath $serviceKey -Name Environment }
   Set-Service -Name $name -StartupType Automatic
   Start-Service -Name $name
  }
 } finally {
  try {
   if ($cert) { Remove-Item -LiteralPath "Cert:\LocalMachine\My\$($cert.Thumbprint)" -DeleteKey }
  } finally {
   if ($privateKey) { $privateKey.Dispose() }
   if ($cert) { $cert.Dispose() }
   if (Test-Path -LiteralPath $ca) { [IO.File]::Delete($ca) }
   if (Test-Path -LiteralPath $root) { [IO.Directory]::Delete($root,$false) }
  }
 }
}
