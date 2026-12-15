#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Net.IPAddress]$WebsiteLocalAddress,
    [switch]$UseSubnet
)

$ErrorActionPreference = 'Stop'
$os = Get-CimInstance Win32_OperatingSystem
if ($os.BuildNumber -ne '14393' -or $os.ProductType -eq 1) {
    throw 'Run this test on the isolated Windows Server 2016 VM.'
}

$executor = Join-Path $PSScriptRoot '../src/Agent/Scripts/Set-WebsiteIpBlock.ps1'
$tokens = $null
$parseErrors = $null
$null = [Management.Automation.Language.Parser]::ParseFile($executor, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count -gt 0) { throw ($parseErrors -join "`n") }

$ruleId = [Guid]::NewGuid()
$name = 'ESC.WebsiteIpBlock.' + $ruleId.ToString('N')
$remoteAddress = if ($WebsiteLocalAddress.AddressFamily -eq 'InterNetwork') { '192.0.2.51' } else { '2001:db8::51' }
if ($UseSubnet) {
    $remoteAddress = if ($WebsiteLocalAddress.AddressFamily -eq 'InterNetwork') { '192.0.2.48/28' } else { '2001:db8::/64' }
}
$mismatchedAddress = if ($WebsiteLocalAddress.AddressFamily -eq 'InterNetwork') { '192.0.2.52' } else { '2001:db8::52' }
$arguments = @{
    RuleId = $ruleId
    WebsiteLocalAddress = $WebsiteLocalAddress.ToString()
    RemoteAddress = $remoteAddress
}

try {
    & $executor @arguments -Action Enable
    & $executor @arguments -Action Enable
    $active = @(Get-NetFirewallRule -PolicyStore ActiveStore -Name $name)
    if ($active.Count -ne 1 -or $active[0].Enabled -ne 'True') { throw 'The rule is not active.' }

    $rejected = $false
    try {
        & $executor -RuleId $ruleId -WebsiteLocalAddress $arguments.WebsiteLocalAddress `
            -RemoteAddress $mismatchedAddress -Action Remove
    } catch {
        if ($_.Exception.Message -ne 'Firewall rule filters do not match the requested rule.') { throw }
        $rejected = $true
    }
    if (!$rejected) { throw 'Removing an existing rule with a different address was accepted.' }

    & $executor @arguments -Action Disable
    $disabled = Get-NetFirewallRule -PolicyStore PersistentStore -Name $name
    if ($disabled.Enabled -ne 'False') { throw 'The rule is still enabled.' }

    & $executor @arguments -Action Enable
    & $executor @arguments -Action Remove
    & $executor @arguments -Action Remove
} finally {
    & $executor @arguments -Action Remove
}

$remaining = @(Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object Name -EQ $name)
if ($remaining.Count -ne 0) { throw 'The test firewall rule still exists.' }
Write-Output 'PASS Windows Server 2016 firewall rule lifecycle and mismatched-address protection'
