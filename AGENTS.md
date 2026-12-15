# ReDesktop プロジェクト作業規定

## 1. この規定の役割

このファイルは、CodexとClaude Codeを含むAIエージェントが、ReDesktopの判断と作業を始める前に従う唯一のプロジェクト入口である。セッションの進め方の基準は `_works/0000ルート基準.txt` に置き、この規定と併せて毎回適用する。現在の目的、管理境界、設計上の約束、実行条件、検証条件をここに置き、過去セッションの反省やAI個別メモを時系列に蓄積する場所にはしない。

判断の優先順位は次のとおりとする。

1. 現在の利用目的と、ユーザーが確定した設計判断
2. 本規定、`_works/0000ルート基準.txt`、本規定が明示する現行資料
3. 現在のソース、Git状態、実機ログ、保存データ、成果物
4. AI別メモ、申し送り、過去セッション履歴

現在の実装は実際の状態を示す証拠だが、それだけで正しい仕様とは限らない。古い記録や仮説は現在の実体と照合し、不明点を推測で補完しない。

## 2. 目的と完成条件

ReDesktopは、タスクトレイに常駐し、利用者がReDesktopの「PC終了」「PC再起動」を選んだときに、開いているアプリ、ファイル、フォルダー、Webページ、ログインアカウント、ウインドウの配置を記録し、次にWindowsが起動したときに確認なしでそのまま再現するWindows向けデスクトップ便利ツールである。

記録と再現の質は、姉妹アプリStartFormの現行実装と同等であることを求める（第8章）。単なるプロセス起動や、コード上で最後まで処理が通ったことを再現成功とはしない。

完成は次の両方で判断する。

1. 利用者の実作業で、反復して有益かつ安全に使える
2. 署名、インストーラー、利用案内を含む公開アプリとして成立する

## 3. 共同開発と変更権限

- ユーザーはディレクターとして、利用者の現実、目的、優先順位、実機観察、最終判断を担う
- AIは、資料・コード・履歴・ログ・成果物の確認、設計、実装、検証、記録を担う
- ユーザーへコード読解、内部識別子の理解、継続監視、AIが読むべき資料の再説明を負わせない
- AIは技術的な選択肢と影響を示すが、制作目的や公開判断を勝手に置き換えない
- 説明量、メモ量、試行回数を成果とせず、ユーザーの訂正・監督・再確認を減らして完成へ近づけたかで評価する

依頼種別ごとの権限は `_works/0000ルート基準.txt` の「段階ごとの権限」に従う。影響範囲は広く調べても、別目的の変更を同じ作業へ混ぜない。

## 4. 正式な経路と管理境界

ソースの実体はLinuxサーバー上にあり、Windows PCからローカル接続（UNC共有）で扱う。

~~~text
プロジェクト／Gitルート: \\192.168.0.123\home\adminterml1\app\ReDesktop_app
プログラムソース:       \\192.168.0.123\home\adminterml1\app\ReDesktop_app\ReDesktop
AGENTS.md:              \\192.168.0.123\home\adminterml1\app\ReDesktop_app\AGENTS.md
ルートセッション基準:   \\192.168.0.123\home\adminterml1\app\ReDesktop_app\_works\0000ルート基準.txt
Codex資料:              \\192.168.0.123\home\adminterml1\app\ReDesktop_app\.codex
Claude Code資料:        \\192.168.0.123\home\adminterml1\app\ReDesktop_app\.claude
共同作業資料:           \\192.168.0.123\home\adminterml1\app\ReDesktop_app\_works
Claude.ai共有資料:      \\192.168.0.123\home\adminterml1\app\ReDesktop_app\docs
生成物:                 \\192.168.0.123\home\adminterml1\app\ReDesktop_app\builds
~~~

Git保存対象は .gitignore、AGENTS.md、ReDesktop/、docs/ だけとする。docs/ はClaude.aiとの仕様相談で共有する資料の置き場で、GitHubへ同期して参照してもらう。内部の作業資料は _works/ に置き、docs/ へ混ぜない。.codex/、.claude/、_works/、builds/、ログ、キャッシュ、一時生成物、認証情報、OS固有データはGit保存しない。

- .gitignoreはGit保存境界であり、閲覧禁止規則ではない
- AI別資料は相互参照できるが、作成元以外のAIは変更しない。Codexは.claude/を、Claude Codeは.codex/を変更しない
- 認証情報はignoreだけに頼らず、共有ルートや平文資料へ置かない
- safe.directoryは現在のGitルートだけを限定登録し、ワイルドカードを使わない
- 管理対象の変更とGit保存にはユーザーの明示指示を必要とする
- コミットの名義は個人を特定しない値（`ReDesktop-dev <redesktop-dev@localhost>`）をGitルートのローカル設定に置く

Linuxサーバー上の実体を正とする。GitHubや外部で作られた資料（Claude.aiの仕様相談など）が古い版を前提にしていても、それは同期の食い違いにすぎない。作業は常に、AIが認識できる最新の実体から始め、食い違いは報告に一筆記す。

ローカルGitへのコミットを「Git保存」と呼ぶ。GitHub（`https://github.com/koita5959-ux/ReDesktop` の master）は、Claude.aiが仕様相談で参照するための写しであり、Git保存の後に `ReDesktop/sync-github.ps1` でローカル→GitHubの一方向だけ同期する。GitHub側の変更は取り込まず、Claude.aiの資料は docs/ へ写してからGit保存する。2026-10-04に記録・再生をStartForm方式へ刷新した際、Gitもこの構成で新しく始めた。それ以前の履歴（旧 `ReDesktop/.git`）は継承せず、`_works/Trash/旧Git_ReDesktop_20261004.git` に保管している。

## 5. Windows実行経路と既知のアクセス条件

読み取り、変更、Git、ビルド、署名、インストーラー生成、Windows実機ログ確認は、Windows上のローカルディレクトリを実行起点にし、対象引数へ第4章のUNC絶対パスを渡す。

- ツールの作業ディレクトリへUNCを指定しない
- 対象を別のUNC表記、ローカルコピー、SSHへ切り替えない。Sドライブ（`S:\app\ReDesktop_app`）は同じ共有実体を指すが、ツールや権限によって実行経路として同等にならない場合がある
- 通常の読み取りが拒否された場合は、同じ処理を承認付きで一度だけ実行する。同じ失敗を繰り返さない
- 一つの経路・ツールでのアクセス失敗を、対象不存在やプロジェクト破損と即断しない
- 日本語文書はUTF-8を明示して読む
- Linux側の所有者、権限、実行ビットをWindows側の都合で変更しない
- Windowsでしか確認できないGUI、ログ、レジストリ、署名をLinux側だけで完了扱いしない

ビルドと生成に使う道具（Windows側）:

~~~text
.NET SDK:   H:\VSCodium\portable-tools\dotnet\dotnet.exe（.NET 8、Windows Desktop SDKを含む）
Inno Setup: H:\VSCodium\portable-tools\innosetup\ISCC.exe（build-test-installer.ps1が自動検出）
~~~

マルチブート環境では、起動OS、参照できるセッション履歴、インストール済みアプリの実体、保存データ、ログの所在が一致するとは限らない。「現在のアプリ」「直近ログ」を一つのパスへ短絡せず、どのOS・どのアプリ実体に属するかを確認して対応付ける。

## 6. セッション開始と資料確認

環境の成立確認と、製品を理解する調査を混同しない。環境確認は一度かつ最小限にし、今回の判断に必要なソース、ログ、保存データ、履歴は省略せず十分に読む。

1. `_works/0000ルート基準.txt` と本規定を全体として適用する
2. 依頼の段階をルート基準の四段階のいずれかに定める
3. Gitルートと git status --short --branch を一度確認する
4. 未コミット変更があれば所有者と意味を確認し、上書きしない
5. 判断に関係する資料と実体を特定し、必要な対象は全文、または処理の入口から出口まで読む
6. 正常な環境確認を繰り返さず、本題へ進む

資料は次の条件で参照する。

- 前セッションからの引継ぎは `_works/次セッションへの申し送り.md` を読み、現在の実体と照合する
- Claude Code資料は .claude/ を、Codex資料は .codex/ を索引にする
- 姉妹アプリStartFormは必要時に参照できるが、参照だけで変更しない
- 更新日や記録量だけで正本を決めず、暫定情報、仮説、旧経路を確定事項へ昇格させない

## 7. インストール実機テストの経路

標準インストール先は C:\MyApps\ReDesktop である。実機テストでは次の実物を同じ実行として対応付ける。

~~~text
実行ファイル:         C:\MyApps\ReDesktop\ReDesktop.exe
実行ログ:             C:\MyApps\ReDesktop\data\logs\current.log（過去分は resume_{日時}.log）
終了直前の記録:       C:\MyApps\ReDesktop\data\state.json
定例状態:             C:\MyApps\ReDesktop\data\snapshot.json
復元予約:             C:\MyApps\ReDesktop\data\restore-request.txt
画面状況記録:         C:\MyApps\ReDesktop\data\window_snapshot\window_snapshot_*.json
再現進行記録:         C:\MyApps\ReDesktop\data\reproduction_progress\reproduction_progress_*.json
設定:                 C:\MyApps\ReDesktop\data\settings.json
テスト用セットアップ: \\192.168.0.123\home\adminterml1\app\ReDesktop_app\builds\ReDesktop_v{version}_setup.exe
~~~

非標準位置では、推測した既定位置でなく、実行中のReDesktop.exeの絶対パスとその親のdataを使う。必要なら HKCU\Software\MediaHouse\ReDesktop の既知インストール先を補助にする。

利用者が実行できるテストは「残したいウインドウを並べてReDesktopから再起動する」ことであり、得られる情報は基本的に再現できたか否かである。原因はログ以外から追えないため、推測で直す前にログで事実を確定させる。修正を依頼する際は、次のテストでログに何が出れば原因が確定するかを先に明確にする。StartFormと比べる場合は、同じ時間帯の `C:\MyApps\StartForm\data\logs\startform_*.log` と並べて読む。ユーザーの目視結果は重要な実機証拠として扱い、申告を疑う聞き返しより先にログの時系列と照合する。

## 8. 記録・再生の正本（StartForm）

記録（状況抽出）と再生（再現）の正本は、姉妹アプリStartForm（`\\192.168.0.123\home\adminterml1\app\StartForm_app`）の `main` ブランチである。一致条件、表示待ちと段階責任、利用者データの安全、ログと画面状況記録、共通実装とアプリ固有例外は、StartFormの `AGENTS.md` 第8〜12章をそのまま適用する。

2026-10-04に、StartForm `main`（`3a69d2bb`）の次のファイルを、名前空間（`StartForm`→`Resume`）だけ変えて移植した。その後の取り込みは次のとおり（ファイルごとの移植元の版）。

- 2026-10-05: `ProfileExecutor`・`WaitWeights` を `882d9e04`（同じアプリの窓を続けて閉じる前に画面の落ち着きを確かめる）へ更新

- そのまま移植したもの: `AcrobatDocumentCapturer`、`AdobeDocumentCapturer`、`AdobeRecentDocumentCapturer`、`AppLaunchProfileStore`、`BrowserUrlCapturer`、`CaptureProgressInfo`、`CaptureTimeout`、`ChromeProfileDetector`、`ChromiumHistoryUrlCapturer`、`CloseWindowsProgress`、`CommandLineParser`、`DisplayEnvironment`、`ExecutionOverlayStatusForm`、`FileDialogHistoryCapturer`、`FileInUseChecker`、`FreeCadDocumentCapturer`、`LegacyBrowserUrlCapturer`、`LibreOfficeDocumentCapturer`、`MicrosoftOfficeDocumentCapturer`、`Models`、`NotepadOpenFileCapturer`、`NotepadSessionCapturer`、`OfficeDocumentWindow`、`OneNoteSectionCapturer`、`OptionSettings`、`PhotosFileInfoCapturer`、`ProfileExecutor`、`ProfileService`、`RecentAppListDocumentCapturer`、`RecentDocumentCapturer`、`ReproductionProgressService`、`StillnessProbe`、`TabConsolidator`、`TabProbeWorker`、`UserActionRequiredDialog`、`VisualStudioCodeActiveTabCapturer`、`VisualStudioCodeWorkspaceCapturer`、`WaitWeights`、`WindowClassifier`、`WindowHelper`、`WindowSnapshotRecorder`、`WindowsApplicationSupport`、`app_launch_library.json`
- ReDesktop向けに変えたもの: `AppPaths`（ReDesktopのdata、旧データの移行、レジストリ名）、`ExecutionLogger`（current.log方式を維持し書式をStartFormと同じにした）、`ScreenCapturer`（除外する自アプリ名を `ReDesktop`・旧名 `Resume` にし、文言1か所を変更）、`ChromiumHistoryUrlCapturer`・`WindowsApplicationSupport`・`ProfileExecutor`の名前文字列やコメント各1か所
- ReDesktop固有のもの: `Program`、`MainForm`、`AppSettings`、`SettingsForm`、`WindowListForm`、`BootController`、`RestoreStateStore`、`RefreshTray.ps1`

StartFormの修正を取り込むときは、そのまま移植したファイルを同じ手順（コピー→名前空間置換）で入れ直し、ReDesktop向けに変えたものだけ差分を確認する。そのまま移植したファイルへReDesktop独自の修正を加えない（次の取り込みで消えるうえ、両アプリの比較検証が成り立たなくなる）。ReDesktopで見つけた記録・再生の不具合は、StartForm側の課題として報告し、どちらから直すかをユーザーと確認する。

StartFormは公開済みで独自に更新が進むため、StartForm側の改善はReDesktopへ自動的には反映されない。Git履歴を把握しながら、取り込む修正を判断する。再現できているかの検証は、ReDesktop単体の結果だけでなく、StartFormの再現・画面記録との違いの有無まで含める。

両アプリの違いは、StartFormが「再起動せずに今の画面へ再現する」のに対し、ReDesktopは「次回のWindows起動時に再現する」ことにある。再現の中身はStartFormで検証し、ReDesktopでは起動時に特有の次の3点だけを実機で確認する（2026-10-05、ユーザーと合意）。

1. 起動直後でも画面は空とは限らない。OSのスタートアップに登録されたChrome等が復元と同時に開くため、二重に開かないこと
2. ReDesktopはメイン画面を持たないため、StartFormがメイン画面で行う最終の重なり順の確定と知らせの前面表示を、見えない本体で代わりに行っている。これが働くこと
3. トレイからの記録 → アプリを閉じる → 再起動 → 復元予約の判定 → 再現、の一連の流れ

**両アプリは別々の2本のアプリとしてリリースする。共有のコードファイル（共通プロジェクト、ファイルのリンク参照、サブモジュール、シンボリックリンク等）を使ってはならない。** ソースは各アプリが自分の複製として持ち、それぞれのソースを個別に編集・ビルド・保存する。ここでいう「一括で直す」は、同じ修正をそれぞれの複製へ反映することであり、コードを共有することではない。

この3点が実機で一度通った後は、記録・再生の修正をStartFormで行って検証し、本章の手順でReDesktopへ取り込むことで、両アプリを一括で直す。取り込んだ後に3点に関わる変化がある場合だけ、ReDesktopで再確認する。StartForm側の`AGENTS.md`には、この部品をReDesktopが使っていることがまだ記載されていない（2026-10-05確認）。3点の確認後に、StartForm側の作業としてユーザーと記載を決める。

## 9. ReDesktop固有の流れ

- 「PC終了」「PC再起動」（`MainForm.ShutdownOrRestart`）: ログのアーカイブ → 記録（進行表示・中断可）→ 記録に漏れがあれば内容を知らせて継続を確認 → `state.json`保存 → 復元予約作成 → `ProfileExecutor.CloseAllWindowsAsync`でアプリを閉じる → `BootController.Execute`。記録0件・中断、保存や予約の失敗ではOSを終了しない。閉じる処理は強制終了せず、閉じられなかった窓が残れば「続行／もう一度閉じる／中止」を聞き、中止なら復元予約を消す。
- 次回起動時（`RestoreOnStartup`）: 復元予約があり、予約後にWindowsが実際に再起動されていれば、予約を一度だけ消費して確認なしで `state.json` を再現する。通常のWindows起動、ReDesktop単体の再起動では復元しない。インストール直後の自動起動は `--installed` 付きで、復元を必ずスキップする（外すと前回の記録が無確認で再現される）。
- 記録時と画面環境（モニター構成・解像度・拡大率）が違う場合だけ、復元前に続けるかを聞く（StartFormと同じ）。
- OS標準のシャットダウン・ログオフでは記録しない。`SystemEvents.SessionEnding` が発火せず終了処理中に他アプリが先に閉じるケースを実機で確認しており（2026-08-19）、StartForm並みの記録は30窓で9〜10秒、42窓で18秒かかる（2026-10-04、StartFormの実機ログ）ため、終了処理の短い時間に収まらない。
- OSのスタートアップアプリとの二重起動は、StartFormの再現Step1が記録と同じ内容の既存窓を使い回すことで防ぐ。件数による一律除外へ戻さない（Chrome/Edgeの複数画面が未復元になる）。
- `BootController` は、次回起動先の固定（`bcdedit /bootsequence {current}`）と休止状態・高速スタートアップの無効化を、その処理だけUAC昇格して行ってから `shutdown /r` または `/s`（強制終了の指定なし）を呼ぶ。マルチブートか単一ブートかを事前判定せず、常に固定を試みる（非昇格の列挙が失敗して固定がスキップされ、ブート選択画面が出た不具合があったため）。昇格の拒否や失敗時はログに残して通常の終了へ進む。
- 定例状態（`snapshot.json`）: 設定画面の「現在状況保存」で記録し、「保存を復元する」で、今のアプリへ閉じる指示を送った後に再現する。設定画面の一覧でチェックを外したアプリは復元しない。

## 10. ログと記録

- ログは `{app}\data\logs\current.log` に常に追記する。書式はStartFormと同じ（`[区分][Step工程][対象アプリ]`）で、記録・再生の中身のログはStartFormと同一の文言で出る。
- アーカイブは「PC終了」「PC再起動」の開始時（`ExecutionLogger.MarkNewSession`）だけ行う。これにより、終了前の記録と再起動後の復元が、プロセスをまたいでも1本の `current.log` に連続して残る。過去分は `resume_{日時}.log`（20件・14日で整理）。
- ブラウザー等の読み取りは、StartFormと同じくReDesktop.exe自身を子プロセス（`--tab-probe`）として起動して行い、子プロセスも同じ `current.log` へ書く。この入口は多重起動判定より前に置く。
- 画面状況記録と再現進行記録は、StartFormと同じく実行ごとに `data` へ残る。
- このログは利用者が読むものではなく、次の調査者（AI）が原因を追うためのもの。見落としが起きにくい形を優先する。
- 保存データはすべて `{app}\data` に置き、アプリホルダーを移動しても付いて行く。旧版（v1.17以前）の `%AppData%\ReDesktop\Resume\` と `{app}\logs\` は、初回起動時に `AppPaths` が `data` へ移す。

## 11. 実装と標準検証

~~~text
言語／UI:        C# / Windows Forms（UI AutomationのためWPFも参照）
基盤:            .NET 8
対象:            win-x64
対応OS:          Windows 10 / Windows 11
配布形式:        self-contained / single-file
インストーラー:  Inno Setup
~~~

- 症状を直す前に、同じ判定、保存項目、起動経路、待機、最終確認が使われる範囲を検索する
- 影響範囲を広く確認することと、変更範囲を広げることを混同しない
- 1つの環境で直ったことを、他のOS世代・他の環境で壊れていない根拠にしない
- 長く検証された箇所を、整理目的だけの大規模変更で崩さない
- ビルド成功を、ロジック、利用者データの安全、実機挙動の正しさへ拡大解釈しない

ソース修正では、対象差分と関連箇所、git diff --check、修正箇所のロジックがなぜ正しいかの確認、dotnet build ReDesktop/ReDesktop.csproj -c Release、必要な実機確認を順に行う。実機でしか確認できない項目は未確認と明示する。bin/、obj/、publish/は一時生成物でGit保存しない。

## 12. インストーラーと成果物

テスト用生成は ReDesktop/build-test-installer.ps1（StartFormと同じ方式）を標準入口とし、UNC上のスクリプトを最初から一度だけ実行する。publish、Inno Setup、zip、ハッシュ作成を手作業で重複させず、明示指示がなければバージョンを変更しない。スクリプトはUTF-8 BOM付きで保存する（BOMなしだとWindows PowerShell 5.1が日本語を文字化けさせる）。スクリプトの子プロセスが残る場合があるため、再実行前に残存プロセスを確認し、同じ出力先で二重実行しない。

~~~text
publish:        ReDesktop/publish/
Inno Setup:     ReDesktop/setup.iss
セットアップ:   builds/ReDesktop_v{version}_setup.exe
配布zip:        builds/ReDesktop_v{version}_setup.zip（セットアップexe・ご利用にあたって.txt・SHA-256の3点。理由なく削らない）
SHA-256:        builds/ReDesktop_v{version}_setup.SHA256.txt
~~~

テスト用は、ユーザーが「テスト用インストーラーを作成して」等と明示した場合に、署名なしpublish、Inno Setup、zip、SHA-256、成果物検証、必要な入力資材のGit保存までを含めて行う。テスト用と公開用を別名で併存させず、同名成果物を更新する。

公開用はユーザーが署名付き公開物を明示した場合だけ作る。手順はアプリ横断で共通のため `StartForm_app/_works/Azure Artifact Signingコード署名化にあたり.txt` を正とする。アプリ本体とインストーラーの署名者、タイムスタンプ、証明書チェーンを確認し、署名後にzipとSHA-256を作り直す。確認できなければ公開可能と判断しない。

setup.iss の約束:

- 本人確認（`IsSafeReDesktopDirectory`）は、マーカーファイルのGUID、`ReDesktop.exe`（または旧 `Resume.exe`）の存在、フォルダー名だけを根拠にする。Inno Setup共通の `unins000.exe` を条件に使わない（2026-08-17、同じ C:\MyApps 配下のStartFormを本人と誤認して削除した）。新規インストール前の整理、内蔵アンインストール、独立アンインストールの3経路は同じ検出と削除範囲を共有する。
- 更新インストールは、検出した各インストール先の `data`（と旧 `logs`）を一時退避し、入れ直した後に `{app}\data` へ戻す。新規インストール・アンインストールでは `data` と旧 `%AppData%\ReDesktop` も削除する。
- `[Code]` のコメントは波カッコで囲むため、コメント中に `{app}` 等の定数記法を書かない（「appフォルダ」と書く）。
- インストール・更新・アンインストールの前に `ReDesktop.exe`／旧 `Resume.exe` を終了させ、`RefreshTray.ps1` でトレイのゴーストアイコンを除去する。更新後はトレイアイコンが1つだけであることを実機で確認する。

バージョン番号は明示指示がある場合だけ、`ReDesktop/ReDesktop.csproj`、`ReDesktop/setup.iss`、`ReDesktop/ご利用にあたって.txt` をそろえて更新する（build-test-installer.ps1がcsprojとsetup.issの一致を確認する）。

## 13. 対話、終了確認、規定改訂

- 対話を重視する。結論または確認できた要点から短く伝え、ユーザーの判断・操作・安全に影響する新事実を途中報告する
- **選択肢を並べて選ばせる回答方式（選択式の質問画面、番号や記号で選ばせる問いかけ）を使わない。** 判断が必要な点は、推奨とその理由を言葉で示し、ユーザーの言葉での返答を待つ
- 内部識別子は必要な場合だけ利用者に関係する意味へ翻訳する
- 認識のずれを指摘されたら、説明や修正案を増やす前に、誤認した前提と訂正内容を確定する
- 安全確認では、何をするか、読み取りか変更か、対象範囲、許可時の影響を平易に示す

変更後は、変更ファイルと意図しない差分、git diff --check、必要なビルドと成果物検証、Git対象外資料を誤追跡していないこと、ユーザーの既存変更を保持していること、未実施の実機確認を確認する。

AGENTS.mdは成り行きの追記帳にしない。改訂時は全文と参照関係を確認し、同じ意味の規則を重ねず、古い経路・暫定判断・反省記録を残さない。詳細な経緯は申し送りや資料へ分離する。改訂はGit差分で確認し、責任ある一つのコミットへ保存する。
