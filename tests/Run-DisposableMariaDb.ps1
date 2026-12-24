#requires -Version 5.1
param([string]$MariaDbBin, [switch]$WindowsCustomerIis)
$ErrorActionPreference if ($WindowsCustomerIis) {
  if ($env:ESC_PANEL_TEST_WINDOWS_IIS -ne 'DISPOSABLE_VM_ONLY') { throw 'IIS test requires a disposable Windows runner.' }
  & dotnet build src/Api/Api.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }
  & dotnet build src/Agent/Agent.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Agent build failed.' }
  & dotnet run --project tests/Fleet.HttpIntegration --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Windows browser and IIS acceptance failed.' }
  return
 }
 $env:ESC_PANEL_TEST_MARIADB_EXE=$client 'Stop'
$root=Split-Path -Parent $PSScriptRoot
Set-Location $root
$bin=if($MariaDbBin){(Resolve-Path -LiteralPath $MariaDbBin).Path}else{Join-Path $root '.tools\mariadb\mariadb-11.8.10-winx64\bin'}
if (-not (Test-Path -LiteralPath (Join-Path $bin 'mariadbd.exe'))) { throw 'The selected portable MariaDB bin directory must contain mariadbd.exe.' }
$toolsDirectory=Join-Path $root '.tools'
if (!(Test-Path -LiteralPath $toolsDirectory -PathType Container)) { New-Item -ItemType Directory -Path $toolsDirectory | Out-Null }
$data=Join-Path $root ('.tools\mariadb-test-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $data) { throw 'Test data directory already exists; refusing to reuse it.' }
$listener=New-Object System.Net.Sockets.TcpListener ([Net.IPAddress]::Loopback),23316
$listener.Start(); $listener.Stop()
$password=[Guid]::NewGuid().ToString('N')+[Guid]::NewGuid().ToString('N')
& (Join-Path $bin 'mariadb-install-db.exe') "--datadir=$data" "--password=$password" --port=23316 --silent
if($LASTEXITCODE -ne 0){throw 'Database initialization failed.'}
$server=Join-Path $bin 'mariadbd.exe'
$serverArgs=@('--no-defaults',('"--datadir='+$data+'"'),'--port=23316','--bind-address=127.0.0.1','--console')
$p=Start-Process -FilePath $server -ArgumentList $serverArgs -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $root '.tools\mariadb-stdout.log') -RedirectStandardError (Join-Path $root '.tools\mariadb-stderr.log')
$oldDevCert=$env:DOTNET_GENERATE_ASPNET_CERTIFICATE
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
$env:MYSQL_PWD=$password
try {
 $client=Join-Path $bin 'mariadb.exe'
 $ready=$false
 $ErrorActionPreference if ($WindowsCustomerIis) {
  if ($env:ESC_PANEL_TEST_WINDOWS_IIS -ne 'DISPOSABLE_VM_ONLY') { throw 'IIS test requires a disposable Windows runner.' }
  & dotnet build src/Api/Api.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }
  & dotnet build src/Agent/Agent.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Agent build failed.' }
  & dotnet run --project tests/Fleet.HttpIntegration --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Windows browser and IIS acceptance failed.' }
  return
 }
 $env:ESC_PANEL_TEST_MARIADB_EXE=$client 'Continue'
 for($i=0;$i -lt 40;$i++) { if($p.HasExited){throw 'Test database process exited.'}; & $client --no-defaults --protocol=tcp --skip-ssl -h 127.0.0.1 -P 23316 -u root -e 'SELECT 1' 2>$null | Out-Null; if($LASTEXITCODE -eq 0){$ready=$true;break}; Start-Sleep -Milliseconds 500 }
 $ErrorActionPreference if ($WindowsCustomerIis) {
  if ($env:ESC_PANEL_TEST_WINDOWS_IIS -ne 'DISPOSABLE_VM_ONLY') { throw 'IIS test requires a disposable Windows runner.' }
  & dotnet build src/Api/Api.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }
  & dotnet build src/Agent/Agent.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Agent build failed.' }
  & dotnet run --project tests/Fleet.HttpIntegration --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Windows browser and IIS acceptance failed.' }
  return
 }
 $env:ESC_PANEL_TEST_MARIADB_EXE=$client 'Stop'
 if(-not $ready){throw 'Test database did not become ready.'}
 & $client --no-defaults --protocol=tcp --skip-ssl -h 127.0.0.1 -P 23316 -u root -e 'CREATE DATABASE esc_panel_test CHARACTER SET utf8mb4 COLLATE utf8mb4_bin'
 if($LASTEXITCODE -ne 0){throw 'Test database creation failed.'}
 if (Test-Path -LiteralPath (Join-Path $root '.tools\dotnet\dotnet.exe')) { $env:PATH="$root\.tools\dotnet;$env:PATH" }
 & dotnet build tests\Data.Integration\Data.Integration.csproj
 if($LASTEXITCODE -ne 0){throw 'Integration build failed.'}
 & dotnet build src\Api\Api.csproj
 if($LASTEXITCODE -ne 0){throw 'API build failed.'}
 $env:ESC_PANEL_TEST_DATABASE="Server=127.0.0.1;Port=23316;Database=esc_panel_test;User ID=root;Password=$password;SslMode=None"
 $env:ESC_PANEL_DISPOSABLE_DB='1'
 $env:ESC_PANEL_TEST_AUTH_FIXTURE='1'
 & dotnet run --project tests\Data.Integration --no-build
 if($LASTEXITCODE -ne 0){throw 'MariaDB integration test failed.'}
 $env:ESC_PANEL_TEST_MARIADB_EXE=$client
 & powershell -NoProfile -ExecutionPolicy Bypass -File tests\Auth-Smoke.ps1
 if($LASTEXITCODE -ne 0){throw 'Auth HTTP test failed.'}
 $env:ESC_PANEL_TEST_DOTNET=(Get-Command dotnet).Source
 & dotnet build tests\Mtls.Integration --disable-build-servers -p:UseAppHost=false
 if($LASTEXITCODE -ne 0){throw 'mTLS integration build failed.'}
 & dotnet tests\Mtls.Integration\bin\Debug\net10.0-windows\Mtls.Integration.dll
 if($LASTEXITCODE -ne 0){throw 'mTLS integration test failed.'}
 $counts if ($WindowsCustomerIis) {
  if ($env:ESC_PANEL_TEST_WINDOWS_IIS -ne 'DISPOSABLE_VM_ONLY') { throw 'IIS test requires a disposable Windows runner.' }
  & dotnet build src/Api/Api.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }
  & dotnet build src/Agent/Agent.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Agent build failed.' }
  & dotnet run --project tests/Fleet.HttpIntegration --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Windows browser and IIS acceptance failed.' }
  return
 }
 $env:ESC_PANEL_TEST_MARIADB_EXE=$client & $client --no-defaults --protocol=tcp --skip-ssl -h 127.0.0.1 -P 23316 -u root esc_panel_test --batch --skip-column-names -e "SELECT SUM(action_name='auth.login' AND outcome='success'), SUM(action_name='auth.login' AND outcome='denied'), SUM(action_name='site.create.requested' AND outcome='success'), SUM(action_name='jobs.read' AND outcome='success'), SUM(action_name='jobs.read' AND outcome='denied') FROM audit_events"
 if($LASTEXITCODE -ne 0){throw 'Audit verification failed.'}
 $values if ($WindowsCustomerIis) {
  if ($env:ESC_PANEL_TEST_WINDOWS_IIS -ne 'DISPOSABLE_VM_ONLY') { throw 'IIS test requires a disposable Windows runner.' }
  & dotnet build src/Api/Api.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'API build failed.' }
  & dotnet build src/Agent/Agent.csproj --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Agent build failed.' }
  & dotnet run --project tests/Fleet.HttpIntegration --configuration Release
  if ($LASTEXITCODE -ne 0) { throw 'Windows browser and IIS acceptance failed.' }
  return
 }
 $env:ESC_PANEL_TEST_MARIADB_EXE=$client $counts -split "\s+"
 if($values.Count -ne 5 -or @($values | Where-Object { [int]$_ -lt 1 }).Count -ne 0){throw 'Missing expected audit outcomes.'}
 Write-Host 'PASS audit outcomes recorded'
} finally {
 $env:DOTNET_GENERATE_ASPNET_CERTIFICATE=$oldDevCert
 Remove-Item Env:MYSQL_PWD -ErrorAction SilentlyContinue
 Remove-Item Env:ESC_PANEL_TEST_DATABASE,Env:ESC_PANEL_DISPOSABLE_DB,Env:ESC_PANEL_TEST_AUTH_FIXTURE,Env:ESC_PANEL_TEST_MARIADB_EXE -ErrorAction SilentlyContinue
 if($p -and -not $p.HasExited){ Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; $null=$p.WaitForExit(5000) }
 if ($p -and $p.HasExited -and (Test-Path -LiteralPath $data)) {
  $resolved=(Resolve-Path -LiteralPath $data).Path
  $toolsRoot=(Resolve-Path -LiteralPath (Join-Path $root '.tools')).Path
  $item=Get-Item -LiteralPath $resolved -Force
  if ([IO.Path]::GetDirectoryName($resolved) -eq $toolsRoot -and $item.Name -match '^mariadb-test-[0-9a-f]{32}$' -and -not ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
   Remove-Item -LiteralPath $resolved -Recurse -Force
  } else { Write-Warning 'Test data path did not pass cleanup checks and was retained.' }
 }
}
