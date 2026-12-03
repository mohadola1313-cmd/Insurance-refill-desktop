#define UpdaterVersion "2.0.0"
#define UpdaterName "Insurance Refill Updater"
#define UpdaterExeName "InsuranceRefill.Updater.exe"

[Setup]
AppId={{9EFCAB31-7D45-4B29-9C88-6C8A92D8F721}
AppName={#UpdaterName}
AppVersion={#UpdaterVersion}
AppPublisher="Mohamed Adel"
DefaultDirName={autopf}\Insurance Refill
DisableDirPage=yes
DisableProgramGroupPage=yes
Uninstallable=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputDir=..\artifacts\updater-installer
OutputBaseFilename=InsuranceRefill-Updater-2.0.0-Setup-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "..\artifacts\updater\InsuranceRefill.Updater.exe"; DestDir: "{app}"; DestName: "{#UpdaterExeName}"; Flags: ignoreversion

[Code]
function InitializeSetup(): Boolean;
begin
  if FileExists(ExpandConstant('{app}\InsuranceRefill.Desktop.exe')) then
    Result := True
  else begin
    MsgBox('The Insurance Refill installation was not found in the default Program Files folder. No files were changed.', mbError, MB_OK);
    Result := False;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    SaveStringToFile(ExpandConstant('{app}\updater-version.txt'), '{#UpdaterVersion}', False);
end;
