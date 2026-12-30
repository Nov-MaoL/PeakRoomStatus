param(
    [string]$SteamUser = $env:STEAM_USERNAME,
    [string]$SteamPass = $env:STEAM_PASSWORD,
    [switch]$Qr,
    [string]$DepotDownloader = $env:DEPOTDOWNLOADER,
    [string]$DownloaderVersion = '3.4.0',
    [string]$AppId = '3527290',
    [string]$DepotId = '3527291',
    [string]$Manifest = '',
    [switch]$KeepDownload
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$libs = Join-Path $root 'libs'
$files = @(
    'PEAK_Data/Managed/UnityEngine.dll',
    'PEAK_Data/Managed/UnityEngine.CoreModule.dll',
    'PEAK_Data/Managed/PhotonRealtime.dll',
    'PEAK_Data/Managed/Photon3Unity3D.dll'
)
$leafNames = @('UnityEngine.dll', 'UnityEngine.CoreModule.dll', 'PhotonRealtime.dll', 'Photon3Unity3D.dll')

function Resolve-Downloader {
    if ($DepotDownloader -and (Test-Path $DepotDownloader)) { return (Resolve-Path $DepotDownloader).Path }
    $cmd = Get-Command 'DepotDownloader.exe', 'DepotDownloader' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }

    $cache = Join-Path $env:LOCALAPPDATA ("DepotDownloader-" + $DownloaderVersion)
    $exe = Join-Path $cache 'DepotDownloader.exe'
    if (Test-Path $exe) { return $exe }
    New-Item -ItemType Directory -Force $cache | Out-Null
    $zip = Join-Path $cache 'DepotDownloader-windows-x64.zip'
    $url = "https://github.com/SteamRE/DepotDownloader/releases/download/DepotDownloader_${DownloaderVersion}/DepotDownloader-windows-x64.zip"
    Write-Host ("Downloading DepotDownloader " + $DownloaderVersion + " ...")
    & curl.exe -fL --retry 3 -o $zip $url
    if ($LASTEXITCODE -ne 0) { throw "Download DepotDownloader failed" }
    Expand-Archive -Path $zip -DestinationPath $cache -Force
    Remove-Item $zip -Force -ErrorAction SilentlyContinue
    if (-not (Test-Path $exe)) { throw "DepotDownloader.exe not found after extract" }
    return $exe
}

$dd = Resolve-Downloader
Write-Host ("DepotDownloader: " + $dd)

if (-not $Qr -and [string]::IsNullOrEmpty($SteamUser)) {
    Write-Host "Usage:"
    Write-Host "  `$env:STEAM_USERNAME='account'; `$env:STEAM_PASSWORD='password'; .\tools\fetch-libs.ps1"
    Write-Host "  or: .\tools\fetch-libs.ps1 -Qr        (scan QR with Steam mobile app)"
    Write-Host "Optional: -DepotDownloader <path> -KeepDownload -Manifest <id>"
    exit 2
}

$work = Join-Path ([IO.Path]::GetTempPath()) ("peak-libs-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$out = Join-Path $work 'download'
New-Item -ItemType Directory -Force $out | Out-Null
$filelist = Join-Path $work 'files.txt'
Set-Content -Path $filelist -Value $files -Encoding ASCII

$ddArgs = @('-app', $AppId, '-depot', $DepotId, '-os', 'windows', '-osarch', '64', '-filelist', $filelist, '-dir', $out)
if ($Manifest) { $ddArgs += @('-manifest', $Manifest) }
if ($Qr) {
    $ddArgs += '-qr'
} else {
    $ddArgs += @('-username', $SteamUser)
    if (-not [string]::IsNullOrEmpty($SteamPass)) { $ddArgs += @('-password', $SteamPass) }
    else { $ddArgs += '-no-mobile' }
}

Write-Host ("Downloading official PEAK DLLs (app " + $AppId + ", depot " + $DepotId + ") ...")
& $dd @ddArgs
if ($LASTEXITCODE -ne 0) { throw ("DepotDownloader failed (exit " + $LASTEXITCODE + ")") }

New-Item -ItemType Directory -Force $libs | Out-Null
for ($i = 0; $i -lt $files.Count; $i++) {
    $src = Join-Path $out ($files[$i] -replace '/', '\')
    if (-not (Test-Path $src)) { throw ("File not found in download: " + $files[$i]) }
    $dst = Join-Path $libs $leafNames[$i]
    Copy-Item $src $dst -Force
    Write-Host ("Copied " + $dst + " (" + (Get-Item $dst).Length + " bytes)")
}
Write-Host ("Done: " + $files.Count + " files updated in " + $libs)
if (-not $KeepDownload) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
