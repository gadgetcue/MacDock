@echo off
rem Removes MacDock: stops it, restores the taskbar, removes the sign-in entry, the shortcut and the install folder.
set "DEST=%LOCALAPPDATA%\MacDock"
rem The 5-minute task of older versions, if still there (it would restart the dock).
schtasks /Delete /TN MacDockGuard /F >nul 2>&1
rem The logon task that "Open MacDock at login" adds.
schtasks /Delete /TN MacDockLogon /F >nul 2>&1
for %%E in ("%DEST%\bin\MacDock.exe" "%DEST%\MacDock.exe") do if exist %%E ( %%E --quit & timeout /t 4 /nobreak >nul & %%E /restore )
rem Only if it did not quit when asked.
taskkill /f /im MacDock.exe >nul 2>&1
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v MacDock /f >nul 2>&1
del "%APPDATA%\Microsoft\Windows\Start Menu\Programs\MacDock.lnk" >nul 2>&1
rem Downloaded Siri models are never removed: any left in the install folder move out first.
if exist "%DEST%\ai" (
    robocopy "%DEST%\ai" "%LOCALAPPDATA%\MacDockModels" /E /MOVE /XC /XN /XO >nul
    if errorlevel 8 goto keepfail
)
rem Settings and captures that older versions kept in the install folder are copied out, never over newer files.
if not exist "%APPDATA%\MacDock" mkdir "%APPDATA%\MacDock"
for %%F in (dock iconmap docksize fanstyle foldercolors itemnames launchpad-categories launchpad-folders launchpad-order launchpad-pins launchpad-sort) do (
    for %%D in ("%DEST%" "%DEST%\bin") do if exist "%%~D\%%F.txt" if not exist "%APPDATA%\MacDock\%%F.txt" (
        copy "%%~D\%%F.txt" "%APPDATA%\MacDock\" >nul || goto keepfail
    )
)
for %%D in ("%DEST%" "%DEST%\bin") do (
    call :keep "%%~D\online-wallpapers" "%APPDATA%\MacDock\online-wallpapers" || goto keepfail
    call :keep "%%~D\Recordings" "%USERPROFILE%\Videos\MacDock Recordings" || goto keepfail
    call :keep "%%~D\Screenshots" "%USERPROFILE%\Pictures\MacDock Screenshots" || goto keepfail
)
start "" cmd /c "timeout /t 2 >nul & rmdir /s /q "%DEST%""
echo MacDock removed. Your pins and settings remain in %APPDATA%\MacDock, and downloaded Siri models in %LOCALAPPDATA%\MacDockModels (delete those folders to remove them).
pause
exit /b 0
:keepfail
echo MacDock files were left in place: your files or Siri models in "%DEST%" could not be copied out.
pause
exit /b 1
:keep
if not exist "%~1" exit /b 0
robocopy "%~1" "%~2" /E /XC /XN /XO >nul
if errorlevel 8 exit /b 1
exit /b 0
