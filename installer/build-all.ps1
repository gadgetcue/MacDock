# Builds MacDock.exe from the current source (NO deploy, the running dock is untouched), then the installer.
$ErrorActionPreference = 'Continue'
$new = (Resolve-Path "$PSScriptRoot\..").Path + "\mac-dock\scratch\out-setup\MacDock.exe"
& "$PSScriptRoot\..\mac-dock\build.ps1" -Out $new
if ($LASTEXITCODE -ne 0) { "ABORTED: dock build failed"; return }
& "$PSScriptRoot\build-setup.ps1" -Exe $new
