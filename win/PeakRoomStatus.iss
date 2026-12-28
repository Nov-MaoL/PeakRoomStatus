#define AppName "PeakRoomStatus"
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "publish"
#endif

[Setup]
AppId={{B7E8E2B4-4F3F-4E2A-9C3B-1C9A7E5D2F10}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppName}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=Output
OutputBaseFilename=PeakRoomStatus-Setup-{#AppVersion}
SetupIconFile=app.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\PeakRoomStatus.exe

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop icon"; GroupDescription: "Additional icons:"; Flags: checkedonce

[Files]
Source: "{#SourceDir}\PeakRoomStatus.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\steam_appid.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\wwwroot\*"; DestDir: "{app}\wwwroot"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\PeakRoomStatus.exe"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\PeakRoomStatus.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\PeakRoomStatus.exe"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  RC: Integer;
begin
  if CurStep = ssPostInstall then
    Exec('netsh', 'http add urlacl url=http://localhost:18080/ user=Everyone', '', SW_HIDE, ewWaitUntilTerminated, RC);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  RC: Integer;
begin
  if CurUninstallStep = usUninstall then
    Exec('netsh', 'http delete urlacl url=http://localhost:18080/', '', SW_HIDE, ewWaitUntilTerminated, RC);
end;
