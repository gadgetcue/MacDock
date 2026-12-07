# Builds MacDock.exe from the current source. Build only: nothing is deployed, installed or started.
# Every other script (bi.ps1, installer\build-all.ps1, CI) calls this one, so the compiler flags live in one place.
#
#   build.ps1                       -> out\MacDock.exe (release)
#   build.ps1 -Out <path>           -> a different output path
#   build.ps1 -SelfTest             -> also compiles the *Test.cs / *Bench.cs screenshot and benchmark tools (--*-shot, --*-bench)
#   build.ps1 -Tests                -> out\tests\MacDock.Tests.exe: the app sources plus ..\tests\*.cs, run headless
#
# Exit code 0 on success, 1 on a compile error or a missing icon.
param(
    [string]$Out,
    [switch]$SelfTest,
    [switch]$Tests
)
$ErrorActionPreference = 'Stop'
$src = $PSScriptRoot
$root = (Resolve-Path "$src\..").Path
$w = $env:WINDIR; $g = "$w\Microsoft.NET\assembly\GAC_MSIL"

# Roslyn (VS Build Tools or Visual Studio) gives deterministic output; the .NET Framework csc is the fallback.
$csc = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe"
$vsw = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $csc) -and (Test-Path $vsw)) { $found = & $vsw -latest -products * -find 'MSBuild\**\Roslyn\csc.exe' | Select-Object -First 1; if ($found) { $csc = $found } }
$det = @('/deterministic+', '/langversion:5')
if (-not (Test-Path $csc)) { $csc = "$w\Microsoft.NET\Framework64\v4.0.30319\csc.exe"; $det = @() }

$f = "$w\Microsoft.NET\Framework64\v4.0.30319"; $m = "$w\System32\WinMetadata"
$refs = @(
    "/r:$f\System.Runtime.dll", "/r:$f\System.Runtime.InteropServices.WindowsRuntime.dll", '/r:System.Numerics.dll', '/r:System.Net.Http.dll',
    "/r:$g\System.Numerics.Vectors\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Numerics.Vectors.dll",
    "/r:$m\Windows.Foundation.winmd", "/r:$m\Windows.UI.winmd", "/r:$m\Windows.Graphics.winmd", "/r:$m\Windows.Media.winmd",
    "/r:$m\Windows.Storage.winmd", "/r:$m\Windows.Devices.winmd", "/r:$m\Windows.ApplicationModel.winmd",
    "/r:$m\Windows.Management.winmd", "/r:$m\Windows.Networking.winmd", "/r:$m\Windows.System.winmd",
    '/r:System.Windows.Forms.dll', '/r:System.Drawing.dll', '/r:System.Data.dll', '/r:Microsoft.VisualBasic.dll', '/r:System.Web.Extensions.dll',
    '/r:System.IO.Compression.dll', '/r:System.IO.Compression.FileSystem.dll', '/r:System.Management.dll', '/r:System.Security.dll', '/r:System.Xaml.dll',
    "/r:$w\Microsoft.NET\assembly\GAC_64\PresentationCore\v4.0_4.0.0.0__31bf3856ad364e35\PresentationCore.dll",
    "/r:pf=$g\PresentationFramework\v4.0_4.0.0.0__31bf3856ad364e35\PresentationFramework.dll",
    "/r:$g\System.Speech\v4.0_4.0.0.0__31bf3856ad364e35\System.Speech.dll",
    "/r:$g\WindowsBase\v4.0_4.0.0.0__31bf3856ad364e35\WindowsBase.dll",
    "/r:$g\UIAutomationClient\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationClient.dll",
    "/r:$g\UIAutomationTypes\v4.0_4.0.0.0__31bf3856ad364e35\UIAutomationTypes.dll"
)
$res = @(
    '/resource:localsend.png,localsend.png', '/resource:aerial_catalog.txt,aerial_catalog.txt',
    '/resource:emoji\NotoColorEmoji.ttf,emoji.ttf', '/resource:emoji\emoji-test.txt,emoji.txt', '/resource:emoji\LICENSE-NotoColorEmoji.txt,emoji-license.txt',
    '/resource:memoji\memoji.zip,memoji.zip', '/resource:memoji\LICENSE-Tapback-Memojis.txt,memoji-license.txt'
)

# Self-test and benchmark tools are compiled only on request, so release builds don't carry them.
$selfTestFiles = Get-ChildItem "$src\*.cs" | Where-Object { $_.Name -match '(Test|Bench)\.cs$' }
$files = Get-ChildItem "$src\*.cs" | Where-Object { $SelfTest -or $Tests -or ($selfTestFiles.Name -notcontains $_.Name) } | ForEach-Object { $_.Name }
$defines = @()
if ($SelfTest -or $Tests) { $defines += 'SELFTEST' }

if ($Tests) {
    if (-not $Out) { $Out = "$root\out\tests\MacDock.Tests.exe" }
    $defines += 'TESTS'
    $files += Get-ChildItem "$root\tests\*.cs" | ForEach-Object { $_.FullName }
    $kind = @('/target:exe', '/main:MacDock.Tests.TestMain')
} else {
    if (-not $Out) { $Out = "$root\out\MacDock.exe" }
    $kind = @('/target:winexe')
}
$Out = [IO.Path]::GetFullPath($Out)
New-Item -ItemType Directory -Force (Split-Path $Out) | Out-Null
Remove-Item -LiteralPath $Out -ErrorAction SilentlyContinue
$def = @(); if ($defines.Count) { $def = @('/define:' + ($defines -join ';')) }

Push-Location $src
try {
    $log = & $csc /nologo @det @def @kind /optimize+ /win32icon:macdock.ico /win32manifest:app.manifest /unsafe @refs @res "/out:$Out" @files 2>&1
} finally { Pop-Location }
$errors = $log | Where-Object { "$_" -match ': error ' }
if ($errors -or -not (Test-Path -LiteralPath $Out)) {
    $errors | Select-Object -First 50 | ForEach-Object { "$_" }
    "BUILD FAILED: $Out"
    exit 1
}
& "$src\check-icon.ps1" $Out
if ($LASTEXITCODE -ne 0) { Remove-Item -LiteralPath $Out; exit 1 }
"built $Out"
exit 0
