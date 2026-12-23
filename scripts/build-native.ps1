<#
.SYNOPSIS
    Builds the kwasm_native Rust cdylib for kFSW/kWASM on Windows (PowerShell 5.1+ compatible).

.DESCRIPTION
    Compiles src/kWASM.Native for the specified Rust target and profile, stages release
    binaries into src/kWASM.Native/target/release/ for kWASM.csproj, and optionally runs
    unit tests and copies the binary into GameData/kFSW/Plugins/PluginData/x86_64/.

.PARAMETER Target
    Rust target triple. Defaults to x86_64-pc-windows-msvc.

.PARAMETER Profile
    Cargo build profile ('release' or 'debug'). Defaults to 'release'.

.PARAMETER Test
    Run `cargo test --locked` in src/kWASM.Native before building.

.PARAMETER CopyToGameData
    Copy the built native library to GameData/kFSW/Plugins/PluginData/x86_64/.
#>
[CmdletBinding()]
param(
    [string]$Target = "x86_64-pc-windows-msvc",

    [ValidateSet("release", "debug")]
    [string]$Profile = "release",

    [switch]$Test,

    [switch]$CopyToGameData
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

function Get-NativeLibraryName {
    param([string]$RustTarget)

    if ($RustTarget -like "*-windows-*") {
        return "kwasm_native.dll"
    }
    if ($RustTarget -like "*-apple-darwin") {
        return "libkwasm_native.dylib"
    }
    return "libkwasm_native.so"
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$NativeCrateDir = Join-Path $RepoRoot "src\kWASM.Native"
$LibName = Get-NativeLibraryName -RustTarget $Target

if (-not (Test-Path $NativeCrateDir)) {
    throw "Native crate directory not found: $NativeCrateDir"
}

Push-Location $NativeCrateDir
try {
    if ($Test) {
        Write-Host "Running kwasm_native tests..."
        & cargo test --locked
        if ($LASTEXITCODE -ne 0) {
            throw "cargo test failed with exit code $LASTEXITCODE"
        }
    }

    $CargoArgs = @("build", "--locked", "--target", $Target)
    if ($Profile -eq "release") {
        $CargoArgs += "--release"
    }

    Write-Host "Building kwasm_native ($Profile, target=$Target)..."
    & cargo @CargoArgs
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build failed with exit code $LASTEXITCODE"
    }
}
finally {
    Pop-Location
}

$BuiltPath = Join-Path $NativeCrateDir "target\$Target\$Profile\$LibName"
if (-not (Test-Path $BuiltPath)) {
    throw "Expected built library was not found at: $BuiltPath"
}

Write-Host "Built: $BuiltPath"

if ($Profile -eq "release") {
    $ReleaseStageDir = Join-Path $NativeCrateDir "target\release"
    if (-not (Test-Path $ReleaseStageDir)) {
        New-Item -ItemType Directory -Force -Path $ReleaseStageDir | Out-Null
    }
    $ReleaseStagePath = Join-Path $ReleaseStageDir $LibName
    Copy-Item -Path $BuiltPath -Destination $ReleaseStagePath -Force
    Write-Host "Staged for kWASM.csproj: $ReleaseStagePath"
}

if ($CopyToGameData) {
    $GameDataPluginDir = Join-Path $RepoRoot "GameData\kFSW\Plugins\PluginData\x86_64"
    if (-not (Test-Path $GameDataPluginDir)) {
        New-Item -ItemType Directory -Force -Path $GameDataPluginDir | Out-Null
    }
    $GameDataDest = Join-Path $GameDataPluginDir $LibName
    Copy-Item -Path $BuiltPath -Destination $GameDataDest -Force
    Write-Host "Copied to GameData: $GameDataDest"
}
