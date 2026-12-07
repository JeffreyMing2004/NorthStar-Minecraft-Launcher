param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [switch]$BuildOnly,
    [switch]$VerifyUI
)
$ErrorActionPreference = 'Stop'
if ($BuildOnly -and $VerifyUI) { throw '-BuildOnly and -VerifyUI cannot be used together.' }
$project = Join-Path $PSScriptRoot '../ui/NorthStar.WinUI/NorthStar.WinUI.csproj'
# Agent shells can omit these standard Windows variables; set them for this process only.
if (-not $env:PROCESSOR_ARCHITECTURE) { $env:PROCESSOR_ARCHITECTURE = 'AMD64' }
if (-not $env:OS) { $env:OS = 'Windows_NT' }
Push-Location (Split-Path $project)
try {
    dotnet build $project -c $Configuration -p:Platform=x64 --nologo
    if ($LASTEXITCODE -ne 0) { throw "WinUI build failed ($LASTEXITCODE)." }
    if (-not $BuildOnly) {
        $executable = Join-Path (Split-Path $project) "bin/x64/$Configuration/net10.0-windows10.0.26100.0/win-x64/NorthStar.WinUI.exe"
        $startInfo = [System.Diagnostics.ProcessStartInfo]::new($executable)
        $startInfo.UseShellExecute = $false
        if ($VerifyUI) {
            $verificationData = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ('../target/winui-test-data/' + [guid]::NewGuid().ToString('N'))))
            $startInfo.Environment['NSCL_TEST_DATA_DIRECTORY'] = $verificationData
            $captures = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../target/winui-verification'))
            New-Item -ItemType Directory -Path $captures -Force | Out-Null
            $reportPath = Join-Path $captures 'results.json'
            if (Test-Path -LiteralPath $reportPath) { Remove-Item -LiteralPath $reportPath }
            $startInfo.ArgumentList.Add('--verify-ui')
            $startInfo.ArgumentList.Add($captures)
        }
        $previewProcess = [System.Diagnostics.Process]::Start($startInfo)
        if ($VerifyUI) {
            $deadline = (Get-Date).AddSeconds(60)
            while (-not (Test-Path -LiteralPath $reportPath) -and (Get-Date) -lt $deadline -and -not $previewProcess.HasExited) { Start-Sleep -Milliseconds 200 }
            if (-not (Test-Path -LiteralPath $reportPath)) { throw "UI verification did not finish. Check $captures for diagnostics." }
            $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
            if (-not $report.passed) { throw $report.error }
            $checks = @($report.results | Where-Object { $_.passed -eq $true }).Count
            Write-Output "WinUI verification passed: $checks checks. Captures: $captures"
        }
    }
} finally { Pop-Location }
