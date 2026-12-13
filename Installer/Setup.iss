#define AppName "iSCSI-Bridge-Win"
[Setup]
AppId={{38A40C29-FCF8-49DD-B048-D6D18DD9A762}
AppName={#AppName}
AppVersion=0.1c-dev
DefaultDirName={autopf}\iSCSI-Bridge-Win
DefaultGroupName={#AppName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=iSCSI-Bridge-Win-Setup-x64
SetupIconFile=..\Assets\iSCSI-Bridge-Win.ico
UninstallDisplayIcon={app}\iSCSI-Bridge-Win.exe
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no
UsePreviousAppDir=yes
UsePreviousGroup=no
[Files]
Source: "Service-Lifecycle.ps1"; Flags: dontcopy noencryption
Source: "Service-Lifecycle.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "iSCSI-Bridge-Win-Tray"; ValueData: """{app}\Tray\iSCSI-Bridge-Win-Tray.exe"""; Flags: uninsdeletevalue
[Icons]
Name: "{group}\iSCSI-Bridge-Win tray"; Filename: "{app}\Tray\iSCSI-Bridge-Win-Tray.exe"
Name: "{group}\Manage device mappings"; Filename: "{app}\Tray\iSCSI-Bridge-Win-Tray.exe"; Parameters: "--manage"
Name: "{group}\Network and firewall settings"; Filename: "{app}\Tray\iSCSI-Bridge-Win-Tray.exe"; Parameters: "--network"
Name: "{group}\Configure and list targets"; Filename: "powershell.exe"; Parameters: "-NoExit -ExecutionPolicy Bypass -File ""{app}\Manage.ps1"""; IconFilename: "{app}\iSCSI-Bridge-Win.exe"
[Run]
Filename: "{app}\Tray\iSCSI-Bridge-Win-Tray.exe"; Description: "Start iSCSI-Bridge-Win tray"; Flags: postinstall nowait runasoriginaluser skipifsilent
[Code]
var
  Prepared, CopyStarted: Boolean;

function Lifecycle(Mode, ScriptPath: String): String;
var
  Code: Integer;
  Args, ErrorPath: String;
  ErrorLines: TArrayOfString;
begin
  Result := '';
  ErrorPath := ExpandConstant('{tmp}\iscsi-installer-error.txt');
  DeleteFile(ErrorPath);
  Args := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
    ScriptPath + '" -Mode ' + Mode + ' -InstallDir "' +
    ExpandConstant('{app}') + '" -StateDir "' + ExpandConstant('{tmp}') + '"';
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    Args, '', SW_HIDE, ewWaitUntilTerminated, Code) then
    Result := 'Could not start the service lifecycle helper.'
  else if Code <> 0 then
  begin
    Result := 'Service lifecycle operation failed (exit ' + IntToStr(Code) + ').';
    if LoadStringsFromFile(ErrorPath, ErrorLines) then
      if GetArrayLength(ErrorLines) > 0 then
        Result := Result + #13#10 + ErrorLines[0];
  end;
  if Result <> '' then Log(Mode + ': ' + Result);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if Prepared then Exit;
  if (RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\IscsiTargets') or
      RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\iSCSI-Bridge-Win')) and
     not WizardSilent then
  begin
    if MsgBox('Setup will upgrade the existing iSCSI-Bridge-Win service in place.' + #13#10 +
      'Unmount LTFS and other filesystems, finish device I/O, and disconnect all initiators before continuing.' + #13#10 +
      'Configuration and device mappings will be retained. Continue?',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then
    begin
      Result := 'Upgrade canceled before stopping the existing service.';
      Exit;
    end;
  end;
  if not FileExists(ExpandConstant('{tmp}\Service-Lifecycle.ps1')) then
    ExtractTemporaryFile('Service-Lifecycle.ps1');
  Result := Lifecycle('Prepare', ExpandConstant('{tmp}\Service-Lifecycle.ps1'));
  if Result = '' then Prepared := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ErrorText: String;
begin
  if CurStep = ssInstall then CopyStarted := True;
  if CurStep = ssPostInstall then
  begin
    ErrorText := Lifecycle('Install', ExpandConstant('{tmp}\Service-Lifecycle.ps1'));
    if ErrorText <> '' then
      RaiseException('Files were installed, but service configuration/start failed. Settings were retained. Rerun Setup after correcting the problem.' + #13#10 + ErrorText);
  end;
end;

procedure DeinitializeSetup;
var
  ErrorText: String;
begin
  { Never start a potentially partially replaced executable after a copy failure. }
  if not CopyStarted and FileExists(ExpandConstant('{tmp}\iscsi-upgrade-state.json')) then
  begin
    ErrorText := Lifecycle('Resume', ExpandConstant('{tmp}\Service-Lifecycle.ps1'));
    if ErrorText <> '' then Log('Could not resume original service: ' + ErrorText);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ErrorText: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    ErrorText := Lifecycle('Uninstall', ExpandConstant('{app}\Service-Lifecycle.ps1'));
    if ErrorText <> '' then
      RaiseException('Cannot safely uninstall the service. ' + ErrorText);
  end;
end;
