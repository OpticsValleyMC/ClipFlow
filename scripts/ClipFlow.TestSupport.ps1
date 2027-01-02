function Assert-ClipFlowDesktopOptIn {
    param([switch]$Allowed)

    if (!$Allowed) {
        throw 'This test opens or uses the current Windows desktop. Use -AllowDesktopInteraction when you can give the test the desktop.'
    }
}

function Invoke-ClipFlowDesktopTest {
    param(
        [Parameter(Mandatory)][scriptblock]$Run,
        [switch]$UsesClipboard,
        [switch]$AllowClipboardOverwrite,
        [switch]$CaptureDesktopScreenshots
    )

    $mutex = [Threading.Mutex]::new($false, 'Local\ClipFlow.DesktopAcceptance')
    $acquired = $false
    $previousCapture = $env:CLIPFLOW_TEST_DESKTOP_SCREENSHOTS
    $previousClipboard = $env:CLIPFLOW_TEST_ALLOW_CLIPBOARD
    try {
        try { $acquired = $mutex.WaitOne(0) }
        catch [Threading.AbandonedMutexException] { $acquired = $true }
        if (!$acquired) { throw 'Another ClipFlow desktop test is already active in this session.' }

        if ($UsesClipboard -and !$AllowClipboardOverwrite) {
            if (!('ClipFlowTestClipboard' -as [type])) {
                Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ClipFlowTestClipboard
{
    public static bool IsAvailableAndEmpty()
    {
        if (!OpenClipboard(IntPtr.Zero)) return false;
        try { return CountClipboardFormats() == 0; }
        finally { CloseClipboard(); }
    }
    [DllImport("user32.dll")] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern int CountClipboardFormats();
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
}
'@
            }
            if (![ClipFlowTestClipboard]::IsAvailableAndEmpty()) {
                throw 'The Windows clipboard is in use or contains data. Use an isolated session or explicitly allow replacement with -AllowClipboardOverwrite.'
            }
        }

        $env:CLIPFLOW_TEST_DESKTOP_SCREENSHOTS = if ($CaptureDesktopScreenshots) { '1' } else { $null }
        $env:CLIPFLOW_TEST_ALLOW_CLIPBOARD = if ($UsesClipboard) { '1' } else { $null }
        & $Run
    } finally {
        $env:CLIPFLOW_TEST_DESKTOP_SCREENSHOTS = $previousCapture
        $env:CLIPFLOW_TEST_ALLOW_CLIPBOARD = $previousClipboard
        if ($acquired) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

function Stop-ClipFlowFixture {
    param([Diagnostics.Process]$Process)

    if (!$Process) { return }
    try {
        if (!$Process.HasExited) {
            try {
                if ([Diagnostics.Process].GetMethod('Kill', [type[]]@([bool]))) { $Process.Kill($true) }
                else { $Process.Kill() }
            } catch [InvalidOperationException] {
                if (!$Process.HasExited) { throw }
            }
            if (!$Process.WaitForExit(5000)) { throw "Fixture process $($Process.Id) could not be stopped." }
        }
    } finally {
        $Process.Dispose()
    }
}

function Assert-ClipFlowTestReport {
    param(
        [string]$Path,
        [int]$MinimumPassCount = 1
    )

    if ($MinimumPassCount -lt 1) { throw "MinimumPassCount must be at least 1: $MinimumPassCount" }
    if (!(Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Fixture did not produce a report: $Path" }
    $report = @(Get-Content -LiteralPath $Path)
    $report
    $passCount = @($report -cmatch '^PASS: ').Count
    if ($report.Count -eq 0 -or $report[-1] -cne 'SUCCESS' -or
        @($report -ceq 'SUCCESS').Count -ne 1 -or @($report -match '^FAIL:').Count -gt 0) {
        throw "Fixture report failed or is incomplete: $Path"
    }
    if ($passCount -lt $MinimumPassCount) {
        throw "Fixture report is incomplete ($passCount PASS lines, expected at least $MinimumPassCount): $Path"
    }
}

function Wait-ClipFlowFixture {
    param(
        [Diagnostics.Process]$Process,
        [int]$TimeoutMilliseconds,
        [string]$Description
    )

    if (!$Process.WaitForExit($TimeoutMilliseconds)) { throw "$Description timed out." }
    if ($Process.ExitCode -ne 0) { throw "$Description exited with code $($Process.ExitCode)." }
}

function Assert-ClipFlowDebugExecutable {
    param([Parameter(Mandatory)][string]$Executable)

    if (!(Test-Path -LiteralPath $Executable -PathType Leaf)) {
        throw "Debug diagnostic executable not found: $Executable"
    }
    $directory = Split-Path ([IO.Path]::GetFullPath($Executable)) -Parent
    $assembly = Join-Path $directory 'ClipFlow.dll'
    if (!(Test-Path -LiteralPath $assembly -PathType Leaf)) {
        throw "Refusing to launch non-diagnostic executable (missing ClipFlow.dll marker): $Executable"
    }
    # ECMA-335 CustomAttribute blob for AssemblyMetadata("ClipFlow.Diagnostics", "Enabled"), emitted only in Debug builds.
    $keyBytes = [Text.Encoding]::UTF8.GetBytes('ClipFlow.Diagnostics')
    $valueBytes = [Text.Encoding]::UTF8.GetBytes('Enabled')
    $marker = [byte[]](0x01, 0x00, [byte]$keyBytes.Length) + $keyBytes + [byte[]]([byte]$valueBytes.Length) + $valueBytes + [byte[]](0x00, 0x00)
    $bytes = [IO.File]::ReadAllBytes($assembly)
    $found = $false
    $limit = $bytes.Length - $marker.Length
    for ($i = 0; $i -le $limit; $i++) {
        if ($bytes[$i] -ne $marker[0] -or $bytes[$i + 2] -ne $marker[2]) { continue }
        $matched = $true
        for ($j = 1; $j -lt $marker.Length; $j++) {
            if ($bytes[$i + $j] -ne $marker[$j]) { $matched = $false; break }
        }
        if ($matched) { $found = $true; break }
    }
    if (!$found) {
        throw "Refusing to launch Release or non-diagnostic executable (missing Debug diagnostics marker): $Executable"
    }
}

function Assert-ClipFlowNoFixtureErrors {
    param([Parameter(Mandatory)][string]$DataDirectory)

    foreach ($errorFile in 'unhandled-error.txt', 'picker-errors.txt') {
        $path = Join-Path $DataDirectory $errorFile
        if (Test-Path -LiteralPath $path -PathType Leaf) {
            $detail = Get-Content -LiteralPath $path -Raw -ErrorAction SilentlyContinue
            throw "Fixture wrote unexpected error file ($errorFile): $detail"
        }
    }
}

function Invoke-ClipFlowFixture {
    param(
        [string]$Executable,
        [string]$Scenario,
        [string]$DataDirectory,
        [string]$ReportName,
        [int]$TimeoutMilliseconds,
        [int]$MinimumPassCount = 1
    )

    if ($MinimumPassCount -lt 1) { throw "MinimumPassCount must be at least 1: $MinimumPassCount" }
    Assert-ClipFlowDebugExecutable $Executable
    $DataDirectory = [IO.Path]::GetFullPath($DataDirectory)
    $process = $null
    $previousScenario = $env:CLIPFLOW_SELF_TEST
    $previousData = $env:CLIPFLOW_TEST_DATA_ROOT
    $report = Join-Path $DataDirectory $ReportName
    if (Test-Path -LiteralPath $report) { throw "Fixture report already exists: $report" }
    try {
        $env:CLIPFLOW_SELF_TEST = $Scenario
        $env:CLIPFLOW_TEST_DATA_ROOT = $DataDirectory
        $process = Start-Process -FilePath $Executable -PassThru -WindowStyle Hidden
        Wait-ClipFlowFixture $process $TimeoutMilliseconds "$Scenario (reports in $DataDirectory)"
        Assert-ClipFlowNoFixtureErrors $DataDirectory
        Assert-ClipFlowTestReport $report -MinimumPassCount $MinimumPassCount
    } finally {
        $env:CLIPFLOW_SELF_TEST = $previousScenario
        $env:CLIPFLOW_TEST_DATA_ROOT = $previousData
        Stop-ClipFlowFixture $process
    }
}
