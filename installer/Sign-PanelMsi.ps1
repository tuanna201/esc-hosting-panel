#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSha256,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{40}$')][string]$Thumbprint,
    [Parameter(Mandatory)][uri]$TimestampUrl,
    [Parameter(Mandatory)][string]$SignToolPath
)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $Path).Path
$tool = (Resolve-Path -LiteralPath $SignToolPath).Path
if ([IO.Path]::GetExtension($source) -ne '.msi' -or !$TimestampUrl.IsAbsoluteUri -or
    $TimestampUrl.Scheme -ne 'https' -or $TimestampUrl.UserInfo) { throw 'Expected an MSI and HTTPS timestamp endpoint.' }
$cert = Get-Item -LiteralPath "Cert:\LocalMachine\My\$Thumbprint"
$now = Get-Date
if (!$cert.HasPrivateKey -or $cert.NotBefore -gt $now -or $cert.NotAfter -le $now -or
    $cert.EnhancedKeyUsageList.ObjectId -notcontains '1.3.6.1.5.5.7.3.3') {
    throw 'A current machine code signing certificate with private key is required.'
}
$destination = [IO.Path]::ChangeExtension($source, 'signed.msi')
$stage = Join-Path (Split-Path -Parent $source) ([guid]::NewGuid().ToString('N') + '.msi')
[IO.File]::Copy($source, $stage, $false)
try {
    if ((Get-FileHash -LiteralPath $stage -Algorithm SHA256).Hash -ne $ExpectedSha256) {
        throw 'Input MSI differs from the approved build.'
    }
    & $tool sign /sm /s My /sha1 $Thumbprint /fd SHA256 /tr $TimestampUrl.AbsoluteUri /td SHA256 $stage
    if ($LASTEXITCODE -ne 0) { throw 'Signing or timestamping failed.' }
    & $tool verify /pa /all /tw $stage
    if ($LASTEXITCODE -ne 0) { throw 'SignTool verification failed.' }
    $signature = Get-AuthenticodeSignature -LiteralPath $stage
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $Thumbprint -or
        !$signature.TimeStamperCertificate) { throw 'Unexpected signer or missing timestamp.' }
    [IO.File]::Move($stage, $destination)
    Get-FileHash -LiteralPath $destination -Algorithm SHA256
} finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage }
}
