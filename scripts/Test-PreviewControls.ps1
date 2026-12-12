param([string]$Executable)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ClipFlow.TestSupport.ps1')
$repo = Split-Path $PSScriptRoot -Parent
$data = Join-Path $repo ('artifacts/preview-controls-' + [guid]::NewGuid().ToString('N'))
if (!$Executable) {
    $build = Join-Path $data 'build'
    & (Join-Path $PSScriptRoot 'Build.ps1') -OutputDirectory $build
    $Executable = Join-Path $build 'ClipFlow.exe'
}
Invoke-ClipFlowFixture ([IO.Path]::GetFullPath($Executable)) 'preview-controls' $data 'preview-controls-results.txt' 45000
Invoke-ClipFlowFixture ([IO.Path]::GetFullPath($Executable)) 'close-without-tray' (Join-Path $data 'close-without-tray') 'close-without-tray-results.txt' 45000
