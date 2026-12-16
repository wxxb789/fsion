# Verified fsion installer for Windows (PowerShell 5.1+).
#
#   irm https://raw.githubusercontent.com/wxxb789/fsion/main/scripts/install.ps1 | iex
#
# Parameters:
#   -Version <x.y.z>    release version to install (default: latest GitHub release)
#   -InstallDir <path>  install root; the version is appended (default: %LOCALAPPDATA%\fsion)
#   -NoPathUpdate       do not add the install directory to the user PATH
#   -ReleaseBaseUrl <url>  release download root (default: https://github.com/<repo>/releases/download)
param(
    [string]$Version = "",
    [string]$InstallDir = "",
    [string]$Repository = "wxxb789/fsion",
    [string]$ReleaseBaseUrl = "",
    [switch]$NoPathUpdate
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

function Fail([string]$Message) {
    Write-Error "fsion install: $Message"
    exit 1
}

$architecture = $env:PROCESSOR_ARCHITECTURE
switch ($architecture) {
    "AMD64" { $arch = "x64" }
    "ARM64" { $arch = "arm64" }
    default { Fail "unsupported processor architecture: $architecture" }
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $latest = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/releases/latest" -UseBasicParsing
    if ($null -eq $latest -or [string]::IsNullOrWhiteSpace($latest.tag_name)) {
        Fail "could not resolve the latest release for $Repository"
    }
    $Version = $latest.tag_name
}

$Version = $Version -replace "^v", ""
$asset = "fsion-windows-$arch-net10.0.zip"
$releaseBase = if ([string]::IsNullOrWhiteSpace($ReleaseBaseUrl)) {
    if ([string]::IsNullOrWhiteSpace($env:FSION_RELEASE_BASE_URL)) {
        "https://github.com/$Repository/releases/download"
    } else {
        $env:FSION_RELEASE_BASE_URL
    }
} else {
    $ReleaseBaseUrl
}
$releaseUrl = "$releaseBase/v$Version"
$installRoot = if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    Join-Path $env:LOCALAPPDATA "fsion"
} else {
    $InstallDir
}
$installDir = Join-Path $installRoot $Version
$tempDir = Join-Path ([IO.Path]::GetTempPath()) ("fsion-install-" + [Guid]::NewGuid().ToString("N"))

try {
    New-Item -ItemType Directory -Force -Path $tempDir | Out-Null
    $archive = Join-Path $tempDir $asset
    $sums = Join-Path $tempDir "SHA256SUMS.txt"

    Write-Host "Downloading $asset from $releaseUrl..."
    Invoke-WebRequest -Uri "$releaseUrl/$asset" -OutFile $archive -UseBasicParsing
    Invoke-WebRequest -Uri "$releaseUrl/SHA256SUMS.txt" -OutFile $sums -UseBasicParsing

    $expected = $null
    foreach ($line in Get-Content -Path $sums) {
        $parts = $line -split "\s+", 2
        if ($parts.Length -eq 2 -and ($parts[1] -eq $asset -or $parts[1] -eq "*$asset")) {
            $expected = $parts[0]
            break
        }
    }
    if ([string]::IsNullOrWhiteSpace($expected)) {
        Fail "SHA256SUMS.txt has no entry for $asset"
    }

    $actual = (Get-FileHash -Path $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $expected.ToLowerInvariant()) {
        Fail "SHA-256 mismatch for ${asset}: expected $expected, got $actual"
    }

    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    Expand-Archive -Path $archive -DestinationPath $installDir -Force

    $client = Join-Path $installDir "fsion.exe"
    $daemon = Join-Path $installDir "fsiond.exe"
    if (-not (Test-Path $client)) { Fail "extracted bundle is missing fsion.exe" }
    if (-not (Test-Path $daemon)) { Fail "extracted bundle is missing fsiond.exe" }

    & $client --version | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Fail "installed fsion did not start; check the .NET runtime (10 or newer)"
    }

    if (-not $NoPathUpdate) {
        $userPath = [Environment]::GetEnvironmentVariable("Path", "User")
        if ($null -eq $userPath) { $userPath = "" }
        $entries = $userPath.Split(";") | Where-Object { $_ -ne "" }
        if (-not ($entries -contains $installDir)) {
            $updated = (@($entries) + $installDir) -join ";"
            [Environment]::SetEnvironmentVariable("Path", $updated, "User")
            Write-Host "Added $installDir to the user PATH (open a new shell to use it)."
        }
        $env:Path = "$installDir;$env:Path"
    }

    Write-Host "Installed fsion $Version in $installDir"
} finally {
    if (Test-Path $tempDir) {
        Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
    }
}
