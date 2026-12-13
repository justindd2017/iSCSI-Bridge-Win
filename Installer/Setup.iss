#define AppName "iSCSI Targets Service"
[Setup]
AppId={{38A40C29-FCF8-49DD-B048-D6D18DD9A762}
AppName={#AppName}
AppVersion=0.1b-dev
DefaultDirName={autopf}\IscsiTargets
DefaultGroupName={#AppName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
OutputDir=..\dist
OutputBaseFilename=IscsiTargets-Setup-x64
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
[Dirs]
Name: "{commonappdata}\IscsiTargets"
[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "IscsiTargetsTray"; ValueData: """{app}\Tray\IscsiTargetsTray.exe"""; Flags: uninsdeletevalue
[Icons]
Name: "{group}\iSCSI Bridge tray"; Filename: "{app}\Tray\IscsiTargetsTray.exe"
Name: "{group}\Manage device mappings"; Filename: "{app}\Tray\IscsiTargetsTray.exe"; Parameters: "--manage"
Name: "{group}\Network and firewall settings"; Filename: "{app}\Tray\IscsiTargetsTray.exe"; Parameters: "--network"
Name: "{group}\Configure and list targets"; Filename: "powershell.exe"; Parameters: "-NoExit -ExecutionPolicy Bypass -File ""{app}\Manage.ps1"""
[Run]
Filename: "{sys}\icacls.exe"; Parameters: """{commonappdata}\IscsiTargets"" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F"; Flags: runhidden; StatusMsg: "Securing configuration..."
Filename: "{app}\IscsiTargets.exe"; Parameters: "--init"; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "create IscsiTargets binPath= ""\""{app}\IscsiTargets.exe\"""" start= delayed-auto DisplayName= ""iSCSI Targets Service"""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "description IscsiTargets ""Exports eligible local SCSI and SAS devices over iSCSI."""; Flags: runhidden
Filename: "{sys}\sc.exe"; Parameters: "start IscsiTargets"; Flags: runhidden
Filename: "{app}\Tray\IscsiTargetsTray.exe"; Description: "Start iSCSI Bridge tray"; Flags: postinstall nowait runasoriginaluser skipifsilent
[UninstallRun]
Filename: "{app}\IscsiTargets.exe"; Parameters: "--remove-firewall"; Flags: runhidden; RunOnceId: "RemoveManagedFirewall"
Filename: "{sys}\sc.exe"; Parameters: "stop IscsiTargets"; Flags: runhidden; RunOnceId: "StopService"
Filename: "{sys}\sc.exe"; Parameters: "delete IscsiTargets"; Flags: runhidden; RunOnceId: "DeleteService"
[Code]
function InitializeSetup(): Boolean;
var Code: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'query IscsiTargets', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := Code <> 0;
  if not Result then MsgBox('Uninstall the existing service before installing this version. Configuration is retained.', mbError, MB_OK);
end;
