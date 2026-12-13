[Setup]
AppId={{B56DF801-B790-4AB3-A1E1-98E7989D91CC}
AppName=MyRDP
AppVersion={#AppVersion}
AppPublisher=preseznik
AppPublisherURL=https://github.com/preseznik/MyRDP
AppUpdatesURL=https://github.com/preseznik/MyRDP/releases
DefaultDirName={localappdata}\Programs\MyRDP\Client
DefaultGroupName=MyRDP
DisableProgramGroupPage=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
; Check only files being replaced. Other portable copies may be in use.
CloseApplications=yes
CloseApplicationsFilter=MyRDP.exe,MyRDP.dll,MyRDP.Companion.exe
RestartApplications=no
UninstallDisplayIcon={app}\MyRDP.exe
SetupIconFile={#StageDir}\MyRDP.ico
VersionInfoVersion={#AppVersion}
VersionInfoProductName=MyRDP
VersionInfoProductVersion={#AppVersion}
OutputDir={#ReleaseDir}
OutputBaseFilename=MyRDP-Setup-x64
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#StageDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\MyRDP"; Filename: "{app}\MyRDP.exe"
Name: "{autodesktop}\MyRDP"; Filename: "{app}\MyRDP.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\MyRDP.exe"; Description: "Open MyRDP"; Flags: nowait postinstall skipifsilent unchecked
