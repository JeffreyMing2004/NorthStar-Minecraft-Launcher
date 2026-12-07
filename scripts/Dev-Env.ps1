# Dot-source this file to prepare the WinUI/.NET development shell.
$ErrorActionPreference = 'Stop'
if (-not $env:PROCESSOR_ARCHITECTURE) { $env:PROCESSOR_ARCHITECTURE = 'AMD64' }
if (-not $env:OS) { $env:OS = 'Windows_NT' }
Get-Command dotnet -ErrorAction Stop | Out-Null
Push-Location ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..')))
try {
    dotnet --version
    if ($LASTEXITCODE) { throw 'Install the .NET SDK specified by global.json.' }
    Write-Host 'Ready. Build: dotnet build NorthStar.slnx -p:Platform=x64'
    Write-Host 'Run UI: ./scripts/Run-WinUI.ps1'
    Write-Host 'Test core: ./scripts/Test-Core.ps1'
} finally { Pop-Location }
