#requires -Version 5.1
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
# Inventory only. The IIS configuration store is never committed.
$dll = Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll'
if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'IIS management assembly is not installed.' }
Add-Type -Path $dll
$manager = New-Object Microsoft.Web.Administration.ServerManager
try {
    $sites = @($manager.Sites | ForEach-Object {
        $site = $_
        [pscustomobject]@{
            name = $site.Name
            id = $site.Id
            state = $site.State.ToString()
            applicationPool = $site.Applications['/'].ApplicationPoolName
            bindings = @($site.Bindings | ForEach-Object { [pscustomobject]@{ protocol = $_.Protocol; bindingInformation = $_.BindingInformation } })
        }
    })
    [pscustomobject]@{ collectedAtUtc = [DateTime]::UtcNow.ToString('o'); sites = $sites } | ConvertTo-Json -Depth 6
} finally { $manager.Dispose() }
