#ifndef AppVersion
  #define AppVersion "1.0.1"
#endif
#ifndef FileVersion
  #define FileVersion "1.0.1.0"
#endif
#ifndef StageDir
  #define StageDir "out\\stage"
#endif
#ifndef OutputDir
  #define OutputDir "out"
#endif

[Setup]
AppId={{8F9F9F5D-2B2C-4D0A-9B9A-0C4F90A4D7B1}
AppName=CSL VPN
AppVersion={#AppVersion}
AppVerName=CSL VPN {#AppVersion}
AppPublisher=CSL
LicenseFile={#StageDir}\\THIRD-PARTY-LICENSE-SoftEther-Apache-2.0.txt
DefaultDirName={autopf}\\CSL VPN
DefaultGroupName=CSL VPN
UninstallDisplayName=CSL VPN
UninstallDisplayIcon={app}\\agent\\CSL.Vpn.WindowsService.exe
OutputDir={#OutputDir}
OutputBaseFilename=CSL-VPN-Setup-{#AppVersion}
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=admin
MinVersion=10.0.17763
DisableProgramGroupPage=yes
DisableDirPage=yes
UsePreviousAppDir=yes
CloseApplications=yes
RestartApplications=no
Compression=lzma2/normal
SolidCompression=yes
WizardStyle=modern
VersionInfoVersion={#FileVersion}
VersionInfoProductName=CSL VPN
VersionInfoDescription=CSL VPN Windows Client Installer
VersionInfoCompany=CSL
Uninstallable=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#StageDir}\\agent\\*"; DestDir: "{app}\\agent"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\\tray\\*"; DestDir: "{app}\\tray"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\\softether\\*"; DestDir: "{app}\\softether"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#StageDir}\\Install-CslVpn.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\\Uninstall-CslVpn.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\\README.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\\THIRD-PARTY-LICENSE-SoftEther-Apache-2.0.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\\CSL VPN\\Uninstall CSL VPN"; Filename: "{uninstallexe}"

[UninstallRun]
Filename: "{sys}\\WindowsPowerShell\\v1.0\\powershell.exe"; Parameters: "-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ""{app}\\Uninstall-CslVpn.ps1"""; Flags: runhidden waituntilterminated; RunOnceId: "CSL-VPN-Uninstall"

[Code]
function InitializeSetup(): Boolean;
begin
  Result := IsWin64;
  if not Result then
    MsgBox('CSL VPN requires 64-bit Windows 10, Windows 11, or Windows Server.', mbCriticalError, MB_OK);
end;

procedure StopTrayProcess;
var
  ResultCode: Integer;
begin
  // The tray uses ApplicationContext/NotifyIcon and has no main window for
  // Restart Manager to close reliably. Force-stop this uniquely named app.
  Exec(ExpandConstant('{sys}\\taskkill.exe'),
    '/F /T /IM "CSL.Vpn.WindowsTray.exe"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(500);
end;

procedure StopAndDeleteService(const ServiceName: String);
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\\sc.exe'), 'stop "' + ServiceName + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\\sc.exe'), 'delete "' + ServiceName + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  OldScript, PowerShellExe, Parameters: String;
  ResultCode: Integer;
begin
  Result := '';
  StopTrayProcess;
  OldScript := ExpandConstant('{app}\\Uninstall-CslVpn.ps1');
  if FileExists(OldScript) then
  begin
    PowerShellExe := ExpandConstant('{sys}\\WindowsPowerShell\\v1.0\\powershell.exe');
    Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + OldScript + '"';
    if not Exec(PowerShellExe, Parameters, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      Result := 'Could not stop the previous CSL VPN services before upgrading.'
    else if ResultCode <> 0 then
      Result := 'The previous CSL VPN installation could not be removed. Reboot and retry setup.';
  end;

  if Result = '' then
  begin
    // Also handle the earlier ZIP-based installer, which did not copy its
    // uninstaller script into Program Files.
    StopAndDeleteService('CSL VPN Agent');
    StopAndDeleteService('CSL VPN Client');
    Exec(ExpandConstant('{sys}\\sc.exe'), 'stop SEVPNCLIENT', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(2500);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  PowerShellExe, Parameters: String;
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    PowerShellExe := ExpandConstant('{sys}\\WindowsPowerShell\\v1.0\\powershell.exe');
    Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' +
      ExpandConstant('{app}\\Install-CslVpn.ps1') + '"';
    if not Exec(PowerShellExe, Parameters, ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      RaiseException('Could not launch the CSL VPN installation helper.');
    if ResultCode <> 0 then
      RaiseException('CSL VPN installation failed. Exit code: ' + IntToStr(ResultCode) +
        '. Check the Windows event log and rerun setup as Administrator.');
  end;
end;
