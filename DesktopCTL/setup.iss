; DesktopCTL Inno Setup Script
; 便利アプリシリーズ

#define MyAppName "DesktopCTL"
#define MyAppVersion "1.13"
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
Source: ".desktopctl-installation"; DestDir: "{app}"; Flags: ignoreversion

[Dirs]
; 保存データ・ログはアプリホルダー内のdataへ書き込む（StartFormと同じ）。
Name: "{app}\data"; Permissions: users-modify
Name: "{app}\data\logs"

[Registry]
Root: HKCU; Subkey: "Software\MediaHouse\DesktopCTL"; ValueType: string; ValueName: "CurrentInstallPath"; ValueData: "{app}"; Flags: uninsdeletekey

[UninstallDelete]
; アプリホルダーを丸ごと削除する。
Type: filesandordirs; Name: "{app}"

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
end;

procedure KillAppFromUninstaller;
begin
  KillProcessByName('{#MyAppExeName}');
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
    残すのはログのみ。実行ごとの画面状況記録と再現進行記録も、ログと並べて読む記録として残す）。 }
  Result :=
    (CompareText(Name, 'logs') = 0) or
    (CompareText(Name, 'window_snapshot') = 0) or
    (CompareText(Name, 'reproduction_progress') = 0);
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

function CleanupWindowsSettings(ExePath: String): Boolean;
var
  Lines: TArrayOfString;
  Code: Integer;
  Page: TOutputProgressWizardPage;
  Text: String;
begin
  { DesktopCTL が Windows に書いた設定を、記録に頼らず標準の状態へ揃える。時間がかかるため待たせる表示を出す。
    DesktopCTL の跡があるアカウントがサインインしたままなどで止まったときは、何も変えずに中止する。 }
  Page := CreateOutputProgressPage('設定を元に戻しています',
    'DesktopCTL が Windows に書いた設定を、標準の状態に戻しています。');
  Page.SetText('しばらくお待ちください（1分ほどかかることがあります）。', '');
  Page.ProgressBar.Style := npbstMarquee;
  Page.Show;
  try
    Code := RunDesktopCtl(ExePath, '--cleanup', '', FoundPathsText, Lines);
  finally
    Page.Hide;
  end;
  Text := JoinLines(Lines);
  if Code = 0 then
  begin
    MsgBox('DesktopCTL が Windows に書いた設定を、標準の状態に戻しました。' + Chr(13) + Chr(10) + Chr(13) + Chr(10) + Text,
      mbInformation, MB_OK);
    Result := True;
  end
  else if Code = 1 then
    Result := MsgBox('戻せなかった項目があります。' + Chr(13) + Chr(10) + Chr(13) + Chr(10) + Text +
      Chr(13) + Chr(10) + Chr(13) + Chr(10) + 'このまま続けますか？', mbConfirmation, MB_OKCANCEL) = IDOK
  else
  begin
    MsgBox(Text, mbError, MB_OK);
    Result := False;
  end;
  InstallLog('初期化 続行=' + BoolText(Result));
end;

function BundledExePath: String;
begin
  { インストール済みの古い版には解除の入口がないため、このインストーラーが持つ実行ファイルを使う。 }
  ExtractTemporaryFile('{#MyAppExeName}');
  Result := ExpandConstant('{tmp}\{#MyAppExeName}');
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

  KillAppBeforeWizard;
  InstallLog('実行中のアプリを終了 stillRunning=' +
    BoolText(IsProcessRunning('{#MyAppExeName}')));

  { 初期状態に戻すときは、何かを消す前に Windows の設定を戻す（止まったら何も変えずに中止）。 }
  if ResetData then
    if not CleanupWindowsSettings(BundledExePath) then
    begin
      InstallLog('更新インストール中止 reason=初期化を中止');
      Exit;
    end;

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

function CleanAllDetectedInstallations: Boolean;
var
  I: Integer;
begin
  { 新規インストール・アンインストール。検出したフォルダーを保存データごと消し、
    旧版の保存先・登録・ショートカットも消す。
    カスタム操作ページのNextButtonClick中はインストール先が未確定。 }
  KillAppBeforeWizard;
  InstallLog('実行中のアプリを終了 stillRunning=' +
    BoolText(IsProcessRunning('{#MyAppExeName}')));
  { 何かを消す前に Windows の設定を戻す（止まったら何も変えずに中止）。 }
  if not CleanupWindowsSettings(BundledExePath) then
  begin
    InstallLog('全削除 中止 reason=初期化を中止');
    Result := False;
    Exit;
  end;
  DeleteDetectedDirectories;
  for I := 0 to GetArrayLength(FoundPaths) - 1 do
    InstallLog('全削除 path=' + FoundPaths[I] + ' remaining=' + BoolText(DirExists(FoundPaths[I])));
  DeleteInstallRegistrationsAndShortcuts;
  InstallLog('全削除 登録・ショートカットを削除');
  WizardForm.DirEdit.Text := 'C:\MyApps\{#MyAppName}';
  Result := True;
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
  if Code <> 0 then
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
  WizardForm.NextButton.Caption := '実行';
  WizardForm.BackButton.Visible := False;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = ModePage.ID then
  begin
    WizardForm.NextButton.Caption := '実行';
    WizardForm.BackButton.Visible := False;
  end;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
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
    if MsgBox(
         '検出したDesktopCTLフォルダーを、保存データを含めて全削除します。' +
         Chr(13) + Chr(10) + 'よろしいですか？',
         mbConfirmation,
         MB_OKCANCEL) <> IDOK then
    begin
      Result := False;
      Exit;
    end;

    if not CleanAllDetectedInstallations then
    begin
      Result := False;
      Exit;
    end;
    MsgBox('DesktopCTLを削除しました。', mbInformation, MB_OK);
    WizardForm.Tag := 1;
    WizardForm.Close;
    Result := False;
    Exit;
  end;

  if SelectedAction = 'fresh' then
  begin
    if GetArrayLength(FoundPaths) > 0 then
      if MsgBox(
           '既存のDesktopCTLフォルダーと保存データを全削除してから' +
           Chr(13) + Chr(10) + '新規インストールします。よろしいですか？',
           mbConfirmation,
           MB_OKCANCEL) <> IDOK then
      begin
        Result := False;
        Exit;
      end;

    if not CleanAllDetectedInstallations then
    begin
      Result := False;
      Exit;
    end;
  end;

  if SelectedAction = 'update' then
  begin
    if ChkResetData.Checked then
    begin
      if MsgBox(
           '保存された画面配置・設定を削除して初期状態に戻します（ログは残します）。' +
           Chr(13) + Chr(10) + 'よろしいですか？',
           mbConfirmation,
           MB_OKCANCEL) <> IDOK then
      begin
        Result := False;
        Exit;
      end;
    end;

    if not PrepareUpdate(ChkResetData.Checked) then
    begin
      Result := False;
      Exit;
    end;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    InstallLog('インストール完了 action=' + SelectedAction + ' app=' + ExpandConstant('{app}') +
      ' dataExists=' + BoolText(DirExists(ExpandConstant('{app}\data'))) +
      ' snapshot=' + BoolText(FileExists(ExpandConstant('{app}\data\snapshot.json'))));
    SaveInstallLog;
  end;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if WizardForm.Tag = 1 then
    Confirm := False;
end;
