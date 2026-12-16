using System.Windows.Automation;

namespace DesktopCTL
{
    /// <summary>
    /// VS Code系（Code / VSCodium / Code - Insiders）で、今手前に出ているタブの
    /// 完全パスをUI Automationから直接読み取る。状態ファイル(storage.json)や
    /// 起動時コマンドラインは、既に開いているウインドウへ後から別ファイルを
    /// 開いた場合を反映しない・単体ファイル利用時は記録自体が作られないことが
    /// 実機で確認できたため、ウインドウの中身を直接のぞく方式で補う
    /// （2026-09-17実機確認：タブ要素の子にある値が完全パスをそのまま持つ）。
    /// </summary>
    internal static class VisualStudioCodeActiveTabCapturer
    {
        private static readonly HashSet<string> SupportedProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "VSCodium", "Code", "Code - Insiders"
        };

        public static bool IsSupportedProcess(string processName) => SupportedProcesses.Contains(processName);

        /// <summary>
        /// 親プロセス側から呼ぶ入口。相手の応答が悪い場合に備え、強制終了できる
        /// 子プロセス（TabProbeWorker）越しに読み取る（他の探索処理と同じ仕組み）。
        /// </summary>
        public static string? GetActiveFilePath(IntPtr hWnd, string processName)
        {
            return TabConsolidator.RunProbeProcess<string>(
                TabProbeWorker.ModeVsCodeActiveTabPath, hWnd, processName, null,
                "VisualStudioCodeActiveTabCapturer.GetActiveFilePath", "状況記録", "5");
        }

        // 子プロセス（TabProbeWorker）から呼ばれる、タイムアウト保護なしの生の読み取り処理。
        internal static string? ProbeActiveFilePath(IntPtr hwnd, string? targetApp) =>
            GetActiveFilePathCore(hwnd, targetApp);

        private static string? GetActiveFilePathCore(IntPtr hwnd, string? targetApp)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return null;

            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null)
                    return null;

                var tabCondition = new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.TabItem);
                var tabs = root.FindAll(TreeScope.Descendants, tabCondition);

                foreach (AutomationElement tab in tabs)
                {
                    if (!tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) ||
                        pattern is not SelectionItemPattern selectionItemPattern ||
                        !selectionItemPattern.Current.IsSelected)
                        continue;

                    string? activeTabName = tab.Current.Name;
                    if (string.IsNullOrWhiteSpace(activeTabName))
                        continue;

                    var pathCondition = new PropertyCondition(
                        AutomationElement.ControlTypeProperty, ControlType.Group);
                    var groups = tab.FindAll(TreeScope.Descendants, pathCondition);
                    foreach (AutomationElement group in groups)
                    {
                        string? candidate = group.Current.Name;
                        if (!string.IsNullOrWhiteSpace(candidate) &&
                            Path.IsPathRooted(candidate) &&
                            string.Equals(
                                Path.GetFileName(candidate), activeTabName,
                                StringComparison.OrdinalIgnoreCase))
                            return candidate;
                    }

                    // 手前のタブは特定できたが、完全パスを持つ子要素が見つからなかった。
                    // 他の取得手段へ任せる（推測で確定しない）。
                    return null;
                }

                return null;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"VisualStudioCodeActiveTabCapturer: 取得失敗 hwnd=0x{hwnd.ToInt64():X}: {ex.Message}",
                    "状況記録", "5", targetApp);
                return null;
            }
        }
    }
}
