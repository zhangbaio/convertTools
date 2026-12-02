#define AppName "TikTok 短剧助手"
#ifndef PackageId
#define PackageId "TikTok.ShortDramaAssistant"
#endif

[Setup]
AppId={#PackageId}.Installer
AppName={#AppName}
AppVersion={#AppVersion}
DefaultDirName={code:GetDefaultInstallDir}
DisableWelcomePage=yes
DisableDirPage=no
DisableProgramGroupPage=yes
DirExistsWarning=no
AllowRootDirectory=no
AllowNetworkDrive=no
AllowUNCPath=no
UsePreviousAppDir=no
Uninstallable=no
CloseApplications=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
MinVersion=10.0
WizardStyle=modern
SetupIconFile={#AppIconFile}
SetupMutex={#PackageId}.Installer
Compression=none

[Messages]
SetupAppTitle=安装程序
SetupWindowTitle=%1 安装向导
ErrorTitle=安装失败
ButtonBack=< 上一步(&B)
ButtonNext=下一步(&N) >
ButtonInstall=安装(&I)
ButtonOK=确定
ButtonCancel=取消
ButtonFinish=完成(&F)
ButtonBrowse=浏览(&R)...
ButtonNewFolder=新建文件夹
BrowseDialogTitle=选择安装目录
BrowseDialogLabel=请选择一个专用安装目录。
SelectDirDesc=选择安装目录
SelectDirLabel3=安装程序将把 [name] 安装到以下目录。
SelectDirBrowseLabel=点击「浏览」选择文件夹。请先退出正在运行的短剧助手。
ReadyLabel1=即将安装 [name]。
ReadyLabel2a=点击「安装」继续，或点击「上一步」更改设置。
ReadyLabel2b=点击「安装」继续。
ReadyMemoDir=安装目录
PreparingDesc=正在准备安装 [name]，请稍候。
InstallingLabel=正在安装 [name]，请稍候。
FinishedHeadingLabel=[name] 安装完成
FinishedLabelNoIcons=可以从桌面或开始菜单打开 [name]。
ExitSetupTitle=退出安装
ExitSetupMessage=是否退出安装向导？

[Files]
Source: "{#InstallerPayload}"; DestDir: "{tmp}"; DestName: "VelopackSetup.exe"; Flags: dontcopy

[Code]
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#PackageId}';

function IsVelopackInstall(Directory: String): Boolean;
var
  Metadata: AnsiString;
begin
  Result := (Directory <> '') and
    FileExists(AddBackslash(Directory) + 'Update.exe') and
    LoadStringFromFile(AddBackslash(Directory) + 'current\sq.version', Metadata) and
    (Pos('<id>{#PackageId}</id>', Metadata) > 0);
end;

function GetInstalledDir: String;
var
  Directory: String;
begin
  Result := '';
  if RegQueryStringValue(HKCU, UninstallKey, 'InstallLocation', Directory) and IsVelopackInstall(Directory) then
    Result := RemoveBackslashUnlessRoot(Directory)
  else
  begin
    Directory := ExpandConstant('{localappdata}\{#PackageId}');
    if IsVelopackInstall(Directory) then
      Result := Directory;
  end;
end;

function GetDefaultInstallDir(Param: String): String;
begin
  Result := GetInstalledDir;
  if Result = '' then
    Result := ExpandConstant('{localappdata}\{#PackageId}');
end;

procedure InitializeWizard;
begin
  if GetInstalledDir <> '' then
  begin
    WizardForm.DirEdit.ReadOnly := True;
    WizardForm.DirBrowseButton.Enabled := False;
    WizardForm.SelectDirBrowseLabel.Caption := '已检测到自动更新版，将沿用现有安装目录。请先退出客户端。';
  end;
end;

function DirectoryHasEntries(Directory: String): Boolean;
var
  Entry: TFindRec;
begin
  Result := False;
  if FindFirst(AddBackslash(Directory) + '*', Entry) then
  begin
    try
      repeat
        if (Entry.Name <> '.') and (Entry.Name <> '..') then
        begin
          Result := True;
          Exit;
        end;
      until not FindNext(Entry);
    finally
      FindClose(Entry);
    end;
  end;
end;

function ValidateDestination(Directory: String): String;
var
  InstalledDir, DataDir: String;
begin
  Result := '';
  InstalledDir := GetInstalledDir;
  DataDir := GetEnv('USERPROFILE');
  if (DataDir <> '') and PathStartsWith(AddBackslash(Directory), AddBackslash(DataDir) + '.tiktok_publisher\', True) then
    Result := '请选择其他安装目录。本地账号和记录存放在该目录。'
  else if (InstalledDir <> '') and not PathSame(Directory, InstalledDir) then
    Result := '已安装自动更新版。请沿用现有安装目录：' + InstalledDir
  else if (InstalledDir = '') and DirectoryHasEntries(Directory) then
    Result := '所选目录已有文件，请选择一个空目录或新建专用文件夹。';
end;

function SelectedInstallDir: String;
begin
  Result := RemoveBackslashUnlessRoot(ExpandFileName(WizardDirValue));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  ErrorMessage: String;
begin
  Result := True;
  if CurPageID = wpSelectDir then
  begin
    ErrorMessage := ValidateDestination(SelectedInstallDir);
    if ErrorMessage <> '' then
    begin
      SuppressibleMsgBox(ErrorMessage, mbError, MB_OK, IDOK);
      Result := False;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Directory, Parameters, InstalledVersion: String;
  ExitCode: Integer;
begin
  Directory := SelectedInstallDir;
  Result := ValidateDestination(Directory);
  if Result <> '' then
    Exit;

  try
    ExtractTemporaryFile('VelopackSetup.exe');
  except
    Result := '提取安装程序失败。请检查临时目录的可用空间。';
    Exit;
  end;
  Parameters := '--installto ' + AddQuotes(Directory);
  if WizardSilent then
    Parameters := Parameters + ' --silent';
  if not Exec(ExpandConstant('{tmp}\VelopackSetup.exe'), Parameters, '', SW_SHOWNORMAL, ewWaitUntilTerminated, ExitCode) then
    Result := '无法启动安装程序：' + SysErrorMessage(ExitCode)
  else if ExitCode <> 0 then
    Result := '安装程序未完成，退出码为 ' + IntToStr(ExitCode) + '。'
  else if not IsVelopackInstall(Directory) or
    not RegQueryStringValue(HKCU, UninstallKey, 'DisplayVersion', InstalledVersion) or
    (InstalledVersion <> '{#AppVersion}') then
    Result := '未检测到 {#AppVersion} 安装成功。请退出客户端后重试。';
end;
