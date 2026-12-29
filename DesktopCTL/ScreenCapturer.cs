using System.Diagnostics;
using System.Text;

namespace DesktopCTL
{
    public static class ScreenCapturer
    {
        public sealed record CaptureResult(
            List<ProfileEntry> Entries,
            int TargetWindowCount,
            List<string> MultipleTabWindowNotices,
            List<string> SameApplicationTargetNotices,
            List<string> FullyCoveredWindowNotices,
            List<string> UnreadableContentNotices,
            IReadOnlyDictionary<ProfileEntry, IntPtr> EntryHandles,
            IReadOnlyList<CaptureFailure> Failures,
            // ブラウザーのアドレスを、読み直しても時間切れで読めなかったウインドウ。
            // 該当する項目のアドレスは空になるが、「アドレスが無い」とは区別する。
            IReadOnlySet<IntPtr> UrlReadTimedOutHandles);

        public sealed record CaptureFailure(
            string ProcessName,
            string WindowTitle,
            string? ProcessPath,
            string Reason);

        internal static readonly string[] ExcludedProcesses =
        {
            // "explorer" は除外しない → フォルダウィンドウを取込対象にする
            "DesktopCTL",
            "SystemSettings",
            "TextInputHost",
            "ApplicationFrameHost",
            "ShellExperienceHost",
            "SearchHost",
            "StartMenuExperienceHost",
            "LockApp",
            "CompPkgSrv",
            "RuntimeBroker",
            "svchost",
            "dwm",
            "csrss",
            "WinStore.App",
            // WebView2 は各アプリが利用するランタイムであり、単体で復元する画面ではない
            "msedgewebview2"
        };

        private static readonly HashSet<string> ChromeLikeBrowsers = new(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "brave"
        };

        private static readonly HashSet<string> AllBrowsers = new(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "firefox", "waterfox", "floorp", "opera", "brave", "vivaldi"
        };

        private sealed record BrowserCaptureResult(
            string? Url,
            string? ProfileDirectory,
            string? AccountName,
            string? LoginEmail,
            string? LoginState,
            bool ProfileExpected,
            bool UrlReadTimedOut);

        private sealed record WindowCaptureSnapshot(
            uint ProcessId,
            string ProcessName,
            string WindowTitle,
            string WindowClassName,
            Rectangle Bounds,
            string WindowState);

        private static bool ShouldIncludeInvisibleWindow(string processName)
        {
            // Teams は閉じた後も非表示の本体候補を保持するため、非表示画面は拾わない。
            return processName.Equals("soffice", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsExcludedWindow(string processName, string windowTitle)
        {
            // Windows 10版「切り取り & スケッチ」・ペイント 3D・電卓・付箋は画面をApplicationFrameHostが
            // 所有する。WindowsApps配下のバージョン付き実体パスではなく、後段でAppUserModelIDを記録して復元する。
            if (WindowsApplicationSupport.IsKnownFrameHostedWindow(processName, windowTitle))
            {
                return false;
            }

            return ExcludedProcesses.Contains(processName, StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 「今画面に何が開いているか」を判定する共通ルール。状況抽出（保存）とStep1の
        /// 既存ウインドウ認識の両方から呼ばれる。個別アプリの意味判定はWindowClassifier
        /// （既に共通化済み）へ委譲し、ここではその手前の一般的な絞り込み（クローク状態、
        /// タイトル空欄、デスクトップシェル自体、タスクバー対象外）を行う。
        /// 非表示ウインドウを許可するかどうかは呼び出し側の用途で異なるため、
        /// 引数として受け取る（値は呼び出し側の既存ルールをそのまま使う）。
        /// </summary>
        internal static bool IsEligibleCaptureWindow(IntPtr hWnd, string processName, bool allowInvisible)
        {
            if (!NativeMethods.IsWindowVisible(hWnd) && !allowInvisible)
                return false;

            if (WindowHelper.IsCloaked(hWnd))
                return false;

            // アプリを問わない一般規則: 画面に出ているほかのウインドウに付いた窓
            // （復元の確認、翻訳の吹き出し等）は数えない。付いている先が見えない窓の場合は、
            // 古い作りのアプリで本体がそうなっていることがあるため対象に残す
            // （2026-09-30：Chromeの翻訳の吹き出しが1件として記録された）。
            if (IsOwnedByShownWindow(hWnd))
                return false;

            int titleLength = NativeMethods.GetWindowTextLength(hWnd);
            if (titleLength == 0 && !WindowClassifier.IsTeamsProcess(processName))
                return false;

            var titleBuilder = new StringBuilder(titleLength + 1);
            if (titleLength > 0)
                NativeMethods.GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity);
            string title = titleBuilder.ToString();

            var classNameBuilder = new StringBuilder(256);
            NativeMethods.GetClassName(hWnd, classNameBuilder, classNameBuilder.Capacity);
            string className = classNameBuilder.ToString();

            // explorer.exeはデスクトップシェル自体も所有する。フォルダウィンドウは対象に
            // 含めるが、デスクトップ自体は対象外にする。
            if (processName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                className.Equals("Progman", StringComparison.OrdinalIgnoreCase) &&
                title.Equals("Program Manager", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (WindowClassifier.IsTeamsProcess(processName))
                return WindowClassifier.IsMeaningfulTeamsWindow(hWnd, title, className);

            if (WindowClassifier.IsLibreOfficeProcess(processName))
                return WindowClassifier.IsMeaningfulLibreOfficeWindow(title, className);

            if (WindowClassifier.IsBrowserProcess(processName))
                return WindowClassifier.IsMeaningfulBrowserWindow(hWnd, title);

            if (IsExcludedWindow(processName, title))
                return false;

            // アプリを問わない一般規則: タスクバーに表示され得ない付随ウィンドウ
            // （ポップアップ、コンボボックス、ツールチップ等）は対象にしない。
            return WindowHelper.IsTaskbarEligibleWindow(hWnd);
        }

        private static bool IsOwnedByShownWindow(IntPtr hWnd)
        {
            IntPtr ownerWindow = NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER);
            return ownerWindow != IntPtr.Zero &&
                   NativeMethods.IsWindowVisible(ownerWindow) &&
                   !WindowHelper.IsCloaked(ownerWindow);
        }

        /// <summary>
        /// 状況抽出と同じ基準で、現在把握できるウインドウ数だけを軽量に数える。
        /// 詳細な対象情報の取得は行わないため、メイン画面の再確認表示に使える。
        /// </summary>
        public static int CountCurrentWindows() => GetCurrentWindowProcessNames().Count;

        /// <summary>
        /// 状況抽出と同じ基準で把握できるウインドウごとに、そのプロセス名だけを返す。
        /// 見出しや内容は読まないため、起動前の軽い確認に使える。
        /// </summary>
        public static List<string> GetCurrentWindowProcessNames()
        {
            var processNames = new List<string>();
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (!NativeMethods.IsWindow(hWnd))
                    return true;

                NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                try
                {
                    using var process = Process.GetProcessById((int)processId);
                    if (IsEligibleCaptureWindow(
                        hWnd,
                        process.ProcessName,
                        ShouldIncludeInvisibleWindow(process.ProcessName)))
                    {
                        processNames.Add(process.ProcessName);
                    }
                }
                catch
                {
                }

                return true;
            }, IntPtr.Zero);

            return processNames;
        }
        private static List<string> SplitCommandLineArguments(string commandLine)
        {
            var args = new List<string>();
            if (string.IsNullOrWhiteSpace(commandLine))
                return args;

            var current = new StringBuilder();
            bool inQuotes = false;

            foreach (char c in commandLine)
            {
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }

                if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (current.Length > 0)
                    {
                        args.Add(current.ToString());
                        current.Clear();
                    }

                    continue;
                }

                current.Append(c);
            }

            if (current.Length > 0)
                args.Add(current.ToString());

            return args;
        }

        private static bool IsLibreOfficeDocumentPath(string arg)
        {
            if (string.IsNullOrWhiteSpace(arg))
                return false;

            if (!Path.IsPathRooted(arg))
                return false;

            // LibreOfficeはCSVなど多数の形式を扱えるため、拡張子を限定しない。
            // コマンドライン上にある実在ファイルだけを文書として採用する。
            return File.Exists(arg);
        }

        private static string? GetLibreOfficeDocumentPath(Process process)
        {
            var commandLine = WindowClassifier.GetProcessCommandLine(process);
            if (string.IsNullOrWhiteSpace(commandLine))
                return null;

            return GetLibreOfficeDocumentPathFromCommandLine(commandLine);
        }

        private static string? GetLibreOfficeDocumentPathFromCommandLine(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine))
                return null;

            var args = SplitCommandLineArguments(commandLine);
            foreach (var arg in args.Skip(1))
            {
                if (arg.StartsWith("-", StringComparison.Ordinal))
                    continue;

                if (IsLibreOfficeDocumentPath(arg))
                    return arg;
            }

            return null;
        }

        private static bool IsUwpApp(string processPath, string processName)
        {
            if (string.IsNullOrEmpty(processPath))
                return false;

            // 直接起動・復元できることを確認したパッケージアプリだけ例外として許可する。
            if (WindowClassifier.IsTeamsProcess(processName) ||
                WindowClassifier.IsDirectlyRestorablePackagedProcess(processName))
                return false;

            return processPath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeProcessPath(string processPath, string processName)
        {
            if (WindowClassifier.IsNotepadProcess(processName))
            {
                return NormalizeViaAppExecutionAlias(
                    processPath,
                    "notepad.exe",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe"));
            }

            if (WindowClassifier.IsPaintProcess(processName))
            {
                // 新ペイント／ペイント3D（PaintStudio.View）はUWPプロセスのため、
                // Notepadと同様にMainModule参照が拒否され空文字になる環境がある。
                return NormalizeViaAppExecutionAlias(
                    processPath,
                    "mspaint.exe",
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "mspaint.exe"));
            }

            return processPath;
        }

        /// <summary>
        /// WindowsApps配下のパスはアプリ更新でバージョン部分が変わり不安定なため、
        /// Windowsが提供する安定した起動口（App Execution Alias等）へ置き換える。
        /// 既に安定したパスが取れている場合はそのまま使う。
        /// </summary>
        private static string NormalizeViaAppExecutionAlias(
            string processPath,
            string aliasFileName,
            params string[] fallbackPaths)
        {
            if (!string.IsNullOrEmpty(processPath) &&
                !processPath.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase))
            {
                return processPath;
            }

            string appExecutionAlias = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft",
                "WindowsApps",
                aliasFileName);
            if (File.Exists(appExecutionAlias))
                return appExecutionAlias;

            foreach (var fallbackPath in fallbackPaths)
            {
                if (File.Exists(fallbackPath))
                    return fallbackPath;
            }

            return processPath;
        }

        /// <summary>
        /// エクスプローラーウィンドウから開いているフォルダのパスを取得する
        /// Shell.Application COMを使用
        /// ProfileExecutor からも参照するため internal
        /// Shell.ApplicationはクロスプロセスのCOM呼び出しで、対象のエクスプローラーウィンドウが
        /// 一時的に無応答だとタイムアウトなしで無期限にブロックし得る（2026-09-12指摘、
        /// WindowsApplicationSupport.GetWindowRelaunchCommandと同種の問題）。共通の時間打ち切り
        /// （CaptureTimeout）でくるむ。
        /// </summary>
        // 状況記録・復元の双方から呼ばれる共通処理のため、区分・ステップは
        // 呼び出し元から渡してもらう（呼び出し元不明のまま固定表記にしない）。
        // 対象アプリはこの関数の性質上エクスプローラー固定。
        internal static string? GetExplorerFolderPath(IntPtr hWnd, string? category = null, string? step = null)
        {
            return CaptureTimeout.Run(
                $"ScreenCapturer.GetExplorerFolderPath hwnd=0x{hWnd.ToInt64():X}",
                () => GetExplorerFolderPathCore(hWnd),
                CaptureTimeout.Default,
                category: category,
                step: step,
                targetApp: "explorer");
        }

        private static string? GetExplorerFolderPathCore(IntPtr hWnd)
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType == null) return null;

                var shell = Activator.CreateInstance(shellType);
                if (shell == null) return null;

                var windows = shellType.InvokeMember(
                    "Windows",
                    System.Reflection.BindingFlags.InvokeMethod,
                    null, shell, null);

                if (windows == null) return null;

                var countObj = windows.GetType().InvokeMember(
                    "Count",
                    System.Reflection.BindingFlags.GetProperty,
                    null, windows, null);

                int count = Convert.ToInt32(countObj);

                for (int i = 0; i < count; i++)
                {
                    var item = windows.GetType().InvokeMember(
                        "Item",
                        System.Reflection.BindingFlags.InvokeMethod,
                        null, windows, new object[] { i });

                    if (item == null) continue;

                    var hwndObj = item.GetType().InvokeMember(
                        "HWND",
                        System.Reflection.BindingFlags.GetProperty,
                        null, item, null);

                    if (hwndObj == null) continue;

                    IntPtr itemHwnd = new IntPtr(Convert.ToInt64(hwndObj));
                    if (itemHwnd != hWnd) continue;

                    var locationUrl = item.GetType().InvokeMember(
                        "LocationURL",
                        System.Reflection.BindingFlags.GetProperty,
                        null, item, null)?.ToString();

                    // 「PC」等の仮想フォルダーはLocationURLが空になるため、シェル上の場所
                    // (::{GUID}形式)で記録する。explorer.exe "/n," へそのまま渡すと同じ
                    // フォルダーが開き、読み直しても同じ値になる（2026-09-28実機確認：
                    // Windows 10、PC = ::{20D04FE0-3AEA-1069-A2D8-08002B30309D}）。
                    if (string.IsNullOrEmpty(locationUrl))
                    {
                        string? shellPath = GetShellNamespacePath(item);
                        if (!string.IsNullOrEmpty(shellPath)) return shellPath;
                        continue;
                    }

                    if (locationUrl.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                    {
                        return Uri.UnescapeDataString(locationUrl.Substring(8).Replace('/', '\\'));
                    }

                    return locationUrl;
                }
            }
            catch
            {
                // COM操作失敗時は無視
            }

            return null;
        }

        // ウインドウのDocument.Folder.Self.Pathを読み、::{GUID}で始まるシェル上の場所だけを返す。
        // 実機で確認した仮想フォルダーの形式に限り、それ以外は従来どおり取得失敗とする。
        private static string? GetShellNamespacePath(object item)
        {
            try
            {
                var flags = System.Reflection.BindingFlags.GetProperty;
                var document = item.GetType().InvokeMember("Document", flags, null, item, null);
                var folder = document?.GetType().InvokeMember("Folder", flags, null, document, null);
                var self = folder?.GetType().InvokeMember("Self", flags, null, folder, null);
                var path = self?.GetType().InvokeMember("Path", flags, null, self, null)?.ToString();
                return path != null && path.StartsWith("::{", StringComparison.Ordinal) ? path : null;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// タイトルバーからファイル名を取得する（完全パスを取得できない場合のフォールバック）
        /// </summary>
        private static string? GetTitleFilePath(string processName, string windowTitle)
        {
            // Accessは見出しの途中に開いているデータベースの完全な場所を出す
            // （例「Access - Access : データベース- H:\…\Access.accdb (Access 2007 - 2016 ファイル形式)」
            // 2026-10-01 Office 2019 / Windows 11で確認）。
            if (processName.Equals("msaccess", StringComparison.OrdinalIgnoreCase))
                return GetEmbeddedTitlePath(windowTitle);

            var suffixes = processName.ToLower() switch
            {
                "notepad" => new[] { " - メモ帳", " - Notepad" },
                "excel" => new[] { " - Excel" },
                "winword" => new[] { " - Word" },
                "powerpnt" => new[] { " - PowerPoint" },
                "mspub" => new[] { " - Publisher" },
                "emeditor" => new[] { " - EmEditor" },
                "acrobat" => new[] { " - Adobe Acrobat Pro", " - Adobe Acrobat", " - Adobe Acrobat Reader", " - Adobe Reader" },
                "acrord32" => new[] { " - Adobe Acrobat Reader", " - Adobe Reader", " - Adobe Acrobat" },
                _ => null
            };

            if (suffixes == null) return null;

            foreach (var suffix in suffixes)
            {
                if (!windowTitle.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

                var name = windowTitle.Substring(0, windowTitle.Length - suffix.Length).Trim();
                if (!string.IsNullOrEmpty(name) && name != "無題" && name != "Untitled")
                    return name;

                return null;
            }

            return null;
        }

        /// <summary>
        /// 見出しの途中に出ている完全な場所を取り出す。場所の後ろに続く「(…)」の補足は
        /// 外し、実在するファイルになったときだけ返す。
        /// </summary>
        private static string? GetEmbeddedTitlePath(string windowTitle)
        {
            var start = System.Text.RegularExpressions.Regex.Match(windowTitle, @"(?<![A-Za-z])[A-Za-z]:\\|\\\\");
            if (!start.Success)
                return null;

            string candidate = windowTitle.Substring(start.Index).Trim();
            while (!string.IsNullOrEmpty(candidate))
            {
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);

                int note = candidate.LastIndexOf(" (", StringComparison.Ordinal);
                if (note <= 0)
                    break;
                candidate = candidate.Substring(0, note).TrimEnd();
            }

            return null;
        }

        // 状況記録・復元の双方から呼ばれる共通処理のため、区分・ステップは
        // 呼び出し元から渡してもらう（呼び出し元不明のまま固定表記にしない）。
        internal static string? CaptureWithRetry(
            string label,
            Func<string?> capture,
            CancellationToken cancellationToken,
            string? category = null,
            string? step = null,
            string? targetApp = null)
        {
            // スピード重視の復元のStep1一括取得の間は、読み直さない（2026-09-30）。
            int[] retryDelaysMs = BrowserUrlCapturer.InSpeedModeProbeScope ? [0] : [0, 250, 700];
            for (int attempt = 0; attempt < retryDelaysMs.Length; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (retryDelaysMs[attempt] > 0)
                    Task.Delay(retryDelaysMs[attempt], cancellationToken).GetAwaiter().GetResult();

                var value = capture();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    if (attempt > 0)
                        ExecutionLogger.Info($"Capture retry succeeded: {label} attempt={attempt + 1}", category, step, targetApp);
                    return value;
                }

                if (attempt + 1 < retryDelaysMs.Length)
                    ExecutionLogger.Warn($"Capture retry required: {label} attempt={attempt + 1}", category, step, targetApp);
            }

            ExecutionLogger.Warn($"Capture remained unresolved after retries: {label}", category, step, targetApp);
            return null;
        }

        // 状況記録・復元の双方から呼ばれる共通処理のため、区分・ステップは
        // 呼び出し元から渡してもらう（呼び出し元不明のまま固定表記にしない）。
        internal static ChromeProfileDetector.ProfileCaptureResult CaptureBrowserProfileWithRetry(
            IntPtr hWnd,
            string processName,
            Dictionary<string, string> profileMap,
            int windowCount,
            string? url,
            CancellationToken cancellationToken,
            string? category = null,
            string? step = null)
        {
            int[] retryDelaysMs = [0, 250, 700];
            ChromeProfileDetector.ProfileCaptureResult? lastResult = null;

            for (int attempt = 0; attempt < retryDelaysMs.Length; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (retryDelaysMs[attempt] > 0)
                    Task.Delay(retryDelaysMs[attempt], cancellationToken).GetAwaiter().GetResult();

                lastResult = ChromeProfileDetector.GetProfileDirectoryFromHwndDetailed(
                    hWnd,
                    profileMap,
                    windowCount,
                    processName,
                    cancellationToken);
                ExecutionLogger.Info(
                    $"Browser profile capture attempt hwnd=0x{hWnd.ToInt64():X} " +
                    $"process={processName} attempt={attempt + 1} method={lastResult.Method} " +
                    $"status={lastResult.Status} reason={lastResult.Reason} " +
                    $"avatarButtons={lastResult.AvatarButtonCount}",
                    category, step, processName);

                if (!string.IsNullOrWhiteSpace(lastResult.ProfileDirectory))
                {
                    if (attempt > 0)
                        ExecutionLogger.Info(
                            $"Capture retry succeeded: browser-profile hwnd=0x{hWnd.ToInt64():X} " +
                            $"process={processName} attempt={attempt + 1}",
                            category, step, processName);
                    return lastResult;
                }

                if (attempt + 1 < retryDelaysMs.Length)
                    ExecutionLogger.Warn(
                        $"Capture retry required: browser-profile hwnd=0x{hWnd.ToInt64():X} " +
                        $"process={processName} attempt={attempt + 1}",
                        category, step, processName);
            }

            var expandedResult = ChromeProfileDetector.GetProfileDirectoryFromExpandedWindowDetailed(
                hWnd,
                profileMap,
                windowCount,
                cancellationToken,
                category,
                step,
                processName);
            ExecutionLogger.Info(
                $"Browser profile expanded-window attempt hwnd=0x{hWnd.ToInt64():X} " +
                $"process={processName} method={expandedResult.Method} " +
                $"status={expandedResult.Status} reason={expandedResult.Reason} " +
                $"avatarButtons={expandedResult.AvatarButtonCount}",
                category, step, processName);
            if (!string.IsNullOrWhiteSpace(expandedResult.ProfileDirectory))
                return expandedResult;

            var fallback = CaptureTimeout.Run(
                $"ChromeProfileDetector.GetProfileDirectoryFromCurrentSession({processName})",
                () => ChromeProfileDetector.GetProfileDirectoryFromCurrentSessionDetailed(
                    processName,
                    url),
                CaptureTimeout.TimeoutFor(windowCount),
                cancellationToken,
                category,
                step,
                processName) ?? new ChromeProfileDetector.ProfileCaptureResult(
                    null,
                    "current-session",
                    "unresolved",
                    "timeout-or-exception");
            ExecutionLogger.Info(
                $"Browser profile fallback hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                $"method={fallback.Method} status={fallback.Status} reason={fallback.Reason} " +
                $"candidates={fallback.CandidateCount} checkedFiles={fallback.CheckedFileCount} " +
                $"matchingFiles={fallback.MatchingFileCount} " +
                $"urlPresent={!string.IsNullOrWhiteSpace(url)} urlLength={url?.Length ?? 0}",
                category, step, processName);
            // 決められなかった場合に備え、ボタンで読めた名前を最終結果へ引き継ぐ。
            return fallback with
            {
                AvatarName = fallback.AvatarName ?? expandedResult.AvatarName ?? lastResult?.AvatarName
            };
        }

        private static BrowserCaptureResult CaptureBrowserData(
            IntPtr hWnd,
            string processName,
            string processPath,
            int windowCount,
            Dictionary<string, string> chromeProfileMap,
            Dictionary<string, string> edgeProfileMap,
            Dictionary<string, string> braveProfileMap,
            CancellationToken cancellationToken)
        {
            bool anyUrlAttemptTimedOut = false;
            var url = CaptureWithRetry(
                $"browser-url hwnd=0x{hWnd.ToInt64():X} process={processName}",
                () =>
                {
                    string? value = BrowserUrlCapturer.GetUrl(
                        hWnd, processName, windowCount, out bool attemptTimedOut, cancellationToken);
                    anyUrlAttemptTimedOut |= attemptTimedOut;
                    return value;
                },
                cancellationToken,
                "状況記録", "4", processName);
            // 1回でも打ち切った末に読めなかった場合は、アドレスが無いとは言い切れない。
            bool urlReadTimedOut = string.IsNullOrWhiteSpace(url) && anyUrlAttemptTimedOut;

            bool profileExpected = ChromeLikeBrowsers.Contains(processName) &&
                ChromeProfileDetector.UsesStandardProfileStore(processName, processPath);
            string? profileDirectory = null;
            string? accountName = null;
            string? loginEmail = null;
            string? loginState = null;
            string? loginStateReason = null;

            if (profileExpected)
            {
                loginState = "unknown";
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                var fastIdentity = ChromeProfileDetector.GetWindowLoginIdentityFast(
                    hWnd, (int)processId, processName, "状況記録", "4");
                ChromeProfileDetector.ProfileCaptureResult profileCapture;
                if (!string.IsNullOrWhiteSpace(fastIdentity.ProfileDirectory))
                {
                    profileCapture = new ChromeProfileDetector.ProfileCaptureResult(
                        fastIdentity.ProfileDirectory,
                        "window-property",
                        "resolved",
                        "window-relaunch-command");
                }
                else
                {
                    var profileMap = processName.Equals("msedge", StringComparison.OrdinalIgnoreCase)
                        ? edgeProfileMap
                        : processName.Equals("brave", StringComparison.OrdinalIgnoreCase)
                            ? braveProfileMap
                            : chromeProfileMap;
                    profileCapture = CaptureBrowserProfileWithRetry(
                        hWnd,
                        processName,
                        profileMap,
                        windowCount,
                        url,
                        cancellationToken,
                        "状況記録",
                        "4");
                }
                profileDirectory = profileCapture.ProfileDirectory;

                ExecutionLogger.Info(
                    $"Browser profile capture final hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                    $"status={profileCapture.Status} method={profileCapture.Method} " +
                    $"reason={profileCapture.Reason} profile={profileDirectory ?? ""}",
                    "状況記録", "4", processName);

                if (string.IsNullOrWhiteSpace(profileDirectory))
                {
                    ExecutionLogger.Warn(
                        $"Browser profile unresolved after all methods hwnd=0x{hWnd.ToInt64():X} " +
                        $"process={processName} reason={profileCapture.Reason}",
                        "状況記録", "4", processName);

                    // プロフィールは決めずに、候補のメールアドレスが全部同じならアカウントとして残す。
                    var shared = ChromeProfileDetector.GetSharedLoginEmail(
                        processName, profileCapture.AvatarName, profileCapture.CandidateDirectories);
                    if (shared.HasValue)
                    {
                        loginEmail = shared.Value.Email;
                        int at = loginEmail.IndexOf('@');
                        accountName = at > 0 ? loginEmail[..at] : loginEmail;
                        var loginResults = shared.Value.Directories
                            .Select(directory => ChromeProfileDetector.GetLoginState(processName, directory))
                            .ToList();
                        if (loginResults.Select(result => result.State).Distinct().Count() == 1)
                        {
                            loginState = loginResults[0].State;
                            loginStateReason = "shared-account-" + loginResults[0].Reason;
                        }
                    }
                    ExecutionLogger.Info(
                        $"Browser shared account check hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                        $"avatarName=\"{profileCapture.AvatarName ?? ""}\" " +
                        $"sessionCandidates=[{string.Join(",", profileCapture.CandidateDirectories ?? new List<string>())}] " +
                        $"result={(shared.HasValue ? "shared" : "none")} " +
                        $"email={loginEmail ?? ""} candidates=[{(shared.HasValue ? string.Join(",", shared.Value.Directories) : "")}]",
                        "状況記録", "4", processName);
                }

                if (!string.IsNullOrWhiteSpace(profileDirectory))
                {
                    accountName = ChromeProfileDetector.GetAccountName(processName, profileDirectory);
                    loginEmail = ChromeProfileDetector.GetLoginEmail(processName, profileDirectory);
                    var loginResult = ChromeProfileDetector.GetLoginState(processName, profileDirectory);
                    loginState = loginResult.State;
                    loginStateReason = loginResult.Reason;
                }

                ExecutionLogger.Info(
                    $"Browser login state hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                    $"state={loginState} reason={loginStateReason ?? "profile-unresolved"} " +
                    $"profile={profileDirectory ?? ""}",
                    "状況記録", "4", processName);
            }
            else if (ChromeLikeBrowsers.Contains(processName))
            {
                ExecutionLogger.Info(
                    $"Browser profile intentionally not assigned for non-standard executable " +
                    $"hwnd=0x{hWnd.ToInt64():X} process={processName} exe=\"{processPath}\"",
                    "状況記録", "4", processName);
            }

            return new BrowserCaptureResult(
                url, profileDirectory, accountName, loginEmail, loginState, profileExpected, urlReadTimedOut);
        }

        // excludedHandles: 呼び出し側で既に確定済みのため、読み取らない窓（スピード重視の
        // Step1で、起動時に見届けたブラウザーの窓。2026-09-30）。
        public static CaptureResult CaptureCurrentWindows(
            IProgress<CaptureProgressInfo>? progress = null,
            CancellationToken cancellationToken = default,
            IReadOnlySet<IntPtr>? excludedHandles = null)
        {
            var entries = new List<ProfileEntry>();
            var capturedHandles = new HashSet<IntPtr>();
            // 呼び出し側（Step1の窓確認等）が同じ抽出結果から実際の窓を掴めるよう、
            // 一覧の各行と窓の識別子を対応付けて一緒に持ち出す（識別子自体は列挙時から
            // 既に分かっている値であり、これを保持するための追加の走査や読み取りは発生しない）。
            var entryHandles = new Dictionary<ProfileEntry, IntPtr>();
            var multipleTabWindowNotices = new List<string>();
            var sameApplicationTargetNotices = new List<string>();
            var fullyCoveredWindowNotices = new List<string>();
            var unreadableContentNotices = new List<string>();
            var screens = Screen.AllScreens.OrderBy(s => s.Bounds.X).ToArray();
            ExecutionLogger.Info($"CaptureCurrentWindows start screens={screens.Length}", "状況記録", "1");
            progress?.Report(new CaptureProgressInfo(0, 0, string.Empty, "\u5bfe\u8c61\u30a6\u30a3\u30f3\u30c9\u30a6\u3092\u78ba\u8a8d\u3057\u3066\u3044\u307e\u3059\u2026"));

            var candidateHandles = new List<IntPtr>();
            var candidateSnapshots = new Dictionary<IntPtr, WindowCaptureSnapshot>();
            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (cancellationToken.IsCancellationRequested)
                    return false;
                if (excludedHandles?.Contains(hWnd) == true)
                    return true;

                NativeMethods.GetWindowThreadProcessId(hWnd, out uint candidateProcessId);
                try
                {
                    using var candidateProcess = Process.GetProcessById((int)candidateProcessId);

                    // 「今何が開いているか」の一般的な絞り込みは、Step1の既存ウインドウ
                    // 認識と共通の判定（IsEligibleCaptureWindow）を使う。
                    if (!IsEligibleCaptureWindow(
                        hWnd,
                        candidateProcess.ProcessName,
                        ShouldIncludeInvisibleWindow(candidateProcess.ProcessName)))
                        return true;

                    int candidateTitleLength = NativeMethods.GetWindowTextLength(hWnd);
                    var candidateTitle = new StringBuilder(candidateTitleLength + 1);
                    if (candidateTitleLength > 0)
                        NativeMethods.GetWindowText(hWnd, candidateTitle, candidateTitle.Capacity);
                    string candidateTitleText = candidateTitle.ToString();
                    var candidateClassName = new StringBuilder(256);
                    NativeMethods.GetClassName(hWnd, candidateClassName, candidateClassName.Capacity);
                    string candidateClassNameText = candidateClassName.ToString();

                    var placement = new NativeMethods.WINDOWPLACEMENT();
                    placement.length = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>();
                    NativeMethods.GetWindowPlacement(hWnd, ref placement);
                    string candidateWindowState = placement.showCmd switch
                    {
                        NativeMethods.SW_SHOWMINIMIZED => "Minimized",
                        NativeMethods.SW_MAXIMIZE => "Maximized",
                        _ => "Normal"
                    };

                    candidateHandles.Add(hWnd);
                    candidateSnapshots[hWnd] = new WindowCaptureSnapshot(
                        candidateProcessId,
                        candidateProcess.ProcessName,
                        candidateTitleText,
                        candidateClassNameText,
                        WindowHelper.GetStableWindowBounds(hWnd),
                        candidateWindowState);
                }
                catch
                {
                }

                return true;
            }, IntPtr.Zero);

            cancellationToken.ThrowIfCancellationRequested();
            int completedCandidates = 0;
            var candidateHandleSet = candidateHandles.ToHashSet();
            var captureFailures = new Dictionary<IntPtr, CaptureFailure>();

            void RecordCaptureFailure(
                IntPtr hWnd,
                string reason,
                string? processPath = null)
            {
                if (captureFailures.ContainsKey(hWnd))
                    return;

                candidateSnapshots.TryGetValue(hWnd, out var snapshot);
                string processName = snapshot?.ProcessName ?? string.Empty;
                string windowTitle = snapshot?.WindowTitle ?? string.Empty;
                captureFailures[hWnd] = new CaptureFailure(
                    processName,
                    windowTitle,
                    processPath,
                    reason);

                ExecutionLogger.Warn(
                    $"Capture target rejected hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                    $"title=\"{windowTitle}\" exe=\"{processPath}\" reason={reason}",
                    "状況記録", "5", processName);
            }

            progress?.Report(new CaptureProgressInfo(0, candidateHandles.Count, string.Empty, "\u62bd\u51fa\u3092\u958b\u59cb\u3057\u3066\u3044\u307e\u3059\u2026"));

            // 「開く」画面の履歴と、メモ帳が開いているファイルの一覧も
            // 1回だけ集め、全ウィンドウ処理で使い回す。
            FileDialogHistoryCapturer.ResetCache();
            NotepadOpenFileCapturer.ResetCache();
            NotepadSessionCapturer.ResetCache();

            // WMIコマンドラインを1回だけ一括取得（全ウィンドウ処理で使い回す）
            var commandLineCache = CommandLineParser.GetAllCommandLines("状況記録", "2");
            ExecutionLogger.Info($"WMI CommandLine一括取得完了 count={commandLineCache.Count}", "状況記録", "2");

            // 同一プロセスが複数ウィンドウを持つ場合、WMIコマンドラインは起動時の引数しか返さず、
            // 後から同じプロセス内で別ファイルを開いたウィンドウにも同じ値が誤って割り当てられる。
            // そのため対象PIDの候補ウィンドウ数を数え、複数ある場合はタイトル一致確認を必須にする。
            var candidateWindowCountByProcessId = candidateSnapshots.Values
                .GroupBy(s => s.ProcessId)
                .ToDictionary(g => g.Key, g => g.Count());

            // Chrome/Edgeのプロファイルマップを1回だけロード（全ウィンドウ処理で使い回す）
            var chromeProfileMap = ChromeProfileDetector.LoadProfileMap("chrome");
            var edgeProfileMap = ChromeProfileDetector.LoadProfileMap("msedge");
            var braveProfileMap = ChromeProfileDetector.LoadProfileMap("brave");
            ExecutionLogger.Info($"Browser profile maps loaded chrome={chromeProfileMap.Count} edge={edgeProfileMap.Count} brave={braveProfileMap.Count}", "状況記録", "3");

            // ブラウザーのURLとアカウントの読み取りは、読み取り役の子プロセスと親が同じ
            // 実行記録へ同時に書き込んで弾かれることがあったため、まとめ読みをやめて
            // 1件ずつ順に行う（2026-09-24：同時書き込みで読み取りが中断し、そのウインドウが
            // 照合の対象から消えた）。所要時間より、取りこぼさないことを優先する。
            // 読み取る窓を先に数え、1件ずつ読むたびに何件目かを進行表示へ知らせる
            // （2026-09-25利用者要望：ブラウザーが多いと読み取りの間、表示が止まって見えていた）。
            var browserTargets = new List<(IntPtr Handle, string ProcessName, string ProcessPath)>();
            foreach (var browserHandle in candidateHandles)
            {
                NativeMethods.GetWindowThreadProcessId(browserHandle, out uint browserProcessId);
                try
                {
                    using var browserProcess = Process.GetProcessById((int)browserProcessId);
                    if (!AllBrowsers.Contains(browserProcess.ProcessName))
                        continue;

                    int browserTitleLength = NativeMethods.GetWindowTextLength(browserHandle);
                    var browserTitle = new StringBuilder(browserTitleLength + 1);
                    if (browserTitleLength > 0)
                        NativeMethods.GetWindowText(browserHandle, browserTitle, browserTitle.Capacity);
                    if (!WindowClassifier.IsMeaningfulBrowserWindow(browserHandle, browserTitle.ToString()))
                        continue;

                    string browserProcessPath;
                    try
                    {
                        browserProcessPath = browserProcess.MainModule?.FileName ?? string.Empty;
                    }
                    catch
                    {
                        browserProcessPath = string.Empty;
                    }

                    browserTargets.Add((browserHandle, browserProcess.ProcessName, browserProcessPath));
                }
                catch
                {
                }
            }

            var browserCaptures = new Dictionary<IntPtr, BrowserCaptureResult>();
            int browserReadCount = 0;
            foreach (var (browserHandle, browserProcessName, browserProcessPath) in browserTargets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new CaptureProgressInfo(
                    browserReadCount++,
                    browserTargets.Count,
                    browserProcessName,
                    "ブラウザーを読み取っています…"));

                try
                {
                    browserCaptures[browserHandle] = CaptureBrowserData(
                        browserHandle,
                        browserProcessName,
                        browserProcessPath,
                        candidateHandles.Count,
                        chromeProfileMap,
                        edgeProfileMap,
                        braveProfileMap,
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn(
                        $"Browser capture failed hwnd=0x{browserHandle.ToInt64():X}: {ex.Message}",
                        "状況記録", "4", browserProcessName);
                }
            }
            ExecutionLogger.Info($"Browser capture completed count={browserCaptures.Count} mode=sequential", "状況記録", "4");

            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (!candidateHandleSet.Contains(hWnd))
                    return true;

                if (cancellationToken.IsCancellationRequested)
                    return false;

                try
                {
                    return ProcessCandidate();
                }
                catch (OperationCanceledException)
                {
                    // CaptureTimeout.Run が無制限待機中にユーザーキャンセルを検知した場合にここへ到達する。
                    // ネイティブのEnumWindowsコールバックを未処理例外で抜けるとプロセスクラッシュの
                    // リスクがあるため、必ずここで捕捉して列挙を打ち切る。
                    return false;
                }
                catch (Exception ex)
                {
                    RecordCaptureFailure(
                        hWnd,
                        $"画面情報の取得中にエラーが発生しました（{ex.Message}）。");
                    return true;
                }

                bool ProcessCandidate()
                {
                    completedCandidates++;
                    if (!candidateSnapshots.TryGetValue(hWnd, out var snapshot) ||
                        !NativeMethods.IsWindow(hWnd))
                    {
                        RecordCaptureFailure(hWnd, "抽出中にウィンドウが閉じられたか、識別できなくなりました。");
                        return true;
                    }

                    NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                    if (processId != snapshot.ProcessId)
                    {
                        ExecutionLogger.Warn(
                            $"Capture snapshot window changed hwnd=0x{hWnd.ToInt64():X} " +
                            $"snapshotPid={snapshot.ProcessId} currentPid={processId}",
                            "状況記録", "5", snapshot.ProcessName);
                        RecordCaptureFailure(hWnd, "抽出中にウィンドウが別のアプリへ置き換わりました。");
                        return true;
                    }
                    Process process;
                    try
                    {
                        process = Process.GetProcessById((int)processId);
                    }
                    catch
                    {
                        RecordCaptureFailure(hWnd, "抽出中にアプリのプロセスが終了したため、再確認できませんでした。");
                        return true;
                    }
                    using var ownedProcess = process;
                    if (!process.ProcessName.Equals(snapshot.ProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        ExecutionLogger.Warn(
                            $"Capture snapshot process changed hwnd=0x{hWnd.ToInt64():X} " +
                            $"snapshotProcess={snapshot.ProcessName} currentProcess={process.ProcessName}",
                            "状況記録", "5", process.ProcessName);
                        RecordCaptureFailure(hWnd, "抽出中にウィンドウを所有するアプリが変わりました。");
                        return true;
                    }

                    progress?.Report(new CaptureProgressInfo(
                        completedCandidates,
                        candidateHandles.Count,
                        process.ProcessName,
                        $"{process.ProcessName} \u3092\u78ba\u8a8d\u3057\u3066\u3044\u307e\u3059\u2026"));

                    if (!NativeMethods.IsWindowVisible(hWnd) &&
                        !ShouldIncludeInvisibleWindow(process.ProcessName))
                    {
                        RecordCaptureFailure(hWnd, "抽出中にウィンドウが非表示になりました。");
                        return true;
                    }

                    int titleLength = snapshot.WindowTitle.Length;
                    var titleBuilder = new StringBuilder(snapshot.WindowTitle);
                    string className = snapshot.WindowClassName;
                    string? appUserModelId = WindowsApplicationSupport.ResolveWindowAppUserModelId(
                        hWnd,
                        process.Id,
                        process.ProcessName,
                        titleBuilder.ToString());
                    // notepadはAppUserModelIdを持つが、コールドスタート時のActivateForFileが
                    // 不安定（契約非対応エラー）なため、実行ファイル直接起動（executable）として
                    // 記録する。WindowClassifier.IsDirectlyRestorablePackagedProcessの前提と揃える。
                    bool isWindowsApp = WindowsApplicationSupport.IsPackagedWindowsAppId(appUserModelId) &&
                        !process.ProcessName.Equals("notepad", StringComparison.OrdinalIgnoreCase);
                    bool isPaint3DApp = WindowsApplicationSupport.IsPaint3DAppId(appUserModelId);

                    // Teams (ms-teams.exe / Teams.exe) の特別対応: 最小化時にタイトルが空でも
                    // 本体ウィンドウらしいサイズ・クラスなら抽出対象にする
                    if (WindowClassifier.IsTeamsProcess(process.ProcessName))
                    {
                        if (titleLength == 0)
                        {
                            if (WindowClassifier.IsMeaningfulTeamsWindow(hWnd, string.Empty, className))
                            {
                                titleBuilder.Append("Microsoft Teams");
                                titleLength = titleBuilder.Length;
                            }
                        }
                    }

                    // それでもタイトルがない場合は抽出対象外
                    if (titleLength == 0)
                    {
                        RecordCaptureFailure(hWnd, "ウィンドウのタイトルを取得できませんでした。");
                        return true;
                    }

                    if (WindowClassifier.IsTeamsProcess(process.ProcessName) &&
                        !WindowClassifier.IsMeaningfulTeamsWindow(hWnd, titleBuilder.ToString(), className))
                    {
                        RecordCaptureFailure(hWnd, "Microsoft Teamsの主ウィンドウとして確認できませんでした。");
                        return true;
                    }

                    if (WindowClassifier.IsLibreOfficeProcess(process.ProcessName) &&
                        !className.Equals("SALFRAME", StringComparison.OrdinalIgnoreCase))
                    {
                        RecordCaptureFailure(hWnd, "LibreOfficeの文書ウィンドウとして確認できませんでした。");
                        return true;
                    }

                    if (WindowClassifier.IsBrowserProcess(process.ProcessName) &&
                        !WindowClassifier.IsMeaningfulBrowserWindow(hWnd, titleBuilder.ToString()))
                    {
                        ExecutionLogger.Info(
                            $"Browser auxiliary window excluded process={process.ProcessName} " +
                            $"title=\"{titleBuilder}\" class=\"{className}\" " +
                            $"bounds={WindowHelper.GetStableWindowBounds(hWnd)}",
                            "状況記録", "5", process.ProcessName);
                        RecordCaptureFailure(hWnd, "ブラウザーの通常ウィンドウではなく、補助画面と判定されました。");
                        return true;
                    }

                    if (IsExcludedWindow(process.ProcessName, titleBuilder.ToString()))
                    {
                        RecordCaptureFailure(hWnd, "DesktopCTLで再現しないシステム画面または補助画面と判定されました。");
                        return true;
                    }

                    string processPath = string.Empty;
                    try
                    {
                        processPath = process.MainModule?.FileName ?? string.Empty;
                    }
                    catch
                    {
                        // アクセス拒否時は空文字
                    }

                    // 管理者として動くアプリは上の読み方が拒否されるため、最小限の権限で読み直す
                    if (string.IsNullOrEmpty(processPath))
                        processPath = WindowsApplicationSupport.GetProcessImagePath(process.Id) ?? string.Empty;

                    // explorerはプロセスパスが取れなくてもフォルダウィンドウとして扱う
                    bool isExplorer = process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);

                    if (!isExplorer)
                    {
                        // WindowsApps版NotepadはMainModuleの参照が拒否される場合があるため、
                        // 空パスの除外判定より前に安定した起動口へ置き換える。
                        processPath = NormalizeProcessPath(processPath, process.ProcessName);
                        if (IsUwpApp(processPath, process.ProcessName) && !isWindowsApp)
                        {
                            RecordCaptureFailure(
                                hWnd,
                                "Windowsアプリの安定した起動方法を特定できませんでした。",
                                processPath);
                            return true;
                        }
                        if (string.IsNullOrEmpty(processPath) && !isWindowsApp)
                        {
                            RecordCaptureFailure(
                                hWnd,
                                "アプリの実行ファイルの場所を取得できませんでした。権限差またはアプリ終了の可能性があります。");
                            return true;
                        }
                    }
                    else
                    {
                        processPath = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                            "explorer.exe");
                    }

                    // 抽出開始時に同じウィンドウIDから取得した表示状態・座標を使用する。
                    string windowState = snapshot.WindowState;
                    var stableBounds = snapshot.Bounds;
                    int absX = stableBounds.X;
                    int absY = stableBounds.Y;
                    int width = stableBounds.Width;
                    int height = stableBounds.Height;

                    // Screen.FromHandle を使って正確な表示先モニターを判定
                    // （Maximized時の -8 など、Bounds外の座標でも正しく判定してくれる）
                    var screen = System.Windows.Forms.Screen.FromPoint(new Point(
                        stableBounds.Left + Math.Max(0, stableBounds.Width / 2),
                        stableBounds.Top + Math.Max(0, stableBounds.Height / 2)));
                    int monitorNumber = Array.IndexOf(screens, screen) + 1;
                    if (monitorNumber <= 0) monitorNumber = 1; // 見つからない場合の保険

                    // モニター相対座標に変換
                    int relX = absX - screens[monitorNumber - 1].Bounds.X;
                    int relY = absY - screens[monitorNumber - 1].Bounds.Y;

                    // ファイル/URL取得とChromeプロファイル識別
                    string? filePath = null;
                    string? chromeProfileDir = null;
                    string? chromeProfileName = null;
                    string? chromeLoginEmail = null;
                    string? chromeLoginState = null;

                    if (isExplorer)
                    {
                        filePath = GetExplorerFolderPath(hWnd, "状況記録", "5");
                    }
                    else if (isWindowsApp &&
                             !isPaint3DApp &&
                             !WindowClassifier.IsDirectlyRestorablePackagedProcess(process.ProcessName))
                    {
                        // WindowsアプリはAppUserModelIDで起動するため、ホストプロセスのURL等は取得しない。
                        // Windows 10版「切り取り＆スケッチ」はタイトルやコマンドラインにファイル名を出さないため、
                        // 実機で確認したWindowsの「最近使った項目」から最新の画像ファイルを取得する。
                        if (WindowsApplicationSupport.IsScreenSketchWindow(
                                process.ProcessName,
                                titleBuilder.ToString()))
                        {
                            filePath = RecentDocumentCapturer.GetMostRecentImagePath(process.ProcessName);
                        }
                        // ただしNotepad等、実行ファイルを直接起動して復元できるアプリは対象外とし、
                        // 下の一般アプリ分岐でファイルパス取得を試みる。
                    }
                    else if (AllBrowsers.Contains(process.ProcessName))
                    {
                        if (browserCaptures.TryGetValue(hWnd, out var browserCapture))
                        {
                            filePath = browserCapture.Url;
                            chromeProfileDir = browserCapture.ProfileDirectory;
                            chromeProfileName = browserCapture.AccountName;
                            chromeLoginEmail = browserCapture.LoginEmail;
                            chromeLoginState = browserCapture.LoginState;
                            if (browserCapture.ProfileExpected && string.IsNullOrWhiteSpace(chromeProfileDir))
                            {
                                ExecutionLogger.Warn(
                                    $"Standard browser profile unresolved hwnd=0x{hWnd.ToInt64():X} " +
                                    $"process={process.ProcessName} exe=\"{processPath}\" title=\"{titleBuilder}\"",
                                    "状況記録", "4", process.ProcessName);
                            }
                        }
                    }
                    else if (process.ProcessName.Equals("soffice", StringComparison.OrdinalIgnoreCase) ||
                             process.ProcessName.Equals("soffice.bin", StringComparison.OrdinalIgnoreCase))
                    {
                        // LibreOfficeは複数文書が同じプロセスを共有する。
                        // プロセス共通のコマンドラインパスを各ウィンドウへ一律に設定せず、
                        // タイトルの文書名と一致する完全パスだけを採用する。
                        string? commandLinePath = null;
                        if (commandLineCache.TryGetValue((uint)process.Id, out var loCmd))
                        {
                            commandLinePath = GetLibreOfficeDocumentPathFromCommandLine(loCmd);
                        }
                        if (string.IsNullOrEmpty(commandLinePath))
                        {
                            commandLinePath = GetLibreOfficeDocumentPath(process);
                        }

                        filePath = LibreOfficeDocumentCapturer.GetDocumentPath(
                            titleBuilder.ToString(),
                            commandLinePath);
                    }
                    else if (process.ProcessName.Equals("freecad", StringComparison.OrdinalIgnoreCase))
                    {
                        filePath = FreeCadDocumentCapturer.GetDocumentPath(titleBuilder.ToString());
                    }
                    else
                    {
                        string windowTitle = titleBuilder.ToString();
                        bool isNotepad = WindowClassifier.IsNotepadProcess(process.ProcessName);
                        bool photosEditScreenDetected = false;

                        // すべての段階について、採用されたか・候補はあったが破棄されたか・
                        // 候補すら無かったかを無条件でログへ残す。取得〜採用のどこで
                        // 値が失われたかを、特定アプリに限らず後から検証できるようにする。
                        void RecordTarget(string source, string? candidate)
                        {
                            if (string.IsNullOrWhiteSpace(candidate))
                            {
                                ExecutionLogger.Info(
                                    $"Window target attempt source={source} hwnd=0x{hWnd.ToInt64():X} " +
                                    $"process={process.ProcessName} result=empty title=\"{windowTitle}\"",
                                    "状況記録", "5", process.ProcessName);
                                return;
                            }

                            if (!string.IsNullOrWhiteSpace(filePath))
                            {
                                ExecutionLogger.Info(
                                    $"Window target attempt source={source} hwnd=0x{hWnd.ToInt64():X} " +
                                    $"process={process.ProcessName} result=discarded candidate=\"{candidate}\" " +
                                    $"alreadyAdopted=\"{filePath}\" title=\"{windowTitle}\"",
                                    "状況記録", "5", process.ProcessName);
                                return;
                            }

                            filePath = candidate;
                            ExecutionLogger.Info(
                                $"Window target captured source={source} hwnd=0x{hWnd.ToInt64():X} " +
                                $"process={process.ProcessName} target=\"{candidate}\" title=\"{windowTitle}\"",
                                "状況記録", "5", process.ProcessName);
                        }

                        // 優先1: アプリ固有API・状態情報をウィンドウと照合する。
                        RecordTarget("office-api", MicrosoftOfficeDocumentCapturer.GetDocumentPath(
                            process.ProcessName,
                            hWnd,
                            windowTitle,
                            candidateHandles.Count,
                            cancellationToken));
                        RecordTarget("onenote-api", OneNoteSectionCapturer.GetSectionPath(
                            process.ProcessName,
                            candidateHandles.Count,
                            cancellationToken));
                        RecordTarget("adobe-api", AdobeDocumentCapturer.GetActiveDocumentPath(
                            process.ProcessName,
                            windowTitle,
                            candidateHandles.Count,
                            cancellationToken));
                        RecordTarget("acrobat-api", AcrobatDocumentCapturer.GetDocumentPath(
                            process.ProcessName,
                            process.Id,
                            windowTitle,
                            candidateHandles.Count,
                            cancellationToken));
                        RecordTarget("adobe-recent", AdobeRecentDocumentCapturer.GetDocumentPath(
                            process.ProcessName,
                            windowTitle));
                        if (VisualStudioCodeActiveTabCapturer.IsSupportedProcess(process.ProcessName))
                        {
                            RecordTarget("vscode-active-tab", VisualStudioCodeActiveTabCapturer.GetActiveFilePath(
                                hWnd, process.ProcessName));
                        }
                        RecordTarget("vscode-state", VisualStudioCodeWorkspaceCapturer.GetWorkspacePath(
                            process.ProcessName,
                            processPath,
                            windowTitle));

                        // 優先2: フォトは「ファイル情報」パネルをUI Automationで開き、実パスを直接読み取る。
                        // フォトはプロセスへファイルパスを渡さないため、他の優先段階では取得できない。
                        // パネルを開くと最前面へ来てしまうため、状況抽出開始時点のZ順(候補一覧での
                        // 直前のウィンドウ)を渡し、読み取り後にその背後へ戻す。
                        if (string.IsNullOrEmpty(filePath) && WindowClassifier.IsPhotosProcess(process.ProcessName))
                        {
                            int candidateIndex = candidateHandles.IndexOf(hWnd);
                            IntPtr zOrderInsertAfter = candidateIndex > 0
                                ? candidateHandles[candidateIndex - 1]
                                : IntPtr.Zero;
                            var photosProbe = TabConsolidator.RunProbeProcess<PhotosFileInfoCapturer.ProbeResult>(
                                TabProbeWorker.ModePhotosPath, hWnd, process.ProcessName,
                                [zOrderInsertAfter.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture)],
                                "PhotosFileInfoCapturer.GetDocumentPath", "状況記録", "5");
                            RecordTarget("photos-file-info", photosProbe?.Path);

                            // 編集画面のウィンドウは、画面からは場所を読み取れない。ただし
                            // 後続の経路で取れることがあるため、ここでは覚えておくだけにし、
                            // 最後まで空欄だった場合にだけ利用者へ知らせる。
                            photosEditScreenDetected = photosProbe != null && photosProbe.IsEditScreen;
                            if (photosEditScreenDetected)
                            {
                                ExecutionLogger.Info(
                                    $"Photos edit screen detected; screen has no file location " +
                                    $"hwnd=0x{hWnd.ToInt64():X} process={process.ProcessName} title=\"{windowTitle}\"",
                                    "状況記録", "5", process.ProcessName);
                            }
                        }

                        // 見出しに実在する完全な場所が出ているアプリ（Access・EmEditor等）は、
                        // それが今開いている対象そのもの。起動時の指定は、起動後にアプリの中で
                        // 開き直すと古くなるため、見出しを先に採る（開き方で結果を変えない）。
                        string? titlePath = GetTitleFilePath(process.ProcessName, windowTitle);
                        bool titleShowsExistingPath =
                            !string.IsNullOrWhiteSpace(titlePath) &&
                            Path.IsPathRooted(titlePath) && File.Exists(titlePath);
                        if (string.IsNullOrEmpty(filePath) && titleShowsExistingPath)
                        {
                            RecordTarget("title-path", titlePath);
                        }

                        // 優先3: WMIコマンドラインから実在ファイルを抽出する。
                        // 文書一覧に答えるMS Officeアプリは、その答えだけで決める。起動時の
                        // 指定で後から埋めると、起動時に渡した文書だけが取れ、アプリの中から
                        // 開いた文書は取れないという、開き方による差が出るため使わない
                        // （2026-10-01実機：PowerPoint 3窓のうち起動時に渡した1窓だけが取れていた）。
                        // メモ帳は複数のウィンドウが1つのプロセスを共有するため、起動時の
                        // 指定はそのうち1つのウィンドウの対象しか示さない。ただし下の
                        // 「見出しのファイル名と一致したときだけ採る」確認を通れば、どの
                        // ウィンドウの対象かを取り違えずに使える（2026-09-23実機確認：
                        // 記録がオフの端末でも、この経路で場所を取れた）。
                        // Access は、開くときの確認のメッセージで止まっている間（本体の窓が操作を受け付けない）、
                        // 場所を答えない。この間だけ、起動時の指定で見分ける（2026-12-29実機：見分けられず、
                        // 位置と大きさを戻さなかった。利用者合意）。
                        bool accessIsWaiting =
                            process.ProcessName.Equals("MSACCESS", StringComparison.OrdinalIgnoreCase) &&
                            !NativeMethods.IsWindowEnabled(hWnd);
                        if (string.IsNullOrEmpty(filePath) && !accessIsWaiting &&
                            MicrosoftOfficeDocumentCapturer.IsSupportedProcess(process.ProcessName))
                        {
                            ExecutionLogger.Info(
                                $"Window target attempt source=command-line hwnd=0x{hWnd.ToInt64():X} " +
                                $"process={process.ProcessName} result=skipped-app-answers-document-list title=\"{windowTitle}\"",
                                "状況記録", "5", process.ProcessName);
                        }
                        else if (string.IsNullOrEmpty(filePath) &&
                            commandLineCache.TryGetValue((uint)process.Id, out var cmdLine))
                        {
                            string? commandLineTarget = CommandLineParser.ExtractFilePath(
                                cmdLine, processPath, "状況記録", "5", process.ProcessName);
                            string commandLineFileName = Path.GetFileName(commandLineTarget ?? string.Empty);
                            bool processHasMultipleWindows =
                                candidateWindowCountByProcessId.TryGetValue((uint)process.Id, out int windowCountForProcess) &&
                                windowCountForProcess > 1;
                            bool titleMatchesCommandLine =
                                !string.IsNullOrWhiteSpace(commandLineFileName) &&
                                WindowClassifier.TitleContainsFileName(windowTitle, commandLineFileName);
                            // メモ帳は1つのプロセスを開いたウィンドウ全体で使い回し、
                            // 起動後にタブを開き直しても起動時の指定は変わらない。
                            // ウィンドウが1つだけでも、見出しと一致しない指定は採らない。
                            // ペイントは、拡張子を隠す設定だとタイトルに拡張子を出さない。窓が1つだけなら、
                            // 起動時の指定と名前が同じことを確かめて採る。
                            if (!titleMatchesCommandLine && !processHasMultipleWindows &&
                                WindowClassifier.IsPaintProcess(process.ProcessName))
                            {
                                titleMatchesCommandLine =
                                    WindowClassifier.TitleIsFileNameWithoutExtension(windowTitle, commandLineFileName);
                            }
                            bool commandLineAccepted = titleMatchesCommandLine ||
                                (!isWindowsApp && !processHasMultipleWindows && !isNotepad);

                            if (!commandLineAccepted && !string.IsNullOrWhiteSpace(commandLineTarget))
                            {
                                ExecutionLogger.Warn(
                                    $"Command-line target rejected hwnd=0x{hWnd.ToInt64():X} " +
                                    $"process={process.ProcessName} target=\"{commandLineTarget}\" title=\"{windowTitle}\" " +
                                    $"multipleWindows={processHasMultipleWindows}",
                                    "状況記録", "5", process.ProcessName);
                            }

                            RecordTarget("command-line", commandLineAccepted ? commandLineTarget : null);
                        }
                        else if (string.IsNullOrEmpty(filePath))
                        {
                            ExecutionLogger.Info(
                                $"Window target attempt source=command-line hwnd=0x{hWnd.ToInt64():X} " +
                                $"process={process.ProcessName} result=no-cached-command-line title=\"{windowTitle}\"",
                                "状況記録", "5", process.ProcessName);
                        }

                        // 優先4: 見出しのファイル名と、Windowsやアプリ側に残っている
                        // 開いた記録とを順に突き合わせる。どの経路も「ファイル名が
                        // 見出しに含まれ、実在し、候補が1つに決まる」ときだけ採る。
                        foreach (var (source, resolve) in
                                 EnumerateTitleMatchSources(process.ProcessName, windowTitle, logDiagnostics: true))
                        {
                            if (!string.IsNullOrEmpty(filePath))
                                break;

                            RecordTarget(source, resolve());
                        }

                        // 優先5: タイトルから実在パスを補助取得する。見出しに場所ごと出る
                        // アプリ（EmEditor等）だけが対象で、ファイル名だけの見出しや
                        // 「無題-1」のような未保存の名前は場所につながらないため採らない
                        // （2026-09-24実機：「無題-1」をファイルとして記録し、再現で開けなかった）。
                        if (string.IsNullOrEmpty(filePath))
                        {
                            if (string.IsNullOrWhiteSpace(titlePath))
                            {
                                RecordTarget("title-path", titlePath);
                            }
                            else
                            {
                                ExecutionLogger.Info(
                                    $"Window target attempt source=title-path hwnd=0x{hWnd.ToInt64():X} " +
                                    $"process={process.ProcessName} result=skipped-not-an-existing-path " +
                                    $"candidate=\"{titlePath}\" title=\"{windowTitle}\"",
                                    "状況記録", "5", process.ProcessName);
                            }
                        }

                        // どの経路でも場所が取れなかったフォトの編集画面は、黙って空欄で
                        // 記録せず、理由を添えて利用者へ知らせる。
                        if (photosEditScreenDetected && string.IsNullOrEmpty(filePath))
                        {
                            unreadableContentNotices.Add(
                                $"{process.ProcessName}：{windowTitle}（編集画面のため、開いている対象を特定できません）");
                            ExecutionLogger.Warn(
                                $"Photos edit screen; file location unavailable from every source " +
                                $"hwnd=0x{hWnd.ToInt64():X} process={process.ProcessName} title=\"{windowTitle}\"",
                                "状況記録", "5", process.ProcessName);
                        }
                    }

                    // explorerはフォルダパスが取れた場合のみ追加
                    if (isExplorer && string.IsNullOrWhiteSpace(filePath))
                    {
                        RecordCaptureFailure(
                            hWnd,
                            "エクスプローラーで開いているフォルダーの場所を取得できませんでした。",
                            processPath);
                        return true;
                    }

                    string applicationKind =
                        WindowClassifier.GetWindowsAppApplicationKind(isWindowsApp ? appUserModelId : null) ??
                        WindowClassifier.GetApplicationKind(process.ProcessName, processPath);
                    string applicationName = WindowClassifier.GetApplicationName(
                        applicationKind, process.ProcessName);

                    // 本アプリより高い権限（管理者）で動く窓は、位置の変更も閉じる指示も受け付けられない。
                    // 記録には残すが、起動のチェックを外して再現と選択を閉じるの対象外にする。
                    bool runsElevated = WindowsApplicationSupport.IsProcessMorePrivilegedThanCurrent(process.Id);
                    var capturedEntry = new ProfileEntry
                    {
                        IsActive = !runsElevated,
                        RunsElevated = runsElevated,
                        ApplicationKind = applicationKind,
                        ApplicationName = applicationName,
                        ProcessPath = AppPaths.NormalizeUserPath(processPath),
                        ProcessName = process.ProcessName,
                        LaunchKind = isWindowsApp ? LaunchKinds.WindowsApp : LaunchKinds.Executable,
                        // 新しいメモ帳は実行ファイル起動のまま、開き直すための識別名だけを残す
                        // （WindowsApplicationSupport.IsPackagedNotepad）。
                        AppUserModelId = isWindowsApp || WindowsApplicationSupport.IsPackagedNotepadId(appUserModelId)
                            ? appUserModelId
                            : null,
                        PackageFamilyName = isWindowsApp
                            ? WindowsApplicationSupport.GetPackageFamilyName(appUserModelId)
                            : null,
                        FileAssociationProgId = isWindowsApp
                            ? WindowsApplicationSupport.ResolveFileAssociationProgId(
                                appUserModelId!, filePath, "状況記録", "5", process.ProcessName)
                            : null,
                        FilePath = filePath,
                        ChromeProfileDirectory = chromeProfileDir,
                        ChromeProfileName = chromeProfileName,
                        ChromeLoginEmail = chromeLoginEmail,
                        ChromeLoginState = chromeLoginState,
                        Monitor = monitorNumber,
                        PositionMode = "none",
                        CapturedX = relX,
                        CapturedY = relY,
                        CapturedWidth = width,
                        CapturedHeight = height,
                        CapturedMonitorDeviceName = screens[monitorNumber - 1].DeviceName,
                        CapturedMonitorLeft = screens[monitorNumber - 1].Bounds.Left,
                        CapturedMonitorTop = screens[monitorNumber - 1].Bounds.Top,
                        CapturedMonitorWidth = screens[monitorNumber - 1].Bounds.Width,
                        CapturedMonitorHeight = screens[monitorNumber - 1].Bounds.Height,
                        CapturedWindowTitle = titleBuilder.ToString(),
                        CapturedWindowClassName = className,
                        ZOrder = candidateHandles.IndexOf(hWnd) + 1,
                        WindowState = windowState
                    };
                    entries.Add(capturedEntry);
                    entryHandles[capturedEntry] = hWnd;
                    capturedHandles.Add(hWnd);

                    var tabNames = CaptureTimeout.Run(
                        $"tab-inspection hwnd=0x{hWnd.ToInt64():X}",
                        () => TabConsolidator.GetTabNames(
                            hWnd, process.ProcessName, titleBuilder.ToString(), "状況記録", "5"),
                        // 画面の中身が重い窓では、タブの部品を探し終えるまで1秒を超える
                        // （2026-09-29実機：3タブのEdgeで候補が248個になり2.3秒、1秒で打ち切られて
                        // タブの知らせが出なかった。結果自体は正しかった）。ふつうの窓は数十ミリ秒で終わる。
                        TimeSpan.FromSeconds(3),
                        cancellationToken,
                        "状況記録", "5", process.ProcessName);
                    if (tabNames is { Count: <= 1 })
                    {
                        // 記録時、このウィンドウは単独で開いていた。
                        capturedEntry.TabHandling = TabHandlings.Separate;
                    }
                    else if (tabNames is { Count: > 1 })
                    {
                        string capturedWindowTitle = titleBuilder.ToString();
                        // 記録時、このウィンドウは複数のタブでまとまっていた。
                        capturedEntry.TabHandling = TabHandlings.Merged;
                        // 残りのタブまで読み取るアプリでは、タブごとに項目として記録するため、
                        // 「選択中のタブだけが入る」という知らせは当てはまらない。
                        if (!WindowClassifier.CanReadTabDetails(process.ProcessName))
                            multipleTabWindowNotices.Add(
                            $"{process.ProcessName}：{capturedWindowTitle}（{tabNames.Count}タブ）");
                        ExecutionLogger.Warn(
                            $"Multiple tabs detected during capture hwnd=0x{hWnd.ToInt64():X} " +
                            $"process={process.ProcessName} title=\"{capturedWindowTitle}\" count={tabNames.Count} " +
                            $"names=[{string.Join(", ", tabNames)}]",
                            "状況記録", "5", applicationName);

                        // 手前のタブしか見出しに出ないため、記録が1件に減って
                        // 残りのタブで開いている対象が失われる。タブを順に選び直して
                        // それぞれの対象を読み取り、タブごとに別々の項目として残す。
                        // どの項目にもタブでまとまっていた記録が付くため、再現では
                        // 記録どおり1つのウィンドウのタブへ戻る。
                        //
                        // タブを次々選び直す動きは相手のアプリしだいで負担と副作用が
                        // 大きいため、実機で確かめたアプリだけに適用する（AGENTS.md 第12章）。
                        // タブを持たない旧来のメモ帳は、タブ数が1件以下となり対象外になる。
                        if (WindowClassifier.CanReadTabDetails(process.ProcessName))
                        {
                            AddEntriesForRemainingTabs(
                                hWnd, process.ProcessName, capturedEntry, entries,
                                cancellationToken);
                        }
                    }

                    if (string.IsNullOrWhiteSpace(filePath))
                    {
                        // 今のメモ帳は、開いているファイルの場所を画面へ出さない。
                        // どの経路でも取れなかった分を黙って空欄で残すと、利用者には
                        // 記録漏れか対象なしかが区別できないため、理由を添えて知らせる。
                        // 新規作成の窓（無題）は対象が無いだけなので知らせない。
                        // 見出しにファイルらしい名前が出ている分だけを知らせる。
                        string? titleFileName = GetTitleFilePath(process.ProcessName, titleBuilder.ToString());
                        if (WindowClassifier.IsNotepadProcess(process.ProcessName) &&
                            !string.IsNullOrWhiteSpace(titleFileName) &&
                            Path.HasExtension(titleFileName))
                        {
                            unreadableContentNotices.Add(
                                $"{applicationName}：{titleBuilder}（開いているファイルの場所を特定できませんでした）");
                            ExecutionLogger.Warn(
                                $"Notepad file location unavailable from every source " +
                                $"hwnd=0x{hWnd.ToInt64():X} process={process.ProcessName} " +
                                $"title=\"{titleBuilder}\" " +
                                $"recentRecording={FileDialogHistoryCapturer.IsWindowsRecentRecordingEnabled()}",
                                "状況記録", "5", applicationName);
                        }

                        if (browserCaptures.TryGetValue(hWnd, out var emptyBrowserCapture) &&
                            emptyBrowserCapture.UrlReadTimedOut)
                        {
                            // 時間切れで読めなかった空を、アプリのみ起動の空と同じ記録にしない。
                            ExecutionLogger.Warn(
                                $"File/URL empty because the address read timed out process={process.ProcessName} " +
                                $"hwnd=0x{hWnd.ToInt64():X} title=\"{titleBuilder}\" class=\"{className}\"",
                                "状況記録", "5", applicationName);
                        }
                        else if (isWindowsApp || WindowClassifier.IsFileOrUrlOptionalProcess(process.ProcessName))
                        {
                            ExecutionLogger.Info(
                                $"File/URL empty; application-only launch supported process={process.ProcessName} " +
                                $"title=\"{titleBuilder}\" class=\"{className}\"",
                                "状況記録", "5", applicationName);
                        }
                        else
                        {
                            ExecutionLogger.Warn(
                                $"File/URL empty; 要否・対応状況の確認が必要 process={process.ProcessName} " +
                                $"title=\"{titleBuilder}\" class=\"{className}\"",
                                "状況記録", "5", applicationName);
                        }
                    }

                    ExecutionLogger.Info(
                        $"Captured window entry={entries.Count} hwnd=0x{hWnd.ToInt64():X} pid={process.Id} " +
                        $"process={process.ProcessName} exe=\"{processPath}\" " +
                        $"browserProfile=\"{chromeProfileDir}\" browserAccount=\"{chromeProfileName}\" " +
                        $"title=\"{titleBuilder}\" state={windowState} bounds={stableBounds} " +
                        $"monitor={monitorNumber} class=\"{className}\" file=\"{filePath}\" " +
                        $"elevated={runsElevated}",
                        "状況記録", "5", applicationName);

                    return true;
                }
            }, IntPtr.Zero);

            cancellationToken.ThrowIfCancellationRequested();

            entries = entries.OrderBy(entry => entry.ZOrder).ToList();

            // 全収集後にIsVisible（前面・背面）を判定する。
            // 自分よりZ順が上のウィンドウ群に完全に覆われた場合だけ背面とする。
            for (int i = 0; i < entries.Count; i++)
            {
                var target = entries[i];
                if (target.WindowState == "Minimized")
                {

                    cancellationToken.ThrowIfCancellationRequested();
                    target.IsVisible = false;
                    continue;
                }

                var targetRect = GetCapturedDesktopBounds(target);

                var coverers = entries.Where(e => e.ZOrder < target.ZOrder
                    && e.WindowState != "Minimized").ToList();

                var isFullyCovered = IsFullyCovered(targetRect, coverers);
                target.IsVisible = !isFullyCovered;

                if (isFullyCovered)
                {
                    var targetDescription = string.IsNullOrWhiteSpace(target.FilePath)
                        ? target.ProcessName
                        : $"{target.ProcessName} ({target.FilePath})";
                    var covererDescriptions = string.Join(", ", coverers
                        .Where(coverer => GetCapturedDesktopBounds(coverer).IntersectsWith(targetRect))
                        .Select(coverer => $"Z{coverer.ZOrder} {coverer.ProcessName}"));
                    fullyCoveredWindowNotices.Add(
                        $"背面: Z{target.ZOrder} {targetDescription} / 手前: {covererDescriptions}");
                    ExecutionLogger.Warn(
                        $"Capture fully covered window: back Z{target.ZOrder} {targetDescription}, " +
                        $"front windows={covererDescriptions}",
                        "状況記録", "6", target.ProcessName);
                }
            }

            // Detect multiple windows for the same application and target without removing captured windows.
            foreach (var group in entries
                .Where(entry => !string.IsNullOrWhiteSpace(entry.FilePath))
                .GroupBy(GetSameApplicationTargetKey, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1))
            {
                var first = group.First();
                var zOrders = string.Join(", ", group.Select(entry => $"Z{entry.ZOrder}"));
                sameApplicationTargetNotices.Add(
                    $"{first.ProcessName}：同じアプリで同じ対象を{group.Count()}件記録しています（{zOrders}）。\n{first.FilePath}");
                ExecutionLogger.Warn(
                    $"Capture same application target: {first.ProcessName}, " +
                    $"count={group.Count()}, target={first.FilePath}",
                    "状況記録", "6", first.ProcessName);
            }
            if (candidateHandles.Count != entries.Count)
            {
                ExecutionLogger.Warn(
                    $"Capture window count mismatch targetWindows={candidateHandles.Count} " +
                    $"capturedEntries={entries.Count} difference={candidateHandles.Count - entries.Count}",
                    "状況記録", "6");

                foreach (var missingHandle in candidateHandles.Where(handle => !capturedHandles.Contains(handle)))
                {
                    if (!captureFailures.ContainsKey(missingHandle))
                    {
                        string reason = NativeMethods.IsWindow(missingHandle)
                            ? "抽出処理中に対象ウィンドウを再確認できませんでした。"
                            : "抽出中にウィンドウが閉じられました。";
                        RecordCaptureFailure(missingHandle, reason);
                    }

                    NativeMethods.GetWindowThreadProcessId(missingHandle, out uint missingProcessId);
                    int missingTitleLength = NativeMethods.GetWindowTextLength(missingHandle);
                    var missingTitle = new StringBuilder(missingTitleLength + 1);
                    if (missingTitleLength > 0)
                        NativeMethods.GetWindowText(missingHandle, missingTitle, missingTitle.Capacity);
                    candidateSnapshots.TryGetValue(missingHandle, out var missingSnapshot);

                    ExecutionLogger.Warn(
                        $"Capture target not added hwnd=0x{missingHandle.ToInt64():X} " +
                        $"pid={missingProcessId} title={missingTitle}",
                        "状況記録", "6", missingSnapshot?.ProcessName);
                }
            }

            ExecutionLogger.Info(
                $"CaptureCurrentWindows completed targetWindows={candidateHandles.Count} capturedEntries={entries.Count}",
                "状況記録", "6");
            return new CaptureResult(
                entries,
                candidateHandles.Count,
                multipleTabWindowNotices,
                sameApplicationTargetNotices,
                fullyCoveredWindowNotices,
                unreadableContentNotices,
                entryHandles,
                candidateHandles
                    .Where(captureFailures.ContainsKey)
                    .Select(handle => captureFailures[handle])
                    .ToList(),
                browserCaptures
                    .Where(capture => capture.Value.UrlReadTimedOut)
                    .Select(capture => capture.Key)
                    .ToHashSet());
        }

        /// <summary>
        /// 見出しのファイル名を手がかりに場所を探す経路を、当てる順に並べて返す。
        /// ウィンドウ本体の記録とタブごとの記録で同じ順番を使い、経路の食い違いを残さない。
        ///
        /// 前の2つはアプリの操作そのものに紐づく控えで、後の2つはWindows全体の
        /// 「最近使った項目」。後者は利用者設定でオフにでき、その場合は空になる。
        /// </summary>
        private static IEnumerable<(string Source, Func<string?> Resolve)> EnumerateTitleMatchSources(
            string processName, string windowTitle, bool logDiagnostics)
        {
            yield return ("notepad-open-file",
                () => NotepadOpenFileCapturer.GetDocumentPath(processName, windowTitle, targetApp: processName));
            yield return ("notepad-recent-files",
                () => NotepadSessionCapturer.GetDocumentPath(processName, windowTitle, targetApp: processName));
            yield return ("file-dialog-history",
                () => FileDialogHistoryCapturer.GetDocumentPath(windowTitle, targetApp: processName));
            yield return ("recent-title-match",
                () => RecentDocumentCapturer.GetDocumentPath(
                    windowTitle, logDiagnostics: logDiagnostics, targetApp: processName));
            yield return ("recent-app-list",
                () => RecentAppListDocumentCapturer.GetDocumentPath(windowTitle, targetApp: processName));
        }

        /// <summary>
        /// 1つのウィンドウが複数のタブを持ち、見出しには手前のタブしか出ない場合に、
        /// 残りのタブで開いている対象も項目として記録へ加える。
        /// タブを選び直すことでしか他の対象を知る手段がないため、読み取り後は元のタブへ戻す
        /// （戻す処理はタブを選ぶ側で行う）。タブの仕組みを持たないウィンドウは対象外になる。
        /// </summary>
        private static void AddEntriesForRemainingTabs(
            IntPtr hWnd,
            string processName,
            ProfileEntry capturedEntry,
            List<ProfileEntry> entries,
            CancellationToken cancellationToken)
        {
            foreach (var target in ReadRemainingTabTargets(hWnd, processName, capturedEntry, cancellationToken))
            {
                var tabEntry = capturedEntry.Clone();
                tabEntry.FilePath = target.FilePath;
                tabEntry.CapturedWindowTitle = target.Title;
                entries.Add(tabEntry);
            }
        }

        /// <summary>
        /// タブを順に選び直し、代表の項目に入っていない残りのタブの対象を読み取る。
        /// 読み取ってよいアプリかどうかの判定は呼び出し側で済ませておく。
        /// </summary>
        private static List<(string Title, string FilePath)> ReadRemainingTabTargets(
            IntPtr hWnd,
            string processName,
            ProfileEntry capturedEntry,
            CancellationToken cancellationToken)
        {
            var results = new List<(string Title, string FilePath)>();

            var titles = CaptureTimeout.Run(
                $"tab-titles hwnd=0x{hWnd.ToInt64():X}",
                () => TabConsolidator.GetTitlePerTab(
                    hWnd, processName, capturedEntry.CapturedWindowTitle ?? string.Empty, "状況記録", "5"),
                CaptureTimeout.Default,
                cancellationToken,
                "状況記録", "5", processName);

            if (titles is not { Count: > 1 })
                return results;

            var adoptedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(capturedEntry.FilePath))
                adoptedPaths.Add(capturedEntry.FilePath);

            foreach (string title in titles)
            {
                // タブ側も、ウィンドウ本体と同じ順番で経路を当てる。
                string? tabPath = ExtractExistingPathFromTitle(title);
                if (string.IsNullOrWhiteSpace(tabPath))
                {
                    foreach (var (_, resolve) in
                             EnumerateTitleMatchSources(processName, title, logDiagnostics: false))
                    {
                        tabPath = resolve();
                        if (!string.IsNullOrWhiteSpace(tabPath))
                            break;
                    }
                }

                if (string.IsNullOrWhiteSpace(tabPath) || !adoptedPaths.Add(tabPath))
                {
                    ExecutionLogger.Info(
                        $"Tab target attempt hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                        $"title=\"{title}\" result={(string.IsNullOrWhiteSpace(tabPath) ? "empty" : "already-adopted")}",
                        "状況記録", "5", processName);
                    continue;
                }

                results.Add((title, tabPath));

                ExecutionLogger.Info(
                    $"Tab target captured hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                    $"target=\"{tabPath}\" title=\"{title}\"",
                    "状況記録", "5", processName);
            }

            return results;
        }

        /// <summary>
        /// ウィンドウ見出しに実在するファイルのフルパスがそのまま入っている場合に取り出す。
        /// 見出しへパスを出すアプリでは「最近使った項目」の照合より確実なため先に試す。
        /// </summary>
        private static string? ExtractExistingPathFromTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
                return null;

            foreach (string candidate in EnumerateTitlePathCandidates(title))
            {
                try
                {
                    if (Path.IsPathRooted(candidate) && File.Exists(candidate))
                        return candidate;
                }
                catch
                {
                    // パスとして扱えない見出しは候補から外すだけでよい。
                }
            }

            return null;
        }

        private static IEnumerable<string> EnumerateTitlePathCandidates(string title)
        {
            string trimmed = title.Trim();
            yield return trimmed;

            // 「パス - アプリ名」のように、後ろへアプリ名が付く見出しを順に切り詰める。
            int separator = trimmed.LastIndexOf(" - ", StringComparison.Ordinal);
            while (separator > 0)
            {
                yield return trimmed[..separator].Trim();
                separator = trimmed.LastIndexOf(" - ", separator - 1, StringComparison.Ordinal);
            }
        }

        private static bool IsFullyCovered(Rectangle targetRect, List<ProfileEntry> coverers) =>
            IsRectFullyCovered(targetRect, coverers.Select(GetCapturedDesktopBounds));

        /// <summary>対象の矩形が、手前にある矩形の集まりで完全に覆われているか。</summary>
        internal static bool IsRectFullyCovered(Rectangle targetRect, IEnumerable<Rectangle> covererRects)
        {
            if (targetRect.Width <= 0 || targetRect.Height <= 0) return false;

            var intersections = covererRects
                .Select(coverer => Rectangle.Intersect(targetRect, coverer))
                .Where(rect => rect.Width > 0 && rect.Height > 0)
                .ToList();
            if (intersections.Count == 0) return false;

            var xBoundaries = intersections
                .SelectMany(rect => new[] { rect.Left, rect.Right })
                .Append(targetRect.Left)
                .Append(targetRect.Right)
                .Distinct()
                .OrderBy(x => x)
                .ToArray();

            for (int i = 0; i < xBoundaries.Length - 1; i++)
            {
                int stripLeft = xBoundaries[i];
                int stripRight = xBoundaries[i + 1];
                if (stripRight <= stripLeft)
                    continue;

                int coveredTo = targetRect.Top;
                foreach (var rect in intersections
                    .Where(rect => rect.Left <= stripLeft && rect.Right >= stripRight)
                    .OrderBy(rect => rect.Top))
                {
                    if (rect.Top > coveredTo)
                        break;

                    coveredTo = Math.Max(coveredTo, rect.Bottom);
                    if (coveredTo >= targetRect.Bottom)
                        break;
                }

                if (coveredTo < targetRect.Bottom)
                    return false;
            }

            return true;
        }

        internal static string GetSameApplicationTargetKey(ProfileEntry entry)
        {
            return string.Join((char)31, new object?[]
            {
                entry.ProcessPath,
                entry.ProcessName,
                entry.LaunchKind,
                entry.AppUserModelId,
                entry.PackageFamilyName,
                entry.FileAssociationProgId,
                entry.ChromeProfileDirectory,
                entry.FilePath
            });
        }

        private static Rectangle GetCapturedDesktopBounds(ProfileEntry entry)
        {
            return new Rectangle(
                (entry.CapturedMonitorLeft ?? 0) + (entry.CapturedX ?? 0),
                (entry.CapturedMonitorTop ?? 0) + (entry.CapturedY ?? 0),
                entry.CapturedWidth ?? 0,
                entry.CapturedHeight ?? 0);
        }
    }
}
