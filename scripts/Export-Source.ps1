$ErrorActionPreference = 'Stop'

$repoPath = Split-Path $PSScriptRoot -Parent
$workPath = Join-Path $repoPath ('artifacts/source-export-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $workPath -Force | Out-Null

# A throwaway Git directory evaluates .gitignore without initializing/changing this checkout.
git init --quiet $workPath

if ($LASTEXITCODE -ne 0) {
    throw 'Git is required to export source using .gitignore.'
}

$gitPath = Join-Path $workPath '.git'
$files = @(git -c core.quotePath=false "--git-dir=$gitPath" "--work-tree=$repoPath" ls-files --others --exclude-standard)

if ($LASTEXITCODE -ne 0 -or $files.Count -eq 0) {
    throw 'Could not enumerate distributable source.'
}

# Reject sensitive input before creating even a partial archive. Never print a matched value.
foreach ($file in $files) {
    $sourcePath = Join-Path $repoPath $file
    if ($file -match '(?i)(^|/)(bin|obj|artifacts|\.git|\.vs|AppPackages|StoreIdentity\.json|Package\.StoreAssociation\.xml)(/|$)|\.(db(-wal|-shm)?|sqlite3?|pfx|p12|key|pem|cer|der|crt|snk|user|binlog|log(\.old)?)$' -or
        (Get-Item -LiteralPath $sourcePath -Force).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected private/build file or link: $file"
    }
    if ($file -match '^ClipFlow/ClipFlow/Assets/[^/]+\.(png|ico)$') { continue }
    $content = Get-Content -LiteralPath $sourcePath -Raw -Encoding utf8
    if ($content -cmatch '-----BEGIN (?:[A-Z0-9 ]*PRIVATE KEY|CERTIFICATE)-----|(?:gh[pousr]_|github_pat_|sk-(?:proj-)?|AKIA)[A-Za-z0-9_-]{16,}' -or
        $content -match '(?i)\b(?:api[_-]?key|access[_-]?token|refresh[_-]?token|client[_-]?secret|password|token)\b["'']?\s*[:=]\s*["''][^"''\r\n]{8,}["'']|\bBearer\s+[a-z0-9._~-]{16,}|PackageCertificateThumbprint>\s*[0-9a-f]{40}') {
        throw "Possible embedded credential in $file. Review before exporting."
    }
}

[xml]$versionProps=Get-Content -LiteralPath (Join-Path $repoPath 'ClipFlow/Directory.Build.props')
$archivePath = Join-Path $workPath ("ClipFlow-$($versionProps.Project.PropertyGroup.FileVersion)-source.zip")

Add-Type -AssemblyName System.IO.Compression.FileSystem

$archive = [IO.Compression.ZipFile]::Open($archivePath, [IO.Compression.ZipArchiveMode]::Create)

try {
    foreach ($file in $files) {
        $sourcePath = Join-Path $repoPath $file

        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive,
            $sourcePath,
            $file.Replace('\', '/'),
            [IO.Compression.CompressionLevel]::Optimal
        ) | Out-Null
    }
} finally {
    $archive.Dispose()
}

$files | Set-Content -LiteralPath (Join-Path $workPath 'source-files.txt') -Encoding utf8

Write-Output "Source archive: $archivePath"
Write-Output "Files: $($files.Count); SHA256: $((Get-FileHash -LiteralPath $archivePath -Algorithm SHA256).Hash)"
