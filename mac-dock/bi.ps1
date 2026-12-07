# Builds MacDock (build.ps1) and deploys it to the live install (deploy-live.ps1). Paths are relative to this script.
#   bi.ps1 [backup path for the old exe] [-SelfTest]
# -SelfTest deploys a build with the test hooks (click.trigger, island.trigger, --*-shot switches) compiled in.
param([string]$Backup, [switch]$SelfTest)
$ErrorActionPreference = 'Continue'
$new = "$PSScriptRoot\scratch\out\MacDock.exe"
& "$PSScriptRoot\build.ps1" -Out $new -SelfTest:$SelfTest
if ($LASTEXITCODE -ne 0) { "ABORTED: build failed"; return }
if ($env:MACDOCK_PFX -or $env:MACDOCK_CERT_THUMBPRINT -or $env:MACDOCK_AZURE_DLIB -or $env:SIGNPATH_API_TOKEN) { try { & "$PSScriptRoot\..\installer\sign.ps1" $new } catch { "ABORTED: $_"; return } }
# Single install: %LOCALAPPDATA%\MacDock\MacDock.exe (never a bin subfolder).
& "$PSScriptRoot\deploy-live.ps1" -Source $new -Backup "$Backup"
