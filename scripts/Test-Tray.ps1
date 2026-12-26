param(
    [string]$BuildOutputDirectory,
    [switch]$SkipBuild,
    [switch]$AllowDesktopInteraction,
    [switch]$AllowClipboardOverwrite,
    [switch]$CaptureDesktopScreenshots
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ClipFlow.TestSupport.ps1')
Assert-ClipFlowDesktopOptIn -Allowed:$AllowDesktopInteraction
$repoPath = Split-Path $PSScriptRoot -Parent
$testPath = Join-Path $repoPath ('artifacts/tray-' + [Guid]::NewGuid().ToString('N'))
if (!$BuildOutputDirectory) {
    if ($SkipBuild) { throw '-SkipBuild requires -BuildOutputDirectory pointing to a Debug build.' }
    $BuildOutputDirectory = Join-Path $testPath 'build'
}
$buildPath = [IO.Path]::GetFullPath($BuildOutputDirectory)
if (!$SkipBuild) { & (Join-Path $PSScriptRoot 'Build.ps1') -OutputDirectory $buildPath }

Invoke-ClipFlowDesktopTest -UsesClipboard -AllowClipboardOverwrite:$AllowClipboardOverwrite `
    -CaptureDesktopScreenshots:$CaptureDesktopScreenshots -Run {
    Invoke-ClipFlowFixture (Join-Path $buildPath 'ClipFlow.exe') 'tray-check' $testPath 'tray-results.txt' 30000
    Invoke-ClipFlowFixture (Join-Path $buildPath 'ClipFlow.exe') 'tray-rapid-check' (Join-Path $testPath 'rapid') 'tray-rapid-results.txt' 30000
    Write-Output "Tray reports: $testPath"
}
