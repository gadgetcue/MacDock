# Contributing

- Open an issue before large changes.
- Source is in `mac-dock/` (C#, WinForms). `mac-dock\build.ps1` builds `out\MacDock.exe` without installing anything. `mac-dock\build.bat` (through `bi.ps1`) builds and deploys it to your live install. `mac-dock\MacDock.csproj` opens the project in Visual Studio, Rider or VS Code.
- Tests: run `mac-dock\build.ps1 -Tests`, then `out\tests\MacDock.Tests.exe`. Add tests in `tests\` as a `[Test]` method in namespace `MacDock.Tests`. CI runs the build and the tests on every pull request.
- Screenshot and benchmark tools (`*Test.cs`, `*Bench.cs`, the `--*-shot` switches) are only in builds made with `build.ps1 -SelfTest`.
- Keep the code C# 5 compatible, so it still builds with the compiler that ships with Windows.
- Keep changes small and focused, and say how you tested them on Windows 11.
- `mac-dock\check-icon.ps1` must pass for any build you publish.
- Do not commit executables, logs, secrets or personal data (including your own dock and Launchpad lists).
- Security issues: see [SECURITY.md](SECURITY.md).
