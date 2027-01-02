param(
    [string]$ManifestPath,
    [string]$ExpectedVersion
)

$ErrorActionPreference = 'Stop'

$repoPath = Split-Path $PSScriptRoot -Parent
. (Join-Path $PSScriptRoot 'ReleaseFiles.ps1')

if (!$ManifestPath) {
    $ManifestPath = Join-Path $repoPath 'ClipFlow/ClipFlow/Package.appxmanifest'
}

[xml]$manifest = Get-Content -LiteralPath $ManifestPath -Encoding utf8
[xml]$version = Get-Content -LiteralPath (Join-Path $repoPath 'ClipFlow/Directory.Build.props')

$ns = [Xml.XmlNamespaceManager]::new($manifest.NameTable)
$ns.AddNamespace('p', $manifest.DocumentElement.NamespaceURI)
$ns.AddNamespace('uap', 'http://schemas.microsoft.com/appx/manifest/uap/windows10')

function Assert-Release([bool]$value, [string]$message) {
    if (!$value) {
        throw $message
    }

    Write-Output ('PASS: ' + $message)
}

$identity = $manifest.Package.Identity

if ($identity.Publisher -eq 'CN=OpticsValley') {
    $expectedName = 'OpticsValley.ClipFlow-'
    $expectedPublisher = 'CN=OpticsValley'
    $expectedDisplayName = 'ClipFlow'
    $expectedPublisherDisplayName = 'OpticsValley'
    Write-Output 'NOTE: Local-development publisher; Build-Store.ps1 generates a separate Partner Center manifest.'
} else {
    $storeIdentityPath = Join-Path $PSScriptRoot 'StoreIdentity.json'
    if (!(Test-Path -LiteralPath $storeIdentityPath -PathType Leaf)) {
        throw 'StoreIdentity.json is required to validate a Partner Center manifest.'
    }
    $storeIdentity = Get-Content -LiteralPath $storeIdentityPath -Raw -Encoding utf8 | ConvertFrom-Json
    $expectedName = $storeIdentity.Name
    $expectedPublisher = $storeIdentity.Publisher
    $expectedDisplayName = $storeIdentity.DisplayName
    $expectedPublisherDisplayName = $storeIdentity.PublisherDisplayName
}

Assert-Release (
    $identity.Name -eq $expectedName -and $identity.Publisher -eq $expectedPublisher
) 'Identity is the configured local-development or Store identity'

Assert-Release (
    $identity.Version -match '^\d+\.\d+\.\d+\.0$' -and
    $version.Project.PropertyGroup.Version -eq $identity.Version -and
    $version.Project.PropertyGroup.FileVersion -eq $identity.Version -and
    $version.Project.PropertyGroup.AssemblyVersion -eq $identity.Version -and
    $version.Project.PropertyGroup.InformationalVersion -eq $identity.Version
) "Manifest and binary version agree: $($identity.Version)"

[xml]$native = Get-Content -LiteralPath (Join-Path $repoPath 'ClipFlow/ClipFlow/app.manifest')
Assert-Release ($native.assembly.assemblyIdentity.version -eq $identity.Version) 'Native manifest version matches the package'
$execLevels = @($native.GetElementsByTagName('requestedExecutionLevel'))
Assert-Release (
    $execLevels.Count -eq 1 -and
    $execLevels[0].level -eq 'asInvoker' -and
    $execLevels[0].uiAccess -eq 'false'
) 'Native manifest requests asInvoker with uiAccess=false (no elevation)'
$licenses = Get-ClipFlowLicenses
Assert-Release ($licenses.Count -gt 0) "Verified license inventory ($($licenses.Count) files)"

if ($ExpectedVersion) {
    Assert-Release ($identity.Version -eq $ExpectedVersion) "Manifest and build version match target version: $ExpectedVersion"
}

foreach ($doc in 'README.md', 'PRIVACY.md', 'docs/STORE-RELEASE.md', 'docs/VALIDATION.md') {
    $docText = Get-Content -LiteralPath (Join-Path $repoPath $doc) -Raw -Encoding utf8
    $versions = @([regex]::Matches($docText, '(?<![\d.])\d+\.\d+\.\d+\.\d+(?![\d.])') |
        ForEach-Object Value | Where-Object { $_ -notlike '10.0.*' } | Sort-Object -Unique)
    Assert-Release ($versions.Count -eq 1 -and $versions[0] -eq $identity.Version) "Release document matches version $($identity.Version): $doc"
}

$visual = $manifest.SelectSingleNode('//uap:VisualElements', $ns)

Assert-Release (
    $manifest.Package.Properties.DisplayName -ceq $expectedDisplayName -and
    $visual.DisplayName -ceq $expectedDisplayName -and
    $manifest.Package.Properties.PublisherDisplayName -ceq $expectedPublisherDisplayName
) "Package and application display names match configuration: $expectedDisplayName"

$family = @($manifest.Package.Dependencies.TargetDeviceFamily)

Assert-Release (
    $family.Count -eq 1 -and
    $family[0].Name -eq 'Windows.Desktop' -and
    $family[0].MinVersion -eq '10.0.19041.0'
) 'Windows 10 desktop minimum is build 19041'

$startup=@($manifest.GetElementsByTagName('StartupTask','http://schemas.microsoft.com/appx/manifest/desktop/windows10'))
Assert-Release ($startup.Count -eq 1 -and $startup[0].TaskId -eq 'ClipFlowStartup' -and $startup[0].Enabled -eq 'false' -and $startup[0].ParentNode.Executable -eq 'ClipFlow.exe') 'StartupTask uses the packaged executable, defaults off and remains Windows-managed'

$capabilities = @($manifest.Package.Capabilities.ChildNodes | Where-Object NodeType -eq Element)

Assert-Release (
    $capabilities.Count -eq 1 -and
    $capabilities[0].Name -eq 'runFullTrust'
) 'Only runFullTrust is declared; no network, elevation or extended background capabilities'

$assetNames = @(
    [string]$manifest.Package.Properties.Logo,
    [string]$visual.Square150x150Logo,
    [string]$visual.Square44x44Logo,
    [string]$visual.DefaultTile.Wide310x150Logo,
    [string]$visual.DefaultTile.Square71x71Logo,
    [string]$visual.DefaultTile.Square310x310Logo,
    [string]$visual.SplashScreen.Image
)
$appPath = Join-Path $repoPath 'ClipFlow/ClipFlow'

foreach ($asset in $assetNames) {
    Assert-Release (![string]::IsNullOrWhiteSpace($asset)) 'Manifest asset attribute is non-empty'
    $directory = Join-Path $appPath (Split-Path $asset)
    $stem = [IO.Path]::GetFileNameWithoutExtension($asset)
    $exists = (Test-Path -LiteralPath (Join-Path $appPath $asset) -PathType Leaf) -or
        @(Get-ChildItem -LiteralPath $directory -File -Filter "$stem.scale-*.png").Count -gt 0

    Assert-Release $exists "Manifest asset exists (base or qualified scale): $asset"
}

$scanRoots = @((Join-Path $repoPath 'ClipFlow'), (Join-Path $repoPath 'scripts'))
$workflowRoot = Join-Path $repoPath '.github/workflows'
if (Test-Path -LiteralPath $workflowRoot) { $scanRoots += $workflowRoot }
$sourceFiles = Get-ChildItem -LiteralPath $scanRoots -Recurse -File |
    Where-Object {
        $_.Extension -in '.cs', '.xaml', '.csproj', '.props', '.targets', '.pubxml', '.ps1', '.json', '.resx', '.appxmanifest', '.manifest', '.yml', '.yaml' -and
        $_.FullName -notmatch '[\\/](bin|obj|\.vs)[\\/]'
    }

$absolutePaths = @($sourceFiles | Select-String -Pattern '(?i)(?<![a-z0-9_])[A-Z]:[\\/]')
Assert-Release ($absolutePaths.Count -eq 0) 'Source and build scripts contain no hardcoded drive-qualified local paths'

$runtimeFiles = @(
    $sourceFiles | Where-Object {
        $_.Extension -in '.cs', '.xaml' -and
        $_.FullName -notmatch '[\\/]ClipFlow[\\/]Diagnostics[\\/]|[\\/]ClipFlow\.Tests[\\/]'
    }
)

$network = @(
    $runtimeFiles | Select-String -Pattern '\b(HttpClient|HttpMessageInvoker|HttpRequestMessage|SocketsHttpHandler|WebClient|HttpWebRequest|TcpClient|UdpClient|Socket|WebSocket|ClientWebSocket|StreamSocket|DatagramSocket|MessageWebSocket|StreamWebSocket|BackgroundDownloader|BackgroundUploader|WebView2|CoreWebView2)\b|\bSystem\.Net\b|\bWindows\.(Networking|Web\.Http)\b|\b(WinHttp|WinInet|InternetOpen|HttpSendRequest|URLDownloadToFile|WSAStartup|ws2_32|urlmon|dnsapi)\b'
)
Assert-Release ($network.Count -eq 0) 'Runtime source scan found no networking/upload clients (not a packet-capture claim)'

$resxFiles = 'Strings.resx', 'Strings.en-US.resx', 'Strings.zh-TW.resx'
$resxKeys = @{}
$resxProblems = [Collections.Generic.List[string]]::new()
foreach ($resxFile in $resxFiles) {
    $resxPath = Join-Path $repoPath "ClipFlow/ClipFlow.Core/$resxFile"
    [xml]$resx = Get-Content -LiteralPath $resxPath -Raw -Encoding utf8
    $dataNodes = @($resx.SelectNodes('/root/data'))
    $names = [Collections.Generic.List[string]]::new()
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($node in $dataNodes) {
        $name = $node.GetAttribute('name')
        if ([string]::IsNullOrWhiteSpace($name)) {
            $resxProblems.Add("${resxFile}: <data> element has missing or empty name")
            continue
        }
        if (!$seen.Add($name)) {
            $resxProblems.Add("${resxFile}: duplicate key '$name'")
        }
        $valueNode = $node.SelectSingleNode('value')
        if ($null -eq $valueNode -or [string]::IsNullOrWhiteSpace($valueNode.InnerText)) {
            $resxProblems.Add("${resxFile}: missing or empty <value> for key '$name'")
        }
        $names.Add($name)
    }
    $resxKeys[$resxFile] = @($names | Sort-Object -CaseSensitive -Unique)
}
$baseKeys = $resxKeys['Strings.resx']
if ($baseKeys.Count -eq 0) {
    $resxProblems.Add('Strings.resx: no <data> keys found')
} else {
    foreach ($localeFile in 'Strings.en-US.resx', 'Strings.zh-TW.resx') {
        $localeKeys = $resxKeys[$localeFile]
        if ($localeKeys.Count -eq 0) {
            $resxProblems.Add("${localeFile}: no <data> keys found")
            continue
        }
        $diffs = @(Compare-Object -ReferenceObject $baseKeys -DifferenceObject $localeKeys -CaseSensitive)
        foreach ($diff in $diffs) {
            $side = if ($diff.SideIndicator -eq '<=') { 'missing' } else { 'extra' }
            $resxProblems.Add("${localeFile} ($side): $($diff.InputObject)")
        }
    }
}
$resxMessage = if ($resxProblems.Count -eq 0) {
    "Three-locale resource key sets match with no duplicates or empty values ($($baseKeys.Count) keys)"
} else {
    "Three-locale resource validation failed: $($resxProblems -join '; ')"
}
Assert-Release ($baseKeys.Count -gt 0 -and $resxProblems.Count -eq 0) $resxMessage

foreach ($file in 'LICENSE', 'PRIVACY.md', 'CONTRIBUTING.md', '.gitignore') {
    Assert-Release (Test-Path -LiteralPath (Join-Path $repoPath $file)) "Open-source/release document present: $file"
}
