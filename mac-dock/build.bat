@echo off
rem Builds MacDock and deploys it to %LOCALAPPDATA%\MacDock (see bi.ps1). For a build without deploying, run build.ps1.
powershell -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0bi.ps1"
pause
