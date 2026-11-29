# Dev-Env.ps1 - activate the local Rust build environment for this repo.
# Usage:  . .\scripts\Dev-Env.ps1        (dot-source, keeps env in current shell)
#         powershell -NoProfile -ExecutionPolicy Bypass -File .\scripts\Dev-Env.ps1   (one-shot check)
#
# Why this exists: CARGO_HOME / RUSTUP_HOME already point to E:\DevData,
# but the toolchain bin directory is not always present in PATH for shells
# and IDEs launched before the PATH was updated.

$ErrorActionPreference = 'Stop'

$cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { 'E:\DevData\.cargo' }
$rustupHome = if ($env:RUSTUP_HOME) { $env:RUSTUP_HOME } else { 'E:\DevData\.rustup' }
$cargoBin = Join-Path $cargoHome 'bin'

if (-not (Test-Path (Join-Path $cargoBin 'cargo.exe'))) {
    Write-Error "cargo.exe not found under $cargoBin"
}
if (-not (Test-Path $rustupHome)) {
    Write-Error "RUSTUP_HOME not found: $rustupHome"
}

$env:CARGO_HOME = $cargoHome
$env:RUSTUP_HOME = $rustupHome

$parts = $env:Path -split ';' | Where-Object { $_ }
if ($parts -notcontains $cargoBin) {
    $env:Path = ($cargoBin + ';' + ($parts -join ';'))
}

Write-Host "CARGO_HOME  = $env:CARGO_HOME"
Write-Host "RUSTUP_HOME = $env:RUSTUP_HOME"
& (Join-Path $cargoBin 'cargo.exe') --version
& (Join-Path $cargoBin 'rustc.exe') --version
Write-Host "Ready. Try: cargo build --locked --bins"
