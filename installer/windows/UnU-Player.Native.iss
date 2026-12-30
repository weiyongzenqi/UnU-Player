; UnU-Player Windows 原生版用户级安装脚本（Inno Setup）
; 编码：UTF-8 无 BOM；仅用 Edit/Write 工具修改，避免 PowerShell 默认编码破坏中文。
; 编译变量：AppVersion / AppArch / AppImage / OutputDir / IconFile / ArchAllowed / ArchInstallMode

#define AppName "UnU-Player"
#define AppPublisher "UnU-Player"
#define AppExeName "UnU-Player.exe"

#ifndef AppArch
  #define AppArch "x64"
#endif

#ifndef ArchAllowed
  #define ArchAllowed "x64os"
#endif

#ifndef ArchInstallMode
  #define ArchInstallMode "x64os"
#endif

#ifndef MinVersion
  #define MinVersion "10.0.17763"
#endif

#ifndef AppImage
  #define AppImage "..\..\tools\artifacts\windows\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\..\tools\artifacts\windows\installers"
#endif

#ifndef IconFile
  #define IconFile "..\..\desktopApp\icons\icon.ico"
#endif

[Setup]
AppId={{A720D50A-E10E-4C63-BDE2-B4D37D10E606}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\UnU-Player
DefaultGroupName=UnU-Player
PrivilegesRequired=lowest
MinVersion={#MinVersion}
ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#ArchInstallMode}
DisableDirPage=yes
DisableProgramGroupPage=yes
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes
Uninstallable=yes
UninstallFilesDir={app}\uninstall
UninstallDisplayIcon={app}\{#AppExeName}
OutputDir={#OutputDir}
OutputBaseFilename=UnU-Player-Setup-{#AppVersion}-{#AppArch}
SetupIconFile={#IconFile}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.*
RestartApplications=no
AlwaysRestart=no
RestartIfNeededByRun=no
AppMutex=UnUPlayerDesktop_A720D50AE10E4C63BDE2B4D37D10E606
ChangesAssociations=no
ChangesEnvironment=no

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Messages]
OnlyOnTheseArchitectures=此安装包仅适用于以下处理器架构的 Windows：%n%n%1%n%n请下载与系统架构匹配的 UnU-Player 安装包。

[Tasks]
Name: "startmenuicon"; Description: "创建开始菜单快捷方式"; GroupDescription: "创建快捷方式："
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "创建快捷方式："; Flags: unchecked

[InstallDelete]
; 仅清理旧 JVM 版/旧原生版在安装目录内的应用自有旧组件与快捷方式；不触碰用户数据根。
Type: filesandordirs; Name: "{app}\app"
Type: filesandordirs; Name: "{app}\runtime"
Type: filesandordirs; Name: "{app}\licenses"
; 旧平铺布局的根目录依赖与语言资源目录；紧凑布局的依赖全部位于 app\ 下。
Type: filesandordirs; Name: "{app}\Microsoft.UI.Xaml"
Type: filesandordirs; Name: "{app}\*-*"
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.winmd"
Type: files; Name: "{app}\*.pri"
Type: files; Name: "{app}\*.json"
Type: files; Name: "{app}\*.exe"
Type: files; Name: "{app}\*.pdb"
Type: files; Name: "{app}\portable.flag"
Type: files; Name: "{userprograms}\UnU-Player\UnU-Player.lnk"
Type: files; Name: "{userdesktop}\UnU-Player.lnk"
Type: dirifempty; Name: "{userprograms}\UnU-Player"

[Files]
; package-native.ps1 暂存安装器镜像（x64 为根目录入口 + app\ 紧凑布局）。安装版不携带便携标记，许可仍取自仓库。
Source: "{#AppImage}\*"; DestDir: "{app}"; Excludes: "portable.flag,*.pdb,*.dbg,*.ilk,*.map,data\*,logs\*,cache\*,screenshots\*,temp\*,fonts\*,测试媒体\*,smoke-result.json,playback-history.json*,manual-match-cache.json*,settings.json*,library.db*,\LICENSE.txt,\THIRD-PARTY-LICENSES.txt,\licenses\WindowsAppSDK-*.txt"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "..\..\THIRD-PARTY-LICENSES.txt"; DestDir: "{app}"; DestName: "THIRD-PARTY-LICENSES.txt"; Flags: ignoreversion
Source: "..\..\windows\licenses\WindowsAppSDK-License.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion
Source: "..\..\windows\licenses\WindowsAppSDK-ML-License.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion
Source: "..\..\windows\licenses\WindowsAppSDK-Notice.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\UnU-Player\UnU-Player"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: startmenuicon
Name: "{userdesktop}\UnU-Player"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[UninstallDelete]
Type: dirifempty; Name: "{userprograms}\UnU-Player"

[Code]
const
  VideoExtensionCount = 18;
  OpenWithProgId = 'UnU-Player.Video';

var
  DeleteUserData: Boolean;

function HasCommandLineSwitch(const ExpectedSwitch: String): Boolean;
var
  Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
  begin
    if CompareText(ParamStr(Index), ExpectedSwitch) = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function VideoExtension(Index: Integer): String;
begin
  case Index of
    0: Result := '.mp4';
    1: Result := '.mkv';
    2: Result := '.webm';
    3: Result := '.avi';
    4: Result := '.mov';
    5: Result := '.flv';
    6: Result := '.m4v';
    7: Result := '.mpg';
    8: Result := '.mpeg';
    9: Result := '.m2ts';
    10: Result := '.ts';
    11: Result := '.mts';
    12: Result := '.vob';
    13: Result := '.ogv';
    14: Result := '.3gp';
    15: Result := '.wmv';
    16: Result := '.rm';
    17: Result := '.rmvb';
  else
    Result := '';
  end;
end;

procedure DeleteOwnedKeyIfExists(const SubKey: String);
begin
  if RegKeyExists(HKCU, SubKey) then
  begin
    if not RegDeleteKeyIncludingSubkeys(HKCU, SubKey) then
      Log('未能删除应用自有注册表键: HKCU\' + SubKey)
  end;
end;

procedure CleanupDefaultPlayerRegistration;
var
  Index: Integer;
  ExtensionKey: String;
begin
  if RegValueExists(HKCU, 'Software\RegisteredApplications', 'UnU-Player') then
  begin
    if not RegDeleteValue(HKCU, 'Software\RegisteredApplications', 'UnU-Player') then
      Log('未能删除 RegisteredApplications 中的 UnU-Player 值');
  end;
  DeleteOwnedKeyIfExists('Software\UnU-Player\Capabilities');
  DeleteOwnedKeyIfExists('Software\UnU-Player');
  DeleteOwnedKeyIfExists('Software\Classes\UnU-Player.Video');
  DeleteOwnedKeyIfExists('Software\Classes\Applications\UnU-Player.exe');
  for Index := 0 to VideoExtensionCount - 1 do
  begin
    ExtensionKey := 'Software\Classes\' + VideoExtension(Index);
    if RegValueExists(HKCU, ExtensionKey + '\OpenWithProgids', OpenWithProgId) then
    begin
      if not RegDeleteValue(HKCU, ExtensionKey + '\OpenWithProgids', OpenWithProgId) then
        Log('未能删除 OpenWithProgids 中的 UnU-Player.Video 值: ' + ExtensionKey);
    end;
    // 仅删除变空的本应用创建子键/扩展名键；非空键由 RegDeleteKeyIfEmpty 拒绝删除。
    RegDeleteKeyIfEmpty(HKCU, ExtensionKey + '\OpenWithProgids');
    RegDeleteKeyIfEmpty(HKCU, ExtensionKey);
  end;
end;

function CurrentLocalAppDataDir: String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandConstant('{localappdata}'));
end;

function ExpectedUserDataDir: String;
begin
  Result := AddBackslash(CurrentLocalAppDataDir) + 'UnU-Player';
end;

function IsExpectedUserDataDir(const TargetPath: String): Boolean;
var
  NormalizedTarget: String;
begin
  NormalizedTarget := RemoveBackslashUnlessRoot(TargetPath);
  Result :=
    (CompareText(NormalizedTarget, ExpectedUserDataDir) = 0) and
    (CompareText(ExtractFileDir(NormalizedTarget), CurrentLocalAppDataDir) = 0) and
    (CompareText(ExtractFileName(NormalizedTarget), 'UnU-Player') = 0);
end;

function RemainingSummary(const TargetPath: String): String;
var
  FindRec: TFindRec;
  Count: Integer;
begin
  Result := '';
  if not DirExists(TargetPath) then Exit;
  if FindFirst(AddBackslash(TargetPath) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          if Count >= 8 then
          begin
            Result := Result + ', ...';
            Break;
          end;
          if Result <> '' then Result := Result + ', ';
          Result := Result + FindRec.Name;
          Count := Count + 1;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function DeleteDirectoryWithRetry(const TargetPath: String): Boolean;
var
  Attempt: Integer;
begin
  Result := True;
  for Attempt := 1 to 3 do
  begin
    if not DirExists(TargetPath) then Exit;
    if DelTree(TargetPath, True, True, True) then Exit;
    if Attempt < 3 then Sleep(250);
  end;
  Result := not DirExists(TargetPath);
end;

procedure ReportUserDataDeleteFailure(const TargetPath: String);
var
  Remaining: String;
  ErrorMessage: String;
begin
  Remaining := RemainingSummary(TargetPath);
  ErrorMessage := '未能完整删除 UnU-Player 用户数据：' + TargetPath;
  if Remaining <> '' then
    ErrorMessage := ErrorMessage + #13#10 + '剩余项：' + Remaining;
  Log(ErrorMessage);
  if not UninstallSilent then
    MsgBox(ErrorMessage, mbError, MB_OK);
end;

function IsExpectedTempDir(const TargetPath: String): Boolean;
var
  NormalizedTarget: String;
begin
  NormalizedTarget := RemoveBackslashUnlessRoot(TargetPath);
  Result :=
    (CompareText(NormalizedTarget, AddBackslash(ExpectedUserDataDir) + 'temp') = 0) and
    (CompareText(ExtractFileDir(NormalizedTarget), ExpectedUserDataDir) = 0) and
    (CompareText(ExtractFileName(NormalizedTarget), 'temp') = 0);
end;

procedure CleanupUserTempDir;
var
  TempPath: String;
begin
  TempPath := AddBackslash(ExpectedUserDataDir) + 'temp';
  if not IsExpectedTempDir(TempPath) then
  begin
    ReportUserDataDeleteFailure(TempPath);
    Exit;
  end;
  if DirExists(TempPath) and (not DeleteDirectoryWithRetry(TempPath)) then
    ReportUserDataDeleteFailure(TempPath);
end;

function InitializeUninstall: Boolean;
var
  Choice: Integer;
begin
  Result := True;
  DeleteUserData := False;

  if UninstallSilent then
  begin
    DeleteUserData := HasCommandLineSwitch('/DELETEUSERDATA') and not HasCommandLineSwitch('/KEEPDATA');
    Exit;
  end;

  Choice := MsgBox(
    '是否同时删除当前用户的媒体库、WebDAV 连接、设置、海报缓存和日志？' + #13#10 + #13#10 +
    '选择“是”将删除：' + ExpectedUserDataDir + #13#10 +
    '选择“否”将保留全部用户数据（临时文件仍会被清理）。' + #13#10 +
    '选择“取消”将停止卸载。',
    mbConfirmation,
    MB_YESNOCANCEL or MB_DEFBUTTON2);

  if Choice = IDYES then
    DeleteUserData := True
  else if Choice = IDNO then
    DeleteUserData := False
  else
    Result := False;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  TargetPath: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    // 仅清理本应用自有默认播放器注册项，不触碰 UserChoice 或其他应用的关联。
    CleanupDefaultPlayerRegistration;
    Exit;
  end;
  if CurUninstallStep <> usPostUninstall then
    Exit;

  if not DeleteUserData then
  begin
    CleanupUserTempDir;
    Exit;
  end;

  TargetPath := ExpectedUserDataDir;
  if not IsExpectedUserDataDir(TargetPath) then
  begin
    ReportUserDataDeleteFailure(TargetPath);
    Exit;
  end;

  // 先清理临时目录，确保即使数据根删除因占用部分失败也不残留 temp。
  CleanupUserTempDir;
  if DirExists(TargetPath) and (not DeleteDirectoryWithRetry(TargetPath)) then
    ReportUserDataDeleteFailure(TargetPath);
end;

function UninstallNeedRestart: Boolean;
begin
  Result := False;
end;
