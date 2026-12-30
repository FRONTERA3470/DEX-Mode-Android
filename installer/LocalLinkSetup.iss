; Inno Setup 6 script for LocalLink standalone PC installer (optional; build_installer.ps1 auto-uses this if ISCC.exe is installed)
[Setup]
AppName=LocalLink
AppVersion=1.6.1
AppPublisher=LocalLink (Zero-Telemetry)
DefaultDirName={localappdata}\Programs\LocalLink
DefaultGroupName=LocalLink
SetupIconFile=..\desktop\Assets\locallink.ico
UninstallDisplayIcon={app}\LocalLink.exe
OutputDir=dist
OutputBaseFilename=LocalLinkSetup_1.6.1
Compression=lzma2/ultra64
SolidCompression=yes
PrivilegesRequired=lowest

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"
Name: "firewall"; Description: "Add Private-network Windows Firewall rules (ports 48765 TCP, 48766 UDP)"; GroupDescription: "Networking:"

[Files]
Source: "..\desktop\bin\Release\net8.0-windows\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\tools\scrcpy\*"; DestDir: "{app}\tools\scrcpy"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\android\build\LocalLink.apk"; DestDir: "{app}\android\build"; Flags: ignoreversion

[Icons]
Name: "{group}\LocalLink"; Filename: "{app}\LocalLink.exe"; IconFilename: "{app}\LocalLink.exe"
Name: "{autodesktop}\LocalLink"; Filename: "{app}\LocalLink.exe"; IconFilename: "{app}\LocalLink.exe"; Tasks: desktopicon

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -Command ""New-NetFirewallRule -DisplayName 'LocalLink TCP' -Direction Inbound -Protocol TCP -LocalPort 48765 -Action Allow -Profile Private -ErrorAction SilentlyContinue; New-NetFirewallRule -DisplayName 'LocalLink UDP Discovery' -Direction Inbound -Protocol UDP -LocalPort 48766 -Action Allow -Profile Private -ErrorAction SilentlyContinue"""; Flags: runhidden; Verb: runas; Tasks: firewall
Filename: "{app}\LocalLink.exe"; Description: "Launch LocalLink now"; Flags: nowait postinstall skipifsilent
