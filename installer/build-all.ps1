# Builds MacDock.exe from the current source (NO deploy, the running dock is untouched), then the installer.
# -DockOnly stops after MacDock.exe (CI signs it before the installer is built around it).
param([switch]$DockOnly)
$ErrorActionPreference='Continue'
$root = (Resolve-Path "$PSScriptRoot\..").Path; $md = "$root\mac-dock"; $w=$env:WINDIR; $g="$w\Microsoft.NET\assembly\GAC_MSIL"
$new = "$md\scratch\out-setup\MacDock.exe"; New-Item -ItemType Directory -Force (Split-Path $new) | Out-Null; Remove-Item -LiteralPath $new -ea 0
$csc = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe"; $det = '/deterministic+', '/langversion:5'
$vsw = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $csc) -and (Test-Path $vsw)) { $found = & $vsw -latest -products * -find 'MSBuild\**\Roslyn\csc.exe' | Select-Object -First 1; if ($found) { $csc = $found } }
if (-not (Test-Path $csc)) { $csc = "$w\Microsoft.NET\Framework64\v4.0.30319\csc.exe"; $det = @() }
$f = "$w\Microsoft.NET\Framework64\v4.0.30319"; $m = "$w\System32\WinMetadata"
$winrt = "/r:$f\System.Runtime.dll", "/r:$f\System.Runtime.InteropServices.WindowsRuntime.dll", '/r:System.Numerics.dll', '/r:System.Net.Http.dll', "/r:$g\System.Numerics.Vectors\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Numerics.Vectors.dll", "/r:$m\Windows.Foundation.winmd", "/r:$m\Windows.UI.winmd", "/r:$m\Windows.Graphics.winmd", "/r:$m\Windows.Media.winmd", "/r:$m\Windows.Storage.winmd", "/r:$m\Windows.Devices.winmd", "/r:$m\Windows.ApplicationModel.winmd", "/r:$m\Windows.Management.winmd", "/r:$m\Windows.Networking.winmd", "/r:$m\Windows.System.winmd"
Push-Location $md
& $csc /nologo @det @winrt /target:winexe /optimize+ /win32icon:macdock.ico /win32manifest:app.manifest /unsafe /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Data.dll /r:Microsoft.VisualBasic.dll /r:System.Web.Extensions.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Management.dll /r:System.Security.dll /r:System.Xaml.dll "/r:$w\Microsoft.NET\assembly\GAC_64\PresentationCore\v4.0_4.0.0.0__31bf3856ad364e35\PresentationCore.dll" "/r:pf=$g\PresentationFramework\v4.0_4.0.0.0__31bf3856ad364e35\PresentationFramework.dll" "/r:$g\System.Speech\v4.0_4.0.0.0__31bf3856ad364e35\System.Speech.dll" "/r:$g\WindowsBase\v4.0_4.0.0.0__31bf3856ad364e35\WindowsBase.dll" "/r:$g\UIAutomationClient\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationClient.dll" "/r:$g\UIAutomationTypes\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationTypes.dll" /resource:localsend.png,localsend.png /resource:aerial_catalog.txt,aerial_catalog.txt /resource:emoji\NotoColorEmoji.ttf,emoji.ttf /resource:emoji\emoji-test.txt,emoji.txt /resource:emoji\LICENSE-NotoColorEmoji.txt,emoji-license.txt /resource:memoji\memoji.zip,memoji.zip /resource:memoji\LICENSE-Tapback-Memojis.txt,memoji-license.txt /out:$new *.cs | Select-String "error"
Pop-Location
if (-not (Test-Path -LiteralPath $new)) { "ABORTED: dock build failed"; return }
if ($DockOnly) { & "$md\check-icon.ps1" $new; "dock built -> $new"; return }
& "$PSScriptRoot\build-setup.ps1" -Exe $new
