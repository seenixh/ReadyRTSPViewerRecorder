# Builds the Ready RTSP Viewer/Recorder installer.
#   1. Publishes the app self-contained (includes the .NET runtime) into installer\stage
#   2. Compiles RtspRecorder.iss with Inno Setup 6 into installer\Output\ReadyRTSPViewerRecorder-<version>-Setup.exe
# Requires the .NET 10 SDK and Inno Setup 6 (winget install JRSoftware.InnoSetup).
#   -TestInstaller also builds Output\test\ReadyRTSPViewerRecorder-<version>-Setup-TEST.exe, for trying updates
#   without touching a real install (see the top of RtspRecorder.iss).

param([switch]$TestInstaller)

$ErrorActionPreference = 'Stop'
$installerDir = $PSScriptRoot
$project = Join-Path (Split-Path $installerDir -Parent) 'RtspRecorder\RtspRecorder.csproj'
$stage = Join-Path $installerDir 'stage'

$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 was not found. Install it with: winget install JRSoftware.InnoSetup' }

Write-Host 'Publishing the app (self-contained, win-x64)...'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
dotnet publish $project -c Release -r win-x64 --self-contained true -o $stage --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

Write-Host 'Compiling the installer...'
& $iscc /Q (Join-Path $installerDir 'RtspRecorder.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }

if ($TestInstaller) {
    Write-Host 'Compiling the test installer...'
    & $iscc /Q /DTestBuild ("/O" + (Join-Path $installerDir 'Output\test')) (Join-Path $installerDir 'RtspRecorder.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation of the test installer failed.' }
}

Get-ChildItem (Join-Path $installerDir 'Output') -Filter 'ReadyRTSPViewerRecorder-*-Setup.exe' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1 |
    ForEach-Object { Write-Host ("Done: {0} ({1:N0} MB)" -f $_.FullName, ($_.Length / 1MB)) }
