$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $env:TEMP ('macdock-responsiveness-' + [guid]::NewGuid() + '.exe')
try {
    $sources = @('UiMetadata.cs', 'UiStallWatch.cs', 'ConfigStore.cs', 'IconWorker.cs') | ForEach-Object { Join-Path $root "mac-dock\$_" }
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$out" (Join-Path $PSScriptRoot 'ResponsivenessTests.cs') @sources
    if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
    & $out
    if ($LASTEXITCODE -ne 0) { throw 'Responsiveness tests failed' }
} finally { Remove-Item -LiteralPath $out -ErrorAction SilentlyContinue }
