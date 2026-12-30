param(
    [string]$SteamUser = $env:STEAM_USERNAME,
    [string]$SteamPass = $env:STEAM_PASSWORD,
    [string]$SteamRefreshToken = $env:STEAM_REFRESH_TOKEN,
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

function Find-AssemFilesDir {
    $rootDir = Join-Path $env:LOCALAPPDATA 'IsolatedStorage'
    if (-not (Test-Path $rootDir)) { return '' }
    $hit = Get-ChildItem -Path $rootDir -Recurse -Directory -Filter 'AssemFiles' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($hit) { return $hit.FullName }
    return ''
}

function Write-ProtoBytes {
    param([byte]$Tag, [byte[]]$Data)
    $ms = New-Object System.IO.MemoryStream
    $ms.WriteByte($Tag)
    [long]$n = $Data.Length
    while ($n -ge 0x80) { $ms.WriteByte([byte](($n -band 0x7f) -bor 0x80)); $n = $n -shr 7 }
    $ms.WriteByte([byte]$n)
    $ms.Write($Data, 0, $Data.Length)
    return $ms.ToArray()
}

$dd = Resolve-Downloader
Write-Host ("DepotDownloader: " + $dd)

if (-not $Qr -and [string]::IsNullOrEmpty($SteamUser)) {
    Write-Host "Usage:"
    Write-Host "  `$env:STEAM_USERNAME='account'; `$env:STEAM_PASSWORD='password'; .\tools\fetch-libs.ps1"
    Write-Host "  `$env:STEAM_USERNAME='account'; `$env:STEAM_REFRESH_TOKEN='token'; .\tools\fetch-libs.ps1   (no password needed)"
    Write-Host "  or: .\tools\fetch-libs.ps1 -Qr        (scan QR with Steam mobile app)"
    Write-Host "Optional: -DepotDownloader <path> -KeepDownload -Manifest <id>"
    exit 2
}

$work = Join-Path ([IO.Path]::GetTempPath()) ("peak-libs-" + [Guid]::NewGuid().ToString('N').Substring(0, 8))
$out = Join-Path $work 'download'
New-Item -ItemType Directory -Force $out | Out-Null
$filelist = Join-Path $work 'files.txt'
Set-Content -Path $filelist -Value $files -Encoding ASCII

$useToken = (-not $Qr) -and (-not [string]::IsNullOrEmpty($SteamRefreshToken))
if ($useToken) {
    $iso = Find-AssemFilesDir
    if (-not $iso) {
        & $dd -V *> $null
        $iso = Find-AssemFilesDir
    }
    if (-not $iso) { throw "Cannot locate DepotDownloader IsolatedStorage AssemFiles directory" }
    $acctBytes = [Text.Encoding]::UTF8.GetBytes($SteamUser)
    $tokBytes = [Text.Encoding]::UTF8.GetBytes($SteamRefreshToken)
    $entry = (Write-ProtoBytes 0x0a $acctBytes) + (Write-ProtoBytes 0x12 $tokBytes)
    $msg = Write-ProtoBytes 0x22 ([byte[]]$entry)
    $cfg = Join-Path $iso 'account.config'
    $fs = [IO.File]::Create($cfg)
    try {
        $ds = New-Object IO.Compression.DeflateStream($fs, [IO.Compression.CompressionLevel]::Optimal)
        try { $ds.Write($msg, 0, $msg.Length) } finally { $ds.Dispose() }
    } finally { $fs.Dispose() }
    Write-Host "Seeded DepotDownloader token for $SteamUser"
}

$ddArgs = @('-app', $AppId, '-depot', $DepotId, '-os', 'windows', '-osarch', '64', '-filelist', $filelist, '-dir', $out)
if ($Manifest) { $ddArgs += @('-manifest', $Manifest) }
if ($Qr) {
    $ddArgs += '-qr'
} elseif ($useToken) {
    $ddArgs += @('-username', $SteamUser, '-remember-password')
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
