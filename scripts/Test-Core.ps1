param([ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$taskTemp = Join-Path $taskRoot 'target/dotnet-tests'
New-Item -ItemType Directory -Path $taskTemp -Force | Out-Null
$taskPreviousTemp = $env:TEMP
$taskPreviousTmp = $env:TMP
Push-Location (Join-Path $taskRoot 'ui')
try {
    $env:TEMP = $taskTemp
    $env:TMP = $taskTemp
    dotnet run --project NorthStar.Core.Tests -c $Configuration --no-launch-profile
    if ($LASTEXITCODE) { throw 'Core regression tests failed.' }
} finally {
    $env:TEMP = $taskPreviousTemp
    $env:TMP = $taskPreviousTmp
    Pop-Location
}
