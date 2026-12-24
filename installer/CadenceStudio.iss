#ifndef MyAppVersion
  #error MyAppVersion must be supplied by New-Installer.ps1
#endif
#ifndef MyAppNumericVersion
  #define MyAppNumericVersion MyAppVersion + ".0"
#endif
#ifndef PublishDir
  #error PublishDir must be supplied by New-Installer.ps1
#endif
#ifndef OutputDir
  #define OutputDir "."
#endif
#ifndef Architecture
  #define Architecture "win-x64"
#endif

#define MyAppName "Cadence Studio"
#define MyAppPublisher "Typezer∅"
#define MyAppExeName "CadenceStudio.exe"

[Setup]
AppId={{B63B1A23-41A9-4C5E-A4C7-AD4C82CB34E8}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\Cadence Studio
DefaultGroupName=Cadence Studio
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir={#OutputDir}
OutputBaseFilename=CadenceStudio-{#MyAppVersion}-{#Architecture}-Setup
SetupIconFile={#PublishDir}\cadence-studio.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
; Protocol 4: Setup refuses to service the installation while Cadence holds its single-instance mutex,
; and only one Cadence Setup may run at a time. The updater closes Cadence by identity before Setup.
AppMutex=CadenceStudio.SingleInstance
SetupMutex=CadenceStudioSetup_B63B1A23,Global\CadenceStudioSetup_B63B1A23
ArchitecturesAllowed=x64compatible arm64
ChangesAssociations=no
VersionInfoVersion={#MyAppNumericVersion}
VersionInfoTextVersion={#MyAppVersion}
VersionInfoProductVersion={#MyAppNumericVersion}
VersionInfoProductTextVersion={#MyAppVersion}
VersionInfoProductName={#MyAppName}
VersionInfoDescription=Cadence Studio installer

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Cadence Studio"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Release Notes"; Filename: "{app}\RELEASE-NOTES.md"
Name: "{autodesktop}\Cadence Studio"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch Cadence Studio"; Flags: nowait postinstall skipifsilent

; Inno Setup automatically removes files installed through [Files].
; Preserve application data under %LOCALAPPDATA%\CadenceStudio.
; Do not recursively remove the installation directory.
