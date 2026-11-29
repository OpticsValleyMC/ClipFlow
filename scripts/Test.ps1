param(
    [switch]$Integration,
    [string]$BuildOutputDirectory,
    [switch]$SkipBuild,
    [switch]$LegacyChrome,
    [switch]$AllowDesktopInteraction,
    [switch]$AllowClipboardOverwrite,
    [switch]$CaptureDesktopScreenshots
)

$ErrorActionPreference = 'Stop'
$repoPath = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'ClipFlow.TestSupport.ps1')
if ($Integration) { Assert-ClipFlowDesktopOptIn -Allowed:$AllowDesktopInteraction }
if ($SkipBuild -and (!$Integration -or !$BuildOutputDirectory)) {
    throw '-SkipBuild requires -Integration and -BuildOutputDirectory pointing to a Debug build.'
}

$previousResolver = $env:MSBuildEnableWorkloadResolver
$env:MSBuildEnableWorkloadResolver = 'false'
Push-Location $repoPath
try {
    dotnet run --project 'ClipFlow\ClipFlow.Tests\ClipFlow.Tests.csproj'
    if ($LASTEXITCODE -ne 0) { throw 'Core tests failed.' }
    & (Join-Path $PSScriptRoot 'Test-Harness.ps1')
    if (!$Integration) { return }

    $testPath = Join-Path $repoPath ('artifacts/integration-' + [Guid]::NewGuid().ToString('N'))
    if (!$BuildOutputDirectory) { $BuildOutputDirectory = Join-Path $testPath 'build' }
    $exePath = Join-Path ([IO.Path]::GetFullPath($BuildOutputDirectory)) 'ClipFlow.exe'
    if (!$SkipBuild) { & (Join-Path $PSScriptRoot 'Build.ps1') -OutputDirectory $BuildOutputDirectory }
    if (!(Test-Path -LiteralPath $exePath -PathType Leaf)) { throw "Debug executable not found: $exePath" }

    Invoke-ClipFlowDesktopTest -UsesClipboard -AllowClipboardOverwrite:$AllowClipboardOverwrite `
        -CaptureDesktopScreenshots:$CaptureDesktopScreenshots -Run {
        $previousHelper = $env:CLIPFLOW_LOCK_HELPER
        $previousChrome = $env:CLIPFLOW_TEST_LEGACY_CHROME
        try {
            $env:CLIPFLOW_TEST_LEGACY_CHROME = if ($LegacyChrome) { '1' } else { $null }
            $env:CLIPFLOW_LOCK_HELPER = Join-Path $repoPath 'ClipFlow/ClipFlow.Tests/bin/Debug/net8.0/ClipFlow.Tests.exe'
            Invoke-ClipFlowFixture $exePath '1' $testPath 'integration-results.txt' 60000
            Invoke-ClipFlowFixture $exePath 'restart-check' $testPath 'restart-results.txt' 15000
            Invoke-ClipFlowFixture $exePath 'pan-check' (Join-Path $testPath 'image-input') 'mouse-pan-results.txt' 25000
            Invoke-ClipFlowFixture $exePath 'tray-check' (Join-Path $testPath 'tray') 'tray-results.txt' 30000
            Write-Output "Integration reports: $testPath"
        } finally {
            $env:CLIPFLOW_LOCK_HELPER = $previousHelper
            $env:CLIPFLOW_TEST_LEGACY_CHROME = $previousChrome
        }
    }
} finally {
    $env:MSBuildEnableWorkloadResolver = $previousResolver
    Pop-Location
}
