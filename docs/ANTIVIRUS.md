# Antivirus / SmartScreen notes

MacDock is open source and unsigned, so Windows may warn on first run ("More info" > "Run anyway").
What we do to look and behave like normal software:

- Per-user install, no admin, no UAC prompt (`asInvoker` manifest). Files go to `%LOCALAPPDATA%\MacDock`.
- Real exe metadata (company, description, product, version) and an icon in every build.
- Start at sign-in is opt-in (setup question or Settings toggle; silent and zip installs leave it off). Only then does MacDock add one per-user Run entry (Task Manager > Startup apps) and one per-user logon task, `MacDockLogon`, so the dock starts before Windows works through its slow Run queue. The task runs only at your sign-in, never repeats, and needs no admin rights. Turning the setting off removes both.
- Updates: the installer is downloaded to `%LOCALAPPDATA%\MacDockUpdates` (a folder only MacDock writes to), its SHA-256 and Authenticode signature are checked, and it runs only when you click Yes. Once releases are signed, `Updater.Publisher` pins the publisher and an installer signed by anyone else is refused. The dock never replaces its own exe.
- `install.log` in the install folder lists every file, registry and task change.
- Uninstall from Settings > Apps (or `Setup.exe /uninstall`); it removes the task, registry entries and folder without `cmd`/`timeout` tricks.
- No DLL injection, no remote threads, no packed or encrypted code. No PowerShell embedded in installers.
- `SHA256SUMS.txt` is written next to each build so downloads can be verified.

Still needed from the owner (cannot be done in code):
1. Sign the exes: obtain a certificate, Azure Trusted Signing or SignPath, set the variables listed at the top of `installer\sign.ps1`, and rebuild.
2. Submit each release as a false positive: https://www.microsoft.com/wdsi/filesubmission (sign in, "Software developer", upload the exe).
3. Optionally exclude `%LOCALAPPDATA%\MacDock` locally in Windows Security > Exclusions.
