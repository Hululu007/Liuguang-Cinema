#define MyAppName "流光影院"
#ifndef MyAppVersion
  #define MyAppVersion "1.9.1"
#endif
#ifndef MyBaseVersion
  #define MyBaseVersion ""
#endif
#ifndef PublishRoot
  #define PublishRoot "..\artifacts\update-patch"
#endif
#ifndef MyAppId
  #define MyAppId "{{C5F4C5D7-89F2-4D33-A0FC-34DC04A7A60D}"
#endif
#ifndef MyAppIdRaw
  #define MyAppIdRaw "{C5F4C5D7-89F2-4D33-A0FC-34DC04A7A60D}"
#endif
#define MyAppPublisher "Liuguang Cinema Contributors"
#define MyAppURL "https://github.com/binchen6/Liuguang-Cinema"
#define MyAppExeName "TV.exe"

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion} 增量更新
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={localappdata}\Programs\流光影院
DefaultGroupName={#MyAppName}
UsePreviousAppDir=yes
UsePreviousGroup=yes
PrivilegesRequired=lowest
Uninstallable=no
CreateUninstallRegKey=no
OutputBaseFilename=TV-Update-x64
InternalCompressLevel=none
SolidCompression=no
Compression=lzma2/fast
LZMADictionarySize=4096
LZMANumFastBytes=32
LZMAUseSeparateProcess=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\src\TV\Assets\App.ico
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName} (Liuguang Cinema)
VersionInfoDescription={#MyAppName}增量更新程序
VersionInfoCopyright=Copyright (c) {#MyAppPublisher}
MinVersion=10.0.17763
CloseApplications=force
CloseApplicationsFilter=TV.exe,TV.dll,clrjit.dll,coreclr.dll,hostfxr.dll,hostpolicy.dll,catvod-engine.jar,java.exe,python.exe,libvlc.dll,libvlccore.dll
RestartApplications=no
SetupLogging=no
#ifdef EnableSignTool
SignTool=signtool
#endif

[Languages]
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Files]
Source: "{#PublishRoot}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

#ifdef DeleteInclude
#include DeleteInclude
#endif

[Registry]
; 与完整安装包保持文件关联及图标路径完全同步（不设置 uninsdelete，避免破坏原卸载记录）
Root: HKCU; Subkey: "Software\Classes\TV.Video"; ValueType: string; ValueData: "流光影院视频"; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\TV.Video\DefaultIcon"; ValueType: string; ValueData: "{app}\{#MyAppExeName},0"; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\TV.Video\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.mp4\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.m4v\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.mkv\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.webm\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.avi\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.mov\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.ts\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.m2ts\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.mts\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.flv\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.f4v\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.wmv\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.asf\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.mpg\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.mpeg\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.vob\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.3gp\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.3g2\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.rm\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.rmvb\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.ogv\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget

[Icons]
; 仅重写已存在的开始菜单 / 桌面快捷方式以强制刷新软件图标，绝不擅自创建用户未勾选的快捷方式
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Check: GroupShortcutExists
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Check: DesktopShortcutExists

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall; Check: ShouldRelaunchAfterUpdate

[Code]
const
  GenericWrite = $40000000;
  DeleteAccess = $00010000;
  CreateNew = 1;
  OpenExisting = 3;
  DeleteOnClose = $04000000;
  AccessDenied = 5;
  SHCNE_UPDATEITEM = $00002000;
  SHCNE_ASSOCCHANGED = $08000000;
  SHCNF_IDLIST = $0000;
  SHCNF_PATHW = $0005;
  SHCNF_FLUSH = $1000;

function CreateFileW(const FileName: String; DesiredAccess, ShareMode: Cardinal;
  SecurityAttributes: THandle; CreationDisposition, FlagsAndAttributes: Cardinal;
  TemplateFile: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';

function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

procedure SHChangeNotify(EventId: LongInt; Flags: LongWord; Item1, Item2: LongWord);
  external 'SHChangeNotify@shell32.dll stdcall';

procedure SHChangeNotifyPath(EventId: LongInt; Flags: LongWord; const Item1: String; Item2: LongWord);
  external 'SHChangeNotify@shell32.dll stdcall';

function RegisteredInstallTarget: Boolean;
var
  InstalledPath: String;
begin
  Result := RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#MyAppIdRaw}_is1',
    'InstallLocation', InstalledPath) and
    (CompareText(AddBackslash(InstalledPath), AddBackslash(ExpandConstant('{app}'))) = 0);
end;

function GroupShortcutExists: Boolean;
begin
  Result := RegisteredInstallTarget and FileExists(ExpandConstant('{group}\{#MyAppName}.lnk'));
end;

function DesktopShortcutExists: Boolean;
begin
  Result := RegisteredInstallTarget and FileExists(ExpandConstant('{autodesktop}\{#MyAppName}.lnk'));
end;

procedure UpdateExistingUninstallMetadata;
var
  KeyPath, VersionStr, MajorPart, MinorPart, Rest: String;
  DotPos, MajorNum, MinorNum: Integer;
begin
  KeyPath := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#MyAppIdRaw}_is1';
  if not RegisteredInstallTarget then exit;

  VersionStr := '{#MyAppVersion}';
  RegWriteStringValue(HKCU, KeyPath, 'DisplayName', '{#MyAppName} ' + VersionStr);
  RegWriteStringValue(HKCU, KeyPath, 'DisplayVersion', VersionStr);
  RegWriteStringValue(HKCU, KeyPath, 'DisplayIcon', ExpandConstant('{app}\{#MyAppExeName}'));
  RegWriteStringValue(HKCU, KeyPath, 'InstallDate', GetDateTimeString('yyyymmdd', #0, #0));

  DotPos := Pos('.', VersionStr);
  if DotPos > 1 then
  begin
    MajorPart := Copy(VersionStr, 1, DotPos - 1);
    Rest := Copy(VersionStr, DotPos + 1, Length(VersionStr));
    DotPos := Pos('.', Rest);
    if DotPos > 1 then MinorPart := Copy(Rest, 1, DotPos - 1) else MinorPart := Rest;
    MajorNum := StrToIntDef(MajorPart, -1);
    MinorNum := StrToIntDef(MinorPart, -1);
    if MajorNum >= 0 then
    begin
      RegWriteDWordValue(HKCU, KeyPath, 'MajorVersion', MajorNum);
      RegWriteDWordValue(HKCU, KeyPath, 'VersionMajor', MajorNum);
    end;
    if MinorNum >= 0 then
    begin
      RegWriteDWordValue(HKCU, KeyPath, 'MinorVersion', MinorNum);
      RegWriteDWordValue(HKCU, KeyPath, 'VersionMinor', MinorNum);
    end;
  end;
end;

procedure RefreshShellIcons;
var
  ExePath, IcoPath, GroupLink, DesktopLink, TaskbarLink: String;
begin
  ExePath := ExpandConstant('{app}\{#MyAppExeName}');
  IcoPath := ExpandConstant('{app}\Assets\App.ico');
  GroupLink := ExpandConstant('{group}\{#MyAppName}.lnk');
  DesktopLink := ExpandConstant('{autodesktop}\{#MyAppName}.lnk');
  TaskbarLink := ExpandConstant('{userappdata}\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\{#MyAppName}.lnk');

  if FileExists(ExePath) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW or SHCNF_FLUSH, ExePath, 0);
  if FileExists(IcoPath) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW or SHCNF_FLUSH, IcoPath, 0);
  if FileExists(GroupLink) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW or SHCNF_FLUSH, GroupLink, 0);
  if FileExists(DesktopLink) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW or SHCNF_FLUSH, DesktopLink, 0);
  if FileExists(TaskbarLink) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW or SHCNF_FLUSH, TaskbarLink, 0);

  SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST or SHCNF_FLUSH, 0, 0);
end;

function HasCommandLineSwitch(const SwitchName: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    if CompareText(ParamStr(I), SwitchName) = 0 then
    begin
      Result := True;
      exit;
    end;
  end;
end;

function HasDirCommandLineSwitch: Boolean;
var
  I: Integer;
  Arg: String;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    Arg := Uppercase(Trim(ParamStr(I)));
    if Pos('/DIR=', Arg) = 1 then
    begin
      Result := True;
      exit;
    end;
  end;
end;

function IsPollutedOrTempInstallDir(const Dir: String): Boolean;
var
  Lower: String;
begin
  Lower := Lowercase(AddBackslash(Trim(Dir)));
  Result :=
    (Pos('\artifacts\qa-', Lower) > 0) or
    (Pos('\artifacts\publish-', Lower) > 0) or
    (Pos('\artifacts\installer-', Lower) > 0) or
    (Pos('\artifacts\tmp\', Lower) > 0) or
    (Pos('\appdata\local\temp\', Lower) > 0) or
    (Pos('\windows\temp\', Lower) > 0) or
    (Pos('\qa-211-installer-results', Lower) > 0);
end;

function TryResolveInstallDirFromShortcut(const LinkPath: String; var FoundDir: String): Boolean;
var
  ShellObj, ShortcutObj: Variant;
  TargetExe, CandidateDir: String;
begin
  Result := False;
  if not FileExists(LinkPath) then exit;
  try
    ShellObj := CreateOleObject('WScript.Shell');
    ShortcutObj := ShellObj.CreateShortcut(LinkPath);
    TargetExe := Trim(String(ShortcutObj.TargetPath));
    if (TargetExe <> '') and FileExists(TargetExe) and
       (CompareText(ExtractFileName(TargetExe), '{#MyAppExeName}') = 0) then
    begin
      CandidateDir := RemoveBackslash(ExtractFileDir(TargetExe));
      if (CandidateDir <> '') and (not IsPollutedOrTempInstallDir(CandidateDir)) then
      begin
        FoundDir := CandidateDir;
        Result := True;
      end;
    end;
  except
    Result := False;
  end;
end;

procedure InitializeWizard;
var
  CurrentDir, DefaultDir, RecoveredDir: String;
begin
  if HasDirCommandLineSwitch then exit;
  CurrentDir := RemoveBackslash(Trim(WizardForm.DirEdit.Text));
  DefaultDir := RemoveBackslash(ExpandConstant('{localappdata}\Programs\{#MyAppName}'));
  if IsPollutedOrTempInstallDir(CurrentDir) or
     ((CompareText(CurrentDir, DefaultDir) <> 0) and (not FileExists(AddBackslash(CurrentDir) + '{#MyAppExeName}'))) then
  begin
    RecoveredDir := '';
    if not TryResolveInstallDirFromShortcut(ExpandConstant('{userprograms}\{#MyAppName}\{#MyAppName}.lnk'), RecoveredDir) then
      TryResolveInstallDirFromShortcut(ExpandConstant('{autodesktop}\{#MyAppName}.lnk'), RecoveredDir);
    if RecoveredDir = '' then
      RecoveredDir := DefaultDir;
    Log('Sanitized stale/temporary previous install directory "' + CurrentDir + '" -> "' + RecoveredDir + '"');
    WizardForm.DirEdit.Text := RecoveredDir;
  end;
end;

function ShouldRelaunchAfterUpdate: Boolean;
begin
  Result := (not HasCommandLineSwitch('/VERYSILENT')) and (not HasCommandLineSwitch('/NORELAUNCH'));
end;

function CheckFileUnlocked(const FilePath: String; out ErrorCode: Integer): Boolean;
var
  Handle: THandle;
begin
  Result := True;
  ErrorCode := 0;
  if not FileExists(FilePath) then exit;
  Handle := CreateFileW(FilePath, GenericWrite or DeleteAccess, 0, 0, OpenExisting, 0, 0);
  if Handle = THandle(-1) then
  begin
    ErrorCode := DLLGetLastError;
    Result := False;
    exit;
  end;
  CloseHandle(Handle);
end;

function WaitForAppExecutableUnlock: String;
var
  Files: TArrayOfString;
  AppDir, LockedPath: String;
  Attempt, I, ErrorCode, LockedError: Integer;
begin
  Result := '';
  AppDir := AddBackslash(ExpandConstant('{app}'));
  SetArrayLength(Files, 11);
  Files[0] := '{#MyAppExeName}';
  Files[1] := 'TV.dll';
  Files[2] := 'clrjit.dll';
  Files[3] := 'coreclr.dll';
  Files[4] := 'hostfxr.dll';
  Files[5] := 'hostpolicy.dll';
  Files[6] := 'runtime\catvod-engine.jar';
  Files[7] := 'runtime\java\bin\java.exe';
  Files[8] := 'runtime\python\python.exe';
  Files[9] := 'libvlc\win-x64\libvlc.dll';
  Files[10] := 'libvlc\win-x64\libvlccore.dll';

  for Attempt := 1 to 40 do
  begin
    LockedPath := '';
    LockedError := 0;
    for I := 0 to GetArrayLength(Files) - 1 do
    begin
      if (LockedPath = '') and not CheckFileUnlocked(AppDir + Files[I], ErrorCode) then
      begin
        LockedPath := Files[I];
        LockedError := ErrorCode;
      end;
    end;
    if LockedPath = '' then exit;
    if Attempt < 40 then Sleep(160);
  end;

  Result := '无法替换仍被占用或不可写的文件：' + AppDir + LockedPath + #13#10 +
    'Windows 错误 ' + IntToStr(LockedError) + '（' + SysErrorMessage(LockedError) + '）。' + #13#10 +
    '请关闭占用该文件的程序后重试。';
  Log(Result);
end;

function ReadManifestVersion(const ManifestPath: String): String;
var
  Lines: TArrayOfString;
  I: Integer;
  Line: String;
begin
  Result := '';
  if not FileExists(ManifestPath) then exit;
  if not LoadStringsFromFile(ManifestPath, Lines) then exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Trim(Lines[I]);
    if Pos('# version=', Line) = 1 then
    begin
      Result := Trim(Copy(Line, Length('# version=') + 1, Length(Line)));
      exit;
    end;
  end;
end;

function CheckInstallDirectory: String;
var
  Directory, ProbePath, InstalledVersion, ManifestVer: String;
  Handle: THandle;
  ErrorCode: Integer;
begin
  Result := '';
  Directory := ExpandConstant('{app}');
  if not GetVersionNumbersString(AddBackslash(Directory) + 'TV.dll', InstalledVersion) then
  begin
    Result := '此目录未安装流光影院。请使用完整安装包。';
    exit;
  end;
  if ('{#MyBaseVersion}' <> '') and (InstalledVersion <> '{#MyBaseVersion}.0') and
    (InstalledVersion <> '{#MyAppVersion}.0') then
  begin
    Result := '此增量包适用于流光影院 {#MyBaseVersion}。当前版本是 ' + InstalledVersion + '。请使用完整安装包。';
    exit;
  end;
  if (not FileExists(AddBackslash(Directory) + 'TV.exe')) or
     (not FileExists(AddBackslash(Directory) + 'runtime\catvod-engine.jar')) or
     (not FileExists(AddBackslash(Directory) + 'runtime\java\bin\java.exe')) or
     (not FileExists(AddBackslash(Directory) + 'runtime\python\python.exe')) or
     (not FileExists(AddBackslash(Directory) + 'libvlc\win-x64\libvlc.dll')) then
  begin
    Result := '当前安装目录缺少核心运行文件，无法应用增量补丁。请下载完整安装包覆盖修复。';
    exit;
  end;
  ManifestVer := ReadManifestVersion(AddBackslash(Directory) + 'install-manifest.txt');
  if (ManifestVer <> '') and ('{#MyBaseVersion}' <> '') and
     (ManifestVer <> '{#MyBaseVersion}') and (ManifestVer <> '{#MyAppVersion}') then
  begin
    Result := '当前安装清单版本（' + ManifestVer + '）与增量基线（{#MyBaseVersion}）不一致。请使用完整安装包。';
    exit;
  end;

  ProbePath := AddBackslash(Directory) + 'tv-update-check-' + ExtractFileName(ExpandConstant('{tmp}'));
  Handle := CreateFileW(ProbePath, GenericWrite or DeleteAccess, 0, 0, CreateNew, DeleteOnClose, 0);
  if Handle <> THandle(-1) then
  begin
    CloseHandle(Handle);
    exit;
  end;

  ErrorCode := DLLGetLastError;
  Result := '无法写入安装目录“' + Directory + '”。' + #13#10 +
    'Windows 错误 ' + IntToStr(ErrorCode) + '（' + SysErrorMessage(ErrorCode) + '）';
  if ErrorCode = AccessDenied then
    Result := Result + #13#10 + '如果更新程序在受限环境中运行，请从 Windows 资源管理器重新打开更新包，或确保安装目录可写。';
  Log(Result);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := CheckInstallDirectory;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  LockError: String;
begin
  if (CurStep = ssInstall) and HasCommandLineSwitch('/NOCLOSEAPPLICATIONS') then
  begin
    LockError := WaitForAppExecutableUnlock;
    if LockError <> '' then RaiseException(LockError);
  end;
  if CurStep = ssPostInstall then
  begin
    UpdateExistingUninstallMetadata;
    RefreshShellIcons;
  end;
end;
