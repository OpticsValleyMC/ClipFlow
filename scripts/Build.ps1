param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [ValidateSet('x64', 'x86', 'ARM64')]
    [string]$Platform = 'x64',
    [switch]$Run,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'

$repoPath = Split-Path $PSScriptRoot -Parent
$projectPath = Join-Path $repoPath 'ClipFlow\ClipFlow\ClipFlow.csproj'
$env:MSBuildEnableWorkloadResolver = 'false'

$buildArguments = @(
    'build',
    $projectPath,
    '-c',
    $Configuration,
    "-p:Platform=$Platform",
    '-p:WindowsPackageType=None'
)

if ($OutputDirectory) {
    $OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
    $buildArguments += "-p:OutputPath=$($OutputDirectory.TrimEnd('\','/'))/"
}

dotnet @buildArguments

if ($LASTEXITCODE -ne 0) {
    throw 'ClipFlow build failed.'
}

if ($Run) {
    $runtimeName = if ($Platform -eq 'ARM64') {
        'win-arm64'
    } else {
        'win-' + $Platform
    }

    [xml]$project = Get-Content -LiteralPath $projectPath
    $framework = $project.Project.SelectSingleNode('PropertyGroup/TargetFramework').InnerText
    $exePath = Join-Path $repoPath "ClipFlow/ClipFlow/bin/$Platform/$Configuration/$framework/$runtimeName/ClipFlow.exe"

    if ($OutputDirectory) {
        $exePath = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) 'ClipFlow.exe'
    }

    # Explicit -Run asks to show the interactive application.
    Start-Process -FilePath $exePath
}
