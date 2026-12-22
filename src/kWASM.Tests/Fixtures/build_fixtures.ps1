$ErrorActionPreference = "Stop"

$fixturesDir = $PSScriptRoot
$releaseDir = Join-Path $fixturesDir "target\wasm32-unknown-unknown\release"
$binDir = Join-Path $fixturesDir "bin"

$prevRustFlags = $env:RUSTFLAGS
$prevEncodedRustFlags = $env:CARGO_ENCODED_RUSTFLAGS

Push-Location $fixturesDir
try {
    Remove-Item Env:RUSTFLAGS -ErrorAction SilentlyContinue
    Remove-Item Env:CARGO_ENCODED_RUSTFLAGS -ErrorAction SilentlyContinue

    Write-Host "Building flight_full, bad_abi, and minimal_no_optional..."
    cargo build --target wasm32-unknown-unknown --release --offline -p flight_full -p bad_abi -p minimal_no_optional
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build failed for standard fixtures with exit code $LASTEXITCODE."
    }

    Write-Host "Building mem_bomb_init (20 MiB initial memory = 320 pages)..."
    $env:RUSTFLAGS = "-C link-arg=--initial-memory=20971520"
    cargo build --target wasm32-unknown-unknown --release --offline -p mem_bomb_init
    if ($LASTEXITCODE -ne 0) {
        throw "cargo build failed for mem_bomb_init with exit code $LASTEXITCODE."
    }

    New-Item -ItemType Directory -Force -Path $binDir | Out-Null

    $artifacts = @(
        "flight_full.wasm",
        "bad_abi.wasm",
        "minimal_no_optional.wasm",
        "mem_bomb_init.wasm"
    )

    foreach ($name in $artifacts) {
        $src = Join-Path $releaseDir $name
        if (-not (Test-Path $src)) {
            throw "Expected fixture binary not found: $src"
        }
        $dst = Join-Path $binDir $name
        Copy-Item -Force -Path $src -Destination $dst
        $size = (Get-Item $dst).Length
        Write-Host "Copied $name ($size bytes)"
    }
}
finally {
    if ($null -eq $prevRustFlags) {
        Remove-Item Env:RUSTFLAGS -ErrorAction SilentlyContinue
    }
    else {
        $env:RUSTFLAGS = $prevRustFlags
    }

    if ($null -eq $prevEncodedRustFlags) {
        Remove-Item Env:CARGO_ENCODED_RUSTFLAGS -ErrorAction SilentlyContinue
    }
    else {
        $env:CARGO_ENCODED_RUSTFLAGS = $prevEncodedRustFlags
    }

    Pop-Location
}
