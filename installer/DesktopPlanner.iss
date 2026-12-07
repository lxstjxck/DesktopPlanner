#ifndef AppVersion
  #error AppVersion must be supplied by Build-Installer.ps1
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif

[Setup]
AppId={{22D96EC1-E9A3-4B38-A60E-FB562BC5DF38}
AppName=DesktopPlanner
AppVersion={#AppVersion}
AppPublisher=DesktopPlanner
DefaultDirName={localappdata}\Programs\DesktopPlanner
DefaultGroupName=DesktopPlanner
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
WizardStyle=modern dynamic
SetupIconFile=..\src\DesktopPlanner.App\Assets\DesktopPlanner.ico
UninstallDisplayIcon={app}\DesktopPlanner.App.exe
OutputDir=..\artifacts\installer
OutputBaseFilename=DesktopPlanner-Setup-{#AppVersion}-win-x64
Compression=lzma2
SolidCompression=yes
AppMutex=Local\DesktopPlanner.Foundation
SetupMutex=Local\DesktopPlanner.Setup
CloseApplications=no
RestartApplications=no
UsePreviousAppDir=yes
UsePreviousTasks=yes
; Replace the log from 1.0.2, which contains a recursive deletion of user data.
UninstallLogMode=overwrite
VersionInfoVersion={#AppVersion}

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
russian.DesktopShortcut=Создать ярлык на рабочем столе
russian.StartWithWindows=Запускать DesktopPlanner вместе с Windows
russian.LaunchPlanner=Запустить DesktopPlanner (значок появится в трее)
russian.KeepInstallDir=Чтобы безопасно заменить прежний деинсталлятор, установите обновление в текущую папку DesktopPlanner: %1
english.DesktopShortcut=Create a desktop shortcut
english.StartWithWindows=Start DesktopPlanner with Windows
english.LaunchPlanner=Launch DesktopPlanner (appears in the system tray)
english.KeepInstallDir=To safely replace the previous uninstaller, install the update in the current DesktopPlanner folder: %1

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopShortcut}"; Flags: unchecked
Name: "startup"; Description: "{cm:StartWithWindows}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\DesktopPlanner.App.exe"; DestDir: "{app}"; Flags: ignoreversion

[InstallDelete]
; Remove files from the previous multi-file publish only when upgrading that layout.
Type: files; Name: "{app}\*.dll"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\cs"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\de"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\es"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\fr"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\it"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\ja"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\ko"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\pl"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\pt-BR"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\ru"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\tr"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\zh-Hans"; Check: IsLegacyInstall
Type: filesandordirs; Name: "{app}\zh-Hant"; Check: IsLegacyInstall
Type: files; Name: "{app}\createdump.exe"; Check: IsLegacyInstall
Type: files; Name: "{app}\DesktopPlanner.App.runtimeconfig.json"; Check: IsLegacyInstall
Type: files; Name: "{app}\DesktopPlanner.App.deps.json"; Check: IsLegacyInstall

[Icons]
Name: "{userprograms}\DesktopPlanner"; Filename: "{app}\DesktopPlanner.App.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\DesktopPlanner"; Filename: "{app}\DesktopPlanner.App.exe"; WorkingDir: "{app}"; Tasks: desktopicon; Check: IsManualSetup

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DesktopPlanner"; ValueData: """{app}\DesktopPlanner.App.exe"""; Tasks: startup; Check: IsManualSetup

[Run]
Filename: "{app}\DesktopPlanner.App.exe"; Description: "{cm:LaunchPlanner}"; Flags: nowait postinstall skipifsilent

[Code]
const RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{22D96EC1-E9A3-4B38-A60E-FB562BC5DF38}_is1';

function IsManualSetup: Boolean;
begin
  Result := ExpandConstant('{param:DESKTOPPLANNERUPDATE|0}') <> '1';
end;

function IsLegacyInstall: Boolean;
begin
  Result := FileExists(ExpandConstant('{app}\DesktopPlanner.App.deps.json'));
end;

procedure InitializeWizard;
var Existing: String;
begin
  { Preserve startup enabled in the tray, including a prior development build. }
  if RegQueryStringValue(HKCU, RunKey, 'DesktopPlanner', Existing) and (Existing <> '') then
    WizardSelectTasks('startup');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var ExistingDir: String;
begin
  Result := '';
  { Inno reuses the uninstall log only in the same directory. }
  if RegQueryStringValue(HKCU, UninstallKey, 'InstallLocation', ExistingDir) and (ExistingDir <> '') then
    if CompareText(AddBackslash(ExpandFileName(ExistingDir)), AddBackslash(ExpandFileName(WizardDirValue))) <> 0 then
      Result := FmtMessage(CustomMessage('KeepInstallDir'), [ExistingDir]);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var Existing: String;
begin
  if (CurStep = ssPostInstall) and IsManualSetup and not WizardIsTaskSelected('startup') then
    if RegQueryStringValue(HKCU, RunKey, 'DesktopPlanner', Existing) then
      RegDeleteValue(HKCU, RunKey, 'DesktopPlanner');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var Existing, LinkPath: String;
    Shell, Link: Variant;
begin
  if CurUninstallStep <> usUninstall then
    Exit;
  if RegQueryStringValue(HKCU, RunKey, 'DesktopPlanner', Existing) then
    if CompareText(Existing, '"' + ExpandConstant('{app}\DesktopPlanner.App.exe') + '"') = 0 then
      RegDeleteValue(HKCU, RunKey, 'DesktopPlanner');

  { A tray update preserves the shortcut without adding it to the replacement log. }
  LinkPath := ExpandConstant('{userdesktop}\DesktopPlanner.lnk');
  if not FileExists(LinkPath) then
    Exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Link := Shell.CreateShortcut(LinkPath);
    if CompareText(Link.TargetPath, ExpandConstant('{app}\DesktopPlanner.App.exe')) = 0 then
      if not DeleteFile(LinkPath) then
        Log('Could not remove the DesktopPlanner desktop shortcut.');
  except
    Log('Could not inspect the DesktopPlanner desktop shortcut.');
  end;
end;
