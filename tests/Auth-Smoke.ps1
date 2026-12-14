#requires -Version 5.1
$ErrorActionPreference = 'Stop'
if (-not $env:ESC_PANEL_TEST_DATABASE) { throw 'Dedicated test database required.' }
$env:ESC_PANEL_EXPERIMENTAL_AUTH = '1'
$env:ESC_PANEL_DATABASE = $env:ESC_PANEL_TEST_DATABASE
$bytes=New-Object byte[] 32
$rng=[System.Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
$env:ESC_PANEL_JWT_KEY=[Convert]::ToBase64String($bytes)
$api=Join-Path $PSScriptRoot '..\src\Api\bin\Debug\net10.0\Api.dll'
$base='http://127.0.0.1:18575'
$listener=New-Object System.Net.Sockets.TcpListener ([Net.IPAddress]::Loopback),18575
$listener.Start(); $listener.Stop()
$p=$null
function CheckStatus([string]$url,[string]$method,[string]$body,[int]$expected) {
 try { if ($method -eq 'GET') { $response=Invoke-WebRequest -UseBasicParsing -Uri $url -Method GET } else { $response=Invoke-WebRequest -UseBasicParsing -Uri $url -Method $method -ContentType 'application/json' -Body $body }; $status=[int]$response.StatusCode }
 catch { if (-not $_.Exception.Response) { throw }; $status=[int]$_.Exception.Response.StatusCode }
 if($status -ne $expected){throw "Expected HTTP $expected, got $status"}
}
try {
 $p=Start-Process -FilePath 'dotnet' -ArgumentList @(('"'+$api+'"'),'--urls',$base) -PassThru -WindowStyle Hidden
 $ready=$false
 for($i=0;$i -lt 30;$i++){if($p.HasExited){throw 'API exited'}; try{$h=Invoke-RestMethod -Uri "$base/api/v1/health" -TimeoutSec 1;if($h.status -eq 'ok'){$ready=$true;break}}catch{};Start-Sleep -Milliseconds 500}
 if(-not $ready){throw 'API did not become ready'}
 CheckStatus "$base/api/v1/auth/me" GET '' 401
 CheckStatus "$base/api/v1/auth/login" POST '{"username":"auth-test","password":"wrong-password"}' 401
 $login=Invoke-RestMethod -Uri "$base/api/v1/auth/login" -Method Post -ContentType 'application/json' -Body '{"username":"auth-test","password":"temporary-test-password-1234"}'
 if(-not $login.accessToken -or $login.expiresIn -ne 600){throw 'Invalid login response'}
 $me=Invoke-RestMethod -Uri "$base/api/v1/auth/me" -Headers @{ Authorization = "Bearer $($login.accessToken)" }
 if($me.role -ne 'Customer' -or @($me.tenants) -notcontains 'tenant-a'){throw 'Principal scope mismatch'}
 $headers=@{ Authorization = "Bearer $($login.accessToken)" }
 $jobResponse=Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/tenants/tenant-a/jobs" -Headers $headers
 $jobs=$jobResponse.Content | ConvertFrom-Json
 $jobs=@($jobs)
 if($jobs.Count -lt 1 -or @($jobs | Where-Object { $_.platform -ne 'windows' -or $_.state -notin @('queued','leased','succeeded','needsAttention') }).Count -ne 0){throw 'Unexpected tenant jobs'}
 if (@($jobs | Where-Object { $_.state -eq 'leased' -and $_.leaseExpired -eq $true }).Count -lt 1) { throw 'Expired lease was not exposed for review' }
 try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/tenants/tenant-b/jobs" -Headers $headers | Out-Null; throw 'Cross-tenant access allowed' }
 catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 403){throw} }
 CheckStatus "$base/api/v1/tenants/tenant-a/jobs" GET '' 401
 $postHeaders=@{ Authorization = "Bearer $($login.accessToken)"; 'Idempotency-Key' = 'http-test-123456' }
 CheckStatus "$base/api/v1/tenants/tenant-a/jobs" POST '{}' 409
 $websites="$base/api/v1/tenants/tenant-a/websites"
 $createBody = '{"serverId":"server-a","platform":"windows","subscriptionId":"849a67e5-6fa4-4021-b2e8-62b4b8ff5328","name":"httpdemo","hostname":"http.example.com","port":80}'
 try { Invoke-WebRequest -UseBasicParsing -Uri $websites -Method Post -ContentType 'application/json' -Body $createBody | Out-Null; throw 'Anonymous create accepted' }
 catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 401){throw} }
 try { Invoke-WebRequest -UseBasicParsing -Uri $websites -Method Post -Headers $postHeaders -ContentType 'application/json' -Body '{"serverId":"server-a","platform":"windows","name":"../bad","hostname":"bad..example","port":0}' | Out-Null; throw 'Invalid site accepted' }
 catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 400){throw} }
 $created=Invoke-RestMethod -Uri $websites -Method Post -Headers $postHeaders -ContentType 'application/json' -Body $createBody
 $again=Invoke-RestMethod -Uri $websites -Method Post -Headers $postHeaders -ContentType 'application/json' -Body $createBody
 if(-not $created.jobId -or $created.existing -or -not $again.existing -or $again.jobId -ne $created.jobId -or $created.state -ne 'queued'){throw 'Job idempotency failed'}
 $detail=Invoke-RestMethod -Uri "$base/api/v1/tenants/tenant-a/jobs/$($created.jobId)" -Headers $headers
 if($detail.jobId -ne $created.jobId -or $detail.siteName -ne 'httpdemo' -or $detail.hostname -ne 'http.example.com' -or $detail.state -ne 'queued'){throw 'Job detail lookup failed'}
 try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/tenants/tenant-a/jobs/$([Guid]::NewGuid())" -Headers $headers | Out-Null; throw 'Missing job unexpectedly returned' }
 catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 404){throw} }
 try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/tenants/tenant-b/jobs/$($created.jobId)" -Headers $headers | Out-Null; throw 'Cross-tenant job detail allowed' }
 catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 403){throw} }
 try { Invoke-WebRequest -UseBasicParsing -Uri $websites -Method Post -Headers $postHeaders -ContentType 'application/json' -Body '{"serverId":"server-b","platform":"windows","subscriptionId":"849a67e5-6fa4-4021-b2e8-62b4b8ff5328","name":"httpdemo","hostname":"http.example.com","port":80}' | Out-Null; throw 'Conflicting key accepted' }
 catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 409){throw} }
 $postHeaders['Idempotency-Key']='http-test-987654'
 try { Invoke-WebRequest -UseBasicParsing -Uri $websites -Method Post -Headers $postHeaders -ContentType 'application/json' -Body '{"serverId":"unassigned","platform":"windows","subscriptionId":"849a67e5-6fa4-4021-b2e8-62b4b8ff5328","name":"httpdemo","hostname":"http.example.com","port":80}' | Out-Null; throw 'Unassigned server accepted' }
 catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 403){throw} }
 try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/tenants/tenant-b/websites" -Method Post -Headers $postHeaders -ContentType 'application/json' -Body $createBody | Out-Null; throw 'Cross-tenant create accepted' }
 catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 403){throw} }

 if ($env:ESC_PANEL_DISPOSABLE_DB -eq '1') {
  $client=$env:ESC_PANEL_TEST_MARIADB_EXE
  if(-not $client){throw 'Disposable MariaDB client path is required.'}
  & $client --no-defaults --protocol=tcp --skip-ssl -h 127.0.0.1 -P 23316 -u root esc_panel_test -e "UPDATE panel_accounts SET enabled=0 WHERE username='auth-test'"
  if($LASTEXITCODE -ne 0){throw 'Disabling test account failed'}
  try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/v1/auth/me" -Headers $headers | Out-Null; throw 'Disabled account token accepted' }
  catch { if(-not $_.Exception.Response -or [int]$_.Exception.Response.StatusCode -ne 401){throw} }
 }
 1..3 | ForEach-Object { CheckStatus "$base/api/v1/auth/login" POST '{"username":"auth-test","password":"wrong-password"}' 401 }
 CheckStatus "$base/api/v1/auth/login" POST '{"username":"auth-test","password":"wrong-password"}' 429
 Write-Host 'PASS local login, tenant-scoped jobs, idempotency and rate limit'
} finally {
 if($p -and -not $p.HasExited){Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue}
 Remove-Item Env:ESC_PANEL_EXPERIMENTAL_AUTH,Env:ESC_PANEL_DATABASE,Env:ESC_PANEL_JWT_KEY -ErrorAction SilentlyContinue
}
