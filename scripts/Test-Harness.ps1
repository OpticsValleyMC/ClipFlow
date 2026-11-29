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
    foreach ($lines in @(@('PASS: fixture'), @('SUCCESS'), @('PASS: fixture', 'FAIL: fixture', 'SUCCESS'),
            @('PASS: fixture', 'SUCCESS', 'SUCCESS'), @('PASS: fixture', 'SUCCESS', 'trailing output'))) {
        Set-Content -LiteralPath $report -Value $lines
        Assert-Rejected { Assert-ClipFlowTestReport $report } 'failed or is incomplete'
    }
    Set-Content -LiteralPath $report -Value @('PASS: fixture', 'SUCCESS')
    $null = Assert-ClipFlowTestReport $report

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
    Write-Output 'PASS: test harness opt-in, reports, exit codes, timeout and fixture cleanup'
} finally {
    if (Test-Path -LiteralPath $report) { Remove-Item -LiteralPath $report }
    Remove-Item -LiteralPath $testPath
}
