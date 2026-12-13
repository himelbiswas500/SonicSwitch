; Inno Setup 6 script. Packages the self-contained build from dist\portable.
; Build with:  ISCC /DMyAppVersion=1.0.0 installer\SonicSwitch.iss
#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif

[Setup]
AppName=SonicSwitch
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
AppCopyright=Copyright (c) Himel Biswas
VersionInfoCompany=Himel Biswas
VersionInfoDescription=SonicSwitch Setup
VersionInfoProductName=SonicSwitch
AppPublisher=Himel Biswas
AppPublisherURL=https://github.com/himelbiswas500/SonicSwitch
AppSupportURL=https://github.com/himelbiswas500/SonicSwitch/issues
DefaultDirName={autopf}\SonicSwitch
DefaultGroupName=SonicSwitch
OutputDir=..\dist\installer
OutputBaseFilename=SonicSwitch-{#MyAppVersion}-Setup
LicenseFile=..\LICENSE
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\src\Assets\app.ico
UninstallDisplayIcon={app}\SonicSwitch.exe
DisableProgramGroupPage=yes

[Files]
Source: "..\dist\portable\SonicSwitch.exe"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\SonicSwitch"; Filename: "{app}\SonicSwitch.exe"; AppUserModelID: "SonicSwitch"

[Tasks]
Name: "autostart"; Description: "Start with Windows (silently, in the tray)"; Flags: unchecked

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SonicSwitch"; ValueData: """{app}\SonicSwitch.exe"" --tray"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\SonicSwitch.exe"; Description: "Launch SonicSwitch"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{cmd}"; Parameters: "/C taskkill /IM SonicSwitch.exe /F"; Flags: runhidden; RunOnceId: "KillApp"

[Code]
// Remove the "Start with Windows" entry on uninstall, whether it was created by this installer or by the app's own setting.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SonicSwitch');
end;
