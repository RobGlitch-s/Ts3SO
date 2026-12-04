; Sims3Online installer (Inno Setup 6). Built by build-installer.ps1, which fills the payload folder first.
#define AppName "Sims3Online"
#define AppVersion GetEnv("SIMSONLINE_APP_VERSION")
#if AppVersion == ""
  #define AppVersion "0.1.0"
#endif

[Setup]
AppId={{6F2B7C1E-9B3D-4E0A-9C61-3D5A2B7E4F10}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Sims3Online (projeto não oficial de fãs)
DefaultDirName={localappdata}\Programs\Sims3Online
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=out
OutputBaseFilename=Sims3Online-Setup-{#AppVersion}
SetupIconFile=app.ico
UninstallDisplayIcon={app}\SimsOnline.exe
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
LicenseFile=payload\LICENSE.txt

[Languages]
Name: "pt"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"

[Tasks]
Name: "desktopicon"; Description: "Criar atalho na Área de Trabalho"; GroupDescription: "Atalhos:"

[Files]
Source: "payload\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\SimsOnline.exe"
Name: "{group}\Desinstalar {#AppName}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\SimsOnline.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\SimsOnline.exe"; Description: "Abrir o Sims3Online"; Flags: nowait postinstall skipifsilent
