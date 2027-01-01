; Build with Build-RuntimeSetup.ps1
[Setup]
AppName=瓦语离线运行库
WizardStyle=modern
SetupIconFile=..\src\Wayu\Assets\Wayu.ico
AppPublisher=Wayu
AppPublisherURL=https://github.com/wxt328345174/Wayu
VersionInfoCompany=Wayu
VersionInfoProductName=瓦语离线运行库
VersionInfoDescription=瓦语离线运行库安装程序
AppVersion={#WayuVersion}
VersionInfoVersion={#WayuVersion}.0
VersionInfoProductVersion={#WayuVersion}
CreateAppDir=no
Uninstallable=no
CreateUninstallRegKey=no
DisableProgramGroupPage=yes
DisableDirPage=yes
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
OutputDir={#Output}
#ifdef WayuCheck
OutputBaseFilename=TestRuntimeSetup
PrivilegesRequired=lowest
#else
OutputBaseFilename=Wayu-Runtime-Setup
PrivilegesRequired=admin
#endif

[Languages]
Name: "zhcn"; MessagesFile: "{#Chinese}"

[Messages]
FinishedLabel=运行库检查与安装已完成。现在可以运行瓦语安装包或解压运行 ZIP 版。

[Files]
Source: "{#DesktopFile}"; Flags: dontcopy nocompression
Source: "{#VcFile}"; Flags: dontcopy nocompression

[Code]
const
  DesktopHash = '{#DesktopHash}';
  VcHash = '{#VcHash}';
  NetRoot = 'SOFTWARE\dotnet\Setup\InstalledVersions\x64';
  VcRoot = 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
var
  RuntimePage: TOutputProgressWizardPage;
  RestartPending: Boolean;

function IsRelease10(const Version: String): Boolean;
var
  Patch: Integer;
begin
  Patch := StrToIntDef(Copy(Version, 6, Length(Version)), -1);
  Result := (Patch >= 0) and (Version = '10.0.' + IntToStr(Patch));
end;

function HasDesktop: Boolean;
var
  Base, V: String;
  Versions: TArrayOfString;
  I: Integer;
begin
  Result := False;
  if not RegQueryStringValue(HKLM32, NetRoot, 'InstallLocation', Base) then
    Base := ExpandConstant('{commonpf64}\dotnet');
  if not RegGetValueNames(HKLM32, NetRoot + '\sharedfx\Microsoft.WindowsDesktop.App', Versions) then exit;
  Base := AddBackslash(Base);
  for I := 0 to GetArrayLength(Versions) - 1 do begin
    V := Versions[I];
    if IsRelease10(V) and FileExists(Base + 'shared\Microsoft.WindowsDesktop.App\' + V + '\PresentationFramework.dll')
      and FileExists(Base + 'shared\Microsoft.NETCore.App\' + V + '\coreclr.dll') then begin
      Result := True;
      exit;
    end;
  end;
end;

function VcSupported(Major, Minor, Build: Cardinal): Boolean;
begin
  Result := (Major > 14) or ((Major = 14) and ((Minor > 44) or ((Minor = 44) and (Build >= 35211))));
end;

function HasVC: Boolean;
var
  Installed, Major, Minor, Build: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, VcRoot, 'Installed', Installed) and (Installed = 1)
    and RegQueryDWordValue(HKLM64, VcRoot, 'Major', Major)
    and RegQueryDWordValue(HKLM64, VcRoot, 'Minor', Minor)
    and RegQueryDWordValue(HKLM64, VcRoot, 'Bld', Build)
    and VcSupported(Major, Minor, Build)
    and FileExists(ExpandConstant('{sys}\msvcp140.dll')) and FileExists(ExpandConstant('{sys}\vcruntime140_1.dll'));
end;

procedure InitializeWizard;
begin
  RuntimePage := CreateOutputProgressPage('安装运行库', '正在校验并安装微软运行库。');
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  Missing: String;
begin
  Missing := '';
  if not HasDesktop then Missing := Missing + NewLine + Space + '.NET 10 桌面运行时 x64';
  if not HasVC then Missing := Missing + NewLine + Space + 'Visual C++ v14 x64 运行库';
  if Missing <> '' then
    Result := '以下组件已包含在本离线包中，无需联网下载。安装后可能需要重启电脑。' + Missing
  else
    Result := '所需的运行库均已安装，可直接运行瓦语安装包或 ZIP 版。';
end;

function RuntimeResult(const Title: String; ExitCode: Integer; Detected: Boolean): String;
begin
  Result := '';
  if ExitCode = 3010 then RestartPending := True
  else if (ExitCode <> 0) and (ExitCode <> 1638) then
    Result := Title + ' 安装未完成，返回代码 ' + IntToStr(ExitCode) + '。请重启后重试，或从微软官方下载对应运行库手动修复。'
  else if not Detected then
    Result := '未检测到 ' + Title + '，请重启电脑后重试。';
end;

function InstallRuntime(const Name, Title, SHA: String): String;
var
  Folder, Path: String;
#ifndef WayuCheck
  ExitCode: Integer;
  Detected: Boolean;
#endif
begin
  Folder := ExpandConstant('{tmp}');
  Path := AddBackslash(Folder) + Name;
  RuntimePage.SetText('正在提取并校验 ' + Title, '');
  { The build verifies the Microsoft signature. Check the exact signed bytes
    locally, without querying certificate servers or invoking PowerShell. }
  if not FileExists(Path) then ExtractTemporaryFile(Name);
  Result := Title + ' 文件校验失败。请重新获取完整的瓦语安装包。';
  if CompareText(GetSHA256OfFile(Path), SHA) <> 0 then begin
    Log('Runtime hash mismatch: ' + Name);
    exit;
  end;
  Log('Verified runtime: ' + Name);
#ifdef WayuCheck
  Log('Runtime simulated install: ' + Name);
  Result := RuntimeResult(Title, 0, True);
#else
  RuntimePage.SetText('正在安装 ' + Title, '请稍候。');
  Result := '无法启动 ' + Title + ' 安装程序。';
  if not Exec(Path, '/install /passive /norestart', Folder,
              SW_SHOW, ewWaitUntilTerminated, ExitCode) then exit;
  Log('Runtime exit: ' + Name + ' ' + IntToStr(ExitCode));
  if Name = 'desktop.exe' then Detected := HasDesktop else Detected := HasVC;
  Result := RuntimeResult(Title, ExitCode, Detected);
#endif
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  NeedDesktop, NeedVc: Boolean;
#ifdef WayuCheck
  Scenario: String;
#endif
begin
  Result := '';
  NeedDesktop := not HasDesktop;
  NeedVc := not HasVC;
  Log('Desktop needed: ' + IntToStr(Ord(NeedDesktop)) + ', VC needed: ' + IntToStr(Ord(NeedVc)));
#ifdef WayuCheck
  if not IsRelease10('10.0.0') or IsRelease10('10.0.1-preview') or IsRelease10('9.0.5') or
     not VcSupported(14,44,35211) or VcSupported(14,43,35000) or VcSupported(14,44,35210) then
    RaiseException('Runtime condition check failed');
  if (RuntimeResult('test', 0, False) = '') or (RuntimeResult('test', 1638, True) <> '') or
     (RuntimeResult('test', 1638, False) = '') or (RuntimeResult('test', 1603, True) = '') or
     (RuntimeResult('test', 3010, False) <> '') or not RestartPending then
    RaiseException('Runtime exit code check failed');
  RestartPending := False;
  Scenario := ExpandConstant('{param:RUNTIMETEST|both}');
  NeedDesktop := (Scenario = 'both') or (Scenario = 'desktop') or (Scenario = 'corrupt');
  NeedVc := (Scenario = 'both') or (Scenario = 'vc') or (Scenario = 'corrupt');
  if Scenario = 'corrupt' then
    if not SaveStringToFile(ExpandConstant('{tmp}\desktop.exe'), 'invalid', False) then
      RaiseException('Cannot prepare corrupt test fixture');
#endif
  if not (NeedDesktop or NeedVc) then exit;
  RuntimePage.Show;
  try
    try
      if NeedDesktop then Result := InstallRuntime('desktop.exe', '.NET 10 桌面运行时 x64', DesktopHash);
      if NeedVc and (Result = '') then Result := InstallRuntime('vc.exe', 'Visual C++ v14 x64', VcHash);
    except
      Log('Runtime extraction or installation failed: ' + GetExceptionMessage);
      Result := '无法读取或安装运行库，请检查磁盘空间和安装包完整性后重试。';
    end;
  finally
    RuntimePage.Hide;
  end;
end;

function NeedRestart: Boolean;
begin
  Result := RestartPending;
end;
