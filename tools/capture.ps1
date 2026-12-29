# Render only the synthetic WPF test fixture. No access to the desktop or user settings.
param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts\screenshots'))
$ErrorActionPreference = 'Stop'
$previous = $env:KEMONO_CAPTURE_DIR
Push-Location (Join-Path $PSScriptRoot '..')
try {
    $env:KEMONO_CAPTURE_DIR = [IO.Path]::GetFullPath($OutputDirectory)
    dotnet test tests/KemonoDownloader.Tests -c Release --filter 'FullyQualifiedName~WpfLoadsBothWindows'
    if ($LASTEXITCODE -ne 0) { throw 'WPF rendering test failed.' }
    Get-ChildItem -LiteralPath $env:KEMONO_CAPTURE_DIR -Filter '*.png'
}
finally {
    $env:KEMONO_CAPTURE_DIR = $previous
    Pop-Location
}
