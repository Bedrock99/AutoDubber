; AutoDubber Windows Installer (Inno Setup 6/7)
; Reads version automatically from ..\publish\win-x64\AutoDubber.exe unless passed via /DMyAppVersion=...

#define MyAppName "AutoDubber"
#define MyAppPublisher "AutoDubber"
#define MyAppURL "https://github.com/Bedrock99/AutoDubber"
#define MyAppExeName "AutoDubber.exe"
#define PublishedDir "..\publish\win-x64"
#define AppExePath PublishedDir + "\" + MyAppExeName

#ifndef MyAppVersion
  #define VerMajor 0
  #define VerMinor 0
  #define VerRev 0
  #define VerBuild 0
  #expr GetVersionComponents(AppExePath, VerMajor, VerMinor, VerRev, VerBuild)
  #if VerBuild > 0
    #define MyAppVersion Str(VerMajor) + "." + Str(VerMinor) + "." + Str(VerRev) + "." + Str(VerBuild)
  #else
    #define MyAppVersion Str(VerMajor) + "." + Str(VerMinor) + "." + Str(VerRev)
  #endif
#endif

[Setup]
AppId={{B5B7E912-3D4A-4A9E-9F1E-2D3C4B5A6E7F}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
VersionInfoVersion={#MyAppVersion}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\dist
OutputBaseFilename=AutoDubber-v{#MyAppVersion}-win-x64-setup
SetupIconFile=..\src\AutoDubber.Desktop\Assets\AutoDubber.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
ChangesAssociations=yes

[Languages]
Name: "german"; MessagesFile: "compiler:Languages\German.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "contextmenu"; Description: "Kontextmenü 'Mit AutoDubber öffnen' für .autodubber.json-Dateien hinzufügen"; GroupDescription: "Dateiverknüpfung:"

[Files]
Source: "{#PublishedDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Clean right-click action on .json / .autodubber.json without hijacking general .json association
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.json\shell\OpenWithAutoDubber"; ValueType: string; ValueName: ""; ValueData: "Mit AutoDubber öffnen"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.json\shell\OpenWithAutoDubber"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\{#MyAppExeName}"",0"; Tasks: contextmenu
Root: HKA; Subkey: "Software\Classes\SystemFileAssociations\.json\shell\OpenWithAutoDubber\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: contextmenu

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
