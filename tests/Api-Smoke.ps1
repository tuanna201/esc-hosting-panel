#requires -Version 5.1
[CmdletBinding()]
param([int]$Port = 18573)
$ErrorActionPreference = 'Stop'
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install .NET 10 SDK before running API smoke tests.' }
$project = Join-Path $PSScriptRoot '..\src\Api\Api.csproj'
$base = "http://127.0.0.1:$Port"
$key = [Guid]::NewGuid().ToString('N') + [Guid]::NewGuid().ToString('N')
$oldDevCert = $env:DOTNET_GENERATE_ASPNET_CERTIFICATE
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$oldKey = $env:ESC_PANEL_DEV_KEY
$oldAuth = $env:ESC_PANEL_EXPERIMENTAL_AUTH
$oldMtls = $env:ESC_PANEL_EXPERIMENTAL_AGENT_MTLS
$process = $null
try {
    # Bind a temporary port first to avoid contacting an unrelated service.
    $listener = New-Object System.Net.Sockets.TcpListener ([Net.IPAddress]::Loopback), $Port
    $listener.Start(); $listener.Stop()
    $env:ESC_PANEL_DEV_KEY = $key
    $env:ESC_PANEL_EXPERIMENTAL_AUTH = '0'
    $env:ESC_PANEL_EXPERIMENTAL_AGENT_MTLS = '0'
    & dotnet build $project --nologo
    if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }
    $dll = Join-Path $PSScriptRoot '..\src\Api\bin\Debug\net10.0\Api.dll'
    $process = Start-Process -FilePath 'dotnet' -ArgumentList @(('"' + $dll + '"'),'--urls',$base) -PassThru -WindowStyle Hidden
    $ready = $false
    for ($i = 0; $i -lt 60; $i++) {
        if ($process.HasExited) { throw "API process exited with code $($process.ExitCode)." }
        try { $response = Invoke-RestMethod -Uri "$base/api/v1/health" -TimeoutSec 1; if ($response.version -eq '0.1.0-alpha' -and $response.provisioning -eq $false) { $ready = $true; break } } catch {}
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'API did not become ready.' }
    try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/auth/me" | Out-Null; throw 'Experimental auth unexpectedly enabled.' }
    catch { if (-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 404) { throw } }
    Write-Host 'PASS experimental authentication disabled by default'
    $body = '{"name":"demo","hostname":"demo.example.com","port":80}'
    function Assert-Status([string]$payload, [string]$token, [int]$expected) {
        try {
            $headers = @{}; if ($token) { $headers['X-ESC-Dev-Key'] = $token }
            $result = Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/validate/site" -Method Post -ContentType 'application/json' -Headers $headers -Body $payload
            $status = [int]$result.StatusCode
        } catch {
            if (-not $_.Exception.Response) { throw }
            $status = [int]$_.Exception.Response.StatusCode
        }
        if ($status -ne $expected) { throw "Expected HTTP $expected, received $status." }
        Write-Host "PASS HTTP $status"
    }
    Assert-Status $body '' 401
    Assert-Status $body 'wrong-key' 401
    Assert-Status '{bad json' '' 401
    Assert-Status '{bad json' $key 400
    Assert-Status $body $key 200
    Assert-Status '{"name":"../demo","hostname":"bad..example","port":0}' $key 400
    try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/metrics/host" | Out-Null; throw 'Metrics unexpectedly allowed anonymous access.' }
    catch { if (-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 401) { throw } }
    $metrics = Invoke-RestMethod -Uri "$base/api/v1/metrics/host" -Headers @{ 'X-ESC-Dev-Key' = $key }
    if (-not $metrics.machineName -or -not $metrics.memory -or $metrics.memory.totalBytes -le 0 -or $metrics.memory.availableBytes -gt $metrics.memory.totalBytes) { throw 'Invalid Windows memory data.' }
    if ($null -eq $metrics.cpuPercent -or $metrics.cpuPercent -lt 0 -or $metrics.cpuPercent -gt 100) { throw 'Invalid CPU data.' }
    foreach ($disk in $metrics.disks) { if ($disk.totalBytes -le 0 -or $disk.availableBytes -lt 0 -or $disk.availableBytes -gt $disk.totalBytes) { throw 'Invalid disk data.' } }
    try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/metrics/services" | Out-Null; throw 'Services unexpectedly allowed anonymous access.' }
    catch { if (-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 401) { throw } }
    $services = @((Invoke-RestMethod -Uri "$base/api/v1/metrics/services" -Headers @{ 'X-ESC-Dev-Key' = $key }) | ForEach-Object { $_ })
    if ($services.Count -ne 2 -or @($services | Where-Object { $_.name -notin @('W3SVC','WAS') }).Count -ne 0 -or @($services | Where-Object { -not $_.state }).Count -ne 0) { throw 'Unexpected services result.' }
    Write-Host 'PASS protected host metrics and services'

} finally {
    if ($process -and -not $process.HasExited) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE = $oldDevCert
    $env:ESC_PANEL_DEV_KEY = $oldKey
    $env:ESC_PANEL_EXPERIMENTAL_AUTH = $oldAuth
    $env:ESC_PANEL_EXPERIMENTAL_AGENT_MTLS = $oldMtls
}


