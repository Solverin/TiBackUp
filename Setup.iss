#define MyAppVersion "1.5.4"
[Setup]
AppId=TiBackUp
AppName=TiBackUp
AppVersion={#MyAppVersion}
LicenseFile=LICENSE
AppPublisher=TiBackUp Project
DefaultDirName={autopf}\TiBackUp
CreateAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
Uninstallable=no
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=dist
OutputBaseFilename=TiBackUpSetup
SetupIconFile=src\TiBackUp.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion=1.5.4.0
VersionInfoCompany=TiBackUp Project
VersionInfoCopyright=Copyright (c) TiBackUp Project 2026
[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
[Files]
Source: "dist\TiBackUp.exe"; DestDir: "{tmp}\dist"; Flags: deleteafterinstall
Source: "dist\TiBackUpService.exe"; DestDir: "{tmp}\dist"; Flags: deleteafterinstall
Source: "Install.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall
Source: "Uninstall.ps1"; DestDir: "{tmp}"; Flags: deleteafterinstall
[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  Params: String;
begin
  if CurStep = ssPostInstall then begin
    Params := '-NoProfile -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\Install.ps1') + '" -Prebuilt';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params, ExpandConstant('{tmp}'), SW_SHOW, ewWaitUntilTerminated, ResultCode) then
      RaiseException('Не удалось запустить установку TiBackUp.');
    if ResultCode <> 0 then
      RaiseException(Format('Установка TiBackUp завершилась ошибкой (%d). Проверьте права, службу и старые данные.', [ResultCode]));
  end;
end;
