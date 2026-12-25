#requires -Version 5.1
#requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$AdministratorConnectionFile,
    [Parameter(Mandatory)][string]$SecretsDirectory
)

$ErrorActionPreference = 'Stop'
if (![IO.Path]::IsPathRooted($SecretsDirectory) -or [IO.Path]::GetFullPath($SecretsDirectory) -ne $SecretsDirectory) {
    throw 'Supply a canonical absolute credentials directory.'
}
$administratorFile = Get-Item -LiteralPath $AdministratorConnectionFile -Force
if ($administratorFile.PSIsContainer -or ($administratorFile.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'Supply a regular, locally protected administrator connection file.'
}
$parent = Get-Item -LiteralPath (Split-Path -Parent $SecretsDirectory)
for ($item = $parent; $item; $item = $item.Parent) {
    if ($item -isnot [IO.DirectoryInfo] -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The secrets directory must use a regular local parent path.'
    }
}
if (Test-Path -LiteralPath $SecretsDirectory) { throw 'A previous credentials directory already exists.' }

$admins = New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'
$system = New-Object Security.Principal.SecurityIdentifier 'S-1-5-18'
$acl = New-Object Security.AccessControl.DirectorySecurity
$acl.SetAccessRuleProtection($true, $false)
$acl.SetOwner($admins)
foreach ($identity in $admins, $system) {
    $rule = New-Object Security.AccessControl.FileSystemAccessRule(
        $identity, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'
    )
    $acl.AddAccessRule($rule)
}
(New-Object IO.DirectoryInfo $SecretsDirectory).Create($acl)

$project = Join-Path $PSScriptRoot 'Panel.DatabaseBootstrap\Panel.DatabaseBootstrap.csproj'
$migrations = Join-Path (Split-Path -Parent $PSScriptRoot) 'db\migrations'
& dotnet run --project $project --configuration Release -- $administratorFile.FullName $SecretsDirectory $migrations
if ($LASTEXITCODE -ne 0) { throw 'Panel database bootstrap did not complete.' }
