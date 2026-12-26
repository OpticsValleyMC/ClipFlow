param(
    [string]$Executable
)

$ErrorActionPreference = 'Stop'

$repoPath = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'ReleaseFiles.ps1')
$assetPath = Join-Path $repoPath 'ClipFlow/ClipFlow/Assets'
$report = [Collections.Generic.List[string]]::new()

function Assert-Brand([bool]$condition, [string]$message) {
    if (!$condition) {
        throw $message
    }

    $report.Add('PASS: ' + $message)
}

Add-Type -AssemblyName System.Drawing

if (!$Executable) {
    [xml]$project = Get-Content -LiteralPath (Join-Path $repoPath 'ClipFlow/ClipFlow/ClipFlow.csproj')
    $framework = $project.Project.SelectSingleNode('PropertyGroup/TargetFramework').InnerText
    $candidates = @(
        "ClipFlow/ClipFlow/bin/x64/Release/$framework/win-x64/ClipFlow.exe"
        'artifacts/ci-release/ClipFlow.exe'
    )
    $Executable = $candidates | ForEach-Object {
        Get-Item -LiteralPath (Join-Path $repoPath $_) -ErrorAction SilentlyContinue
    } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1 -ExpandProperty FullName
    if (!$Executable) {
        throw 'Run ./scripts/Build.ps1 -Configuration Release first or supply -Executable.'
    }
}

$exePath = if ([IO.Path]::IsPathRooted($Executable)) { $Executable } else { Join-Path $repoPath $Executable }
Write-Output "Checking executable: $exePath"
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($exePath)
[xml]$props = Get-Content -LiteralPath (Join-Path $repoPath 'ClipFlow/Directory.Build.props')
$expectedVersion=[string]$props.Project.PropertyGroup.FileVersion

Assert-Brand (
    $version.FileVersion -eq $expectedVersion -and
    $version.ProductVersion -eq $expectedVersion
) "Executable file/product version is exactly $expectedVersion"

Assert-Brand (
    $version.CompanyName -eq 'OpticsValley' -and
    $version.ProductName -eq 'ClipFlow'
) 'Executable author/company is OpticsValley and product is ClipFlow'

Assert-Brand (
    $props.Project.PropertyGroup.Authors -eq 'OpticsValley' -and
    $props.Project.PropertyGroup.AssemblyVersion -eq $expectedVersion
) 'Project author and assembly version configured centrally'

[xml]$manifest = Get-Content -LiteralPath (Join-Path $repoPath 'ClipFlow/ClipFlow/Package.appxmanifest')

Assert-Brand (
    $manifest.Package.Identity.Version -eq $expectedVersion -and
    $manifest.Package.Properties.PublisherDisplayName -eq 'OpticsValley'
) 'Package manifest version and publisher display name match'

$master = [Drawing.Bitmap]::new((Join-Path $assetPath 'ClipFlow.master.png'))

try {
    Assert-Brand (
        $master.Width -eq $master.Height -and
        $master.Width -ge 1024 -and
        $master.GetPixel(0, 0).A -eq 0 -and
        $master.GetPixel([int]($master.Width / 2), [int]($master.Height / 2)).A -eq 0
    ) 'ImageGen master has square high-resolution canvas and transparent exterior/interior'
} finally {
    $master.Dispose()
}

$count = 0

foreach ($scale in 100, 125, 150, 200, 250, 300, 400) {
    foreach ($pair in @(
        @('Square44x44Logo', 44, 44),
        @('Square71x71Logo', 71, 71),
        @('Square150x150Logo', 150, 150),
        @('Square310x310Logo', 310, 310),
        @('StoreLogo', 50, 50),
        @('Wide310x150Logo', 310, 150),
        @('SplashScreen', 620, 300)
    )) {
        $imageFile = Join-Path $assetPath ($pair[0] + '.scale-' + $scale + '.png')
        $bitmap = [Drawing.Bitmap]::new($imageFile)

        try {
            $expectedWidth = [int][Math]::Round($pair[1] * $scale / 100, [MidpointRounding]::AwayFromZero)
            $expectedHeight = [int][Math]::Round($pair[2] * $scale / 100, [MidpointRounding]::AwayFromZero)

            if (
                $bitmap.Width -ne $expectedWidth -or
                $bitmap.Height -ne $expectedHeight -or
                $bitmap.GetPixel(0, 0).A -ne 0
            ) {
                throw "Invalid dimensions/transparency: $imageFile"
            }

            $count++
        } finally {
            $bitmap.Dispose()
        }
    }
}

Assert-Brand ($count -eq 49) '49 package PNG assets have correct 100-400% dimensions and alpha'

$targetCount = 0

foreach ($size in 16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 128, 256) {
    foreach ($suffix in '', '_altform-unplated', '_altform-lightunplated') {
        $bitmap = [Drawing.Bitmap]::new((Join-Path $assetPath "Square44x44Logo.targetsize-$size$suffix.png"))

        try {
            if (
                $bitmap.Width -ne $size -or
                $bitmap.Height -ne $size -or
                $bitmap.GetPixel(0, 0).A -ne 0
            ) {
                throw 'Invalid taskbar target-size asset'
            }

            $targetCount++
        } finally {
            $bitmap.Dispose()
        }
    }
}

Assert-Brand ($targetCount -eq 45) '45 exact-size default/dark/light taskbar variants match and preserve alpha'

$bytes = [IO.File]::ReadAllBytes((Join-Path $assetPath 'ClipFlow.ico'))

Assert-Brand (
    [BitConverter]::ToUInt16($bytes, 2) -eq 1 -and
    [BitConverter]::ToUInt16($bytes, 4) -eq 15
) 'ICO contains 15 resolutions from 16 to 256 pixels'

$ico = [Drawing.Icon]::new((Join-Path $assetPath 'ClipFlow.ico'), 32, 32)

try {
    Assert-Brand ($ico.Width -eq 32 -and $ico.Height -eq 32) 'Windows decodes the multi-size ICO'
} finally {
    $ico.Dispose()
}

$releaseDir = Split-Path $exePath -Parent
Assert-ClipFlowReleaseFiles $releaseDir
Assert-Brand (Test-Path -LiteralPath (Join-Path $releaseDir 'Assets/ClipFlow.ico') -PathType Leaf) 'Release output bundles Assets/ClipFlow.ico'
Assert-Brand (
    !(Test-Path -LiteralPath (Join-Path $releaseDir 'Assets/ClipFlow.master.png')) -and
    @(Get-ChildItem -LiteralPath (Join-Path $releaseDir 'Assets') -File -Filter 'ClipFlow.reference*.png' -ErrorAction SilentlyContinue).Count -eq 0
) 'Release output excludes design master and reference PNGs'
foreach ($assembly in 'ClipFlow.dll', 'ClipFlow.Core.dll') {
    $assemblyInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $releaseDir $assembly))
    Assert-Brand (
        $assemblyInfo.FileVersion -eq $expectedVersion -and
        $assemblyInfo.ProductVersion -eq $expectedVersion
    ) "Release assembly version matches ($expectedVersion): $assembly"
}
$report.Add('PASS: Release assemblies and all bundled license texts match the source distribution')
$report.Add('SUCCESS')
$reportDirectory = Join-Path $repoPath ('artifacts/brand-check-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $reportDirectory | Out-Null
$report | Set-Content -LiteralPath (Join-Path $reportDirectory 'brand-results.txt') -Encoding utf8
$report
Write-Output "Brand validation report: $reportDirectory/brand-results.txt"
