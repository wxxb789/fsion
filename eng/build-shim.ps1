#!/usr/bin/env pwsh
<#
.SYNOPSIS
Builds the cross-platform Zig hot-path shim (`fsion` / `fsion.exe`) next to the NativeAOT F# fallback (`fsion-cli` / `fsion-cli.exe`).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory,
    [string]$Runtime = '',
    [string]$Framework = 'net10.0',
    [string]$ProtocolAssembly = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$shimSource = Join-Path $repoRoot 'src/fsion-shim/main.zig'

function Resolve-ZigBinary {
    $cmd = Get-Command zig -ErrorAction SilentlyContinue
    if ($cmd) {
        # Skip unconfigured mise shims that fail when zig isn't pinned in mise.toml.
        & $cmd.Source version *> $null
        if ($LASTEXITCODE -eq 0) { return $cmd.Source }
    }

    $miseRoots = @()
    if ($env:MISE_DATA_DIR) { $miseRoots += $env:MISE_DATA_DIR }
    $miseRoots += (Join-Path $HOME '.local/share/mise')
    if ($env:LOCALAPPDATA) { $miseRoots += (Join-Path $env:LOCALAPPDATA 'mise') }
    $miseRoots += 'Q:/.tools/mise/data'

    foreach ($root in $miseRoots) {
        foreach ($name in @('zig.exe', 'zig')) {
            $candidate = Join-Path $root "installs/zig/0.17.1/$name"
            if (Test-Path -LiteralPath $candidate -PathType Leaf) { return $candidate }
        }
    }

    throw "zig compiler not found on PATH (install zig 0.17.1 or run 'mise use zig@0.17.1')"
}

function Get-ZigTarget {
    param([string]$Rid)
    if (-not $Rid) {
        $arch = switch ([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture) {
            'X64' { 'x86_64' }
            'Arm64' { 'aarch64' }
            default { throw "unsupported architecture: $([System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture)" }
        }
        if ($IsWindows) { return @{ Target = "$arch-windows"; LinkLibc = $false; IsWin = $true } }
        elseif ($IsMacOS) { return @{ Target = "$arch-macos"; LinkLibc = $true; IsWin = $false } }
        else { return @{ Target = "$arch-linux"; LinkLibc = $false; IsWin = $false } }
    }

    switch ($Rid) {
        'win-x64' { return @{ Target = 'x86_64-windows'; LinkLibc = $false; IsWin = $true } }
        'win-arm64' { return @{ Target = 'aarch64-windows'; LinkLibc = $false; IsWin = $true } }
        'linux-x64' { return @{ Target = 'x86_64-linux'; LinkLibc = $false; IsWin = $false } }
        'linux-arm64' { return @{ Target = 'aarch64-linux'; LinkLibc = $false; IsWin = $false } }
        'osx-x64' { return @{ Target = 'x86_64-macos'; LinkLibc = $true; IsWin = $false } }
        'osx-arm64' { return @{ Target = 'aarch64-macos'; LinkLibc = $true; IsWin = $false } }
        default { throw "unsupported RID for Zig shim: $Rid" }
    }
}

$zig = Resolve-ZigBinary
$spec = Get-ZigTarget -Rid $Runtime
$clientName = if ($spec.IsWin) { 'fsion.exe' } else { 'fsion' }
$fallbackName = if ($spec.IsWin) { 'fsion-cli.exe' } else { 'fsion-cli' }

$clientPath = Join-Path $OutputDirectory $clientName
$fallbackPath = Join-Path $OutputDirectory $fallbackName
if (-not (Test-Path -LiteralPath $clientPath -PathType Leaf)) {
    throw "expected NativeAOT client before installing Zig shim: $clientPath"
}

# Extract the exact 8-hex MVID prefix from the matching Fsion.Protocol.dll so Zig computes the
# exact same default buildFingerprint ("p6-<tfm>-<mvid8>") as F# with zero runtime overhead.
if (-not $ProtocolAssembly) {
    $candidates = @(
        (Join-Path $OutputDirectory 'Fsion.Protocol.dll'),
        (Join-Path $repoRoot "src/Fsion.Protocol/bin/Release/$Framework/Fsion.Protocol.dll")
    )
    foreach ($cand in $candidates) {
        if (Test-Path -LiteralPath $cand -PathType Leaf) {
            $ProtocolAssembly = $cand
            break
        }
    }
}
if (-not $ProtocolAssembly -or -not (Test-Path -LiteralPath $ProtocolAssembly -PathType Leaf)) {
    throw "Fsion.Protocol.dll not found for $Framework (looked in output dir and src/Fsion.Protocol/bin/Release/$Framework)"
}
$fs = [System.IO.File]::OpenRead($ProtocolAssembly)
try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($fs)
    try {
        $mr = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $mvidGuid = $mr.GetGuid($mr.GetModuleDefinition().Mvid)
        $mvidHex = $mvidGuid.ToString('N').Substring(0, 8)
    } finally {
        $pe.Dispose()
    }
} finally {
    $fs.Dispose()
}
$fingerprint = "p6-$Framework-$mvidHex"
$buildInfoPath = Join-Path $OutputDirectory 'build_info.zig'
$buildInfoContent = "pub const BUILD_FINGERPRINT = `"$fingerprint`";`n"
[System.IO.File]::WriteAllText($buildInfoPath, $buildInfoContent, [System.Text.UTF8Encoding]::new($false))

Move-Item -LiteralPath $clientPath -Destination $fallbackPath -Force

$zigArgs = @(
    'build-exe',
    '-OReleaseSmall',
    '-fstrip',
    '-target', $spec.Target,
    '--dep', 'build_info',
    "-Mroot=$shimSource",
    "-Mbuild_info=$buildInfoPath",
    "-femit-bin=$clientPath"
)
if ($spec.LinkLibc) {
    $zigArgs += '-lc'
}
try {
    & $zig @zigArgs
} finally {
    Remove-Item -LiteralPath $buildInfoPath -Force -ErrorAction SilentlyContinue
}
if ($LASTEXITCODE -ne 0) {
    throw "zig build-exe failed with exit code $LASTEXITCODE"
}

if (-not (Test-Path -LiteralPath $clientPath -PathType Leaf)) {
    throw "Zig shim output missing: $clientPath"
}

$size = (Get-Item -LiteralPath $clientPath).Length
Write-Host "zig shim ready: $clientPath ($size bytes; fallback: $fallbackName)"
