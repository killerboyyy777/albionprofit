<#
Installs AlbionProfit per user, with no admin rights. Optional choices are prompted
here and passed to the MSI as public properties. Npcap is never bundled: this script
only offers the official signed installer, which is the one admin step.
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
& (Join-Path $PSScriptRoot 'Install-Npcap.ps1') -NonInteractive:$Silent
