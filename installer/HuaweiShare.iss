#define MyAppName "HWShare"
#define MyAppVersion "1.2.1"
#define MyAppPublisher "HWShare"
#define MyAppExeName "HuaweiShare.exe"
#define SourceDir ".."
#define InstallPayload "..\build\payload"

[Setup]
AppId={{9F4D6B18-7A51-4C88-A2A9-HWSHARE10000}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName=D:\HWShare
DefaultGroupName=HWShare
OutputDir={#SourceDir}\release
OutputBaseFilename=HWShareSetup_1.2.1
SetupIconFile={#SourceDir}\src\HuaweiShare\Assets\ShareIconTaskbar.ico
UninstallDisplayIcon={app}\HuaweiShare.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
CloseApplications=yes
CloseApplicationsFilter=HuaweiShare.exe
RestartApplications=no
DisableProgramGroupPage=yes
VersionInfoVersion=1.2.1.0
VersionInfoDescription=HWShare Windows 版安装程序

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："
Name: "launchafter"; Description: "安装完成后启动 HWShare"; GroupDescription: "附加任务："; Flags: checkedonce

[InstallDelete]
Type: filesandordirs; Name: "{app}\Runtime"
Type: files; Name: "{autodesktop}\华为分享.lnk"
Type: files; Name: "{autoprograms}\华为分享.lnk"
Type: files; Name: "{autoprograms}\卸载华为分享.lnk"

[Files]
Source: "{#InstallPayload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\shell\build\HuaweiShareShell.dll"; DestDir: "{app}\packaging"; Flags: ignoreversion
Source: "{#SourceDir}\shell\build\HWShareShell.msix"; DestDir: "{app}\packaging"; Flags: ignoreversion
Source: "{#SourceDir}\shell\build\HWShare.cer"; DestDir: "{app}\packaging"; Flags: ignoreversion
Source: "{#SourceDir}\shell\install-modern-menu.ps1"; DestDir: "{app}\packaging"; Flags: ignoreversion
Source: "{#SourceDir}\shell\uninstall-modern-menu.ps1"; DestDir: "{app}\packaging"; Flags: ignoreversion
Source: "{#SourceDir}\shell\refresh-explorer.ps1"; DestDir: "{app}\packaging"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\HWShare"; Filename: "{app}\HuaweiShare.exe"; WorkingDir: "{app}"; AppUserModelID: "HuaweiShare.Desktop"
Name: "{autodesktop}\HWShare"; Filename: "{app}\HuaweiShare.exe"; WorkingDir: "{app}"; Tasks: desktopicon; AppUserModelID: "HuaweiShare.Desktop"
Name: "{autoprograms}\卸载 HWShare"; Filename: "{uninstallexe}"

[Dirs]
Name: "{commonappdata}\HWShare"

[INI]
Filename: "{commonappdata}\HWShare\install.ini"; Section: "app"; Key: "path"; String: "{app}\HuaweiShare.exe"

[Registry]
Root: HKLM; Subkey: "Software\HWShare"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "HuaweiShare"; ValueData: """{app}\HuaweiShare.exe"" --background"; Flags: uninsdeletevalue

[Run]
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\packaging\install-modern-menu.ps1"" -AppDir ""{app}"""; Flags: runhidden waituntilterminated; StatusMsg: "正在注册 Windows 11 一级右键菜单..."
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\packaging\refresh-explorer.ps1"""; Flags: runhidden waituntilterminated runasoriginaluser; StatusMsg: "正在刷新资源管理器..."
Filename: "{app}\HuaweiShare.exe"; Description: "启动 HWShare"; Flags: nowait postinstall skipifsilent; Tasks: launchafter

[UninstallRun]
Filename: "{app}\HuaweiShare.exe"; Parameters: "--shutdown"; Flags: runhidden waituntilterminated; RunOnceId: "StopHuaweiShare"
Filename: "powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\packaging\uninstall-modern-menu.ps1"" -AppDir ""{app}"""; Flags: runhidden waituntilterminated; RunOnceId: "RemoveModernContextMenu"

[UninstallDelete]
Type: filesandordirs; Name: "{app}\Runtime"
Type: filesandordirs; Name: "{app}\packaging"
Type: filesandordirs; Name: "{app}\Assets"
Type: dirifempty; Name: "{app}"

[Code]
function PrepareToInstall(var NeedsRestart: Boolean): String;
var ResultCode: Integer;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\HuaweiShare.exe')) then
  begin
    Exec(ExpandConstant('{app}\HuaweiShare.exe'), '--shutdown', '', SW_HIDE, ewNoWait, ResultCode);
    Sleep(1800);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if (CurUninstallStep = usPostUninstall) and not UninstallSilent then
  begin
    if MsgBox('是否同时删除 HWShare 的设置、日志和固定身份？' #13#10 '接收到的文件不会被删除。', mbConfirmation, MB_YESNO) = IDYES then
      DelTree(ExpandConstant('{localappdata}\HuaweiShare'), True, True, True);
  end;
end;


