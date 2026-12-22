<#
Builds the per-user MSI installer and the portable ZIP from the existing single-file publish.
Requires only the .NET SDK; WiX is restored from NuGet by the wixproj.
The MSI installs Npcap on demand from the official version-pinned URL (never bundled),
and the publish is self-contained, so there is no .NET runtime prerequisite.
#>
param(
    [string] $Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root 'publish'
$appProject = Join-Path $root 'src/AlbionProfit.App/AlbionProfit.App.csproj'
$wixProject = Join-Path $PSScriptRoot 'AlbionProfit.Installer.wixproj'

if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish $appProject -c $Configuration -p:PublishProfile=win-x64 -o $publish
if ($LASTEXITCODE -ne 0) { throw 'App publish failed.' }

dotnet build $wixProject -c $Configuration -p:PublishDir="$publish\"
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }

$msi = Get-ChildItem (Join-Path $PSScriptRoot 'bin') -Filter '*.msi' -Recurse | Select-Object -First 1
if (-not $msi) { throw 'MSI was not produced.' }
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
Copy-Item $msi.FullName (Join-Path $artifacts 'AlbionProfitSetup.msi') -Force
Copy-Item (Join-Path $PSScriptRoot 'Install-AlbionProfit.ps1') $artifacts -Force
Copy-Item (Join-Path $PSScriptRoot 'Install-Npcap.ps1') $artifacts -Force

$zip = Join-Path $artifacts 'AlbionProfit-win-x64.zip'
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $zip
Write-Host "Installer: $artifacts\AlbionProfitSetup.msi"
Write-Host "Portable:  $zip"
