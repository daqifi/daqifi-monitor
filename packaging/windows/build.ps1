# Builds the installer for Windows with Inno Setup 6. The result is in out\.
# SIGN_WITH signs the program, the installer and the uninstaller. It holds the parameters of "signtool sign",
# with no spaces in a path. Without it nothing is signed.
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..\..')
$version = ([xml](Get-Content src\Daqifi.Monitor\Daqifi.Monitor.csproj)).Project.PropertyGroup.Version
if (Test-Path out\windows) { Remove-Item out\windows -Recurse }
dotnet publish src\Daqifi.Monitor -c Release -r win-x64 --self-contained -p:DebugType=none -o out\windows
if ($LASTEXITCODE -ne 0) { exit 1 }

$sign = @()
if ($env:SIGN_WITH) {
    $signtool = Get-Item "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" |
        Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1
    if (-not $signtool) { throw 'signtool.exe is not there. It comes with the Windows SDK.' }
    & $signtool sign (-split $env:SIGN_WITH) out\windows\Daqifi.Monitor.exe out\windows\Daqifi.Monitor.dll
    if ($LASTEXITCODE -ne 0) { exit 1 }
    # Inno Setup puts a quote for $q, and the file for $f.
    $sign = '/DSign', ('/Ssign=$q' + $signtool + '$q sign ' + $env:SIGN_WITH + ' $f')
}
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /Qp "/DVersion=$version" @sign packaging\windows\monitor.iss
exit $LASTEXITCODE
