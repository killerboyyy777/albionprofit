<#
Installs AlbionProfit per user, with no admin rights. Optional choices are prompted
here and passed to the MSI as public properties. Npcap is never bundled: the MSI
custom action and this helper install the official signed Npcap on demand, and
Npcap's own UI/UAC is the only admin step.
#>
param(
    [string] $Msi = (Join-Path $PSScriptRoot 'AlbionProfitSetup.msi'),
    [switch] $Silent
)

$ErrorActionPreference = 'Stop'
if (-not (Test-Path $Msi)) { throw "MSI not found: $Msi. Run build-installer.ps1 first." }

$desktop = '0'
$login = '0'
if (-not $Silent) {
    if ((Read-Host 'Create a desktop shortcut? [y/N]') -match '^(y|yes)$') { $desktop = '1' }
    if ((Read-Host 'Start AlbionProfit at Windows login (minimized)? [y/N]') -match '^(y|yes)$') { $login = '1' }
}

$arguments = @('/i', "`"$Msi`"", '/qn', "INSTALLDESKTOP_SHORTCUT=$desktop", "RUNATLOGIN=$login")
$process = Start-Process -FilePath 'msiexec.exe' -ArgumentList $arguments -Wait -PassThru
if ($process.ExitCode -ne 0) { throw "MSI install failed with exit code $($process.ExitCode)." }

Write-Host 'AlbionProfit installed under %LOCALAPPDATA%\Programs\AlbionProfit.'
# Idempotent: the MSI custom action already did this, so a second -Auto call is a no-op.
& (Join-Path $PSScriptRoot 'Install-Npcap.ps1') -Auto -NonInteractive:$Silent
