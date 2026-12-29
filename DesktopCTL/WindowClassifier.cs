using System.Diagnostics;
using System.Management;

namespace DesktopCTL
{
    /// <summary>
    /// プロセス名・ウィンドウ情報からアプリ固有の特殊挙動（Teams / LibreOffice）を判定する。
    /// ProfileExecutor（実行時のウィンドウ再配置）と ScreenCapturer（現在状態の抽出）の
    /// 両方から参照される、判定ロジックの単一の置き場所。
    /// </summary>
    internal static class WindowClassifier
    {
        public const string NotepadApplicationKind = "notepad";
        public const string NotepadApplicationName = "メモ帳";
        public const string ChromiumApplicationKind = "chromium";
        public const string ChromiumApplicationName = "Chromium";
        // 電卓・付箋・クロック・Microsoft Storeは画面をApplicationFrameHostが所有し、プロセス名では利用者に
        // 意味が伝わらないため、AppUserModelIDから種別を決めてウインドウ名で表示する
        // （2026-09-28利用者判断）。
        public const string CalculatorApplicationKind = "calculator";
        public const string CalculatorApplicationName = "電卓";
        public const string StickyNotesApplicationKind = "stickyNotes";
        public const string StickyNotesApplicationName = "付箋";
        public const string ClockApplicationKind = "clock";
        public const string ClockApplicationName = "クロック";
        public const string StoreApplicationKind = "microsoftStore";
        public const string StoreApplicationName = "Microsoft Store";

        // 起動待ち時間設定一覧はプロセス名（実行ファイル名）単位で集計するため、
        // 状況抽出時のApplicationName（実行パスのバージョン情報に基づく判別）を
        // 経由できない。実行ファイル名だけでは利用者に意味が伝わらないものだけ、
        // ここで個別に表示名を対応付ける（2026-09-14指摘：VS CodeがCodeと出て
        // わかりにくい。バージョン情報上の正式名称は"Visual Studio Code"だが、
        // 利用者の希望により短縮名を採用）。
        private static readonly Dictionary<string, string> KnownProcessDisplayNames =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["Code"] = "VS Code",
            };

        /// <summary>
        /// 起動待ち時間設定一覧など、プロセス名だけしか持たない画面向けの表示名。
        /// </summary>
        public static string GetDisplayNameForProcess(string processName)
        {
            return KnownProcessDisplayNames.TryGetValue(processName, out var displayName)
                ? displayName
                : processName;
        }

        public static bool IsNotepadProcess(string processName)
        {
            return processName.Equals("notepad", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// タブを順に選び直して、それぞれのタブで開いている対象まで読み取ってよいアプリ。
        /// タブを次々選び直す動きは相手のアプリしだいで負担と副作用が大きいため、
        /// 実機で確かめたアプリだけをここへ集める（AGENTS.md 第12章）。
        /// 理由と経緯はアプリごとの覚書に残し、判定はこの1か所だけで行う。
        /// </summary>
        private static readonly string[] TabDetailReadableProcessNames =
        {
            "notepad",    // 別ウィンドウで開く手段が無く、タブごとに別項目として記録する
            "EmEditor"    // 別ウィンドウ・タブのどちらでも開けるため、記録時の形を残す
        };

        public static bool CanReadTabDetails(string processName)
        {
            return TabDetailReadableProcessNames.Contains(processName, StringComparer.OrdinalIgnoreCase);
        }
        /// <summary>
        /// 実行ファイル名がchrome.exeでも、配布元がGoogle製Chromeでなく
        /// Chromiumオープンソースビルドである場合を、内部のバージョン情報
        /// （製品名／ファイルの説明）から判定する。実行ファイル名だけでは
        /// 区別できないため（2026-09-13実機確認：chrome-win配下のchrome.exeで
        /// ProductName/FileDescriptionが"Chromium"）。
        /// </summary>
        private static bool IsChromiumBuild(string processName, string processPath)
        {
            if (processName.Equals("chromium", StringComparison.OrdinalIgnoreCase))
                return true;

            if (!processName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(processPath))
                return false;

            try
            {
                string resolvedPath = AppPaths.ExpandUserPath(processPath);
                if (!File.Exists(resolvedPath))
                    return false;

                var info = FileVersionInfo.GetVersionInfo(resolvedPath);
                return string.Equals(info.ProductName?.Trim(), "Chromium", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(info.FileDescription?.Trim(), "Chromium", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                // バージョン情報が読めない場合は区別できないだけとし、
                // 通常のchrome扱いへ安全側で落とす。
                return false;
            }
        }

        public static string GetApplicationKind(string processName, string processPath)
        {
            if (IsNotepadProcess(processName) ||
                Path.GetFileName(processPath).Equals("notepad.exe", StringComparison.OrdinalIgnoreCase))
                return NotepadApplicationKind;

            if (IsChromiumBuild(processName, processPath))
                return ChromiumApplicationKind;

            return string.Empty;
        }

        public static string GetApplicationName(string applicationKind, string processName)
        {
            if (applicationKind.Equals(NotepadApplicationKind, StringComparison.OrdinalIgnoreCase))
                return NotepadApplicationName;

            if (applicationKind.Equals(ChromiumApplicationKind, StringComparison.OrdinalIgnoreCase))
                return ChromiumApplicationName;

            if (applicationKind.Equals(CalculatorApplicationKind, StringComparison.OrdinalIgnoreCase))
                return CalculatorApplicationName;

            if (applicationKind.Equals(StickyNotesApplicationKind, StringComparison.OrdinalIgnoreCase))
                return StickyNotesApplicationName;

            if (applicationKind.Equals(ClockApplicationKind, StringComparison.OrdinalIgnoreCase))
                return ClockApplicationName;

            if (applicationKind.Equals(StoreApplicationKind, StringComparison.OrdinalIgnoreCase))
                return StoreApplicationName;

            return processName;
        }

        /// <summary>
        /// WindowsアプリのAppUserModelIDから決まる種別。該当しなければnull。
        /// </summary>
        public static string? GetWindowsAppApplicationKind(string? appUserModelId)
        {
            if (string.Equals(appUserModelId, "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase))
                return CalculatorApplicationKind;

            if (string.Equals(appUserModelId, "Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase))
                return StickyNotesApplicationKind;

            if (string.Equals(appUserModelId, "Microsoft.WindowsAlarms_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase))
                return ClockApplicationKind;

            if (string.Equals(appUserModelId, "Microsoft.WindowsStore_8wekyb3d8bbwe!App", StringComparison.OrdinalIgnoreCase))
                return StoreApplicationKind;

            return null;
        }

        /// <summary>
        /// 利用者向けメッセージでの表示名。状況抽出時に確定したApplicationName
        /// （Chromiumビルドの判別結果等を含む）を優先し、無ければプロセス名へ
        /// フォールバックする（2026-09-14指摘：Step5最終確認の通知でChromiumが
        /// chromeと表示されていた。ApplicationNameを使わず生のプロセス名を
        /// 直接使っていたのが原因）。
        /// </summary>
        public static string GetDisplayApplicationName(ProfileEntry entry)
        {
            string name;
            if (!string.IsNullOrWhiteSpace(entry.ApplicationName))
                name = entry.ApplicationName;
            else if (!string.IsNullOrWhiteSpace(entry.ProcessName))
                name = entry.ProcessName;
            else
                name = Path.GetFileNameWithoutExtension(entry.ProcessPath);

            return GetDisplayNameForProcess(name);
        }

        public static bool IsNotepad(ProfileEntry entry)
        {
            return entry.ApplicationKind.Equals(NotepadApplicationKind, StringComparison.OrdinalIgnoreCase) ||
                   IsNotepadProcess(entry.ProcessName) ||
                   Path.GetFileName(entry.ProcessPath).Equals("notepad.exe", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 実行ファイル名がchrome.exeのChromiumビルドも含めて判定する
        /// （実行ファイル名が literally chromium.exe の場合も含む）。
        /// </summary>
        public static bool IsChromium(ProfileEntry entry)
        {
            return entry.ApplicationKind.Equals(ChromiumApplicationKind, StringComparison.OrdinalIgnoreCase) ||
                   IsChromiumBuild(entry.ProcessName, entry.ProcessPath);
        }

        /// <summary>
        /// 起動待ち時間学習（AppLaunchProfileStore）で使う区別キー。実行ファイル名が
        /// 同じchrome.exeでも、Chromiumビルドは本物のGoogle Chromeと別枠で学習する
        /// （実測傾向が異なる別ソフトのため。2026-09-13指摘）。
        /// </summary>
        public static string GetAppLaunchProfileKey(ProfileEntry entry)
        {
            return IsChromium(entry) ? ChromiumApplicationKind : entry.ProcessName;
        }

        public static bool IsTeamsProcess(string processName)
        {
            return processName.Equals("ms-teams", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("Teams", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>FileMaker（「FileMaker Pro Advanced」など、版で名前が変わる）。</summary>
        public static bool IsFileMakerProcess(string processName) =>
            processName.StartsWith("FileMaker", StringComparison.OrdinalIgnoreCase);

        public static bool IsLibreOfficeProcess(string processName)
        {
            return processName.Equals("soffice", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("soffice.bin", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// プロファイル保存値と状況抽出の実プロセス名が別表記でも同一アプリを指す場合に
        /// trueを返す（例: soffice / soffice.bin）。本人確認に関わる全経路で、この判定を
        /// 単純な文字列完全一致の代わりに使う（07AP9再現にあたっての改修・評価 10.2節）。
        /// </summary>
        // MS OfficeとLibreOfficeの同時利用の警告で、MS Office側として数えるアプリ。
        // Publisherを閉じた約5秒後からLibreOfficeが数分間、応答なしを周期的に繰り返す
        // ことを実機で確認した（2026-09-26 Windows 11 / LibreOffice 26.8.0.3）。再現の
        // きっかけはPublisherだけだったが、LibreOfficeの更新次第で他にも及び得るため、
        // 利用者判断でMS Office全体を対象にする。
        private static readonly HashSet<string> MicrosoftOfficeProcessNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "WINWORD", "EXCEL", "POWERPNT", "OUTLOOK", "ONENOTE", "MSACCESS", "MSPUB", "VISIO", "WINPROJ"
        };

        public static bool IsMicrosoftOfficeProcess(string processName)
        {
            return MicrosoftOfficeProcessNames.Contains(processName);
        }

        /// <summary>
        /// 処理する対象（復元なら記録、閉じるなら閉じる対象）と今の画面の窓を合わせて
        /// MS OfficeとLibreOfficeの両方がそろい、少なくとも一方が対象に含まれるかを判定する。
        /// 復元と閉じるで同じ判定を使う。
        /// </summary>
        public static (bool Coexists, bool TargetHasOffice, bool TargetHasLibreOffice) DetectOfficeSuiteCoexistence(
            IEnumerable<string> targetProcessNames, IEnumerable<string> screenProcessNames)
        {
            var targets = targetProcessNames.ToList();
            var screen = screenProcessNames.ToList();
            bool targetHasOffice = targets.Any(IsMicrosoftOfficeProcess);
            bool targetHasLibreOffice = targets.Any(IsLibreOfficeProcess);
            bool anyOffice = targetHasOffice || screen.Any(IsMicrosoftOfficeProcess);
            bool anyLibreOffice = targetHasLibreOffice || screen.Any(IsLibreOfficeProcess);
            bool coexists = (targetHasOffice || targetHasLibreOffice) && anyOffice && anyLibreOffice;
            return (coexists, targetHasOffice, targetHasLibreOffice);
        }

        public static bool AreEquivalentProcessNames(string a, string b)
        {
            if (a.Equals(b, StringComparison.OrdinalIgnoreCase))
                return true;

            return IsLibreOfficeProcess(a) && IsLibreOfficeProcess(b);
        }

        public static bool IsLibreOfficeDrawWindow(string processName, string windowTitle)
        {
            return IsLibreOfficeProcess(processName) &&
                   windowTitle.Contains("LibreOffice Draw", StringComparison.OrdinalIgnoreCase);
        }

        // LibreOfficeは種類ごとの画面を1本のプログラムが出すため、種類は見出しの末尾
        // （「— LibreOffice Calc」等）でしか分からない。
        public static readonly string[] LibreOfficeModuleNames =
        [
            "LibreOffice Draw",
            "LibreOffice Calc",
            "LibreOffice Writer",
            "LibreOffice Impress",
            "LibreOffice Base",
            "LibreOffice Math"
        ];

        public static string? GetLibreOfficeModuleName(string? windowTitle)
        {
            if (string.IsNullOrWhiteSpace(windowTitle))
                return null;

            return LibreOfficeModuleNames.FirstOrDefault(module =>
                windowTitle.Contains(module, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// ファイルなしのLibreOfficeを記録と同じ種類の空の文書で開くための起動指定を返す。
        /// 指定なしで起動するとスタート画面が1つ出るだけで、何回起動しても種類ごとの画面は
        /// 増えない（2026-09-24実機確認）。種類を指定すると、動作中でも新しい画面が
        /// 1つずつ開く。ただしスタート画面が出ていると、最初の1件はその画面が切り替わる。
        /// 実機で確かめたCalc・Draw・Impressだけを対象にする。
        /// </summary>
        public static string? GetLibreOfficeBlankDocumentSwitch(string? windowTitle)
        {
            return GetLibreOfficeModuleName(windowTitle) switch
            {
                "LibreOffice Calc" => "--calc",
                "LibreOffice Draw" => "--draw",
                "LibreOffice Impress" => "--impress",
                _ => null
            };
        }

        public static bool IsBrowserProcess(string processName)
        {
            return processName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("waterfox", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("floorp", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("firefox", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("opera", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("brave", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Geckoエンジン系ブラウザー（MozillaWindowClass）。実機ログで、他ウインドウに
        /// 完全に隠れて非アクティブな状態のウインドウからアドレス欄の値が空で読めた事例を
        /// 確認済み（2026-09-16）。この系統をまとめて判定し、対策箇所を1つに集約する。
        /// </summary>
        public static bool IsGeckoBrowserProcess(string processName)
        {
            return processName.Equals("firefox", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("waterfox", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("floorp", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 実行ファイルのインストール場所にAdobe製品共通の"Adobe"フォルダーが含まれるか。
        /// Photoshop・Illustrator・Acrobat Reader等を個別の実行ファイル名で列挙する代わりに、
        /// インストール先パスの文字列検索で一括判定する（2026-09-18指摘）。
        /// </summary>
        public static bool IsAdobeProcessPath(string? processPath)
        {
            return !string.IsNullOrEmpty(processPath) &&
                   processPath.Contains("Adobe", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// タブの閉じるボタンがUI Automationツリーへ常時公開されず、マウスホバー時のみ
        /// 動的に現れるため、通常の閉じるボタン検出でタブを閉じられないブラウザーを判定する。
        /// 実機確認済み: Vivaldi、Chromium、Opera（2026-09-19、Opera 136：選択中タブでも
        /// ホバーしない限り閉じるボタンがツリーに現れない）。Chrome/Edge等の他Chromium系では
        /// 未確認のため対象外。
        /// </summary>
        public static bool IsHoverOnlyTabCloseButtonProcess(string processName)
        {
            return processName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("chromium", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("opera", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 選択中タブの閉じるボタンがUI Automationツリーから取れないため、
        /// 文書タブかどうかの判別に閉じるボタンの有無を使えないアプリ。
        /// ホバー時だけ現れるブラウザーに加え、画面には見えていてもツリーへ現れない
        /// EmEditorを含む（2026-09-21実機確認：6タブの窓でタブ自体は見えるが、
        /// 閉じるボタンが無いものとして文書タブ扱いから外れていた）。
        /// </summary>
        public static bool IsTabCloseButtonUnavailableProcess(string processName)
        {
            return IsHoverOnlyTabCloseButtonProcess(processName) ||
                   processName.Equals("EmEditor", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsMeaningfulBrowserWindow(IntPtr hWnd, string title)
        {
            var bounds = WindowHelper.GetStableWindowBounds(hWnd);
            bool isSmallAuxiliaryWindow =
                Math.Abs(bounds.Width) < 500 || Math.Abs(bounds.Height) < 300;
            bool isSessionRestorePrompt =
                title.Equals("ページの復元", StringComparison.OrdinalIgnoreCase) ||
                title.Equals("Restore pages", StringComparison.OrdinalIgnoreCase);

            // Edgeのセッション復元確認は、通常画面とは別の可視トップレベル窓になる。
            // 同名のWebページを誤除外しないよう、実機で確認した小型画面だけを除外する。
            return !(isSmallAuxiliaryWindow && isSessionRestorePrompt);
        }

        /// <summary>
        /// WindowsApps 配下でも、実行ファイルを直接起動して復元できるアプリを判定する。
        /// </summary>
        public static bool IsDirectlyRestorablePackagedProcess(string processName)
        {
            return IsPaintProcess(processName) ||
                   IsPhotosProcess(processName) ||
                   processName.Equals("notepad", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Paintの世代別の実プロセス名を判定する。
        /// </summary>
        public static bool IsPaintProcess(string processName)
        {
            return processName.Equals("mspaint", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("PaintStudio.View", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// [Photos強化] Microsoftフォトの世代別の実プロセス名を判定する。
        /// 状況抽出・再現の両方で個別対応が必要な不安定箇所が多いアプリ。関連箇所は本タグで検索できる。
        /// </summary>
        public static bool IsPhotosProcess(string processName)
        {
            return processName.Equals("Microsoft.Photos", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("Photos", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// ファイルやURLを渡さない単体起動が通常利用として成立するアプリを判定する。
        /// </summary>
        public static bool IsFileOrUrlOptionalProcess(string processName)
        {
            return IsBrowserProcess(processName) ||
                   IsTeamsProcess(processName) ||
                   processName.Equals("thunderbird", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("WindowsTerminal", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("powershell", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("pwsh", StringComparison.OrdinalIgnoreCase) ||
                   processName.Equals("notepad", StringComparison.OrdinalIgnoreCase) ||
                   IsPaintProcess(processName) ||
                   IsPhotosProcess(processName);
        }

        /// <summary>
        /// ファイル／URLを渡さない単体起動後に、前回対象の復元確認を行うアプリ。
        /// [Photos強化] PaintとPhotosは実機上、単体起動で空白画面／ホーム画面を作り、
        /// ファイル指定起動で別画面を作るため、余分な画面を残さないよう対象外とする。
        /// </summary>
        public static bool ShouldProbeSessionRestore(string processName)
        {
            return IsFileOrUrlOptionalProcess(processName) &&
                   !IsPaintProcess(processName) &&
                   !IsPhotosProcess(processName);
        }

        /// <summary>
        /// ウインドウのタイトルに、記録したファイル名が語として含まれるか。
        /// 「data.txt」が「mydata.txt」に含まれるような部分一致は一致としない
        /// （2026-09-29実機：フォトの「banner0621.png」に別ファイル「1.png」の場所を記録していた）。
        /// </summary>
        public static bool TitleContainsFileName(string title, string? fileName)
        {
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(fileName))
                return false;

            static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c is '.' or '_' or '-';

            int index = 0;
            while ((index = title.IndexOf(fileName, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int after = index + fileName.Length;
                bool startBoundary = index == 0 || !IsNameChar(title[index - 1]);
                bool endBoundary = after >= title.Length || !char.IsLetterOrDigit(title[after]);
                if (startBoundary && endBoundary)
                    return true;
                index++;
            }

            return false;
        }

        /// <summary>
        /// ウインドウのタイトルが「拡張子を除いたファイル名 - アプリ名」か。
        /// Windows の「登録されている拡張子は表示しない」（初めの状態）では、ペイントのタイトルに
        /// 拡張子が出ない（2026-12-23 標準_A 実機、v1.24.07。pic.png が「pic - Paint」）。
        /// 拡張子の違う同名のファイルとは見分けられないため、起動時の指定など別の根拠と合わせて使う。
        /// </summary>
        public static bool TitleIsFileNameWithoutExtension(string title, string? fileName)
        {
            string name = Path.GetFileNameWithoutExtension(fileName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(name))
                return false;

            const string separator = " - ";
            string shown = title.TrimStart('*', ' ');
            return shown.StartsWith(name + separator, StringComparison.OrdinalIgnoreCase) &&
                   !shown[(name.Length + separator.Length)..].Contains(separator, StringComparison.Ordinal);
        }

        public static bool IsTeamsAuxiliaryWindowTitle(string title)
        {
            return title.Equals("Default IME", StringComparison.OrdinalIgnoreCase) ||
                   title.Equals("DDE Server Window", StringComparison.OrdinalIgnoreCase) ||
                   title.Equals("MSCTFIME UI", StringComparison.OrdinalIgnoreCase) ||
                   title.Equals("Rtc Video PnP Listener", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsMeaningfulTeamsWindow(IntPtr hWnd, string title, string className)
        {
            if (WindowHelper.IsCloaked(hWnd))
                return false;

            var stableBounds = WindowHelper.GetStableWindowBounds(hWnd);
            int width = Math.Abs(stableBounds.Width);
            int height = Math.Abs(stableBounds.Height);

            if (width < 300 || height < 200)
                return false;

            if (IsTeamsAuxiliaryWindowTitle(title))
                return false;

            if (className.Equals("TeamsMessageWindow", StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.IsNullOrWhiteSpace(title))
            {
                return className.Equals("TeamsWebView", StringComparison.OrdinalIgnoreCase) ||
                       className.Contains("Chrome_WidgetWin", StringComparison.OrdinalIgnoreCase);
            }

            return className.Equals("TeamsWebView", StringComparison.OrdinalIgnoreCase) &&
                   (title.Contains("Teams", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("チャット", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("会議", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("通話", StringComparison.OrdinalIgnoreCase) ||
                    title.Contains("Microsoft", StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsMeaningfulLibreOfficeWindow(string title, string className)
        {
            if (!className.Equals("SALFRAME", StringComparison.OrdinalIgnoreCase))
                return false;

            if (title.Equals("DDE Server Window", StringComparison.OrdinalIgnoreCase))
                return false;

            return true;
        }

        /// <summary>
        /// WMI（Win32_Process）経由で指定プロセスのコマンドラインを取得する。
        /// 複数プロセスを一括で扱う場合は CommandLineParser.GetAllCommandLines() を使う。
        /// </summary>
        public static string? GetProcessCommandLine(Process process)
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(
                    $"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {process.Id}");

                foreach (ManagementObject obj in searcher.Get())
                {
                    return obj["CommandLine"]?.ToString();
                }
            }
            catch
            {
            }

            return null;
        }
    }
}
