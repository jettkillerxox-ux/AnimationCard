; Instalador de AnimaCard para Windows 10 / 11 (x64)
; Compilar con: iscc /DAppVersion=0.0.1-beta /DSourceDir=..\dist\AnimaCard installer\AnimaCard.iss

#ifndef AppVersion
  #define AppVersion "0.0.1-beta"
#endif

#ifndef SourceDir
  #define SourceDir "..\dist\AnimaCard"
#endif

[Setup]
AppId={{8E7B4F2C-9D31-4B6A-A8C2-5F1A7E2D9B01}
AppName=AnimaCard
AppVersion={#AppVersion}
AppVerName=AnimaCard {#AppVersion}
AppPublisher=AnimaCard
AppPublisherURL=https://github.com/chamberkillerxox-bit/AnimaCard
AppSupportURL=https://github.com/chamberkillerxox-bit/AnimaCard/issues
DefaultDirName={localappdata}\Programs\AnimaCard
DefaultGroupName=AnimaCard
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\dist\release
OutputBaseFilename=AnimaCard-v{#AppVersion}-win-x64-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
UninstallDisplayIcon={app}\AnimaCard.Studio.exe

[Languages]
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Iniciar AnimaCard automáticamente con Windows"; GroupDescription: "Inicio automático:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\AnimaCard"; Filename: "{app}\AnimaCard.Studio.exe"
Name: "{group}\Desinstalar AnimaCard"; Filename: "{uninstallexe}"
Name: "{autodesktop}\AnimaCard"; Filename: "{app}\AnimaCard.Studio.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "AnimaCard"; ValueData: """{app}\AnimaCard.Engine.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\AnimaCard.Studio.exe"; Description: "Abrir AnimaCard ahora"; Flags: nowait postinstall skipifsilent

[Code]
procedure CloseRunningAnimaCard();
var
  ResultCode: Integer;
begin
  Exec('taskkill.exe', '/F /IM AnimaCard.Studio.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec('taskkill.exe', '/F /IM AnimaCard.Engine.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  CloseRunningAnimaCard();
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  CloseRunningAnimaCard();
  Result := True;
end;
