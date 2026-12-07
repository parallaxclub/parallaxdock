; Скрипт установщика Parallax Dock (Inno Setup 6).
; Собирается через build-installer.cmd -- вручную запускать не нужно.

#define MyAppName "Parallax Dock"
#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#define MyAppPublisher "PARALLAX CLUB"
#define MyAppExe "ParallaxDock.exe"

[Setup]
AppId={{C7A41E92-3B58-4D0F-A6E1-92D4F7B03C18}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppCopyright=© 2026 {#MyAppPublisher}
VersionInfoVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoDescription={#MyAppName} Setup
VersionInfoCopyright=© 2026 {#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; Установка без прав администратора, только для текущего пользователя
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=ParallaxDock-Setup
SetupIconFile=..\app.ico
UninstallDisplayIcon={app}\{#MyAppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
; Программа создаёт этот мьютекс -- установщик попросит закрыть её перед обновлением/удалением
AppMutex=ParallaxDock.SingleInstance.Mutex

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "autostart"; Description: "Запускать Parallax Dock вместе с Windows"; Flags: checkedonce
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; Flags: unchecked

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExe}"; Tasks: desktopicon

[Registry]
; То же самое значение, которое пишет переключатель в настройках программы
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ParallaxDock"; ValueData: """{app}\{#MyAppExe}"""; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExe}"; Description: "Запустить Parallax Dock"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    MsgBox('Программа удалена.' + #13#10#13#10 +
           'Настройки и файлы из заборов остались в папке:' + #13#10 +
           ExpandConstant('{userappdata}\ParallaxDock') + #13#10#13#10 +
           'Если заборы тебе больше не нужны, сначала верни файлы на рабочий стол, ' +
           'а потом удали эту папку вручную.',
           mbInformation, MB_OK);
end;
