param(
    [string]$BuildOutputDirectory,
    [switch]$SkipBuild,
    [switch]$PagingOnly,
    [switch]$AllowDesktopInteraction,
    [switch]$AllowClipboardOverwrite,
    [switch]$CaptureDesktopScreenshots
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ClipFlow.TestSupport.ps1')
Assert-ClipFlowDesktopOptIn -Allowed:$AllowDesktopInteraction
$repoPath = Split-Path $PSScriptRoot -Parent
$testPath = Join-Path $repoPath ('artifacts/quick-' + [Guid]::NewGuid().ToString('N'))
if (!$BuildOutputDirectory) {
    if ($SkipBuild) { throw '-SkipBuild requires -BuildOutputDirectory pointing to a Debug build.' }
    $BuildOutputDirectory = Join-Path $testPath 'build'
}
$buildPath = [IO.Path]::GetFullPath($BuildOutputDirectory)
if (!$SkipBuild) { & (Join-Path $PSScriptRoot 'Build.ps1') -OutputDirectory $buildPath }

Invoke-ClipFlowDesktopTest -UsesClipboard:(!$PagingOnly) -AllowClipboardOverwrite:$AllowClipboardOverwrite `
    -CaptureDesktopScreenshots:$CaptureDesktopScreenshots -Run {
    if ($PagingOnly) {
        Invoke-ClipFlowFixture (Join-Path $buildPath 'ClipFlow.exe') 'quick-paging-check' $testPath 'quick-results.txt' 45000
    } else {
        Invoke-ClipFlowFixture (Join-Path $buildPath 'ClipFlow.exe') 'quick-check' $testPath 'quick-results.txt' 45000
        Invoke-ClipFlowFixture (Join-Path $buildPath 'ClipFlow.exe') 'quick-paging-check' (Join-Path $testPath 'paging') 'quick-results.txt' 45000
    }
    Write-Output "Quick history report: $testPath"
}
