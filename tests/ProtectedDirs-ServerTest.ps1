# Throwaway-site test of the ESC IIS module for password-protected directories.
# Creates ONE loopback-only IIS site/pool named ESC_PDTEST (never a customer site), installs the module in the GAC,
# runs the checks, then removes everything it created and diffs applicationHost.config against the backup it took first.
# Usage: powershell -File ProtectedDirs-ServerTest.ps1 -Dll C:\path\Esc.ProtectedDirs.dll -Work C:\ESC-Deploy\pd-test
param([Parameter(Mandatory)][string]$Dll, [Parameter(Mandatory)][string]$Work, [int]$Port = 18081)
$ErrorActionPreference = 'Stop'
Import-Module WebAdministration
$name = 'ESC_PDTEST'
$token = '930d0d4fcb8b1510'
$type = "Esc.ProtectedDirs.AuthModule, Esc.ProtectedDirs, Version=1.0.0.0, Culture=neutral, PublicKeyToken=$token"
$apphost = "$env:windir\System32\inetsrv\config\applicationHost.config"
$stateDir = "$env:ProgramData\ESC\ProtectedDirs"
$state = Join-Path $stateDir "$name.json"
$results = New-Object System.Collections.ArrayList
function Report($ok, $label) { [void]$results.Add(("{0} {1}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $label)) }

function Hash([string]$password) {
    $salt = New-Object byte[] 16; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($salt)
    $kdf = New-Object Security.Cryptography.Rfc2898DeriveBytes($password, $salt, 210000, [Security.Cryptography.HashAlgorithmName]::SHA256)
    "pbkdf2-sha256`$210000`$" + [Convert]::ToBase64String($salt) + '$' + [Convert]::ToBase64String($kdf.GetBytes(32))
}
function WriteState([bool]$insecure, [bool]$withUsers = $true) {
    $doc = [ordered]@{ version = 1; docRoot = "$Work\site\wwwroot"; allowInsecure = $insecure; dirs = @(
        [ordered]@{ path = 'private'; realm = 'Test area'; users = @([ordered]@{ name = 'Alice'; hash = (Hash 'Alice-Secret-123') }) },
        [ordered]@{ path = 'private/sub'; realm = 'Sub area'; users = @([ordered]@{ name = 'bob'; hash = (Hash 'Bobs-Secret-4567') }) }) }
    $tmp = "$state.tmp"
    [IO.File]::WriteAllText($tmp, ($doc | ConvertTo-Json -Depth 6), (New-Object Text.UTF8Encoding($false)))
    & icacls $tmp /inheritance:r /grant:r 'SYSTEM:(F)' 'BUILTIN\Administrators:(F)' "IIS APPPOOL\${name}:(R)" | Out-Null
    Move-Item $tmp $state -Force
}
function Req([string]$path, [string]$user, [string]$pass, [string]$proto = 'http') {
    $r = [Net.HttpWebRequest]::Create("http://127.0.0.1:$Port$path"); $r.AllowAutoRedirect = $false; $r.Host = 'pdtest.invalid'; $r.Timeout = 30000
    if ($user) { $r.Headers.Add('Authorization', 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("${user}:$pass"))) }
    try { $resp = $r.GetResponse() } catch [Net.WebException] { $resp = $_.Exception.Response; if (-not $resp) { return [pscustomobject]@{ Code = 0; Body = $_.Exception.Message; Auth = ''; Loc = '' } } }
    $body = (New-Object IO.StreamReader($resp.GetResponseStream())).ReadToEnd()
    [pscustomobject]@{ Code = [int]$resp.StatusCode; Body = $body; Auth = $resp.Headers['WWW-Authenticate']; Loc = $resp.Headers['Location'] }
}

New-Item -ItemType Directory -Force -Path $Work | Out-Null
Copy-Item $apphost "$Work\applicationHost.config.before" -Force
$gacFile = "$env:windir\Microsoft.NET\assembly\GAC_MSIL\Esc.ProtectedDirs\v4.0_1.0.0.0__$token\Esc.ProtectedDirs.dll"
$gacWasThere = Test-Path $gacFile
try {
    "backup: $Work\applicationHost.config.before (gac already present: $gacWasThere)"
    # content
    $root = "$Work\site\wwwroot"
    foreach ($d in 'public', 'private\sub') { New-Item -ItemType Directory -Force -Path "$root\$d" | Out-Null }
    Set-Content "$root\public\index.html" 'PUBLIC' -NoNewline
    Set-Content "$root\private\secret.txt" 'SECRET' -NoNewline
    Set-Content "$root\private\sub\x.txt" 'SUBSECRET' -NoNewline
    # pool + site (loopback only)
    New-WebAppPool $name | Out-Null
    Set-ItemProperty "IIS:\AppPools\$name" managedRuntimeVersion 'v4.0'
    Set-ItemProperty "IIS:\AppPools\$name" managedPipelineMode 'Integrated'
    New-Website -Name $name -PhysicalPath $root -ApplicationPool $name -IPAddress '127.0.0.1' -Port $Port -HostHeader 'pdtest.invalid' | Out-Null
    & icacls $Work /grant "IIS APPPOOL\${name}:(OI)(CI)(RX)" | Out-Null
    # module into the GAC (same call the Agent makes)
    if (-not $gacWasThere) {
        [void][Reflection.Assembly]::Load('System.EnterpriseServices, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a')
        (New-Object System.EnterpriseServices.Internal.Publish).GacInstall($Dll)
    }
    Report (Test-Path $gacFile) 'module is in the GAC'
    # user file first, then registration (same order as the Agent)
    New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
    WriteState $true
    Add-WebConfigurationProperty -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $name -Filter 'system.webServer/modules' -Name '.' -Value @{ name = 'EscProtectedDirs'; type = $type }
    Start-Website $name; Start-Sleep 3

    $r = Req '/public/index.html' $null $null;                         Report ($r.Code -eq 200 -and $r.Body -eq 'PUBLIC') "public file stays open ($($r.Code))"
    $r = Req '/private/secret.txt' $null $null;                        Report ($r.Code -eq 401 -and $r.Auth -like 'Basic realm="Test area"*') "no credentials -> 401 with Basic challenge ($($r.Code) $($r.Auth))"
    $r = Req '/private/secret.txt' 'Alice' 'wrong-password-1';         Report ($r.Code -eq 401) "wrong password -> 401 ($($r.Code))"
    $r = Req '/private/secret.txt' 'nobody' 'Alice-Secret-123';        Report ($r.Code -eq 401) "unknown user -> 401 ($($r.Code))"
    $r = Req '/private/secret.txt' 'alice' 'Alice-Secret-123';         Report ($r.Code -eq 200 -and $r.Body -eq 'SECRET') "correct credentials (login case-insensitive) -> 200 ($($r.Code))"
    $r = Req '/PRIVATE/SECRET.TXT' $null $null;                        Report ($r.Code -eq 401) "upper-case URL still protected ($($r.Code))"
    $r = Req '/private/' $null $null;                                  Report ($r.Code -eq 401) "directory URL protected ($($r.Code))"
    $r = Req '/private' $null $null;                                   Report ($r.Code -in 401, 301) "folder without slash not served openly ($($r.Code))"
    $r = Req '/PRIVAT~1/secret.txt' $null $null;                       Report ($r.Code -ne 200) "8.3 short name does not bypass ($($r.Code))"
    $r = Req '/private./secret.txt' $null $null;                       Report ($r.Code -ne 200) "trailing dot does not bypass ($($r.Code))"
    $r = Req '/private/secret.txt::$DATA' $null $null;                 Report ($r.Code -ne 200) "alternate data stream refused ($($r.Code))"
    $r = Req '/public/../private/secret.txt' $null $null;              Report ($r.Code -ne 200) "dot-dot path does not bypass ($($r.Code))"
    $r = Req '/private/sub/x.txt' 'alice' 'Alice-Secret-123';          Report ($r.Code -eq 401) "nested folder uses its own users: parent user refused ($($r.Code))"
    $r = Req '/private/sub/x.txt' 'bob' 'Bobs-Secret-4567';            Report ($r.Code -eq 200 -and $r.Body -eq 'SUBSECRET') "nested folder user accepted ($($r.Code))"
    $r = Req '/private/secret.txt' 'bob' 'Bobs-Secret-4567';           Report ($r.Code -eq 401) "nested user cannot read the parent folder ($($r.Code))"
    # password change takes effect without restarting anything
    WriteState $true; Start-Sleep 3
    $r = Req '/private/secret.txt' 'alice' 'Alice-Secret-123';         Report ($r.Code -eq 200) "rewritten file with new salts still verifies ($($r.Code))"
    # HTTPS only
    WriteState $false; Start-Sleep 3
    $r = Req '/private/secret.txt' 'alice' 'Alice-Secret-123';         Report ($r.Code -eq 301 -and $r.Loc -like 'https://pdtest.invalid/private/secret.txt') "plain HTTP is redirected to HTTPS ($($r.Code) $($r.Loc))"
    $r = Req '/public/index.html' $null $null;                         Report ($r.Code -eq 200) "public file unaffected by the HTTPS rule ($($r.Code))"
    # fail closed
    WriteState $true; Start-Sleep 3
    Move-Item $state "$state.hidden" -Force; Start-Sleep 3
    $r = Req '/public/index.html' $null $null;                         Report ($r.Code -eq 503) "missing user file fails closed with 503 ($($r.Code))"
    Move-Item "$state.hidden" $state -Force; Start-Sleep 3
    $r = Req '/public/index.html' $null $null;                         Report ($r.Code -eq 200) "site recovers when the file is back ($($r.Code))"
    # throttle
    1..11 | ForEach-Object { [void](Req '/private/secret.txt' 'alice' "wrong-password-$_") }
    $r = Req '/private/secret.txt' 'alice' 'Alice-Secret-123';         Report ($r.Code -eq 429) "11 failures lock the client out for a while ($($r.Code))"
    $r = Req '/public/index.html' $null $null;                         Report ($r.Code -eq 200) "public file still open while locked out ($($r.Code))"
}
catch { Report $false ("script error: " + $_.Exception.Message) }
finally {
    try {
        Stop-Website $name -ErrorAction SilentlyContinue
        Clear-WebConfiguration -PSPath 'MACHINE/WEBROOT/APPHOST' -Location $name -Filter 'system.webServer/modules' -ErrorAction SilentlyContinue
        Remove-Website $name -ErrorAction SilentlyContinue
        Remove-WebAppPool $name -ErrorAction SilentlyContinue
        Remove-Item $state, "$state.hidden", "$state.tmp" -Force -ErrorAction SilentlyContinue
        if (-not $gacWasThere) {
            [void][Reflection.Assembly]::Load('System.EnterpriseServices, Version=4.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a')
            (New-Object System.EnterpriseServices.Internal.Publish).GacRemove($Dll)
        }
        & icacls $Work /remove "IIS APPPOOL\${name}" 2>&1 | Out-Null
        Remove-Item "$Work\site" -Recurse -Force -ErrorAction SilentlyContinue
        Copy-Item $apphost "$Work\applicationHost.config.after" -Force
        $diff = Compare-Object (Get-Content "$Work\applicationHost.config.before") (Get-Content "$Work\applicationHost.config.after")
        Report (-not $diff) ("applicationHost.config identical to the backup after cleanup" + $(if ($diff) { ': ' + (($diff | ForEach-Object { $_.SideIndicator + $_.InputObject.Trim() }) -join ' | ') } else { '' }))
        Report (-not (Test-Path $gacFile) -or $gacWasThere) 'GAC entry removed'
        Report (-not (Test-Path $state)) 'user file removed'
    } catch { Report $false ("cleanup error: " + $_.Exception.Message) }
    $results | ForEach-Object { $_ }
}
