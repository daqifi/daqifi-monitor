; Builds the installer for Windows, after packaging/windows/build.ps1 has put the program into out\windows.
; It makes a service, so the monitor also runs when nobody has logged in after a restart.
#define App "DAQiFi Monitor"
#define Service "DAQiFiMonitor"
#define Data "{commonappdata}\DAQiFi Monitor"

[Setup]
; Never change this: it is how Windows finds the installed version.
AppId={{6E0D0F8B-1C1B-4B52-9B0C-3A6C1D3A7E51}
AppName={#App}
AppVersion={#Version}
AppPublisher=DAQiFi
AppPublisherURL=https://github.com/daqifi/daqifi-monitor
DefaultDirName={autopf}\{#App}
DefaultGroupName={#App}
DisableProgramGroupPage=yes
DisableDirPage=yes
LicenseFile=..\..\LICENSE
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
PrivilegesRequired=admin
OutputDir=..\..\out
OutputBaseFilename=DAQiFi-Monitor-{#Version}-windows
SetupIconFile=monitor.ico
UninstallDisplayIcon={app}\monitor.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no

[InstallDelete]
; Files that a newer version no longer has.
Type: filesandordirs; Name: "{app}\program"

[Files]
Source: "..\..\out\windows\*"; DestDir: "{app}\program"; Flags: recursesubdirs ignoreversion
Source: "daqifi-monitor.cmd"; DestDir: "{app}"; Flags: ignoreversion
Source: "service.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "monitor.ico"; DestDir: "{app}"; Flags: ignoreversion

[INI]
Filename: "{app}\DAQiFi Monitor.url"; Section: "InternetShortcut"; Key: "URL"; String: "http://localhost:8787"

[Icons]
Name: "{group}\{#App}"; Filename: "{app}\DAQiFi Monitor.url"; IconFilename: "{app}\monitor.ico"
Name: "{autodesktop}\{#App}"; Filename: "{app}\DAQiFi Monitor.url"; IconFilename: "{app}\monitor.ico"; Tasks: desktop

[Tasks]
Name: desktop; Description: "Put an icon on the desktop"

[Run]
Filename: "{app}\DAQiFi Monitor.url"; Description: "Open DAQiFi Monitor"; Flags: postinstall shellexec skipifsilent nowait; Check: IsRunning

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\service.ps1"" remove"; Flags: runhidden; RunOnceId: "service"

[UninstallDelete]
Type: files; Name: "{app}\DAQiFi Monitor.url"

[Messages]
FinishedLabel=[name] runs now, and starts with the computer. Its page is at http://localhost:8787

[Code]
const
  NotRunning = 'DAQiFi Monitor is installed, but does not run. Does another program use port 8787? The reason is in the Event Viewer, under Windows Logs, Application.';

var
  HasFailed: Boolean;

function IsRunning: Boolean;
begin
  Result := not HasFailed;
end;

function Service(Action, Script: String): Integer;
begin
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -File "' + Script + '" ' + Action,
    '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
end;

{ The files of a running service can't be replaced. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  ExtractTemporaryFile('service.ps1');
  case Service('stop', ExpandConstant('{tmp}\service.ps1')) of
    0: Result := '';
    2: Result := 'The folder ' + ExpandConstant('{#Data}') + ' is there already, but it or something in it is not as an installation of DAQiFi Monitor leaves it.'
      + ' Nothing was changed. Give the folder another name and keep it, because it can hold your recordings and settings. Then start this installer again.'
      + ' The guide "Get started" says how to copy them back.';
  else
    Result := 'The running DAQiFi Monitor could not be stopped. Restart the computer and try again.';
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    if Service('install', ExpandConstant('{app}\service.ps1')) <> 0 then
    begin
      HasFailed := True;
      SuppressibleMsgBox(NotRunning, mbError, MB_OK, IDOK);
    end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and HasFailed then
    WizardForm.FinishedLabel.Caption := NotRunning;
end;

{ For an installation without windows, which nobody watches. }
function GetCustomSetupExitCode: Integer;
begin
  if HasFailed then
    Result := 1
  else
    Result := 0;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    SuppressibleMsgBox('The recordings and settings are still in ' + ExpandConstant('{#Data}') + '.', mbInformation, MB_OK, IDOK);
end;
