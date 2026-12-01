#define AppName "CSL VPN"
#define AppVersion "0.2.0"
#define ServiceExe "CSLVpn.Service.exe"
#define TrayExe "CSLVpn.Tray.exe"
#define SoftEtherSetup "softether-vpnclient-v4.44-9807-rtm-2025.04.16-windows-x86_x64-intel.exe"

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
SetupLogging=yes

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "autostarttray"; Description: "Запускать значок CSL VPN при входе в Windows"; GroupDescription: "Дополнительные параметры:"; Flags: checkedonce

[Files]
Source: "payload\service\*"; DestDir: "{app}\service"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "payload\tray\*"; DestDir: "{app}\tray"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "payload\softether\{#SoftEtherSetup}"; DestDir: "{tmp}"; Flags: deleteafterinstall

[Registry]
Root: HKLM; Subkey: "SYSTEM\CurrentControlSet\Control\Session Manager\Environment"; ValueType: string; ValueName: "CSLVPN_SERVER_URL"; ValueData: "https://v.csl.by/"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SYSTEM\CurrentControlSet\Control\Session Manager\Environment"; ValueType: string; ValueName: "CSLVPN_VPN_SERVER_HOST"; ValueData: "v.csl.by"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SYSTEM\CurrentControlSet\Control\Session Manager\Environment"; ValueType: string; ValueName: "CSLVPN_VPN_SERVER_PORT"; ValueData: "443"; Flags: uninsdeletevalue
Root: HKLM; Subkey: "SYSTEM\CurrentControlSet\Control\Session Manager\Environment"; ValueType: string; ValueName: "CSLVPN_TRANSPORT"; ValueData: "tcp"; Flags: uninsdeletevalue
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
  ExitCode: Integer;
begin
  Result := '';
  RunSc('stop "CSL VPN Agent"', ExitCode);
  RunSc('stop "CSL VPN Client"', ExitCode);
  RunSc('delete "CSL VPN Agent"', ExitCode);
  RunSc('delete "CSL VPN Client"', ExitCode);
  Sleep(2000);
  DelTree(ExpandConstant('{autopf}\CSL VPN\agent'), True, True, True);
end;

procedure InitializeWizard;
begin
  BootstrapPage := CreateInputQueryPage(wpUserInfo,
    'Регистрация устройства', 'Одноразовый код (необязательно)',
    'Введите код, заранее выпущенный администратором для имени этого компьютера. Код не встраивается в установщик.');
  BootstrapPage.Add('Код регистрации:', False);
end;

procedure InstallSoftEther;
var
  ExitCode: Integer;
  SetupPath, VpnCmdPath: String;
begin
  VpnCmdPath := ExpandConstant('{autopf}\SoftEther VPN Client\vpncmd.exe');
  if FileExists(VpnCmdPath) then
  begin
    Log('SoftEther VPN Client already installed; skipping bundled prerequisite.');
    Exit;
  end;

  SetupPath := ExpandConstant('{tmp}\{#SoftEtherSetup}');
  if not FileExists(SetupPath) then
    RaiseException('Не найден установщик SoftEther VPN Client.');

  if not Exec(SetupPath, '', '', SW_SHOW, ewWaitUntilTerminated, ExitCode) then
    RaiseException('Не удалось запустить официальный установщик SoftEther VPN Client.');
  if ExitCode <> 0 then
    RaiseException('Установка SoftEther VPN Client завершилась с кодом ' + IntToStr(ExitCode) + '.');
  if not FileExists(VpnCmdPath) then
    RaiseException('SoftEther VPN Client не установлен. В мастере SoftEther выберите компонент VPN Client и завершите установку.');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  TokenPath, Params: String;
  ExitCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    InstallSoftEther;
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

    Params := 'create "CSL VPN Client" binPath= "' + ExpandConstant('{app}\service\{#ServiceExe}') +
      '" start= delayed-auto obj= LocalSystem DisplayName= "CSL VPN Client"';
    if not RunSc(Params, ExitCode) or (ExitCode <> 0) then
      RaiseException('Не удалось создать службу CSL VPN Client. Код ошибки: ' + IntToStr(ExitCode));
    RunSc('description "CSL VPN Client" "CSL VPN device connection service"', ExitCode);
    RunSc('failure "CSL VPN Client" reset= 86400 actions= restart/5000/restart/15000/restart/60000', ExitCode);
    RunSc('failureflag "CSL VPN Client" 1', ExitCode);
    if not RunSc('start "CSL VPN Client"', ExitCode) or (ExitCode <> 0) then
      RaiseException('Не удалось запустить службу CSL VPN Client. Код ошибки: ' + IntToStr(ExitCode));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ExitCode: Integer;
begin
  if CurUninstallStep = usUninstall then
  begin
    RunSc('stop "CSL VPN Client"', ExitCode);
    RunSc('delete "CSL VPN Client"', ExitCode);
  end;
end;
