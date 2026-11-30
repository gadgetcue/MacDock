$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$out = Join-Path $root 'scratch\shell-worker-tests.exe'
& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:exe /r:System.Windows.Forms.dll "/out:$out" (Join-Path $PSScriptRoot 'ShellWorkerTests.cs') (Join-Path $root 'mac-dock\ShellWorker.cs')
if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
& $out
if ($LASTEXITCODE -ne 0) { throw 'Shell worker regression failed' }
