#define MyAppName "流光影院"
#ifndef MyAppVersion
  #define MyAppVersion "3.0.0"
#endif
#ifndef MyAppId
  #define MyAppId "{{C5F4C5D7-89F2-4D33-A0FC-34DC04A7A60D}"
#endif
#ifndef MyAppIdRaw
  #define MyAppIdRaw "{C5F4C5D7-89F2-4D33-A0FC-34DC04A7A60D}"
#endif
#ifndef PublishRoot
  #define PublishRoot "..\artifacts\publish"
#endif
#define MyAppPublisher "Liuguang Cinema Contributors"
#define MyAppURL "https://github.com/binchen6/Liuguang-Cinema"
#define MyAppExeName "TV.exe"
#ifndef UninstallRegKey
  #define UninstallRegKey "yes"
#endif

[Setup]
AppId={#MyAppId}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={localappdata}\Programs\流光影院
DefaultGroupName={#MyAppName}
UsePreviousAppDir=yes
AllowNoIcons=yes
PrivilegesRequired=lowest
SetupMutex=LiuguangCinema.Setup.C5F4C5D7-89F2-4D33-A0FC-34DC04A7A60D
Uninstallable=not IsPortableSilentUpdate
CreateUninstallRegKey={#UninstallRegKey}
OutputBaseFilename=TV-Setup-x64
; Keep installer and update package compression settings in sync.
; Measure actual time to TWizardForm with scripts/Test-InstallerLaunchSpeed.ps1.
; Loader compression alone cannot predict the cost of process creation.
InternalCompressLevel=none
SolidCompression=no
Compression=lzma2/fast
LZMADictionarySize=4096
LZMANumFastBytes=32
LZMAUseSeparateProcess=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\src\TV\Assets\App.ico
VersionInfoVersion={#MyAppVersion}.0
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName} (Liuguang Cinema)
VersionInfoDescription={#MyAppName}安装程序
VersionInfoCopyright=Copyright (c) {#MyAppPublisher}
MinVersion=10.0.17763
CloseApplications=force
CloseApplicationsFilter=TV.exe,TV.dll,clrjit.dll,coreclr.dll,hostfxr.dll,hostpolicy.dll,catvod-engine.jar,java.exe,python.exe,libvlc.dll,libvlccore.dll
RestartApplications=no
SetupLogging=no
#ifdef EnableSignTool
SignTool=signtool
SignedUninstaller=yes
#endif

[Languages]
Name: "chinesesimp"; MessagesFile: "Languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked

[InstallDelete]
; Clean managed runtime & bundled pack directories on cross-version full upgrades so removed/renamed files never mix with new payloads
Type: filesandordirs; Name: "{app}\runtime\java"
Type: filesandordirs; Name: "{app}\runtime\python"
Type: filesandordirs; Name: "{app}\libvlc"
Type: filesandordirs; Name: "{app}\licenses"
Type: filesandordirs; Name: "{app}\Assets\RepoPacks"

[Files]
; Already-compressed payloads stored without re-compression for faster install & lower CPU overhead
Source: "{#PublishRoot}\runtime\catvod-engine.jar"; DestDir: "{app}\runtime"; Flags: ignoreversion nocompression
Source: "{#PublishRoot}\runtime\java\lib\modules"; DestDir: "{app}\runtime\java\lib"; Flags: ignoreversion nocompression
Source: "{#PublishRoot}\*"; DestDir: "{app}"; Excludes: "runtime\catvod-engine.jar,runtime\java\lib\modules"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKCU; Subkey: "Software\Classes\TV.Video"; ValueType: string; ValueData: "流光影院视频"; Flags: uninsdeletekey; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\TV.Video\DefaultIcon"; ValueType: string; ValueData: "{app}\{#MyAppExeName},0"; Flags: uninsdeletekey; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\TV.Video\shell\open\command"; ValueType: string; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Flags: uninsdeletekey; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.mp4\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.m4v\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.mkv\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.webm\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.avi\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.mov\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.ts\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.m2ts\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.mts\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.flv\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.f4v\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.wmv\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.asf\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.mpg\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.mpeg\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.vob\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.3gp\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.3g2\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.rm\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.rmvb\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.ogv\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.iso\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.mp3\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.flac\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.m4a\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.wav\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.ogg\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.opus\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.aac\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate
Root: HKCU; Subkey: "Software\Classes\.wma\OpenWithProgids"; ValueType: string; ValueName: "TV.Video"; ValueData: ""; Flags: uninsdeletevalue; Check: not IsPortableSilentUpdate

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Check: not IsPortableSilentUpdate
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"; Check: not IsPortableSilentUpdate
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Tasks: desktopicon; Check: not IsPortableSilentUpdate

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall skipifsilent unchecked
Filename: "{app}\{#MyAppExeName}"; Description: "启动 {#MyAppName}"; Flags: nowait postinstall; Check: ShouldRelaunchAfterSilentUpdate

[Code]
#include "Common.iss"

var
  PreviousManifestFiles: TStringList;
  PortableModeCached: Boolean;
  PortableModeResolved: Boolean;

procedure InitializeWizard;
var
  CurrentDir, DefaultDir, RecoveredDir: String;
begin
  if HasDirCommandLineSwitch then exit;
  CurrentDir := RemoveBackslash(Trim(WizardForm.DirEdit.Text));
  DefaultDir := RemoveBackslash(ExpandConstant('{localappdata}\Programs\{#MyAppName}'));
  { Avoid remote probes before the wizard appears. Installation still checks
    the selected directory and every lock before changing the payload. }
  if CompareText(CurrentDir, DefaultDir) = 0 then exit;
  if IsNetworkDir(CurrentDir) and (not IsPollutedOrTempInstallDir(CurrentDir)) then exit;
  if IsPollutedOrTempInstallDir(CurrentDir) or (not DirExists(CurrentDir)) then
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

function IsPortableSilentUpdate: Boolean;
var
  AppDir: String;
begin
  if HasCommandLineSwitch('/PORTABLE') then
  begin
    Result := True;
    PortableModeCached := True;
    PortableModeResolved := True;
    exit;
  end;
  if not WizardSilent then
  begin
    Result := False;
    exit;
  end;
  if PortableModeResolved then
  begin
    Result := PortableModeCached;
    exit;
  end;
  AppDir := AddBackslash(ExpandConstant('{app}'));
  PortableModeCached := FileExists(AppDir + 'TV.dll') and (not FileExists(AppDir + 'unins000.exe')) and (not RegisteredInstallTarget);
  PortableModeResolved := True;
  Result := PortableModeCached;
end;

function ShouldRelaunchAfterSilentUpdate: Boolean;
begin
  if not WizardSilent then
  begin
    Result := False;
    exit;
  end;
  if HasCommandLineSwitch('/NORELAUNCH') then
  begin
    Result := False;
    exit;
  end;
  Result := HasCommandLineSwitch('/RELAUNCH');
end;

function LoadManifestFileList(const ManifestPath: String): TStringList;
var
  Lines: TArrayOfString;
  I, Bar1, Bar2: Integer;
  Line, RelPath: String;
begin
  Result := TStringList.Create;
  Result.Sorted := True;
  Result.Duplicates := dupIgnore;
  if not FileExists(ManifestPath) then exit;
  if not LoadStringsFromFile(ManifestPath, Lines) then exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    Line := Trim(Lines[I]);
    if (Line = '') or (Line[1] = '#') then continue;
    Bar1 := Pos('|', Line);
    if Bar1 <= 0 then continue;
    Delete(Line, 1, Bar1);
    Bar2 := Pos('|', Line);
    if Bar2 <= 0 then continue;
    RelPath := Trim(Copy(Line, Bar2 + 1, Length(Line)));
    if (RelPath <> '') and (Pos('..', RelPath) = 0) and (Pos(':', RelPath) = 0) and (RelPath[1] <> '\') and (RelPath[1] <> '/') then
      Result.Add(Lowercase(RelPath));
  end;
end;

procedure CapturePreviousManifest;
begin
  if PreviousManifestFiles <> nil then
  begin
    PreviousManifestFiles.Free;
    PreviousManifestFiles := nil;
  end;
  PreviousManifestFiles := LoadManifestFileList(ExpandConstant('{app}\install-manifest.txt'));
end;

procedure CleanObsoleteManifestFiles;
var
  CurrentManifestFiles: TStringList;
  I, DummyIndex: Integer;
  RelPath, FullPath, DirPath, AppDir: String;
begin
  if (PreviousManifestFiles = nil) or (PreviousManifestFiles.Count = 0) then exit;
  CurrentManifestFiles := LoadManifestFileList(ExpandConstant('{app}\install-manifest.txt'));
  try
    if CurrentManifestFiles.Count = 0 then exit;
    AppDir := RemoveBackslash(ExpandConstant('{app}'));
    for I := 0 to PreviousManifestFiles.Count - 1 do
    begin
      RelPath := PreviousManifestFiles[I];
      if (Pos('unins', RelPath) = 1) then continue;
      if not CurrentManifestFiles.Find(RelPath, DummyIndex) then
      begin
        FullPath := AddBackslash(AppDir) + RelPath;
        if FileExists(FullPath) then
        begin
          if DeleteFile(FullPath) then
            Log('Removed obsolete file from previous version: ' + RelPath);
          DirPath := RemoveBackslash(ExtractFileDir(FullPath));
          while (Length(DirPath) > Length(AppDir)) and RemoveDir(DirPath) do
            DirPath := RemoveBackslash(ExtractFileDir(DirPath));
        end;
      end;
    end;
  finally
    CurrentManifestFiles.Free;
    PreviousManifestFiles.Free;
    PreviousManifestFiles := nil;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  LockError: String;
begin
  if CurStep = ssInstall then
  begin
    { Restart Manager can return while a child Java/Python process still owns a payload handle. }
    if HasCommandLineSwitch('/NOCLOSEAPPLICATIONS') then
    begin
      LockError := WaitForAppExecutableUnlock;
      if LockError <> '' then RaiseException(LockError);
    end;
    CapturePreviousManifest;
  end;
  if CurStep = ssPostInstall then
  begin
    CleanObsoleteManifestFiles;
    RefreshShellIcons;
  end;
end;

function GetDirectorySizeBytes(const RootDir: String; var RemainingBudget: Integer): Int64;
var
  FindRec: TFindRec;
  SearchPath, FullPath: String;
  FileBytes: Int64;
begin
  Result := 0;
  if (RemainingBudget <= 0) or (not DirExists(RootDir)) then exit;
  SearchPath := AddBackslash(RootDir) + '*';
  if FindFirst(SearchPath, FindRec) then
  begin
    try
      repeat
        if (FindRec.Name = '.') or (FindRec.Name = '..') then continue;
        Dec(RemainingBudget);
        if RemainingBudget <= 0 then break;
        FullPath := AddBackslash(RootDir) + FindRec.Name;
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          if (FindRec.Attributes and $0400) = 0 then { skip reparse points }
            Result := Result + GetDirectorySizeBytes(FullPath, RemainingBudget);
        end
        else if FileSize64(FullPath, FileBytes) then
          Result := Result + FileBytes;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function FormatBytesMB(const Bytes: Int64): String;
var
  TenthsMB: Int64;
begin
  if Bytes <= 0 then
    Result := '0 MB'
  else if Bytes < 1048576 then
    Result := IntToStr((Bytes + 1023) div 1024) + ' KB'
  else
  begin
    TenthsMB := (Bytes * 10 + 524288) div 1048576;
    Result := IntToStr(TenthsMB div 10) + '.' + IntToStr(TenthsMB mod 10) + ' MB';
  end;
end;

var
  UninstChkCache: TNewCheckBox;
  UninstChkLogs: TNewCheckBox;
  UninstChkPersonal: TNewCheckBox;
  UninstWarnLabel: TNewStaticText;

procedure OnUninstPersonalToggle(Sender: TObject);
begin
  if (UninstChkPersonal <> nil) and UninstChkPersonal.Checked then
  begin
    if UninstChkCache <> nil then UninstChkCache.Checked := True;
    if UninstChkLogs <> nil then UninstChkLogs.Checked := True;
    if UninstWarnLabel <> nil then UninstWarnLabel.Visible := True;
  end
  else if UninstWarnLabel <> nil then
    UninstWarnLabel.Visible := False;
end;

function ShowUninstallDataDialog(const DataDirectory: String;
  var DeleteCache, DeleteLogs, DeletePersonal: Boolean): Boolean;
var
  Form: TSetupForm;
  TitleLabel, IntroLabel, GuaranteeLabel: TNewStaticText;
  CacheDesc, LogsDesc, PersonalDesc: TNewStaticText;
  Sep: TBevel;
  OkButton, KeepAllButton: TNewButton;
  Budget: Integer;
  CacheBytes, LogsBytes, PersonalBytes, FileBytes: Int64;
begin
  Result := False;
  DeleteCache := False;
  DeleteLogs := False;
  DeletePersonal := False;

  Budget := 15000;
  CacheBytes :=
    GetDirectorySizeBytes(DataDirectory + '\cache', Budget) +
    GetDirectorySizeBytes(DataDirectory + '\webview2', Budget) +
    GetDirectorySizeBytes(DataDirectory + '\spider', Budget);

  LogsBytes := 0;
  if FileSize64(DataDirectory + '\diagnostic.log', FileBytes) then LogsBytes := LogsBytes + FileBytes;
  if FileSize64(DataDirectory + '\diagnostic.log.1', FileBytes) then LogsBytes := LogsBytes + FileBytes;
  if FileSize64(DataDirectory + '\last-error.log', FileBytes) then LogsBytes := LogsBytes + FileBytes;
  if FileSize64(DataDirectory + '\update-install.log', FileBytes) then LogsBytes := LogsBytes + FileBytes;
  if FileSize64(DataDirectory + '\window.json', FileBytes) then LogsBytes := LogsBytes + FileBytes;

  Budget := 5000;
  PersonalBytes :=
    GetDirectorySizeBytes(DataDirectory + '\config', Budget) +
    GetDirectorySizeBytes(DataDirectory + '\packs', Budget) +
    GetDirectorySizeBytes(DataDirectory + '\repositories', Budget);
  if FileSize64(DataDirectory + '\tv.db', FileBytes) then PersonalBytes := PersonalBytes + FileBytes;
  if FileSize64(DataDirectory + '\tv.db-wal', FileBytes) then PersonalBytes := PersonalBytes + FileBytes;
  if FileSize64(DataDirectory + '\tv.db-shm', FileBytes) then PersonalBytes := PersonalBytes + FileBytes;

  Form := CreateCustomForm(ScaleX(486), ScaleY(392), False, False);
  try
    Form.Caption := '卸载数据选项 — {#MyAppName}';
    Form.BorderStyle := bsDialog;
    Form.Position := poScreenCenter;

    TitleLabel := TNewStaticText.Create(Form);
    TitleLabel.Parent := Form;
    TitleLabel.Caption := '请选择卸载后需要清理的本机数据';
    TitleLabel.Font.Style := [fsBold];
    TitleLabel.Left := ScaleX(20);
    TitleLabel.Top := ScaleY(16);
    TitleLabel.Width := Form.ClientWidth - ScaleX(40);
    TitleLabel.AutoSize := True;

    IntroLabel := TNewStaticText.Create(Form);
    IntroLabel.Parent := Form;
    IntroLabel.Caption := '用户数据目录：' + DataDirectory;
    IntroLabel.Left := ScaleX(20);
    IntroLabel.Top := ScaleY(40);
    IntroLabel.Width := Form.ClientWidth - ScaleX(40);
    IntroLabel.WordWrap := True;
    IntroLabel.AutoSize := True;

    UninstChkCache := TNewCheckBox.Create(Form);
    UninstChkCache.Parent := Form;
    UninstChkCache.Caption := '清理应用缓存与内置浏览器缓存（约 ' + FormatBytesMB(CacheBytes) + '，推荐）';
    UninstChkCache.Checked := True;
    UninstChkCache.Left := ScaleX(20);
    UninstChkCache.Top := ScaleY(72);
    UninstChkCache.Width := Form.ClientWidth - ScaleX(40);
    UninstChkCache.Height := ScaleY(20);

    CacheDesc := TNewStaticText.Create(Form);
    CacheDesc.Parent := Form;
    CacheDesc.Caption := '删除海报图片、弹幕、AI 字幕、更新安装包、WebView2 与扩展引擎缓存；不影响任何个人记录。';
    CacheDesc.Left := ScaleX(38);
    CacheDesc.Top := ScaleY(94);
    CacheDesc.Width := Form.ClientWidth - ScaleX(58);
    CacheDesc.WordWrap := True;
    CacheDesc.AutoSize := True;

    UninstChkLogs := TNewCheckBox.Create(Form);
    UninstChkLogs.Parent := Form;
    UninstChkLogs.Caption := '清理诊断日志与窗口位置缓存（约 ' + FormatBytesMB(LogsBytes) + '，推荐）';
    UninstChkLogs.Checked := True;
    UninstChkLogs.Left := ScaleX(20);
    UninstChkLogs.Top := ScaleY(134);
    UninstChkLogs.Width := Form.ClientWidth - ScaleX(40);
    UninstChkLogs.Height := ScaleY(20);

    LogsDesc := TNewStaticText.Create(Form);
    LogsDesc.Parent := Form;
    LogsDesc.Caption := '删除 diagnostic.log、错误日志、更新安装日志及窗口尺寸记录。';
    LogsDesc.Left := ScaleX(38);
    LogsDesc.Top := ScaleY(156);
    LogsDesc.Width := Form.ClientWidth - ScaleX(58);
    LogsDesc.WordWrap := True;
    LogsDesc.AutoSize := True;

    UninstChkPersonal := TNewCheckBox.Create(Form);
    UninstChkPersonal.Parent := Form;
    UninstChkPersonal.Caption := '彻底删除个人数据、偏好设置、片源与登录凭据（约 ' + FormatBytesMB(PersonalBytes) + '）';
    UninstChkPersonal.Checked := False;
    UninstChkPersonal.OnClick := @OnUninstPersonalToggle;
    UninstChkPersonal.Left := ScaleX(20);
    UninstChkPersonal.Top := ScaleY(190);
    UninstChkPersonal.Width := Form.ClientWidth - ScaleX(40);
    UninstChkPersonal.Height := ScaleY(20);

    PersonalDesc := TNewStaticText.Create(Form);
    PersonalDesc.Parent := Form;
    PersonalDesc.Caption := '删除 tv.db 数据库、观看历史、收藏、自建影视库配置、片源仓库、资源包与已加密登录凭据（网盘/AI/弹幕）。';
    PersonalDesc.Left := ScaleX(38);
    PersonalDesc.Top := ScaleY(212);
    PersonalDesc.Width := Form.ClientWidth - ScaleX(58);
    PersonalDesc.WordWrap := True;
    PersonalDesc.AutoSize := True;

    UninstWarnLabel := TNewStaticText.Create(Form);
    UninstWarnLabel.Parent := Form;
    UninstWarnLabel.Caption := '注意：勾选此项后将移除全部个人记录且无法撤销，重装后需重新导入片源并登录。';
    UninstWarnLabel.Font.Color := clMaroon;
    UninstWarnLabel.Visible := False;
    UninstWarnLabel.Left := ScaleX(38);
    UninstWarnLabel.Top := ScaleY(250);
    UninstWarnLabel.Width := Form.ClientWidth - ScaleX(58);
    UninstWarnLabel.WordWrap := True;
    UninstWarnLabel.AutoSize := True;

    GuaranteeLabel := TNewStaticText.Create(Form);
    GuaranteeLabel.Parent := Form;
    GuaranteeLabel.Caption := '说明：已下载的视频文件以及本地 / NAS 媒体库中的原始影视文件绝不会被删除。';
    GuaranteeLabel.Left := ScaleX(20);
    GuaranteeLabel.Top := ScaleY(296);
    GuaranteeLabel.Width := Form.ClientWidth - ScaleX(40);
    GuaranteeLabel.WordWrap := True;
    GuaranteeLabel.AutoSize := True;

    Sep := TBevel.Create(Form);
    Sep.Parent := Form;
    Sep.Shape := bsTopLine;
    Sep.Left := ScaleX(16);
    Sep.Top := ScaleY(336);
    Sep.Width := Form.ClientWidth - ScaleX(32);
    Sep.Height := ScaleY(2);

    KeepAllButton := TNewButton.Create(Form);
    KeepAllButton.Parent := Form;
    KeepAllButton.Caption := '全部保留';
    KeepAllButton.ModalResult := mrCancel;
    KeepAllButton.Cancel := True;
    KeepAllButton.Width := ScaleX(104);
    KeepAllButton.Height := ScaleY(28);
    KeepAllButton.Left := Form.ClientWidth - ScaleX(228);
    KeepAllButton.Top := ScaleY(350);

    OkButton := TNewButton.Create(Form);
    OkButton.Parent := Form;
    OkButton.Caption := '按勾选执行';
    OkButton.ModalResult := mrOk;
    OkButton.Default := True;
    OkButton.Width := ScaleX(104);
    OkButton.Height := ScaleY(28);
    OkButton.Left := Form.ClientWidth - ScaleX(116);
    OkButton.Top := ScaleY(350);

    if Form.ShowModal = mrOk then
    begin
      DeleteCache := UninstChkCache.Checked;
      DeleteLogs := UninstChkLogs.Checked;
      DeletePersonal := UninstChkPersonal.Checked;
      Result := True;
    end;
  finally
    UninstChkCache := nil;
    UninstChkLogs := nil;
    UninstChkPersonal := nil;
    UninstWarnLabel := nil;
    Form.Free;
  end;
end;

procedure DeleteFileIfPresent(const Path: String; var AnyFailed: Boolean);
begin
  if FileExists(Path) and (not DeleteFile(Path)) then
    AnyFailed := True;
end;

procedure DeleteDirIfPresent(const Path: String; var AnyFailed: Boolean);
begin
  if DirExists(Path) and (not DelTree(Path, True, True, True)) then
    AnyFailed := True;
end;

function IsSameOrParentPath(const Candidate, ProtectedPath: String): Boolean;
var
  CandidatePrefix, ProtectedPrefix: String;
begin
  CandidatePrefix := Lowercase(AddBackslash(RemoveBackslash(Trim(Candidate))));
  ProtectedPrefix := Lowercase(AddBackslash(RemoveBackslash(Trim(ProtectedPath))));
  Result := (CandidatePrefix <> '') and (Pos(CandidatePrefix, ProtectedPrefix) = 1);
end;

function IsSafeUninstallDataRoot(const DataDirectory: String): Boolean;
var
  ProtectedPaths: TArrayOfString;
  Normalized, DefaultDirectory, DriveRoot: String;
  I: Integer;
begin
  Result := False;
  Normalized := RemoveBackslash(Trim(DataDirectory));
  if (Pos('\..\', AddBackslash(Normalized)) > 0) or (Pos('\.\', AddBackslash(Normalized)) > 0) then
  begin
    Log('Refused TV_DATA_ROOT containing dot traversal during uninstall.');
    exit;
  end;
  if (Normalized = '') or (ExtractFileDrive(Normalized) = '') then
  begin
    Log('Refused relative/empty TV_DATA_ROOT during uninstall.');
    exit;
  end;
  DriveRoot := AddBackslash(ExtractFileDrive(Normalized));
  if CompareText(AddBackslash(Normalized), DriveRoot) = 0 then
  begin
    Log('Refused drive/share root TV_DATA_ROOT during uninstall: ' + Normalized);
    exit;
  end;

  SetArrayLength(ProtectedPaths, 11);
  ProtectedPaths[0] := ExpandConstant('{win}');
  ProtectedPaths[1] := ExpandConstant('{sys}');
  ProtectedPaths[2] := ExpandConstant('{pf}');
  ProtectedPaths[3] := ExpandConstant('{pf32}');
  ProtectedPaths[4] := ExpandConstant('{commonappdata}');
  ProtectedPaths[5] := ExpandConstant('{userprofile}');
  ProtectedPaths[6] := ExpandConstant('{localappdata}');
  ProtectedPaths[7] := ExpandConstant('{userappdata}');
  ProtectedPaths[8] := ExpandConstant('{userdesktop}');
  ProtectedPaths[9] := ExpandConstant('{userdocs}');
  ProtectedPaths[10] := ExpandConstant('{app}');
  for I := 0 to GetArrayLength(ProtectedPaths) - 1 do
  begin
    if (ProtectedPaths[I] <> '') and IsSameOrParentPath(Normalized, ProtectedPaths[I]) then
    begin
      Log('Refused protected TV_DATA_ROOT during uninstall: ' + Normalized);
      exit;
    end;
  end;

  DefaultDirectory := RemoveBackslash(ExpandConstant('{localappdata}\TV'));
  if CompareText(Normalized, DefaultDirectory) = 0 then
  begin
    Result := True;
    exit;
  end;

  { A custom root must already contain an application-owned marker; never trust an arbitrary existing directory. }
  Result := FileExists(AddBackslash(Normalized) + 'tv.db') or
    FileExists(AddBackslash(Normalized) + 'diagnostic.log') or
    DirExists(AddBackslash(Normalized) + 'config') or
    DirExists(AddBackslash(Normalized) + 'cache') or
    DirExists(AddBackslash(Normalized) + 'webview2') or
    DirExists(AddBackslash(Normalized) + 'spider') or
    DirExists(AddBackslash(Normalized) + 'packs') or
    DirExists(AddBackslash(Normalized) + 'repositories');
  if not Result then Log('Refused unmarked custom TV_DATA_ROOT during uninstall: ' + Normalized);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDirectory: String;
  DeleteCache, DeleteLogs, DeletePersonal, AnyFailed: Boolean;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDirectory := RemoveBackslash(Trim(GetEnv('TV_DATA_ROOT')));
    if DataDirectory = '' then
      DataDirectory := RemoveBackslash(ExpandConstant('{localappdata}\TV'));
    DeleteCache := False;
    DeleteLogs := False;
    DeletePersonal := False;
    AnyFailed := False;

    if not IsSafeUninstallDataRoot(DataDirectory) then
    begin
      if not UninstallSilent then
        MsgBox('出于数据安全考虑，已跳过危险或无应用标记的 TV_DATA_ROOT：' + #13#10 + DataDirectory, mbInformation, MB_OK);
    end
    else if DirExists(DataDirectory) then
    begin
      if UninstallSilent then
      begin
        if HasCommandLineSwitch('/REMOVEALLDATA') then
        begin
          DeleteCache := True;
          DeleteLogs := True;
          DeletePersonal := True;
        end
        else if not HasCommandLineSwitch('/KEEPDATA') then
        begin
          DeleteCache := HasCommandLineSwitch('/REMOVECACHE');
          DeleteLogs := HasCommandLineSwitch('/REMOVELOGS');
          DeletePersonal := HasCommandLineSwitch('/REMOVEUSERDATA');
        end;
      end
      else
      begin
        ShowUninstallDataDialog(DataDirectory, DeleteCache, DeleteLogs, DeletePersonal);
      end;

      { Never recursively delete the root itself: it may also contain downloads or user-created files. }
      if DeleteCache then
      begin
        DeleteDirIfPresent(DataDirectory + '\cache', AnyFailed);
        DeleteDirIfPresent(DataDirectory + '\webview2', AnyFailed);
        DeleteDirIfPresent(DataDirectory + '\spider', AnyFailed);
      end;
      if DeleteLogs then
      begin
        DeleteFileIfPresent(DataDirectory + '\diagnostic.log', AnyFailed);
        DeleteFileIfPresent(DataDirectory + '\diagnostic.log.1', AnyFailed);
        DeleteFileIfPresent(DataDirectory + '\last-error.log', AnyFailed);
        DeleteFileIfPresent(DataDirectory + '\update-install.log', AnyFailed);
        DeleteFileIfPresent(DataDirectory + '\window.json', AnyFailed);
      end;
      if DeletePersonal then
      begin
        DeleteFileIfPresent(DataDirectory + '\tv.db', AnyFailed);
        DeleteFileIfPresent(DataDirectory + '\tv.db-wal', AnyFailed);
        DeleteFileIfPresent(DataDirectory + '\tv.db-shm', AnyFailed);
        DeleteDirIfPresent(DataDirectory + '\config', AnyFailed);
        DeleteDirIfPresent(DataDirectory + '\packs', AnyFailed);
        DeleteDirIfPresent(DataDirectory + '\repositories', AnyFailed);
      end;
      RemoveDir(DataDirectory);

      if AnyFailed and (not UninstallSilent) then
        MsgBox('部分应用数据仍被占用，未能完全删除。请关闭相关程序后手动清理：' + #13#10 + DataDirectory, mbInformation, MB_OK);
    end;
    SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST or SHCNF_FLUSH, 0, 0);
  end;
end;

function CheckInstallDirectory: String;
var
  Directory, ProbePath: String;
  Handle: THandle;
  ErrorCode: Integer;
begin
  Result := '';
  Directory := ExpandConstant('{app}');
  if not DirExists(Directory) then exit;

  { Inno stages replacements in the destination directory, including the uninstaller. }
  ProbePath := AddBackslash(Directory) + 'tv-setup-check-' + ExtractFileName(ExpandConstant('{tmp}'));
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
    Result := Result + #13#10 + '如果安装程序在受限环境中运行，请从 Windows 资源管理器重新打开安装包，或选择当前用户可写的目录。';
  Log(Result);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := CheckInstallDirectory;
end;
