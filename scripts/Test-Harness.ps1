$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ClipFlow.TestSupport.ps1')

function Assert-Rejected([scriptblock]$Run, [string]$Expected) {
    try { $null = & $Run }
    catch {
        if ($_.Exception.Message -like "*$Expected*") { return }
        throw
    }
    throw "Expected failure containing '$Expected'."
}

function Start-QuietProcess([string]$FileName, [string]$Arguments) {
    $startInfo = [Diagnostics.ProcessStartInfo]::new($FileName, $Arguments)
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    return [Diagnostics.Process]::Start($startInfo)
}

$repoPath = Split-Path $PSScriptRoot -Parent
$testPath = Join-Path $repoPath ('artifacts/harness-' + [Guid]::NewGuid().ToString('N'))
$report = Join-Path $testPath 'result.txt'
New-Item -ItemType Directory -Path $testPath | Out-Null
try {
    Assert-Rejected { Assert-ClipFlowDesktopOptIn } '-AllowDesktopInteraction'
    Assert-ClipFlowDesktopOptIn -Allowed
    Assert-Rejected { Assert-ClipFlowTestReport $report } 'did not produce a report'
    Assert-Rejected { Assert-ClipFlowTestReport $report -MinimumPassCount 0 } 'MinimumPassCount'
    foreach ($lines in @(@('PASS: fixture'), @('PASS: fixture', 'FAIL: fixture', 'SUCCESS'),
            @('PASS: fixture', 'SUCCESS', 'SUCCESS'), @('PASS: fixture', 'SUCCESS', 'trailing output'))) {
        Set-Content -LiteralPath $report -Value $lines
        Assert-Rejected { Assert-ClipFlowTestReport $report } 'failed or is incomplete'
    }
    Set-Content -LiteralPath $report -Value @('SUCCESS')
    Assert-Rejected { Assert-ClipFlowTestReport $report } 'expected at least 1'
    Set-Content -LiteralPath $report -Value @('PASS: fixture', 'SUCCESS')
    $null = Assert-ClipFlowTestReport $report
    Assert-Rejected { Assert-ClipFlowTestReport $report -MinimumPassCount 3 } 'expected at least 3'
    Set-Content -LiteralPath $report -Value @('PASS: first', 'PASS: second', 'PASS: third', 'SUCCESS')
    $null = Assert-ClipFlowTestReport $report -MinimumPassCount 3

    $fixture = Start-QuietProcess (Join-Path $env:SystemRoot 'System32/cmd.exe') '/d /c exit /b 7'
    try { Assert-Rejected { Wait-ClipFlowFixture $fixture 5000 'Nonzero test probe' } 'code 7' }
    finally { Stop-ClipFlowFixture $fixture }

    $shell = if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' }
    $fixture = Start-QuietProcess (Join-Path $PSHOME $shell) '-NoProfile -NonInteractive -Command "Start-Sleep -Seconds 20"'
    $observer = [Diagnostics.Process]::GetProcessById($fixture.Id)
    try {
        try { Assert-Rejected { Wait-ClipFlowFixture $fixture 100 'Timeout test probe' } 'timed out' }
        finally { Stop-ClipFlowFixture $fixture }
        if (!$observer.WaitForExit(5000)) { throw 'Timed-out fixture process survived cleanup.' }
    } finally {
        $observer.Dispose()
    }

    # Issue 14: verify Release or unmarked executables are rejected BEFORE launching any process.
    $fakeDir = Join-Path $testPath 'release-stub'
    New-Item -ItemType Directory -Path $fakeDir | Out-Null
    $fakeExe = Join-Path $fakeDir 'ClipFlow.exe'
    $fakeDll = Join-Path $fakeDir 'ClipFlow.dll'
    Copy-Item -LiteralPath (Join-Path $env:SystemRoot 'System32/cmd.exe') -Destination $fakeExe
    [IO.File]::WriteAllBytes($fakeDll, [Text.Encoding]::UTF8.GetBytes('Release binary without diagnostic marker'))
    Assert-Rejected { Invoke-ClipFlowFixture $fakeExe 'preview-controls' $fakeDir 'should-not-run.txt' 5000 } 'missing Debug diagnostics marker'
    Remove-Item -LiteralPath $fakeDir -Recurse -Force

    # Issue 12: verify release readiness enforces an explicit target version when supplied.
    [xml]$props = Get-Content -LiteralPath (Join-Path $repoPath 'ClipFlow/Directory.Build.props')
    $current = [version]$props.Project.PropertyGroup.Version
    $other = [version]::new($current.Major, $current.Minor, ($current.Build -bxor 1), 0)
    & (Join-Path $PSScriptRoot 'Test-ReleaseReadiness.ps1') -ExpectedVersion $current.ToString() | Out-Null
    Assert-Rejected { & (Join-Path $PSScriptRoot 'Test-ReleaseReadiness.ps1') -ExpectedVersion $other.ToString() } 'match target version'

    # Verify unexpected fixture error files fail validation even if a report exists.
    foreach ($errorFile in 'unhandled-error.txt', 'picker-errors.txt') {
        $errPath = Join-Path $testPath $errorFile
        Set-Content -LiteralPath $errPath -Value 'simulated crash'
        Assert-Rejected { Assert-ClipFlowNoFixtureErrors $testPath } $errorFile
        Remove-Item -LiteralPath $errPath -Force
    }
    Assert-ClipFlowNoFixtureErrors $testPath

    Write-Output 'PASS: test harness opt-in, reports, error-file checks, exit codes, timeout, debug marker check, version gate and fixture cleanup'
} finally {
    if (Test-Path -LiteralPath $testPath) { Remove-Item -LiteralPath $testPath -Recurse -Force }
}
