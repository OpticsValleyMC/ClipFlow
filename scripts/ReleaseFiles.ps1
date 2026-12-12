function Get-ClipFlowLicenses {
    $root = Split-Path $PSScriptRoot -Parent
    $files = @{
        'ClipFlow-MIT.txt' = Join-Path $root 'LICENSE'
        'THIRD_PARTY_NOTICES.md' = Join-Path $root 'THIRD_PARTY_NOTICES.md'
    }
    $notices = Get-Content -LiteralPath $files['THIRD_PARTY_NOTICES.md'] -Raw -Encoding utf8
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root 'licenses') -File -Filter '*.txt') {
        $files.Add($file.Name, $file.FullName)
    }
    $required = @('WebView2-LICENSE.txt', 'WebView2-NOTICE.txt', 'WindowsAppSDK-NOTICE.txt')
    $required += [regex]::Matches($notices, '[\w.]+-[\w.-]+\.txt\b') | ForEach-Object Value
    foreach ($name in $required) {
        if (!$files.ContainsKey($name) -or (Get-Item -LiteralPath $files[$name]).Length -eq 0) {
            throw "Missing or empty license: $name"
        }
    }
    return $files
}

function Assert-ClipFlowReleaseFiles([string]$Directory) {
    $files = Get-ClipFlowLicenses
    foreach ($name in $files.Keys) {
        $destination = Join-Path $Directory "Licenses/$name"
        if (!(Test-Path -LiteralPath $destination -PathType Leaf) -or
            (Get-FileHash -LiteralPath $destination).Hash -ne (Get-FileHash -LiteralPath $files[$name]).Hash) {
            throw "Missing or stale bundled license: $name"
        }
    }
    foreach ($name in 'ClipFlow.dll', 'ClipFlow.Core.dll') {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $Directory $name))
        $text = [Text.Encoding]::ASCII.GetString($bytes)
        if ($text.Contains('ClipFlow.Diagnostics') -or $text -match '(?s)RSDS.{20}[A-Za-z]:[\\/]') {
            throw "Debug marker or local PDB path in $name"
        }
    }
}
