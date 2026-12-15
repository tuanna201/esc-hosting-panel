#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param([ValidateRange(49152, 65535)][int]$TestPort = 49187)

$ErrorActionPreference = 'Stop'
$os = Get-CimInstance Win32_OperatingSystem
if ($os.BuildNumber -ne '14393' -or $os.ProductType -eq 1 -or
    $env:ESC_PANEL_TEST_IIS_EDGE -ne 'DISPOSABLE_VM_ONLY') {
    throw 'Run only on the configured Windows Server 2016 QA VM.'
}

$service = Get-CimInstance Win32_Service -Filter "Name='ESCPanelApiLab'"
if (!$service -or $service.State -ne 'Running' -or !$service.ProcessId) {
    throw 'The QA API service must be running.'
}
$listeners = @(Get-NetTCPConnection -State Listen -OwningProcess $service.ProcessId)
if (!($listeners | Where-Object { $_.LocalAddress -eq '127.0.0.1' -and $_.LocalPort -eq 5000 }) -or
    ($listeners | Where-Object { $_.LocalAddress -notin @('127.0.0.1','::1') })) {
    throw 'Expected the QA API to listen on loopback only, including port 5000.'
}
Import-Module WebAdministration
$enabled=Get-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Filter 'system.webServer/proxy' -Name enabled
if (!$enabled.Value) { throw 'ARR is not enabled.' }
$port=$TestPort
if (Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction SilentlyContinue) { throw 'The QA port is already in use.' }
$id='ESC-ARR-QA-'+[Guid]::NewGuid().ToString('N')
$hostName=$id.ToLowerInvariant()+'.invalid'
$folder=Join-Path $env:ProgramData $id
$site=$false
$pool=$false
function Probe($method,$path,$direct){
 $address=if($direct){'http://127.0.0.1:5000'}else{"http://127.0.0.1:$port"}
 $request=[Net.HttpWebRequest]::Create("$address$path")
 if (!$direct) { $request.Host=$hostName }
 $request.Method=$method; $request.Proxy=$null; $request.AllowAutoRedirect=$false; $request.Timeout=3500
 if($method -eq 'POST'){$request.ContentLength=0}
 try { $response=$request.GetResponse() } catch [Net.WebException] { $response=$_.Exception.Response }
 if(!$response){ return [pscustomobject]@{Status=0;Edge='';Reason='no response';Body=''} }
 try {
  $reader=[IO.StreamReader]::new($response.GetResponseStream())
  try { [pscustomobject]@{Status=[int]$response.StatusCode;Edge=$response.Headers['X-ESC-QA-Edge'];Reason=$response.StatusDescription;Body=$reader.ReadToEnd()} }
  finally { $reader.Dispose() }
 } finally { $response.Dispose() }
}
try {
 if((Probe 'GET' '/api/v1/health' $true).Status -ne 200) { throw 'QA Kestrel is not healthy.' }
 New-Item -ItemType Directory -Path $folder | Out-Null
 & icacls.exe $folder /grant '*S-1-5-17:(OI)(CI)(RX)' '*S-1-5-32-568:(OI)(CI)(RX)' /Q | Out-Null
 if($LASTEXITCODE -ne 0){ throw 'Cannot grant IIS read access to the QA folder.' }
 $config=@'
<configuration>
 <system.webServer>
  <httpProtocol><customHeaders><add name="X-ESC-QA-Edge" value="isolated" /></customHeaders></httpProtocol>
  <rewrite>
   <rules>
    <rule name="QA marker" stopProcessing="true">
     <match url="^qa-marker$" />
     <action type="CustomResponse" statusCode="200" statusReason="QA Marker" statusDescription="QA Marker" />
    </rule>
    <rule name="QA health check" stopProcessing="true">
     <match url="^api/v1/health$" ignoreCase="false" />
     <conditions><add input="{REQUEST_METHOD}" pattern="^GET$" /></conditions>
     <action type="Rewrite" url="http://127.0.0.1:5000/api/v1/health" appendQueryString="false" />
    </rule>
    <rule name="Block any other QA route" stopProcessing="true">
     <match url=".*" />
     <action type="CustomResponse" statusCode="404" statusReason="QA Route Rejected" statusDescription="QA Route Rejected" />
    </rule>
   </rules>
  </rewrite>
 </system.webServer>
</configuration>
'@
 [IO.File]::WriteAllText((Join-Path $folder 'web.config'),$config)
 New-WebAppPool -Name $id | Out-Null; $pool=$true
 New-Website -Name $id -IPAddress '127.0.0.1' -Port $port -HostHeader $hostName -PhysicalPath $folder -ApplicationPool $id | Out-Null; $site=$true
 for($i=0;$i -lt 12;$i++){
  $marker=Probe 'GET' '/qa-marker' $false
  if($marker.Status -eq 200 -and $marker.Edge -eq 'isolated'){break}
  Start-Sleep -Milliseconds 500
 }
 "Marker status=$($marker.Status) edge=$($marker.Edge) reason=$($marker.Reason)"
 $health=Probe 'GET' '/api/v1/health' $false
 "Health status=$($health.Status) edge=$($health.Edge) reason=$($health.Reason)"
 if($marker.Status -ne 200 -or $marker.Edge -ne 'isolated'){ throw 'IIS did not apply the disposable website configuration.' }
 if($health.Status -ne 200 -or ($health.Body | ConvertFrom-Json).status -ne 'ok'){ throw 'IIS did not return healthy backend JSON.' }
 foreach($path in '/agent/v1/telemetry','/api/v1/validate/site','/api/v1/admin/servers','/api/v1/healthx'){
  $result=Probe 'GET' $path $false
  if($result.Status -ne 404 -or $result.Reason -ne 'QA Route Rejected'){throw "QA rule did not reject $path"}
 }
 if((Probe 'POST' '/api/v1/health' $false).Status -ne 404){throw 'Unexpected non-GET health access.'}
 'PASS local ARR health and rejection of every non-health route.'
} finally {
 if($site){ Remove-Website -Name $id }
 if($pool){ Remove-WebAppPool -Name $id }
 if(Test-Path -LiteralPath $folder){ Remove-Item -LiteralPath $folder -Recurse -Force }
 if ((Test-Path "IIS:\Sites\$id") -or (Test-Path "IIS:\AppPools\$id") -or (Test-Path -LiteralPath $folder)) {
  throw 'QA fixtures remain.'
 }
 'PASS disposable IIS resources removed.'
}
