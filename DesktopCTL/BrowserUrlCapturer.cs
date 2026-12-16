using System.Windows.Automation;

namespace DesktopCTL
{
    /// <summary>
    /// ブラウザのアドレスバーからURLを取得する。
    /// ReDesktop-masterのBrowserUrlCapturer.cs から移植・改変。
    /// Windows UI Automationを使用してアドレスバー要素を探し、URLを読み取る。
    /// </summary>
    public static class BrowserUrlCapturer
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<
            (IntPtr Handle, string ProcessName),
            Task<string?>> RestoreUrlCaptures = new();

        private static Task<string?> StartRestoreUrlCapture(
            (IntPtr Handle, string ProcessName) key,
            IntPtr hWnd,
            string processName)
        {
            var task = Task.Run(() => GetUrlCore(hWnd, processName));
            _ = task.ContinueWith(
                completed =>
                {
                    if (RestoreUrlCaptures.TryGetValue(key, out var registered) &&
                        ReferenceEquals(registered, completed))
                    {
                        RestoreUrlCaptures.TryRemove(key, out _);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return task;
        }

        /// <summary>
        /// 指定HWNDのブラウザウィンドウからURLを取得する。
        /// 取得できない場合は null を返す。
        /// </summary>
        public static string? GetUrl(IntPtr hWnd, string processName, int windowCount, CancellationToken cancellationToken = default) =>
            GetUrl(hWnd, processName, windowCount, out _, cancellationToken);

        // 読み取りの上限。低性能機の古いChromium（112）では、負荷のない状態でも
        // 1回の読み取りに約3.9秒かかり、共通の4秒では再現中の負荷で毎回打ち切られて
        // いた（2026-09-27実機：dynabook R73）。読めた窓はすぐ戻るため、延ばした分を
        // 待つのは読み取りが止まっている窓だけになる。
        internal static readonly TimeSpan UrlProbeTimeout = WaitWeights.Seconds(6, WaitWeights.UrlReadTimeout);

        // スピード重視の復元で、Step1の全画面の一括取得の間だけ使う短い上限。読み直しもしない。
        // 記録（プロフィール保存時の状況記録）には効かせないため、復元側が範囲を区切って使う
        // （2026-09-30）。
        internal static readonly TimeSpan SpeedModeUrlProbeTimeout = WaitWeights.Seconds(2, WaitWeights.UrlReadTimeout);
        private static readonly AsyncLocal<bool> SpeedModeProbeScope = new();

        internal static bool InSpeedModeProbeScope => SpeedModeProbeScope.Value;

        internal static TimeSpan CurrentUrlProbeTimeout =>
            SpeedModeProbeScope.Value ? SpeedModeUrlProbeTimeout : UrlProbeTimeout;

        internal static IDisposable EnterSpeedModeProbeScope()
        {
            SpeedModeProbeScope.Value = true;
            return new SpeedModeProbeScopeExit();
        }

        private sealed class SpeedModeProbeScopeExit : IDisposable
        {
            public void Dispose() => SpeedModeProbeScope.Value = false;
        }

        /// <summary>
        /// timedOutは、読み取りが上限までに終わらず打ち切ったときにtrueになる。
        /// 打ち切りによる空は「アドレスが無い」とは別の事実として呼び出し側へ返す。
        /// </summary>
        public static string? GetUrl(
            IntPtr hWnd,
            string processName,
            int windowCount,
            out bool timedOut,
            CancellationToken cancellationToken = default)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            TimeSpan probeTimeout = CurrentUrlProbeTimeout;
            string? url = TabConsolidator.RunProbeProcess<string>(
                TabProbeWorker.ModeUrl, hWnd, processName, null, "BrowserUrlCapturer.GetUrl", "状況記録", "4",
                probeTimeout, out timedOut);
            string result = timedOut ? "timeout" : string.IsNullOrWhiteSpace(url) ? "empty" : "read";
            ExecutionLogger.Info(
                $"Browser URL probe result hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                $"result={result} elapsedMs={stopwatch.ElapsedMilliseconds} " +
                $"timeoutMs={(int)probeTimeout.TotalMilliseconds}",
                "状況記録", "4", processName);
            return url;
        }

        private static bool UseTargetedChromiumCapture(string processName) =>
            processName.Equals("brave", StringComparison.OrdinalIgnoreCase) ||
            processName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// セッション復元のポーリング専用。1回の取得が全体待機を占有しないよう、
        /// UI AutomationとMSAAを合わせて1.5秒で打ち切る。
        /// </summary>
        public static string? GetUrlForRestore(
            IntPtr hWnd,
            string processName,
            CancellationToken cancellationToken = default)
        {
            // Firefox系は読み取り前に1.0秒待つため、750msでは必ず打ち切られURLを
            // 読めなかった（2026-09-19実機ログ：照合で中身不一致が続いた）。
            // 他のブラウザーでも、閲覧履歴に残らない対象（ローカルのファイルを開いた窓）は
            // 画面から読む手段に回るため750msを超える。実機では依頼から約0.9秒で読めて
            // いたが、その前に打ち切って中身を確認できない扱いにしていた
            // （2026-09-22実機ログ：Braveでローカルファイルを開いた窓）。
            // 読み取り自体は届いているので、全ブラウザー共通で1.5秒まで待つ。
            return GetUrlForRestore(
                hWnd, processName, TimeSpan.FromMilliseconds(1500), out _, cancellationToken);
        }

        /// <summary>
        /// 確認済みの窓の中身を照合し直すとき（Step3・Step4.1・最終確認）に使う。
        /// 1回の読み取りにかかる時間は起動後も変わらないため、上限はStep1の読み取りと
        /// 同じUrlProbeTimeoutを渡す（2026-09-27：古いChromiumで1.5秒では毎回打ち切られ、
        /// 中身の不一致として配置されなかった）。timedOutは打ち切ったときにtrueになる。
        /// </summary>
        public static string? GetUrlForComparison(
            IntPtr hWnd,
            string processName,
            out bool timedOut,
            CancellationToken cancellationToken = default)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            string? url = GetUrlForRestore(hWnd, processName, UrlProbeTimeout, out timedOut, cancellationToken);
            string result = timedOut ? "timeout" : string.IsNullOrWhiteSpace(url) ? "empty" : "read";
            ExecutionLogger.Info(
                $"Browser URL comparison read result hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                $"result={result} elapsedMs={stopwatch.ElapsedMilliseconds} " +
                $"timeoutMs={(int)UrlProbeTimeout.TotalMilliseconds}");
            return url;
        }

        private static string? GetUrlForRestore(
            IntPtr hWnd,
            string processName,
            TimeSpan timeout,
            out bool timedOut,
            CancellationToken cancellationToken)
        {
            timedOut = false;
            var key = (hWnd, processName.ToLowerInvariant());
            var captureTask = RestoreUrlCaptures.GetOrAdd(
                key,
                _ => StartRestoreUrlCapture(key, hWnd, processName));

            try
            {
                if (!captureTask.Wait(timeout, cancellationToken))
                {
                    timedOut = true;
                    return null;
                }

                RestoreUrlCaptures.TryRemove(key, out _);
                return captureTask.Result;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                RestoreUrlCaptures.TryRemove(key, out _);
                ExecutionLogger.Warn(
                    $"Restore URL capture failed process={processName} " +
                    $"hwnd=0x{hWnd.ToInt64():X}: {ex.Message}");
                return null;
            }
        }

        // 子プロセス（TabProbeWorker）から呼ばれる、タイムアウト保護なしの生の読み取り処理。
        internal static string? ProbeUrl(IntPtr hWnd, string processName) => GetUrlCore(hWnd, processName);

        private static string? GetUrlCore(IntPtr hWnd, string processName)
        {
            try
            {
                if (UseTargetedChromiumCapture(processName))
                {
                    int titleLength = NativeMethods.GetWindowTextLength(hWnd);
                    var titleBuilder = new System.Text.StringBuilder(titleLength + 1);
                    if (titleLength > 0)
                        NativeMethods.GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity);

                    string? historyUrl = ChromiumHistoryUrlCapturer.GetUrl(
                        processName,
                        titleBuilder.ToString());
                    if (!string.IsNullOrWhiteSpace(historyUrl))
                    {
                        ExecutionLogger.Info(
                            $"Browser URL captured via history process={processName}");
                        return historyUrl;
                    }
                }

                if (WindowClassifier.IsGeckoBrowserProcess(processName))
                {
                    // 他ウインドウに完全に隠れて非アクティブな状態だと、アドレス欄の
                    // 情報が読み取り時点でまだ空のことがある（2026-09-16実機ログで確認）。
                    // 読み取り前に少し待って様子を見る、検証目的の暫定対応。
                    // 0.5秒では少し足りないため1.0秒に伸ばす（2026-09-19指摘）。
                    Thread.Sleep(WaitWeights.Ms(1000, WaitWeights.GeckoAddressReadDelay));
                }

                var element = AutomationElement.FromHandle(hWnd);
                if (element == null) return null;

                string barDiagnostic = "";
                string? url = processName.ToLower() switch
                {
                    "chrome"  => GetChromiumUrl(element),
                    "msedge"  => GetChromiumUrl(element),
                    "opera"   => GetChromiumUrl(element),
                    "brave"   => GetTargetedChromiumUrl(element),
                    "vivaldi" => GetTargetedChromiumUrl(element),
                    _ when WindowClassifier.IsGeckoBrowserProcess(processName) => GetFirefoxUrl(element, out barDiagnostic),
                    _ => null
                };

                // UI Automationのアドレスバー識別名は、ブラウザー版や表示言語で変わる。
                // 取得できない場合は、対応ブラウザー共通でMSAA経由の取得も試す。
                if (string.IsNullOrWhiteSpace(url) && !UseTargetedChromiumCapture(processName))
                {
                    url = LegacyBrowserUrlCapturer.GetUrl(hWnd);
                }

                if (!string.IsNullOrEmpty(url) && IsValidUrl(NormalizeUrl(url)))
                {
                    if (UseTargetedChromiumCapture(processName))
                        ExecutionLogger.Info(
                            $"Browser URL captured via targeted UI Automation process={processName}",
                            "状況記録", "4", processName);
                    return NormalizeUrl(url);
                }

                // 2026-09-21診断強化：アドレス欄からも取れなかった場合に、欄そのものが
                // 見つからなかったのか、読めたが中身が空だったのか、形が不正で捨てたのかを
                // 区別できるようにする（Braveの1窓だけ空で記録された件）。
                ExecutionLogger.Info(
                    $"Browser URL address-bar read failed process={processName} " +
                    $"hwnd=0x{hWnd.ToInt64():X} " +
                    $"reason={(string.IsNullOrWhiteSpace(url) ? "value-empty-or-bar-not-found" : "value-not-a-url")} " +
                    $"valueLength={url?.Length ?? 0}" +
                    (barDiagnostic.Length > 0
                        ? $" {barDiagnostic} foreground={NativeMethods.GetForegroundWindow() == hWnd} " +
                          $"minimized={NativeMethods.IsIconic(hWnd)}"
                        : ""),
                    "状況記録", "4", processName);
                return null;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Browser URL capture threw process={processName} " +
                    $"hwnd=0x{hWnd.ToInt64():X}: {ex.Message}",
                    "状況記録", "4", processName);
                return null;
            }
        }

        // アドレス欄の見出しの完全一致で探していたが、実機のBraveでは「アドレス検索バー」で
        // あり、一覧の「アドレスバーと検索バー」と一字違いで当たらなかった。そのため欄が
        // 見つからず、履歴からの引き当てに頼り切りになり、履歴に題名が残らない対象
        // （画像やSVGを直接開いた窓）でファイル・URLが空のまま記録されていた
        // （2026-09-21実機確認）。見出しは版と表示言語で変わるため、完全一致の一覧では
        // 追随できない。部品の種類・部品名・見出しの部分一致で探す。
        private static string? GetTargetedChromiumUrl(AutomationElement window)
        {
            var edits = window.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));

            var names = new List<string>();
            foreach (AutomationElement edit in edits)
            {
                string name;
                string automationId;
                string className;
                try
                {
                    name = edit.Current.Name ?? string.Empty;
                    automationId = edit.Current.AutomationId ?? string.Empty;
                    className = edit.Current.ClassName ?? string.Empty;
                }
                catch
                {
                    continue;
                }

                names.Add($"{name}|{automationId}|{className}");

                if (!IsAddressBarElement(name, automationId, className))
                    continue;

                string? value = ReadUrlValue(edit);
                if (!string.IsNullOrWhiteSpace(value))
                    return value;
            }

            ExecutionLogger.Info(
                $"Browser URL address bar not usable (targeted chromium) editCount={edits.Count} " +
                $"edits=[{string.Join(" / ", names)}]",
                "状況記録", "4");
            return null;
        }

        // アドレス欄かどうかを、見出しの丸暗記でなく部品の素性で見分ける。
        private static bool IsAddressBarElement(string name, string automationId, string className) =>
            automationId.Equals("urlFieldInput", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("omnibox", StringComparison.OrdinalIgnoreCase) ||
            className.Contains("addressfield", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("アドレス", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("address", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("url", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Chromium系ブラウザの現在のアドレスバーから、カレントタブのURLだけを取得する。
        /// </summary>
        private static string? GetChromiumUrl(AutomationElement window)
        {
            var editCondition = new PropertyCondition(
                AutomationElement.ControlTypeProperty, ControlType.Edit);

            var edits = window.FindAll(TreeScope.Descendants, editCondition);

            foreach (AutomationElement edit in edits)
            {
                try
                {
                    string name = edit.Current.Name ?? "";
                    string automationId = edit.Current.AutomationId ?? "";
                    string className = edit.Current.ClassName ?? "";

                    bool isAddressBar =
                        automationId.Equals("urlFieldInput", StringComparison.OrdinalIgnoreCase) ||
                        className.Contains("vivaldi-addressfield", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("アドレス", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("address", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("URL", StringComparison.OrdinalIgnoreCase);

                    if (!isAddressBar) continue;

                    string? value = ReadUrlValue(edit);
                    if (!string.IsNullOrWhiteSpace(value))
                        return value;
                }
                catch { continue; }
            }

            return null;
        }

        private static string? ReadUrlValue(AutomationElement element)
        {
            try
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object? pattern))
                {
                    string value = ((ValuePattern)pattern).Current.Value;
                    if (!string.IsNullOrWhiteSpace(value))
                        return NormalizeUrl(value);
                }
                if (element.TryGetCurrentPattern(TextPattern.Pattern, out object? textPattern))
                {
                    string value = ((TextPattern)textPattern).DocumentRange.GetText(-1);
                    if (!string.IsNullOrWhiteSpace(value))
                        return NormalizeUrl(value);
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// FirefoxのURL取得。
        /// </summary>
        private static string? GetFirefoxUrl(AutomationElement window, out string diagnostic)
        {
            var inputCondition = new OrCondition(
                new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.Edit),
                new PropertyCondition(
                    AutomationElement.ControlTypeProperty, ControlType.ComboBox));

            var inputs = window.FindAll(TreeScope.Descendants, inputCondition);

            // 2026-09-27診断強化：続けて開いた窓の一部だけアドレスが空で返り、後から読み
            // 直すと入っていた件。欄が見つからなかったのか、見つかったが空だったのかを
            // 読めなかったときのログで区別できるよう、見た入力欄の概要を残す。
            var seen = new List<string>();
            foreach (AutomationElement input in inputs)
            {
                try
                {
                    string name = input.Current.Name ?? "";
                    string automationId = input.Current.AutomationId ?? "";
                    string className = input.Current.ClassName ?? "";

                    bool isAddressBar =
                        automationId.Equals("urlbar-input", StringComparison.OrdinalIgnoreCase) ||
                        className.Contains("urlbar-input", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("アドレス", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("address", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("URL", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Search", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("検索", StringComparison.OrdinalIgnoreCase);

                    if (!isAddressBar)
                    {
                        seen.Add($"other(id={automationId})");
                        continue;
                    }

                    if (input.TryGetCurrentPattern(ValuePattern.Pattern, out object? pattern))
                    {
                        var vp = (ValuePattern)pattern;
                        string value = vp.Current.Value;
                        if (!string.IsNullOrWhiteSpace(value))
                        {
                            diagnostic = "";
                            return NormalizeUrl(value);
                        }
                        seen.Add($"bar(id={automationId},value=empty)");
                    }
                    else
                    {
                        seen.Add($"bar(id={automationId},value=no-pattern)");
                    }
                }
                catch (Exception ex)
                {
                    seen.Add($"error({ex.GetType().Name})");
                }
            }

            diagnostic = $"inputs={inputs.Count} seen=[{string.Join(",", seen)}]";
            return null;
        }

        /// <summary>
        /// URLのスキームを補完する。
        /// ローカルファイルパス（ドライブレター）→ file:/// スキームを付与。
        /// ポート番号から http / https を推定する:
        ///   - 非標準ポート（443以外）が明示されている → http://
        ///   - ポート指定なし or :443 → https://
        /// </summary>
        private static string NormalizeUrl(string url)
        {
            url = url.Trim();

            // スキームが既にある場合はそのまま
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                return url;
            }

            // ローカルファイルパス（ドライブレター）→ file:/// スキームを付与
            // Chromeは file:///C:/... を "C:/Users/..." のようにスキームなしで表示する
            if (url.Length >= 3 && char.IsLetter(url[0]) && url[1] == ':' && (url[2] == '/' || url[2] == '\\'))
            {
                return "file:///" + url;
            }

            // ホスト部分からポート番号を判定
            // 形式: "host:port/path" or "host/path" or "host"
            string hostPart = url.Split('/')[0];
            int colonIndex = hostPart.LastIndexOf(':');

            if (colonIndex >= 0)
            {
                string portStr = hostPart[(colonIndex + 1)..];
                if (int.TryParse(portStr, out int port) && port != 443)
                {
                    // 非標準ポート（443以外）が明示 → httpと推定
                    return "http://" + url;
                }
            }

            // ポート指定なし or :443 → https
            return "https://" + url;
        }

        /// <summary>
        /// URLとして妥当かの簡易チェック。
        /// 新しいタブや空白ページ、ブラウザ内部ページは除外する。
        /// </summary>
        private static bool IsValidUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;

            if (url.StartsWith("chrome://", StringComparison.OrdinalIgnoreCase)) return false;
            if (url.StartsWith("edge://", StringComparison.OrdinalIgnoreCase)) return false;
            if (url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)) return false;
            if (url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)) return false;
            if (url.Contains("newtab", StringComparison.OrdinalIgnoreCase)) return false;
            if (url.Contains("new-tab", StringComparison.OrdinalIgnoreCase)) return false;

            // アドレス欄が空の新しいタブでは、欄の値でなく欄の名札（「アドレス検索バー」等）を
            // 読み取ってしまうことがある。スキームを補った結果それらしく見えるだけの文字列を
            // 実在するURLとして記録すると、次の再現でその文字列を開こうとする
            // （2026-09-21実機：「https://アドレス検索バー」が記録された）。
            // 宛先の形になっているかをここで確かめる。
            if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed))
                return false;

            if (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps)
            {
                // ホスト名は区切りの点を含むか、localhostのいずれかとする。
                if (!parsed.Host.Contains('.') &&
                    !parsed.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
