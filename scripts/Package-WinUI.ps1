param([string]$Version = '0.2.0-alpha.1', [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release', [string]$OutputDirectory = 'target/winui-packages')
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?$') { throw 'Invalid package version.' }
$taskRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$taskOutput = [IO.Path]::GetFullPath((Join-Path $taskRoot $OutputDirectory))
$taskStage = Join-Path $taskOutput ('stage-' + [guid]::NewGuid().ToString('N'))
$taskArchive = Join-Path $taskOutput "nscl-$Version-winui-win-x64.zip"
if (Test-Path -LiteralPath $taskArchive) { throw 'This version already has a package. Existing files are not overwritten.' }
Push-Location (Join-Path $taskRoot 'ui')
try {
    dotnet publish NorthStar.WinUI/NorthStar.WinUI.csproj -c $Configuration -r win-x64 -p:Platform=x64 -p:WindowsAppSDKSelfContained=true --self-contained true -p:PublishSingleFile=false -p:Version=$Version -o $taskStage --nologo
    if ($LASTEXITCODE) { throw 'WinUI publish failed.' }
    Copy-Item -LiteralPath (Join-Path $taskRoot 'LICENSE') -Destination $taskStage
    Copy-Item -LiteralPath (Join-Path $taskRoot 'docs/winui-migration.md') -Destination (Join-Path $taskStage 'README.md')
    if (!(Test-Path (Join-Path $taskStage 'NorthStar.WinUI.exe')) -or !(Test-Path (Join-Path $taskStage 'NorthStar.Core.dll'))) { throw 'Published distribution is incomplete.' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($taskStage, $taskArchive)
    $taskHash = (Get-FileHash -LiteralPath $taskArchive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText(($taskArchive + '.sha256'), "$taskHash  $([IO.Path]::GetFileName($taskArchive))`n", [Text.UTF8Encoding]::new($false))
    Write-Output $taskArchive
    Write-Output "SHA256: $taskHash"
} finally { Pop-Location }
