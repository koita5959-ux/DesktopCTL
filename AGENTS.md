# DesktopCTL プロジェクト作業規定

## 1. この規定の役割

このファイルは、CodexとClaude Codeを含むAIエージェントが、DesktopCTLの判断と作業を始める前に従う唯一のプロジェクト入口である。セッションの進め方の基準は `_works/0000ルート基準.txt` に置き、この規定と併せて毎回適用する。現在の目的、管理境界、設計上の約束、実行条件、検証条件をここに置き、過去セッションの反省やAI個別メモを時系列に蓄積する場所にはしない。

判断の優先順位は次のとおりとする。

1. 現在の利用目的と、ユーザーが確定した設計判断
2. 本規定、`_works/0000ルート基準.txt`、本規定が明示する現行資料
3. 現在のソース、Git状態、実機ログ、保存データ、成果物
4. AI別メモ、申し送り、過去セッション履歴

現在の実装は実際の状態を示す証拠だが、それだけで正しい仕様とは限らない。古い記録や仮説は現在の実体と照合し、不明点を推測で補完しない。

## 2. 目的と完成条件

DesktopCTLは、**指定したアカウントを、記録した画面と許可した範囲だけで起動させる**、Windows向けの利用者権限指定アプリである。2026-12-16に、旧ReDesktop（PC終了・再起動の前に画面を記録し、次の起動で再現する常駐ツール）から改名し、基本機能だけに組み直した。ReDesktopの仕様（PC終了・再起動、復元予約、起動先OSの固定、設定画面、トレイ常駐）は引き継がない。

ユーザーが確定した基本仕様（2026-12-16）:

- 管理者
  1. 現在の画面を記録する
  2. 起動アカウントを指定する
  3. 起動を許可する範囲を指定する
  4. 以降の起動をその内容に固定する（指定が優先。解除できる）
  5. 「管理者として実行」以外は、サインイン中のアカウントで起動する
- 利用者のアカウント: 記録の状況を見るだけで、設定はできない

記録・再現は1種類だけとし、多様な記録・再現は姉妹アプリStartFormが担う。記録と再現の質はStartFormの現行実装と同等であることを求める（第8章）。

`docs/` の仕様資料（管理強化仕様など）は組み直し前の内容を含む。上記の基本仕様と食い違う場合は基本仕様を正とする。

完成は次の両方で判断する。

1. 利用者の実作業で、反復して有益かつ安全に使える
2. 署名、インストーラー、利用案内を含む公開アプリとして成立する

この2つは片方が終わってから次ではなく、並行して確かめる。機能数、コード量、ビルド成功、一つの環境での一度の成功だけで完成としない。Windowsの変化に対して場当たり的な抜け道へ依存せず、C#、.NET、正規署名、正式な配布方法を重視する。DesktopCTLは公開ダウンロード可能なアプリを目指し、公開の進め方は便利アプリシリーズ共通の型（第12章）に従う。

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
プロジェクト／Gitルート: \\192.168.0.123\home\adminterml1\app\DesktopCTL_app
プログラムソース:       \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\DesktopCTL
AGENTS.md:              \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\AGENTS.md
ルートセッション基準:   \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\_works\0000ルート基準.txt
Codex資料:              \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\.codex
Claude Code資料:        \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\.claude
共同作業資料:           \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\_works
Claude.ai共有資料:      \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\docs
生成物:                 \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\builds
~~~

Git保存対象は .gitignore、AGENTS.md、DesktopCTL/、docs/ だけとする。docs/ はClaude.aiとの仕様相談で共有する資料の置き場で、GitHubへ同期して参照してもらう。内部の作業資料は _works/ に置き、docs/ へ混ぜない。.codex/、.claude/、_works/、builds/、ログ、キャッシュ、一時生成物、認証情報、OS固有データはGit保存しない。

- .gitignoreはGit保存境界であり、閲覧禁止規則ではない
- AI別資料は相互参照できるが、作成元以外のAIは変更しない。Codexは.claude/を、Claude Codeは.codex/を変更しない
- 認証情報はignoreだけに頼らず、共有ルートや平文資料へ置かない
- safe.directoryは現在のGitルートだけを限定登録し、ワイルドカードを使わない
- 管理対象の変更とGit保存にはユーザーの明示指示を必要とする
- コミットの名義は個人を特定しない値をGitルートのローカル設定に置く（現在は `ReDesktop-dev <redesktop-dev@localhost>`）

Linuxサーバー上の実体を正とする。GitHubや外部で作られた資料（Claude.aiの仕様相談など）が古い版を前提にしていても、それは同期の食い違いにすぎない。作業は常に、AIが認識できる最新の実体から始め、食い違いは報告に一筆記す。

ローカルGitへのコミットを「Git保存」と呼ぶ。GitHub（`https://github.com/koita5959-ux/DesktopCTL` の main）は、Claude.aiが仕様相談で参照するための写しであり、Git保存の後に `DesktopCTL/sync-github.ps1` で同期する。Claude.ai は GitHub の main の docs/ に直接保存してよい。同期のとき、docs/ の中だけを変えた GitHub 側の保存は取り込む。docs/ 以外に触れる GitHub 側の保存があれば、取り込まずに止めて報告する。旧 `ReDesktop` リポジトリーは刷新前との比較用に残し、同期しない。

## 5. Windows実行経路と既知のアクセス条件

読み取り、変更、Git、ビルド、署名、インストーラー生成、Windows実機ログ確認は、Windows上のローカルディレクトリを実行起点にし、対象引数へ第4章のUNC絶対パスを渡す。

- ツールの作業ディレクトリへUNCを指定しない
- 対象を別のUNC表記、ローカルコピー、SSHへ切り替えない。Sドライブ（`S:\app\DesktopCTL_app`）は同じ共有実体を指すが、ツールや権限によって実行経路として同等にならない場合がある
- 通常の読み取りが拒否された場合は、同じ処理を承認付きで一度だけ実行する。同じ失敗を繰り返さない
- 一つの経路・ツールでのアクセス失敗を、対象不存在やプロジェクト破損と即断しない
- 日本語文書はUTF-8を明示して読む
- Linux側の所有者、権限、実行ビットをWindows側の都合で変更しない
- Windowsでしか確認できないGUI、ログ、レジストリ、署名をLinux側だけで完了扱いしない

ビルドと生成に使う道具（Windows側）:

~~~text
.NET SDK:   C:\Program Files\dotnet\dotnet.exe（.NET 8 SDK。パスが通っている）
Inno Setup: C:\Program Files (x86)\Inno Setup 6\ISCC.exe（build-test-installer.ps1が自動検出）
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

- 前セッションからの引継ぎは `_works/次セッションへの申し送り.md` を読み、現在の実体と照合する。ReDesktop時代の記述は経緯として読み、現行仕様の根拠にしない
- Claude Code資料は .claude/ を、Codex資料は .codex/ を索引にする
- 姉妹アプリStartFormは必要時に参照できるが、参照だけで変更しない
- 更新日や記録量だけで正本を決めず、暫定情報、仮説、旧経路を確定事項へ昇格させない

## 7. インストール実機テストの経路

標準インストール先は C:\MyApps\DesktopCTL である。**便利アプリシリーズの規則として、`C:\MyApps` にアプリのフォルダーを作り、本体・保存データ・設定・ログなど関連ファイルをすべてその中で完結させる**（StartFormと同じ。%AppData%・%ProgramData% 等へ置かない）。フォルダーの外に置くのは、Windowsの仕組み上そこにしか置けないもの（スタートメニュー・デスクトップ・スタートアップのショートカット、アプリ一覧への登録、インストール先の追跡用の登録）だけとし、アンインストールで消す。実機テストでは次の実物を同じ実行として対応付ける。

~~~text
実行ファイル:         C:\MyApps\DesktopCTL\DesktopCTL.exe
実行ログ:             C:\MyApps\DesktopCTL\data\logs\current.log（過去分は desktopctl_{日時}.log）
画面の記録:           C:\MyApps\DesktopCTL\data\snapshot.json
画面状況記録:         C:\MyApps\DesktopCTL\data\window_snapshot\window_snapshot_*.json
再現進行記録:         C:\MyApps\DesktopCTL\data\reproduction_progress\reproduction_progress_*.json
管理者の設定:         C:\MyApps\DesktopCTL\admin\policy.json（起動アカウント・許可範囲・起動の固定）
自動起動:             %ProgramData%\Microsoft\Windows\Start Menu\Programs\StartUp\DesktopCTL.lnk（--startup 付き。固定中だけ置く）
テスト用セットアップ: \\192.168.0.123\home\adminterml1\app\DesktopCTL_app\builds\DesktopCTL_v{version}_setup.exe
~~~

非標準位置では、推測した既定位置でなく、実行中のDesktopCTL.exeの絶対パスとその親のdataを使う。必要なら HKCU\Software\MediaHouse\DesktopCTL の既知インストール先を補助にする。

実機テストは、管理者のアカウントと利用者のアカウント（このPCでは「W11Pro」と「標準アカウント」）の両方で、どのアカウントで何をしたかを対応付けて読む。原因はログ以外から追えないため、推測で直す前にログで事実を確定させる。修正を依頼する際は、次のテストでログに何が出れば原因が確定するかを先に明確にする。StartFormと比べる場合は、同じ時間帯の `C:\MyApps\StartForm\data\logs\startform_*.log` と並べて読む。ユーザーの目視結果は重要な実機証拠として扱い、申告を疑う聞き返しより先にログの時系列と照合する。

## 8. 記録・再生の正本（StartForm）

記録（状況抽出）と再生（再現）の正本は、姉妹アプリStartForm（`\\192.168.0.123\home\adminterml1\app\StartForm_app`）の `main` ブランチである。一致条件、表示待ちと段階責任、利用者データの安全、ログと画面状況記録、共通実装とアプリ固有例外は、StartFormの `AGENTS.md` 第8〜12章をそのまま適用する。

記録・再生の部品は、StartForm `main` から名前空間だけ変えて移植している（2026-10-04 `3a69d2bb`、2026-10-05に `ProfileExecutor`・`WaitWeights` を `882d9e04` へ更新）。

- そのまま移植したもの: `AcrobatDocumentCapturer`、`AdobeDocumentCapturer`、`AdobeRecentDocumentCapturer`、`AppLaunchProfileStore`、`BrowserUrlCapturer`、`CaptureProgressInfo`、`CaptureTimeout`、`ChromeProfileDetector`、`ChromiumHistoryUrlCapturer`、`CloseWindowsProgress`、`CommandLineParser`、`DisplayEnvironment`、`ExecutionOverlayStatusForm`、`FileDialogHistoryCapturer`、`FileInUseChecker`、`FreeCadDocumentCapturer`、`LegacyBrowserUrlCapturer`、`LibreOfficeDocumentCapturer`、`MicrosoftOfficeDocumentCapturer`、`Models`、`NotepadOpenFileCapturer`、`NotepadSessionCapturer`、`OfficeDocumentWindow`、`OneNoteSectionCapturer`、`OptionSettings`、`PhotosFileInfoCapturer`、`ProfileExecutor`、`ProfileService`、`RecentAppListDocumentCapturer`、`RecentDocumentCapturer`、`ReproductionProgressService`、`StillnessProbe`、`TabConsolidator`、`TabProbeWorker`、`UserActionRequiredDialog`、`VisualStudioCodeActiveTabCapturer`、`VisualStudioCodeWorkspaceCapturer`、`WaitWeights`、`WindowClassifier`、`WindowHelper`、`WindowSnapshotRecorder`、`WindowsApplicationSupport`、`app_launch_library.json`
- DesktopCTL向けに変えたもの: `AppPaths`（DesktopCTLのdata）、`ExecutionLogger`（current.log方式、書式はStartFormと同じ）、`ScreenCapturer`（記録から除く自アプリ名を `DesktopCTL` にする）、`ChromiumHistoryUrlCapturer`・`WindowsApplicationSupport`・`ProfileExecutor`の名前文字列やコメント各1か所。移植元に由来するコメントは移植元と同じに保つ
- DesktopCTL固有のもの: `Program`、`MainForm`、`MainForm.Pages`、`AccountRole`、`AdminPolicy`、`AdminHelper`、`AppPermissionPanel`、`StartupRegistration`、`RestoreStateStore`

StartFormの修正を取り込むときは、そのまま移植したファイルを同じ手順（コピー→名前空間置換）で入れ直し、DesktopCTL向けに変えたものだけ差分を確認する。そのまま移植したファイルへDesktopCTL独自の修正を加えない（次の取り込みで消えるうえ、両アプリの比較検証が成り立たなくなる）。DesktopCTLで見つけた記録・再生の不具合は、StartForm側の課題として報告し、どちらから直すかをユーザーと確認する。

StartFormは公開済みで独自に更新が進むため、StartForm側の改善はDesktopCTLへ自動的には反映されない。Git履歴を把握しながら、取り込む修正を判断する。再現の中身はStartFormで検証し、DesktopCTLではPC起動時の再現に特有の次の点だけを実機で確認する。

1. 起動直後でも画面は空とは限らない。OSのスタートアップに登録されたアプリが再現と同時に開くため、二重に開かないこと（StartFormの再現Step1が記録と同じ内容の既存窓を使い回すことで防ぐ。件数による一律除外へ戻さない）
2. PC起動時は画面を出さずに再現するため、StartFormがメイン画面で行う最終の重なり順の確定と知らせの前面表示を、見えない窓で代わりに行っている。これが働くこと
3. 画面の記録 → 起動の固定 → 起動アカウントでのサインイン → 再現、の一連の流れ

**両アプリは別々の2本のアプリとしてリリースする。共有のコードファイル（共通プロジェクト、ファイルのリンク参照、サブモジュール、シンボリックリンク等）を使ってはならない。** ソースは各アプリが自分の複製として持ち、それぞれのソースを個別に編集・ビルド・保存する。「一括で直す」は、同じ修正をそれぞれの複製へ反映することであり、コードを共有することではない。

## 9. DesktopCTL固有の流れ

- 画面（`MainForm`）: 普通のアプリの画面として開く（トレイ常駐はしない）。管理者のアカウントでは「画面の記録」「許可範囲」「起動の固定」の3メニュー（2026-12-16、起動アカウントの選択を許可範囲の上部へ移した。対象のアカウントは1つだけ）。利用者のアカウントでは「記録の状況」だけで、上部の「管理者指定起動」で管理者のパスワードが通れば、同じ画面のまま管理者のメニューを使える。二重起動はせず、2つ目の起動は開いている画面を前に出す。
- 画面の記録: 今の画面を記録し、唯一の記録 `snapshot.json` として保存する（記録しなおすと置き換わる）。記録の開始時にログをアーカイブする。
- 許可範囲: 上部で起動アカウントを1つ選び、そのアカウントが使ってよいアプリを指定して、アカウントと一緒に保存する。起動アカウントの候補はサインイン画面に出るアカウント（無効でない・AdministratorsかUsersに属する・サインイン画面で隠されていない）。アプリの候補は、記録にあるアプリ、スタートメニューのアプリ、Windowsのシステム機能。カテゴリー別の表示と、列見出しでの並べ替えができる。許可範囲を保存したあとに画面を記録しなおすと、次に開いたとき一覧を標準の状態（今の記録にあるアプリだけ許可）で出し、保存で確定する（`appsSavedAt` と記録の日時で判定）。**保存だけで、許可しないアプリを実際に止める仕組みはまだない。**
- 設定の手順（鉄則。2026-12-16利用者決定、`ご利用にあたって.txt` に記載）: 1 ユーザーの切り替えで利用者のアカウントにサインインし画面を準備 → 2 その場で管理者指定起動して画面を記録 → 3 許可範囲で起動アカウントとアプリを保存 → 4 起動の固定。画面の準備と記録は必ず利用者のアカウントで行う（ブラウザーのプロフィール・サインイン状態・ファイルの場所はWindowsのアカウントごとに別で、管理者のアカウントで記録すると利用者のアカウントでは同じように開けない。プロフィールの移植はサインイン状態が移らないため採らない）。
- 起動の固定: `policy.json` の固定を立て、全アカウント共通のスタートアップに `--startup` 付きのショートカットを置く（解除で消す）。あわせて `BootSignInFixer` が、起動アカウントのパスワードを空に（画面で確認を取ったアカウントだけ）して自動サインインを設定し、起動するOSをこのWindows・選択画面の待ち時間0にする。固定する前の値は `policy.json` に残し、解除で戻す（パスワードは戻らない）。
- PC起動時（`--startup`）: 画面を出さず、固定中かつ起動アカウントのときだけ `snapshot.json` を確認なしで再現して閉じる。それ以外は何もせず閉じる。管理者として動いていたアプリの再現は、起動アカウントが管理者のときだけ、管理者の許可を1回だけ求めて行う。インストール直後の自動起動は `--installed` 付き。
- 管理者の設定（`policy.json`）は、管理者の画面が書き、利用者のアカウントは読むだけ。置き場所はアプリのフォルダー内の `admin` で、親の権限を引き継がず Administrators・SYSTEM だけが書き込める（Usersは読むだけ）。利用者も書き換えられる `data` の中には置かない（`data` ごと名前を変えられると設定がないことにされるため）。利用者のアカウントからの保存や管理者のアプリの起動は、管理者の許可を得た補助役（`AdminHelper`、自分自身を `--admin-helper` で昇格起動）が行う。

## 10. ログと記録

- ログは `{app}\data\logs\current.log` に常に追記する。書式はStartFormと同じ（`[区分][Step工程][対象アプリ]`）で、記録・再生の中身のログはStartFormと同一の文言で出る。
- アーカイブは「画面の記録」の開始時だけ行う。これにより、記録から次回のPC起動時の再現までが、プロセスをまたいでも1本の `current.log` に続けて残る。過去分は `desktopctl_{日時}.log`（20件・14日で整理）。
- ブラウザー等の読み取りは、StartFormと同じくDesktopCTL.exe自身を子プロセス（`--tab-probe`）として起動して行い、子プロセスも同じ `current.log` へ書く。この入口と `--admin-helper` は多重起動判定より前に置く。
- 画面状況記録と再現進行記録は、StartFormと同じく実行ごとに `data` へ残る。
- このログは利用者が読むものではなく、次の調査者（AI）が原因を追うためのもの。見落としが起きにくい形を優先する。
- 記録とログは `{app}\data` に置き、アプリホルダーを移動しても付いて行く。`data` は全アカウント共通で、利用者のアカウントも書き換えられる。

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
- 依頼された症状の解決が他の経路の動きを変える場合は、変えてよい範囲か確認し、絞れるなら絞る。及ぶ範囲は報告と記録へ残す
- 1つの環境で直ったことを、他のOS世代・他の環境・他のアカウントで壊れていない根拠にしない。確認していない環境は未確認として引き継ぐ
- 既存の値、分岐、戻り値で満たせる場合は、新しい型、走査、ログ、共通化を増やさない
- 状態の唯一の正を定め、同じ意味の管理集合や判定を並存させない
- 長く検証された箇所を、整理目的だけの大規模変更で崩さない
- 新事実が設計やメモと矛盾したら判断を見直し、矛盾した記録を残さない
- ビルド成功を、ロジック、利用者データの安全、実機挙動の正しさへ拡大解釈しない

ソース修正では、対象差分と関連箇所、git diff --check、修正箇所のロジックがなぜ正しいかの確認、dotnet build DesktopCTL/DesktopCTL.csproj -c Release、必要な実機確認を順に行う。実機でしか確認できない項目は未確認と明示する。bin/、obj/、publish/は一時生成物でGit保存しない。self-contained構成のbin/は数百MBになり得るため、確認が済んだら滞留させない。

## 12. インストーラーと成果物

テスト用生成は DesktopCTL/build-test-installer.ps1（StartFormと同じ方式）を標準入口とし、UNC上のスクリプトを最初から一度だけ実行する。publish、Inno Setup、zip、ハッシュ作成を手作業で重複させず、バージョンは指定がなければ、生成のたびに副番号を1つ上げる（この章の末尾）。生成物は、Linux へのSMB接続のエクスプローラーからダブルクリックでインストールできる状態を標準とし、スクリプトの最後で全員に読み取りと実行の許可を付ける（Linux 側で新しく作られたファイルには実行の許可が付かないため）。新しい版の生成と検証が済んだら、builds に残る旧バージョンの生成物をスクリプトが消す（2026-12-16利用者指示）。スクリプトはUTF-8 BOM付きで保存する（BOMなしだとWindows PowerShell 5.1が日本語を文字化けさせる）。スクリプトの子プロセスが残る場合があるため、再実行前に残存プロセスを確認し、同じ出力先で二重実行しない。

~~~text
publish:        DesktopCTL/publish/
Inno Setup:     DesktopCTL/setup.iss
セットアップ:   builds/DesktopCTL_v{version}_setup.exe
配布zip:        builds/DesktopCTL_v{version}_setup.zip（セットアップexe・ご利用にあたって.txt・SHA-256の3点。理由なく削らない）
SHA-256:        builds/DesktopCTL_v{version}_setup.SHA256.txt
~~~

テスト用は、ユーザーが「テスト用インストーラーを作成して」等と明示した場合に、署名なしpublish、Inno Setup、zip、SHA-256、成果物検証、必要な入力資材のGit保存までを含めて行う。テスト用と公開用を別名で併存させず、同名成果物を更新する。

公開用はユーザーが署名付き公開物を明示した場合だけ作る（2026-12-16時点、証明書関係はまだ実施しないとユーザーが判断）。手順はアプリ横断で共通のため `StartForm_app/_works/Azure Artifact Signingコード署名化にあたり.txt` を正とし、写しを `_works/` に置く。アプリ本体とインストーラー（単独アンインストーラーを作る場合はそれも）の署名者、タイムスタンプ、証明書チェーンを確認し、署名後にzipとSHA-256を作り直す。認証情報、トークン、秘密鍵を保存しない。確認できなければ公開可能と判断しない。生成後はデジタル署名の表示と、実機でのインストール、起動、更新、アンインストールを確認する。

公開に向けた共通原則（便利アプリシリーズ共通。背景は StartForm の公開構想、写し `_works/便利アプリ公開構想.md`）:

- **setup.iss の AppId は変更しない。** AppIdはアプリそのものを識別し、変えると更新が上書きにならず二重に入る。別アプリで同じAppIdを使うと、片方を入れるともう片方が消える。新しいアプリを作るときだけ新しいGUIDを作り、既存の .iss を流用するときも必ず置き換える。AppIdは証明書・署名・ハッシュとは無関係である。
- **バージョン番号は公開の単位である。** テスト用も含め、生成するたびに番号を1つ上げ、同じ番号で中身の違う生成物を作らない（2026-12-16利用者指示）。公開した番号の中身は以後変えず、同じURLで中身を差し替えない（掲載したSHA-256と食い違うため）。
- **テストは二層で行う。** 開発・機能テストは署名なしのテスト用を直接渡して反復する。配布・一般利用者体験のテストは、機能が固まった節目に署名済みの公開候補を公開URLから取得して行う。同じ人が両方を担う場合は時期で分け、配布体験の前に前の版をアンインストールしてもらう。
- **配布検証の記録を残す。** 配布体験のテストでは、ダウンロード時・セットアップ実行時・インストール中（発行元の表示）の画面を、何も出なかった場合も含めて記録し、`_works/配布検証/v{version}/` に日付とPC環境を添えて置く。
- **配布物と利用案内はStartFormの公開版に揃える。** StartForm v1.04 は、利用案内を `Readme.txt`（ソフト名・バージョン・更新日・種別・動作環境の見出し、機能、インストール・更新・アンインストール、保存データ、注意事項、困ったとき、連絡先、免責、著作権表示）とし、配布zipへ単独アンインストーラーを同梱している。DesktopCTLを公開へ進めるときは、この型に揃える。
- **利用者データの削除範囲を定める。** アプリ本体、ログ、記録、管理者の設定（`admin`）、自動起動のショートカットのそれぞれについて、アンインストールで消すか残すかを決め、利用案内に書く。現在は、更新で `data` と `admin` を残し、「初期状態に戻す」でログ類以外の `data` と `admin`・自動起動のショートカットを消し、新規インストール・アンインストールでアプリのフォルダーと自動起動のショートカットを消す。
- **プライバシー。** 記録やログにはファイル名、フォルダーのパス、URL、アカウント名が含まれうる。外部へ送信しない実装である事実を利用案内に明記し、問い合わせでログを求めるときは含まれる情報と伏せ方を先に案内する。
- **公開後の運用。** 更新履歴、最新版の確認方法、旧版の公開停止の基準、利用条件（無保証・責任範囲・対応OS）を、公開前に決める。

setup.iss の約束:

- ReDesktopとは別アプリ（AppId `1BAC53F3-E170-49BC-8CF4-70623372C746`）として入る。旧ReDesktopは先にアンインストールしてもらう前提で、ReDesktopのデータや設定を引き継がない。
- 本人確認（`IsSafeAppDirectory`）は、目印ファイル `.desktopctl-installation` のGUID、`DesktopCTL.exe` の存在、フォルダー名（中に `data` がある場合だけ。StartFormと同じ条件。名前だけで数えると実在しない既定の場所まで検出していた、2026-12-16）だけを根拠にする。Inno Setup共通の `unins000.exe` を条件に使わない（2026-08-17、同じ C:\MyApps 配下のStartFormを本人と誤認して削除した）。新規インストール前の整理、内蔵アンインストール、独立アンインストールの3経路は同じ検出と削除範囲を共有する。
- 更新インストールは本体だけを置き換え、`data` には触れない。「初期状態に戻す」を選んだ更新では `data` のうちログ類（logs・画面状況記録・再現進行記録）だけを残して消す。新規インストール・アンインストールではアプリホルダーを丸ごと消す。
- `[Code]` のコメントは波カッコで囲むため、コメント中に `{app}` 等の定数記法を書かない（「appフォルダ」と書く）。
- インストール・更新・アンインストールの前に `DesktopCTL.exe` を終了させる。

バージョンはDesktopCTLとしてv1.01から始めた（2026-12-16）。番号は、指定があればその番号に、指定がなければ生成のたびに副番号を1つ上げて（v1.01→v1.02→…）、`DesktopCTL/DesktopCTL.csproj` と `DesktopCTL/setup.iss` をそろえて更新する（build-test-installer.ps1が両者の一致を確認する）。表示は `v{主番号}.{副番号2桁}` なので、v1.01なら csproj の Version と setup.iss は `1.01`、AssemblyVersion・FileVersion は `1.1.0.0` と書く。`ご利用にあたって.txt` に番号を書く場合はそれもそろえる。

## 13. 対話、終了確認、規定改訂

- 対話を重視する。結論または確認できた要点から短く伝え、ユーザーの判断・操作・安全に影響する新事実を途中報告する
- **選択肢を並べて選ばせる回答方式（選択式の質問画面、番号や記号で選ばせる問いかけ）を使わない。** 判断が必要な点は、推奨とその理由を言葉で示し、ユーザーの言葉での返答を待つ
- 内部識別子は必要な場合だけ利用者に関係する意味へ翻訳する
- 認識のずれを指摘されたら、説明や修正案を増やす前に、誤認した前提と訂正内容を確定する
- 安全確認では、何をするか、読み取りか変更か、対象範囲、許可時の影響を平易に示す

変更後は、変更ファイルと意図しない差分、git diff --check、必要なビルドと成果物検証、Git対象外資料を誤追跡していないこと、ユーザーの既存変更を保持していること、未実施の実機確認を確認する。

AGENTS.mdは成り行きの追記帳にしない。改訂時は全文と参照関係を確認し、同じ意味の規則を重ねず、古い経路・暫定判断・反省記録を残さない。詳細な経緯は申し送りや資料へ分離する。改訂はGit差分で確認し、責任ある一つのコミットへ保存する。
