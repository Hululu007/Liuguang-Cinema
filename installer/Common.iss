const
  GenericWrite = $40000000;
  DeleteAccess = $00010000;
  CreateNew = 1;
  OpenExisting = 3;
  DeleteOnClose = $04000000;
  DRIVE_REMOTE = 4;
  AccessDenied = 5;
  SHCNE_UPDATEITEM = $00002000;
  SHCNE_ASSOCCHANGED = $08000000;
  SHCNF_IDLIST = $0000;
  SHCNF_PATHW = $0005;
  SHCNF_FLUSH = $1000;
  SHCNF_FLUSHNOWAIT = $2000;

function CreateFileW(const FileName: String; DesiredAccess, ShareMode: Cardinal;
  SecurityAttributes: THandle; CreationDisposition, FlagsAndAttributes: Cardinal;
  TemplateFile: THandle): THandle;
  external 'CreateFileW@kernel32.dll stdcall';

function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function GetDriveTypeW(const RootPathName: String): Cardinal;
  external 'GetDriveTypeW@kernel32.dll stdcall';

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

procedure RefreshShellIcons;
var
  ExePath, IcoPath, GroupLink, DesktopLink, TaskbarLink: String;
begin
  ExePath := ExpandConstant('{app}\{#MyAppExeName}');
  IcoPath := ExpandConstant('{app}\Assets\App.ico');
  GroupLink := ExpandConstant('{group}\{#MyAppName}.lnk');
  DesktopLink := ExpandConstant('{autodesktop}\{#MyAppName}.lnk');
  TaskbarLink := ExpandConstant('{userappdata}\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar\{#MyAppName}.lnk');

  { Queue icon invalidations together. Waiting for every Explorer extension
    here delays automatic restart after an update. }
  if FileExists(ExePath) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW, ExePath, 0);
  if FileExists(IcoPath) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW, IcoPath, 0);
  if FileExists(GroupLink) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW, GroupLink, 0);
  if FileExists(DesktopLink) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW, DesktopLink, 0);
  if FileExists(TaskbarLink) then
    SHChangeNotifyPath(SHCNE_UPDATEITEM, SHCNF_PATHW, TaskbarLink, 0);

  SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST or SHCNF_FLUSHNOWAIT, 0, 0);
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

function IsNetworkDir(const Dir: String): Boolean;
var
  Path, Root: String;
begin
  Path := Trim(Dir);
  Result := Copy(Path, 1, 2) = '\\';
  if Result then exit;
  if Length(Path) >= 2 then
  begin
    Root := Copy(Path, 1, 2);
    { GetDriveTypeW is a local, cheap query. Probing a disconnected mapped
      drive with FileExists/DirExists can block the wizard for several seconds. }
    if Copy(Root, 2, 1) = ':' then
      Result := GetDriveTypeW(Root + '\') = DRIVE_REMOTE;
  end;
end;

function TryResolveInstallDirFromShortcut(const LinkPath: String; var FoundDir: String): Boolean;
var
  ShellObj, ShortcutObj: Variant;
  TargetExe, CandidateDir: String;
begin
  Result := False;
  if IsNetworkDir(LinkPath) then exit;
  if not FileExists(LinkPath) then exit;
  try
    ShellObj := CreateOleObject('WScript.Shell');
    ShortcutObj := ShellObj.CreateShortcut(LinkPath);
    TargetExe := Trim(String(ShortcutObj.TargetPath));
    if (TargetExe <> '') and (not IsNetworkDir(TargetExe)) and
       (CompareText(ExtractFileName(TargetExe), '{#MyAppExeName}') = 0) and FileExists(TargetExe) then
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
    if Attempt < 40 then Sleep(250);
  end;

  Result := '无法替换仍被占用或不可写的文件：' + AppDir + LockedPath + #13#10 +
    'Windows 错误 ' + IntToStr(LockedError) + '（' + SysErrorMessage(LockedError) + '）。' + #13#10 +
    '请关闭占用该文件的程序后重试。';
  Log(Result);
end;
