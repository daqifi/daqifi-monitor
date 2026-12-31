# Builds the installer for Windows with Inno Setup 6. The result is in out\.
$ErrorActionPreference = 'Stop'
Set-Location (Join-Path $PSScriptRoot '..\..')
$version = ([xml](Get-Content src\Daqifi.Monitor\Daqifi.Monitor.csproj)).Project.PropertyGroup.Version
if (Test-Path out\windows) { Remove-Item out\windows -Recurse }
dotnet publish src\Daqifi.Monitor -c Release -r win-x64 --self-contained -p:DebugType=none -o out\windows
if ($LASTEXITCODE -ne 0) { exit 1 }
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" /Qp "/DVersion=$version" packaging\windows\monitor.iss
exit $LASTEXITCODE
