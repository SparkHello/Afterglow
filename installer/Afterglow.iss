; Inno Setup 6.7.3+. A self-contained, x64 publish tree is required.
#ifndef SourceRoot
  #define SourceRoot AddBackslash(SourcePath) + "..\work\publish"
#endif
#ifndef OutputRoot
  #define OutputRoot AddBackslash(SourcePath) + "..\dist"
#endif
#if !FileExists(SourceRoot + "\Afterglow.exe") || !FileExists(SourceRoot + "\Afterglow.Agent.exe") || !FileExists(SourceRoot + "\Limiter\Afterglow.Limiter.exe")
  #error Expected desktop, agent and Limiter executables in SourceRoot.
#endif
#define Product "余迹 Afterglow"
#define Version "0.2.0"

[Setup]
AppId=Afterglow-15C73C1A-5B97-4E07-A379-9BA0D2E1C476
AppName={#Product}
AppVersion={#Version}
AppVerName={#Product} {#Version}
AppPublisher=Afterglow
VersionInfoVersion={#Version}.0
DefaultDirName={commonpf64}\Afterglow
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableWelcomePage=no
UsePreviousAppDir=no
UsePreviousTasks=no
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir={#OutputRoot}
OutputBaseFilename=Afterglow-Setup-{#Version}-x64
SetupIconFile=..\src\Afterglow\Afterglow.ico
UninstallDisplayIcon={app}\Afterglow.exe
WizardStyle=modern
Compression=lzma2/normal
SolidCompression=yes
CloseApplications=no
RestartApplications=no
SetupMutex=Global\Afterglow.Setup.15C73C1A
ChangesAssociations=no
Uninstallable=yes

[Files]
Source: "{#SourceRoot}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,*.log,*.tmp"

[Icons]
Name: "{commonprograms}\余迹 Afterglow"; Filename: "{app}\Afterglow.exe"; WorkingDir: "{app}"

[Registry]
Root: HKLM64; Subkey: "SOFTWARE\Afterglow\Install"; ValueType: string; ValueName: "PackageId"; ValueData: "Afterglow-15C73C1A-5B97-4E07-A379-9BA0D2E1C476"; Flags: uninsdeletevalue uninsdeletekeyifempty
Root: HKLM64; Subkey: "SOFTWARE\Afterglow\Install"; ValueType: string; ValueName: "OwnerSID"; ValueData: "{code:InstallOwner}"; Flags: uninsdeletevalue uninsdeletekeyifempty; AfterInstall: RegisterAgent

[Messages]
SetupAppTitle=安装
SetupWindowTitle=安装 %1
UninstallAppTitle=卸载
UninstallAppFullTitle=卸载 %1
ConfirmTitle=确认
ErrorTitle=错误
ButtonBack=上一步(&B)
ButtonNext=下一步(&N)
ButtonInstall=安装(&I)
ButtonOK=确定
ButtonCancel=取消
ButtonYes=是(&Y)
ButtonNo=否(&N)
ButtonFinish=完成(&F)
WelcomeLabel1=安装余迹 Afterglow
WelcomeLabel2=余迹帮助你了解应用关窗后的活动。%n%n安装会为当前 Windows 桌面用户注册一个按需启动的本地监测服务。余迹完全退出后，服务停止运行。%n%n程序将安装到受保护的 Program Files 文件夹。安装程序不会启动监测或修改其他应用的设置。
WizardReady=准备安装
ReadyLabel1=即将安装 [name]。
ReadyLabel2a=点击“安装”继续，或点击“上一步”查看说明。
ReadyLabel2b=点击“安装”继续。
ReadyMemoDir=安装目录
WizardPreparing=正在准备安装
PreparingDesc=正在检查 [name] 的安装环境。
WizardInstalling=正在安装
InstallingLabel=正在安装 [name]，请稍候。
FinishedHeadingLabel=余迹已安装
FinishedLabelNoIcons=安装完成。可从安装目录启动余迹。
FinishedLabel=从开始菜单打开“余迹 Afterglow”即可开始使用。%n%n关闭窗口后，余迹会留在托盘。选择“完全退出”可以停止监测。
ClickFinish=点击“完成”关闭安装程序。
ExitSetupTitle=退出安装
ExitSetupMessage=安装尚未完成。确定退出吗？
StatusCreateDirs=正在创建文件夹…
StatusExtractFiles=正在安装应用文件…
StatusCreateIcons=正在创建快捷方式…
StatusCreateRegistryEntries=正在注册按需监测服务…
StatusSavingUninstall=正在保存卸载信息…
StatusRunProgram=正在完成安装…
StatusRollback=正在撤销安装…
ConfirmUninstall=确定卸载 %1 并移除按需监测服务吗？%n%n保留本地历史、设置和自启动项备份。若要还原被禁用的启动项，请先在余迹中恢复。
UninstallStatusLabel=正在移除 %1，请稍候。
UninstalledAll=%1 已卸载。用户数据和自启动项备份已保留。
UninstalledMost=%1 的部分文件未能移除，请检查安装目录。
WizardUninstalling=正在卸载
StatusUninstalling=正在移除 %1…

[Code]
const
  MarkerKey = 'SOFTWARE\Afterglow\Install';
  MarkerId = 'Afterglow-15C73C1A-5B97-4E07-A379-9BA0D2E1C476';
  Svc = 'AfterglowMonitor';
  ServiceKey = 'SYSTEM\CurrentControlSet\Services\AfterglowMonitor';
  MissingService = 1060;
  ServiceStopped = 1;
  ServiceRunning = 4;
  ServiceQueryStatus = 4;
  ServiceStop = $20;
  ServiceDelete = $10000;
  WriteDacl = $40000;
  ReparsePoint = $400;

type
  { Inno Setup 6.7 runs Setup.e32 even in 64-bit installation mode. }
  NativeUInt = Cardinal;
  TTokenUserBuffer = record
    Sid: NativeUInt;
    Attr: Cardinal;
    Rest: array [0..95] of Byte;
  end;
  TServiceState = record
    SvcType, State, Accepted, ErrorCode, SpecificErrorCode, Checkpoint, WaitHint: Cardinal;
  end;

var
  OwnerSid: String;
  Upgrading, NewService, FinishedInstall: Boolean;

function GetShellWindow(): HWND;
  external 'GetShellWindow@user32.dll stdcall';
function WindowPID(Wnd: HWND; var ProcessId: Cardinal): Cardinal;
  external 'GetWindowThreadProcessId@user32.dll stdcall';
function OpenProcess(Access: Cardinal; Inherit: BOOL; Pid: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';
function OpenProcessToken(Process: THandle; Access: Cardinal; var Token: THandle): BOOL;
  external 'OpenProcessToken@advapi32.dll stdcall';
function TokenUser(Token: THandle; InfoClass: Cardinal; var Buffer: TTokenUserBuffer;
  Size: Cardinal; var Needed: Cardinal): BOOL;
  external 'GetTokenInformation@advapi32.dll stdcall';
function StringSid(Sid: NativeUInt; var Value: NativeUInt): BOOL;
  external 'ConvertSidToStringSidW@advapi32.dll stdcall';
function WideLength(P: NativeUInt): Integer;
  external 'lstrlenW@kernel32.dll stdcall';
function WideCopy(Destination: String; Source: NativeUInt; Len: Integer): NativeUInt;
  external 'lstrcpynW@kernel32.dll stdcall';
function FreeLocal(P: NativeUInt): NativeUInt;
  external 'LocalFree@kernel32.dll stdcall';
function Attributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function OpenExclusive(Path: String; Access, Share: Cardinal; Security: NativeUInt;
  Disposition, Flags: Cardinal; Template: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';
function OpenManager(Host, Database: NativeUInt; Access: Cardinal): THandle;
  external 'OpenSCManagerW@advapi32.dll stdcall';
function OpenAgent(Manager: THandle; Name: String; Access: Cardinal): THandle;
  external 'OpenServiceW@advapi32.dll stdcall';
function CreateAgent(Manager: THandle; Name, DisplayName: String;
  Access, ServiceType, StartType, ErrorControl: Cardinal; Exe: String;
  LoadGroup, TagId, Dependencies, Account, Password: NativeUInt): THandle;
  external 'CreateServiceW@advapi32.dll stdcall';
function CloseService(Handle: THandle): BOOL;
  external 'CloseServiceHandle@advapi32.dll stdcall';
function QueryState(Handle: THandle; var Status: TServiceState): BOOL;
  external 'QueryServiceStatus@advapi32.dll stdcall';
function SendControl(Handle: THandle; Control: Cardinal; var Status: TServiceState): BOOL;
  external 'ControlService@advapi32.dll stdcall';
function RemoveService(Handle: THandle): BOOL;
  external 'DeleteService@advapi32.dll stdcall';
function MakeDescriptor(Text: String; Revision: Cardinal; var Descriptor: NativeUInt; Size: NativeUInt): BOOL;
  external 'ConvertStringSecurityDescriptorToSecurityDescriptorW@advapi32.dll stdcall';
function SetAgentSecurity(Handle: THandle; Info: Cardinal; Descriptor: NativeUInt): BOOL;
  external 'SetServiceObjectSecurity@advapi32.dll stdcall';

function FixedRoot: String;
begin
  Result := ExpandConstant('{commonpf64}\Afterglow');
end;

function AgentCommand: String;
begin
  Result := '"' + FixedRoot + '\Afterglow.Agent.exe" --owner ' + OwnerSid;
end;

function InstallOwner(Param: String): String;
begin
  Result := OwnerSid;
end;

function ValidOwner(Value: String): Boolean;
var I: Integer;
begin
  Result := False;
  if (Length(Value) < 15) or (Length(Value) > 184) then Exit;
  if (Pos('S-1-5-21-', Value) <> 1) and (Pos('S-1-12-1-', Value) <> 1) then Exit;
  for I := 3 to Length(Value) do
    if not (((Value[I] >= '0') and (Value[I] <= '9')) or (Value[I] = '-')) then Exit;
  Result := True;
end;

{ Resolve the current desktop shell in this session, not the elevated setup account.
  If the shell cannot be identified, do not assign privileges to a guessed SID. }
function DesktopUser: String;
var
  Pid, Needed: Cardinal;
  Token, Process: THandle;
  Buffer: TTokenUserBuffer;
  Ptr: NativeUInt;
  Len: Integer;
  Value: String;
  Wnd: HWND;
begin
  Result := '';
  Wnd := GetShellWindow();
  if Wnd = 0 then Exit;
  if WindowPID(Wnd, Pid) = 0 then Exit;
  Process := OpenProcess($1000, False, Pid);
  if Process = 0 then Exit;
  try
    if not OpenProcessToken(Process, 8, Token) then Exit;
    try
      if not TokenUser(Token, 1, Buffer, SizeOf(Buffer), Needed) then Exit;
      if not StringSid(Buffer.Sid, Ptr) then Exit;
      try
        Len := WideLength(Ptr);
        if (Len < 1) or (Len > 184) then Exit;
        SetLength(Value, Len + 1);
        WideCopy(Value, Ptr, Len + 1);
        SetLength(Value, Len);
        if ValidOwner(Value) then Result := Value;
      finally
        FreeLocal(Ptr);
      end;
    finally
      CloseHandle(Token);
    end;
  finally
    CloseHandle(Process);
  end;
end;

function HasMarker(var RegisteredSid: String): Boolean;
var Identity: String;
begin
  Result := RegQueryStringValue(HKLM64, MarkerKey, 'PackageId', Identity) and
    (Identity = MarkerId) and RegQueryStringValue(HKLM64, MarkerKey, 'OwnerSID', RegisteredSid)
    and ValidOwner(RegisteredSid);
end;

function KnownAgent: Boolean;
var
  Path, Account, RegisteredSid: String;
  ServiceType, Start: Cardinal;
begin
  Result := HasMarker(RegisteredSid) and (RegisteredSid = OwnerSid) and
    RegQueryStringValue(HKLM64, ServiceKey, 'ImagePath', Path) and (CompareText(Path, AgentCommand) = 0) and
    RegQueryStringValue(HKLM64, ServiceKey, 'ObjectName', Account) and (CompareText(Account, 'LocalSystem') = 0) and
    RegQueryDWordValue(HKLM64, ServiceKey, 'Type', ServiceType) and (ServiceType = $10) and
    RegQueryDWordValue(HKLM64, ServiceKey, 'Start', Start) and (Start = 3);
end;

function SafeTree(Path: String): Boolean;
var Entry: TFindRec;
begin
  Result := False;
  if (Attributes(Path) and ReparsePoint) <> 0 then Exit;
  if FindFirst(AddBackslash(Path) + '*', Entry) then
  try
    repeat
      if (Entry.Name <> '.') and (Entry.Name <> '..') then begin
        if (Entry.Attributes and ReparsePoint) <> 0 then Exit;
        if (Entry.Attributes and $10) <> 0 then
          if not SafeTree(AddBackslash(Path) + Entry.Name) then Exit;
      end;
    until not FindNext(Entry);
  finally
    FindClose(Entry);
  end;
  Result := True;
end;

function Busy(Exe: String): Boolean;
var H: THandle;
begin
  Result := False;
  if not FileExists(Exe) then Exit;
  H := OpenExclusive(Exe, $40000000, 0, 0, 3, 0, 0);
  Result := H = THandle(-1);
  if not Result then CloseHandle(H);
end;

procedure EnsureUiClosed;
begin
  if CheckForMutexes('Local\Afterglow.Shell.' + OwnerSid) or
    Busy(FixedRoot + '\Afterglow.exe') or Busy(FixedRoot + '\Limiter\Afterglow.Limiter.exe') then
    RaiseException('请先在托盘选择“完全退出”，等待限网助手退出后再继续。');
end;

procedure WaitStopped(Service: THandle);
var Status: TServiceState;
    I: Integer;
    Requested: Boolean;
begin
  Requested := False;
  for I := 1 to 80 do begin
    if not QueryState(Service, Status) then RaiseException('无法复核监测服务状态。');
    if Status.State = ServiceStopped then Exit;
    if (Status.State = ServiceRunning) and not Requested then begin
      if not SendControl(Service, 1, Status) then
        if DLLGetLastError() <> 1062 then RaiseException('无法停止监测服务。');
      Requested := True;
    end;
    Sleep(150);
  end;
  RaiseException('监测服务未及时停止。请稍后重试。');
end;

procedure PrepareService(Removing: Boolean);
var
  Manager, Service: THandle;
  Access: Cardinal;
  I: Integer;
begin
  Manager := OpenManager(0, 0, 1);
  if Manager = 0 then RaiseException('无法连接 Windows 服务管理器。');
  try
    Access := ServiceQueryStatus or ServiceStop;
    if Removing then Access := Access or ServiceDelete;
    Service := OpenAgent(Manager, Svc, Access);
    if Service = 0 then begin
      if DLLGetLastError() <> MissingService then RaiseException('无法确认同名服务的归属。');
      if RegKeyExists(HKLM64, ServiceKey) then RaiseException('检测到同名服务记录，已停止操作。');
      Exit;
    end;
    try
      if not Upgrading or not KnownAgent then RaiseException('已有同名服务，或监测服务的配置与本安装不符。已停止操作。');
      EnsureUiClosed;
      WaitStopped(Service);
      for I := 1 to 20 do begin
        if not Busy(FixedRoot + '\Afterglow.Agent.exe') then Break;
        Sleep(100);
      end;
      if Busy(FixedRoot + '\Afterglow.Agent.exe') then RaiseException('监测进程正在退出，请稍后重试。');
      if Removing then begin
        if not KnownAgent then RaiseException('服务配置已变化，无法确认归属。');
        if not RemoveService(Service) then RaiseException('未能移除监测服务。');
      end;
    finally
      CloseService(Service);
    end;
    if Removing then begin
      for I := 1 to 30 do begin
        if not RegKeyExists(HKLM64, ServiceKey) then Exit;
        Sleep(100);
      end;
      RaiseException('服务正在等待系统释放，请关闭服务管理器后重试卸载。');
    end;
  finally
    CloseService(Manager);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var RegisteredSid: String;
begin
  Result := '';
  try
    if (CompareText(ExpandConstant('{app}'), FixedRoot) <> 0) or
        ((Attributes(ExpandConstant('{commonpf64}')) and ReparsePoint) <> 0) then
      RaiseException('监测服务只能安装到受保护的 Program Files\Afterglow。');
    OwnerSid := DesktopUser;
    if OwnerSid = '' then RaiseException('无法确认桌面用户。请登录 Windows 后从桌面启动安装程序。');
    Upgrading := HasMarker(RegisteredSid);
    if Upgrading then begin
      if RegisteredSid <> OwnerSid then RaiseException('当前安装属于其他桌面用户。请使用原账户升级。');
      if not SafeTree(FixedRoot) then RaiseException('安装目录不可用或包含重定向。已停止升级。');
    end else begin
      if RegKeyExists(HKLM64, MarkerKey) or FileExists(FixedRoot) or DirExists(FixedRoot) or
         (Attributes(FixedRoot) <> Cardinal(-1)) or
         FileExists(ExpandConstant('{commonprograms}\余迹 Afterglow.lnk')) then
        RaiseException('发现未确认归属的目录、快捷方式或安装记录。不会覆盖已有内容。');
    end;
    EnsureUiClosed;
    PrepareService(False);
  except
    Result := GetExceptionMessage;
  end;
end;

procedure RegisterAgent;
var
  Manager, Service: THandle;
  Sd: NativeUInt;
  Dacl: String;
begin
  if not FileExists(FixedRoot + '\Afterglow.Agent.exe') or not SafeTree(FixedRoot) then
    RaiseException('服务文件未完成安装或目录不安全。');
  Manager := OpenManager(0, 0, 3);
  if Manager = 0 then RaiseException('无法打开 Windows 服务管理器。');
  try
    Service := OpenAgent(Manager, Svc, WriteDacl or ServiceQueryStatus);
    if Service = 0 then begin
      if DLLGetLastError() <> MissingService then RaiseException('无法核对监测服务。');
      Service := CreateAgent(Manager, Svc, '余迹 · 本地流量监测',
        WriteDacl or ServiceQueryStatus or ServiceDelete, $10, 3, 1, AgentCommand, 0, 0, 0, 0, 0);
      if Service = 0 then RaiseException('无法注册监测服务，请检查安装权限。');
      NewService := True;
    end else if not Upgrading then begin
      CloseService(Service);
      RaiseException('同名服务刚刚出现，已停止安装。');
    end;
    try
      if not KnownAgent then RaiseException('服务路径、所有者或启动类型未通过复查。');
      { SYSTEM + Administrators: full service control. Desktop owner: query status + start only. }
      Dacl := 'D:P(A;;0x000F01FF;;;SY)(A;;0x000F01FF;;;BA)(A;;LCRP;;;' + OwnerSid + ')';
      if not MakeDescriptor(Dacl, 1, Sd, 0) then RaiseException('无法生成服务权限。');
      try
        if not SetAgentSecurity(Service, 4, Sd) then RaiseException('未能设置服务权限。');
      finally
        FreeLocal(Sd);
      end;
    finally
      CloseService(Service);
    end;
  finally
    CloseService(Manager);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then FinishedInstall := True;
end;

procedure DeinitializeSetup;
var Manager, Service: THandle;
    Path: String;
begin
  { Only clean up a service this exact failed setup created. Never remove an upgrade target. }
  if not NewService or FinishedInstall then Exit;
  Manager := OpenManager(0, 0, 1);
  if Manager = 0 then Exit;
  try
    Service := OpenAgent(Manager, Svc, ServiceDelete);
    if Service <> 0 then
    try
      if RegQueryStringValue(HKLM64, ServiceKey, 'ImagePath', Path) and (CompareText(Path, AgentCommand) = 0) then
        if not RemoveService(Service) then Log('Afterglow service rollback incomplete.');
    finally
      CloseService(Service);
    end;
  finally
    CloseService(Manager);
  end;
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
begin
  if Step <> usUninstall then Exit;
  Upgrading := HasMarker(OwnerSid);
  if not Upgrading or (CompareText(ExpandConstant('{app}'), FixedRoot) <> 0) or not SafeTree(FixedRoot) then
    RaiseException('无法核对余迹安装目录或所有者。不会删除任何文件。');
  EnsureUiClosed;
  PrepareService(True);
end;
