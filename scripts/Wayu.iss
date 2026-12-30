; Build with scripts/Build-Setup.ps1. The test build never starts a prerequisite.
[Setup]
AppId=Wayu
AppName=瓦语
AppVersion={#WayuVersion}
AppPublisher=Wayu
AppPublisherURL=https://github.com/wxt328345174/Wayu
AppSupportURL=https://github.com/wxt328345174/Wayu/issues
VersionInfoCompany=Wayu
VersionInfoProductName=瓦语
VersionInfoDescription=瓦语安装程序
VersionInfoVersion={#WayuVersion}.0
VersionInfoProductVersion={#WayuVersion}
SetupIconFile=..\src\Wayu\Assets\Wayu.ico
UninstallDisplayIcon={app}\Wayu.exe
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
DisableProgramGroupPage=yes
DisableDirPage=yes
UsePreviousAppDir=no
CloseApplications=no
RestartApplications=no
OutputDir={#Output}
#ifdef WayuCheck
OutputBaseFilename=TestSetup
PrivilegesRequired=lowest
DefaultDirName={#Output}\test-install
AppMutex=Local\WayuCheck{#TestId}
Uninstallable=no
CreateUninstallRegKey=no
#else
OutputBaseFilename=Wayu-{#WayuVersion}-Setup
PrivilegesRequired=admin
DefaultDirName={autopf}\Wayu
AppMutex=Local\WayuSubtitlesDesktop
Uninstallable=not PortableUpdate
CreateUninstallRegKey=not PortableUpdate
#endif

[Languages]
Name: "zhcn"; MessagesFile: "{#Chinese}"

[Messages]
SetupAppRunningError=瓦语正在运行。请右击托盘里的瓦语图标，选「退出瓦语」，再继续安装。
UninstallAppRunningError=请先从托盘退出瓦语，再继续卸载。
FinishedLabel=瓦语已安装。队友字幕或向游戏播报需要 SAR 虚拟声卡；未安装时可在「翻译设置 → 语音设备」直接安装。请从开始菜单打开瓦语。

[InstallDelete]
; Updates retire old OCR files through the backup transaction.
Type: files; Name: "{app}\Clipper2Lib.dll"; Check: not Updating
Type: files; Name: "{app}\RapidOcrNet.dll"; Check: not Updating
Type: files; Name: "{app}\licenses\Clipper2.txt"; Check: not Updating
Type: files; Name: "{app}\licenses\RapidOcrNet.txt"; Check: not Updating
Type: files; Name: "{app}\Microsoft.Windows.SDK.NET.dll"; Check: not Updating
Type: files; Name: "{app}\WinRT.Runtime.dll"; Check: not Updating
Type: files; Name: "{app}\licenses\CsWinRT.txt"; Check: not Updating
Type: files; Name: "{app}\licenses\WindowsSdk.rtf"; Check: not Updating

[Files]
#include FileList

#ifndef WayuCheck
[Tasks]
Name: "desktopicon"; Description: "在桌面创建快捷方式"; Flags: unchecked

[Icons]
Name: "{commonprograms}\瓦语"; Filename: "{app}\Wayu.exe"; WorkingDir: "{app}"; Check: not Updating
Name: "{commondesktop}\瓦语"; Filename: "{app}\Wayu.exe"; WorkingDir: "{app}"; Tasks: desktopicon; Check: not Updating

[Run]
Filename: "{app}\Wayu.exe"; WorkingDir: "{app}"; Flags: nowait runascurrentuser; Check: Updating and not RestartPending
#endif

[Code]
const
  DesktopUrl = '{#DesktopUrl}';
  VcUrl = '{#VcUrl}';
  DesktopHash = '{#DesktopHash}';
  VcHash = '{#VcHash}';
  SarName = 'SynchronousAudioRouter-0.14.0.433-x64.msi';
  SarHash = 'CC3A22C972927CE7C0773118D79EF2E0369B700D12607AEBC77959C552255DE6';
  SarUpgrade = '{8CAE7FD4-4469-4CC1-BA9A-76C00FBB5E05}';
  NetRoot = 'SOFTWARE\dotnet\Setup\InstalledVersions\x64';
  VcRoot = 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
var
  Downloads: TDownloadWizardPage;
  RuntimePage: TOutputProgressWizardPage;
  SarPage: TInputOptionWizardPage;
  RestartRequired: Boolean;
  Backup: String;
  Originals, Added: TStringList;
  Committed: Boolean;

function RestartPending: Boolean;
begin
  Result := RestartRequired;
end;

function PortableUpdate: Boolean;
begin
  Result := ExpandConstant('{param:WAYUUPDATE}') = 'portable';
end;

function Updating: Boolean;
begin
  Result := PortableUpdate or (ExpandConstant('{param:WAYUUPDATE}') = 'installed');
end;

function MsiEnumRelatedProducts(Upgrade: String; Reserved, Index: Cardinal; Buffer: String): Cardinal;
  external 'MsiEnumRelatedProductsW@msi.dll stdcall';

function SarAbsent: Boolean;
var
  Product: String;
begin
  { Fail closed on an existing, partial, or different SAR installation. Never
    downgrade/repair a shared driver from the ordinary Wayu installer. }
  Result := False;
  try
    Product := StringOfChar(#0, 39);
    Result := not FileExists(ExpandConstant('{sys}\drivers\SynchronousAudioRouter.sys'))
      and not RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\SynchronousAudioRouter')
      and not RegKeyExists(HKLM64, 'SOFTWARE\Synchronous Audio Router')
      and (MsiEnumRelatedProducts(SarUpgrade, 0, 0, Product) = 259);
  except
    Log('SAR inventory unavailable; skip optional installation.');
  end;
end;

function ShouldInstallSar(IsUpdate, IsSilent, Selected, Absent: Boolean): Boolean;
begin
  Result := not IsUpdate and not IsSilent and Selected and Absent;
end;

function SarResult(Code: Integer): String;
begin
  Result := '';
  if (Code = 3010) or (Code = 1641) then RestartRequired := True
  else if Code = 1602 then Result := '已取消 SAR 安装。仍可使用文字、按键翻译或本机试听。'
  else if Code <> 0 then Result := 'SAR 安装未完成（' + IntToStr(Code) + '）。可稍后在瓦语中重试；其他功能不受影响。';
end;

procedure ProcessSar;
var
  Source, Path, Notice: String;
  Absent, Selected, Silent: Boolean;
  Code: Integer;
#ifdef WayuCheck
  Scenario: String;
#endif
begin
  { Both a legacy /SILENT update and a manual silent deployment only deliver
    the signed bytes. The app offers the optional installation separately. }
  if Updating then begin
    Log('SAR optional installation skipped.');
    exit;
  end;
#ifndef WayuCheck
  if WizardSilent then begin
    Log('SAR optional installation skipped.');
    exit;
  end;
#endif
  Absent := SarAbsent;
  Selected := SarPage.Values[0];
  Silent := WizardSilent;
#ifdef WayuCheck
  Scenario := ExpandConstant('{param:SARTEST|skip}');
  Absent := Scenario <> 'present';
  Selected := Scenario <> 'declined';
  Silent := Scenario = 'skip';
  if ShouldInstallSar(True,False,True,True) or ShouldInstallSar(False,True,True,True) or
     ShouldInstallSar(False,False,False,True) or ShouldInstallSar(False,False,True,False) or
     not ShouldInstallSar(False,False,True,True) then RaiseException('SAR consent condition check failed.');
#endif
  if not ShouldInstallSar(Updating, Silent, Selected, Absent) then begin
    Log('SAR optional installation skipped.');
    exit;
  end;
  Source := ExpandConstant('{app}\drivers\') + SarName;
  Path := ExpandConstant('{tmp}\') + SarName;
  Notice := 'SAR 文件校验失败。请使用完整的瓦语安装包；其他功能不受影响。';
  try
    { Copy into the installer's private temporary directory and check the exact
      original signed bytes; no network download or driver security changes. }
    if FileCopy(Source, Path, True) then begin
#ifdef WayuCheck
      if Scenario = 'corrupt' then SaveStringToFile(Path, 'invalid', False);
#endif
      if CompareText(GetSHA256OfFile(Path), SarHash) = 0 then begin
        Log('Verified embedded SAR MSI.');
#ifdef WayuCheck
        Code := 0;
        if Scenario = 'reboot' then Code := 3010;
        if Scenario = 'cancel' then Code := 1602;
        if Scenario = 'failed' then Code := 1603;
        Notice := SarResult(Code);
        Log('SAR simulated exit: ' + IntToStr(Code));
#else
        if not SarAbsent then Notice := '' else begin
          if Exec(ExpandConstant('{sys}\msiexec.exe'), '/i "' + Path + '" /passive /norestart',
                  ExpandConstant('{tmp}'), SW_SHOW, ewWaitUntilTerminated, Code) then
            Notice := SarResult(Code)
          else Notice := '无法打开 SAR 安装程序。可稍后在瓦语中安装。';
        end;
#endif
      end else Log('SAR MSI hash mismatch.');
    end;
  except
    Log('SAR optional component failed.');
    Notice := 'SAR 安装未完成，可稍后在瓦语中安装。';
  end;
  if Notice <> '' then begin
    Log(Notice);
#ifndef WayuCheck
    MsgBox(Notice, mbInformation, MB_OK);
#endif
  end;
end;

function InitializeSetup: Boolean;
var
  I: Integer;
begin
  Result := True;
  if not Updating then exit;
  { Let the parent finish stopping capture and saving settings before AppMutex is checked. }
  for I := 1 to 300 do begin
#ifdef WayuCheck
    if not CheckForMutexes('Local\WayuCheck{#TestId}') then exit;
#else
    if not CheckForMutexes('Local\WayuSubtitlesDesktop') then exit;
#endif
    Sleep(100);
  end;
  MsgBox('瓦语尚未退出，已停止更新。请退出后重试。', mbError, MB_OK);
  Result := False;
end;

function Attributes(Path: String): Integer;
  external 'GetFileAttributesW@kernel32.dll stdcall';

procedure SaveOriginal(Name: String);
var
  Source, Parent, Saved: String;
begin
  Source := ExpandConstant('{app}\') + Name;
  Parent := Source;
  while Length(Parent) > Length(ExpandConstant('{app}')) do begin
    if (Attributes(Parent) <> -1) and ((Attributes(Parent) and $400) <> 0) then
      RaiseException('更新目录中存在链接，请手动更新。');
    Parent := ExtractFileDir(Parent);
  end;
  if not FileExists(Source) then begin
    Added.Add(Name);
    exit;
  end;
  Saved := Backup + '\' + Name;
  if not ForceDirectories(ExtractFileDir(Saved)) then RaiseException('无法创建备份子目录。');
  if not RenameFile(Source, Saved) then RaiseException('无法备份程序文件，请关闭占用文件的程序后重试。');
  Originals.Add(Name);
end;

procedure RetireOriginal(Name: String);
begin
  if FileExists(ExpandConstant('{app}\') + Name) then SaveOriginal(Name);
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if Updating and (Step = ssInstall) then begin
    if (Attributes(ExpandConstant('{app}')) and $400) <> 0 then
      RaiseException('更新目录为链接，请手动更新。');
#ifndef WayuCheck
    if CheckForMutexes('Local\WayuSubtitlesDesktop') then RaiseException('瓦语正在运行，已停止更新。');
#endif
    Backup := ExpandConstant('{app}\Wayu-backup-') + GetDateTimeString('yyyymmddhhnnss', '-', ':');
    if not CreateDir(Backup) then RaiseException('无法创建备份目录，已停止更新。');
    Originals := TStringList.Create;
    Added := TStringList.Create;
    { Only touch the exact payload. A portable directory may contain unrelated user files. }
#include BackupList
#ifdef WayuCheck
    { Force a real write error after Wayu.dll has been replaced. }
    if ExpandConstant('{param:FAILUPDATE}') = '1' then
      CreateDir(ExpandConstant('{app}\Wayu.deps.json'));
#endif
  end;
  if Step = ssPostInstall then begin
    if Updating then Committed := True;
    ProcessSar;
  end;
end;

procedure DeinitializeSetup;
var
  I: Integer;
  Saved, Target: String;
  Failed: Boolean;
begin
  if Originals = nil then exit;
#ifdef WayuCheck
  if ExpandConstant('{param:FAILUPDATE}') = '1' then RemoveDir(ExpandConstant('{app}\Wayu.deps.json'));
#endif
  Failed := False;
  if not Committed then
    for I := 0 to Added.Count - 1 do begin
      Target := ExpandConstant('{app}\') + Added[I];
      if FileExists(Target) and not DeleteFile(Target) then Failed := True;
    end;
  for I := 0 to Originals.Count - 1 do begin
    Saved := Backup + '\' + Originals[I];
    Target := ExpandConstant('{app}\') + Originals[I];
    if Committed then DeleteFile(Saved)
    else begin
      if FileExists(Target) then DeleteFile(Target);
      if not RenameFile(Saved, Target) then Failed := True;
    end;
  end;
  if Failed then MsgBox('恢复未完成，原文件保存在 ' + Backup, mbError, MB_OK)
  else begin
    for I := 0 to Originals.Count - 1 do begin
      Target := ExtractFileDir(Backup + '\' + Originals[I]);
      while (Target <> Backup) and RemoveDir(Target) do Target := ExtractFileDir(Target);
    end;
    RemoveDir(Backup);
  end;
  Originals.Free;
  Added.Free;
end;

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
  SarPage := CreateInputOptionPage(wpSelectTasks, '虚拟声卡（可选）',
    '用于队友字幕和游戏内语音播报', '可跳过，之后也能在瓦语中离线安装。只看文字、按键复制和本机试听无需安装。',
    False, False);
  SarPage.Add('安装 SAR 虚拟声卡（官方签名驱动）');
  SarPage.Values[0] := False;
  Downloads := CreateDownloadPage('下载运行库', '正在从微软官方按需下载缺失的运行库，已安装用户会自动跳过。', nil);
  RuntimePage := CreateOutputProgressPage('安装运行库', '正在校验并安装微软运行库。');
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID <> SarPage.ID then exit;
  Result := Updating or WizardSilent;
  if not Result then Result := not SarAbsent;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  Missing: String;
begin
  Missing := '';
  if not HasDesktop then Missing := Missing + NewLine + Space + '.NET 10 桌面运行时 x64';
  if not HasVC then Missing := Missing + NewLine + Space + 'Visual C++ v14 x64 运行库';
  Result := MemoDirInfo + NewLine + NewLine;
  if Missing <> '' then
    Result := Result + '以下组件将从微软官方按需联网下载并校验后安装。若无法联网，请先在瓦语教程下载并安装离线运行库包（Wayu-Runtime-Setup.exe）。安装后可能需要重启电脑。' + Missing
  else
    Result := Result + '所需的运行库均已安装。';
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
  if ShouldInstallSar(Updating, WizardSilent, SarPage.Values[0], SarAbsent) then
    Result := Result + NewLine + NewLine + '可选组件：SAR 虚拟声卡（不会重新安装已有驱动）。';
  Result := Result + NewLine + NewLine + '安装完成后，云端翻译和语音识别需要网络和你自己的 API 密钥，可能产生费用。';
end;

function RuntimeResult(const Title: String; ExitCode: Integer; Detected: Boolean): String;
begin
  Result := '';
  if ExitCode = 3010 then begin
    RestartRequired := True;
#ifndef WayuCheck
    if Updating then MsgBox('请重启电脑后再打开瓦语。', mbInformation, MB_OK);
#endif
  end
  else if (ExitCode <> 0) and (ExitCode <> 1638) then
    Result := Title + ' 安装未完成，返回代码 ' + IntToStr(ExitCode) + '。请重启后重试，或用离线运行库包（Wayu-Runtime-Setup.exe）或微软官方安装程序修复。'
  else if not Detected then
    Result := '未检测到 ' + Title + '，请重启电脑后重试。';
end;

procedure QueueRuntimes(NeedDesktop, NeedVc: Boolean);
begin
  Downloads.Clear;
  if NeedDesktop then Downloads.Add(DesktopUrl, 'desktop.exe', DesktopHash);
  if NeedVc then Downloads.Add(VcUrl, 'vc.exe', VcHash);
  Log('Runtime queue prepared.');
end;

function AcquireRuntimes(NeedDesktop, NeedVc: Boolean): String;
var
  Canceled: Boolean;
#ifdef WayuCheck
  Scenario: String;
#endif
begin
  Result := '';
  Canceled := False;
  try
    QueueRuntimes(NeedDesktop, NeedVc);
#ifdef WayuCheck
    if (Copy(DesktopUrl, 1, 8) <> 'https://') or (Copy(VcUrl, 1, 8) <> 'https://') or
       (Length(DesktopHash) <> 64) or (Length(VcHash) <> 64) then RaiseException('Invalid pins');
    Scenario := ExpandConstant('{param:RUNTIMETEST}');
    if Scenario = 'retry' then QueueRuntimes(NeedDesktop, NeedVc);
    Canceled := Scenario = 'cancel';
    if Canceled or (Scenario = 'download_fail') then RaiseException('Simulated transfer failure');
    if NeedDesktop then begin
      if not SaveStringToFile(ExpandConstant('{tmp}\desktop.exe'), 'desktop', False) then RaiseException('Fixture failed');
      Log('Runtime staged: desktop.exe');
    end;
    if Scenario = 'second_fail' then RaiseException('Simulated second transfer failure');
    if NeedVc then
      if not SaveStringToFile(ExpandConstant('{tmp}\vc.exe'), 'vc', False) then RaiseException('Fixture failed');
    if Scenario = 'corrupt' then
      if not SaveStringToFile(ExpandConstant('{tmp}\desktop.exe'), 'invalid', False) then RaiseException('Fixture failed');
#else
    Downloads.Show;
    try
      Downloads.Download;
    finally
      Downloads.Hide;
    end;
#endif
  except
#ifndef WayuCheck
    Canceled := Downloads.AbortedByUser;
#endif
    if Canceled then begin
      Log('Runtime download canceled.');
      Result := '已取消运行库下载，安装已停止。';
    end else begin
      Log('Runtime download failed: ' + GetExceptionMessage);
      Result := '运行库下载或校验未完成。请检查网络后重试，或先安装瓦语教程中的离线运行库包（Wayu-Runtime-Setup.exe）或微软官方运行库后再运行本安装程序。' + #13#10 + GetExceptionMessage;
    end;
  end;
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
  RuntimePage.SetText('正在校验 ' + Title, '');
  { The build verifies the Microsoft signature. Check the exact signed bytes
    locally, without querying certificate servers or invoking PowerShell. }
  Result := Title + ' 文件校验失败。请重试或先安装离线运行库包（Wayu-Runtime-Setup.exe）。';
  if not FileExists(Path) then begin
    Log('Runtime file missing: ' + Name);
    exit;
  end;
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
  DesktopSHA, VcSHA: String;
#ifdef WayuCheck
  Scenario: String;
#endif
begin
  Result := '';
  if Updating and ((CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{param:DIR}')), ExpandConstant('{app}')) <> 0)
     or not FileExists(ExpandConstant('{app}\Wayu.exe')) or not FileExists(ExpandConstant('{app}\Wayu.dll'))) then begin
    Result := '找不到原程序目录，已停止更新。';
    exit;
  end;
  DesktopSHA := DesktopHash;
  VcSHA := VcHash;
  NeedDesktop := not HasDesktop;
  NeedVc := not HasVC;
  Log('Desktop needed: ' + IntToStr(Ord(NeedDesktop)) + ', VC needed: ' + IntToStr(Ord(NeedVc)));
#ifdef WayuCheck
  if not IsRelease10('10.0.0') or IsRelease10('10.0.1-preview') or IsRelease10('9.0.5') or
     not VcSupported(14,44,35211) or VcSupported(14,43,35000) or VcSupported(14,44,35210) then
    RaiseException('Runtime condition check failed');
  if (RuntimeResult('test', 0, False) = '') or (RuntimeResult('test', 1638, True) <> '') or
     (RuntimeResult('test', 1638, False) = '') or (RuntimeResult('test', 1603, True) = '') or
     (RuntimeResult('test', 3010, False) <> '') or not RestartRequired then
    RaiseException('Runtime exit code check failed');
  RestartRequired := False;
  Scenario := ExpandConstant('{param:RUNTIMETEST|both}');
  NeedDesktop := (Scenario <> 'none') and (Scenario <> 'vc');
  NeedVc := (Scenario <> 'none') and (Scenario <> 'desktop');
  if Scenario <> 'corrupt' then DesktopSHA := GetSHA256OfString('desktop');
  VcSHA := GetSHA256OfString('vc');
#endif
  if not (NeedDesktop or NeedVc) then exit;
  Result := AcquireRuntimes(NeedDesktop, NeedVc);
  if Result <> '' then exit;
  RuntimePage.Show;
  try
    try
      if NeedDesktop then Result := InstallRuntime('desktop.exe', '.NET 10 桌面运行时 x64', DesktopSHA);
      if NeedVc and (Result = '') then Result := InstallRuntime('vc.exe', 'Visual C++ v14 x64', VcSHA);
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
  Result := RestartRequired;
end;

#ifndef WayuCheck
function InitializeUninstall: Boolean;
var
  ResultCode: Integer;
begin
  Result := True;
  if FileExists(ExpandConstant('{app}\audio-host\Wayu.AudioHost.exe')) then begin
    Result := Exec(ExpandConstant('{app}\audio-host\Wayu.AudioHost.exe'),
      '--uninstall', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Result := Result and (ResultCode = 0);
    if not Result then
      MsgBox('音频服务未确认停止。请先在瓦语中停用虚拟设备，然后重试卸载。', mbError, MB_OK);
  end;
end;
#endif
