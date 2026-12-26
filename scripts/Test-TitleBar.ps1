param(
    [switch]$LegacyChrome,
    [string]$BuildOutputDirectory,
    [switch]$SkipBuild,
    [switch]$AllowDesktopInteraction,
    [switch]$CaptureDesktopScreenshots
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ClipFlow.TestSupport.ps1')
Assert-ClipFlowDesktopOptIn -Allowed:$AllowDesktopInteraction
$repoPath = Split-Path $PSScriptRoot -Parent
$testPath = Join-Path $repoPath ('artifacts/titlebar-' + [Guid]::NewGuid().ToString('N'))
if (!$BuildOutputDirectory) {
    if ($SkipBuild) { throw '-SkipBuild requires -BuildOutputDirectory pointing to a Debug build.' }
    $BuildOutputDirectory = Join-Path $testPath 'build'
}
$buildPath = [IO.Path]::GetFullPath($BuildOutputDirectory)
if (!$SkipBuild) { & (Join-Path $PSScriptRoot 'Build.ps1') -OutputDirectory $buildPath }

Invoke-ClipFlowDesktopTest -CaptureDesktopScreenshots:$CaptureDesktopScreenshots -Run {
    $previousChrome = $env:CLIPFLOW_TEST_LEGACY_CHROME
    try {
        $env:CLIPFLOW_TEST_LEGACY_CHROME = if ($LegacyChrome) { '1' } else { $null }
        Invoke-ClipFlowFixture (Join-Path $buildPath 'ClipFlow.exe') 'chrome-check' $testPath 'mica-results.txt' 30000
        $captionReport = Join-Path $testPath 'titlebar-results.txt'
        if ($LegacyChrome -or (Test-Path -LiteralPath $captionReport)) { Assert-ClipFlowTestReport $captionReport }
        Write-Output "Title bar and backdrop reports: $testPath"
    } finally {
        $env:CLIPFLOW_TEST_LEGACY_CHROME = $previousChrome
    }
}
