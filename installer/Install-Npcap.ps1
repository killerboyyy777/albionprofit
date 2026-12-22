<#
.One-line purpose: install the official Npcap installer on demand; AlbionProfit never bundles it.
Npcap free edition may not be redistributed, and its default install allows non-admin capture.
The pinned URL is downloaded only when setup needs Npcap; Authenticode is verified before launch.
AlbionProfit itself never requests elevation - the UAC prompt comes from Npcap's own installer.
#>
param(
    [switch] $Auto,
    [switch] $SelfTest,
    [switch] $NonInteractive,
    [switch] $OpenPageOnly
)

$ErrorActionPreference = 'Stop'
$officialPage = 'https://npcap.com/#download'
$pinnedInstallerUrl = 'https://npcap.com/dist/npcap-1.90.exe'

# Pure helpers: no network, no elevation, no registry writes.
function Get-NpcapUninstallKeys {
    @(
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Npcap',
        'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\NpcapInst',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Npcap',
        'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\NpcapInst'
    )
}

function Get-NpcapInstallerUrl {
    $pinnedInstallerUrl
}

# Npcap free edition has no OEM silent switch, so there are no silent/UI arguments
# to pass: the official installer's own UI and UAC prompt are used.
function Get-NpcapInstallArguments {
    @()
}

function Test-NpcapInstalled {
    param(
        [scriptblock] $Probe = { param([string] $Key) Get-ItemProperty -Path $Key -ErrorAction SilentlyContinue }
    )
    foreach ($key in Get-NpcapUninstallKeys) {
        $item = & $Probe $key
        if ($item -and $item.DisplayName -like 'Npcap*') { return $true }
    }
    return $false
}

function Get-NpcapInstalledVersion {
    param(
        [scriptblock] $Probe = { param([string] $Key) Get-ItemProperty -Path $Key -ErrorAction SilentlyContinue }
    )
    foreach ($key in Get-NpcapUninstallKeys) {
        $item = & $Probe $key
        if ($item -and $item.DisplayName -like 'Npcap*' -and $item.DisplayVersion) {
            return [string] $item.DisplayVersion
        }
    }
    return ''
}

function Test-NpcapSignature([string] $Path) {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { return $false }
    $signature = Get-AuthenticodeSignature -FilePath $Path -ErrorAction SilentlyContinue
    if (-not $signature -or $signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Nmap|Insecure') {
        return $false
    }
    return $true
}

function Invoke-NpcapInstallerDownload {
    param([string] $Url, [string] $Target)
    Invoke-WebRequest -Uri $Url -OutFile $Target -UseBasicParsing
    if (-not (Test-NpcapSignature -Path $Target)) {
        throw "Signature verification failed for $Target; the installer was not launched."
    }
    $installArgs = @(Get-NpcapInstallArguments)
    if ($installArgs.Count -gt 0) {
        Start-Process -FilePath $Target -ArgumentList $installArgs -Verb RunAs -Wait
    }
    else {
        Start-Process -FilePath $Target -Verb RunAs -Wait
    }
}

if ($SelfTest) {
    $fakeProbe = {
        param([string] $Key)
        if ($Key -like '*\NpcapInst') {
            [pscustomobject]@{ DisplayName = 'Npcap'; DisplayVersion = '1.90' }
        }
        else {
            $null
        }
    }
    $fakeFile = [System.IO.Path]::GetTempFileName()
    $missingFile = Join-Path ([System.IO.Path]::GetTempPath()) ('albionprofit-npcap-selftest-missing-' + [guid]::NewGuid().ToString('N') + '.exe')
    try {
        [System.IO.File]::WriteAllBytes($fakeFile, [byte[]] @(0x4D, 0x5A, 0x90, 0x00))
        [ordered]@{
            url = Get-NpcapInstallerUrl
            keys = @(Get-NpcapUninstallKeys)
            silentArgs = @(Get-NpcapInstallArguments)
            signatureRejectsUnsigned = (-not (Test-NpcapSignature -Path $fakeFile))
            signatureRejectsMissing = (-not (Test-NpcapSignature -Path $missingFile))
            versionFromProbe = Get-NpcapInstalledVersion -Probe $fakeProbe
        } | ConvertTo-Json -Compress -Depth 5 | Write-Output
    }
    finally {
        Remove-Item -LiteralPath $fakeFile -Force -ErrorAction SilentlyContinue
    }
    exit 0
}

if (Test-NpcapInstalled) {
    $version = Get-NpcapInstalledVersion
    if ($version) { Write-Host "Npcap $version is already installed; no further step is needed." }
    else { Write-Host 'Npcap is already installed; no further step is needed.' }
    exit 0
}

# Automatic setup path used by the MSI custom action and Install-AlbionProfit.ps1.
# Never request elevation from our own process: only the signed Npcap installer
# is launched with -Verb RunAs, so UAC belongs to Npcap. Any failure (download,
# signature mismatch, declined UAC) is a warning and never fails the MSI.
if ($Auto) {
    try {
        $url = Get-NpcapInstallerUrl
        $target = Join-Path ([System.IO.Path]::GetTempPath()) ([System.IO.Path]::GetFileName(([uri] $url).AbsolutePath))
        Write-Host "Downloading the official Npcap installer from $url"
        try {
            Invoke-NpcapInstallerDownload -Url $url -Target $target
        }
        finally {
            Remove-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
        }
        if (Test-NpcapInstalled) { Write-Host 'Npcap installed; capture works without admin.' }
        else { Write-Warning "Npcap install did not complete; open $officialPage to install it later." }
    }
    catch {
        Write-Warning "Automatic Npcap setup was skipped: $($_.Exception.Message). Open $officialPage to install it later."
    }
    exit 0
}

if ($NonInteractive -or $OpenPageOnly) {
    Write-Host "Npcap is not installed. Open $officialPage to install it (admin once)."
    if ($OpenPageOnly) { Start-Process $officialPage }
    exit 0
}

$answer = Read-Host 'Npcap is not installed. Download and launch the official signed installer now? [y/N]'
if ($answer -notmatch '^(y|yes)$') {
    Write-Host "Declined. AlbionProfit is installed and works from REST data; capture needs Npcap from $officialPage"
    exit 0
}

try {
    $page = (Invoke-WebRequest -Uri 'https://npcap.com/' -UseBasicParsing).Content
    $match = [regex]::Match($page, 'href="(dist/npcap-[^"]+\.exe)"')
    if (-not $match.Success) { throw 'Could not find the official Npcap installer link.' }
    $url = 'https://npcap.com/' + $match.Groups[1].Value
    $target = Join-Path ([System.IO.Path]::GetTempPath()) $match.Groups[1].Value.Split('/')[-1]
    Invoke-WebRequest -Uri $url -OutFile $target -UseBasicParsing

    if (-not (Test-NpcapSignature -Path $target)) {
        throw "Signature verification failed for $target; the installer was not launched."
    }

    Write-Host 'Launching the signed Npcap installer (admin prompt is from Npcap itself).'
    $installArgs = @(Get-NpcapInstallArguments)
    if ($installArgs.Count -gt 0) {
        Start-Process -FilePath $target -ArgumentList $installArgs -Verb RunAs -Wait
    }
    else {
        Start-Process -FilePath $target -Verb RunAs -Wait
    }
    if (Test-NpcapInstalled) { Write-Host 'Npcap installed; capture works without admin.' }
    else { Write-Host "Npcap install did not complete; retry from $officialPage" }
}
catch {
    Write-Warning "Npcap setup was skipped: $($_.Exception.Message). Open $officialPage to install it later."
    exit 0
}
