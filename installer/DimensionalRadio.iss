; 次元电台（Dimensional Radio）Windows 安装程序脚本（Inno Setup 6）
; 本地或 GitHub Actions 调用示例：
;   iscc /DMyAppVersion=1.0.0 /DSourceDir=..\dist\publish /DOutputDir=..\dist installer\DimensionalRadio.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.0.1"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define MyAppName "次元电台 Dimensional Radio"
#define MyAppExeName "DimensionalRadio.exe"
#define MyAppPublisher "Gorden-86"
#define MyAppURL "https://github.com/Gorden-86/DimensionalRadio"

[Setup]
AppId={{E8A91C3B-4D7E-4F2B-9A61-3C8F7D2E5104}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} v{#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\DimensionalRadio
DefaultGroupName=次元电台
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
OutputDir={#OutputDir}
OutputBaseFilename=DimensionalRadio-Setup-v{#MyAppVersion}
SetupIconFile=..\src\DimensionalRadio.App\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
CloseApplications=force
RestartApplications=no
ShowLanguageDialog=no
UsePreviousLanguage=no
LanguageDetectionMethod=uilanguage
ChangesAssociations=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.CreateDesktopIcon=创建桌面快捷方式
english.CreateDesktopIcon=Create a desktop shortcut
chinesesimplified.AutoStart=开机自动启动
english.AutoStart=Launch automatically on Windows startup
chinesesimplified.AdditionalIcons=附加选项:
english.AdditionalIcons=Additional options:
chinesesimplified.LaunchApp=立即启动 次元电台
english.LaunchApp=Launch Dimensional Radio

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce
Name: "autostart"; Description: "{cm:AutoStart}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: checkedonce

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\次元电台"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载次元电台"; Filename: "{uninstallexe}"
Name: "{autodesktop}\次元电台"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\.drpack"; ValueType: string; ValueName: ""; ValueData: "DimensionalRadio.WorkPack"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WorkPack"; ValueType: string; ValueName: ""; ValueData: "次元电台作品包"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WorkPack\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"",0"
Root: HKA; Subkey: "Software\Classes\DimensionalRadio.WorkPack\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DimensionalRadio"; ValueData: """{app}\{#MyAppExeName}"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent
