using System.Text.Json;
using System.Windows.Automation;

namespace DesktopCTL
{
    public enum TabConsolidationState
    {
        NoTabStructure,
        AlreadySingle,
        Consolidated,
        SharedDisplayGroup,
        TargetSelectionNotUnique,
        CloseNotSafelyAvailable,
        InspectionFailed,
        CloseFailed,
        VerificationFailed
    }

    public sealed record TabConsolidationResult(
        TabConsolidationState State,
        int InitialTabCount,
        int ClosedTabCount,
        int FinalTabCount,
        string? Reason = null)
    {
        public bool IsSuccessful => State is
            TabConsolidationState.NoTabStructure or
            TabConsolidationState.AlreadySingle or
            TabConsolidationState.Consolidated or
            TabConsolidationState.SharedDisplayGroup;
    }

    public sealed record TabGroupInspectionResult(
        bool IsConfirmed,
        int TabCount,
        IReadOnlyDictionary<string, string> TargetTabNames,
        string? Reason = null);

    /// <summary>
    /// 確認済みの再現対象タブへの一本化。
    /// ブラウザーのタブ、文書アプリの複数文書など、名称や実装形態を問わず「タブ的概念」を
    /// 一律に扱う。タブ数や種別による条件分岐は持たない（例外対応を先に作らない）。
    ///
    /// 呼び出し元が、現在選択されている表示内容と記録対象との一致を確認した後にだけ呼ぶ。
    /// このクラスは一致判定を推測し直さず、確認済みの選択タブ以外を閉じる。操作後に一つだけ
    /// 残ったことまで確認し、結果を呼び出し元へ返す。
    /// 閉じる過程で出る確認アラートは解消して閉じ切る。
    /// 検出・判定・操作のすべての段階をログに残し、動いたか動いていないかを追跡できるようにする。
    /// </summary>
    public static class TabConsolidator
    {
        /// <summary>
        /// タブ探索の呼び出し前に、対象ウィンドウが所有する可視モーダル子（確認ダイアログ等）の
        /// 有無をログへ残す。UI Automationの呼び出しは相手アプリのメッセージポンプが応答しない
        /// と長時間戻らないことがあり（2026-09-15実機確認：Acrobat 10.0で数分以上）、見えない
        /// ダイアログが原因かどうかを推測でなくログで確認できるようにする。ここでは検出のみ行い、
        /// ダイアログの内容を確認せずに操作はしない。
        /// </summary>
        private static void LogOwnedAlertIfPresent(IntPtr hWnd, string processName, string context,
            string? category, string? step)
        {
            IntPtr dialog = FindOwnedDialog(hWnd);
            if (dialog == IntPtr.Zero)
                return;

            int titleLength = NativeMethods.GetWindowTextLength(dialog);
            var titleBuilder = new System.Text.StringBuilder(titleLength + 1);
            if (titleLength > 0)
                NativeMethods.GetWindowText(dialog, titleBuilder, titleBuilder.Capacity);

            ExecutionLogger.Warn(
                $"TabConsolidator: owned dialog present before {context} owner=0x{hWnd.ToInt64():X} " +
                $"dialog=0x{dialog.ToInt64():X} title=\"{titleBuilder}\"",
                category, step, processName);
        }

        // 状況記録・復元の双方から呼ばれる（一覧取得のみの軽量経路）ため、
        // 区分は呼び出し元から渡してもらう。
        /// <summary>
        /// タブの見出しを読み取る。読み取り自体ができなかった場合はnullを返し、
        /// 「タブが無い」ことと「確かめられなかった」ことを呼び出し側で区別できるようにする。
        /// </summary>
        /// <summary>タブを読む操作を最初から行わないアプリか（理由はGetTabNamesの各分岐を参照）。</summary>
        public static bool IsTabReadingSkipped(string processName) =>
            WindowClassifier.IsLibreOfficeProcess(processName) ||
            processName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("Acrobat", StringComparison.OrdinalIgnoreCase);

        public static List<string>? GetTabNames(
            IntPtr hWnd, string processName, string windowTitle, string? category = null, string? step = null)
        {
            LogOwnedAlertIfPresent(hWnd, processName, "GetTabNames", category, step);

            if (WindowClassifier.IsLibreOfficeProcess(processName))
            {
                ExecutionLogger.Info(
                    $"Tab inspection skipped for LibreOffice Draw hwnd=0x{hWnd.ToInt64():X} title=\"{windowTitle}\"",
                    category, step, processName);
                return new List<string>();
            }

            // 2026-09-17指摘：Vivaldiに対するこの検索(ウインドウ全体からタブらしき枠を
            // 広く探す最初の段階)は実機確認で毎回必ず時間切れになり、繰り返し打ち切ると
            // 対象のVivaldi画面自体が巻き込まれて消えることまで確認済み。件数表示用の
            // 付随情報にすぎないため、Vivaldiでは最初から行わない。
            if (processName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase))
            {
                ExecutionLogger.Info(
                    $"Tab inspection skipped for Vivaldi (probe reliably hangs) hwnd=0x{hWnd.ToInt64():X} title=\"{windowTitle}\"",
                    category, step, processName);
                return new List<string>();
            }

            // 2026-09-19 実機確認（Acrobat 10.0 / Windows 10）：Acrobatへのこの検索は毎回時間切れになり、
            // その後Acrobatに「タグ付けされていない文書の読み上げ」画面が出たまま残る。同じ文書は
            // 利用者が編集していないのに、閉じる命令で保存確認が出て閉じられなかった。Acrobatが
            // この検索を読み上げソフトの接続とみなし、文書へ読み上げ準備を加えたとみている
            // （因果は未実証）。件数表示用の付随情報にすぎないため、Acrobatでは最初から行わない。
            if (processName.Equals("Acrobat", StringComparison.OrdinalIgnoreCase))
            {
                ExecutionLogger.Info(
                    $"Tab inspection skipped for Acrobat (probe triggers read-aloud preparation) hwnd=0x{hWnd.ToInt64():X} title=\"{windowTitle}\"",
                    category, step, processName);
                return new List<string>();
            }

            // 2026-12-29 実機確認（FileMaker Pro 16）：起動センターの「ソリューション」「ホスト」という表示の切り替えを、
            // 文書のタブと取り違えて「複数のタブが開かれている」と知らせていた。文書のタブを持たないため、最初から行わない。
            if (WindowClassifier.IsFileMakerProcess(processName))
            {
                ExecutionLogger.Info(
                    $"Tab inspection skipped for FileMaker (no document tabs) hwnd=0x{hWnd.ToInt64():X} title=\"{windowTitle}\"",
                    category, step, processName);
                return new List<string>();
            }

            var result = RunProbeProcess<List<string>>(
                TabProbeWorker.ModeNames, hWnd, processName, null, "GetTabNames", category, step);

            if (result == null)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: GetTabNames timed out and probe process was terminated hwnd=0x{hWnd.ToInt64():X} process={processName}",
                    category, step, processName);
                return null;
            }
            return result;
        }

        /// <summary>
        /// タブを1つずつ選んで、そのときのウィンドウ見出しを順に読み取る。
        /// 見出しにしか開いている対象が出ないアプリで、手前のタブ以外も記録するために使う。
        /// 読み取り後は、元々選ばれていたタブへ戻す。
        /// タブの仕組みを持たないウィンドウでは何も返さないため、呼び出し側でアプリを問わない。
        /// </summary>
        public static List<string> GetTitlePerTab(
            IntPtr hWnd, string processName, string windowTitle, string? category = null, string? step = null)
        {
            var result = RunProbeProcess<List<string>>(
                TabProbeWorker.ModeTabTitles, hWnd, processName, null, "GetTitlePerTab", category, step);

            if (result == null)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: GetTitlePerTab timed out and probe process was terminated " +
                    $"hwnd=0x{hWnd.ToInt64():X} process={processName} title=\"{windowTitle}\"",
                    category, step, processName);
                return new List<string>();
            }

            ExecutionLogger.Info(
                $"TabConsolidator: title per tab collected hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                $"count={result.Count} titles=[{string.Join(" | ", result)}]",
                category, step, processName);
            return result;
        }

        // 子プロセス（TabProbeWorker）から直接呼ばれる、タイムアウト保護なしの生の探索処理。
        internal static List<string> ProbeTitlePerTab(IntPtr hWnd, string processName)
        {
            var titles = new List<string>();
            var window = AutomationElement.FromHandle(hWnd);
            if (window == null)
                return titles;

            var (_, tabs) = FindDocumentTabStructure(hWnd, window, processName);
            if (tabs.Count < 2)
                return titles;

            AutomationElement? originallySelected = tabs.FirstOrDefault(IsSelected);

            foreach (var tab in tabs)
            {
                if (!TrySelectTab(tab))
                    continue;
                string title = WaitForWindowTitle(hWnd);
                if (!string.IsNullOrWhiteSpace(title))
                    titles.Add(title);
            }

            if (originallySelected != null)
                TrySelectTab(originallySelected);

            return titles;
        }

        private static bool TrySelectTab(AutomationElement tab)
        {
            try
            {
                if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? patternObj) &&
                    patternObj is SelectionItemPattern selectionItem)
                {
                    selectionItem.Select();
                    return true;
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>タブを選んだ直後は見出しが切り替わる前のことがあるため、変わるまで短く待つ。</summary>
        private static string WaitForWindowTitle(IntPtr hWnd)
        {
            string previous = ReadWindowTitle(hWnd);
            for (int attempt = 0; attempt < 10; attempt++)
            {
                Thread.Sleep(50);
                string current = ReadWindowTitle(hWnd);
                if (!string.Equals(current, previous, StringComparison.Ordinal))
                    return current;
                previous = current;
            }
            return previous;
        }

        private static string ReadWindowTitle(IntPtr hWnd)
        {
            var builder = new System.Text.StringBuilder(512);
            NativeMethods.GetWindowText(hWnd, builder, builder.Capacity);
            return builder.ToString();
        }

        // 子プロセス（TabProbeWorker）から直接呼ばれる、タイムアウト保護なしの生の探索処理。
        internal static List<string> ProbeNames(IntPtr hWnd, string processName)
        {
            var window = AutomationElement.FromHandle(hWnd);
            if (window == null)
                return new List<string>();
            var (_, tabs) = FindDocumentTabStructure(hWnd, window, processName);
            return tabs.Select(SafeName).ToList();
        }

        public static TabGroupInspectionResult InspectTargetTabs(
            IntPtr hWnd, string processName, string windowTitle,
            IReadOnlyCollection<string> targets)
        {
            // 「選択を閉じる」等、復元処理の後片付けの一部としてのみ呼ばれる。
            LogOwnedAlertIfPresent(hWnd, processName, "InspectTargetTabs", "復元", null);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            ExecutionLogger.Info(
                $"TabConsolidator: InspectTargetTabs start hwnd=0x{hWnd.ToInt64():X} process={processName}",
                "復元", null, processName);
            var result = RunProbeProcess<TabGroupInspectionResult>(
                TabProbeWorker.ModeInspect, hWnd, processName, targets, "InspectTargetTabs", "復元", null);
            sw.Stop();
            if (result == null)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: InspectTargetTabs timed out hwnd=0x{hWnd.ToInt64():X} " +
                    $"process={processName} elapsedMs={sw.ElapsedMilliseconds}",
                    "復元", null, processName);
                return new(false, 0, new Dictionary<string, string>(), "UI Automation inspection timed out.");
            }
            ExecutionLogger.Info(
                $"TabConsolidator: InspectTargetTabs end hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                $"elapsedMs={sw.ElapsedMilliseconds} confirmed={result.IsConfirmed}",
                "復元", null, processName);
            return result;
        }

        // 子プロセス（TabProbeWorker）から直接呼ばれる、タイムアウト保護なしの生の探索処理。
        internal static TabGroupInspectionResult ProbeInspect(
            IntPtr hWnd, string processName, IReadOnlyCollection<string> targets)
            => InspectTargetTabsCore(hWnd, processName, string.Empty, targets);

        private static TabGroupInspectionResult InspectTargetTabsCore(
            IntPtr hWnd, string processName, string windowTitle,
            IReadOnlyCollection<string> targets)
        {
            try
            {
                var window = AutomationElement.FromHandle(hWnd);
                if (window == null) return new(false, 0, new Dictionary<string, string>());
                var condition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Tab);
                var matches = window.FindAll(TreeScope.Descendants, condition).Cast<AutomationElement>()
                    .Select(container => MatchTargets(FindTabs(container).Select(SafeName).ToList(), targets))
                    .Where(result => result.IsConfirmed).ToList();
                return matches.Count == 1 ? matches[0] :
                    new(false, 0, new Dictionary<string, string>(), "A unique document-tab container was not found.");
            }
            catch (Exception ex)
            {
                return new(false, 0, new Dictionary<string, string>(), ex.Message);
            }
        }

        /// <summary>
        /// 指定ウィンドウが持つタブ的表示単位のうち、現在選択されていないものをすべて閉じる。
        /// TabItemがいくつ見つかっても、見つからなくても、同じ手順で処理する
        /// （タブ数による条件分岐を持たない）。
        /// </summary>
        public static TabConsolidationResult ConsolidateVerifiedTarget(
            IntPtr hWnd,
            string processName,
            string windowTitle,
            string entryDescription)
        {
            // 「選択を閉じる」等、復元処理の後片付けの一部としてのみ呼ばれる。
            LogOwnedAlertIfPresent(hWnd, processName, "ConsolidateVerifiedTarget", "復元", null);

            if (WindowClassifier.IsLibreOfficeProcess(processName))
            {
                ExecutionLogger.Info(
                    $"TabConsolidator: LibreOffice controls are not document tabs " +
                    $"{entryDescription} hwnd=0x{hWnd.ToInt64():X}",
                    "復元", null, processName);
                return new(TabConsolidationState.NoTabStructure, 0, 0, 0);
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var probedTabs = RunProbeProcess<List<ProbeTabInfo>>(
                TabProbeWorker.ModeDiscover, hWnd, processName, null,
                $"ConsolidateVerifiedTarget discovery {entryDescription}", "復元", null);
            sw.Stop();

            if (probedTabs == null)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: tab discovery timed out and probe process was terminated {entryDescription} hwnd=0x{hWnd.ToInt64():X} " +
                    $"elapsedMs={sw.ElapsedMilliseconds}",
                    "復元", null, processName);
                return new(TabConsolidationState.InspectionFailed, 0, 0, 0, "UI Automation tab discovery timed out.");
            }

            ExecutionLogger.Info(
                $"TabConsolidator: found tabs={probedTabs.Count} {entryDescription} hwnd=0x{hWnd.ToInt64():X}" +
                (probedTabs.Count == 0
                    ? string.Empty
                    : " names=[" + string.Join(", ", probedTabs.Select(t => t.Name)) + "]"),
                "復元", null, processName);

            int initialCount = probedTabs.Count;
            if (initialCount == 0)
                return new(TabConsolidationState.NoTabStructure, 0, 0, 0);

            // The caller has already verified that this window displays the recorded target.
            // A sole tab therefore needs no SelectionItemPattern support to be accepted.
            if (initialCount == 1)
                return new(TabConsolidationState.AlreadySingle, 1, 0, 1);

            if (probedTabs.Count(t => t.IsSelected) != 1)
                return new(TabConsolidationState.TargetSelectionNotUnique, initialCount, 0, initialCount);

            if (probedTabs.Any(t => !t.IsSelected && !t.CanCloseSafely))
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: tab structure is not safely closeable; no tab was changed {entryDescription} hwnd=0x{hWnd.ToInt64():X}",
                    "復元", null, processName);
                return new(
                    TabConsolidationState.CloseNotSafelyAvailable,
                    initialCount, 0, initialCount,
                    "A non-target item has no directly invokable close button; it may be application navigation rather than a document tab.");
            }

            // ここまでで、タブが複数存在し閉じる必要があることをプロセス分離した探索で確認済み。
            // 実際に閉じるにはAutomationElementの参照が要るため、確認済みのタブ構造を対象に
            // メインプロセス内でもう一度だけ探索し直す（相手アプリが応答していることは
            // プローブで確認済みのため、ここが同様に長時間残るリスクは低い）。
            var discovery = CaptureTimeout.Run(
                $"TabConsolidator.ConsolidateVerifiedTarget close-discovery hwnd=0x{hWnd.ToInt64():X} process={processName}",
                () => DiscoverTabStructure(hWnd, processName, entryDescription),
                CaptureTimeout.Default,
                category: "復元",
                targetApp: processName);

            if (discovery == null || discovery.Failed || discovery.Tabs.Count == 0)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: close discovery failed after probe succeeded {entryDescription} hwnd=0x{hWnd.ToInt64():X}",
                    "復元", null, processName);
                return new(TabConsolidationState.InspectionFailed, initialCount, 0, initialCount,
                    "Tab structure changed or became unavailable before closing.");
            }

            var tabContainer = discovery.Container;
            var tabs = discovery.Tabs;

            if (tabs.Count(IsSelected) != 1)
                return new(TabConsolidationState.TargetSelectionNotUnique, initialCount, 0, tabs.Count);

            var verifiedTargetTab = tabs.Single(IsSelected);

            int closed = 0;
            foreach (var tab in tabs)
            {
                string name = SafeName(tab);
                bool isSelected = IsSelected(tab);
                ExecutionLogger.Info(
                    $"TabConsolidator: tab evaluated name=\"{name}\" isSelected={isSelected} {entryDescription} hwnd=0x{hWnd.ToInt64():X}",
                    "復元", null, processName);

                if (ReferenceEquals(tab, verifiedTargetTab))
                    continue;

                if (CloseTab(hWnd, tab, name, entryDescription, processName))
                    closed++;
            }

            ExecutionLogger.Info(
                $"TabConsolidator: completed closed={closed} of {tabs.Count} {entryDescription} hwnd=0x{hWnd.ToInt64():X}",
                "復元", null, processName);
            int finalCount = tabContainer == null ? 0 : FindTabs(tabContainer).Count;
            if (finalCount != 1)
                return new(TabConsolidationState.VerificationFailed, initialCount, closed, finalCount);

            return new(
                TabConsolidationState.Consolidated,
                initialCount,
                closed,
                finalCount);
        }

        /// <summary>
        /// 指定した名前のタブがちょうど1つだけあるときに、そのタブを選ぶ（ポインター操作は
        /// 使わない）。同じ名前のタブが複数ある、または選べない場合は何も変えずfalseを返す。
        /// 選んだタブを残して他を閉じる前に、選択中のタブを記録の対象へ合わせるために使う。
        /// </summary>
        public static bool SelectUniqueTabByName(
            IntPtr hWnd, string processName, string tabName, string entryDescription)
        {
            var discovery = CaptureTimeout.Run(
                $"TabConsolidator.SelectUniqueTabByName hwnd=0x{hWnd.ToInt64():X} process={processName}",
                () => DiscoverTabStructure(hWnd, processName, entryDescription),
                CaptureTimeout.Default,
                category: "復元",
                targetApp: processName);
            if (discovery == null || discovery.Failed)
                return false;

            var matches = discovery.Tabs
                .Where(tab => string.Equals(SafeName(tab), tabName, StringComparison.Ordinal))
                .ToList();
            bool selected = matches.Count == 1 && TrySelectTab(matches[0]);
            ExecutionLogger.Info(
                $"TabConsolidator: select tab by name=\"{tabName}\" matches={matches.Count} selected={selected} " +
                $"{entryDescription} hwnd=0x{hWnd.ToInt64():X}",
                "復元", null, processName);
            return selected;
        }

        internal sealed record ProbeTabInfo(string Name, bool IsSelected, bool CanCloseSafely);

        // 子プロセス（TabProbeWorker）から直接呼ばれる、タイムアウト保護なしの生の探索処理。
        // AutomationElementの参照はプロセスをまたいで渡せないため、名前・選択状態・
        // 閉じるボタンの有無だけを軽量な値として返す。
        internal static List<ProbeTabInfo> ProbeDiscover(IntPtr hWnd, string processName)
        {
            var discovery = DiscoverTabStructure(hWnd, processName, "probe");
            if (discovery.Failed || discovery.Tabs.Count == 0)
                return new List<ProbeTabInfo>();
            return discovery.Tabs
                .Select(t => new ProbeTabInfo(SafeName(t), IsSelected(t), CanCloseTabSafely(t)))
                .ToList();
        }

        private sealed record TabDiscoveryResult(
            bool Failed, string? Reason, AutomationElement? Container, List<AutomationElement> Tabs);

        /// <summary>
        /// ConsolidateVerifiedTargetの入口部分（初回のAutomationElement取得とタブ探索）だけを
        /// 切り出したもの。CaptureTimeout.Run越しに呼び、応答が悪いレガシーアプリで
        /// 無期限に止まらないようにする（実機確認：Office Picture Managerで発生）。
        /// </summary>
        private static TabDiscoveryResult DiscoverTabStructure(
            IntPtr hWnd, string processName, string entryDescription)
        {
            AutomationElement window;
            try
            {
                window = AutomationElement.FromHandle(hWnd);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: window element unavailable {entryDescription} hwnd=0x{hWnd.ToInt64():X}: {ex.Message}",
                    "復元", null, processName);
                return new(true, ex.Message, null, new List<AutomationElement>());
            }
            if (window == null)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: window element null {entryDescription} hwnd=0x{hWnd.ToInt64():X}",
                    "復元", null, processName);
                return new(true, null, null, new List<AutomationElement>());
            }

            // TabItem は、ウィンドウが本来持つタブバー（UI Automation上の Tab コンテナ）の
            // 中にあるものだけを対象とする。ページ・文書の内容そのものの中には、同じ
            // TabItem 型を使ったナビゲーションメニュー等が存在し得るため、ウィンドウ全体を
            // 無差別に検索すると、それらまで「タブ」として誤検出してしまう。
            // まず ControlType.Tab（タブコンテナ）を先に見つけ、その中だけを検索することで、
            // ウィンドウが実際に持つタブ的表示単位に限定する。アプリ種別を問わない共通の
            // 構造上の制約であり、アプリごとの専用対応ではない。
            try
            {
                var (tabContainer, tabs) = FindDocumentTabStructure(hWnd, window, processName);

                // Vivaldi/Chromiumは、配置直後の再描画中にタブバー自体が一時的にUI Automation
                // ツリーから読み取れないことがある（実機確認済み：同じ待機時間でも検出できたり
                // できなかったりする）。この2アプリだけ、0件だった場合に限り短時間再試行する。
                if (tabs.Count == 0 && WindowClassifier.IsHoverOnlyTabCloseButtonProcess(processName))
                {
                    for (int attempt = 0; attempt < 10 && tabs.Count == 0; attempt++)
                    {
                        Thread.Sleep(50);
                        (tabContainer, tabs) = FindDocumentTabStructure(hWnd, window, processName);
                    }
                }
                return new(false, null, tabContainer, tabs);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: TabItem search failed {entryDescription} hwnd=0x{hWnd.ToInt64():X}: {ex.Message}",
                    "復元", null, processName);
                return new(true, ex.Message, null, new List<AutomationElement>());
            }
        }

        private static List<AutomationElement> FindTabs(AutomationElement tabContainer)
        {
            var itemCondition = new PropertyCondition(
                AutomationElement.ControlTypeProperty, ControlType.TabItem);
            return tabContainer.FindAll(TreeScope.Descendants, itemCondition)
                .Cast<AutomationElement>()
                .ToList();
        }

        private static (AutomationElement? Container, List<AutomationElement> Tabs)
            FindDocumentTabStructure(IntPtr hWnd, AutomationElement window, string processName)
        {
            var tabContainerCondition = new PropertyCondition(
                AutomationElement.ControlTypeProperty, ControlType.Tab);

            // Vivaldi/Chromiumは、閉じるボタンがマウスホバー時のみ動的に現れ、選択中タブでも
            // 常時はツリーに存在しない（実機確認済み）。この2アプリだけは閉じるボタンの有無を
            // 文書タブの判別条件に使わず、選択中タブが一意であることだけで判別する。
            bool skipInvokableButtonCheck = WindowClassifier.IsTabCloseButtonUnavailableProcess(processName);

            // 2026-09-17診断強化：この先の2段階の検索のどちらで時間切れになっているかを
            // 特定するため、各段階の開始・終了と、対象ウインドウがまだ存在するかを記録する。
            ExecutionLogger.Info(
                $"TabConsolidator: probe step start=window-descendants-search hwnd=0x{hWnd.ToInt64():X} " +
                $"windowStillExists={NativeMethods.IsWindow(hWnd)}");
            var containers = window.FindAll(TreeScope.Descendants, tabContainerCondition)
                .Cast<AutomationElement>()
                .Where(candidate => !candidate.Current.BoundingRectangle.IsEmpty)
                .OrderBy(candidate => candidate.Current.BoundingRectangle.Top)
                .ThenBy(candidate => candidate.Current.BoundingRectangle.Left)
                .ToList();
            ExecutionLogger.Info(
                $"TabConsolidator: probe step done=window-descendants-search hwnd=0x{hWnd.ToInt64():X} " +
                $"containerCount={containers.Count} windowStillExists={NativeMethods.IsWindow(hWnd)}");

            foreach (var container in containers)
            {
                ExecutionLogger.Info(
                    $"TabConsolidator: probe step start=container-tabitem-search hwnd=0x{hWnd.ToInt64():X} " +
                    $"windowStillExists={NativeMethods.IsWindow(hWnd)}");
                var tabs = FindTabs(container);
                ExecutionLogger.Info(
                    $"TabConsolidator: probe step done=container-tabitem-search hwnd=0x{hWnd.ToInt64():X} " +
                    $"tabCount={tabs.Count} windowStillExists={NativeMethods.IsWindow(hWnd)}");
                if (tabs.Count == 0)
                    continue;

                // OfficeのリボンやVSCodiumの機能切替もUI Automation上はTab/TabItemになる。
                // 文書タブでは、選択中項目の配下に直接実行できる閉じるボタンが現れるため、
                // その構造を持つコンテナだけを記録・再現対象のタブバーとして扱う。
                var selectedTabs = tabs.Where(IsSelected).ToList();
                bool hasInvokableButton = selectedTabs.Count == 1 && HasInvokableButton(selectedTabs[0]);
                bool accepted = selectedTabs.Count == 1 && (skipInvokableButtonCheck || hasInvokableButton);
                // どちらの条件で文書タブ扱いから外れたのかを後から追えるようにする。
                ExecutionLogger.Info(
                    $"TabConsolidator: probe step done=container-judgement hwnd=0x{hWnd.ToInt64():X} " +
                    $"tabCount={tabs.Count} selectedCount={selectedTabs.Count} " +
                    $"closeButtonCheckSkipped={skipInvokableButtonCheck} " +
                    $"hasCloseButton={hasInvokableButton} accepted={accepted}");
                if (accepted)
                    return (container, tabs);
            }

            return (null, new List<AutomationElement>());
        }

        private static bool HasInvokableButton(AutomationElement element)
        {
            try
            {
                var buttonCondition = new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Button);
                return element.FindAll(TreeScope.Descendants, buttonCondition)
                    .Cast<AutomationElement>()
                    .Any(button => button.TryGetCurrentPattern(
                        InvokePattern.Pattern, out object? pattern) && pattern is InvokePattern);
            }
            catch
            {
                return false;
            }
        }

        private static string SafeName(AutomationElement element)
        {
            try
            {
                return element.Current.Name ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static bool IsSelected(AutomationElement tab)
        {
            try
            {
                if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? patternObj) &&
                    patternObj is SelectionItemPattern selectionItem)
                {
                    return selectionItem.Current.IsSelected;
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool CloseTabPreservingUnsaved(IntPtr ownerHWnd, AutomationElement tab,
            string name, string entryDescription, string processName)
        {
            if (!TryInvokeTabClose(tab, ownerHWnd, processName, out string reason)) return false;
            IntPtr dialog = IntPtr.Zero;
            for (int attempt = 0; attempt < 10 && dialog == IntPtr.Zero; attempt++)
            {
                Thread.Sleep(50);
                dialog = FindOwnedDialog(ownerHWnd);
            }
            if (dialog == IntPtr.Zero) return true;
            CancelCloseDialog(dialog, entryDescription);
            ExecutionLogger.Warn(
                $"Tab cleanup kept unsaved tab name={name} reason={reason}", "復元", null, processName);
            return false;
        }

        // タブを閉じるUI Automation操作（ボタン探索・Invoke・後続アラート解消）は、対象アプリの
        // 応答が悪いと無期限にブロックし得る（2026-09-12指摘、GetWindowRelaunchCommand等と同種の
        // 問題）。1件ごとに共通の時間打ち切り（CaptureTimeout）でくるみ、1件が固まっても
        // 他のタブ・他の対象の処理を道連れにしない。
        private static bool CloseTab(IntPtr ownerHWnd, AutomationElement tab, string name, string entryDescription,
            string processName)
        {
            bool? result = CaptureTimeout.Run<bool?>(
                $"TabConsolidator.CloseTab name=\"{name}\" hwnd=0x{ownerHWnd.ToInt64():X}",
                () => CloseTabCore(ownerHWnd, tab, name, entryDescription, processName),
                CaptureTimeout.Default,
                category: "復元",
                targetApp: processName);
            if (result == null)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: close timed out name=\"{name}\" {entryDescription} hwnd=0x{ownerHWnd.ToInt64():X}",
                    "復元", null, processName);
                return false;
            }
            return result.Value;
        }

        private static bool CloseTabCore(IntPtr ownerHWnd, AutomationElement tab, string name, string entryDescription,
            string processName)
        {
            if (!TryInvokeTabClose(tab, ownerHWnd, processName, out string reason))
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: close not invoked name=\"{name}\" reason={reason} " +
                    $"{entryDescription} hwnd=0x{ownerHWnd.ToInt64():X}",
                    "復元", null, processName);
                return false;
            }

            ExecutionLogger.Info(
                $"TabConsolidator: close invoked name=\"{name}\" {entryDescription} hwnd=0x{ownerHWnd.ToInt64():X}",
                "復元", null, processName);

            // 閉じる操作の直後に保存確認等のアラートが出ることがある。
            // このアラートは絞り込み操作自体が生んだものなので、解消してから閉じ切る
            // （絞り込み過程のアラートは解消する）。
            ResolvePendingCloseAlert(ownerHWnd, entryDescription, processName);
            return true;
        }

        private static bool CanCloseTabSafely(AutomationElement tab)
        {
            return CaptureTimeout.Run<bool?>(
                "TabConsolidator.CanCloseTabSafely",
                () => CanCloseTabSafelyCore(tab),
                CaptureTimeout.Default) ?? false;
        }

        private static bool CanCloseTabSafelyCore(AutomationElement tab)
        {
            try
            {
                var closeButtonCondition = new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Button);
                var closeButton = tab.FindFirst(TreeScope.Descendants, closeButtonCondition);
                if (closeButton != null &&
                    closeButton.TryGetCurrentPattern(InvokePattern.Pattern, out object? pattern) &&
                    pattern is InvokePattern)
                {
                    return true;
                }

                return tab.TryGetCurrentPattern(
                        SelectionItemPattern.Pattern, out object? selectionPattern) &&
                    selectionPattern is SelectionItemPattern;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryInvokeTabClose(AutomationElement tab, IntPtr ownerHWnd, string processName,
            out string reason)
        {
            try
            {
                var closeButtonCondition = new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Button);
                var closeButton = tab.FindFirst(TreeScope.Descendants, closeButtonCondition);

                // 非選択タブは、閉じるボタン要素自体がツリーに存在しないアプリがある
                // （Windows11メモ帳で実機確認済み：選択中タブにしかCloseButtonが現れない）。
                // 見つからない場合はまずタブを選択状態にしてから再検索する。
                if (closeButton == null &&
                    tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object? selectionObj) &&
                    selectionObj is SelectionItemPattern selectionItem)
                {
                    selectionItem.Select();
                    for (int attempt = 0; attempt < 10 && closeButton == null; attempt++)
                    {
                        Thread.Sleep(50);
                        closeButton = tab.FindFirst(TreeScope.Descendants, closeButtonCondition);
                    }
                }

                if (closeButton == null)
                {
                    reason = "no close button found";
                    return false;
                }
                if (!closeButton.TryGetCurrentPattern(InvokePattern.Pattern, out object? invokeObj) ||
                    invokeObj is not InvokePattern invoke)
                {
                    reason = "close button has no InvokePattern";
                    return false;
                }
                invoke.Invoke();
                reason = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                reason = ex.Message;
                return false;
            }
        }

        private static void CancelCloseDialog(IntPtr dialog, string entryDescription)
        {
            var element = AutomationElement.FromHandle(dialog);
            var condition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            var cancel = element.FindAll(TreeScope.Descendants, condition).Cast<AutomationElement>()
                .FirstOrDefault(button => ContainsAny(SafeName(button), "キャンセル", "Cancel"));
            if (cancel != null && cancel.TryGetCurrentPattern(InvokePattern.Pattern, out object? value) && value is InvokePattern invoke)
                invoke.Invoke();
        }

        private static IntPtr FindOwnedDialog(IntPtr ownerHWnd)
        {
            IntPtr dialog = IntPtr.Zero;
            NativeMethods.EnumWindows((candidate, _) =>
            {
                if (candidate != ownerHWnd &&
                    NativeMethods.IsWindowVisible(candidate) &&
                    NativeMethods.GetWindow(candidate, NativeMethods.GW_OWNER) == ownerHWnd)
                {
                    dialog = candidate;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return dialog;
        }

        /// <summary>
        /// タブを閉じた直後に、そのタブの所有ウィンドウを親とする確認ダイアログ
        /// （保存確認等）が現れていれば、既定の応答（多くの場合「保存しない」に
        /// 相当するボタン）を選んで閉じ切る。ダイアログが無ければ何もしない。
        /// </summary>
        private static void ResolvePendingCloseAlert(IntPtr ownerHWnd, string entryDescription, string processName)
        {
            IntPtr dialog = FindOwnedDialog(ownerHWnd);
            if (dialog == IntPtr.Zero)
                return;

            ExecutionLogger.Info(
                $"TabConsolidator: close alert detected {entryDescription} owner=0x{ownerHWnd.ToInt64():X} dialog=0x{dialog.ToInt64():X}",
                "復元", null, processName);

            try
            {
                var dialogElement = AutomationElement.FromHandle(dialog);
                var buttonCondition = new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Button);
                var buttons = dialogElement.FindAll(TreeScope.Descendants, buttonCondition)
                    .Cast<AutomationElement>()
                    .ToList();

                // 「保存しない」相当のボタンを優先する。破棄してでも絞り込みを完了させる
                // （記録時点の内容を優先して保持する判断はしない。閉じ切ることを優先する）。
                var discardButton = buttons.FirstOrDefault(b =>
                    ContainsAny(b.Current.Name, "保存しない", "Don't Save", "No"));
                var target = discardButton ?? buttons.FirstOrDefault();

                if (target != null &&
                    target.TryGetCurrentPattern(InvokePattern.Pattern, out object? invokeObj) &&
                    invokeObj is InvokePattern invoke)
                {
                    invoke.Invoke();
                    ExecutionLogger.Info(
                        $"TabConsolidator: close alert resolved button=\"{SafeName(target)}\" " +
                        $"{entryDescription} dialog=0x{dialog.ToInt64():X}",
                        "復元", null, processName);
                }
                else
                {
                    ExecutionLogger.Warn(
                        $"TabConsolidator: close alert has no invokable button " +
                        $"{entryDescription} dialog=0x{dialog.ToInt64():X}",
                        "復元", null, processName);
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: close alert resolution failed {entryDescription} " +
                    $"dialog=0x{dialog.ToInt64():X}: {ex.Message}",
                    "復元", null, processName);
            }
        }

        private static bool TryMatchTarget(List<string> names, string target,
            HashSet<string> used, out string tabName)
        {
            var found = names.Where(name => TabNameMatchesFileName(name, Path.GetFileName(target))).ToList();
            tabName = found.Count == 1 ? found[0] : string.Empty;
            return found.Count == 1 && used.Add(tabName);
        }

        private static bool TabNameMatchesFileName(string tabName, string fileName)
        {
            // 新メモ帳は選択状態等の説明文をタブ名末尾へ自動付与する
            // （実機確認：「hosts.txt. 未変更。」）。ファイル名からの前方一致で判定する。
            string value = tabName.Trim().TrimStart('*', '●').Trim();
            return value.StartsWith(fileName, StringComparison.OrdinalIgnoreCase);
        }

        private static TabGroupInspectionResult MatchTargets(List<string> names, IReadOnlyCollection<string> targets)
        {
            var matches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string target in targets)
            {
                if (!TryMatchTarget(names, target, used, out string tabName))
                    return new(false, names.Count, matches);
                matches[target] = tabName;
            }
            return new(matches.Count > 0, names.Count, matches);
        }

        private static bool ContainsAny(string? text, params string[] candidates)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;
            foreach (var candidate in candidates)
            {
                if (text.Contains(candidate, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// タブ探索をStartForm自身の子プロセス（TabProbeWorker）として実行する。
        /// UI Automationの呼び出しは相手アプリの応答が悪いと時間切れにしても呼び出し自体が
        /// 戻らず、同一プロセス内のスレッドでは安全に中断できない（2026-09-15実機確認：
        /// Acrobat 10.0で数分以上残留）。プロセスごと強制終了できる形にすることで、
        /// 時間切れ後も裏に残り続ける問題を解消する。個別アプリの回避ではなく、
        /// TabConsolidatorが行う探索全般に適用する共通の仕組み。
        /// </summary>
        // タブ探索以外の「外部アプリの応答待ちで固まり得る」確認からも共有する、
        // 確実に強制終了できる子プロセス起動の共通処理（2026-09-16指摘：時間切れ後も
        // 呼び出し先が止まらない作りを、あきらめて放置するのではなく本当に断ち切る形へ揃える）。
        internal static T? RunProbeProcess<T>(string mode, IntPtr hWnd, string processName,
            IEnumerable<string>? extraArgs, string context, string? category, string? step) where T : class =>
            RunProbeProcess<T>(mode, hWnd, processName, extraArgs, context, category, step,
                CaptureTimeout.Default, out _);

        // 待ち時間を呼び出し側で決め、打ち切ったかどうかを返す版。打ち切りで何も返らなかった
        // ことを「中身が無かった」と区別する必要がある呼び出し元（ブラウザーのアドレス
        // 読み取り）だけが使う（2026-09-27：打ち切りが空欄に紛れて素通りしていた）。
        internal static T? RunProbeProcess<T>(string mode, IntPtr hWnd, string processName,
            IEnumerable<string>? extraArgs, string context, string? category, string? step,
            TimeSpan timeout, out bool timedOut) where T : class
        {
            timedOut = false;
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: probe process not started, executable path unknown {context} hwnd=0x{hWnd.ToInt64():X}",
                    category, step, processName);
                return null;
            }

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                CreateNoWindow = true,
            };
            // 2026-09-17診断強化：調査プロセス側からも同じログファイルへ途中経過を
            // 書き込めるようにする（引数の並びには影響しない環境変数で渡す）。
            psi.EnvironmentVariables["STARTFORM_PROBE_LOG_PATH"] = ExecutionLogger.LogFilePath;
            psi.ArgumentList.Add(TabProbeWorker.Argument);
            psi.ArgumentList.Add(mode);
            psi.ArgumentList.Add(hWnd.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(processName);
            if (extraArgs != null)
            {
                foreach (var arg in extraArgs)
                    psi.ArgumentList.Add(arg);
            }

            System.Diagnostics.Process? process = null;
            try
            {
                process = System.Diagnostics.Process.Start(psi);
                if (process == null)
                {
                    ExecutionLogger.Warn(
                        $"TabConsolidator: probe process failed to start {context} hwnd=0x{hWnd.ToInt64():X}",
                        category, step, processName);
                    return null;
                }

                var outputTask = process.StandardOutput.ReadToEndAsync();
                bool exited = process.WaitForExit((int)timeout.TotalMilliseconds);
                if (!exited)
                {
                    timedOut = true;
                    // 2026-09-17診断強化：打ち切りを実行する前の時点で、対象ウインドウが
                    // まだ存在するかどうかを記録する。既にこの時点で消えている場合、
                    // この打ち切り操作自体は原因ではないと判断できる。
                    bool targetWindowStillExists = NativeMethods.IsWindow(hWnd);
                    ExecutionLogger.Warn(
                        $"TabConsolidator: probe process terminated after timeout {context} hwnd=0x{hWnd.ToInt64():X} " +
                        $"process={processName} probePid={process.Id} targetWindowStillExists={targetWindowStillExists}",
                        category, step, processName);
                    // 2026-09-17指摘：このプローブは他プロセスを起動しないため、配下を巻き込む
                    // 終了は元々不要。プロセスID使い回しのタイミング次第で無関係な既存プロセスを
                    // 巻き込んで終了させ得るため、対象をこのプロセス単体に限定する。
                    try { process.Kill(); } catch { }
                    return null;
                }

                string output = outputTask.GetAwaiter().GetResult();
                if (string.IsNullOrWhiteSpace(output))
                    return null;
                return JsonSerializer.Deserialize<T>(output);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"TabConsolidator: probe process failed {context} hwnd=0x{hWnd.ToInt64():X}: {ex.Message}",
                    category, step, processName);
                try { if (process != null && !process.HasExited) process.Kill(); } catch { }
                return null;
            }
            finally
            {
                process?.Dispose();
            }
        }
    }
}
