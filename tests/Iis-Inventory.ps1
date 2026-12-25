#requires -Version 5.1
# Read-only regression test on an IIS host. Pass the published Agent.exe path.
param([Parameter(Mandatory)][string]$Agent, [long]$ExpectedUnknownId = 0)
$ErrorActionPreference = 'Stop'
Import-Module WebAdministration
$expected = @(Get-Website)
if (!$expected.Count) { throw 'At least one configured IIS site is required.' }
$raw = & $Agent --inventory
if ($LASTEXITCODE -ne 0) { throw "Inventory failed: $LASTEXITCODE" }
$iis = ($raw | ConvertFrom-Json).iis
if ($iis.status -ne 'ok' -or $iis.sites.Count -ne $expected.Count) { throw 'Incomplete IIS inventory.' }
$affected = @($iis.sites | Where-Object { $_.Errors.Count -gt 0 })
if ($null -eq $iis.affectedSites -or $affected.Count -ne $iis.affectedSites) { throw 'Incorrect affectedSites count.' }
foreach ($site in $expected) {
    $matchesById = @($iis.sites | Where-Object { $_.Id -eq $site.Id })
    if ($matchesById.Count -ne 1) { throw "Missing or duplicate site $($site.Id)" }
    $row = $matchesById[0]
    if ($row.Name -ne $site.Name -or $row.Bindings.Count -ne $site.Bindings.Collection.Count) {
        throw "Lost site configuration for $($site.Id)"
    }
    if ($site.Id -eq $ExpectedUnknownId) {
        if ($row.State -ne 'Unknown' -or ($row.Errors -join ',') -ne 'State') { throw 'Expected an isolated state failure.' }
    } elseif ($site.State -and ($row.State -ne [string]$site.State -or $row.Errors.Count)) {
        throw "Unexpected degradation for site $($site.Id)"
    }
    Write-Output "Site $($row.Id): $($row.State), bindings=$($row.Bindings.Count), errors=$($row.Errors -join ',')"
}
if ($ExpectedUnknownId -and ($affected.Count -ne 1 -or $affected[0].Id -ne $ExpectedUnknownId -or $expected.Count -lt 2)) {
    throw 'Expected one degraded site alongside healthy sites.'
}
Write-Output "PASS sites=$($iis.sites.Count) affected=$($iis.affectedSites)"
