using System.Text.RegularExpressions;
using System.Windows.Automation;

namespace DesktopCTL
{
    /// <summary>
    /// Windowsフォトの「ファイル情報」パネルをUI Automationで開き、
    /// そこに表示される実パスを画面情報だけから読み取る。
    /// フォトは実プロセスへファイルパスを一切渡さないため、コマンドライン・
    /// 最近使った項目・LocalStateのいずれからも取得できないが、UI上に
    /// 開いた「ファイル情報」パネルには実パスがそのまま表示される
    /// (実機のUI Automationツリーで確認、AutomationId="InfoPane_FileLocationButton")。
    /// パネルを自分で開いた場合は読み取り後に閉じ、画面状態を元に戻す。
    ///
    /// ただし編集画面のウィンドウだけはこの方法でも読み取れないため、
    /// 読み取れた場合と読み取れなかった場合を理由付きで区別して返す。
    /// </summary>
    internal static class PhotosFileInfoCapturer
    {
        private const string InfoPaneButtonId = "InfoPaneButton";
        private const string FileLocationLinkId = "InfoPane_FileLocationButton";
        private const string CloseButtonId = "CloseButton";

        // 2026-09-22実機確認(フォト 2026.11080.24002.0 / Windows 10)：
        // 編集画面のウィンドウは中身がまるごとWebView(AutomationId="EditHvcWebView")へ
        // 置き換わり、UI Automationからも支援技術向けの経路からも部品が一つも見えない。
        // 表示中の画像の場所は、コマンドライン・開いているファイルのハンドル・
        // メモリ上のファイル対応付け・フォト自身の保存データ(ファイル／レジストリ)・
        // Windowsの最近使った一覧のいずれにも残らないことを実機で確認済み。
        // 通常の表示ウィンドウでは従来どおり「ファイル情報」から読み取れるため、
        // ここでは編集画面であることを区別して返し、呼び出し側から利用者へ知らせる。
        private const string EditScreenWebViewId = "EditHvcWebView";

        internal const string StateCaptured = "captured";
        internal const string StateEditScreen = "edit-screen";
        internal const string StateNoInfoPane = "no-info-pane";
        internal const string StateInfoPaneUnreadable = "info-pane-unreadable";
        internal const string StateWindowUnavailable = "window-unavailable";
        internal const string StateFailed = "failed";

        /// <summary>読み取り結果と、その理由。子プロセスからJSONで受け渡す。</summary>
        internal sealed record ProbeResult(string? Path, string State)
        {
            internal bool IsEditScreen => string.Equals(State, StateEditScreen, StringComparison.Ordinal);
        }

        /// <summary>
        /// フォトのファイルパスを取得する。<paramref name="zOrderInsertAfter"/>には、
        /// 状況抽出の最初に確定した候補ウィンドウ一覧でこのウィンドウの直前
        /// (＝本来このウィンドウのすぐ前面にあるべきウィンドウ)のハンドルを渡す。
        /// パネルを開いたことで背面配置が崩れないよう、読み取り後にそのZ順へ戻す。
        /// </summary>
        // 子プロセス（TabProbeWorker）から呼ばれる、タイムアウト保護なしの生の読み取り処理。
        // ここで行う操作(パネル開閉・Z順やフォーカスの復元)はウィンドウハンドル越しの
        // Win32/UI Automation呼び出しのみで完結するため、別プロセスからでも同じ結果になる。
        internal static ProbeResult ProbeDocumentPath(IntPtr hwnd, IntPtr zOrderInsertAfter, string? targetApp) =>
            GetDocumentPath(hwnd, zOrderInsertAfter, CancellationToken.None, targetApp);

        public static ProbeResult GetDocumentPath(
            IntPtr hwnd,
            IntPtr zOrderInsertAfter,
            CancellationToken cancellationToken = default,
            string? targetApp = null)
        {
            if (hwnd == IntPtr.Zero || !NativeMethods.IsWindow(hwnd))
                return new ProbeResult(null, StateWindowUnavailable);

            bool openedByThisCall = false;
            IntPtr previousForeground = NativeMethods.GetForegroundWindow();
            // 読み取りの各段階で表示中の画像が変わっていないかを見出しで残す（2026-09-29実機：
            // 記録後にフォトの表示が同じフォルダーの次の画像へ変わっていたため、時点の特定用）。
            var titleTrail = new List<string> { $"before=\"{GetTitle(hwnd)}\"" };
            try
            {
                var element = AutomationElement.FromHandle(hwnd);
                if (element == null)
                    return Report(hwnd, new ProbeResult(null, StateWindowUnavailable), targetApp);

                var pathLink = FindById(element, FileLocationLinkId);
                if (pathLink == null)
                {
                    var infoButton = FindById(element, InfoPaneButtonId);
                    if (infoButton == null)
                    {
                        bool isEditScreen = FindById(element, EditScreenWebViewId) != null;
                        return Report(
                            hwnd,
                            new ProbeResult(null, isEditScreen ? StateEditScreen : StateNoInfoPane),
                            targetApp);
                    }

                    Invoke(infoButton);
                    openedByThisCall = true;
                    Task.Delay(300, cancellationToken).GetAwaiter().GetResult();
                    pathLink = FindById(element, FileLocationLinkId);
                    titleTrail.Add($"pane-opened=\"{GetTitle(hwnd)}\"");
                }

                string? path = pathLink != null ? ExtractPath(pathLink.Current.Name) : null;
                return Report(
                    hwnd,
                    new ProbeResult(path, string.IsNullOrWhiteSpace(path) ? StateInfoPaneUnreadable : StateCaptured),
                    targetApp);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"PhotosFileInfoCapturer: 取得失敗 hwnd=0x{hwnd.ToInt64():X}: {ex.Message}",
                    "状況記録", "5", targetApp);
                return new ProbeResult(null, StateFailed);
            }
            finally
            {
                if (openedByThisCall)
                {
                    try
                    {
                        var element = AutomationElement.FromHandle(hwnd);
                        var closeButton = element != null
                            ? FindById(element, CloseButtonId) ?? FindById(element, InfoPaneButtonId)
                            : null;
                        if (closeButton != null)
                            Invoke(closeButton);
                        titleTrail.Add($"pane-closed=\"{GetTitle(hwnd)}\"");
                    }
                    catch (Exception ex)
                    {
                        ExecutionLogger.Warn(
                            $"PhotosFileInfoCapturer: パネルを閉じられませんでした hwnd=0x{hwnd.ToInt64():X}: {ex.Message}",
                            "状況記録", "5", targetApp);
                    }

                    // ボタンのInvokeでフォトが最前面へ来てしまうため、状況抽出開始時点で
                    // 確定していたZ順(直前のウィンドウの背後)へ明示的に戻す。
                    // フォーカスは動かさない(SWP_NOACTIVATE)。
                    if (zOrderInsertAfter != IntPtr.Zero && zOrderInsertAfter != hwnd)
                    {
                        try
                        {
                            bool restored = NativeMethods.SetWindowPos(
                                hwnd,
                                zOrderInsertAfter,
                                0, 0, 0, 0,
                                NativeMethods.SWP_NOMOVE |
                                NativeMethods.SWP_NOSIZE |
                                NativeMethods.SWP_NOACTIVATE);
                            ExecutionLogger.Info(
                                $"PhotosFileInfoCapturer: Z順復元 hwnd=0x{hwnd.ToInt64():X} " +
                                $"insertAfter=0x{zOrderInsertAfter.ToInt64():X} result={restored}",
                                "状況記録", "5", targetApp);
                        }
                        catch (Exception ex)
                        {
                            ExecutionLogger.Warn(
                                $"PhotosFileInfoCapturer: Z順を戻せませんでした hwnd=0x{hwnd.ToInt64():X}: {ex.Message}",
                                "状況記録", "5", targetApp);
                        }
                    }

                    // Z順とは別に、入力フォーカス(前面アクティブ状態)も開く前へ戻す。
                    if (previousForeground != IntPtr.Zero && previousForeground != hwnd)
                    {
                        try
                        {
                            WindowHelper.TryActivateWindowForInput(previousForeground);
                            titleTrail.Add($"foreground-restored=\"{GetTitle(hwnd)}\"");
                        }
                        catch (Exception ex)
                        {
                            ExecutionLogger.Warn(
                                $"PhotosFileInfoCapturer: 前面ウィンドウを戻せませんでした hwnd=0x{hwnd.ToInt64():X}: {ex.Message}",
                                "状況記録", "5", targetApp);
                        }
                    }

                    ExecutionLogger.Info(
                        $"PhotosFileInfoCapturer: title trail hwnd=0x{hwnd.ToInt64():X} {string.Join(" ", titleTrail)}",
                        "状況記録", "5", targetApp);
                }
            }
        }

        private static string GetTitle(IntPtr hwnd)
        {
            int length = NativeMethods.GetWindowTextLength(hwnd);
            var builder = new System.Text.StringBuilder(length + 1);
            if (length > 0)
                NativeMethods.GetWindowText(hwnd, builder, builder.Capacity);
            return builder.ToString();
        }

        // 読み取れた場合も読み取れなかった場合も、理由を1行だけ残す。
        private static ProbeResult Report(IntPtr hwnd, ProbeResult result, string? targetApp)
        {
            ExecutionLogger.Info(
                $"PhotosFileInfoCapturer: result hwnd=0x{hwnd.ToInt64():X} " +
                $"state={result.State} path=\"{result.Path}\"",
                "状況記録", "5", targetApp);
            return result;
        }

        private static AutomationElement? FindById(AutomationElement root, string automationId)
        {
            var condition = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
            return root.FindFirst(TreeScope.Descendants, condition);
        }

        private static void Invoke(AutomationElement element)
        {
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) &&
                pattern is InvokePattern invokePattern)
            {
                invokePattern.Invoke();
            }
        }

        // AutomationIdは固定だが、表示名(Name)は「ファイルのパス <実パス>」のように
        // 言語ごとに異なる接頭辞を含むため、Windowsのパス形式そのものを正規表現で抜き出す。
        private static string? ExtractPath(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            var match = Regex.Match(name, @"[A-Za-z]:\\.+$|\\\\[^\\\r\n]+\\.+$");
            return match.Success ? match.Value.Trim() : null;
        }
    }
}
