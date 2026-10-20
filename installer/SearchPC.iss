; Instalador do SearchPC (Inno Setup 6) — https://jrsoftware.org/isinfo.php
; Compilado pelo build-installer.cmd ou pelo GitHub Actions (.github/workflows/release.yml).
; A atualização automática do app roda este instalador com /SILENT.
; Uso manual: iscc /DAppVersion=1.0.0 /DSourceDir=..\publish\win-x64 installer\SearchPC.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define AppName "SearchPC"
#define AppPublisher "Gean Fioramonte Trevisan"
#define AppURL "https://github.com/geantrevisan/SearchPC"
#define AppExe "SearchPC.exe"

[Setup]
AppId={{F3A88EA1-79DF-4587-BBEA-CC35FBE48C99}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Instala sem pedir administrador (por usuário); quem quiser pode instalar para todos.
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=SearchPC-Setup-{#AppVersion}
SetupIconFile=..\src\SearchPC.App\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no

[Languages]
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "startup"; Description: "Iniciar o SearchPC com o Windows (fica na bandeja, pronto para o Alt+Espaço)"; GroupDescription: "Opções:"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autoprograms}\{#AppName} (administrador - índice NTFS instantâneo)"; Filename: "{app}\{#AppExe}"; Parameters: "--admin"; Comment: "Abre o SearchPC como administrador para ler a MFT do NTFS"; IconFilename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; Mesmo valor que o próprio app grava em Configurações › Geral › Iniciar com o Windows.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SearchPC"; ValueData: """{app}\{#AppExe}"" --tray"; Tasks: startup; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; Atualização automática (o app roda o instalador com /SILENT): reabre o SearchPC ao terminar.
Filename: "{app}\{#AppExe}"; Parameters: "--restarted"; Flags: nowait runasoriginaluser; Check: WizardSilent

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/im {#AppExe} /f"; Flags: runhidden; RunOnceId: "KillSearchPC"

[UninstallDelete]
; O índice é só cache (recriado sozinho); as configurações do usuário são mantidas.
Type: files; Name: "{localappdata}\SearchPC\index.db"
Type: files; Name: "{localappdata}\SearchPC\index.db.tmp"
Type: files; Name: "{localappdata}\SearchPC\*.log"

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SearchPC');
end;
