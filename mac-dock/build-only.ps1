$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $g = "$env:WINDIR\Microsoft.NET\assembly\GAC_MSIL"
    $refs = @('System.Windows.Forms.dll','System.Drawing.dll','System.Data.dll','Microsoft.VisualBasic.dll','System.Web.Extensions.dll','System.IO.Compression.dll','System.IO.Compression.FileSystem.dll','System.Management.dll')
    $refs += @('WindowsBase','UIAutomationClient','UIAutomationTypes') | ForEach-Object { "$g\$_\v4.0_4.0.0.0__31bf3856ad364e35\$_.dll" }
    $flags = @('/nologo','/target:winexe','/optimize+','/win32icon:macdock.ico','/win32manifest:app.manifest','/unsafe','/resource:localsend.png,localsend.png','/out:MacDock.new.exe')
    $flags += $refs | ForEach-Object { "/r:$_" }
    & "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" @flags @(Get-ChildItem *.cs | ForEach-Object FullName)
    if ($LASTEXITCODE -ne 0) { throw 'C# compilation failed' }
    & "$PSScriptRoot\check-icon.ps1" "$PSScriptRoot\MacDock.new.exe"
    if ($LASTEXITCODE -ne 0) { throw 'Executable icon validation failed' }
} finally { Pop-Location }
