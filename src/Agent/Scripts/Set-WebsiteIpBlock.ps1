#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][Guid]$RuleId,
    [Parameter(Mandatory)][ValidateSet('Enable', 'Disable', 'Remove')][string]$Action,
    [Parameter(Mandatory)][string]$WebsiteLocalAddress,
    [Parameter(Mandatory)][string]$RemoteAddress
)

$ErrorActionPreference = 'Stop'

function ConvertTo-RuleAddress([string]$Value, [bool]$AllowPrefix, [bool]$ReadFirewallFilter = $false) {
    $parts = $Value.Split('/')
    if ($parts.Count -gt 2 -or (!$AllowPrefix -and $parts.Count -ne 1) -or
        $parts[0] -notmatch '\A[0-9a-fA-F:.]+\z') {
        throw 'Expected a literal IP address or network.'
    }

    $address = $null
    if (![Net.IPAddress]::TryParse($parts[0], [ref]$address)) {
        throw 'Invalid IP address.'
    }
    $isIpv4 = $address.AddressFamily -eq [Net.Sockets.AddressFamily]::InterNetwork
    if (($isIpv4 -and $parts[0] -ne $address.ToString()) -or $address.IsIPv4MappedToIPv6 -or
        [Net.IPAddress]::IsLoopback($address) -or $address.Equals([Net.IPAddress]::Any) -or
        $address.Equals([Net.IPAddress]::IPv6Any)) {
        throw 'Expected a canonical, non-loopback IP address.'
    }

    if ($parts.Count -eq 1) { return $address.ToString() }

    $maxPrefix = $address.GetAddressBytes().Length * 8
    $prefixText = $parts[1]
    if ($ReadFirewallFilter -and $isIpv4 -and $prefixText.Contains('.')) {
        $mask = $null
        if (![Net.IPAddress]::TryParse($prefixText, [ref]$mask) -or $prefixText -ne $mask.ToString()) {
            throw 'Invalid IPv4 subnet mask from Windows Firewall.'
        }
        $maskBits = -join ($mask.GetAddressBytes() | ForEach-Object { [Convert]::ToString([int]$_, 2).PadLeft(8, '0') })
        if ($maskBits -notmatch '\A1+0*\z') { throw 'Invalid IPv4 subnet mask from Windows Firewall.' }
        $prefixText = $maskBits.TrimEnd('0').Length.ToString()
    }

    $prefix = 0
    if ($prefixText -notmatch '\A[0-9]{1,3}\z' -or ![int]::TryParse($prefixText, [ref]$prefix) -or
        $prefix -lt 1 -or $prefix -gt $maxPrefix) {
        throw 'Invalid network prefix.'
    }
    $bytes = $address.GetAddressBytes()
    for ($bit = $prefix; $bit -lt $maxPrefix; $bit++) {
        $index = $bit -shr 3
        $bytes[$index] = $bytes[$index] -band (0xff -bxor (0x80 -shr ($bit -band 7)))
    }
    $network = [Net.IPAddress]::new($bytes).ToString()
    if ($prefix -eq $maxPrefix) { return $network }
    return "$network/$prefix"
}

function Assert-WebsiteRule($Rule) {
    if ($Rule.Group -cne $group -or $Rule.Direction -ne 'Inbound' -or $Rule.Action -ne 'Block') {
        throw 'Firewall rule name is already in use.'
    }

    $ports = $Rule | Get-NetFirewallPortFilter
    $addresses = $Rule | Get-NetFirewallAddressFilter
    $localPorts = @($ports.LocalPort)
    if ($ports.Protocol -ne 'TCP' -or $localPorts.Count -ne 2 -or
        $localPorts -notcontains '80' -or $localPorts -notcontains '443' -or
        @($addresses.LocalAddress).Count -ne 1 -or @($addresses.RemoteAddress).Count -ne 1 -or
        (ConvertTo-RuleAddress (@($addresses.LocalAddress)[0]) $true $true) -ne $localIp -or
        (ConvertTo-RuleAddress (@($addresses.RemoteAddress)[0]) $true $true) -ne $remoteIp) {
        throw 'Firewall rule filters do not match the requested rule.'
    }
}

if ($RuleId -eq [Guid]::Empty) { throw 'A non-empty rule ID is required.' }
$localIp = ConvertTo-RuleAddress $WebsiteLocalAddress $false
$remoteIp = ConvertTo-RuleAddress $RemoteAddress $true
$group = 'ESC Hosting Panel - Website IP Blocks'
$name = 'ESC.WebsiteIpBlock.' + $RuleId.ToString('N')
$store = 'PersistentStore'

Import-Module NetSecurity
$rules = @(Get-NetFirewallRule -PolicyStore $store | Where-Object Name -EQ $name)
if ($rules.Count -gt 1) { throw 'The firewall rule is ambiguous.' }
if ($rules.Count -eq 1) { Assert-WebsiteRule $rules[0] }

switch ($Action) {
    'Remove' {
        if ($rules.Count -eq 1) { $rules[0] | Remove-NetFirewallRule }
    }
    'Disable' {
        if ($rules.Count -eq 1) { $rules[0] | Disable-NetFirewallRule }
    }
    'Enable' {
        if ($rules.Count -eq 0) {
            if (!(Get-NetIPAddress -IPAddress $localIp -ErrorAction SilentlyContinue)) {
                throw 'The website address is not assigned to this server.'
            }
            $rule = New-NetFirewallRule -PolicyStore $store -Name $name -DisplayName $name -Group $group `
                -Direction Inbound -Action Block -Enabled False -Protocol TCP -LocalPort 80,443 `
                -LocalAddress $localIp -RemoteAddress $remoteIp
            Assert-WebsiteRule $rule
        } else {
            $rule = $rules[0]
        }
        $rule | Enable-NetFirewallRule
    }
}
