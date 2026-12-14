#define MyAppName "流光影院"
#ifndef MyAppVersion
  #define MyAppVersion "3.0.0"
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
SetupMutex=LiuguangCinema.Setup.C5F4C5D7-89F2-4D33-A0FC-34DC04A7A60D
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
; Already-compressed payloads are stored without re-compression. Incremental
; patches may omit unchanged files, so the explicit entries are optional.
Source: "{#PublishRoot}\runtime\catvod-engine.jar"; DestDir: "{app}\runtime"; Flags: ignoreversion nocompression skipifsourcedoesntexist
Source: "{#PublishRoot}\runtime\java\lib\modules"; DestDir: "{app}\runtime\java\lib"; Flags: ignoreversion nocompression skipifsourcedoesntexist
Source: "{#PublishRoot}\*"; DestDir: "{app}"; Excludes: "runtime\catvod-engine.jar,runtime\java\lib\modules"; Flags: ignoreversion recursesubdirs createallsubdirs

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
Root: HKCU; Subkey: "Software\Classes\.iso\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.mp3\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.flac\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.m4a\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.wav\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.ogg\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.opus\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.aac\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget
Root: HKCU; Subkey: "Software\Classes\.wma\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Check: RegisteredInstallTarget

[Icons]
; 仅重写已存在的开始菜单 / 桌面快捷方式以强制刷新软件图标，绝不擅自创建用户未勾选的快捷方式
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Check: GroupShortcutExists
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Check: DesktopShortcutExists

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall; Check: ShouldRelaunchAfterUpdate

[Code]
#include "Common.iss"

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

procedure InitializeWizard;
var
  CurrentDir, DefaultDir, RecoveredDir: String;
begin
  if HasDirCommandLineSwitch then exit;
  CurrentDir := RemoveBackslash(Trim(WizardForm.DirEdit.Text));
  DefaultDir := RemoveBackslash(ExpandConstant('{localappdata}\Programs\{#MyAppName}'));
  { Skip remote/mapped paths before any filesystem probe: a disconnected
    mapped drive can block the wizard for seconds. Installation still checks
    the selected directory and every lock before changing the payload. }
  if IsNetworkDir(CurrentDir) and (not IsPollutedOrTempInstallDir(CurrentDir)) then exit;
  { A default-looking path is only safe to keep when the app is still there.
    If the user moved a default install, shortcut recovery must run or
    CheckInstallDirectory will reject the stale default directory later. }
  if (CompareText(CurrentDir, DefaultDir) = 0) and
     FileExists(AddBackslash(CurrentDir) + '{#MyAppExeName}') then exit;
  if IsPollutedOrTempInstallDir(CurrentDir) or (not FileExists(AddBackslash(CurrentDir) + '{#MyAppExeName}')) then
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
  if WizardSilent then
    Result := HasCommandLineSwitch('/RELAUNCH') and (not HasCommandLineSwitch('/NORELAUNCH'))
  else
    Result := True;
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
  if CurStep = ssInstall then
  begin
    { Always preflight every managed runtime lock, including files absent from a small incremental payload. }
    if HasCommandLineSwitch('/NOCLOSEAPPLICATIONS') then
    begin
      LockError := WaitForAppExecutableUnlock;
      if LockError <> '' then RaiseException(LockError);
    end;
  end;
  if CurStep = ssPostInstall then
  begin
    UpdateExistingUninstallMetadata;
    RefreshShellIcons;
  end;
end;
