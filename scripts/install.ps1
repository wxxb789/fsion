# Verified fsion installer for Windows (PowerShell 5.1+).
#
#   irm https://raw.githubusercontent.com/wxxb789/fsion/main/scripts/install.ps1 | iex
#
# Parameters:
#   -Version <x.y.z>    release version to install (default: latest GitHub release)
#   -InstallDir <path>  install root; the version is appended (default: %LOCALAPPDATA%\fsion)
#   -NoPathUpdate       do not add the install directory to the user PATH
#   -ReleaseBaseUrl <url>  release download root (default: https://github.com/<repo>/releases/download)
#
# Environment overrides: FSION_VERSION, FSION_INSTALL_DIR (parameters win when both are set).
param(
    [string]$Version = "",
    [string]$InstallDir = "",
    [string]$Repository = "wxxb789/fsion",
    [string]$ReleaseBaseUrl = "",
    [switch]$NoPathUpdate
)

& {
    $ErrorActionPreference = "Stop"
    $ProgressPreference = "SilentlyContinue"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

    function Fail([string]$Message) {
        throw "fsion install: $Message"
    }

    $architecture = $env:PROCESSOR_ARCHITECTURE
    switch ($architecture) {
        "AMD64" { $arch = "x64" }
        "ARM64" { $arch = "arm64" }
        default { Fail "unsupported processor architecture: $architecture" }
    }

    if ([string]::IsNullOrWhiteSpace($Version) -and -not [string]::IsNullOrWhiteSpace($env:FSION_VERSION)) {
        $Version = $env:FSION_VERSION
    }
    if ([string]::IsNullOrWhiteSpace($InstallDir) -and -not [string]::IsNullOrWhiteSpace($env:FSION_INSTALL_DIR)) {
        $InstallDir = $env:FSION_INSTALL_DIR
    }

    if ([string]::IsNullOrWhiteSpace($Version)) {
        $latest = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repository/releases/latest" -UseBasicParsing
        if ($null -eq $latest -or [string]::IsNullOrWhiteSpace($latest.tag_name)) {
            Fail "could not resolve the latest release for $Repository"
        }
        $Version = $latest.tag_name
    }

    $Version = $Version -replace "^v", ""
    $asset = "fsion-win-$arch-net10.0.zip"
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
    $installRoot = [IO.Path]::GetFullPath($installRoot)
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
            Fail "installed fsion did not start; run '$client daemon doctor' for details"
        }

        if (-not $NoPathUpdate) {
            if (-not ("Fsion.EnvironmentBroadcast" -as [type])) {
                Add-Type -Namespace Fsion -Name EnvironmentBroadcast -MemberDefinition @"
[System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
public static extern System.IntPtr SendMessageTimeout(
    System.IntPtr hWnd,
    uint msg,
    System.UIntPtr wParam,
    string lParam,
    uint flags,
    uint timeout,
    out System.UIntPtr result);
"@
            }

            $environmentKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey("Environment", $true)
            if ($null -eq $environmentKey) {
                Fail "could not open the user Environment registry key"
            }
            try {
                $rawPath = [string]$environmentKey.GetValue(
                    "Path",
                    "",
                    [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames
                )
                $kind = [Microsoft.Win32.RegistryValueKind]::String
                try {
                    $kind = $environmentKey.GetValueKind("Path")
                } catch {
                    $kind = [Microsoft.Win32.RegistryValueKind]::String
                }

                $rootTrimmed = $installRoot.TrimEnd("\")
                $installDirTrimmed = $installDir.TrimEnd("\")
                $entries = @($rawPath.Split(";") | Where-Object {
                    if ([string]::IsNullOrWhiteSpace($_)) { return $false }
                    $entry = $_.TrimEnd("\")
                    $expanded = [Environment]::ExpandEnvironmentVariables($entry)
                    $parent = [IO.Path]::GetDirectoryName($expanded)
                    $isInstallEntry =
                        $null -ne $parent -and
                        $parent.TrimEnd("\") -ieq $rootTrimmed -and
                        ($expanded -ieq $installDirTrimmed -or [IO.File]::Exists((Join-Path $expanded "fsion.exe")))
                    return -not $isInstallEntry
                })
                $updated = (@($installDir) + $entries) -join ";"
                $preservedKind = if ($kind -eq [Microsoft.Win32.RegistryValueKind]::ExpandString) {
                    [Microsoft.Win32.RegistryValueKind]::ExpandString
                } else {
                    [Microsoft.Win32.RegistryValueKind]::String
                }
                $environmentKey.SetValue("Path", $updated, $preservedKind)
            } finally {
                $environmentKey.Dispose()
            }

            $broadcastResult = [UIntPtr]::Zero
            [void][Fsion.EnvironmentBroadcast]::SendMessageTimeout(
                [IntPtr]0xffff,
                [uint32]0x1A,
                [UIntPtr]::Zero,
                "Environment",
                [uint32]0x0002,
                [uint32]5000,
                [ref]$broadcastResult
            )

            $env:Path = "$installDir;$env:Path"
            Write-Host "Added $installDir to the user PATH (open a new shell to use it)."
        }

        Write-Host "Installed fsion $Version in $installDir"
    } finally {
        if (Test-Path $tempDir) {
            Remove-Item -Recurse -Force $tempDir -ErrorAction SilentlyContinue
        }
    }
}
