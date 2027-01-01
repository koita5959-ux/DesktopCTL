; DesktopCTL Inno Setup Script
; 便利アプリシリーズ

#define MyAppName "DesktopCTL"
#define MyAppVersion "1.24.38"
#define MyAppPublisher "便利アプリシリーズ"
#define MyAppExeName "DesktopCTL.exe"
#define MyAppDescription "指定したアカウントを、管理者が記録した画面と許可した範囲で起動させるアプリ"

[Setup]
AppId={{1BAC53F3-E170-49BC-8CF4-70623372C746}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppComments={#MyAppDescription}
DefaultDirName=C:\MyApps\{#MyAppName}
UsePreviousAppDir=no
DefaultGroupName={#MyAppName}
OutputDir=..\builds
OutputBaseFilename=DesktopCTL_v{#MyAppVersion}_setup
SetupIconFile=app.ico
Uninstallable=yes
AppReadmeFile={app}\ご利用にあたって.txt
Compression=lzma
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
UsedUserAreasWarning=no
; Inno Setup自身の記録（%TEMP%\Setup Log *.txt）を残す。[Code]のInstallLogもここへ出る。
SetupLogging=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableWelcomePage=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
DisableFinishedPage=yes
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Setup
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}
VersionInfoTextVersion={#MyAppVersion}
#ifdef SIGN
SignTool=ArtifactSign
SignedUninstaller=yes
#endif

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "desktopicon"; Description: "デスクトップにショートカットを作成"; GroupDescription: "追加タスク:"; Flags: unchecked

[Files]
Source: "publish\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "ご利用にあたって.txt"; DestDir: "{app}"; Flags: ignoreversion
; タスクバーの「元の画面に戻す」「すべて閉じる」の絵。入れなおしてもピン留めの絵が割れないよう、同じ場所に毎回置く。
Source: "restore.ico"; DestDir: "{app}"; DestName: "RestoreScreen.ico"; Flags: ignoreversion
Source: "closeall.ico"; DestDir: "{app}"; DestName: "CloseAllScreen.ico"; Flags: ignoreversion
Source: ".desktopctl-installation"; DestDir: "{app}"; Flags: ignoreversion
; システムログ記録の、管理者の権限で動く記録役。C:\MyApps は利用者が書きかえられるため、管理者だけが書ける場所に置く
; （中身は DesktopCTL.exe と同じ。同じファイルは1つ分しか入らないので、インストーラーは大きくならない）。
Source: "publish\{#MyAppExeName}"; DestDir: "{commonpf}\DesktopCTL"; DestName: "DesktopCTLRecorder.exe"; Flags: ignoreversion

[Dirs]
; 保存データ・ログはアプリホルダー内のdataへ書き込む（StartFormと同じ）。
Name: "{app}\data"; Permissions: users-modify
Name: "{app}\data\logs"

[Registry]
Root: HKCU; Subkey: "Software\MediaHouse\DesktopCTL"; ValueType: string; ValueName: "CurrentInstallPath"; ValueData: "{app}"; Flags: uninsdeletekey

[UninstallDelete]
; アプリホルダーを丸ごと削除する。
Type: filesandordirs; Name: "{app}"
Type: filesandordirs; Name: "{commonpf}\DesktopCTL"

[Icons]
Name: "{commonprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{commondesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--installed"; Description: "DesktopCTLを起動する"; Flags: nowait postinstall skipifsilent

[Code]
const
  UNINSTALL_REG_KEY_CURRENT =
    'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{1BAC53F3-E170-49BC-8CF4-70623372C746}}_is1';
  UNINSTALL_REG_KEY_STANDARD =
    'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{1BAC53F3-E170-49BC-8CF4-70623372C746}_is1';
  TRACKING_REG_KEY = 'Software\MediaHouse\DesktopCTL';
  INSTALL_MARKER_FILE = '.desktopctl-installation';
  INSTALL_MARKER_ID = '1BAC53F3-E170-49BC-8CF4-70623372C746';
  COLOR_GREEN = $00008200;
  COLOR_RED = $004040FF;
  COLOR_DESC = $00808080;
  COLOR_DESC_DISABLED = $00C0C0C0;

var
  ModePage: TWizardPage;
  LblAppStatus: TLabel;
  RadioFresh: TNewRadioButton;
  RadioUpdate: TNewRadioButton;
  RadioUninstall: TNewRadioButton;
  LblDescFresh: TLabel;
  LblDescUpdate: TLabel;
  LblDescUninstall: TLabel;
  ChkResetData: TNewCheckBox;
  FoundPaths: TArrayOfString;
  InstalledPath: String;
  InstalledVersion: String;
  UninstallCommand: String;
  SelectedAction: String;
  InstallLogLines: TArrayOfString;
  UninstallerDirectory: String;
  UninstallerDirectoryVerified: Boolean;
  { はじめに設定するアカウント（2026-12-18利用者合意） }
  AccountPage: TWizardPage;
  CmbAccount: TNewComboBox;
  LblAccountNote: TLabel;
  RadioKeepProfile: TNewRadioButton;
  RadioDeleteProfile: TNewRadioButton;
  AccountNames: TArrayOfString;
  AccountHasProfile: TArrayOfString;
  AccountSignedIn: TArrayOfString;
  AccountsLoaded: Boolean;
  { 進行の画面（2026-12-24利用者合意） }
  ProgressPage: TOutputMarqueeProgressWizardPage;
  StepLabels: array of TNewStaticText;
  StepNames: TArrayOfString;
  CurrentStep: Integer;
  ProblemSteps: String;
  NeedCleanup: Boolean;
  SignOutTarget: Boolean;
  SignOutTraces: Boolean;
  ProfileCleaned: Boolean;
  ActionDone: Boolean;
  DoneNoteShown: Boolean;

function BoolText(Value: Boolean): String;
begin
  if Value then
    Result := 'True'
  else
    Result := 'False';
end;

procedure InstallLog(Msg: String);
var
  Count: Integer;
begin
  { インストーラーが何を検出し、何を消し、何を残したかを追えるようにする（2026-10-06利用者要望：
    更新で保存データが消えた件を、記録がなく追えなかったため）。Inno Setupの記録へ出し、
    インストール完了時にappフォルダのdata\logsへも書き出す。 }
  Log(Msg);
  Count := GetArrayLength(InstallLogLines);
  SetArrayLength(InstallLogLines, Count + 1);
  InstallLogLines[Count] := GetDateTimeString('yyyy/mm/dd hh:nn:ss', '-', ':') + ' ' + Msg;
end;

procedure SaveInstallLog;
var
  LogDirectory: String;
begin
  LogDirectory := ExpandConstant('{app}\data\logs');
  ForceDirectories(LogDirectory);
  SaveStringsToUTF8File(
    AddBackslash(LogDirectory) + 'installer_' + GetDateTimeString('yyyymmdd_hhnnss', #0, #0) + '.log',
    InstallLogLines,
    False);
end;

function NormalizeDirectory(Path: String): String;
begin
  Result := Path;
  while (Length(Result) > 3) and
        ((Result[Length(Result)] = '\') or (Result[Length(Result)] = '/')) do
    Delete(Result, Length(Result), 1);
end;

function IsSamePath(Path1, Path2: String): Boolean;
begin
  Result := CompareText(NormalizeDirectory(Path1), NormalizeDirectory(Path2)) = 0;
end;

function IsSafeAppDirectory(Path: String): Boolean;
var
  NormalizedPath: String;
  MarkerText: AnsiString;
begin
  NormalizedPath := NormalizeDirectory(Path);
  MarkerText := '';
  if FileExists(AddBackslash(NormalizedPath) + INSTALL_MARKER_FILE) then
    LoadStringFromFile(
      AddBackslash(NormalizedPath) + INSTALL_MARKER_FILE,
      MarkerText);

  Result :=
    (Length(NormalizedPath) > 3) and
    (not IsSamePath(NormalizedPath, ExpandConstant('{sd}\MyApps'))) and
    (not IsSamePath(NormalizedPath, ExpandConstant('{autopf}'))) and
    ((CompareText(Trim(MarkerText), INSTALL_MARKER_ID) = 0) or
     FileExists(AddBackslash(NormalizedPath) + '{#MyAppExeName}') or
     ((CompareText(ExtractFileName(NormalizedPath), '{#MyAppName}') = 0) and
      DirExists(AddBackslash(NormalizedPath) + 'data')));
end;

procedure AddFoundPath(Path: String);
var
  I: Integer;
  NormalizedPath: String;
begin
  NormalizedPath := NormalizeDirectory(Path);
  if not IsSafeAppDirectory(NormalizedPath) then
    Exit;

  for I := 0 to GetArrayLength(FoundPaths) - 1 do
    if IsSamePath(FoundPaths[I], NormalizedPath) then
      Exit;

  SetArrayLength(FoundPaths, GetArrayLength(FoundPaths) + 1);
  FoundPaths[GetArrayLength(FoundPaths) - 1] := NormalizedPath;
end;

function QueryInstallRecord(RootKey: Integer; RegKey: String): Boolean;
var
  Path, VersionValue, CommandValue: String;
begin
  Result := False;
  if RegQueryStringValue(RootKey, RegKey, 'InstallLocation', Path) then
  begin
    AddFoundPath(Path);
    if IsSafeAppDirectory(Path) then
    begin
      if InstalledPath = '' then
        InstalledPath := NormalizeDirectory(Path);
      if (InstalledVersion = '') and
         RegQueryStringValue(RootKey, RegKey, 'DisplayVersion', VersionValue) then
        InstalledVersion := VersionValue;
      if (UninstallCommand = '') and
         RegQueryStringValue(RootKey, RegKey, 'UninstallString', CommandValue) then
        UninstallCommand := CommandValue;
      Result := True;
    end;
  end;
end;

procedure QueryTrackedLocations;
var
  SeparatorPosition: Integer;
  CurrentPath, KnownPaths, KnownPath: String;
begin
  if RegQueryStringValue(HKCU, TRACKING_REG_KEY, 'CurrentInstallPath', CurrentPath) then
  begin
    AddFoundPath(CurrentPath);
    if IsSafeAppDirectory(CurrentPath) then
      InstalledPath := NormalizeDirectory(CurrentPath);
  end;

  if RegQueryMultiStringValue(HKCU, TRACKING_REG_KEY, 'KnownInstallPaths', KnownPaths) then
  begin
    while KnownPaths <> '' do
    begin
      SeparatorPosition := Pos(#0, KnownPaths);
      if SeparatorPosition = 0 then
      begin
        KnownPath := KnownPaths;
        KnownPaths := '';
      end
      else
      begin
        KnownPath := Copy(KnownPaths, 1, SeparatorPosition - 1);
        Delete(KnownPaths, 1, SeparatorPosition);
      end;

      if KnownPath <> '' then
        AddFoundPath(KnownPath);
    end;
  end;
end;

procedure ScanMyApps(Path: String; Depth: Integer);
var
  FindRec: TFindRec;
  ChildPath: String;
begin
  if (Depth < 0) or (not DirExists(Path)) then
    Exit;

  AddFoundPath(Path);
  if IsSafeAppDirectory(Path) then
    Exit;

  if FindFirst(AddBackslash(Path) + '*', FindRec) then
  begin
    try
      repeat
        if ((FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
           (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          ChildPath := AddBackslash(Path) + FindRec.Name;
          ScanMyApps(ChildPath, Depth - 1);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure DetectInstallations;
var
  I: Integer;
  VersionValue: String;
begin
  SetArrayLength(FoundPaths, 0);
  InstalledPath := '';
  InstalledVersion := '';
  UninstallCommand := '';

  QueryTrackedLocations;
  QueryInstallRecord(HKLM, UNINSTALL_REG_KEY_CURRENT);
  QueryInstallRecord(HKCU, UNINSTALL_REG_KEY_CURRENT);
  QueryInstallRecord(HKLM, UNINSTALL_REG_KEY_STANDARD);
  QueryInstallRecord(HKCU, UNINSTALL_REG_KEY_STANDARD);

  AddFoundPath('C:\MyApps\{#MyAppName}');
  AddFoundPath(ExpandConstant('{autopf}\{#MyAppName}'));
  AddFoundPath(ExpandConstant('{localappdata}\Programs\{#MyAppName}'));
  ScanMyApps('C:\MyApps', 4);

  if (InstalledPath = '') and (GetArrayLength(FoundPaths) > 0) then
    InstalledPath := FoundPaths[0];

  if InstalledVersion = '' then
  begin
    for I := 0 to GetArrayLength(FoundPaths) - 1 do
      if GetVersionNumbersString(
           AddBackslash(FoundPaths[I]) + '{#MyAppExeName}', VersionValue) then
      begin
        InstalledVersion := VersionValue;
        Break;
      end;
  end;

  if InstalledVersion = '' then
    InstalledVersion := '(不明)';

  InstallLog('検出 installedPath=' + InstalledPath + ' version=' + InstalledVersion +
    ' count=' + IntToStr(GetArrayLength(FoundPaths)));
  for I := 0 to GetArrayLength(FoundPaths) - 1 do
    InstallLog('検出 path=' + FoundPaths[I] + ' exists=' + BoolText(DirExists(FoundPaths[I])) +
      ' data=' + BoolText(DirExists(AddBackslash(FoundPaths[I]) + 'data')));
end;

function IsProcessRunning(FileName: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := False;
  if Exec(
       ExpandConstant('{cmd}'),
       '/C tasklist /FI "IMAGENAME eq ' + FileName +
       '" /NH 2>nul | find /I "' + FileName + '" >nul',
       '',
       SW_HIDE,
       ewWaitUntilTerminated,
       ResultCode) then
    Result := ResultCode = 0;
end;

procedure KillProcessByName(FileName: String);
var
  ResultCode, I: Integer;
begin
  if not IsProcessRunning(FileName) then
    Exit;

  Exec(
    'taskkill.exe',
    '/F /IM "' + FileName + '"',
    '',
    SW_HIDE,
    ewWaitUntilTerminated,
    ResultCode);

  for I := 1 to 5 do
  begin
    Sleep(400);
    if not IsProcessRunning(FileName) then
      Exit;
  end;
end;

procedure KillAppBeforeWizard;
begin
  KillProcessByName('{#MyAppExeName}');
  KillProcessByName('DesktopCTLRecorder.exe');
end;

procedure KillAppFromUninstaller;
begin
  KillProcessByName('{#MyAppExeName}');
  KillProcessByName('DesktopCTLRecorder.exe');
end;

procedure DeleteDetectedDirectories;
var
  I: Integer;
begin
  // FoundPathsへ追加した時点でDesktopCTL本人確認済み。
  // 既存uninstaller実行後は確認用exe自体が消えるため、ここでは再判定しない。
  for I := 0 to GetArrayLength(FoundPaths) - 1 do
    DelTree(FoundPaths[I], True, True, True);
end;

procedure DeleteDetectedDirectoriesExceptCurrentApp;
var
  I: Integer;
begin
  // 実行中のunins000.exeがある{app}はInno Setup標準処理へ任せ、
  // 移動前の残存先や重複配置だけをここで追跡削除する。
  for I := 0 to GetArrayLength(FoundPaths) - 1 do
    if not IsSamePath(FoundPaths[I], ExpandConstant('{app}')) then
      DelTree(FoundPaths[I], True, True, True);
end;

function CopyDirectoryTree(SourceDir, DestinationDir: String): Boolean;
var
  FindRec: TFindRec;
  SourcePath, DestinationPath: String;
begin
  Result := True;
  if not DirExists(SourceDir) then
    Exit;

  if not ForceDirectories(DestinationDir) then
  begin
    Result := False;
    Exit;
  end;

  if FindFirst(AddBackslash(SourceDir) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          SourcePath := AddBackslash(SourceDir) + FindRec.Name;
          DestinationPath := AddBackslash(DestinationDir) + FindRec.Name;
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            if not CopyDirectoryTree(SourcePath, DestinationPath) then
              Result := False;
          end
          else if not CopyFile(SourcePath, DestinationPath, False) then
            Result := False;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function IsKeptDataEntry(Name: String): Boolean;
begin
  { 更新インストールで「初期状態に戻す」ときに残す調査用の記録（2026-10-06利用者合意：
    残すのはログのみ。実行ごとの画面状況記録と再現進行記録も、ログと並べて読む記録として残す）。
    システムログ記録も残す（2026-12-25利用者合意）。記録中の印は PrepareUpdate で消す。 }
  Result :=
    (CompareText(Name, 'logs') = 0) or
    (CompareText(Name, 'window_snapshot') = 0) or
    (CompareText(Name, 'reproduction_progress') = 0) or
    (CompareText(Name, 'system_log') = 0);
end;

procedure DeleteEntriesExcept(Directory: String; KeepData: Boolean; KeepLogRecords: Boolean; Purpose: String);
var
  FindRec: TFindRec;
  EntryPath: String;
  IsDirectory, Deleted: Boolean;
begin
  { Directory直下の項目を消す。KeepData=Trueならdataフォルダ、管理者の設定のadminフォルダ、
    旧版のlogsフォルダを残す（本体だけの置き換え）。KeepLogRecords=Trueなら調査用の記録を残す（data内の初期化）。 }
  if not DirExists(Directory) then
    Exit;

  if FindFirst(AddBackslash(Directory) + '*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name = '.') or (FindRec.Name = '..') then
          Continue;
        if KeepData and
           ((CompareText(FindRec.Name, 'data') = 0) or (CompareText(FindRec.Name, 'admin') = 0) or
            (CompareText(FindRec.Name, 'logs') = 0)) then
        begin
          InstallLog(Purpose + ': 残す ' + FindRec.Name);
          Continue;
        end;
        if KeepLogRecords and IsKeptDataEntry(FindRec.Name) then
        begin
          InstallLog(Purpose + ': 残す ' + FindRec.Name);
          Continue;
        end;

        EntryPath := AddBackslash(Directory) + FindRec.Name;
        IsDirectory := (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0;
        if IsDirectory then
          Deleted := DelTree(EntryPath, True, True, True)
        else
          Deleted := DeleteFile(EntryPath);
        InstallLog(Purpose + ': 削除 ' + FindRec.Name + ' result=' + BoolText(Deleted));
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

function TakeOverOtherInstallation(Path, TargetPath: String; ResetData: Boolean): Boolean;
var
  SourceData, TargetData, Destination: String;
  Index: Integer;
begin
  { 標準位置以外に見つかったインストール先。保存データは標準位置のdataへ直接コピーし、
    コピーできたことを確かめてから元の場所を消す（一時退避と書き戻しはしない）。 }
  Result := True;
  SourceData := AddBackslash(Path) + 'data';
  TargetData := AddBackslash(TargetPath) + 'data';

  if (not ResetData) and DirExists(SourceData) then
  begin
    if IsSamePath(Path, InstalledPath) and (not DirExists(TargetData)) then
      Destination := TargetData
    else
    begin
      Index := 1;
      while DirExists(AddBackslash(TargetData) + 'legacy_backup\recovered_installations\install_' + IntToStr(Index)) do
        Index := Index + 1;
      Destination := AddBackslash(TargetData) + 'legacy_backup\recovered_installations\install_' + IntToStr(Index);
    end;

    Result := CopyDirectoryTree(SourceData, Destination);
    InstallLog('別の場所の保存データを引き継ぎ from=' + SourceData + ' to=' + Destination +
      ' result=' + BoolText(Result));
    if not Result then
      Exit;
  end;

  InstallLog('別の場所を削除 path=' + Path + ' result=' + BoolText(DelTree(Path, True, True, True)));
end;

function JoinLines(Lines: TArrayOfString): String;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    if Result <> '' then
      Result := Result + Chr(13) + Chr(10);
    Result := Result + Lines[I];
  end;
end;

function FoundPathsText: String;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to GetArrayLength(FoundPaths) - 1 do
  begin
    if Result <> '' then
      Result := Result + '|';
    Result := Result + RemoveBackslashUnlessRoot(FoundPaths[I]);
  end;
end;

function RunDesktopCtlRaw(ExePath, Option, Extra: String; var Lines: TArrayOfString): Integer;
var
  ResultCode, I: Integer;
  ResultFile, Params: String;
begin
  { DesktopCTL.exe を「Option 結果ファイル Extra」で呼び、結果の行（UTF-8、BOM付き）を受け取る。 }
  SetArrayLength(Lines, 0);
  ResultFile := AddBackslash(GetTempDir) + 'desktopctl_installer_result.txt';
  DeleteFile(ResultFile);
  if not FileExists(ExePath) then
  begin
    SetArrayLength(Lines, 1);
    Lines[0] := 'DesktopCTL.exe が見つからないため、何も変えずに止めました（' + ExePath + '）。';
    Result := -1;
    Exit;
  end;
  Params := Option + ' "' + ResultFile + '"';
  if Extra <> '' then
    Params := Params + ' ' + Extra;
  if Exec(ExePath, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Result := ResultCode;
    if not (FileExists(ResultFile) and LoadStringsFromFile(ResultFile, Lines)) then
      SetArrayLength(Lines, 0);
  end
  else
  begin
    Result := -1;
    SetArrayLength(Lines, 1);
    Lines[0] := 'DesktopCTL.exe を起動できないため、何も変えずに止めました（' + SysErrorMessage(ResultCode) + '）。';
  end;
  InstallLog(Option + ' ' + Extra + ': exitCode=' + IntToStr(Result));
  for I := 0 to GetArrayLength(Lines) - 1 do
    InstallLog('  ' + Lines[I]);
end;

function RunDesktopCtl(ExePath, Option, Mode, Dirs: String; var Lines: TArrayOfString): Integer;
var
  ResultCode, I: Integer;
  ResultFile, Params: String;
begin
  { DesktopCTL.exe の確認（--installer-check）・初期化（--cleanup）を呼び、結果の行を受け取る（2026-12-17利用者合意）。
    初期化は記録（admin\policy.json）の値を使わず、DesktopCTL が書いたと分かるものだけを Windows 標準の状態へ揃える。
    結果の行は DesktopCTL.exe が UTF-8（BOM付き）で書く。 }
  SetArrayLength(Lines, 0);
  ResultFile := AddBackslash(GetTempDir) + 'desktopctl_installer_result.txt';
  DeleteFile(ResultFile);
  if not FileExists(ExePath) then
  begin
    SetArrayLength(Lines, 1);
    Lines[0] := '確認に使う DesktopCTL.exe が見つからないため、何も変えずに止めました（' + ExePath + '）。' +
      '新しいインストーラーの「アンインストール」から実行してください。';
    InstallLog(Option + ': 実行ファイルなし exe=' + ExePath);
    Result := -1;
    Exit;
  end;

  Params := Option + ' "' + ResultFile + '"';
  if Mode <> '' then
    Params := Params + ' ' + Mode;
  Params := Params + ' "' + Dirs + '"';
  if Exec(ExePath, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Result := ResultCode;
    if not (FileExists(ResultFile) and LoadStringsFromFile(ResultFile, Lines)) then
    begin
      SetArrayLength(Lines, 1);
      Lines[0] := '結果を読めませんでした（終了コード ' + IntToStr(ResultCode) + '）。';
    end;
  end
  else
  begin
    Result := -1;
    SetArrayLength(Lines, 1);
    Lines[0] := 'DesktopCTL.exe を起動できないため、何も変えずに止めました（' + SysErrorMessage(ResultCode) + '）。';
  end;
  InstallLog(Option + ' ' + Mode + ': exe=' + ExePath + ' dirs=' + Dirs + ' exitCode=' + IntToStr(Result));
  for I := 0 to GetArrayLength(Lines) - 1 do
    InstallLog('  ' + Lines[I]);
end;

function AskSignOut(Text: String): Boolean;
begin
  { DesktopCTL が設定したアカウントがサインインしたままのとき、サインアウトさせてよいかを尋ねる（2026-12-17利用者合意）。
    OK＝サインアウトさせて続ける、キャンセル＝状態を伝えて終了する。 }
  Result := MsgBox(Text + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
    '初期化するには、このアカウントをサインアウトする必要があります。' + Chr(13) + Chr(10) +
    'OK を押すと、このインストーラーがサインアウトさせて続けます（そのアカウントで保存していない作業は失われます）。' + Chr(13) + Chr(10) +
    'キャンセルを押すと、何も変えずに終了します。',
    mbConfirmation, MB_OKCANCEL) = IDOK;
  InstallLog('サインアウトの確認 OK=' + BoolText(Result));
end;

function BundledExePath: String;
begin
  { インストール済みの古い版には解除の入口がないため、このインストーラーが持つ実行ファイルを使う。
    取り出しは1回だけにする。約155MBあり、呼ぶたびに取り出すと毎回4秒ほど画面が固まった（2026-12-24 実機の記録）。 }
  Result := ExpandConstant('{tmp}\{#MyAppExeName}');
  if not FileExists(Result) then
    ExtractTemporaryFile('{#MyAppExeName}');
end;

{ ===== 進行の画面（2026-12-24利用者合意） =====
  「実行」のあとは、確認を最初に1回だけ出し、進み具合を1つの画面に並べて最後まで進める。
  途中で画面を出すのは、問題があったときだけ。細かい結果は記録（InstallLog）に残す。 }

const
  MAX_STEPS = 5;

procedure ShowProgressPage(Title, Description, Text: String);
var
  I, Y: Integer;
begin
  if ProgressPage = nil then
  begin
    ProgressPage := CreateOutputMarqueeProgressPage(Title, Description);
    Y := ProgressPage.ProgressBar.Top + ProgressPage.ProgressBar.Height + ScaleY(18);
    SetArrayLength(StepLabels, MAX_STEPS);
    for I := 0 to MAX_STEPS - 1 do
    begin
      StepLabels[I] := TNewStaticText.Create(WizardForm);
      StepLabels[I].Parent := ProgressPage.Surface;
      StepLabels[I].AutoSize := False;
      StepLabels[I].Left := 0;
      StepLabels[I].Top := Y;
      StepLabels[I].Width := ProgressPage.SurfaceWidth;
      StepLabels[I].Height := ScaleY(20);
      Y := Y + ScaleY(24);
    end;
  end;
  ProgressPage.Caption := Title;
  ProgressPage.Description := Description;
  SetArrayLength(StepNames, 0);
  for I := 0 to MAX_STEPS - 1 do
    StepLabels[I].Caption := '';
  ProgressPage.SetText(Text, '');
  ProgressPage.Show;
  ProgressPage.Animate;
end;

procedure AddStep(Name: String);
var
  N: Integer;
begin
  N := GetArrayLength(StepNames);
  SetArrayLength(StepNames, N + 1);
  StepNames[N] := Name;
end;

procedure ShowSteps(Current: Integer);
var
  I: Integer;
begin
  { Current より前は済んだもの、Current は今していること、後ろはこれからすること。 }
  for I := 0 to GetArrayLength(StepNames) - 1 do
  begin
    StepLabels[I].Font.Style := [];
    StepLabels[I].Font.Color := clWindowText;
    if (I < Current) and (Pos('|' + IntToStr(I) + '|', ProblemSteps) > 0) then
    begin
      StepLabels[I].Caption := '×  ' + StepNames[I] + '（一部できませんでした）';
      StepLabels[I].Font.Color := COLOR_RED;
    end
    else if I < Current then
    begin
      StepLabels[I].Caption := '✓  ' + StepNames[I];
      StepLabels[I].Font.Color := COLOR_GREEN;
    end
    else if I = Current then
    begin
      StepLabels[I].Caption := '▶  ' + StepNames[I];
      StepLabels[I].Font.Style := [fsBold];
    end
    else
    begin
      StepLabels[I].Caption := '・  ' + StepNames[I];
      StepLabels[I].Font.Color := COLOR_DESC;
    end;
  end;
  WizardForm.Refresh;
end;

procedure MarkProblem;
begin
  { 今の工程に、できなかったことがある（済みの印を付けない）。 }
  ProblemSteps := ProblemSteps + '|' + IntToStr(CurrentStep) + '|';
end;

procedure NextStep(Text: String);
begin
  CurrentStep := CurrentStep + 1;
  ShowSteps(CurrentStep);
  ProgressPage.SetText(Text, '');
  ProgressPage.Animate;
  if CurrentStep < GetArrayLength(StepNames) then
    InstallLog('工程 ' + IntToStr(CurrentStep + 1) + '/' + IntToStr(GetArrayLength(StepNames)) + ' ' + StepNames[CurrentStep]);
end;

function ProblemLines(Lines: TArrayOfString): String;
var
  I: Integer;
begin
  { 結果のうち、戻せなかった項目（×）だけ。なければ全部。 }
  Result := '';
  for I := 0 to GetArrayLength(Lines) - 1 do
    if Pos('×', Lines[I]) = 1 then
    begin
      if Result <> '' then
        Result := Result + Chr(13) + Chr(10);
      Result := Result + Lines[I];
    end;
  if Result = '' then
    Result := JoinLines(Lines);
end;

{ ===== はじめに設定するアカウント（2026-12-18利用者合意） =====
  インストール時に1つ指定する。だれを固定するかは、アプリの「固定する」で決める（2027-01-01利用者）。プロファイルを削除して真っさらから始めるか、
  そのまま使うかを選ばせる。削除は Windows の正式な仕組み（システムのプロパティの「ユーザー プロファイル」の削除と同じ）で行う。 }

function DesignatedAccountName: String;
begin
  if not RegQueryStringValue(HKLM64, 'SOFTWARE\MediaHouse\DesktopCTL', 'DesignatedAccount', Result) then
    Result := '';
end;

function SelectedAccountIndex: Integer;
begin
  Result := CmbAccount.ItemIndex;
  if (Result < 0) or (Result >= GetArrayLength(AccountNames)) then
    Result := -1;
end;

procedure UpdateAccountControls;
var
  I: Integer;
begin
  I := SelectedAccountIndex;
  if I < 0 then
  begin
    RadioDeleteProfile.Enabled := False;
    Exit;
  end;
  RadioDeleteProfile.Enabled := AccountHasProfile[I] = '1';
  if not RadioDeleteProfile.Enabled then
    RadioKeepProfile.Checked := True;
  if AccountHasProfile[I] <> '1' then
    LblAccountNote.Caption := AccountNames[I] + ' はまだ一度もサインインしていないため、プロファイルはありません（新しいアカウントと同じ状態から始まります）。'
  else if AccountSignedIn[I] = '1' then
    LblAccountNote.Caption := AccountNames[I] + ' は今サインインしています。プロファイルを削除するときは、サインアウトさせてから始めます（「実行」のあとに一度だけ確認します）。'
  else
    LblAccountNote.Caption := '';
end;

procedure AccountChanged(Sender: TObject);
begin
  UpdateAccountControls;
end;

procedure LoadAccounts;
var
  Lines: TArrayOfString;
  I, N: Integer;
  Line, Name, Rest, Designated: String;
begin
  if AccountsLoaded then
    Exit;
  AccountsLoaded := True;
  CmbAccount.Items.Clear;
  SetArrayLength(AccountNames, 0);
  SetArrayLength(AccountHasProfile, 0);
  SetArrayLength(AccountSignedIn, 0);
  RunDesktopCtlRaw(BundledExePath, '--list-accounts', '', Lines);
  Designated := DesignatedAccountName;
  { 1アカウント3行（名前／プロファイルあり 1・0／サインイン中 1・0）。区切り文字で分けると、
    日本語の名前で区切りの位置を数え違えた（2026-12-18 v1.18 で確認）。 }
  I := 0;
  while I + 2 < GetArrayLength(Lines) do
  begin
    Name := Trim(Lines[I]);
    Line := Trim(Lines[I + 1]);
    Rest := Trim(Lines[I + 2]);
    I := I + 3;
    if Name = '' then
      Continue;
    N := GetArrayLength(AccountNames);
    SetArrayLength(AccountNames, N + 1);
    SetArrayLength(AccountHasProfile, N + 1);
    SetArrayLength(AccountSignedIn, N + 1);
    AccountNames[N] := Name;
    AccountHasProfile[N] := Line;
    AccountSignedIn[N] := Rest;
    if AccountSignedIn[N] = '1' then
      CmbAccount.Items.Add(Name + '（サインイン中）')
    else
      CmbAccount.Items.Add(Name);
    if CompareText(Name, Designated) = 0 then
      CmbAccount.ItemIndex := N;
  end;
  if GetArrayLength(AccountNames) = 0 then
    LblAccountNote.Caption := '固定できる利用者のアカウントがありません。先に Windows の設定で、利用者用のローカルアカウント（標準ユーザー）を追加してから、もう一度実行してください。'
  else
  begin
    if CmbAccount.ItemIndex < 0 then
      CmbAccount.ItemIndex := 0;
    UpdateAccountControls;
  end;
end;

function NeedsAccountPage: Boolean;
begin
  { 新規インストールと初期状態に戻す更新では毎回尋ねる。そのままの更新では、未指定のときだけ尋ねる。 }
  if RadioFresh.Checked then
    Result := True
  else if RadioUpdate.Checked then
    Result := ChkResetData.Checked or (DesignatedAccountName = '')
  else
    Result := False;
end;

procedure SaveDesignatedAccount(Name: String);
begin
  RegWriteStringValue(HKLM64, 'SOFTWARE\MediaHouse\DesktopCTL', 'DesignatedAccount', Name);
  InstallLog('はじめに設定するアカウントを保存 name=' + Name + ' readBack=' + DesignatedAccountName);
end;

function PrepareUpdate(ResetData: Boolean): Boolean;
var
  I: Integer;
  TargetPath: String;
begin
  { 更新インストール。標準位置の本体ファイルだけを置き換え、保存データ(data)には触れない。
    ResetData=Trueなら、data内をログ類だけ残して消す（初期状態に戻す）。
    入れた場所・登録・ショートカット（自動起動を含む）はそのまま使う。 }
  Result := False;
  TargetPath := 'C:\MyApps\{#MyAppName}';
  InstallLog('更新インストール開始 reset=' + BoolText(ResetData) + ' target=' + TargetPath);

  for I := 0 to GetArrayLength(FoundPaths) - 1 do
    if (not IsSamePath(FoundPaths[I], TargetPath)) and DirExists(FoundPaths[I]) then
      if not TakeOverOtherInstallation(FoundPaths[I], TargetPath, ResetData) then
      begin
        MsgBox(
          '別の場所にあった保存データを引き継げなかったため、更新を中止しました。' + Chr(13) + Chr(10) +
          FoundPaths[I],
          mbError,
          MB_OK);
        InstallLog('更新インストール中止 reason=引き継ぎ失敗 path=' + FoundPaths[I]);
        Exit;
      end;

  DeleteEntriesExcept(TargetPath, True, False, '本体の置き換え');

  if ResetData then
  begin
    DeleteEntriesExcept(AddBackslash(TargetPath) + 'data', False, True, '初期状態に戻す');
    { システムログ記録は、残すのは記録だけ。記録中の印と読み終わりの位置は消し、前の記録が勝手に続かないようにする。 }
    DelTree(AddBackslash(TargetPath) + 'data\system_log\recording*.json', False, True, False);
    DelTree(AddBackslash(TargetPath) + 'data\system_log\cursors*.json', False, True, False);
    { 管理者の設定も保存データとして消す。起動の固定も外れるため、自動起動のショートカットも消す。 }
    if DirExists(AddBackslash(TargetPath) + 'admin') then
      InstallLog('初期状態に戻す: 削除 admin result=' +
        BoolText(DelTree(AddBackslash(TargetPath) + 'admin', True, True, True)));
    DeleteFile(ExpandConstant('{commonstartup}\{#MyAppName}.lnk'));
  end;

  WizardForm.DirEdit.Text := TargetPath;
  Result := True;
end;

procedure DeleteInstallRegistrationsAndShortcuts;
begin
  RegDeleteKeyIncludingSubkeys(HKLM, UNINSTALL_REG_KEY_CURRENT);
  RegDeleteKeyIncludingSubkeys(HKCU, UNINSTALL_REG_KEY_CURRENT);
  RegDeleteKeyIncludingSubkeys(HKLM, UNINSTALL_REG_KEY_STANDARD);
  RegDeleteKeyIncludingSubkeys(HKCU, UNINSTALL_REG_KEY_STANDARD);
  RegDeleteKeyIncludingSubkeys(HKCU, TRACKING_REG_KEY);
  { はじめに設定するアカウントの指定（新規インストールでは、このあと選んだものを書き直す） }
  RegDeleteValue(HKLM64, 'SOFTWARE\MediaHouse\DesktopCTL', 'DesignatedAccount');

  DeleteFile(ExpandConstant('{commonprograms}\{#MyAppName}.lnk'));
  DeleteFile(ExpandConstant('{commonprograms}\{#MyAppName} をアンインストール.lnk'));
  DeleteFile(ExpandConstant('{commondesktop}\{#MyAppName}.lnk'));
  DeleteFile(ExpandConstant('{userprograms}\{#MyAppName}.lnk'));
  DeleteFile(ExpandConstant('{userprograms}\{#MyAppName} をアンインストール.lnk'));
  DeleteFile(ExpandConstant('{userdesktop}\{#MyAppName}.lnk'));

  { 起動の固定で置く、全アカウント共通のスタートアップの自動起動ショートカット
    （StartupRegistration.ApplyCommonが作成）。旧版の利用者別のものも念のため消す。 }
  DeleteFile(ExpandConstant('{commonstartup}\{#MyAppName}.lnk'));
  DeleteFile(ExpandConstant('{userstartup}\{#MyAppName}.lnk'));
end;

procedure CleanAllDetectedInstallations;
var
  I: Integer;
begin
  { 新規インストール・アンインストール。検出したフォルダーを保存データごと消し、
    旧版の保存先・登録・ショートカットも消す。確認と Windows の設定の初期化は、先に RunSelectedAction が済ませる。
    カスタム操作ページのNextButtonClick中はインストール先が未確定。 }
  DeleteDetectedDirectories;
  for I := 0 to GetArrayLength(FoundPaths) - 1 do
    InstallLog('全削除 path=' + FoundPaths[I] + ' remaining=' + BoolText(DirExists(FoundPaths[I])));
  DeleteInstallRegistrationsAndShortcuts;
  InstallLog('全削除 登録・ショートカットを削除');
  WizardForm.DirEdit.Text := 'C:\MyApps\{#MyAppName}';
end;

function InSignedInList(Name: String; Lines: TArrayOfString): Boolean;
var
  I: Integer;
begin
  { --list-accounts の結果（1アカウント3行）から、今サインインしているかを読む。 }
  Result := False;
  I := 0;
  while I + 2 < GetArrayLength(Lines) do
  begin
    if CompareText(Trim(Lines[I]), Name) = 0 then
      Result := Trim(Lines[I + 2]) = '1';
    I := I + 3;
  end;
end;

function TraceAccountNames(Text: String): String;
begin
  { 確認の結果の一文から、アカウントの名前の部分だけを残す。位置を数えて切り出すと日本語で数え違えるため、
    決まった言葉を取り除く（取り除けなくても、読める文のまま残る）。 }
  Result := Text;
  StringChangeEx(Result, 'DesktopCTL が設定したアカウント（', '', True);
  StringChangeEx(Result, '）がサインインしたままです。', '', True);
end;

function InspectAndConfirm(AccountName: String; DeleteProfile: Boolean): Boolean;
var
  Lines: TArrayOfString;
  Code: Integer;
  SizeText, TraceNames, SignOutText, Gone, Kept, Text, NL: String;
begin
  { 何かを変える前に、必要なことをすべて調べ、確認を1回だけ出す（2026-12-24利用者合意）。
    キャンセルなら、本当に何も変えずに前の画面へ戻る。 }
  Result := False;
  NL := Chr(13) + Chr(10);
  NeedCleanup := (SelectedAction <> 'update') or ChkResetData.Checked;
  SignOutTarget := False;
  SignOutTraces := False;
  SizeText := '';
  TraceNames := '';
  SignOutText := '';

  ShowProgressPage('確かめています', 'まだ何も変えていません。', '始める前に、今の状態を確かめています…');
  try
    if AccountName <> '' then
    begin
      { 保存する前に、名前が実在するアカウントと一致するかを確かめる（2026-12-18 v1.18 の読み違いを受けて）。 }
      if RunDesktopCtlRaw(BundledExePath, '--profile-info', '"' + AccountName + '"', Lines) <> 0 then
      begin
        MsgBox(JoinLines(Lines) + NL + '何も変えずに止めました。', mbError, MB_OK);
        Exit;
      end;
      if GetArrayLength(Lines) >= 2 then
        SizeText := '（約 ' + Lines[1] + ' MB）';
    end;
    if DeleteProfile then
    begin
      { 画面を開いたあとにサインイン・サインアウトしていることがあるため、ここで見なおす。 }
      if RunDesktopCtlRaw(BundledExePath, '--list-accounts', '', Lines) <> 0 then
      begin
        MsgBox('アカウントの状態を確かめられないため、何も変えずに止めました。', mbError, MB_OK);
        Exit;
      end;
      SignOutTarget := InSignedInList(AccountName, Lines);
    end;
    if NeedCleanup then
    begin
      Code := RunDesktopCtl(BundledExePath, '--installer-check', 'cleanup', FoundPathsText, Lines);
      if Code = 3 then
      begin
        SignOutTraces := True;
        TraceNames := TraceAccountNames(JoinLines(Lines));
      end
      else if Code <> 0 then
      begin
        MsgBox(JoinLines(Lines), mbError, MB_OK);
        Exit;
      end;
    end;

    Gone := '';
    Kept := '';
    if DeleteProfile then
    begin
      Gone := Gone + '・' + AccountName + ' のファイル・ブラウザーのデータ・設定' + SizeText + NL;
      Kept := Kept + '・' + AccountName + ' のアカウントとパスワード' + NL;
    end
    else if AccountName <> '' then
      Kept := Kept + '・' + AccountName + ' のファイルや設定' + NL;
    if SelectedAction = 'update' then
    begin
      if ChkResetData.Checked then
      begin
        Gone := Gone + '・DesktopCTL の画面の記録と設定（すべてのアカウントの分）' + NL;
        Kept := Kept + '・DesktopCTL のログ' + NL;
      end
      else
        Kept := Kept + '・DesktopCTL の保存データ' + NL;
    end
    else if GetArrayLength(FoundPaths) > 0 then
      Gone := Gone + '・今入っている DesktopCTL と、その保存データ' + NL;
    if DeleteProfile or (SelectedAction = 'uninstall') then
      Kept := Kept + '・ほかのアカウントのファイル' + NL;

    if SignOutTarget then
      SignOutText := '・' + AccountName + ' をサインアウトします（保存していない作業は失われます）' + NL;
    if SignOutTraces and not (SignOutTarget and (CompareText(TraceNames, AccountName) = 0)) then
      SignOutText := SignOutText + '・DesktopCTL で設定したアカウント（' + TraceNames + '）をサインアウトします（保存していない作業は失われます）' + NL;

    { 消すものもサインアウトもなければ、確かめることはない。 }
    if (Gone = '') and (SignOutText = '') then
    begin
      Result := True;
      Exit;
    end;

    Text := '次の内容で始めます。' + NL + NL;
    if Gone <> '' then
      Text := Text + '消えるもの（元に戻せません）' + NL + Gone + NL;
    if Kept <> '' then
      Text := Text + '残るもの' + NL + Kept + NL;
    if SignOutText <> '' then
      Text := Text + '始める前にすること' + NL + SignOutText + NL;
    Text := Text + 'OK を押すと、最後まで自動で進みます。ふつうは1分以内です。' + NL +
      'キャンセルを押すと、何も変えずに前の画面へ戻ります。';
    Result := MsgBox(Text, mbConfirmation, MB_OKCANCEL or MB_DEFBUTTON2) = IDOK;
    InstallLog('実行の確認 OK=' + BoolText(Result) + ' signOutTarget=' + BoolText(SignOutTarget) +
      ' signOutTraces=' + BoolText(SignOutTraces) + ' cleanup=' + BoolText(NeedCleanup));
  finally
    ProgressPage.Hide;
  end;
end;

function SignOutBeforeStart(AccountName: String): Boolean;
var
  Lines: TArrayOfString;
  Code: Integer;
begin
  { 確認で OK をもらったアカウントだけを、何かを消す前にサインアウトさせる。 }
  Code := 0;
  if SignOutTarget then
    Code := RunDesktopCtlRaw(BundledExePath, '--signout', '"' + FoundPathsText + '" "' + AccountName + '"', Lines);
  if (Code = 0) and SignOutTraces then
    Code := RunDesktopCtl(BundledExePath, '--signout', '', FoundPathsText, Lines);
  Result := Code = 0;
  if not Result then
    MsgBox(JoinLines(Lines) + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
      '何も消していません。少し待ってから、もう一度「実行」を押してください。', mbError, MB_OK);
end;

function CleanupWindowsSettings: Boolean;
var
  Lines: TArrayOfString;
  Code: Integer;
begin
  { DesktopCTL が Windows に書いた設定を、記録に頼らず標準の状態へ揃える。項目ごとの結果は記録に残す。 }
  Code := RunDesktopCtl(BundledExePath, '--cleanup', '', FoundPathsText, Lines);
  if Code = 0 then
    Result := True
  else if Code = 1 then
    Result := MsgBox('Windows の設定に、戻せなかった項目があります。' + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
      ProblemLines(Lines) + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
      'このまま続けますか？（キャンセルすると、DesktopCTL と保存データを消さずに止めます）',
      mbConfirmation, MB_OKCANCEL) = IDOK
  else
  begin
    MsgBox(JoinLines(Lines) + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
      'DesktopCTL と保存データは消していません。', mbError, MB_OK);
    Result := False;
  end;
  if Code <> 0 then
    MarkProblem;
  InstallLog('初期化 code=' + IntToStr(Code) + ' 続行=' + BoolText(Result));
end;

function DeleteAccountProfile(Name: String): Boolean;
var
  Lines: TArrayOfString;
  Code: Integer;
  Extra: String;
begin
  Extra := '"' + Name + '"';
  { サインアウトの確認をもらっていれば、その間に入りなおしていても、サインアウトさせてから消す。 }
  if SignOutTarget then
    Extra := Extra + ' signout';
  Code := RunDesktopCtlRaw(BundledExePath, '--delete-profile', Extra, Lines);
  if Code = 0 then
    Result := True
  else
  begin
    Result := MsgBox(JoinLines(Lines) + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
      Name + ' をきれいな状態にできませんでした。DesktopCTL のインストールは続けますか？' + Chr(13) + Chr(10) +
      '（キャンセルすると、インストーラーを終了します）', mbConfirmation, MB_OKCANCEL) = IDOK;
    if not Result then
    begin
      WizardForm.Tag := 1;
      WizardForm.Close;
    end;
  end;
  ProfileCleaned := Code = 0;
  if not ProfileCleaned then
    MarkProblem;
  InstallLog('プロファイルの削除 code=' + IntToStr(Code) + ' 続行=' + BoolText(Result));
end;

function RunSelectedAction(AccountName: String; DeleteProfile: Boolean): Boolean;
var
  Title: String;
begin
  { 調べる → 確認（1回）→ 工程を順に行う。止まったら、そこから先へは進まない。 }
  Result := False;
  if not InspectAndConfirm(AccountName, DeleteProfile) then
    Exit;

  ProfileCleaned := False;
  if SelectedAction = 'uninstall' then
    Title := 'DesktopCTL を削除しています'
  else
    Title := 'インストールの準備をしています';
  ShowProgressPage(Title, '終わるまで、このままお待ちください。', '');
  try
    if SignOutTarget or SignOutTraces then
      AddStep('サインアウトする');
    if NeedCleanup then
      AddStep('DesktopCTL が変えた Windows の設定を戻す');
    if SelectedAction = 'update' then
      AddStep('古い本体を片付ける')
    else if GetArrayLength(FoundPaths) > 0 then
      AddStep('今入っている DesktopCTL を片付ける')
    else
      AddStep('インストール先を整える');
    if DeleteProfile then
      AddStep(AccountName + ' をきれいな状態にする');
    CurrentStep := -1;
    ProblemSteps := '';

    if SignOutTarget or SignOutTraces then
    begin
      NextStep('サインアウトしています。1分ほどかかることがあります…');
      if not SignOutBeforeStart(AccountName) then
        Exit;
    end;

    if NeedCleanup then
      NextStep('Windows の設定を戻しています…')
    else
      NextStep('片付けています…');
    KillAppBeforeWizard;
    InstallLog('実行中のアプリを終了 stillRunning=' + BoolText(IsProcessRunning('{#MyAppExeName}')));
    if NeedCleanup then
    begin
      { 何かを消す前に Windows の設定を戻す（止まったら、消さずに中止）。 }
      if not CleanupWindowsSettings then
        Exit;
      NextStep('片付けています…');
    end;

    if SelectedAction = 'update' then
    begin
      if not PrepareUpdate(ChkResetData.Checked) then
        Exit;
    end
    else
      CleanAllDetectedInstallations;

    if DeleteProfile then
    begin
      NextStep(AccountName + ' のファイルと設定を消しています。量が多いと数分かかることがあります…');
      if not DeleteAccountProfile(AccountName) then
        Exit;
    end;
    if AccountName <> '' then
      SaveDesignatedAccount(AccountName);

    { 済んだことが目に入るよう、全部に印が付いた状態を少しだけ見せる。 }
    NextStep('終わりました。');
    Sleep(800);
    ActionDone := True;
    Result := True;
  finally
    ProgressPage.Hide;
  end;
end;

function CleanAllDetectedInstallationsFromUninstaller(): Boolean;
var
  Code: Integer;
  Lines: TArrayOfString;
begin
  { setup.exe側と同じ追跡削除。実行中のunins000.exe自体は、
    Inno Setup標準処理と[UninstallDelete]が終了時に削除する。 }
  KillAppFromUninstaller;
  { 消す前に Windows の設定を戻す。アンインストーラーは実行ファイルを持たないため、
    インストール済みの実行ファイル（このアンインストーラーと同じ版）を使う。
    サインインのままなどの確認は InitializeUninstall で済ませてある（ここでは中止できない）。 }
  UninstallProgressForm.StatusLabel.Caption :=
    'DesktopCTL が Windows に書いた設定を、標準の状態に戻しています。しばらくお待ちください…';
  Code := RunDesktopCtl(AddBackslash(UninstallerDirectory) + '{#MyAppExeName}', '--cleanup', '', FoundPathsText, Lines);
  if not UninstallSilent then
  begin
    if Code = 0 then
      MsgBox('DesktopCTL が Windows に書いた設定を、標準の状態に戻しました。' + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
        JoinLines(Lines), mbInformation, MB_OK)
    else
      MsgBox('設定を戻せなかった項目があります（アンインストールは続けます）。' + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
        JoinLines(Lines), mbError, MB_OK);
  end;
  DeleteDetectedDirectoriesExceptCurrentApp;
  DeleteInstallRegistrationsAndShortcuts;
  Result := True;
end;

procedure ScheduleUninstallerDirectoryRemoval;
var
  ResultCode: Integer;
begin
  if not UninstallerDirectoryVerified then
    Exit;

  { unins000.exe終了後に、本人確認済みの実行フォルダーを削除する。
    フォルダー移動時はInno Setup内部のアプリパスが旧値のままになるため必要。 }
  Exec(
    ExpandConstant('{cmd}'),
    '/C ping 127.0.0.1 -n 3 >nul & rmdir /S /Q "' +
      UninstallerDirectory + '"',
    '',
    SW_HIDE,
    ewNoWait,
    ResultCode);
end;

function InitializeUninstall(): Boolean;
var
  Code: Integer;
  Lines: TArrayOfString;
  WaitForm: TSetupForm;
  WaitLabel: TNewStaticText;
begin
  UninstallerDirectory :=
    NormalizeDirectory(ExtractFileDir(ExpandConstant('{uninstallexe}')));
  UninstallerDirectoryVerified :=
    IsSafeAppDirectory(UninstallerDirectory);
  DetectInstallations;
  { 管理者のアカウントでサインインしているか、DesktopCTL が設定したアカウントがサインインしたままでないかを、
    何かを消す前に確かめる（満たさなければ何も変えずに中止。2026-12-17利用者合意）。 }
  Code := RunDesktopCtl(AddBackslash(UninstallerDirectory) + '{#MyAppExeName}', '--installer-check', 'cleanup',
    FoundPathsText, Lines);
  if Code = 3 then
  begin
    { サインインしたまま：OK＝サインアウトさせて続ける、キャンセル＝状態を伝えて終了する。 }
    if not AskSignOut(JoinLines(Lines)) then
    begin
      MsgBox(JoinLines(Lines) + Chr(13) + Chr(10) + Chr(13) + Chr(10) + '何も変えずにアンインストールを終了します。',
        mbInformation, MB_OK);
      Result := False;
      Exit;
    end;
    WaitForm := CreateCustomForm(ScaleX(420), ScaleY(80), False, False);
    try
      WaitForm.Caption := 'DesktopCTL のアンインストール';
      WaitForm.Position := poScreenCenter;
      WaitLabel := TNewStaticText.Create(WaitForm);
      WaitLabel.Parent := WaitForm;
      WaitLabel.Left := ScaleX(16);
      WaitLabel.Top := ScaleY(16);
      WaitLabel.Width := ScaleX(388);
      WaitLabel.WordWrap := True;
      WaitLabel.Caption := 'サインアウトさせています。しばらくお待ちください（1分ほどかかることがあります）。';
      WaitForm.Show;
      WaitForm.Refresh;
      Code := RunDesktopCtl(AddBackslash(UninstallerDirectory) + '{#MyAppExeName}', '--signout', '',
        FoundPathsText, Lines);
    finally
      WaitForm.Free;
    end;
    if Code <> 0 then
    begin
      MsgBox(JoinLines(Lines) + Chr(13) + Chr(10) + Chr(13) + Chr(10) + '何も変えずにアンインストールを終了します。',
        mbInformation, MB_OK);
      Result := False;
      Exit;
    end;
  end
  else if Code <> 0 then
  begin
    MsgBox(JoinLines(Lines), mbError, MB_OK);
    Result := False;
    Exit;
  end;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    CleanAllDetectedInstallationsFromUninstaller
  else if CurUninstallStep = usDone then
    ScheduleUninstallerDirectoryRemoval;
end;

function InitializeSetup(): Boolean;
var
  Code: Integer;
  Lines: TArrayOfString;
begin
  Result := True;
  SelectedAction := '';

  { 管理者のアカウントでサインインして実行しているときだけ進める（利用者のアカウントから管理者の許可で
    起動したときは、何も変えずに止める。2026-12-17利用者合意）。 }
  Code := RunDesktopCtl(BundledExePath, '--installer-check', 'logon', '', Lines);
  if Code <> 0 then
  begin
    MsgBox(JoinLines(Lines), mbError, MB_OK);
    Result := False;
    Exit;
  end;

  if IsProcessRunning('{#MyAppExeName}') then
  begin
    if MsgBox(
         'DesktopCTL が実行中です。終了してセットアップを続けますか？',
         mbConfirmation,
         MB_OKCANCEL) = IDOK then
      KillAppBeforeWizard
    else
      Result := False;
  end;
end;

procedure UpdateResetDataEnabled;
begin
  ChkResetData.Enabled := RadioUpdate.Checked and RadioUpdate.Enabled;
  if ChkResetData.Enabled then
    ChkResetData.Font.Color := COLOR_DESC
  else
    ChkResetData.Font.Color := COLOR_DESC_DISABLED;
end;

procedure ModeRadioClicked(Sender: TObject);
begin
  UpdateResetDataEnabled;
  { 次にアカウントを選ぶ画面があるときは「次へ」、ないときはここで「実行」 }
  if NeedsAccountPage then
    WizardForm.NextButton.Caption := '次へ'
  else
    WizardForm.NextButton.Caption := '実行';
end;

procedure InitializeWizard;
var
  PageWidth, Y: Integer;
  Bevel: TBevel;
  TitleLabel: TLabel;
  RuntimeLabel: TLabel;
  CountText: String;
begin
  DetectInstallations;

  WizardForm.Caption := '{#MyAppName} バージョン {#MyAppVersion} セットアップ';
  ModePage := CreateCustomPage(
    wpWelcome,
    '{#MyAppName} セットアップ',
    'お使いの環境を確認し、操作を選択してください。');

  PageWidth := ModePage.SurfaceWidth;
  Y := 8;

  TitleLabel := TLabel.Create(WizardForm);
  TitleLabel.Parent := ModePage.Surface;
  TitleLabel.Caption := '環境チェック結果';
  TitleLabel.Font.Size := 10;
  TitleLabel.Font.Style := [fsBold];
  TitleLabel.Left := 0;
  TitleLabel.Top := Y;
  TitleLabel.Width := PageWidth;
  Y := Y + 28;

  RuntimeLabel := TLabel.Create(WizardForm);
  RuntimeLabel.Parent := ModePage.Surface;
  RuntimeLabel.Caption := '.NET Desktop Runtime：追加インストール不要（アプリ本体に内蔵）';
  RuntimeLabel.Font.Color := COLOR_GREEN;
  RuntimeLabel.Left := 12;
  RuntimeLabel.Top := Y;
  RuntimeLabel.Width := PageWidth - 12;
  Y := Y + 22;

  LblAppStatus := TLabel.Create(WizardForm);
  LblAppStatus.Parent := ModePage.Surface;
  LblAppStatus.Left := 12;
  LblAppStatus.Top := Y;
  LblAppStatus.Width := PageWidth - 12;

  if GetArrayLength(FoundPaths) > 0 then
  begin
    if GetArrayLength(FoundPaths) = 1 then
      CountText := ''
    else
      CountText := '（' + IntToStr(GetArrayLength(FoundPaths)) + 'か所検出）';
    LblAppStatus.Caption :=
      'DesktopCTL v' + InstalledVersion + '：検出済み ' + CountText;
    LblAppStatus.Font.Color := COLOR_GREEN;
  end
  else
  begin
    LblAppStatus.Caption := 'DesktopCTL：未インストール';
    LblAppStatus.Font.Color := COLOR_RED;
  end;
  Y := Y + 30;

  Bevel := TBevel.Create(WizardForm);
  Bevel.Parent := ModePage.Surface;
  Bevel.Shape := bsTopLine;
  Bevel.Left := 0;
  Bevel.Top := Y;
  Bevel.Width := PageWidth;
  Bevel.Height := 2;
  Y := Y + 12;

  RadioFresh := TNewRadioButton.Create(WizardForm);
  RadioFresh.Parent := ModePage.Surface;
  RadioFresh.Caption := '新規インストール（既存を削除して新規）';
  RadioFresh.Font.Style := [fsBold];
  RadioFresh.Left := 0;
  RadioFresh.Top := Y;
  RadioFresh.Width := PageWidth;
  RadioFresh.Height := 20;
  RadioFresh.OnClick := @ModeRadioClicked;
  Y := Y + 20;

  LblDescFresh := TLabel.Create(WizardForm);
  LblDescFresh.Parent := ModePage.Surface;
  LblDescFresh.Caption :=
    '既存のDesktopCTLフォルダーと保存データを確認後に全削除し、初期状態でインストールします。';
  LblDescFresh.Left := 20;
  LblDescFresh.Top := Y;
  LblDescFresh.Width := PageWidth - 20;
  LblDescFresh.Font.Color := COLOR_DESC;
  Y := Y + 30;

  RadioUpdate := TNewRadioButton.Create(WizardForm);
  RadioUpdate.Parent := ModePage.Surface;
  RadioUpdate.Caption := '更新インストール（情報を引き継いで更新）';
  RadioUpdate.Font.Style := [fsBold];
  RadioUpdate.Left := 0;
  RadioUpdate.Top := Y;
  RadioUpdate.Width := PageWidth;
  RadioUpdate.Height := 20;
  RadioUpdate.OnClick := @ModeRadioClicked;
  Y := Y + 20;

  LblDescUpdate := TLabel.Create(WizardForm);
  LblDescUpdate.Parent := ModePage.Surface;
  LblDescUpdate.Caption :=
    'アプリ本体を上書きし、保存された画面配置・設定はそのまま引き継ぎます。';
  LblDescUpdate.Left := 20;
  LblDescUpdate.Top := Y;
  LblDescUpdate.Width := PageWidth - 20;
  LblDescUpdate.Font.Color := COLOR_DESC;
  Y := Y + 20;

  ChkResetData := TNewCheckBox.Create(WizardForm);
  ChkResetData.Parent := ModePage.Surface;
  ChkResetData.Caption := 'ログ以外の保存データを削除し、初期状態に戻して更新する';
  ChkResetData.Left := 40;
  ChkResetData.Top := Y;
  ChkResetData.Width := PageWidth - 40;
  ChkResetData.Height := 20;
  Y := Y + 30;

  RadioUninstall := TNewRadioButton.Create(WizardForm);
  RadioUninstall.Parent := ModePage.Surface;
  RadioUninstall.Caption := 'アンインストール';
  RadioUninstall.Font.Style := [fsBold];
  RadioUninstall.Left := 0;
  RadioUninstall.Top := Y;
  RadioUninstall.Width := PageWidth;
  RadioUninstall.Height := 20;
  RadioUninstall.OnClick := @ModeRadioClicked;
  Y := Y + 20;

  LblDescUninstall := TLabel.Create(WizardForm);
  LblDescUninstall.Parent := ModePage.Surface;
  LblDescUninstall.Caption :=
    '検出したDesktopCTLのインストールフォルダーを、保存データを含めて全削除します。';
  LblDescUninstall.Left := 20;
  LblDescUninstall.Top := Y;
  LblDescUninstall.Width := PageWidth - 20;
  LblDescUninstall.Font.Color := COLOR_DESC;

  RadioUpdate.Enabled := GetArrayLength(FoundPaths) > 0;
  RadioUninstall.Enabled := GetArrayLength(FoundPaths) > 0;

  if RadioUpdate.Enabled then
    RadioUpdate.Checked := True
  else
    RadioFresh.Checked := True;

  if not RadioUpdate.Enabled then
    LblDescUpdate.Font.Color := COLOR_DESC_DISABLED;
  if not RadioUninstall.Enabled then
    LblDescUninstall.Font.Color := COLOR_DESC_DISABLED;

  UpdateResetDataEnabled;
  ChkResetData.OnClick := @ModeRadioClicked;

  { はじめに設定するアカウント（2026-12-18利用者合意） }
  AccountPage := CreateCustomPage(ModePage.ID, 'はじめに設定するアカウント',
    'DesktopCTL ではじめに設定する、利用者のアカウントを1つ選んでください（ほかのアカウントも、あとから同じように設定できます）。');
  PageWidth := AccountPage.SurfaceWidth;
  Y := 4;

  TitleLabel := TLabel.Create(WizardForm);
  TitleLabel.Parent := AccountPage.Surface;
  TitleLabel.Caption := 'アカウント（管理者のアカウントは選べません）';
  TitleLabel.Left := 0;
  TitleLabel.Top := Y;
  Y := Y + 20;

  CmbAccount := TNewComboBox.Create(WizardForm);
  CmbAccount.Parent := AccountPage.Surface;
  CmbAccount.Style := csDropDownList;
  CmbAccount.Left := 0;
  CmbAccount.Top := Y;
  CmbAccount.Width := ScaleX(260);
  CmbAccount.OnChange := @AccountChanged;
  Y := Y + 34;

  RadioKeepProfile := TNewRadioButton.Create(WizardForm);
  RadioKeepProfile.Parent := AccountPage.Surface;
  RadioKeepProfile.Caption := 'プロファイルはそのまま使う';
  RadioKeepProfile.Font.Style := [fsBold];
  RadioKeepProfile.Left := 0;
  RadioKeepProfile.Top := Y;
  RadioKeepProfile.Width := PageWidth;
  RadioKeepProfile.Height := 20;
  RadioKeepProfile.Checked := True;
  Y := Y + 20;

  RuntimeLabel := TLabel.Create(WizardForm);
  RuntimeLabel.Parent := AccountPage.Surface;
  RuntimeLabel.Caption := '今のファイルや設定を残したまま、このアカウントを使います。';
  RuntimeLabel.Left := 20;
  RuntimeLabel.Top := Y;
  RuntimeLabel.Width := PageWidth - 20;
  RuntimeLabel.Font.Color := COLOR_DESC;
  Y := Y + 26;

  RadioDeleteProfile := TNewRadioButton.Create(WizardForm);
  RadioDeleteProfile.Parent := AccountPage.Surface;
  RadioDeleteProfile.Caption := 'プロファイルを削除して、新しいアカウントと同じ状態から始める';
  RadioDeleteProfile.Font.Style := [fsBold];
  RadioDeleteProfile.Left := 0;
  RadioDeleteProfile.Top := Y;
  RadioDeleteProfile.Width := PageWidth;
  RadioDeleteProfile.Height := 20;
  Y := Y + 20;

  RuntimeLabel := TLabel.Create(WizardForm);
  RuntimeLabel.Parent := AccountPage.Surface;
  RuntimeLabel.Caption := 'このアカウントのファイル・ブラウザーのデータ・設定はすべて消え、元に戻せません（アカウント自体とパスワードは残ります）。';
  RuntimeLabel.WordWrap := True;
  RuntimeLabel.Left := 20;
  RuntimeLabel.Top := Y;
  RuntimeLabel.Width := PageWidth - 20;
  RuntimeLabel.Font.Color := COLOR_RED;
  Y := Y + 40;

  LblAccountNote := TLabel.Create(WizardForm);
  LblAccountNote.Parent := AccountPage.Surface;
  LblAccountNote.WordWrap := True;
  LblAccountNote.Left := 0;
  LblAccountNote.Top := Y;
  LblAccountNote.Width := PageWidth;
  LblAccountNote.Height := 60;
  LblAccountNote.Caption := '';

  WizardForm.NextButton.Caption := '実行';
  WizardForm.BackButton.Visible := False;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if PageID = AccountPage.ID then
    Result := not NeedsAccountPage;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = ModePage.ID then
  begin
    ModeRadioClicked(nil);
    WizardForm.BackButton.Visible := False;
  end
  else if CurPageID = AccountPage.ID then
  begin
    LoadAccounts;
    WizardForm.NextButton.Caption := '実行';
    WizardForm.BackButton.Visible := True;
  end
  else if (CurPageID = wpSelectTasks) and ActionDone then
  begin
    { 片付けは済んでいるため、前の画面へは戻さない。 }
    WizardForm.BackButton.Visible := False;
    if ProfileCleaned and (not DoneNoteShown) then
    begin
      DoneNoteShown := True;
      WizardForm.SelectTasksLabel.Caption := AccountNames[SelectedAccountIndex] +
        ' をきれいな状態にしました。次のサインインで、新しいアカウントと同じ状態から始まります。';
      WizardForm.IncTopDecHeight(WizardForm.TasksList, WizardForm.AdjustLabelHeight(WizardForm.SelectTasksLabel));
    end;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;

  if CurPageID = AccountPage.ID then
  begin
    if SelectedAccountIndex < 0 then
    begin
      MsgBox(LblAccountNote.Caption, mbInformation, MB_OK);
      Result := False;
      Exit;
    end;
    InstallLog('はじめに設定するアカウント name=' + AccountNames[SelectedAccountIndex] + ' deleteProfile=' +
      BoolText(RadioDeleteProfile.Enabled and RadioDeleteProfile.Checked));
    Result := RunSelectedAction(AccountNames[SelectedAccountIndex],
      RadioDeleteProfile.Enabled and RadioDeleteProfile.Checked);
    Exit;
  end;

  if CurPageID <> ModePage.ID then
    Exit;

  if RadioFresh.Checked then
    SelectedAction := 'fresh'
  else if RadioUpdate.Checked then
    SelectedAction := 'update'
  else if RadioUninstall.Checked then
    SelectedAction := 'uninstall'
  else
  begin
    MsgBox('操作を選択してください。', mbInformation, MB_OK);
    Result := False;
    Exit;
  end;
  InstallLog('操作を選択 action=' + SelectedAction + ' reset=' + BoolText(ChkResetData.Checked));

  if SelectedAction = 'uninstall' then
  begin
    Result := False;
    if not RunSelectedAction('', False) then
      Exit;
    MsgBox('DesktopCTLを削除しました。' + Chr(13) + Chr(10) + Chr(13) + Chr(10) +
      'DesktopCTL で固定していたアカウントを元の状態で使うときは、プロファイルの初期化をおすすめします' +
      '（管理者のアカウントで、Windows の「システムのプロパティ」→「ユーザー プロファイル」から削除できます）。',
      mbInformation, MB_OK);
    WizardForm.Tag := 1;
    WizardForm.Close;
    Exit;
  end;

  { 次にアカウントを選ぶ画面があるときは、そこで実行する。 }
  if NeedsAccountPage then
    Exit;

  Result := RunSelectedAction('', False);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  { 片付けの間にタスクが動かしなおしていると、置きかえられないため、直前にもう一度止める。 }
  if CurStep = ssInstall then
    KillProcessByName('DesktopCTLRecorder.exe');
  if CurStep = ssPostInstall then
  begin
    { システムログ記録の、管理者の権限で動く記録役を登録する。失敗しても、ふだんの機能には影響しない。 }
    if not Exec(ExpandConstant('{commonpf}\DesktopCTL\DesktopCTLRecorder.exe'),
      '--install-recorder "' + ExpandConstant('{app}') + '"', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Code := -1;
    InstallLog('記録役の登録 code=' + IntToStr(Code));
    { 管理者のメモの置き場所。失敗しても、はじめの保存で許可を求めるだけ。 }
    if not Exec(ExpandConstant('{app}\DesktopCTL.exe'), '--prepare-notes', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Code := -1;
    InstallLog('メモの置き場所 code=' + IntToStr(Code));
    InstallLog('インストール完了 action=' + SelectedAction + ' app=' + ExpandConstant('{app}') +
      ' dataExists=' + BoolText(DirExists(ExpandConstant('{app}\data'))) +
      ' snapshot=' + BoolText(FileExists(ExpandConstant('{app}\data\snapshot.json'))) +
      ' accounts=' + BoolText(DirExists(ExpandConstant('{app}\data\accounts'))));
    SaveInstallLog;
  end;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if WizardForm.Tag = 1 then
    Confirm := False;
end;
