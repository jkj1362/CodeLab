#ifndef AppVersion
  #define AppVersion "0.1.0"
#endif
#ifndef PublishDir
  #error PublishDir must point to a self-contained Windows x64 publish folder.
#endif

[Setup]
AppId=CodeLab.PenAnnotationOverlay
AppName=펜 주석
AppVersion={#AppVersion}
AppPublisher=CodeLab
DefaultDirName={localappdata}\Programs\PenAnnotationOverlay
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\PenAnnotationOverlay.exe
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
AppMutex=Local\PenAnnotationOverlay
CloseApplications=no
OutputBaseFilename=PenAnnotationOverlay-Setup-x64
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern

[Tasks]
Name: "startlogin"; Description: "Windows 로그인 시 태블릿 감지 시작"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{userprograms}\펜 주석"; Filename: "{app}\PenAnnotationOverlay.exe"; WorkingDir: "{app}"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "PenAnnotationOverlay"; ValueData: """{app}\PenAnnotationOverlay.exe"" --background"; Flags: uninsdeletevalue; Tasks: startlogin
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "PenAnnotationOverlay"; Flags: deletevalue; Tasks: not startlogin

[Run]
Filename: "{app}\PenAnnotationOverlay.exe"; Parameters: "--background"; Description: "태블릿 감지 시작"; Flags: postinstall nowait skipifsilent
