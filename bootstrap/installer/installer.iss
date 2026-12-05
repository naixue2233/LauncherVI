; Launcher VI 安装器（Inno Setup 6）
; 构造：ISCC.exe /DAppFiles=<发布目录> /DOutputDir=<输出目录> /DAppVersion=<版本> /DPrereqExe=<运行时助手> installer.iss
;
; 职责边界：安装器只管「选目录 + 装文件 + 快捷方式 + 卸载项」；
; 运行时依赖（.NET 8 桌面运行时 / Windows App Runtime 1.8）由 [Run] 里的
; LauncherVI.Prereq.exe 补齐：缺什么下载什么，都齐了立刻退出。

#ifndef AppVersion
  #define AppVersion "0.1.0-alpha.1"
#endif
#ifndef AppFiles
  #define AppFiles "..\..\.preview\publish\alpha1"
#endif
#ifndef OutputDir
  #define OutputDir "..\..\.preview\publish\setup"
#endif
#ifndef PrereqExe
  #define PrereqExe "..\..\.preview\publish\prereq\LauncherVI.Prereq.exe"
#endif
#define AppIcon "..\..\assets\launcher-vi.ico"
#define AppId "{{8E4A1D2C-5F3B-4C7E-9A16-2B0D7C41E5A9}"

[Setup]
AppId={#AppId}
AppName=Launcher VI
AppVersion={#AppVersion}
AppVerName=Launcher VI {#AppVersion}
AppPublisher=ramirinko
AppPublisherURL=https://vi.ramirinko.top
AppSupportURL=https://vi.ramirinko.top
DefaultDirName={localappdata}\LauncherVI\app
DefaultGroupName=Launcher VI
DisableProgramGroupPage=yes
; 每用户安装，不需要管理员；目录可改
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename=LauncherVI-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\LauncherVI.exe
UninstallDisplayName=Launcher VI
SetupIconFile={#AppIcon}
DisableWelcomePage=no
CloseApplications=yes
RestartApplications=no
VersionInfoVersion=0.1.0.1
VersionInfoProductName=Launcher VI
VersionInfoDescription=Launcher VI 安装程序

[Languages]
Name: "zhcn"; MessagesFile: "{#SourcePath}\ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "在桌面创建快捷方式"; GroupDescription: "附加图标"

[Files]
Source: "{#AppFiles}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#PrereqExe}"; DestDir: "{tmp}"

[Icons]
Name: "{group}\Launcher VI"; Filename: "{app}\LauncherVI.exe"; WorkingDir: "{app}"
Name: "{group}\卸载 Launcher VI"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Launcher VI"; Filename: "{app}\LauncherVI.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
; 先补运行时（缺什么装什么），再拉起启动器
Filename: "{app}\LauncherVI.exe"; Description: "启动 Launcher VI"; Flags: nowait postinstall skipifsilent; Check: PrerequisitesReady

[Code]
var
  RuntimeReady: Boolean;

function PrerequisitesReady(): Boolean;
begin
  Result := RuntimeReady;
end;

// 已有安装时说明覆盖语义；静默安装不能弹框。
function InitializeSetup(): Boolean;
var
  existing: String;
  key: String;
begin
  Result := True;
  key := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#AppId}_is1';
  if WizardSilent then
    Exit;

  if RegQueryStringValue(HKCU, key, 'InstallLocation', existing) then
  begin
    if MsgBox('检测到已安装的 Launcher VI：' + #13#10 + existing + #13#10#13#10 +
              '继续会覆盖安装（配置与缓存保留）。要继续吗？', mbConfirmation, MB_YESNO) = IDNO then
      Result := False;
  end;
end;

// 卸载后单独问一句要不要连数据一起删；默认不删，静默卸载不弹框。
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  dataDir: String;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;
  if UninstallSilent then
    Exit;

  dataDir := ExpandConstant('{localappdata}\LauncherVI');
  if not DirExists(dataDir) then
    Exit;

  if MsgBox('要把启动器的配置、缓存和着色器索引一起删掉吗？' + #13#10 + dataDir,
            mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    DelTree(dataDir, True, True, True);
end;

// 补运行库并复核：两点是以前没有的
//   1) 用 --check 复跑一遍体检，确认补真的生效了；
//   2) 补不上就明确弹一句，而不是让用户装完再被 WinAppSDK 的弹窗拦一次。
procedure CurStepChanged(CurStep: TSetupStep);
var
  resultCode: Integer;
  logPath: String;
begin
  if CurStep <> ssPostInstall then
    Exit;

  logPath := ExpandConstant('{localappdata}\LauncherVI\prereq.log');
  Exec(ExpandConstant('{tmp}\LauncherVI.Prereq.exe'), '--quiet', ExpandConstant('{app}'),
       SW_HIDE, ewWaitUntilTerminated, resultCode);
  if Exec(ExpandConstant('{tmp}\LauncherVI.Prereq.exe'), '--check --quiet', ExpandConstant('{app}'),
          SW_HIDE, ewWaitUntilTerminated, resultCode) and (resultCode = 0) then
  begin
    RuntimeReady := True;
    Exit;
  end;

  if not WizardSilent then
    if MsgBox('运行环境未补齐。请手动安装缺少的组件，再从开始菜单启动 Launcher VI。' + #13#10#13#10 +
           'Windows App Runtime 1.8 (x64)' + #13#10 +
           'https://aka.ms/windowsappsdk/1.8/1.8.260710003/windowsappruntimeinstall-x64.exe' + #13#10#13#10 +
           '.NET 8 桌面运行时 (x64)' + #13#10 +
           'https://dotnet.microsoft.com/download/dotnet/8.0' + #13#10#13#10 +
           'Visual C++ 运行库 (x64)' + #13#10 +
           'https://aka.ms/vs/17/release/vc_redist.x64.exe' + #13#10#13#10 +
           '诊断日志：' + logPath + #13#10#13#10 +
           '现在打开微软 Windows App SDK 下载页面吗？', mbError, MB_YESNO) = IDYES then
      ShellExec('open', 'https://learn.microsoft.com/windows/apps/windows-app-sdk/downloads-archive',
                '', '', SW_SHOWNORMAL, ewNoWait, resultCode);
end;
