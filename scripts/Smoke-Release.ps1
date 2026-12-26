param(
    [string]$Executable = 'artifacts/publish/win-x64/ClipFlow.exe',
    [switch]$AllowDesktopInteraction
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ClipFlow.TestSupport.ps1')
. (Join-Path $PSScriptRoot 'ReleaseFiles.ps1')
Assert-ClipFlowDesktopOptIn -Allowed:$AllowDesktopInteraction

$repoPath = Split-Path $PSScriptRoot -Parent
$exePath = if ([IO.Path]::IsPathRooted($Executable)) { [IO.Path]::GetFullPath($Executable) }
    else { [IO.Path]::GetFullPath((Join-Path $repoPath $Executable)) }
$reportRoot = Join-Path $repoPath ('artifacts/release-smoke-' + [Guid]::NewGuid().ToString('N'))

if (!(Test-Path -LiteralPath $exePath -PathType Leaf)) {
    throw 'Publish the Release app first.'
}
Assert-ClipFlowReleaseFiles (Split-Path $exePath -Parent)

if (Get-Process ClipFlow -ErrorAction SilentlyContinue) {
    throw 'Release smoke uses the real application profile. Use a test user with no running ClipFlow instance.'
}

if (!('ClipFlowReleaseSmoke' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ClipFlowReleaseSmoke {
    [StructLayout(LayoutKind.Sequential)] public struct Identifier { public uint Size; public IntPtr Window; public uint Id; public Guid Guid; }
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32")] public static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32")] private static extern bool PostMessage(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint owner);
    [DllImport("shell32")] private static extern int Shell_NotifyIconGetRect(ref Identifier id, out Rect rect);
    public static bool PostToFixture(uint process, IntPtr hwnd, uint message, UIntPtr command) {
        uint owner;
        return GetWindowThreadProcessId(hwnd, out owner) != 0 && owner == process
            && PostMessage(hwnd, message, command, IntPtr.Zero);
    }
    public static bool HasIcon(IntPtr hwnd) {
        var id = new Identifier { Size=(uint)Marshal.SizeOf<Identifier>(), Window=hwnd, Id=1 };
        Rect rect;
        return Shell_NotifyIconGetRect(ref id, out rect) == 0;
    }
}
'@
}

$report = [Collections.Generic.List[string]]::new()

function Assert-Smoke([bool]$condition, [string]$message) {
    if (!$condition) {
        throw $message
    }

    $report.Add('PASS: ' + $message)
}

$appProcess = $null
$secondProcess = $null
$windowHandle = [IntPtr]::Zero

Invoke-ClipFlowDesktopTest -Run {
    if (Get-Process ClipFlow -ErrorAction SilentlyContinue) {
        throw 'A ClipFlow instance is already running. Release smoke requires its own application instance.'
    }
    New-Item -ItemType Directory -Path $reportRoot | Out-Null
    $lifecycleLog = Join-Path $env:LOCALAPPDATA 'ClipFlow/lifecycle-errors.log'
    $lifecycleBytesBefore = if (Test-Path -LiteralPath $lifecycleLog -PathType Leaf) { (Get-Item -LiteralPath $lifecycleLog).Length } else { 0 }
    try {
        $appProcess = Start-Process -FilePath $exePath -PassThru

        for ($attempt = 0; $attempt -lt 80; $attempt++) {
            Start-Sleep -Milliseconds 100
            $appProcess.Refresh()

            if ($appProcess.HasExited) {
                throw 'Release app exited during startup.'
            }

            $windowHandle = $appProcess.MainWindowHandle

            if ($windowHandle -ne [IntPtr]::Zero -and
                [ClipFlowReleaseSmoke]::IsWindowVisible($windowHandle) -and
                [ClipFlowReleaseSmoke]::HasIcon($windowHandle)) {
                break
            }
        }

        Assert-Smoke (
            $windowHandle -ne [IntPtr]::Zero -and
            [ClipFlowReleaseSmoke]::IsWindowVisible($windowHandle) -and
            ![ClipFlowReleaseSmoke]::IsHungAppWindow($windowHandle)
        ) 'Release window starts visible and responds'

        Assert-Smoke ([ClipFlowReleaseSmoke]::HasIcon($windowHandle)) 'Release tray icon registered in Shell'
        $lifecycleBytesAfter = if (Test-Path -LiteralPath $lifecycleLog -PathType Leaf) { (Get-Item -LiteralPath $lifecycleLog).Length } else { 0 }
        Assert-Smoke ($lifecycleBytesAfter -le $lifecycleBytesBefore) 'Release startup logged no lifecycle errors'

        if (![ClipFlowReleaseSmoke]::PostToFixture($appProcess.Id, $windowHandle, 0x10, [UIntPtr]::Zero)) {
            throw 'Could not send WM_CLOSE to the test window.'
        }

        for (
            $attempt = 0;
            $attempt -lt 30 -and [ClipFlowReleaseSmoke]::IsWindowVisible($windowHandle);
            $attempt++
        ) {
            Start-Sleep -Milliseconds 100
        }

        Assert-Smoke (
            !$appProcess.HasExited -and
            ![ClipFlowReleaseSmoke]::IsWindowVisible($windowHandle)
        ) 'System close hides Release window and keeps process running'

        $secondProcess = Start-Process -FilePath $exePath -PassThru -WindowStyle Hidden

        Wait-ClipFlowFixture $secondProcess 10000 'Second Release launch'
        $report.Add('PASS: Second Release launch redirects activation and exits cleanly')

        for (
            $attempt = 0;
            $attempt -lt 30 -and ![ClipFlowReleaseSmoke]::IsWindowVisible($windowHandle);
            $attempt++
        ) {
            Start-Sleep -Milliseconds 100
        }

        Assert-Smoke (
            [ClipFlowReleaseSmoke]::IsWindowVisible($windowHandle)
        ) 'Existing Release instance restores after relaunch'

        if (![ClipFlowReleaseSmoke]::PostToFixture($appProcess.Id, $windowHandle, 0x111, [UIntPtr]::new(0xCF02))) {
            throw 'Could not send the exit command to the test window.'
        }

        Assert-Smoke (
            $appProcess.WaitForExit(10000) -and
            $appProcess.ExitCode -eq 0
        ) 'Native tray Exit command terminates Release process with code 0'

        Assert-Smoke (![ClipFlowReleaseSmoke]::HasIcon($windowHandle)) 'Exit removes tray icon from Shell'

        $report.Add('SUCCESS')
    } catch {
        $report.Add("FAIL: $_")
        throw
    } finally {
        try {
            Stop-ClipFlowFixture $secondProcess
        } finally {
            try {
                if ($appProcess -and !$appProcess.HasExited -and $windowHandle -ne [IntPtr]::Zero) {
                    if ([ClipFlowReleaseSmoke]::PostToFixture($appProcess.Id, $windowHandle, 0x111, [UIntPtr]::new(0xCF02))) {
                        $null = $appProcess.WaitForExit(2000)
                    }
                }
                Stop-ClipFlowFixture $appProcess
            } finally {
                $report | Set-Content -LiteralPath (Join-Path $reportRoot 'release-smoke-results.txt') -Encoding utf8
                $report
                Write-Output "Release smoke report: $reportRoot"
            }
        }
    }
}
