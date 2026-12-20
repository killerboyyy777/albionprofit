<#
.One-line purpose: offer the official Npcap installer once; AlbionProfit never bundles it.
Npcap free edition may not be redistributed, and its default install allows non-admin capture.
#>
param(
    [switch] $NonInteractive,
    [switch] $OpenPageOnly
)

$ErrorActionPreference = 'Stop'
$officialPage = 'https://npcap.com/#download'
$keys = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Npcap',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Npcap'
)

function Test-NpcapInstalled {
    foreach ($key in $keys) {
        $item = Get-ItemProperty -Path $key -ErrorAction SilentlyContinue
        if ($item -and $item.DisplayName -like 'Npcap*') { return $true }
    }
    return $false
}

if (Test-NpcapInstalled) {
    Write-Host 'Npcap is already installed; no further step is needed.'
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

    $signature = Get-AuthenticodeSignature -FilePath $target
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Nmap|Insecure') {
        throw "Signature verification failed for $target; the installer was not launched."
    }

    Write-Host 'Launching the signed Npcap installer (admin prompt is from Npcap itself).'
    Start-Process -FilePath $target -Verb RunAs -Wait
    if (Test-NpcapInstalled) { Write-Host 'Npcap installed; capture works without admin.' }
    else { Write-Host "Npcap install did not complete; retry from $officialPage" }
}
catch {
    Write-Warning "Npcap setup was skipped: $($_.Exception.Message). Open $officialPage to install it later."
    exit 0
}
