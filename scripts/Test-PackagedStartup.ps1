param(
    [string]$WorkDirectory,
    [switch]$AllowDesktopInteraction,
    [switch]$AllowClipboardOverwrite,
    [switch]$CaptureDesktopScreenshots
)

$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'ClipFlow.TestSupport.ps1')
Assert-ClipFlowDesktopOptIn -Allowed:$AllowDesktopInteraction
$repoPath=Split-Path $PSScriptRoot -Parent
$testName='OpticsValley.ClipFlow.StartupAcceptance'
if(Get-AppxPackage -Name $testName){throw 'An acceptance package with this identity already exists; inspect/remove it before testing.'}
$testPath=if($WorkDirectory){[IO.Path]::GetFullPath($WorkDirectory)}else{[IO.Path]::GetFullPath((Join-Path $repoPath ('artifacts/startup-package-'+[Guid]::NewGuid().ToString('N'))))}
New-Item -ItemType Directory -Path $testPath -Force | Out-Null
[xml]$manifest=Get-Content -LiteralPath (Join-Path $repoPath 'ClipFlow/ClipFlow/Package.appxmanifest') -Encoding utf8
$manifest.Package.Identity.Name=$testName
$manifest.Package.Identity.Publisher='CN=OpticsValley'
$manifest.Package.Properties.DisplayName='ClipFlow Startup Acceptance'
$manifestPath=Join-Path $testPath 'Package.Acceptance.appxmanifest'
$manifest.Save($manifestPath)
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$msbuild=& $vswhere -latest -products '*' -requires Microsoft.Component.MSBuild -find 'MSBuild/**/Bin/MSBuild.exe' | Select-Object -First 1
if(!$msbuild){throw 'Visual Studio MSBuild is required.'}
$buildPath=Join-Path $testPath 'build'
$previousResolver = $env:MSBuildEnableWorkloadResolver
try {
    $env:MSBuildEnableWorkloadResolver='false'
    & $msbuild (Join-Path $repoPath 'ClipFlow/ClipFlow/ClipFlow.csproj') /restore /t:Build /nologo /v:minimal /p:Configuration=Debug /p:Platform=x64 /p:RuntimeIdentifier=win-x64 /p:WindowsPackageType=MSIX /p:GenerateAppxPackageOnBuild=true /p:AppxPackageSigningEnabled=false /p:AppxSymbolPackageEnabled=false /p:AppxBundle=Never /p:UapAppxPackageBuildMode=SideloadOnly "/p:StoreManifestPath=$manifestPath" "/p:OutputPath=$buildPath/" "/p:AppxPackageDir=$testPath/packages/"
    if($LASTEXITCODE -ne 0){throw 'Acceptance package build failed.'}
} finally {
    $env:MSBuildEnableWorkloadResolver = $previousResolver
}
$appxManifest=Join-Path $buildPath 'AppX/AppxManifest.xml'
if(!(Test-Path -LiteralPath $appxManifest)){$appxManifest=Join-Path $buildPath 'AppxManifest.xml'}
if(!(Test-Path -LiteralPath $appxManifest)){throw 'Acceptance AppX layout not found.'}
$packageDirectory = [IO.Path]::GetFullPath((Split-Path $appxManifest -Parent))
if (!('ClipFlowPackageActivation' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class ClipFlowPackageActivation {
    [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")] private class Manager { }
    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IManager {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string id,[MarshalAs(UnmanagedType.LPWStr)] string args,uint options,out uint process);
    }
    public static uint Launch(string id,string args) {
        var manager=(IManager)new Manager();
        try { uint process; Marshal.ThrowExceptionForHR(manager.ActivateApplication(id,args,0,out process)); return process; }
        finally { Marshal.FinalReleaseComObject(manager); }
    }
}
'@
}
function Start-Acceptance([string]$mode,[string]$root){
    $payload=@{Mode=$mode;Root=$root;CaptureDesktopScreenshots=[bool]$CaptureDesktopScreenshots}|ConvertTo-Json -Compress
    $arguments='--clipflow-test='+[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($payload))
    $launchedId=[ClipFlowPackageActivation]::Launch($aumid,$arguments)
    $process = [Diagnostics.Process]::GetProcessById($launchedId)
    try {
        # Keep an OS handle from activation through exit, even if the fixture exits before the wait.
        $null = $process.Handle
        return $process
    } catch {
        $process.Dispose()
        throw
    }
}
Invoke-ClipFlowDesktopTest -UsesClipboard -AllowClipboardOverwrite:$AllowClipboardOverwrite `
    -CaptureDesktopScreenshots:$CaptureDesktopScreenshots -Run {
    if (Get-AppxPackage -Name $testName) { throw 'An acceptance package with this identity already exists.' }
    try {
        Add-AppxPackage -Register $appxManifest
        $package = Get-AppxPackage -Name $testName
        if (!$package -or $package.InstallLocation -ne $packageDirectory) { throw 'The registered package is not the test build.' }
        $aumid = $package.PackageFamilyName + '!App'
        $failures = [Collections.Generic.List[string]]::new()
        foreach ($mode in @('startup-check', 'background-check')) {
            $root = Join-Path (Split-Path $packageDirectory -Parent) ('fixture-' + $mode)
            $fixture = $null
            try {
                $fixture = Start-Acceptance $mode $root
                if ($mode -eq 'startup-check') {
                    Wait-ClipFlowFixture $fixture 45000 "Native StartupTask acceptance (reports in $root)"
                    Assert-ClipFlowNoFixtureErrors $root
                    Assert-ClipFlowTestReport (Join-Path $root 'startup-results.txt')
                } else {
                    Wait-ClipFlowFixture $fixture 20000 "Background startup acceptance (reports in $root)"
                    Assert-ClipFlowNoFixtureErrors $root
                    Assert-ClipFlowTestReport (Join-Path $root 'background-startup-results.txt')
                }
            } catch {
                $failures.Add("$($mode): $($_.Exception.Message)")
            } finally {
                Stop-ClipFlowFixture $fixture
            }
        }
        Write-Output "Native startup reports: $testPath"
        if ($failures.Count -gt 0) { throw ($failures -join [Environment]::NewLine) }
    } finally {
        $registered = Get-AppxPackage -Name $testName | Where-Object { $_.Name -eq $testName -and $_.InstallLocation -eq $packageDirectory }
        if ($registered) {
            $registered | Remove-AppxPackage
            if (Get-AppxPackage -Name $testName | Where-Object { $_.InstallLocation -eq $packageDirectory }) { throw 'Acceptance package cleanup failed.' }
        }
    }
}
