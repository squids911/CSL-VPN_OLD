#define AppName "CSL VPN"
#define AppVersion "0.1.0"
#define ServiceExe "CSLVpn.Service.exe"
#define TrayExe "CSLVpn.Tray.exe"

[Setup]
AppId={{D2A61B76-5B1D-4C6C-91E8-1E4F9B8C2A61}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=CSL
DefaultDirName={autopf}\CSL VPN
DefaultGroupName=CSL VPN
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64
ArchitecturesAllowed=x64
OutputDir=..\artifacts
OutputBaseFilename=CSL-VPN-Setup-{#AppVersion}-win-x64
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\tray\{#TrayExe}
CloseApplications=yes
RestartApplications=no
VersionInfoCompany=CSL
VersionInfoProductName=CSL VPN
VersionInfoProductVersion={#AppVersion}

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "autostarttray"; Description: "Запускать значок CSL VPN при входе в Windows"; GroupDescription: "Дополнительные параметры:"; Flags: checkedonce

[Files]
Source: "payload\service\*"; DestDir: "{app}\service"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "payload\tray\*"; DestDir: "{app}\tray"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "CSL VPN Tray"; ValueData: """{app}\tray\{#TrayExe}"""; Tasks: autostarttray; Flags: uninsdeletevalue

[Icons]
Name: "{autoprograms}\CSL VPN"; Filename: "{app}\tray\{#TrayExe}"

[Code]
var
  BootstrapPage: TInputQueryWizardPage;

function RunSc(const Parameters: string; var ExitCode: Integer): Boolean;
begin
  Result := Exec(ExpandConstant('{sys}\sc.exe'), Parameters, '', SW_HIDE, ewWaitUntilTerminated, ExitCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExitCode, I: Integer;
begin
  Result := '';
  RunSc('stop "CSL VPN Service"', ExitCode);
  RunSc('stop "CSL VPN Agent"', ExitCode);
  RunSc('stop "CSL VPN Client"', ExitCode);
  RunSc('delete "CSL VPN Service"', ExitCode);
  RunSc('delete "CSL VPN Agent"', ExitCode);
  RunSc('delete "CSL VPN Client"', ExitCode);
  { Give SCM time to stop old service processes before replacing binaries. }
  Sleep(2000);
  DelTree(ExpandConstant('{autopf}\CSL VPN\agent'), True, True, True);
end;

procedure InitializeWizard;
begin
  BootstrapPage := CreateInputQueryPage(wpUserInfo,
    'Регистрация устройства', 'Одноразовый код (необязательно)',
    'Введите код, созданный администратором CSL VPN. Он не встраивается в установщик и удаляется после успешной регистрации.');
  BootstrapPage.Add('Код регистрации:', False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  TokenPath, Params: String;
  ExitCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    TokenPath := ExpandConstant('{commonappdata}\CSL VPN\enrollment-code.txt');
    ForceDirectories(ExtractFileDir(TokenPath));
    if Trim(BootstrapPage.Values[0]) <> '' then
    begin
      if not SaveStringToFile(TokenPath, Trim(BootstrapPage.Values[0]) + #13#10, False) then
        RaiseException('Не удалось сохранить код регистрации.');
      Params := '"' + TokenPath + '" /inheritance:r /grant:r "*S-1-5-18:(R)" "*S-1-5-32-544:(F)"';
      if not Exec(ExpandConstant('{sys}\icacls.exe'), Params, '', SW_HIDE, ewWaitUntilTerminated, ExitCode) or (ExitCode <> 0) then
        RaiseException('Не удалось ограничить доступ к файлу кода регистрации.');
    end;
    Params := 'create "CSL VPN Service" binPath= "' + ExpandConstant('{app}\service\{#ServiceExe}') +
      '" start= delayed-auto obj= LocalSystem DisplayName= "CSL VPN Service"';
    if not RunSc(Params, ExitCode) or (ExitCode <> 0) then
      RaiseException('Не удалось создать службу CSL VPN. Код ошибки: ' + IntToStr(ExitCode));
    RunSc('description "CSL VPN Service" "CSL VPN device management service"', ExitCode);
    RunSc('failure "CSL VPN Service" reset= 86400 actions= restart/5000/restart/15000/restart/60000', ExitCode);
    RunSc('failureflag "CSL VPN Service" 1', ExitCode);
    if not RunSc('start "CSL VPN Service"', ExitCode) or (ExitCode <> 0) then
      RaiseException('Не удалось запустить службу CSL VPN. Код ошибки: ' + IntToStr(ExitCode));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExitCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    RunSc('stop "CSL VPN Service"', ExitCode);
    RunSc('delete "CSL VPN Service"', ExitCode);
  end;
end;
