#ifndef MyAppName
  #define MyAppName "AsyaWave"
#endif
#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef MyAppNumericVersion
  #define MyAppNumericVersion "1.0.0.0"
#endif
#ifndef MyAppExeName
  #define MyAppExeName "AsyaWave.exe"
#endif
#ifndef PublishDir
  #define PublishDir "..\release\publish-win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\release"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "AsyaWave-Setup-" + MyAppVersion + "-win-x64"
#endif

[Setup]
AppId={{7E3E5B4C-9F1A-4D2E-B683-4C5A1D2E9F01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher=yurin7
AppPublisherURL=https://github.com/yurin7/AsyaWave
AppSupportURL=https://github.com/yurin7/AsyaWave/issues
AppUpdatesURL=https://github.com/yurin7/AsyaWave/releases
VersionInfoVersion={#MyAppNumericVersion}
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppNumericVersion}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile=..\src\AsyaWave.Desktop\Assets\asyawave.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName} {#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dynamic
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\service\AsyaWave.Service.exe"; Parameters: "--install --source ""{app}\service"" --core ""{app}\core\mihomo.exe"""; Verb: runas; Flags: shellexec runhidden waituntilterminated skipifdoesntexist; Check: IsCoreServiceInstalled
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\service\AsyaWave.Service.exe"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated skipifdoesntexist; Check: IsCoreServiceInstalled; RunOnceId: "UninstallAsyaWaveCoreService"
Filename: "taskkill.exe"; Parameters: "/F /IM AsyaWave.exe"; Flags: runhidden waituntilterminated; RunOnceId: "KillAsyaWave"
Filename: "taskkill.exe"; Parameters: "/F /IM mihomo.exe"; Flags: runhidden waituntilterminated; RunOnceId: "KillMihomo"

[Code]
function IsCoreServiceInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\AsyaWaveCoreService');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  AppExe: String;
  ProxyServer: String;
  ResultCode: Integer;
  I: Integer;
begin
  Result := '';
  AppExe := ExpandConstant('{app}\{#MyAppExeName}');
  if FileExists(AppExe) then
  begin
    Exec(AppExe, '--quit', '', SW_HIDE, ewNoWait, ResultCode);
    for I := 0 to 12 do
    begin
      Sleep(200);
      if not CheckForMutexes('Local\AsyaWave.SingleInstance.Mutex') then
        Break;
    end;
    if CheckForMutexes('Local\AsyaWave.SingleInstance.Mutex') then
    begin
      Exec('taskkill.exe', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      Exec('taskkill.exe', '/F /IM mihomo.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
      if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Internet Settings', 'ProxyServer', ProxyServer) then
      begin
        if Pos('127.0.0.1:', ProxyServer) > 0 then
          RegWriteDWordValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Internet Settings', 'ProxyEnable', 0);
      end;
      Sleep(300);
    end;
  end;
end;
