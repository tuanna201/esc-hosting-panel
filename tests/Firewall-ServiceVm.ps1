#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$CaPath,
    [Parameter(Mandatory)][string]$ClientPath,
    [Parameter(Mandatory)][string]$WebsiteLocalAddress,
    [Parameter(Mandatory)][string]$DotnetPath,
    [Parameter(Mandatory)][string]$AgentPath
)

$ErrorActionPreference = 'Stop'
if ($env:ESC_AGENT_LAB_FIREWALL -ne 'DISPOSABLE_VM_ONLY' -or
    [Environment]::OSVersion.Version.Build -ne 14393 -or
    (Get-CimInstance Win32_OperatingSystem).ProductType -eq 1) {
    throw 'The firewall service test requires the Windows Server 2016 QA VM.'
}
$name = 'ESCPanelFirewallLab'
$key = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"
if (Test-Path -LiteralPath $key) { throw 'The firewall test service already exists.' }
$exe = (Resolve-Path -LiteralPath $DotnetPath).Path
$assembly = (Resolve-Path -LiteralPath $AgentPath).Path
$ca = (Resolve-Path -LiteralPath $CaPath).Path
$certificate = $null
$registered = $false
try {
    if (!$env:ESC_PANEL_TEST_CLIENT_PFX_PASSWORD) { throw 'A disposable PFX password is required.' }
    $password = ConvertTo-SecureString $env:ESC_PANEL_TEST_CLIENT_PFX_PASSWORD -AsPlainText -Force
    Remove-Item Env:ESC_PANEL_TEST_CLIENT_PFX_PASSWORD
    try { $certificate = Import-PfxCertificate -FilePath $ClientPath -CertStoreLocation 'Cert:\LocalMachine\My' -Password $password }
    finally { $password.Dispose() }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $pin = [BitConverter]::ToString($sha.ComputeHash($certificate.RawData)).Replace('-', '') }
    finally { $sha.Dispose() }

    $imagePath = '"{0}" "{1}" --firewall-vm-service' -f $exe, $assembly
    New-Service -Name $name -BinaryPathName $imagePath -StartupType Manual | Out-Null
    $registered = $true
    $config = @('ESC_AGENT_LAB_FIREWALL=DISPOSABLE_VM_ONLY', "ESC_AGENT_FIREWALL_SITE_IP=$WebsiteLocalAddress",
        "ESC_AGENT_LAB_CA=$ca", "ESC_AGENT_CLIENT_CERT_SHA256=$pin")
    New-ItemProperty -LiteralPath $key -Name Environment -PropertyType MultiString -Value $config | Out-Null
    Start-Service -Name $name
    $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
    if ($service.State -ne 'Running' -or $service.StartName -ne 'LocalSystem') {
        throw 'The dedicated firewall service did not start under the expected QA account.'
    }
    [Console]::WriteLine('FIREWALL_SERVICE_READY')
    [void][Console]::ReadLine()
}
finally {
    try {
        if ($registered) {
            Stop-Service -Name $name -ErrorAction Stop
            & "$env:SystemRoot\System32\sc.exe" delete $name | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Could not remove the temporary firewall service.' }
        }
    }
    finally {
        if ($certificate) { Remove-Item -LiteralPath "Cert:\LocalMachine\My\$($certificate.Thumbprint)" -DeleteKey }
    }
}
