#define UpdaterVersion "2.1.0"
#define UpdaterName "Insurance Refill Google Drive Updater"
#define UpdaterExeName "InsuranceRefill.GoogleDrive.Updater.exe"

[Setup]
AppId={{A2B8C4D6-1E3F-4A5B-8C7D-9E0F1A2B3C4D}
AppName={#UpdaterName}
AppVersion={#UpdaterVersion}
AppPublisher="Mohamed Adel"
DefaultDirName={autopf}\Insurance Refill Google Drive Version
DisableDirPage=yes
DisableProgramGroupPage=yes
Uninstallable=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputDir=..\artifacts\updater-installer
OutputBaseFilename=InsuranceRefill-GoogleDrive-Updater-2.1.0-Setup-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "..\artifacts\updater-google-drive\InsuranceRefill.GoogleDrive.Updater.exe"; DestDir: "{app}"; DestName: "{#UpdaterExeName}"; Flags: ignoreversion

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
