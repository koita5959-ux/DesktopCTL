using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace DesktopCTL
{
    public sealed record ExecutionTargetFailure(
        string ApplicationName,
        string Target,
        string Reason);

    public sealed record ExecutionNotice(
        string ApplicationName,
        string Target,
        string Reason,
        int? RecordedZOrder = null,
        bool RequiresUserAction = false,
        bool IsInformation = false);

    public sealed class ProfileExecutionResult
    {
        public IReadOnlyList<ExecutionTargetFailure> TargetFailures { get; }
        public IReadOnlyList<ExecutionNotice> Notices { get; }

        public ProfileExecutionResult(IReadOnlyList<ExecutionTargetFailure> targetFailures, IReadOnlyList<ExecutionNotice>? notices = null)
        {
            TargetFailures = targetFailures;
            Notices = notices ?? Array.Empty<ExecutionNotice>();
        }
    }

    public class ProfileExecutor
    {
        private sealed record BrowserWindowComparisonSnapshot(
            uint ProcessId,
            string ProcessName,
            string ProcessPath,
            string? Url,
            ChromeProfileDetector.WindowProfileIdentity Identity);

        private readonly LastPositionService _lastPositionService;

        // Step1で起動したアプリのウインドウが1枚も現れなかったときに、中止の前に
        // 呼ぶ。渡すのはアプリの表示名。UIスレッド側（MainForm）で知らせを表示し、
        // 閉じられたら戻る。バックグラウンドスレッドから呼ぶため、呼び出し側で
        // UIスレッドへ橋渡しすること。
        public Func<IReadOnlyList<string>, Task>? NoWindowAbortHandler { get; set; }

        // 何も起動する前に、MS OfficeとLibreOfficeが同時に使われることになると分かった
        // ときに呼ぶ。継続ならtrue、中止ならfalseを返す。NoWindowAbortHandlerと同じく
        // 呼び出し側でUIスレッドへ橋渡しすること。
        public Func<Task<bool>>? OfficeSuiteCoexistenceHandler { get; set; }

        private const string PendingOpenAfterAlertNotice =
            "起動は終わりましたが、アプリ側に確認の表示が出ているため、まだ開いていない可能性があります。" +
            "確認に応答するとアプリが続きを開きますが、位置や大きさは記録どおりに整いません。";

        // ゲストの窓はChromium共通の「Guest Profile」で動くが、この名前をプロファイルの
        // 場所として指定しても、ゲストの窓が無い状態からは開かない（2026-09-29実機：
        // Edgeで起動の指示を出しても10秒以上現れなかった）。ゲスト専用の指定なら、
        // ゲストの窓が無い状態からでも開く（同日実機確認）。
        private static string GetBrowserProfileArgument(string profileDirectory) =>
            profileDirectory.Equals("Guest Profile", StringComparison.OrdinalIgnoreCase)
                ? "--guest"
                : $"--profile-directory={profileDirectory}";

        private const string RunningWithoutWindowNotice =
            "このアプリは画面に窓を出さないまま動き続けていて、起動の指示に応じなかったため、開けませんでした。" +
            "手動で開いてください。";

        // 読み直しの回数はScreenCapturer.CaptureWithRetryの3回。スピード重視は2秒×1回。
        private static string UrlReadTimedOutNotice =>
            $"ウインドウは開きましたが、表示中のアドレスを読み取れず" +
            (CurrentStartupWaitMode == RestoreMode.Speed
                ? $"（スピード重視のため{(int)BrowserUrlCapturer.SpeedModeUrlProbeTimeout.TotalSeconds}秒で時間切れ）、"
                : $"（{(int)BrowserUrlCapturer.UrlProbeTimeout.TotalSeconds}秒×3回で時間切れ）、") +
            "位置と大きさを変えずに進めました。";

        // Step3以降の照合し直しは、確認済みの窓を1回ずつ読む。
        private static readonly string ComparisonUrlReadTimedOutNotice =
            $"ウインドウは開きましたが、途中の確認で表示中のアドレスを読み取れず" +
            $"（{(int)BrowserUrlCapturer.UrlProbeTimeout.TotalSeconds}秒で時間切れ）、" +
            "位置と大きさを整えられませんでした。";

        // 開く指示を、既に動いていた同じプログラムへ渡した項目か（1本のプログラムが
        // 順に開く構造で、アラート中は指示がアプリ側に残る）。
        private static bool IsOpenHandedToRunningProgram(
            ProfileEntry entry, ReproductionProgressService reproductionProgress) =>
            !reproductionProgress.WasLaunchedWithoutRunningProcess(entry);

        // Step5の最終前面化だけをUIスレッドで実行する。実行本体はバックグラウンドで
        // 続けるが、Windowsの前面化制約により、この操作だけは画面を持つMainFormから
        // 呼び出す必要がある。
        public Func<Func<bool>, Task<bool>>? FinalZOrderHandler { get; set; }

        // 既起動プロセスの既存ウィンドウを再利用せず、差分で新しく現れたウィンドウを捕捉する。
        // LibreOffice は既存 soffice プロセスへ起動要求が渡ることがあるため、この扱いが必要。
        private static readonly HashSet<string> NewWindowPreferredProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "brave", "soffice", "soffice.bin"
        };

        private static readonly HashSet<string> InvisibleWindowAllowedProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "ms-teams", "Teams", "soffice", "soffice.bin"
        };

        private static readonly TimeSpan EntryLaunchTimeout = WaitWeights.Seconds(5, WaitWeights.EntryLaunchTimeout);
        /// <summary>1件ずつ起動する対象で、窓が出る・内容が入るのを待つ上限と確認の間隔。</summary>
        private static readonly TimeSpan SingleLaunchWaitLimit = WaitWeights.Seconds(10, WaitWeights.LaunchObservationLimit);
        private static readonly TimeSpan SpeedModeLaunchObservationLimit = WaitWeights.Seconds(5, WaitWeights.LaunchObservationLimit);
        private static readonly TimeSpan SingleLaunchPollInterval = TimeSpan.FromMilliseconds(200);
        private static readonly TimeSpan LaunchedWindowContentWaitLimit = WaitWeights.Seconds(3, WaitWeights.LaunchedWindowContentWait);
        private const int Step2MaxPasses = 50;
        // 進展のないパスがこの回数に達したら、残りが同じウィンドウのタブへまとまって
        // いないかを確かめる。起動の遅いアプリが単に遅れているだけの段階では確かめない。
        private const int Step2TabMergeCheckPass = 5;

        // Step1のウインドウ確認で、1回目に見つからなかった対象へ与える
        // 再取得1回分だけの待ち時間（2026-09-09指示）。
        // 起動命令を完全同時（0ミリ秒差）で投げると、その瞬間にPCへ負荷が集中し、
        // 本来正常に取得できたはずの対象まで巻き込んで取得不能になる恐れがある
        // （2026-09-09合意）。命令の発行だけをこの間隔で
        // ずらす。
        private const int Step1LaunchStaggerMs = 10;
        // 実機テストで短い工程も再現中ダイアログから識別できるよう、表示を切り替えた直後に
        // 最低限確保する時間。処理の成立待ちではなく、観測用の表示保証だけに使う。
        private const int StepDisplayMinimumDurationMs = 100;
        private const int Step1LaunchCompletionPollIntervalMs = 100;

        public ProfileExecutor(LastPositionService lastPositionService)
        {
            _lastPositionService = lastPositionService;
        }

        private static void ThrowIfCancellationRequested(CancellationToken cancellationToken, string context)
        {
            if (!cancellationToken.IsCancellationRequested)
                return;

            // 中断がどこで受け止められたかを残す。中断してから実際に処理が止まるまでの
            // 間に何をしていたかを、後から追えるようにする（2026-09-18指摘）。
            ExecutionLogger.Warn($"Execution cancellation accepted context={context}");
            throw new OperationCanceledException($"Execution cancelled context={context}", cancellationToken);
        }

        private static string DescribeEntry(ProfileEntry entry)
        {
            return $"process={entry.ProcessName} exe=\"{entry.ProcessPath}\" " +
                   $"browserProfile=\"{entry.ChromeProfileDirectory}\" browserAccount=\"{entry.ChromeProfileName}\" " +
                   $"mode={entry.PositionMode} monitor={entry.Monitor} " +
                   $"title=\"{entry.CapturedWindowTitle}\" file=\"{entry.FilePath}\" " +
                   $"launch={entry.LaunchKind} appId=\"{entry.AppUserModelId}\"";
        }

        /// <summary>
        /// Windowsアプリの起動APIは、OS側の応答待ちで戻らなくなることがある。
        /// 呼び出し自体は中断できないため、待機だけを上限で切り上げ、遅れて終了した
        /// 呼び出しは再現処理の結果へ反映しない。
        /// </summary>
        // 1件の起動処理（Windowsアプリのアクティブ化・通常プロセスの起動命令発行の
        // どちらも）を別スレッドで実行し、一定時間内に戻ってこなければ中止判定と
        // 後続の対象への進行を優先する。実行中のOS呼び出し自体はキャンセル不可能
        // なため、固まったスレッドはそのまま残り続けるが、これによって中止操作や
        // 他の対象の処理がその1件に道連れで止まることを防ぐ（2026-09-11実機で、
        // 同一Chromeプロファイルへの連続起動命令中にProcess.Startが応答を返さなく
        // なり、中止ボタンも一切反応しなくなる固まりが発生したための対応）。
        private static T RunEntryLaunchWithTimeout<T>(
            string operation,
            ProfileEntry entry,
            Func<T> action,
            CancellationToken cancellationToken)
        {
            Task<T> task = Task.Run(action);
            Task timeoutTask = Task.Delay(EntryLaunchTimeout, cancellationToken);
            Task completedTask = Task.WhenAny(task, timeoutTask).GetAwaiter().GetResult();

            if (completedTask == task)
                return task.GetAwaiter().GetResult();

            cancellationToken.ThrowIfCancellationRequested();

            _ = task.ContinueWith(
                completed =>
                {
                    string result = completed.IsFaulted
                        ? $"failed error={completed.Exception?.GetBaseException().Message}"
                        : "completed";
                    ExecutionLogger.Warn(
                        $"Entry launch completed after timeout operation={operation} " +
                        $"result={result} {DescribeEntry(entry)}");
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            throw new TimeoutException(
                $"起動処理（{operation}）が{EntryLaunchTimeout.TotalSeconds:0}秒以内に完了しませんでした。 " +
                $"対象: {WindowClassifier.GetDisplayApplicationName(entry)}");
        }
        private static string ResolveBrowserPdfLaunchTarget(string target)
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) ||
                !uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetExtension(uri.AbsolutePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
                !System.Net.IPAddress.TryParse(uri.Host, out var address) ||
                !IsPrivateNetworkAddress(address))
            {
                return target;
            }

            string relativePath = Uri.UnescapeDataString(uri.AbsolutePath)
                .TrimStart('/')
                .Replace('/', Path.DirectorySeparatorChar);
            string uncPath = $@"\\{uri.Host}\{relativePath}";
            if (!File.Exists(uncPath))
                return target;

            string fileUri = new Uri(uncPath).AbsoluteUri;
            ExecutionLogger.Info(
                $"Browser PDF launch target resolved through existing network file " +
                $"source=\"{target}\" resolved=\"{fileUri}\"");
            return fileUri;
        }

        private static bool IsPrivateNetworkAddress(System.Net.IPAddress address)
        {
            if (System.Net.IPAddress.IsLoopback(address))
                return true;

            byte[] bytes = address.GetAddressBytes();
            if (bytes.Length != 4)
                return false;

            return bytes[0] == 10 ||
                   (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) ||
                   (bytes[0] == 192 && bytes[1] == 168);
        }

        private static bool ShouldPreferNewWindow(ProfileEntry entry)
        {
            bool hasTarget = !string.IsNullOrWhiteSpace(entry.FilePath);
            return NewWindowPreferredProcesses.Contains(entry.ProcessName, StringComparer.OrdinalIgnoreCase) ||
                   (hasTarget && WindowClassifier.IsFileOrUrlOptionalProcess(entry.ProcessName)) ||
                   entry.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);
        }

        private static string? GetPrimaryTarget(ProfileEntry entry)
        {
            // Copilotはスタートメニューから起動するアプリであり、記録時に
            // Edge由来のURLが入っていても、URLを再現対象として扱わない。
            if (string.Equals(
                    entry.AppUserModelId,
                    "Microsoft.Copilot_8wekyb3d8bbwe!App",
                    StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return entry.FilePath;
        }

        private static bool UrlsMatch(string actual, string expected)
        {
            static string Normalize(string value)
            {
                value = RemoveLeadingWww(value.Trim());
                // クエリ文字列が空の「?」だけの末尾は、「?」なしと同じURLとして扱う。
                string TrimEmptyTrailingQuery(string url) =>
                    url.EndsWith("?", StringComparison.Ordinal) ? url[..^1] : url;

                if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
                    !(uri.Host.Equals("google.com", StringComparison.OrdinalIgnoreCase) ||
                      uri.Host.EndsWith(".google.com", StringComparison.OrdinalIgnoreCase)))
                    return TrimEmptyTrailingQuery(value).TrimEnd('/');

                var builder = new UriBuilder(uri);
                builder.Query = string.Join("&", uri.Query.TrimStart('?')
                    .Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Where(part => !Uri.UnescapeDataString(part.Split('=', 2)[0])
                        .Equals("zx", StringComparison.OrdinalIgnoreCase)));
                return TrimEmptyTrailingQuery(builder.Uri.AbsoluteUri).TrimEnd('/');
            }

            return Normalize(actual).Equals(Normalize(expected), StringComparison.OrdinalIgnoreCase);
        }

        // 先頭の「www.」の有無は同じページとして扱う。アドレス欄から読むと
        // 「www.」を省いて表示するブラウザーがあり、同じページでも一致しなかった
        // （2026-09-27実機：Braveの1窓が履歴でなくアドレス欄から読まれ！になった）。
        private static string RemoveLeadingWww(string value)
        {
            int schemeEnd = value.IndexOf("://", StringComparison.Ordinal);
            return schemeEnd >= 0 &&
                   string.Compare(value, schemeEnd + 3, "www.", 0, 4, StringComparison.OrdinalIgnoreCase) == 0
                ? value.Remove(schemeEnd + 3, 4)
                : value;
        }

        /// <summary>
        /// 記録したアドレスと表示中のアドレスの違いの段階（2026-10-01利用者判断）。
        /// 開いた後にサイト側がアドレスへ指定を付け足すことがあり、利用者には同じページに
        /// 見えるのに完全一致だけで照らすと別物になっていた（2026-10-01実機：Edgeの
        /// ダウンロードページが、起動したての最初のページとして開くと「&amp;ch=1」を付け足した）。
        /// </summary>
        private enum UrlMatchLevel
        {
            /// <summary>1：完全に同じ。</summary>
            Exact = 1,
            /// <summary>2：サイトとページの場所が同じで、記録の指定が同じ値のまま全部残り、付け足されただけ。</summary>
            Appended = 2,
            /// <summary>3：それ以外。</summary>
            Different = 3
        }

        private static UrlMatchLevel ClassifyUrlMatch(string actual, string expected)
        {
            if (UrlsMatch(actual, expected))
                return UrlMatchLevel.Exact;
            return IsAppendedUrl(actual, expected) ? UrlMatchLevel.Appended : UrlMatchLevel.Different;
        }

        // 「？」以降を丸ごと無視すると、検索語や動画の指定が違う別のページまで同じと
        // 見なすため、記録にあった指定が1つでも消えたり値が変わったりしたら2にしない。
        // 指定の並び順は問わない。
        private static bool IsAppendedUrl(string actual, string expected)
        {
            static Uri? Parse(string value) =>
                Uri.TryCreate(RemoveLeadingWww(value.Trim()), UriKind.Absolute, out var uri) ? uri : null;
            static List<string> SplitQuery(string query) =>
                query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).ToList();

            var actualUri = Parse(actual);
            var expectedUri = Parse(expected);
            if (actualUri == null || expectedUri == null)
                return false;
            if (!actualUri.Scheme.Equals(expectedUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
                !actualUri.Host.Equals(expectedUri.Host, StringComparison.OrdinalIgnoreCase) ||
                actualUri.Port != expectedUri.Port ||
                !actualUri.AbsolutePath.TrimEnd('/').Equals(
                    expectedUri.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                return false;
            if (expectedUri.Fragment.Length > 1 &&
                !actualUri.Fragment.Equals(expectedUri.Fragment, StringComparison.Ordinal))
                return false;

            var remaining = SplitQuery(actualUri.Query);
            foreach (var part in SplitQuery(expectedUri.Query))
            {
                int index = remaining.FindIndex(candidate =>
                    candidate.Equals(part, StringComparison.OrdinalIgnoreCase));
                if (index < 0)
                    return false;
                remaining.RemoveAt(index);
            }
            return true;
        }

        /// <summary>
        /// 復元の実行中だけ使う、アドレスの違いの控え。本アプリが起動して現れた窓と、
        /// 項目ごとに最後に見た違いの段階を残す。「選択を閉じる」では使わない（null）ため、
        /// 閉じる側は2までしか受け入れない。
        /// </summary>
        private sealed class UrlDifferenceTracker
        {
            private readonly object _lock = new();
            private readonly Dictionary<ProfileEntry, IntPtr> _launchedWindows = new();
            private readonly Dictionary<ProfileEntry, (UrlMatchLevel Level, string Url)> _differences = new();

            public void RecordLaunchedWindow(ProfileEntry entry, IntPtr hWnd)
            {
                lock (_lock)
                    _launchedWindows[entry] = hWnd;
            }

            public bool IsLaunchedWindow(ProfileEntry entry, IntPtr hWnd)
            {
                lock (_lock)
                    return hWnd != IntPtr.Zero &&
                           _launchedWindows.TryGetValue(entry, out var launched) && launched == hWnd;
            }

            // 最後に確かめた段階を残す。最終結果は最終確認（Step5）で読んだ段階で決まる。
            public void Note(ProfileEntry entry, UrlMatchLevel level, string url)
            {
                lock (_lock)
                    _differences[entry] = (level, url);
                if (level != UrlMatchLevel.Exact)
                    ExecutionLogger.Info(
                        $"Browser URL accepted with difference level={(int)level} {DescribeEntry(entry)} actualUrl=\"{url}\"");
            }

            public bool TryGet(ProfileEntry entry, out UrlMatchLevel level, out string url)
            {
                lock (_lock)
                {
                    bool found = _differences.TryGetValue(entry, out var noted);
                    (level, url) = found ? noted : (UrlMatchLevel.Exact, string.Empty);
                    return found;
                }
            }
        }

        private static UrlDifferenceTracker? _restoreUrlDifferences;

        /// <summary>
        /// 他の窓に完全に覆われた窓は、アドレス欄を外に見せないことがある（2026-10-01実機：
        /// Waterfoxが2枚目の窓を1枚目とまったく同じ位置・大きさで開き、覆われた1枚目だけ
        /// アドレス欄が見つからなかった）。アドレスが空で返った窓が今の画面で完全に覆われて
        /// いれば、入力の対象を移さずに重なり順だけ一番上へ出してから1回読み直す。
        /// 復元中にIDを持っている窓にだけ使う。重なり順は最後の工程で記録どおりに積み直す。
        /// </summary>
        private static string? ReadUrlAfterUncovering(ProfileEntry entry, IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd) ||
                !WindowHelper.IsFullyCoveredByWindowsAbove(hWnd))
                return null;

            uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE;
            bool promoted = NativeMethods.SetWindowPos(hWnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, flags);
            bool restored = NativeMethods.SetWindowPos(hWnd, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0, flags);
            string? url = BrowserUrlCapturer.GetUrlForComparison(hWnd, entry.ProcessName, out bool timedOut);
            ExecutionLogger.Info(
                $"Browser URL reread after uncovering hwnd=0x{hWnd.ToInt64():X} promoted={promoted} " +
                $"restored={restored} timedOut={timedOut} url=\"{url}\" {DescribeEntry(entry)}");
            return timedOut || string.IsNullOrWhiteSpace(url) ? null : url;
        }

        /// <summary>
        /// 窓の表示中のアドレスを、記録の窓として扱えるかを段階で決める。1と2は受け入れる。
        /// 3は復元の実行中に本アプリが起動して現れた窓に限る。前から開いていた窓は利用者の
        /// 別のページとみなす（2026-10-01利用者判断）。受け入れた違いは控えへ残す。
        /// </summary>
        private static bool AcceptsBrowserUrl(
            ProfileEntry entry,
            IntPtr hWnd,
            string currentUrl,
            string target,
            UrlMatchLevel maxLevel = UrlMatchLevel.Different)
        {
            var level = ClassifyUrlMatch(currentUrl, target);
            if (level > maxLevel)
                return false;
            var tracker = _restoreUrlDifferences;
            if (level == UrlMatchLevel.Different && tracker?.IsLaunchedWindow(entry, hWnd) != true)
                return false;
            tracker?.Note(entry, level, currentUrl);
            return true;
        }

        // 画面判定基準: Step1のウインドウ確認は、状況抽出と共通の全ウインドウ一括取得が
        // 既に読み取った結果（ProfileEntry）と、記録済みの内容を見比べるだけの判定に徹する。
        // ここでウインドウの中身を自分で読み直す取得は一切行わない（2026-09-09指摘。生の読み
        // 取りをやり直す別処理が確認ループに混ざっていたことが、遅さとフリーズしうる
        // 箇所の両方の原因だった）。Step2・Step3とは方式が異なる（是正未着手、詳細は資料側）。
        // 一括取得の結果で記録の窓と決めたブラウザーの、アドレスの違いの段階を控える。
        private static void NoteCapturedUrlDifference(ProfileEntry captured, ProfileEntry recorded)
        {
            string? target = GetPrimaryTarget(recorded);
            if (!WindowClassifier.IsBrowserProcess(recorded.ProcessName) ||
                string.IsNullOrWhiteSpace(target) ||
                string.IsNullOrWhiteSpace(captured.FilePath))
                return;
            _restoreUrlDifferences?.Note(recorded, ClassifyUrlMatch(captured.FilePath, target), captured.FilePath);
        }

        // maxLevelは、ブラウザーのアドレスの違いをどの段階まで一致とみなすか。
        // 窓の素性（前から開いていたか、本アプリが起動したか）は呼び出し側が決める。
        private static bool CapturedEntryMatchesRecordedEntry(
            ProfileEntry captured,
            ProfileEntry recorded,
            UrlMatchLevel maxLevel = UrlMatchLevel.Exact)
        {
            if (!WindowClassifier.AreEquivalentProcessNames(captured.ProcessName, recorded.ProcessName))
                return false;

            // Windowsアプリは同じ枠プロセス(ApplicationFrameHost)を共有し得るため、アプリも
            // AppUserModelIDで確かめる（2026-09-28実機：ファイルなしの電卓と付箋が互いの窓を取り違えた）。
            if (LaunchKinds.IsWindowsApp(recorded) &&
                !string.Equals(captured.AppUserModelId, recorded.AppUserModelId, StringComparison.OrdinalIgnoreCase))
                return false;

            if (WindowClassifier.IsBrowserProcess(recorded.ProcessName))
            {
                if ((!string.IsNullOrWhiteSpace(recorded.ChromeProfileDirectory) ||
                     !string.IsNullOrWhiteSpace(recorded.ChromeProfileName)) &&
                    !BrowserAccountMatches(
                        recorded,
                        captured.ChromeProfileDirectory,
                        captured.ChromeLoginEmail,
                        captured.ChromeProfileName))
                    return false;

                string? target = GetPrimaryTarget(recorded);
                // URLの無い記録（起動しただけの窓）は、URLの無い窓とだけ一致させる。
                // どの窓とも一致させると、他の記録が表示中の窓を先に取ってしまう
                // （2026-09-21実機：新しいタブの記録がPDF.js.svgの窓を取った）。
                if (string.IsNullOrWhiteSpace(target))
                    return string.IsNullOrWhiteSpace(captured.FilePath);
                return !string.IsNullOrWhiteSpace(captured.FilePath) &&
                       ClassifyUrlMatch(captured.FilePath, target) <= maxLevel;
            }

            string? nonBrowserTarget = GetPrimaryTarget(recorded);
            if (string.IsNullOrWhiteSpace(nonBrowserTarget))
            {
                // ファイルなしのLibreOfficeは、ファイルなしで種類も同じ画面とだけ一致させる。
                // 種類を見ないと、スタート画面や他の記録のファイルを開いた画面を取ってしまう
                // （2026-09-24実機：スタート画面が無題のImpressの記録に当てはまった）。
                if (WindowClassifier.IsLibreOfficeProcess(recorded.ProcessName) &&
                    WindowClassifier.GetLibreOfficeModuleName(recorded.CapturedWindowTitle) is string recordedModule)
                {
                    return string.IsNullOrWhiteSpace(captured.FilePath) &&
                        string.Equals(
                            WindowClassifier.GetLibreOfficeModuleName(captured.CapturedWindowTitle),
                            recordedModule,
                            StringComparison.OrdinalIgnoreCase);
                }
                return true;
            }
            return !string.IsNullOrWhiteSpace(captured.FilePath) &&
                   string.Equals(captured.FilePath, nonBrowserTarget, StringComparison.OrdinalIgnoreCase);
        }

        private static ProcessStartInfo CreateApplicationOnlyStartInfo(ProfileEntry entry)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = AppPaths.ExpandUserPath(entry.ProcessPath),
                UseShellExecute = false
            };

            if ((entry.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                 entry.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
                 entry.ProcessName.Equals("opera", StringComparison.OrdinalIgnoreCase) ||
                 entry.ProcessName.Equals("brave", StringComparison.OrdinalIgnoreCase) ||
                 entry.ProcessName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase)) &&
                !string.IsNullOrWhiteSpace(entry.ChromeProfileDirectory))
            {
                startInfo.ArgumentList.Add(GetBrowserProfileArgument(entry.ChromeProfileDirectory!));
            }

            return startInfo;
        }

        private static HashSet<IntPtr> GetWindowHandlesByProcessName(string processName)
        {
            var handles = new HashSet<IntPtr>();
            var processNames = GetEquivalentProcessNames(processName);

            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (!NativeMethods.IsWindow(hWnd))
                    return true;

                if (!NativeMethods.IsWindowVisible(hWnd) &&
                    !processNames.Any(InvisibleWindowAllowedProcesses.Contains))
                    return true;

                NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                try
                {
                    using var process = Process.GetProcessById((int)processId);
                    if (processNames.Contains(process.ProcessName) &&
                        IsEligibleWindow(processName, hWnd))
                    {
                        handles.Add(hWnd);
                    }
                }
                catch
                {
                }

                return true;
            }, IntPtr.Zero);

            return handles;
        }

        // Step1の起動完了判定用に、画面全体の可視ウインドウ数だけを数える。
        // 対象ごとの一致確認（記録内容との突き合わせ）は行わない、数だけの軽い確認
        // （2026-09-10合意）。
        private static int CountVisibleTopLevelWindows()
        {
            int count = 0;
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (NativeMethods.IsWindow(hWnd) && NativeMethods.IsWindowVisible(hWnd))
                    count++;
                return true;
            }, IntPtr.Zero);
            return count;
        }

        // 設定画面の「復元MODE」（考え方は_works\オプション機能.md、2026-09-30）。
        private static RestoreMode CurrentStartupWaitMode => OptionSettings.RestoreMode;

        // スピード重視では、Step1〜2で中身まで確かめた窓を、Step3とStep4の受け取りで
        // 読み直さない。窓の実在とアプリ・アカウントの確認は残し、中身は最終確認（Step5）で
        // 確かめる（2026-09-30）。
        private static bool SkipContentRecheckAtIntake => CurrentStartupWaitMode == RestoreMode.Speed;

        // スピード重視で、やり直し・探し直しの回数の上限へ掛ける重み（切り捨て、最低1回）。
        // 50→35、40→28、20→14、16→11、12→8、3→2（2026-09-30）。
        private const double SpeedModeRetryWeight = 0.7;

        // 安定重視では、やり直し・探し直しの回数の上限を1回ずつ増やす（2026-10-02利用者指定）。
        private static int ScaleRetryLimit(int limit) =>
            CurrentStartupWaitMode == RestoreMode.Speed
                ? Math.Max(1, (int)Math.Floor(limit * SpeedModeRetryWeight))
                : CurrentStartupWaitMode == RestoreMode.Stable ? limit + 1 : limit;
        private const int Step1SettleWaitPollIntervalMs = 500;

        // 打ち切り後の画面変化の確認（2026-10-03利用者指定）：どのモードでも、打ち切りの
        // 時点から0.5秒おきに画面全体を見比べ、2回続けて変化が無ければ進む。画面が動き
        // 続けても6回で進む（動画の再生などで終わらなくならないように）。
        private const int PostCapScreenQuietChecks = 2;
        private const int PostCapScreenMaxChecks = 6;

        private const string RunningProgramExtendedNotice =
            "計算待ち時間のうちに窓が出ず、プログラムは起動中だったため、" +
            "起動待ち初期値表の時間まで待ってから進めました。";

        // スピード重視で起動待ち時間一覧のアプリごとの時間へ掛ける重み（2割短縮）。
        // 一覧はMODEに関係なく効かせるため0にはしない（2026-09-30）。
        private const double SpeedModeAppWeight = 0.8;

        // アプリごとの時間へ掛ける重み。後から加える「重要アプリの指定」では、
        // 指定したアプリだけをここで1へ戻す想定（2026-09-30）。
        private static double GetAppWeight(string launchProfileKey) =>
            CurrentStartupWaitMode == RestoreMode.Speed ? SpeedModeAppWeight : 1.0;

        // Step1の画面安定待ち（1.3）の計算式（2026-10-02に作り直し。_works\待ち時間構想.md）。
        // 起動待ち時間一覧のアプリごとの値は「起動にかかる時間」として使い、出そろった後の
        // 見届けには使わない（以前は見届けに使っており、LibreOfficeで出そろった後に10秒
        // 変化のないまま待っていた）。アプリごとにまとめて起動するようになってから、
        // 2件目以降はほとんど時間がかからず、出そろうまでの時間は件数の掛け算ではなく
        // 「立ち上がり＋件数×わずか」になっている（2026-10-02実機：LibreOffice 10件は
        // 最初の窓まで約6〜12秒、残りは約2秒で出そろった）。
        private const int SettleQuietBaseMs = 2000;
        // 安定重視の見届けは3秒（2026-10-02利用者指定）。安定重視の重み1.2が掛かって3秒になる基準。
        private const int SettleQuietStableBaseMs = 2500;
        private const int SettleBrowserQuietPerWindowMs = 100;
        private const int SettleCapPerWindowMs = 200;
        private const double SettleCapSafetyFactor = 1.2;

        // 復元MODEによる倍率。スピード重視はアプリごとの重み。安定重視は待ちの重み全体に1.2を掛ける（WaitWeights）。
        private static double GetSettleModeFactor(string launchProfileKey) =>
            GetAppWeight(launchProfileKey);

        // 起動時間：最初の起動からこの時間が過ぎるまでは落ち着いたとみなさない。案内画面だけ
        // 先に出て件数がそろってしまうアプリ（2026-09-28 Illustrator）への備え。
        private static TimeSpan ComputeSettleStartupTime(string launchProfileKey) =>
            WaitWeights.Span(
                AppLaunchProfileStore.GetRequiredStableSpan(launchProfileKey) * GetSettleModeFactor(launchProfileKey),
                WaitWeights.SettleStartupTime);

        // 出そろった後の見届け：全アプリ共通の短い基準。ブラウザーは窓数×0.1秒を足す。
        private static TimeSpan ComputeSettleQuietSpan(string launchProfileKey, bool isBrowser, int windowCount) =>
            WaitWeights.Span(
                TimeSpan.FromMilliseconds(
                    ((CurrentStartupWaitMode == RestoreMode.Stable ? SettleQuietStableBaseMs : SettleQuietBaseMs) +
                     (isBrowser ? windowCount * SettleBrowserQuietPerWindowMs : 0)) *
                    GetSettleModeFactor(launchProfileKey)),
                WaitWeights.SettleQuiet);

        // 計算待ち時間（アプリごとの打ち切り）：最初の起動から（起動時間＋そのアプリの窓の数×0.2秒）
        // ×1.2×重み（2026-10-02利用者指定）。起動時間は利用者が変える一覧の値で、縮めすぎて
        // 窓が出る前に時間が来るのは、縮めすぎを見つけるための結果として扱う。復元MODEの倍率は
        // 掛けない。打ち切りは失敗の確定ではなく、画面全体の照合へ渡す。
        private static TimeSpan ComputeSettleCap(string launchProfileKey, int launchedCount)
        {
            double baseMs =
                (AppLaunchProfileStore.GetRequiredStableSpan(launchProfileKey).TotalMilliseconds +
                 launchedCount * SettleCapPerWindowMs) * SettleCapSafetyFactor;
            return WaitWeights.Span(
                TimeSpan.FromMilliseconds(baseMs),
                WaitWeights.SettleCap);
        }

        // 同じアプリ（起動待ち時間一覧の同じ枠）として一緒に待つ起動対象のまとまり。
        private sealed class SettleWaitGroup
        {
            public required string Key { get; init; }
            public required string LaunchProfileKey { get; init; }
            public required ProfileEntry Representative { get; init; }
            public required bool IsBrowser { get; init; }
            public required bool HasMergedTargets { get; init; }
            public required int LaunchedCount { get; init; }
            public required HashSet<IntPtr> BaselineHandles { get; init; }
            public required Dictionary<IntPtr, string> BaselineTitles { get; init; }
            // 待ちに入った時点から見た、そのアプリの最初の起動の時刻（待ちに入る前なら負）。
            public required TimeSpan FirstLaunchAt { get; init; }
            public required TimeSpan StartupTime { get; init; }
            public required TimeSpan Cap { get; set; }
            public string Signature { get; set; } = string.Empty;
            // 打ち切りの時点で窓が1枚も無く、起動したプログラムが動いていたため、
            // 初期値表の時間まで待ちを延ばしたか（1回だけ）。
            public bool ExtendedForRunningProgram { get; set; }
            public bool ExtendedNoticeRecorded { get; set; }
            // 打ち切り後の画面変化の確認（0.5秒おき）。2回続けて変化なしか、6回で打ち切る。
            public bool InPostCapScreenWatch { get; set; }
            public int PostCapScreenChecks { get; set; }
            public int PostCapQuietChecks { get; set; }
            public TimeSpan LastChangeAt { get; set; }
            public TimeSpan SettleSpan { get; set; }
            public int AppearedCount { get; set; }
            public bool AppearedLogged { get; set; }
            public bool Settled { get; set; }
            public bool Capped { get; set; }
            public string ProcessSnapshot { get; set; } = string.Empty;

            public bool FullyAppeared => AppearedCount >= LaunchedCount;

            // 件数ぶん揃わないまま変化が止まったときに、上限を待たず切り上げてよいか。
            // 切り上げは、複数の対象が1ウインドウへまとまり件数ぶん現れようがない
            // 場合のための逃げ道であり、対象ごとにウインドウが開くアプリへ当てると
            // 早すぎる打ち切りになる（2026-09-21実機：LibreOfficeは1本のプログラムが
            // 13件を約10秒かけて順に開くため、2件出た直後の空白で毎回切り上げ、
            // 11件が未確認のまま後続へ渡っていた）。判定はアプリ名ではなく、
            // 記録時にタブでまとまっていたか・ブラウザーかという構造で決める。
            public bool AllowPartialSettle => IsBrowser || HasMergedTargets;

            // 落ち着いたとみなすのに必要な無変化の長さ。まだ何も出ていなければnull。
            // 切り上げを許さない相手が件数ぶん揃っていない間もnullとし、揃うか
            // アプリごとの打ち切りに達するまで待つ（何も出ていないアプリと同じ扱い）。
            public TimeSpan? RequiredQuietSpan => AppearedCount <= 0
                ? null
                : FullyAppeared
                    ? SettleSpan
                    : AllowPartialSettle
                        ? TimeSpan.FromMilliseconds(Math.Max(SettleSpan.TotalMilliseconds * 2, 2000))
                        : null;
        }

        // Step1の画面安定待ち（1.3）。考え方は_works\待ち時間構想.mdを正とする。
        // 1) 揃うまで待つ: アプリごとに、起動前になかったウインドウ（または見出しが
        //    変わった既存ウインドウ）が起動件数ぶん出るまで待つ。
        // 2) 出そろった後の見届け: そのアプリのウインドウの顔ぶれと見出しが最後に
        //    変化してから共通の短い時間変化がなく、かつ最初の起動からそのアプリの
        //    起動時間が過ぎていれば落ち着いたとみなす。
        // 3) アプリごとの打ち切り: 最初の起動から計算した時間で打ち切り、画面全体の
        //    照合へ渡す（失敗の確定ではない）。以前の全体30秒の決め打ちは置き換えた。
        //    打ち切りの後に、起動中のプログラムへの延長と画面変化の確認を挟む（2026-10-03）。
        // アプリごとに別々に数え、遅いアプリ1つの時間に他のアプリを引っぱらせない。
        // 以前の「入力受付状態の待ち＋最長設定時間を時間だけで待つ」方式は、Adobe製品で
        // 起動完了の目安にならず、揃う前に照合へ進んでいたため置き換えた（2026-09-19）。
        private static async Task WaitForWindowStabilityAsync(
            IReadOnlyList<ProfileEntry> launchedEntries,
            IReadOnlyDictionary<ProfileEntry, HashSet<IntPtr>> launchBaselines,
            IReadOnlyDictionary<ProfileEntry, Dictionary<IntPtr, string>> launchBaselineTitles,
            IReadOnlyDictionary<ProfileEntry, DateTime> launchStartedAtUtc,
            ReproductionProgressService reproductionProgress,
            CancellationToken cancellationToken)
        {
            ExecutionLogger.Info(
                $"Window settle wait entered entryCount={launchedEntries.Count} mode={CurrentStartupWaitMode}");

            if (launchedEntries.Count == 0)
                return;

            var settleStartedAtUtc = DateTime.UtcNow;
            var groups = launchedEntries
                .GroupBy(GetAppGroupKey, StringComparer.OrdinalIgnoreCase)
                .Select(group =>
                {
                    // 同じアプリの2件目以降の起動前一覧には1件目の新しいウインドウが
                    // 含まれ得るため、最初に起動した対象の一覧をそのアプリの起動前とする。
                    var first = group.First();
                    string launchProfileKey = WindowClassifier.GetAppLaunchProfileKey(first);
                    int launchedCount = group.Count(entry => !TabHandlings.IsMerged(entry)) +
                                        (group.Any(TabHandlings.IsMerged) ? 1 : 0);
                    var firstLaunchUtc = group
                        .Select(entry => launchStartedAtUtc.TryGetValue(entry, out var at) ? at : settleStartedAtUtc)
                        .Min();
                    return new SettleWaitGroup
                    {
                        Key = group.Key,
                        LaunchProfileKey = launchProfileKey,
                        FirstLaunchAt = firstLaunchUtc - settleStartedAtUtc,
                        StartupTime = ComputeSettleStartupTime(launchProfileKey),
                        Cap = ComputeSettleCap(launchProfileKey, launchedCount),
                        Representative = first,
                        IsBrowser = WindowClassifier.IsBrowserProcess(first.ProcessName),
                        HasMergedTargets = group.Any(TabHandlings.IsMerged),
                        // 記録時にタブでまとまっていた対象は、対象の数だけウインドウが
                        // 現れず1つへまとまる。そのぶんを引いて、現れるはずのウインドウ数を
                        // 数える（2026-09-21：6対象で1ウインドウのため毎回未達となり、
                        // 起動待ちの学習が不要に伸びていた）。
                        LaunchedCount = launchedCount,
                        BaselineHandles = launchBaselines.TryGetValue(first, out var handles)
                            ? handles
                            : new HashSet<IntPtr>(),
                        BaselineTitles = launchBaselineTitles.TryGetValue(first, out var titles)
                            ? titles
                            : new Dictionary<IntPtr, string>()
                    };
                })
                .ToList();

            var stopwatch = Stopwatch.StartNew();
            foreach (var group in groups)
            {
                group.SettleSpan = ComputeSettleQuietSpan(group.LaunchProfileKey, group.IsBrowser, 0);
                ExecutionLogger.Info(
                    $"Window settle wait target app={group.Key} launchedCount={group.LaunchedCount} " +
                    $"baselineWindowCount={group.BaselineHandles.Count} " +
                    $"configuredSettleMs={group.SettleSpan.TotalMilliseconds} " +
                    $"startupMs={(long)group.StartupTime.TotalMilliseconds} " +
                    $"capMs={(long)group.Cap.TotalMilliseconds} " +
                    $"firstLaunchMs={(long)group.FirstLaunchAt.TotalMilliseconds} " +
                    $"allowPartialSettle={group.AllowPartialSettle}");
            }

            string outcome = "timed-out";
            string lastScreenSignature = StillnessProbe.TakeSignature();
            while (true)
            {
                ThrowIfCancellationRequested(cancellationToken, "window-settle-wait");
                var now = stopwatch.Elapsed;

                // 落ち着いたと判定したアプリも、全アプリが落ち着くまでは見続ける。
                // 起動中の案内画面だけで落ち着いたと判定した後、案内画面が消えて本体の
                // 窓がまだ出ていない状態のまま照合へ渡し、窓が見つからなかった
                // （2026-09-28実機：Illustratorが約3秒で落ち着き判定、照合時は窓0枚）。
                // 顔ぶれか見出しが変われば待ちに戻す。
                foreach (var group in groups)
                {
                    if (group.Capped)
                        continue;

                    // 調査用：起動の最中にそのアプリのプログラムがいくつ動いているかの変化を残す
                    // （本体が2つ立ち上がりかけて片方が落とされていないかを見るため。2026-10-02）。
                    string processSnapshot = DescribeAppProcesses(group.Representative);
                    if (!string.Equals(processSnapshot, group.ProcessSnapshot, StringComparison.Ordinal))
                    {
                        group.ProcessSnapshot = processSnapshot;
                        ExecutionLogger.Info(
                            $"Window settle wait app processes app={group.Key} " +
                            $"elapsedMs={(long)now.TotalMilliseconds} {processSnapshot}");
                    }

                    var current = GetWindowHandlesForEntry(group.Representative);
                    var titles = current.ToDictionary(h => h, GetCurrentWindowTitle);

                    int newWindowCount = current.Count(h => !group.BaselineHandles.Contains(h));
                    int retitledCount = current.Count(h =>
                        group.BaselineTitles.TryGetValue(h, out var baselineTitle) &&
                        !string.Equals(baselineTitle, titles[h], StringComparison.Ordinal));
                    group.AppearedCount = newWindowCount + retitledCount;

                    // 延ばした待ちの間に窓が出たものは、結果に！を付けて知らせる。
                    if (group.ExtendedForRunningProgram && !group.ExtendedNoticeRecorded &&
                        group.AppearedCount > 0)
                    {
                        group.ExtendedNoticeRecorded = true;
                        foreach (var entry in launchedEntries.Where(entry => string.Equals(
                                     GetAppGroupKey(entry), group.Key, StringComparison.OrdinalIgnoreCase)))
                            reproductionProgress.RecordNotice(entry, RunningProgramExtendedNotice);
                        ExecutionLogger.Info(
                            $"Window settle wait window appeared during running-program extension app={group.Key} " +
                            $"elapsedMs={(long)now.TotalMilliseconds} " +
                            $"sinceFirstLaunchMs={(long)(now - group.FirstLaunchAt).TotalMilliseconds}");
                    }

                    // 落ち着いたかどうかは、起動後に新しく出たウインドウの顔ぶれと見出しだけで
                    // 見る。起動前からあるウインドウは、動画再生や通知件数などで見出しが
                    // 変わり続けることがあり、含めると上限まで落ち着かない。
                    string signature = string.Join("\n", titles
                        .Where(pair => !group.BaselineHandles.Contains(pair.Key))
                        .OrderBy(pair => pair.Key.ToInt64())
                        .Select(pair => $"{pair.Key.ToInt64():X}:{pair.Value}"));
                    if (!string.Equals(signature, group.Signature, StringComparison.Ordinal))
                    {
                        group.Signature = signature;
                        group.LastChangeAt = now;

                        // どの窓を数えたかを残す。案内画面を本体の窓と取り違えていないかを
                        // 後から確かめられるようにする。
                        string windows = string.Join(", ", current
                            .Where(h => !group.BaselineHandles.Contains(h))
                            .OrderBy(h => h.ToInt64())
                            .Select(h => $"0x{h.ToInt64():X}:\"{titles[h]}\"({GetWindowClassName(h)})"));
                        ExecutionLogger.Info(
                            $"Window settle wait windows changed app={group.Key} " +
                            $"appeared={newWindowCount + retitledCount}/{group.LaunchedCount} " +
                            $"elapsedMs={(long)now.TotalMilliseconds} windows=[{windows}]");

                        if (group.Settled)
                        {
                            group.Settled = false;
                            ExecutionLogger.Info(
                                $"Window settle wait resumed after change app={group.Key} " +
                                $"appeared={newWindowCount + retitledCount}/{group.LaunchedCount} " +
                                $"elapsedMs={(long)now.TotalMilliseconds}");
                        }
                    }

                    if (group.Settled)
                        continue;

                    if (group.IsBrowser)
                        group.SettleSpan = ComputeSettleQuietSpan(group.LaunchProfileKey, true, current.Count);

                    bool appeared = group.FullyAppeared;
                    if (!appeared)
                        group.AppearedLogged = false;
                    if (appeared && !group.AppearedLogged)
                    {
                        group.AppearedLogged = true;
                        ExecutionLogger.Info(
                            $"Window settle wait appeared app={group.Key} newWindows={newWindowCount} " +
                            $"retitledWindows={retitledCount} launchedCount={group.LaunchedCount} " +
                            $"elapsedMs={(long)now.TotalMilliseconds}");
                    }

                    if (group.RequiredQuietSpan is TimeSpan quietSpan &&
                        now - group.LastChangeAt >= quietSpan &&
                        now - group.FirstLaunchAt >= group.StartupTime)
                    {
                        group.Settled = true;
                        ExecutionLogger.Info(
                            $"Window settle wait settled app={group.Key} " +
                            $"appearance={(appeared ? "full" : "partial")} " +
                            $"appeared={group.AppearedCount}/{group.LaunchedCount} " +
                            $"quietMs={quietSpan.TotalMilliseconds} " +
                            $"startupMs={(long)group.StartupTime.TotalMilliseconds} " +
                            $"sinceFirstLaunchMs={(long)(now - group.FirstLaunchAt).TotalMilliseconds} " +
                            $"lastChangeMs={(long)group.LastChangeAt.TotalMilliseconds} " +
                            $"elapsedMs={(long)now.TotalMilliseconds}");
                    }
                }

                // アプリごとの打ち切り。落ち着かないまま打ち切りに達したアプリは見るのをやめる。
                // 打ち切りは最初の起動から数えるが、出そろったアプリは見届けを待つだけなので、
                // 待ちに入ってからも打ち切りの長さだけは見届けを続ける（2026-10-02実機：待ちに
                // 入る前に起動から10秒過ぎていたペイント等が、出そろっていたのに待ちに入った
                // 瞬間に打ち切り扱いになっていた）。
                // 打ち切りに達したら、すぐには見るのをやめず、次の2つを確かめる（2026-10-03利用者指定）。
                // 1) 窓がまだ1枚も無く、今回起動したプログラムが動いているアプリは、起動の途中と
                //    みなし、初期値表のそのアプリの時間（最初の起動から）まで待ちを延ばす。窓を出さずに
                //    読み込みを続ける重いアプリ（2026-10-03実機：一覧1.0秒のスピード重視でAfter Effectsが
                //    約1.4秒で打ち切られ、起動中のまま「窓が出なかった」として全体が中止された）への備え。
                // 2) 画面全体の変化を0.5秒おきに見て、2回続けて変化が無ければ見るのをやめる（6回まで）。
                string screenSignature = StillnessProbe.TakeSignature();
                bool screenChanged = !string.Equals(screenSignature, lastScreenSignature, StringComparison.Ordinal);
                lastScreenSignature = screenSignature;
                foreach (var group in groups.Where(g => !g.Settled && !g.Capped))
                {
                    if (group.InPostCapScreenWatch)
                    {
                        group.PostCapScreenChecks++;
                        group.PostCapQuietChecks = screenChanged ? 0 : group.PostCapQuietChecks + 1;
                        if (group.PostCapQuietChecks < PostCapScreenQuietChecks &&
                            group.PostCapScreenChecks < PostCapScreenMaxChecks)
                            continue;
                        ExecutionLogger.Info(
                            $"Window settle wait post-cap screen watch ended app={group.Key} " +
                            $"reason={(group.PostCapQuietChecks >= PostCapScreenQuietChecks ? "screen-quiet" : "max-checks")} " +
                            $"checks={group.PostCapScreenChecks} elapsedMs={stopwatch.ElapsedMilliseconds}");
                    }
                    else
                    {
                        var capBase = group.FullyAppeared ? TimeSpan.Zero : group.FirstLaunchAt;
                        if (stopwatch.Elapsed - capBase < group.Cap)
                            continue;

                        if (!group.ExtendedForRunningProgram && group.AppearedCount <= 0 &&
                            reproductionProgress.WasLaunchedWithoutRunningProcess(group.Representative) &&
                            IsAppProgramRunning(group.Representative))
                        {
                            var libraryTime = AppLaunchProfileStore.GetLibraryDefaultSpan(group.LaunchProfileKey);
                            if (libraryTime > group.Cap)
                            {
                                group.ExtendedForRunningProgram = true;
                                group.Cap = libraryTime;
                                ExecutionLogger.Info(
                                    $"Window settle wait extended for running program app={group.Key} " +
                                    $"libraryMs={(long)libraryTime.TotalMilliseconds} " +
                                    $"sinceFirstLaunchMs={(long)(stopwatch.Elapsed - group.FirstLaunchAt).TotalMilliseconds} " +
                                    $"{DescribeAppProcesses(group.Representative)}");
                                continue;
                            }
                        }

                        group.InPostCapScreenWatch = true;
                        ExecutionLogger.Info(
                            $"Window settle wait post-cap screen watch start app={group.Key} " +
                            $"appeared={group.AppearedCount}/{group.LaunchedCount} elapsedMs={stopwatch.ElapsedMilliseconds}");
                        continue;
                    }

                    group.Capped = true;
                    ExecutionLogger.Warn(
                        $"Window settle wait cap reached app={group.Key} " +
                        $"appeared={group.AppearedCount}/{group.LaunchedCount} " +
                        $"sinceLastChangeMs={(long)(stopwatch.Elapsed - group.LastChangeAt).TotalMilliseconds} " +
                        $"settleMs={group.SettleSpan.TotalMilliseconds} " +
                        $"capMs={(long)group.Cap.TotalMilliseconds} " +
                        $"sinceFirstLaunchMs={(long)(stopwatch.Elapsed - group.FirstLaunchAt).TotalMilliseconds} " +
                        $"allowPartialSettle={group.AllowPartialSettle}");
                    foreach (var entry in launchedEntries.Where(entry => string.Equals(
                                 GetAppGroupKey(entry), group.Key, StringComparison.OrdinalIgnoreCase)))
                        LogWindowsAppLaunchDiagnostics(entry, "settle-cap-reached");
                }

                var pending = groups.Where(g => !g.Settled && !g.Capped).ToList();
                if (pending.Count == 0)
                {
                    outcome = groups.Any(g => g.Capped) ? "capped" : "all-settled";
                    break;
                }

                // 進行表示: まだ揃っていないアプリはそのアプリの打ち切りまでの残り、揃ったアプリは
                // 落ち着くまでの残り（見届けと起動時間の経過の遅い方）を出し、その最大を示す。
                var displayRemaining = pending
                    .Select(g =>
                    {
                        var sinceFirstLaunch = stopwatch.Elapsed - g.FirstLaunchAt;
                        var capLeft = g.Cap - (stopwatch.Elapsed - (g.FullyAppeared ? TimeSpan.Zero : g.FirstLaunchAt));
                        if (g.RequiredQuietSpan is not TimeSpan quiet)
                            return capLeft;
                        var settleLeft = new[]
                        {
                            quiet - (stopwatch.Elapsed - g.LastChangeAt),
                            g.StartupTime - sinceFirstLaunch
                        }.Max();
                        return settleLeft < capLeft ? settleLeft : capLeft;
                    })
                    .Max();
                reproductionProgress.SetStep1MeasuredWait(groups.Max(g => g.SettleSpan));
                reproductionProgress.SetStep1StabilityWaitRemaining(
                    displayRemaining > TimeSpan.Zero ? displayRemaining : TimeSpan.Zero);

                await Task.Delay(Step1SettleWaitPollIntervalMs, cancellationToken);
            }

            reproductionProgress.ClearStep1StabilityWaitRemaining();
            ExecutionLogger.Info(
                $"Window settle wait completed outcome={outcome} " +
                $"settled={groups.Count(g => g.Settled)}/{groups.Count} " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");
        }

        // 画面判定基準: 通常の実行ファイル起動アプリは何も確認せず常にtrueを返す
        // （是正未着手、詳細は資料側）。
        private static bool WindowMatchesEntryIdentity(ProfileEntry entry, IntPtr hWnd)
        {
            if (!LaunchKinds.IsWindowsApp(entry))
                return true;

            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
            using Process? process = GetProcessForWindow(hWnd);
            if (process == null)
                return false;

            return WindowsApplicationSupport.WindowMatchesAppUserModelId(
                hWnd,
                (int)processId,
                process.ProcessName,
                GetCurrentWindowTitle(hWnd),
                entry.AppUserModelId!);
        }

        private static HashSet<IntPtr> GetWindowHandlesForEntry(ProfileEntry entry)
        {
            if (!LaunchKinds.IsWindowsApp(entry))
                return GetWindowHandlesByProcessName(entry.ProcessName);

            var handles = new HashSet<IntPtr>();
            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (!NativeMethods.IsWindow(hWnd) || !NativeMethods.IsWindowVisible(hWnd))
                    return true;

                if (WindowMatchesEntryIdentity(entry, hWnd) &&
                    IsEligibleWindow(entry.ProcessName, hWnd))
                {
                    handles.Add(hWnd);
                }

                return true;
            }, IntPtr.Zero);
            return handles;
        }

        // Windowsアプリ（ストアアプリ）へ起動を頼んだときに返ったプログラムの番号。
        // 窓が出なかったとき、そのプログラムが消えたのか、窓を見えないまま持って
        // いるのかを後から確かめるために控える（2026-10-02：電卓が30秒出ず、
        // 当時のログでは区別できなかった）。
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<ProfileEntry, uint>
            ActivatedWindowsAppProcessIds = new();

        // Windowsアプリの窓が出なかったときの調査用ログ。判定や動きには使わない。
        // 返ったプログラムが動いているかと、そのプログラムの窓を見えないものも含めて
        // すべて残す。ストアアプリは枠の窓（ApplicationFrameWindow）が別のプログラムに
        // 属するため、枠の窓も見出しの有無にかかわらず残す。
        private static void LogWindowsAppLaunchDiagnostics(ProfileEntry entry, string stage)
        {
            if (string.IsNullOrWhiteSpace(entry.AppUserModelId))
                return;
            try
            {
                bool hasPid = ActivatedWindowsAppProcessIds.TryGetValue(entry, out uint pid) && pid != 0;
                string processState = "unknown";
                if (hasPid)
                {
                    try
                    {
                        using var process = Process.GetProcessById((int)pid);
                        processState = process.HasExited
                            ? $"exited name={process.ProcessName}"
                            : $"running name={process.ProcessName}";
                    }
                    catch (ArgumentException)
                    {
                        processState = "not-found";
                    }
                    catch (Exception ex)
                    {
                        processState = $"error:{ex.GetType().Name}";
                    }
                }

                var lines = new List<string>();
                NativeMethods.EnumWindows((hWnd, _) =>
                {
                    NativeMethods.GetWindowThreadProcessId(hWnd, out uint windowPid);
                    string className = GetWindowClassName(hWnd);
                    bool ownedByActivated = hasPid && windowPid == pid;
                    if (!ownedByActivated &&
                        !string.Equals(className, "ApplicationFrameWindow", StringComparison.Ordinal))
                        return true;
                    lines.Add(
                        $"0x{hWnd.ToInt64():X}:\"{GetCurrentWindowTitle(hWnd)}\"({className}) " +
                        $"pid={windowPid} activatedProcess={ownedByActivated} " +
                        $"visible={NativeMethods.IsWindowVisible(hWnd)} " +
                        $"cloaked={WindowHelper.IsCloaked(hWnd)} " +
                        $"iconic={NativeMethods.IsIconic(hWnd)} " +
                        $"owner=0x{NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER).ToInt64():X}");
                    return true;
                }, IntPtr.Zero);

                ExecutionLogger.Info(
                    $"Windows app launch diagnostics stage={stage} appId={entry.AppUserModelId} " +
                    $"activatedPid={(hasPid ? pid.ToString() : "none")} process={processState} " +
                    $"windowCount={lines.Count} windows=[{string.Join(", ", lines)}]");
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Windows app launch diagnostics failed stage={stage} appId={entry.AppUserModelId}: {ex.Message}");
            }
        }

        private static string GetCurrentWindowTitle(IntPtr hWnd)
        {
            int titleLength = NativeMethods.GetWindowTextLength(hWnd);
            var titleBuilder = new System.Text.StringBuilder(titleLength + 1);
            if (titleLength > 0)
                NativeMethods.GetWindowText(hWnd, titleBuilder, titleBuilder.Capacity);
            return titleBuilder.ToString();
        }

        private static string GetWindowClassName(IntPtr hWnd)
        {
            var classNameBuilder = new System.Text.StringBuilder(256);
            NativeMethods.GetClassName(hWnd, classNameBuilder, classNameBuilder.Capacity);
            return classNameBuilder.ToString();
        }

        /// <summary>
        /// UI Automationの WindowPattern.WindowInteractionState を問い合わせる。
        /// アプリ自身が申告する「利用者操作を受け付けられる状態か」を、固定の待機時間より
        /// 直接的な根拠として使う（10.12節）。対象がこのパターンへ対応していない場合は
        /// nullを返し、呼び出し側は既存の実在・内容確認だけで判断する。
        /// UI Automationは相手アプリの応答が悪いと呼び出し側を無期限に止め得るため
        /// （2026-09-12指摘）、共通の時間打ち切り（CaptureTimeout）でくるむ。
        /// </summary>
        private static WindowInteractionState? TryGetWindowInteractionState(IntPtr hWnd)
        {
            string? name = TabConsolidator.RunProbeProcess<string>(
                TabProbeWorker.ModeWindowInteraction, hWnd, "window-interaction", null,
                "ProfileExecutor.TryGetWindowInteractionState", null, null);
            return name != null && Enum.TryParse(name, out WindowInteractionState state) ? state : null;
        }

        // 子プロセス（TabProbeWorker）から呼ばれる、タイムアウト保護なしの生の読み取り処理。
        internal static string? ProbeWindowInteractionState(IntPtr hWnd)
        {
            try
            {
                var element = AutomationElement.FromHandle(hWnd);
                if (element == null)
                    return null;
                if (!element.TryGetCurrentPattern(WindowPattern.Pattern, out object? patternObj) ||
                    patternObj is not WindowPattern windowPattern)
                    return null;
                return windowPattern.Current.WindowInteractionState.ToString();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// hWndを所有者（GW_OWNER）とする可視ウィンドウが存在するかを判定する。
        /// アラート・確認ダイアログ等のモーダル子ウィンドウ検出に使う
        /// （アラート対応のウィンドウには触れない）。
        /// </summary>
        private static bool HasBlockingOwnedWindow(IntPtr hWnd)
        {
            bool found = false;
            NativeMethods.EnumWindows((candidate, _) =>
            {
                if (candidate != hWnd &&
                    NativeMethods.IsWindowVisible(candidate) &&
                    NativeMethods.GetWindow(candidate, NativeMethods.GW_OWNER) == hWnd)
                {
                    found = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>
        /// hWndが、利用者の応答を待つ状態でふさがれているかを判定する。
        ///
        /// 確認ダイアログが出ている間、親のウィンドウは入力を受け付けない状態になる。
        /// 一方、ヒントの吹き出しや小さなパネルは、ぶら下がる窓として現れても親を
        /// 止めない。ぶら下がる窓の有無だけで判定すると、閉じてよい窓まで応答待ちと
        /// して残してしまう（2026-09-23実機：Edgeの窓に一時的な小窓が出ていただけで
        /// 応答待ちと判断し、閉じる指示が届かなかった）。
        ///
        /// 閉じる指示そのものは通常の終了要求であり、確認ダイアログの内容を破棄しない。
        /// </summary>
        private static bool IsAwaitingUserResponse(IntPtr hWnd)
        {
            return !NativeMethods.IsWindowEnabled(hWnd);
        }

        /// <summary>
        /// 閉じる指示を送った窓が、まだ画面に残っているか。
        /// 閉じる指示で窓を隠し、通知領域に残って動き続けるアプリがある
        /// （2026-09-29実機：Teamsの窓が画面から消えたのに窓自体は残り、
        /// 閉じられなかったと判定していた）。画面から消えた窓は閉じたものとして扱う。
        /// 応答待ち（入力を受け付けない状態）の窓は、隠れていても残ったものとする。
        /// </summary>
        private static bool IsStillOpenAfterClose(IntPtr hWnd)
        {
            return NativeMethods.IsWindow(hWnd) &&
                   (NativeMethods.IsWindowVisible(hWnd) || IsAwaitingUserResponse(hWnd));
        }

        /// <summary>
        /// 開いた後の確認・自動操作追加ルーチン。
        /// 最終アラートの手前で1回だけ実施し、ループ・時間待機は行わない。
        /// 対象は、この復元処理内で確定したどのエントリにも属さない同名プロセスの
        /// ウィンドウのうち、タイトルが空／新規タブ相当で、かつアラート対応でない
        /// （モーダル子を持たず有効な）ものに限る。該当すれば1回だけ閉じる。
        /// 6.3節：セッション復元と明示起動の衝突で生じる重複ウィンドウを、起動前の
        /// 待機で避けるのではなく事後に解消するための処理。
        /// </summary>
        private static void ApplySinglePostOpenCorrection(
            List<ProfileEntry> activeEntries,
            Dictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            HashSet<ProfileEntry> runtimeSkippedEntries,
            CancellationToken cancellationToken)
        {
            ThrowIfCancellationRequested(cancellationToken, "step4-3-post-open-correction");
            ExecutionLogger.Info(
                $"Step 4.3 post-open correction start activeEntries={activeEntries.Count} " +
                $"assignedEntries={entryHandles.Count} skippedEntries={runtimeSkippedEntries.Count}");
            var confirmedHandles = new HashSet<IntPtr>(
                entryHandles.Values
                    .Select(v => v.hWnd)
                    .Where(h => h != IntPtr.Zero && NativeMethods.IsWindow(h)));

            foreach (var processGroup in activeEntries
                .Where(e => !runtimeSkippedEntries.Contains(e))
                .GroupBy(e => e.ProcessName, StringComparer.OrdinalIgnoreCase))
            {
                ThrowIfCancellationRequested(cancellationToken, "step4-3-post-open-process");
                // 重複が構造的に起こり得るのは自己回復（セッション復元）を持つ種別のみ。
                if (!WindowClassifier.IsBrowserProcess(processGroup.Key))
                    continue;

                ExecutionLogger.Info(
                    $"Step 4.3 post-open window scan start process={processGroup.Key} " +
                    $"recordCount={processGroup.Count()} confirmedHandles={confirmedHandles.Count}");
                var strayHandles = GetWindowHandlesByProcessName(processGroup.Key)
                    .Where(h => !confirmedHandles.Contains(h))
                    .ToList();
                ExecutionLogger.Info(
                    $"Step 4.3 post-open window scan result process={processGroup.Key} " +
                    $"unclaimedWindows={strayHandles.Count}");

                foreach (var stray in strayHandles)
                {
                    ThrowIfCancellationRequested(cancellationToken, "step4-3-post-open-window");
                    ExecutionLogger.Info(
                        $"Step 4.3 post-open safety comparison start process={processGroup.Key} " +
                        $"hwnd=0x{stray.ToInt64():X}");
                    bool hasBlockingOwnedWindow = HasBlockingOwnedWindow(stray);
                    bool isWindowEnabled = !hasBlockingOwnedWindow && NativeMethods.IsWindowEnabled(stray);
                    ExecutionLogger.Info(
                        $"Step 4.3 post-open safety comparison result process={processGroup.Key} " +
                        $"hwnd=0x{stray.ToInt64():X} hasBlockingOwnedWindow={hasBlockingOwnedWindow} " +
                        $"isWindowEnabled={isWindowEnabled}");
                    if (hasBlockingOwnedWindow || !isWindowEnabled)
                    {
                        ExecutionLogger.Info(
                            $"Post-open correction skipped (alert-adjacent) process={processGroup.Key} " +
                            $"hwnd=0x{stray.ToInt64():X}");
                        continue;
                    }

                    string title = GetCurrentWindowTitle(stray);
                    bool looksEmpty = string.IsNullOrWhiteSpace(title) ||
                        title.Equals("新しいタブ", StringComparison.OrdinalIgnoreCase) ||
                        title.Equals("New Tab", StringComparison.OrdinalIgnoreCase);
                    if (!looksEmpty)
                        continue;

                    ExecutionLogger.Info(
                        $"Step 4.3 post-open close command start process={processGroup.Key} " +
                        $"hwnd=0x{stray.ToInt64():X} title=\"{title}\"");
                    bool closePosted = NativeMethods.PostMessage(
                        stray, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    ExecutionLogger.Info(
                        $"Step 4.3 post-open close command result process={processGroup.Key} " +
                        $"hwnd=0x{stray.ToInt64():X} accepted={closePosted}");
                }
            }
        }
        private static Process? GetProcessForWindow(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero)
                return null;

            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
            try
            {
                return Process.GetProcessById((int)processId);
            }
            catch
            {
                return null;
            }
        }
        private static HashSet<string> GetEquivalentProcessNames(string processName)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                processName
            };

            if (WindowClassifier.IsLibreOfficeProcess(processName))
            {
                names.Add("soffice");
                names.Add("soffice.bin");
            }

            return names;
        }

        /// <summary>
        /// 選択中のタブのアドレスが記録の対象（違いが付け足しまで）かを確かめる。違えば、記録時の
        /// 見出しと名前が合うタブが1つだけあるときに限りそのタブを選び、アドレスを読み直して確かめる。
        /// </summary>
        private static bool EnsureRecordedTargetTabSelected(
            ProfileEntry entry, IntPtr hWnd, string target, List<string> tabNames,
            CancellationToken cancellationToken)
        {
            string? selectedUrl = BrowserUrlCapturer.GetUrlForComparison(hWnd, entry.ProcessName, out _);
            if (!string.IsNullOrWhiteSpace(selectedUrl) &&
                AcceptsBrowserUrl(entry, hWnd, selectedUrl, target, UrlMatchLevel.Appended))
                return true;

            // タブの名前は窓の見出しからアプリ名の部分を除いたもの。記録時の見出しが
            // 「タブの名前＋区切り＋アプリ名」になっているタブを記録の対象とみなす。
            string recordedTitle = entry.CapturedWindowTitle ?? string.Empty;
            var titleMatches = tabNames
                .Where(name => !string.IsNullOrWhiteSpace(name) &&
                               (recordedTitle.Equals(name, StringComparison.Ordinal) ||
                                recordedTitle.StartsWith(name + " ", StringComparison.Ordinal)))
                .ToList();
            ExecutionLogger.Info(
                $"Step 3 app-restored selected tab is not the recorded target selectedUrl=\"{selectedUrl}\" " +
                $"titleMatchedTabs={titleMatches.Count} {DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
            if (titleMatches.Count != 1 ||
                !TabConsolidator.SelectUniqueTabByName(
                    hWnd, entry.ProcessName, titleMatches[0], DescribeEntry(entry)))
                return false;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                ThrowIfCancellationRequested(cancellationToken, "step3-select-recorded-target-tab");
                Thread.Sleep(250);
                selectedUrl = BrowserUrlCapturer.GetUrlForComparison(hWnd, entry.ProcessName, out _);
                if (!string.IsNullOrWhiteSpace(selectedUrl) &&
                    AcceptsBrowserUrl(entry, hWnd, selectedUrl, target, UrlMatchLevel.Appended))
                {
                    ExecutionLogger.Info(
                        $"Step 3 app-restored recorded target tab selected url=\"{selectedUrl}\" " +
                        $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
                    return true;
                }
            }
            ExecutionLogger.Warn(
                $"Step 3 app-restored selected tab address did not match the record url=\"{selectedUrl}\" " +
                $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
            return false;
        }

        private const string AppRestoredTabsNotice =
            "アプリ自身の機能で、前回開いていたタブが同じウインドウに復元されています。";

        /// <summary>
        /// 未起動から開いたWebページの窓に、記録にない前回のタブが復元されていないかを
        /// タブ数で確かめ、あれば記録の対象1つだけに絞る。
        /// アプリ名では分けず、「未起動から開いた」「Webページ」「窓を他の記録と共有しない」
        /// という事実だけで対象を決める。
        ///
        /// 2026-09-21の判断：前から開いていた窓には触らない。今回の実行で開いた窓の中は、
        /// 記録の対象1つにする。この窓は今回の実行で初めて作られたもので、中にある
        /// 記録外のタブは、こちらが起動したことでアプリ自身が戻したものにすぎない。
        /// 知らせるだけにすると、同じ対象が2つ開いた状態や空のタブがそのまま残り、
        /// 再現を重ねるたびに増える（実機：Braveで同じPDFが2タブ、空タブが1タブ）。
        /// 閉じるのは選ばれていないタブだけで、記録の対象が入っている選択中のタブは残す。
        /// </summary>
        private static IntPtr DetectAppRestoredTabs(
            ProfileEntry entry, IntPtr hWnd, string target, ReproductionProgressService reproductionProgress,
            CancellationToken cancellationToken)
        {
            if (!reproductionProgress.WasLaunchedWithoutRunningProcess(entry))
                return hWnd;
            // 「H:\...」のような通常のファイルパスも絶対URIとして解釈されfileスキームになるため
            // （2026-09-19実機ログ：Acrobat・EmEditorまで対象に入っていた）、スキームが
            // 記録値に明記されたWebページ（http/https/file:）だけに絞る。
            bool isWebPageTarget =
                target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
            if (!isWebPageTarget)
                return hWnd;

            ExecutionLogger.Info(
                $"Step 3 app-restored tab check start {DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");

            // タブを読まないアプリ（Vivaldi：読む操作が毎回固まり、窓まで消えた）は、戻った前回の
            // タブに気づけない。未起動から開いた窓には前回のタブが戻り得るため、タブを数えずに
            // 記録の対象の新しい窓を先に開いてから古い窓を閉じる（2026-10-01実機：Vivaldi2件の
            // 記録で、最初に開いた窓に前回のタブが残ったまま正常になっていた）。
            if (TabConsolidator.IsTabReadingSkipped(entry.ProcessName))
            {
                ExecutionLogger.Info(
                    $"Step 3 app-restored tabs cannot be read; reopening without counting tabs " +
                    $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
                return ReopenAppRestoredTabsWindow(entry, hWnd, reproductionProgress, cancellationToken);
            }

            var tabNames = TabConsolidator.GetTabNames(
                hWnd, entry.ProcessName, GetCurrentWindowTitle(hWnd), "復元");
            bool restoredTabsFound = tabNames is { Count: > 1 };
            ExecutionLogger.Info(
                $"Step 3 app-restored tab check result restoredTabsFound={restoredTabsFound} " +
                $"tabCount={tabNames?.Count ?? -1} names=[{string.Join(", ", tabNames ?? new List<string>())}] " +
                $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
            if (!restoredTabsFound)
                return hWnd;

            // 選択中のタブが記録の対象とは限らない。アプリが戻した前回のタブが選ばれ、記録の
            // 対象が後ろのタブに入ることがある。この窓をアドレスの違い3で受け入れたまま
            // 絞ると、記録の対象のタブを閉じてしまう（2026-10-01実機：Floorpがfloorp.appを
            // 選んだまま戻し、Wikipediaのタブを閉じた）。選択中のタブを記録の対象と
            // 確かめられたときだけ絞り、確かめられなければタブを1つずつは閉じない。
            // その場合は、この窓が今回の実行で開いたものであるため、記録の対象の新しい窓を
            // 先に開いてから古い窓を閉じる（2026-10-01実機：Operaはタブを選ぶ指示に応じたと
            // 返すが、アドレスが前回のタブのまま切り替わらなかった）。
            if (!EnsureRecordedTargetTabSelected(entry, hWnd, target, tabNames!, cancellationToken))
            {
                ExecutionLogger.Warn(
                    $"Step 3 app-restored target tab could not be confirmed; no tab was closed, " +
                    $"reopening the window {DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
                return ReopenAppRestoredTabsWindow(entry, hWnd, reproductionProgress, cancellationToken);
            }

            // 記録の対象が入っているのは選択中のタブ。それ以外を閉じて1つに絞る。
            var consolidation = TabConsolidator.ConsolidateVerifiedTarget(
                hWnd, entry.ProcessName, GetCurrentWindowTitle(hWnd), DescribeEntry(entry));

            var remainingTabs = TabConsolidator.GetTabNames(
                hWnd, entry.ProcessName, GetCurrentWindowTitle(hWnd), "復元");
            bool consolidatedToOne = remainingTabs is { Count: <= 1 };
            ExecutionLogger.Info(
                $"Step 3 app-restored tab consolidation state={consolidation.State} " +
                $"closed={consolidation.ClosedTabCount} finalTabs={consolidation.FinalTabCount} " +
                $"remainingTabs={remainingTabs?.Count ?? -1} " +
                $"consolidatedToOne={consolidatedToOne} " +
                $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");

            if (consolidatedToOne)
                return hWnd;

            // タブを1つずつ閉じられない場合（Operaはタブの閉じるボタンが見えない）は、
            // Chromiumと同じく窓ごと開き直す。
            return ReopenAppRestoredTabsWindow(entry, hWnd, reproductionProgress, cancellationToken);
        }

        // 先に閉じるとアプリ自体が終わり、前回のタブがまた戻るため、記録対象URLの新しい窓を
        // 先に開いてから古い窓を閉じる。
        private static IntPtr ReopenAppRestoredTabsWindow(
            ProfileEntry entry, IntPtr hWnd, ReproductionProgressService reproductionProgress,
            CancellationToken cancellationToken)
        {
            IntPtr reopenedHandle = ReopenSingleTabWindow(
                entry, hWnd, cancellationToken, openBeforeClose: true);
            if (reopenedHandle != IntPtr.Zero)
            {
                reproductionProgress.RecordWindowHandleReplaced(
                    entry, reopenedHandle, "reopened_for_app_restored_tabs");
                // 開き直した窓も本アプリが起動した窓として、アドレスの違い3を受け入れる対象にする。
                _restoreUrlDifferences?.RecordLaunchedWindow(entry, reopenedHandle);
                bool oldWindowClosed = !NativeMethods.IsWindow(hWnd);
                ExecutionLogger.Info(
                    $"Step 3 app-restored tabs reopened oldWindowClosed={oldWindowClosed} " +
                    $"{DescribeEntry(entry)} old=0x{hWnd.ToInt64():X} new=0x{reopenedHandle.ToInt64():X}");
                if (oldWindowClosed)
                    return reopenedHandle;
                reproductionProgress.RecordNotice(entry, AppRestoredTabsNotice);
                return reopenedHandle;
            }

            // 開き直せなかった場合だけ、これまでどおり利用者へ知らせる。
            ExecutionLogger.Warn(
                $"Step 3 app-restored tabs reopen failed; keeping original window " +
                $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
            reproductionProgress.RecordNotice(entry, AppRestoredTabsNotice);
            return hWnd;
        }

        /// <summary>
        /// 同じ実行ファイル名（等価名を含む）のプロセスが1つでも動いているか。
        /// 判定できない場合は「動いている」側に倒し、未起動からの起動とはみなさない。
        /// </summary>
        private static bool IsProcessRunning(string processName)
        {
            try
            {
                foreach (var name in GetEquivalentProcessNames(processName))
                {
                    var processes = Process.GetProcessesByName(name);
                    bool running = processes.Length > 0;
                    foreach (var process in processes)
                        process.Dispose();
                    if (running)
                        return true;
                }
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static bool IsTeamsEntryExcluded(ProfileEntry entry)
        {
            if (!WindowClassifier.IsTeamsProcess(entry.ProcessName))
                return false;

            if (WindowClassifier.IsTeamsAuxiliaryWindowTitle(entry.CapturedWindowTitle ?? string.Empty))
                return true;

            if (string.Equals(entry.CapturedWindowClassName, "TeamsMessageWindow", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }

        private static ProfileEntry? SelectPrimaryTeamsEntry(IEnumerable<ProfileEntry> entries)
        {
            return entries
                .Where(entry => !IsTeamsEntryExcluded(entry))
                .OrderByDescending(entry => entry.IsVisible)
                .ThenByDescending(entry => string.Equals(entry.CapturedWindowClassName, "TeamsWebView", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(entry => (entry.CapturedWidth ?? 0) * (entry.CapturedHeight ?? 0))
                .ThenBy(entry => entry.ZOrder ?? int.MaxValue)
                .FirstOrDefault();
        }

        private static string? GetProcessProfileDirectory(Process process)
        {
            var visitedPids = new HashSet<int>();
            Process? current = process;

            while (current != null && visitedPids.Add(current.Id))
            {
                if (current.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                    current.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase))
                {
                    var profileDirectory = ChromeProfileDetector.ExtractProfileDirectoryFromCommandLine(WindowClassifier.GetProcessCommandLine(current));
                    if (!string.IsNullOrWhiteSpace(profileDirectory))
                        return profileDirectory;
                }

                try
                {
                    using var searcher = new ManagementObjectSearcher(
                        $"SELECT ParentProcessId FROM Win32_Process WHERE ProcessId = {current.Id}");

                    Process? parent = null;
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        if (obj["ParentProcessId"] is uint parentPid && parentPid > 0)
                        {
                            try
                            {
                                parent = Process.GetProcessById((int)parentPid);
                            }
                            catch
                            {
                                parent = null;
                            }
                        }
                    }

                    current = parent;
                }
                catch
                {
                    current = null;
                }
            }

            return null;
        }

        private static ChromeProfileDetector.WindowProfileIdentity GetWindowProfileIdentity(ProfileEntry entry, IntPtr hWnd)
        {
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
            var fastIdentity = ChromeProfileDetector.GetWindowLoginIdentityFast(
                hWnd, (int)processId, entry.ProcessName, "復元");
            if (!string.IsNullOrWhiteSpace(fastIdentity.ProfileDirectory))
            {
                var confirmedIdentity = new ChromeProfileDetector.WindowProfileIdentity(
                    fastIdentity.LoginEmail,
                    fastIdentity.ProfileDirectory);
                ExecutionLogger.Info(
                    $"Browser profile identity observed hwnd=0x{hWnd.ToInt64():X} method=window-property " +
                    $"actualAccount='{confirmedIdentity.ProfileName}' actualProfile='{confirmedIdentity.ProfileDirectory}'");
                return confirmedIdentity;
            }

            var map = ChromeProfileDetector.LoadProfileMap(entry.ProcessName);
            // 「中止」表示がある以上、どこかの呼び出しが無防備に固まって中止操作を
            // 受け付けられなくなってはならない（2026-09-10指摘）。UI Automationは
            // 相手アプリの応答が悪いとまれに呼び出し側を止め得るため、時間で必ず
            // 打ち切る共通の仕組み（Step1側の同種呼び出しと同じ）でくるむ。
            var identity = CaptureTimeout.Run(
                $"ChromeProfileDetector.GetProfileIdentityFromHwnd(0x{hWnd.ToInt64():X})",
                () => ChromeProfileDetector.GetProfileIdentityFromHwnd(hWnd, map),
                CaptureTimeout.Default)
                ?? new ChromeProfileDetector.WindowProfileIdentity(null, null);
            if (!string.IsNullOrWhiteSpace(identity.ProfileDirectory))
            {
                ExecutionLogger.Info(
                    $"Browser profile identity observed hwnd=0x{hWnd.ToInt64():X} method=direct " +
                    $"actualAccount='{identity.ProfileName}' actualProfile='{identity.ProfileDirectory}'");
                return identity;
            }

            // アバターボタンをその場で直接読み取れない場合、対象ウインドウの現在の
            // セッションからプロファイルフォルダーを特定し、そのフォルダーのLocal State
            // を都度読み直して確認する（2026-09-10方針転換）。フォルダー名を固定的な
            // 身元として決め打ちするのではなく、確認のたびに現在値を読み直すため、
            // 1つのフォルダーに複数アカウントが存在し得るという懸念には当たらない。
            // Braveのようにアバターボタンが機能しないブラウザーでも、これなら
            // アカウントを確認できる。
            string? liveUrl = BrowserUrlCapturer.GetUrlForRestore(hWnd, entry.ProcessName);
            var sessionResult = CaptureTimeout.Run(
                $"ChromeProfileDetector.GetProfileDirectoryFromCurrentSession({entry.ProcessName})",
                () => ChromeProfileDetector.GetProfileDirectoryFromCurrentSessionDetailed(entry.ProcessName, liveUrl),
                CaptureTimeout.Default);
            if (!string.IsNullOrWhiteSpace(sessionResult?.ProfileDirectory))
            {
                string? accountName = ChromeProfileDetector.GetAccountName(entry.ProcessName, sessionResult.ProfileDirectory);
                identity = new ChromeProfileDetector.WindowProfileIdentity(accountName, sessionResult.ProfileDirectory);
                ExecutionLogger.Info(
                    $"Browser profile identity observed hwnd=0x{hWnd.ToInt64():X} method=current-session " +
                    $"actualAccount='{identity.ProfileName}' actualProfile='{identity.ProfileDirectory}'");
                return identity;
            }

            ExecutionLogger.Warn(
                $"Browser profile identity unavailable hwnd=0x{hWnd.ToInt64():X} " +
                $"directAccount='{identity.ProfileName}' directProfile='{identity.ProfileDirectory}' " +
                $"target='{GetPrimaryTarget(entry)}' " +
                $"expectedAccount='{entry.ChromeProfileName}' expectedProfile='{entry.ChromeProfileDirectory}'");
            return identity;
        }

        private static ChromeProfileDetector.WindowProfileIdentity CaptureCloseBrowserProfileIdentity(
            IntPtr hWnd,
            string processName,
            int windowCount,
            string? url,
            CancellationToken cancellationToken)
        {
            var profileMap = ChromeProfileDetector.LoadProfileMap(processName);
            var capture = ScreenCapturer.CaptureBrowserProfileWithRetry(
                hWnd, processName, profileMap, windowCount, url, cancellationToken, "復元");
            string? profileDirectory = capture.ProfileDirectory;
            string? accountName = string.IsNullOrWhiteSpace(profileDirectory)
                ? null
                : ChromeProfileDetector.GetAccountName(processName, profileDirectory);
            ExecutionLogger.Info(
                $"CloseProfile browser identity snapshot hwnd=0x{hWnd.ToInt64():X} process={processName} " +
                $"method={capture.Method} status={capture.Status} reason={capture.Reason} " +
                $"profile='{profileDirectory}' account='{accountName}'");
            return new ChromeProfileDetector.WindowProfileIdentity(accountName, profileDirectory);
        }

        private static Dictionary<IntPtr, BrowserWindowComparisonSnapshot> CaptureBrowserWindowSnapshots(
            IReadOnlyCollection<ProfileEntry> activeEntries,
            CancellationToken cancellationToken,
            CloseWindowsProgress? closeProgress = null)
        {
            var snapshots = new Dictionary<IntPtr, BrowserWindowComparisonSnapshot>();
            var browserProcessesWithProfile = activeEntries
                .Where(entry => WindowClassifier.IsBrowserProcess(entry.ProcessName) &&
                    !string.IsNullOrWhiteSpace(entry.ChromeProfileDirectory))
                .Select(entry => entry.ProcessName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);


            var handles = activeEntries
                .Where(entry => WindowClassifier.IsBrowserProcess(entry.ProcessName))
                .SelectMany(entry => GetWindowHandlesByProcessName(entry.ProcessName))
                .Distinct()
                .ToList();

            ExecutionLogger.Info($"Browser window snapshot start windows={handles.Count}");
            int readCount = 0;
            closeProgress?.SetBrowserRead(0, handles.Count);
            foreach (var hWnd in handles)
            {
                closeProgress?.SetBrowserRead(readCount++, handles.Count);
                ThrowIfCancellationRequested(cancellationToken, $"browser-window-snapshot-0x{hWnd.ToInt64():X}");
                if (!NativeMethods.IsWindow(hWnd))
                    continue;

                using var process = GetProcessForWindow(hWnd);
                if (process == null)
                    continue;

                string processPath = string.Empty;
                try { processPath = process.MainModule?.FileName ?? string.Empty; } catch { }

                string? url = BrowserUrlCapturer.GetUrlForRestore(hWnd, process.ProcessName);
                if (string.IsNullOrWhiteSpace(url))
                {
                    url = ScreenCapturer.CaptureWithRetry(
                        $"close-browser-url hwnd=0x{hWnd.ToInt64():X} process={process.ProcessName}",
                        () => BrowserUrlCapturer.GetUrl(hWnd, process.ProcessName, handles.Count, cancellationToken),
                        cancellationToken,
                        "復元", null, process.ProcessName);
                }
                bool profileExpected = browserProcessesWithProfile.Contains(process.ProcessName) &&
                    ChromeProfileDetector.UsesStandardProfileStore(process.ProcessName, processPath);
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                ChromeProfileDetector.WindowProfileIdentity identity;
                var fastIdentity = profileExpected
                    ? ChromeProfileDetector.GetWindowLoginIdentityFast(hWnd, (int)processId, process.ProcessName, "復元")
                    : new ChromeProfileDetector.WindowLoginIdentity(null, null);
                if (!string.IsNullOrWhiteSpace(fastIdentity.ProfileDirectory))
                {
                    identity = new ChromeProfileDetector.WindowProfileIdentity(
                        fastIdentity.LoginEmail,
                        fastIdentity.ProfileDirectory);
                }
                else
                {
                    identity = profileExpected
                        ? CaptureCloseBrowserProfileIdentity(hWnd, process.ProcessName, handles.Count, url, cancellationToken)
                        : new ChromeProfileDetector.WindowProfileIdentity(null, null);
                }
                snapshots[hWnd] = new BrowserWindowComparisonSnapshot(
                    processId,
                    process.ProcessName,
                    processPath,
                    url,
                    identity);
                ExecutionLogger.Info(
                    $"Browser window snapshot captured hwnd=0x{hWnd.ToInt64():X} " +
                    $"process={process.ProcessName} url=\"{url ?? string.Empty}\" " +
                    $"profile=\"{identity.ProfileDirectory ?? string.Empty}\" " +
                    $"account=\"{identity.ProfileName ?? string.Empty}\"");
            }

            closeProgress?.SetBrowserRead(handles.Count, handles.Count);
            ExecutionLogger.Info($"Browser window snapshot completed windows={snapshots.Count}");
            return snapshots;
        }

        private static bool TryGetBrowserWindowSnapshot(
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? snapshots,
            IntPtr hWnd,
            out BrowserWindowComparisonSnapshot snapshot)
        {
            if (snapshots != null && snapshots.TryGetValue(hWnd, out var candidate) &&
                candidate != null && NativeMethods.IsWindow(hWnd))
            {
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                if (processId == candidate.ProcessId)
                {
                    snapshot = candidate;
                    return true;
                }
            }

            snapshot = null!;
            return false;
        }

        private static bool BrowserWindowMatchesEntryIdentity(
            ProfileEntry entry,
            IntPtr hWnd,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? snapshots = null)
        {
            return BrowserWindowMatchesEntryIdentity(entry, hWnd, snapshots, out _, out _);
        }

        // 既存窓の再認識に失敗した際、原因が「実際のプロファイルが記録と異なる」のか
        // 「この時点でプロファイルを識別できなかった」のかをログへ残すため、
        // 判定根拠にした実際の識別値を呼び出し側へ返す。
        private static bool BrowserWindowMatchesEntryIdentity(
            ProfileEntry entry,
            IntPtr hWnd,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? snapshots,
            out string? actualProfileDirectory,
            out string? actualProfileName)
        {
            actualProfileDirectory = null;
            actualProfileName = null;

            using var process = GetProcessForWindow(hWnd);
            if (process == null)
                return false;

            string processPath;
            try
            {
                processPath = process.MainModule?.FileName ?? string.Empty;
            }
            catch
            {
                return false;
            }

            if (!processPath.Equals(AppPaths.ExpandUserPath(entry.ProcessPath), StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.IsNullOrWhiteSpace(entry.ChromeProfileDirectory))
                return true;

            // 同一の静止画面から採取済みの値があれば、項目ごとにUI Automationを
            // 読み直さない。閉じる操作では、この観測値を全エントリで共有する。
            if (TryGetBrowserWindowSnapshot(snapshots, hWnd, out var snapshot))
            {
                var snapshotIdentity = snapshot.Identity;
                actualProfileDirectory = snapshotIdentity.ProfileDirectory;
                actualProfileName = snapshotIdentity.ProfileName;
                return BrowserAccountMatches(
                    entry,
                    snapshotIdentity.ProfileDirectory,
                    snapshotIdentity.ProfileName,
                    snapshotIdentity.ProfileName);
            }
            // 高速経路: ウインドウ自身が持つ起動コマンドとLocal Stateから、実ログインメールを照合する。
            string? expectedEmail = GetExpectedBrowserLoginEmail(entry);
            if (!string.IsNullOrWhiteSpace(expectedEmail))
            {
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint fastPathProcessId);
                var realEmail = ChromeProfileDetector.TryGetRealLoginEmailFast(
                    hWnd, (int)fastPathProcessId, entry.ProcessName, "復元");
                if (!string.IsNullOrWhiteSpace(realEmail) &&
                    realEmail.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase))
                {
                    actualProfileName = realEmail;
                    return true;
                }
            }
            var identity = GetWindowProfileIdentity(entry, hWnd);
            actualProfileDirectory = identity.ProfileDirectory;
            actualProfileName = identity.ProfileName;
            return BrowserAccountMatches(
                entry,
                identity.ProfileDirectory,
                identity.ProfileName,
                identity.ProfileName);
        }

        private static string? GetExpectedBrowserLoginEmail(ProfileEntry entry)
        {
            return !string.IsNullOrWhiteSpace(entry.ChromeLoginEmail)
                ? entry.ChromeLoginEmail
                : ChromeProfileDetector.GetLoginEmail(entry.ProcessName, entry.ChromeProfileDirectory);
        }

        private static bool BrowserAccountMatches(
            ProfileEntry entry,
            string? actualProfileDirectory,
            string? actualLoginEmail,
            string? actualProfileName)
        {
            string? expectedEmail = GetExpectedBrowserLoginEmail(entry);
            if (!string.IsNullOrWhiteSpace(expectedEmail))
            {
                string? resolvedActualEmail = !string.IsNullOrWhiteSpace(actualProfileDirectory)
                    ? ChromeProfileDetector.GetLoginEmail(entry.ProcessName, actualProfileDirectory)
                    : actualLoginEmail;
                return !string.IsNullOrWhiteSpace(resolvedActualEmail) &&
                    resolvedActualEmail.Equals(expectedEmail, StringComparison.OrdinalIgnoreCase);
            }

            if (!string.IsNullOrWhiteSpace(entry.ChromeProfileName) &&
                !string.IsNullOrWhiteSpace(actualProfileName) &&
                (actualProfileName.Equals(entry.ChromeProfileName, StringComparison.OrdinalIgnoreCase) ||
                 actualProfileName.Contains(entry.ChromeProfileName, StringComparison.OrdinalIgnoreCase) ||
                 entry.ChromeProfileName.Contains(actualProfileName, StringComparison.OrdinalIgnoreCase)))
                return true;

            return !string.IsNullOrWhiteSpace(entry.ChromeProfileDirectory) &&
                !string.IsNullOrWhiteSpace(actualProfileDirectory) &&
                actualProfileDirectory.Equals(entry.ChromeProfileDirectory, StringComparison.OrdinalIgnoreCase);
        }
        private static string? GetBrowserUrlForComparison(
            IntPtr hWnd,
            string processName,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? snapshots)
        {
            return TryGetBrowserWindowSnapshot(snapshots, hWnd, out var snapshot)
                ? snapshot.Url
                : BrowserUrlCapturer.GetUrlForRestore(hWnd, processName);
        }

        /// <summary>
        /// そのハンドルの実際の表示内容が、記録一覧のこのエントリが期待する内容と
        /// 一致しているかを確認する（確定は中身の一致確認を必須とする）。
        /// ハンドルが取れた・座標が近い・プロセス名が一致するといった間接的な手がかりだけで
        /// 「それらしい」ウィンドウを確定扱いにしないための、確定の唯一の関門として使う。
        /// ブラウザーはURL＋プロファイルの一致を、それ以外はプロセス経路の一致を確認する。
        /// </summary>
        // 画面判定基準: 非ブラウザーはWindowMatchesEntryIdentityへ委譲（是正未着手、詳細は資料側）。
        private static bool WindowContentMatchesEntry(
            ProfileEntry entry,
            IntPtr hWnd,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? browserSnapshots = null) =>
            WindowContentMatchesEntry(entry, hWnd, browserSnapshots, comparisonRead: false, out _);

        // 確認済みの窓を照合し直す場面（Step3の受け取り）用。アドレスをStep1と同じ上限で
        // 読み、時間切れで読めなかったことを「一致しない」と区別して返す。
        private static bool WindowContentMatchesEntryForComparison(
            ProfileEntry entry,
            IntPtr hWnd,
            out bool urlReadTimedOut) =>
            WindowContentMatchesEntry(entry, hWnd, null, comparisonRead: true, out urlReadTimedOut);

        private static bool WindowContentMatchesEntry(
            ProfileEntry entry,
            IntPtr hWnd,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? browserSnapshots,
            bool comparisonRead,
            out bool urlReadTimedOut)
        {
            urlReadTimedOut = false;
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
                return false;

            if (WindowClassifier.IsBrowserProcess(entry.ProcessName))
            {
                if (!BrowserWindowMatchesEntryIdentity(entry, hWnd, browserSnapshots))
                    return false;

                string? target = GetPrimaryTarget(entry);
                string? currentUrl = comparisonRead
                    ? BrowserUrlCapturer.GetUrlForComparison(hWnd, entry.ProcessName, out urlReadTimedOut)
                    : GetBrowserUrlForComparison(hWnd, entry.ProcessName, browserSnapshots);
                // 時間切れの空を、URLの無い窓として一致させない。
                if (urlReadTimedOut)
                    return false;
                // URLの無い記録は、URLの無い窓とだけ一致させる（理由はStep1の判定と同じ）。
                if (string.IsNullOrWhiteSpace(target))
                    return string.IsNullOrWhiteSpace(currentUrl);
                // 復元中の照合し直しで、完全に覆われた窓のアドレスが空で返った場合は前に出して読み直す。
                if (comparisonRead && string.IsNullOrWhiteSpace(currentUrl))
                    currentUrl = ReadUrlAfterUncovering(entry, hWnd);

                return !string.IsNullOrWhiteSpace(currentUrl) && AcceptsBrowserUrl(entry, hWnd, currentUrl, target);
            }

            // Explorer は同一 explorer.exe 内に別フォルダーのウィンドウが並存する。
            // 「選択を閉じる」でプロセス名だけを根拠にすると、選択外フォルダーまで閉じるため、
            // Shell.Application から得た実際のフォルダーパスを保存対象と完全一致させる。
            if (entry.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            {
                string? target = GetPrimaryTarget(entry);
                string? currentFolder = ScreenCapturer.GetExplorerFolderPath(hWnd, "復元");
                return !string.IsNullOrWhiteSpace(target) &&
                       !string.IsNullOrWhiteSpace(currentFolder) &&
                       NormalizeFolderPath(currentFolder).Equals(
                           NormalizeFolderPath(target), StringComparison.OrdinalIgnoreCase);
            }

            // 非ブラウザー・非エクスプローラーは、復元中の再確認ではWindowMatchesEntryIdentity
            // だけで判定する。ファイルパスでの確認は「選択を閉じる」専用の
            // ClassifyCloseMatchで行い、ここへは持ち込まない（2026-09-18実機確認：
            // 復元側へ波及させると、確認手段がないアプリの復元済みウインドウを誤って
            // 不一致と判定し、無駄な回復ポーリングを招いた）。
            return WindowMatchesEntryIdentity(entry, hWnd);
        }

        /// <summary>
        /// 「選択を閉じる」で、ウインドウが記録のどの根拠で確かめられたか。
        /// 閉じる対象はURLかファイルパスで確かめたものを基本にする（2026-09-18指摘：
        /// 確認方法がどうあれ、閉じる根拠はURLかファイルパスという原則）。
        /// </summary>
        private enum CloseMatchKind
        {
            None,
            /// <summary>URL・フォルダー・ファイルパスを完全一致で確かめた。</summary>
            FullTarget,
            /// <summary>URLが、記録の指定を残したまま付け足されただけの違いで一致した（2026-10-01）。</summary>
            AppendedUrl,
            /// <summary>ファイルパスを読み直す手段がなく、タイトルに出ているファイル名で確かめた。</summary>
            TitleFileName,
            /// <summary>記録に対象(URL・ファイル)がなく、アプリの一致しか確かめられない。</summary>
            AppOnly
        }

        /// <summary>
        /// 「選択を閉じる」専用の一致確認。ブラウザーとエクスプローラーはURL・フォルダーの
        /// 完全一致、それ以外のアプリはファイルパスで確かめる。ファイルパスを直接読み直せる
        /// アプリ(VS Code・Office・Adobe)はその値で比較し、読み直せないアプリ(LibreOffice・
        /// メモ帳・ペイント・Acrobat・EmEditor等)は、タイトルに出ているファイル名で確かめる。
        /// アプリが同じというだけでは閉じる根拠にしない（2026-09-18実機確認：LibreOfficeの
        /// 選択を閉じるで、記録外の同アプリのウインドウまで全部閉じた）。
        /// 見出しにファイル名が出ないウインドウは、起動時に指定された対象で確かめる
        /// （2026-09-22実機確認：Access 2007の見出しは製品名とデータベースの表示名だけで、
        /// ファイル名が出ないため閉じられなかった）。
        /// </summary>
        private static CloseMatchKind ClassifyCloseMatch(
            ProfileEntry entry,
            IntPtr hWnd,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot> browserSnapshots)
        {
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
                return CloseMatchKind.None;

            string? target = GetPrimaryTarget(entry);
            if (WindowClassifier.IsBrowserProcess(entry.ProcessName) ||
                entry.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            {
                if (!WindowContentMatchesEntry(entry, hWnd, browserSnapshots))
                    return CloseMatchKind.None;
                if (string.IsNullOrWhiteSpace(target))
                    return CloseMatchKind.AppOnly;
                if (WindowClassifier.IsBrowserProcess(entry.ProcessName) &&
                    GetBrowserUrlForComparison(hWnd, entry.ProcessName, browserSnapshots) is string currentUrl &&
                    ClassifyUrlMatch(currentUrl, target) == UrlMatchLevel.Appended)
                    return CloseMatchKind.AppendedUrl;
                return CloseMatchKind.FullTarget;
            }

            if (!WindowMatchesEntryIdentity(entry, hWnd))
                return CloseMatchKind.None;

            if (string.IsNullOrWhiteSpace(target))
                return CloseMatchKind.AppOnly;

            string currentTitle = GetCurrentWindowTitle(hWnd);
            if (!LaunchKinds.IsWindowsApp(entry) && SupportsGeneralAppFilePathCheck(entry.ProcessName))
            {
                using var process = GetProcessForWindow(hWnd);
                if (process == null)
                    return CloseMatchKind.None;

                string? currentPath = GetGeneralAppCurrentFilePath(process, hWnd, currentTitle);
                if (!string.IsNullOrWhiteSpace(currentPath))
                {
                    return NormalizeFolderPath(currentPath).Equals(
                            NormalizeFolderPath(target), StringComparison.OrdinalIgnoreCase)
                        ? CloseMatchKind.FullTarget
                        : CloseMatchKind.None;
                }
            }

            if (WindowClassifier.TitleContainsFileName(currentTitle, Path.GetFileName(target)))
                return CloseMatchKind.TitleFileName;

            return MatchesSingleWindowLaunchTarget(entry, hWnd, target, currentTitle)
                ? CloseMatchKind.FullTarget
                : CloseMatchKind.None;
        }

        /// <summary>
        /// 見出しにファイル名が出ないウインドウを、起動時に指定された対象で確かめる。
        /// 起動時の指定はプロセス単位のため、そのプロセスが対象のウインドウ1つしか
        /// 持たない場合に限る。この条件なら、指定された対象とそのウインドウが
        /// 1対1で対応する（状況抽出が起動時の指定を採る条件と同じ考え方）。
        /// </summary>
        private static bool MatchesSingleWindowLaunchTarget(
            ProfileEntry entry, IntPtr hWnd, string target, string currentTitle)
        {
            if (LaunchKinds.IsWindowsApp(entry))
                return false;

            using var process = GetProcessForWindow(hWnd);
            if (process == null)
                return false;

            if (CountEligibleWindowsForProcess(process.Id, entry.ProcessName) != 1)
                return false;

            string processPath;
            try { processPath = process.MainModule?.FileName ?? string.Empty; }
            catch { processPath = string.Empty; }
            if (string.IsNullOrWhiteSpace(processPath))
                return false;

            var commandLines = CommandLineParser.GetAllCommandLines("復元");
            if (!commandLines.TryGetValue((uint)process.Id, out var commandLine))
                return false;

            string? launchTarget = CommandLineParser.ExtractFilePath(
                commandLine, processPath, "復元", null, entry.ProcessName);
            if (string.IsNullOrWhiteSpace(launchTarget))
                return false;

            bool matches = NormalizeFolderPath(launchTarget).Equals(
                NormalizeFolderPath(target), StringComparison.OrdinalIgnoreCase);
            ExecutionLogger.Info(
                $"Close match by launch target hwnd=0x{hWnd.ToInt64():X} process={entry.ProcessName} " +
                $"launchTarget=\"{launchTarget}\" target=\"{target}\" title=\"{currentTitle}\" matched={matches}",
                "復元", null, entry.ProcessName);
            return matches;
        }

        /// <summary>
        /// 同じプロセスが持つ、閉じる対象になり得るウインドウの数を数える。
        /// </summary>
        private static int CountEligibleWindowsForProcess(int processId, string processName)
        {
            int count = 0;
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (!NativeMethods.IsWindow(hWnd) || !NativeMethods.IsWindowVisible(hWnd))
                    return true;

                NativeMethods.GetWindowThreadProcessId(hWnd, out uint windowProcessId);
                if (windowProcessId != (uint)processId)
                    return true;

                if (IsEligibleWindow(processName, hWnd))
                    count++;
                return true;
            }, IntPtr.Zero);
            return count;
        }

        private static bool SupportsGeneralAppFilePathCheck(string processName)
        {
            if (VisualStudioCodeActiveTabCapturer.IsSupportedProcess(processName))
                return true;

            return processName.ToLowerInvariant() switch
            {
                "winword" or "excel" or "powerpnt" or "mspub" => true,
                "photoshop" or "illustrator" => true,
                "acrobat" => true,
                _ => false
            };
        }

        /// <summary>
        /// 状況抽出(ScreenCapturer)が一般アプリのファイルパス取得で使う専用APIのうち、
        /// 対象ウインドウを直接指定して読み直せるものだけを流用する。コマンドライン抽出や
        /// 「最近使った項目」照合など、対象ウインドウ以外の推測を含む手段はここでは使わない。
        /// </summary>
        private static string? GetGeneralAppCurrentFilePath(Process process, IntPtr hWnd, string windowTitle)
        {
            string processName = process.ProcessName;

            if (VisualStudioCodeActiveTabCapturer.IsSupportedProcess(processName))
            {
                string? activeTabPath = VisualStudioCodeActiveTabCapturer.GetActiveFilePath(hWnd, processName);
                if (!string.IsNullOrWhiteSpace(activeTabPath))
                    return activeTabPath;

                string processPath;
                try { processPath = process.MainModule?.FileName ?? string.Empty; }
                catch { processPath = string.Empty; }
                return VisualStudioCodeWorkspaceCapturer.GetWorkspacePath(processName, processPath, windowTitle);
            }

            string? officePath = MicrosoftOfficeDocumentCapturer.GetDocumentPath(
                processName, hWnd, windowTitle, 1, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(officePath))
                return officePath;

            string? oneNotePath = OneNoteSectionCapturer.GetSectionPath(
                processName, 1, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(oneNotePath))
                return oneNotePath;

            string? adobePath = AdobeDocumentCapturer.GetActiveDocumentPath(
                processName, windowTitle, 1, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(adobePath))
                return adobePath;

            string? acrobatPath = AcrobatDocumentCapturer.GetDocumentPath(
                processName, process.Id, windowTitle, 1, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(acrobatPath))
                return acrobatPath;

            return AdobeRecentDocumentCapturer.GetDocumentPath(processName, windowTitle);
        }

        /// <summary>
        /// 現在画面にある通常のトップレベルウィンドウ（StartForm自身を除く）を、
        /// プロファイルを問わず1件ずつ状態確認しながら閉じる。
        /// どのウィンドウを「対象」とみなすかは、状況抽出(ScreenCapturer.CaptureCurrentWindows)が
        /// 画面認識に使っている判定（クローク状態、デスクトップ本体、Teams/LibreOffice/ブラウザーの
        /// 実体窓判定、既定の除外プロセス）と同じ基準を流用する。ここだけの簡易基準を別途作らない。
        /// プロセスの強制終了(Kill)は行わない。強制終了は一部アプリで「異常終了」扱いとなり、
        /// 次回起動時にセッション復元が働く原因になり得るため、再現処理の起動側とは区別する。
        /// 通常の閉じる操作(WM_CLOSE)を送った後、そのウィンドウが実際に閉じるまで(最大待ち時間まで)
        /// 個別に確認してから次のウィンドウへ進む（閉じる際の課題を1件ずつ洗い出す目的）。
        /// </summary>
        public static async Task<(int Requested, int Closed, int StillOpen, int Unmatched, int TabMerged, int AwaitingUser)> CloseAllWindowsAsync(
            CloseWindowsProgress? progress = null, CancellationToken cancellationToken = default,
            Func<string, bool>? keepOpenProcess = null)
        {
            uint currentProcessId = (uint)Environment.ProcessId;
            var targeted = new List<IntPtr>();

            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (!NativeMethods.IsWindow(hWnd) || !NativeMethods.IsWindowVisible(hWnd))
                    return true;

                NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                if (processId == currentProcessId)
                    return true; // DesktopCTL自身は対象外

                using var process = GetProcessForWindow(hWnd);
                if (process == null)
                    return true;

                // 状況抽出・Step1既存ウインドウ認識と共通の絞り込みを使う（このメソッドは
                // 既に可視ウインドウだけに絞っているため、非表示は許可しない）。
                if (!ScreenCapturer.IsEligibleCaptureWindow(hWnd, process.ProcessName, allowInvisible: false))
                    return true;

                // MS OfficeとLibreOfficeの同時利用の知らせで、利用者が残すと選んだアプリ
                if (keepOpenProcess?.Invoke(process.ProcessName) == true)
                {
                    ExecutionLogger.Info($"CloseAll: kept open by user choice hwnd=0x{hWnd.ToInt64():X} process={process.ProcessName}");
                    return true;
                }

                targeted.Add(hWnd);
                return true;
            }, IntPtr.Zero);

            progress?.SetCloseTotal(targeted.Count);
            progress?.SetPhase(CloseWindowsProgress.Phases.Closing);
            var result = await ClosePendingWindowsAsync(targeted, "CloseAll", progress, 0, cancellationToken);
            return (result.Requested, result.Closed, result.StillOpen, 0, 0, result.AwaitingUser);
        }

        /// <summary>
        /// 指定プロファイルのエントリに一致する現在画面のウィンドウだけを閉じる。
        /// 画面上の全ウィンドウを対象にするCloseAllWindowsAsyncとは異なり、対象の特定は
        /// プロファイルデータをもとに行う。判定は再現実行のウィンドウ照合
        /// （GetWindowHandlesForEntryによる候補絞り込みとWindowContentMatchesEntryによる
        /// 内容一致確認）と同じ基準を流用し、ここだけの簡易基準を別途作らない。
        /// </summary>
        private static int AddCompletionConfirmedWindows(
            Profile profile,
            IReadOnlyList<ProfileEntry> activeEntries,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot> browserSnapshots,
            HashSet<IntPtr> targeted,
            HashSet<ProfileEntry> matchedEntries)
        {
            var records = WindowSnapshotRecorder.LoadLatestCompletedEntries(profile.ProfileName);
            int matchedCount = 0;

            foreach (var record in records)
            {
                if (record.ProfileEntryIndex < 0 || record.ProfileEntryIndex >= activeEntries.Count)
                    continue;

                var entry = activeEntries[record.ProfileEntryIndex];
                if (!WindowClassifier.IsBrowserProcess(entry.ProcessName) &&
                    !entry.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                    continue;

                string? target = GetPrimaryTarget(entry);
                if (string.IsNullOrWhiteSpace(target) ||
                    !WindowClassifier.AreEquivalentProcessNames(entry.ProcessName, record.ProcessName) ||
                    !string.Equals(target, record.Target, StringComparison.OrdinalIgnoreCase) ||
                    !TryParseSnapshotHwnd(record.DecisionHwnd, out var hWnd) ||
                    !NativeMethods.IsWindow(hWnd) || !NativeMethods.IsWindowVisible(hWnd))
                    continue;

                using var process = GetProcessForWindow(hWnd);
                if (process == null ||
                    !WindowClassifier.AreEquivalentProcessNames(entry.ProcessName, process.ProcessName) ||
                    !WindowContentMatchesEntry(entry, hWnd, browserSnapshots))
                    continue;

                targeted.Add(hWnd);
                matchedEntries.Add(entry);
                matchedCount++;
                ExecutionLogger.Info(
                    $"CloseProfile[{profile.ProfileName}]: completion-report-confirmed hwnd=0x{hWnd.ToInt64():X} " +
                    $"process={process.ProcessName} target=\"{target}\"");
            }

            return matchedCount;
        }

        /// <summary>
        /// 「選択を閉じる」が使う完了記録を残す。ステップ5で中身・位置・表示状態を確認
        /// 済みの対象だけを記録し、URLやフォルダーを読み直さない（ステップ5の確認結果を
        /// そのまま使う。閉じる直前には改めて実在と中身を確かめるため、ここで重ねて
        /// 読む必要はない）。
        /// </summary>
        private static void RecordCompletionConfirmedWindows(
            IReadOnlyList<ProfileEntry> activeEntries,
            IReadOnlyDictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            WindowSnapshotRecorder recorder,
            ReproductionProgressService reproductionProgress)
        {
            int recorded = 0;
            for (int index = 0; index < activeEntries.Count; index++)
            {
                var entry = activeEntries[index];
                if (!reproductionProgress.IsStep5Confirmed(entry) ||
                    !entryHandles.TryGetValue(entry, out var assigned) ||
                    assigned.hWnd == IntPtr.Zero || !NativeMethods.IsWindow(assigned.hWnd))
                    continue;

                NativeMethods.GetWindowThreadProcessId(assigned.hWnd, out uint processId);
                using var process = GetProcessForWindow(assigned.hWnd);
                if (process == null)
                    continue;

                string target = GetPrimaryTarget(entry) ?? string.Empty;
                recorder.RecordEntry(new WindowSnapshotEntryRecord
                {
                    RecordNumber = index + 1,
                    ProfileEntryIndex = index,
                    Stage = "completion_confirmed",
                    ProcessName = process.ProcessName,
                    Target = target,
                    RawCandidateCount = 1,
                    ClaimedCandidateCount = 1,
                    Candidates = new List<WindowSnapshotCandidateRecord>
                    {
                        new()
                        {
                            Hwnd = $"0x{assigned.hWnd.ToInt64():X}",
                            ProcessId = (int)processId,
                            Visible = NativeMethods.IsWindowVisible(assigned.hWnd),
                            Claimed = true,
                            Title = GetCurrentWindowTitle(assigned.hWnd),
                            // ステップ5で記録の対象と一致を確認済みの値
                            ComparisonValue = target,
                            ContentMatch = true
                        }
                    },
                    Decision = "completion_confirmed",
                    DecisionHwnd = $"0x{assigned.hWnd.ToInt64():X}"
                });
                recorded++;
            }

            ExecutionLogger.Info($"Completion window report recorded entries={recorded} (step5 results reused)");
        }
        private static bool TryParseSnapshotHwnd(string? value, out IntPtr hWnd)
        {
            hWnd = IntPtr.Zero;
            if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return false;
            try
            {
                hWnd = new IntPtr(Convert.ToInt64(value[2..], 16));
                return hWnd != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }
        private static void LogCloseProfileUnmatchedBrowserCandidates(
            Profile profile,
            ProfileEntry entry,
            IEnumerable<IntPtr> candidateHandles,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot> browserSnapshots)
        {
            if (!WindowClassifier.IsBrowserProcess(entry.ProcessName))
                return;

            string expectedTarget = GetPrimaryTarget(entry) ?? string.Empty;
            foreach (var hWnd in candidateHandles)
            {
                bool identityMatches = BrowserWindowMatchesEntryIdentity(
                    entry, hWnd, browserSnapshots, out string? actualProfileDirectory, out string? actualProfileName);
                string actualUrl = GetBrowserUrlForComparison(hWnd, entry.ProcessName, browserSnapshots) ?? string.Empty;
                bool urlMatches = !string.IsNullOrWhiteSpace(expectedTarget) &&
                    !string.IsNullOrWhiteSpace(actualUrl) &&
                    ClassifyUrlMatch(actualUrl, expectedTarget) <= UrlMatchLevel.Appended;
                if (!urlMatches && !string.IsNullOrWhiteSpace(actualUrl))
                    continue;
                bool snapshotAvailable = TryGetBrowserWindowSnapshot(browserSnapshots, hWnd, out _);

                ExecutionLogger.Warn(
                    $"CloseProfile[{profile.ProfileName}]: unmatched browser candidate " +
                    $"hwnd=0x{hWnd.ToInt64():X} snapshotAvailable={snapshotAvailable} " +
                    $"identityMatches={identityMatches} urlMatches={urlMatches} " +
                    $"expectedProfile='{entry.ChromeProfileDirectory}' expectedAccount='{entry.ChromeProfileName}' " +
                    $"expectedEmail='{GetExpectedBrowserLoginEmail(entry)}' expectedTarget=\"{expectedTarget}\" " +
                    $"actualProfile='{actualProfileDirectory}' actualAccount='{actualProfileName}' actualUrl=\"{actualUrl}\"");
            }
        }

        /// <summary>
        /// 1つの記録に対して閉じるウインドウを1つ選ぶ。URL・ファイルパスで確かめたものを
        /// 優先する。タイトルのファイル名でしか確かめられない場合は、同じファイル名の
        /// ウインドウがこのプロファイルの同名記録より多ければ、別フォルダーの同名ファイルと
        /// 区別できないため閉じない。記録に対象がなくアプリの一致しか確かめられない場合は、
        /// 候補が1つだけのときに限る（8章：一意に確認できない対象は閉じない）。
        /// </summary>
        private static IntPtr ChooseCloseTarget(
            Profile profile,
            ProfileEntry entry,
            IReadOnlyList<ProfileEntry> activeEntries,
            IReadOnlyList<(IntPtr hWnd, CloseMatchKind kind)> matches)
        {
            string target = GetPrimaryTarget(entry) ?? string.Empty;

            var fullTarget = matches.Where(match => match.kind == CloseMatchKind.FullTarget).ToList();
            if (fullTarget.Count > 0)
            {
                LogCloseChoice(profile, entry, fullTarget[0].hWnd, "full-target", matches.Count);
                return fullTarget[0].hWnd;
            }

            // 完全に同じ窓が無いときだけ、付け足されただけの窓を閉じる。
            var appendedUrl = matches.Where(match => match.kind == CloseMatchKind.AppendedUrl).ToList();
            if (appendedUrl.Count > 0)
            {
                LogCloseChoice(profile, entry, appendedUrl[0].hWnd, "appended-url", matches.Count);
                return appendedUrl[0].hWnd;
            }

            var titleMatches = matches.Where(match => match.kind == CloseMatchKind.TitleFileName).ToList();
            if (titleMatches.Count > 0)
            {
                string fileName = Path.GetFileName(target);
                int sameNameEntries = activeEntries.Count(other =>
                    WindowClassifier.AreEquivalentProcessNames(other.ProcessName, entry.ProcessName) &&
                    string.Equals(Path.GetFileName(GetPrimaryTarget(other) ?? string.Empty), fileName,
                        StringComparison.OrdinalIgnoreCase));
                if (titleMatches.Count > sameNameEntries)
                {
                    ExecutionLogger.Warn(
                        $"CloseProfile[{profile.ProfileName}]: ambiguous title file name; not closing " +
                        $"process={entry.ProcessName} target=\"{target}\" " +
                        $"windows={titleMatches.Count} sameNameEntries={sameNameEntries}");
                    return IntPtr.Zero;
                }

                LogCloseChoice(profile, entry, titleMatches[0].hWnd, "title-file-name", matches.Count);
                return titleMatches[0].hWnd;
            }

            var appOnly = matches.Where(match => match.kind == CloseMatchKind.AppOnly).ToList();
            if (appOnly.Count == 1)
            {
                LogCloseChoice(profile, entry, appOnly[0].hWnd, "app-only-unique", matches.Count);
                return appOnly[0].hWnd;
            }
            if (appOnly.Count > 1)
            {
                ExecutionLogger.Warn(
                    $"CloseProfile[{profile.ProfileName}]: app-only entry has multiple windows; not closing " +
                    $"process={entry.ProcessName} windows={appOnly.Count}");
            }

            return IntPtr.Zero;
        }

        /// <summary>
        /// 文書の窓として見つかったものが大枠内の文書の代理ウィンドウなら、大枠ウィンドウへ置き換える。
        /// 大枠が既に別の項目へ割り当て済みなら、同じ窓を2項目で奪い合わないよう置き換えない。
        /// </summary>
        private static IntPtr ResolveDocumentHostWindow(ProfileEntry entry, IntPtr hWnd, IReadOnlySet<IntPtr> claimedHandles)
        {
            IntPtr host = OfficeDocumentWindow.ResolveDocumentHostWindow(
                entry.ProcessName, GetPrimaryTarget(entry) ?? string.Empty, hWnd);
            if (host == hWnd || !claimedHandles.Contains(host))
                return host;

            ExecutionLogger.Warn(
                $"Document host window already claimed; keeping found window {DescribeEntry(entry)} " +
                $"hwnd=0x{hWnd.ToInt64():X} hostHwnd=0x{host.ToInt64():X}");
            return hWnd;
        }

        private static void LogCloseChoice(
            Profile profile, ProfileEntry entry, IntPtr hWnd, string basis, int matchedCount)
        {
            ExecutionLogger.Info(
                $"CloseProfile[{profile.ProfileName}]: matched basis={basis} hwnd=0x{hWnd.ToInt64():X} " +
                $"matchedCandidates={matchedCount} process={entry.ProcessName} " +
                $"target=\"{GetPrimaryTarget(entry) ?? string.Empty}\" title=\"{GetCurrentWindowTitle(hWnd)}\"");
        }

        public static async Task<(int Requested, int Closed, int StillOpen, int Unmatched, int TabMerged, int AwaitingUser)> CloseProfileWindowsAsync(
            Profile profile, CloseWindowsProgress? progress = null, CancellationToken cancellationToken = default,
            Func<string, bool>? keepOpenProcess = null)
        {
            var targeted = new HashSet<IntPtr>();
            var activeEntries = profile.Entries.Where(e => e.IsActive).ToList();
            var snapshotMatchedEntries = new HashSet<ProfileEntry>();
            var unmatchedEntries = new List<ProfileEntry>();
            string logPrefix = $"CloseProfile[{profile.ProfileName}]";
            var documentCloses = new List<(string ProcessName, string Target)>();
            var closingPaths = activeEntries
                .Select(entry => GetPrimaryTarget(entry))
                .Where(target => !string.IsNullOrWhiteSpace(target))
                .Select(target => target!)
                .ToList();
            // 閉じる操作は静止状態の画面を対象にする。ブラウザーのURLとアカウントを
            // ウィンドウごとに一度だけ取得し、各プロファイル項目との照合では同じ
            // 観測値を使う。起動待ちや再試行を追加せず、最初の終了命令を遅らせない。
            progress?.SetEntryTotal(activeEntries.Count);
            progress?.SetPhase(CloseWindowsProgress.Phases.ReadingBrowsers);
            var browserSnapshots = CaptureBrowserWindowSnapshots(activeEntries, cancellationToken, progress);
            progress?.SetPhase(CloseWindowsProgress.Phases.Matching);
            AddCompletionConfirmedWindows(profile, activeEntries, browserSnapshots, targeted, snapshotMatchedEntries);

            // 1つの記録で閉じるのは1ウインドウだけにする。一致したウインドウを全部
            // 閉じ対象にすると、同じアプリの記録外ウインドウまで巻き込む（2026-09-18
            // 実機確認：LibreOffice 11件の記録で13件閉じた）。
            int checkedEntries = 0;
            foreach (var entry in activeEntries)
            {
                progress?.SetMatching(checkedEntries++, targeted.Count + documentCloses.Count);
                ThrowIfCancellationRequested(cancellationToken, "close-profile-matching");
                // MS OfficeとLibreOfficeの同時利用の知らせで、利用者が残すと選んだアプリ
                if (keepOpenProcess?.Invoke(entry.ProcessName) == true)
                {
                    ExecutionLogger.Info(
                        $"{logPrefix}: kept open by user choice process={entry.ProcessName} " +
                        $"target=\"{GetPrimaryTarget(entry) ?? string.Empty}\"");
                    continue;
                }

                bool matched = snapshotMatchedEntries.Contains(entry);
                if (!matched)
                {
                    var candidateHandles = GetWindowHandlesForEntry(entry).Distinct().ToList();
                    var matches = candidateHandles
                        .Where(hWnd => !targeted.Contains(hWnd))
                        .Select(hWnd => (hWnd, kind: ClassifyCloseMatch(entry, hWnd, browserSnapshots)))
                        .Where(match => match.kind != CloseMatchKind.None)
                        .ToList();
                    IntPtr chosen = ChooseCloseTarget(profile, entry, activeEntries, matches);
                    if (chosen != IntPtr.Zero)
                    {
                        // 1つのウインドウで複数の文書を表示するアプリで、閉じる対象外の文書も
                        // 開いている場合は、ウインドウを閉じると対象外の文書まで閉じる
                        // （2026-09-19 実機確認：PowerPoint 2007で03を閉じたら04の文書も閉じた）。
                        // この場合はウインドウでなく文書だけを閉じる。
                        string target = GetPrimaryTarget(entry) ?? string.Empty;
                        if (OfficeDocumentWindow.HasOtherOpenDocuments(
                                entry.ProcessName, target, closingPaths, logPrefix))
                        {
                            documentCloses.Add((entry.ProcessName, target));
                        }
                        else
                        {
                            targeted.Add(chosen);
                        }
                        matched = true;
                    }

                    if (!matched)
                        LogCloseProfileUnmatchedBrowserCandidates(profile, entry, candidateHandles, browserSnapshots);
                }

                if (!matched)
                {
                    unmatchedEntries.Add(entry);
                    ExecutionLogger.Warn(
                        $"CloseProfile[{profile.ProfileName}]: target not matched; not closing " +
                        $"process={entry.ProcessName} target=\"{GetPrimaryTarget(entry) ?? string.Empty}\"");
                }
            }

            // 一致しなかった記録のうち、既に閉じる対象としたウィンドウにタブとして
            // 開かれているものは、そのウィンドウを閉じれば一緒に閉じる。確認できな
            // かった扱いにせず、まとまっていた件数として伝える。
            progress?.SetMatching(checkedEntries, targeted.Count + documentCloses.Count);
            int tabMergedCount = CountTabMergedCloseTargets(unmatchedEntries, targeted, logPrefix);
            int unmatchedCount = unmatchedEntries.Count - tabMergedCount;
            ThrowIfCancellationRequested(cancellationToken, "close-profile-before-closing");

            progress?.SetCloseTotal(targeted.Count + documentCloses.Count);
            progress?.SetPhase(CloseWindowsProgress.Phases.Closing);
            int documentsClosed = 0;
            foreach (var (processName, target) in documentCloses)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    ExecutionLogger.Warn($"{logPrefix}: document close skipped by cancel target=\"{target}\"");
                    continue;
                }

                if (await Task.Run(() => OfficeDocumentWindow.CloseDocument(processName, target, logPrefix)))
                {
                    documentsClosed++;
                    progress?.AddClosed();
                }
            }

            var result = await ClosePendingWindowsAsync(
                targeted.ToList(), logPrefix, progress, documentsClosed, cancellationToken);
            return (result.Requested + documentCloses.Count,
                result.Closed + documentsClosed,
                result.StillOpen + documentCloses.Count - documentsClosed,
                unmatchedCount,
                tabMergedCount,
                result.AwaitingUser);
        }

        /// <summary>
        /// 閉じる対象にしたウィンドウへタブとして開かれている記録の件数を数える。
        /// 数えた分は、そのウィンドウを閉じれば一緒に閉じるため、確認できなかった扱いにしない。
        /// 適用はメモ帳だけとし、他のタブを持つアプリへは広げない（AGENTS.md 第12章）。
        /// </summary>
        private static int CountTabMergedCloseTargets(
            List<ProfileEntry> unmatchedEntries, IEnumerable<IntPtr> targeted, string logPrefix)
        {
            var remaining = unmatchedEntries
                .Where(entry => WindowClassifier.IsNotepadProcess(entry.ProcessName) ||
                                TabHandlings.IsMerged(entry))
                .Where(entry => !string.IsNullOrWhiteSpace(entry.FilePath))
                .ToList();
            if (remaining.Count == 0)
                return 0;

            int counted = 0;
            foreach (var hostHandle in targeted.Distinct())
            {
                if (remaining.Count == 0)
                    break;

                var targets = remaining
                    .Select(entry => Path.GetFileName(entry.FilePath))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToList();

                var inspection = TabConsolidator.InspectTargetTabs(
                    hostHandle, remaining[0].ProcessName, string.Empty, targets);
                if (!inspection.IsConfirmed || inspection.TargetTabNames.Count == 0)
                    continue;

                foreach (var entry in remaining.ToList())
                {
                    if (!inspection.TargetTabNames.ContainsKey(Path.GetFileName(entry.FilePath)))
                        continue;

                    ExecutionLogger.Info(
                        $"{logPrefix}: tab-merged target closes with its window " +
                        $"hostHwnd=0x{hostHandle.ToInt64():X} tabCount={inspection.TabCount} " +
                        $"process={entry.ProcessName} target=\"{entry.FilePath}\"");
                    counted++;
                    remaining.Remove(entry);
                }
            }

            return counted;
        }

        /// <summary>
        /// 対象ウインドウのどれを閉じるかは既に確定済みという前提で、順番や個別の
        /// 内容確認をせず、対象へ閉じる操作(WM_CLOSE)を送る。同じアプリの動作単位に
        /// 属する窓は1件ずつ順に送り、実際に閉じたのを見てから次へ進む。別の動作単位
        /// どうしは待ち合わせず同時に進める。その後は開いているウインドウの残数だけを
        /// 監視し、0件になるまで待つ。残数が一定回数(maxUnchangedRounds)連続で
        /// 変化しなければ、そこで待つのをやめ、その時点で残っているウインドウを
        /// ログへ個別に記録する。
        /// </summary>
        private static async Task<(int Requested, int Closed, int StillOpen, int AwaitingUser)> ClosePendingWindowsAsync(
            IReadOnlyList<IntPtr> targeted, string logPrefix,
            CloseWindowsProgress? progress, int closedBefore, CancellationToken cancellationToken)
        {
            const int pollIntervalMs = 1000;
            const int maxUnchangedRounds = 3;

            ExecutionLogger.Info($"{logPrefix}: close requested count={targeted.Count}");

            var pending = new List<IntPtr>();

            // 同じアプリの動作単位で複数の窓を閉じる場合は、まとめて指示を出すと
            // 最初の1件しか閉じない（2026-09-22実機確認：LibreOfficeの6件のうち1件だけ
            // 閉じ、残り5件は指示が効かなかった。同じ窓へ1件だけ指示を出すと即座に閉じる）。
            // 動作単位ごとに1件ずつ、実際に閉じたのを見てから次へ進む。動作単位どうしは
            // 順に進め、間にクールタイムを置く（下）。
            var groups = targeted
                .Where(NativeMethods.IsWindow)
                .GroupBy(hWnd =>
                {
                    NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                    return processId;
                })
                // アプリでそろえる（アプリ名順）。同じアプリの中は記録の順のまま。
                .OrderBy(group => GetProcessNameOrEmpty(group.Key), StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var group in groups)
            {
                ExecutionLogger.Info(
                    $"{logPrefix}: process windows at close start pid={group.Key} {DescribeProcessWindows(group.Key)}");
            }

            // アプリ単位で順に閉じ、1つのアプリの窓を閉じ終えたら、そのアプリのクールタイム
            // （起動待ち時間一覧の値×10%×重み）を置いてから次のアプリへ進む（2026-10-02
            // 利用者指定。開くときと同じく、待ちはアプリにつき1回）。
            foreach (var group in groups)
            {
                var windowsOfApp = group.ToList();
                var coolTime = ComputeCloseCoolTime(windowsOfApp.FirstOrDefault(NativeMethods.IsWindow), logPrefix);
                pending.AddRange(await CloseWindowsSequentiallyAsync(windowsOfApp, logPrefix, progress, cancellationToken));
                if (coolTime > TimeSpan.Zero && !cancellationToken.IsCancellationRequested)
                    await Task.Delay(coolTime, cancellationToken).ContinueWith(_ => { });
            }

            var remaining = pending.Where(IsStillOpenAfterClose).ToList();
            progress?.SetPhase(CloseWindowsProgress.Phases.WaitingForClose);
            progress?.SetClosed(closedBefore + targeted.Count - remaining.Count);

            int previousRemainingCount = remaining.Count;
            int unchangedRounds = 0;
            while (remaining.Count > 0 && unchangedRounds < maxUnchangedRounds &&
                   !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(pollIntervalMs);

                remaining = remaining.Where(IsStillOpenAfterClose).ToList();
                progress?.SetClosed(closedBefore + targeted.Count - remaining.Count);

                if (remaining.Count == previousRemainingCount)
                    unchangedRounds++;
                else
                    unchangedRounds = 0;
                previousRemainingCount = remaining.Count;
            }

            int awaitingUserCount = 0;
            foreach (var hWnd in remaining)
            {
                bool awaitingUser = IsAwaitingUserResponse(hWnd);
                if (awaitingUser)
                    awaitingUserCount++;

                using var process = GetProcessForWindow(hWnd);
                ExecutionLogger.Warn(
                    $"{logPrefix}: still open hwnd=0x{hWnd.ToInt64():X} process={process?.ProcessName} " +
                    $"reason={(awaitingUser ? "waiting-for-user" : cancellationToken.IsCancellationRequested ? "cancelled" : "no-response")} " +
                    $"title=\"{GetCurrentWindowTitle(hWnd)}\"");
            }

            int closedCount = targeted.Count - remaining.Count;
            ExecutionLogger.Info(
                $"{logPrefix}: completed requested={targeted.Count} closed={closedCount} " +
                $"stillOpen={remaining.Count} awaitingUser={awaitingUserCount} " +
                $"cancelled={cancellationToken.IsCancellationRequested}");
            WatchLateClosedWindows(remaining, logPrefix);
            WatchProcessResponsiveness(groups.Select(group => group.Key).ToList(), logPrefix);
            WatchProcessExit(groups.Select(group => group.Key).ToList(), logPrefix);
            return (targeted.Count, closedCount, remaining.Count, awaitingUserCount);
        }

        /// <summary>
        /// 同じ動作単位に属する窓を、1件ずつ閉じる。1件へ指示を出したら実際に閉じるまで
        /// 見届けてから次へ進み、閉じないまま待ち時間を過ぎた窓は残ったものとして返す。
        /// 利用者の応答を待つ画面（保存の確認など）が出ている窓へは指示を送らず、
        /// 応答待ちとして残す。
        /// 送り直しや長い待機は効果が無かったため行わない（2026-09-22実機確認：
        /// LibreOfficeの一部の窓は、閉じる処理をしている間は3回送り直しても90秒待っても
        /// 応答せず、処理が終わってから動き出した。別のプログラムから同じ指示を送ると
        /// すぐ閉じるため、原因は未特定のまま保留）。
        /// </summary>
        private static async Task<List<IntPtr>> CloseWindowsSequentiallyAsync(
            IReadOnlyList<IntPtr> windows, string logPrefix,
            CloseWindowsProgress? progress, CancellationToken cancellationToken)
        {
            const int maxPasses = 1;
            const int firstPassTimeoutMs = 3000;
            const int retryPassTimeoutMs = 2000;
            const int checkIntervalMs = 200;

            var pending = windows.ToList();
            bool processWindowsLogged = false;
            int sentInGroup = 0;
            for (int pass = 1; pass <= maxPasses && pending.Count > 0; pass++)
            {
                int perWindowTimeoutMs = pass == 1 ? firstPassTimeoutMs : retryPassTimeoutMs;
                var stillOpen = new List<IntPtr>();

                foreach (var hWnd in pending)
                {
                    if (!NativeMethods.IsWindow(hWnd))
                        continue;

                    string title = GetCurrentWindowTitle(hWnd);
                    // 中止を受けた後は、新しい閉じる指示を送らない。
                    if (cancellationToken.IsCancellationRequested)
                    {
                        ExecutionLogger.Warn(
                            $"{logPrefix}: close not sent by cancel hwnd=0x{hWnd.ToInt64():X} title=\"{title}\"");
                        stillOpen.Add(hWnd);
                        continue;
                    }

                    if (IsAwaitingUserResponse(hWnd))
                    {
                        ExecutionLogger.Warn(
                            $"{logPrefix}: waiting for user response hwnd=0x{hWnd.ToInt64():X} " +
                            $"title=\"{title}\" ownedWindow={HasBlockingOwnedWindow(hWnd)}");
                        stillOpen.Add(hWnd);
                        continue;
                    }

                    // 同じアプリの窓を続けて閉じるときは、前の窓を閉じた後の画面が落ち着いてから次を閉じる。
                    // 0.2秒おきに続けて閉じると、最後に閉じた文書の後片付けが残り、次の起動で回復画面が
                    // 出る（2026-10-02実機：LibreOffice 10件の最後の.odb、2026-10-05実機：.odbを含まない
                    // 6件の最後の.docxでも2回とも発生）。打ち切り後の画面変化の確認と同じく、0.5秒おきに
                    // 画面全体を見比べ、2回続けて変化が無ければ進む（6回まで。2026-10-05利用者指定）。
                    if (sentInGroup > 0)
                        await WaitForScreenQuietBeforeNextCloseAsync(hWnd, logPrefix, cancellationToken);

                    using (var process = GetProcessForWindow(hWnd))
                    {
                        ExecutionLogger.Info(
                            $"{logPrefix}: closing pass={pass} hwnd=0x{hWnd.ToInt64():X} " +
                            $"process={process?.ProcessName} title=\"{title}\"");
                    }

                    ExecutionLogger.Info(
                        $"{logPrefix}: close state before hwnd=0x{hWnd.ToInt64():X} {DescribeCloseState(hWnd)}");
                    NativeMethods.PostMessage(hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    sentInGroup++;

                    int waited = 0;
                    while (IsStillOpenAfterClose(hWnd) && waited < perWindowTimeoutMs &&
                           !cancellationToken.IsCancellationRequested)
                    {
                        await Task.Delay(checkIntervalMs);
                        waited += checkIntervalMs;
                    }

                    if (IsStillOpenAfterClose(hWnd))
                    {
                        ExecutionLogger.Warn(
                            $"{logPrefix}: close state after wait hwnd=0x{hWnd.ToInt64():X} waitedMs={waited} " +
                            DescribeCloseState(hWnd));
                        // 同じ動作単位で最初に閉じなかった時点の、相手の窓の全体像を1回だけ残す。
                        if (!processWindowsLogged)
                        {
                            processWindowsLogged = true;
                            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                            ExecutionLogger.Warn(
                                $"{logPrefix}: process windows at first no-close pid={processId} " +
                                DescribeProcessWindows(processId));
                        }
                        stillOpen.Add(hWnd);
                    }
                    else
                    {
                        ExecutionLogger.Info(
                            $"{logPrefix}: closed hwnd=0x{hWnd.ToInt64():X} waitedMs={waited} hiddenOnly={NativeMethods.IsWindow(hWnd)}");
                        progress?.AddClosed();
                    }
                }

                pending = stillOpen.Where(IsStillOpenAfterClose).ToList();
            }

            return pending;
        }

        // 同じアプリの次の窓を閉じる前に、画面全体を0.5秒おきに見比べ、2回続けて変化が無くなるまで待つ
        // （6回まで）。見比べる動作の分だけ、1回の間隔は0.5秒より少し長くなる。
        private static async Task WaitForScreenQuietBeforeNextCloseAsync(
            IntPtr nextWindow, string logPrefix, CancellationToken cancellationToken)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            string lastSignature = StillnessProbe.TakeSignature();
            int checks = 0;
            int quietChecks = 0;
            while (quietChecks < PostCapScreenQuietChecks && checks < PostCapScreenMaxChecks &&
                   !cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(500, cancellationToken).ContinueWith(_ => { });
                if (cancellationToken.IsCancellationRequested)
                    break;
                string signature = StillnessProbe.TakeSignature();
                checks++;
                quietChecks = string.Equals(signature, lastSignature, StringComparison.Ordinal) ? quietChecks + 1 : 0;
                lastSignature = signature;
            }

            ExecutionLogger.Info(
                $"{logPrefix}: screen quiet wait before next close hwnd=0x{nextWindow.ToInt64():X} " +
                $"reason={(quietChecks >= PostCapScreenQuietChecks ? "screen-quiet" : cancellationToken.IsCancellationRequested ? "cancelled" : "max-checks")} " +
                $"checks={checks} elapsedMs={stopwatch.ElapsedMilliseconds}");
        }

        private static string GetProcessNameOrEmpty(uint processId)
        {
            try
            {
                using var process = Process.GetProcessById((int)processId);
                return process.ProcessName;
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static TimeSpan ComputeCloseCoolTime(IntPtr hWnd, string logPrefix)
        {
            if (hWnd == IntPtr.Zero)
                return TimeSpan.Zero;

            using var process = GetProcessForWindow(hWnd);
            string processName = process?.ProcessName ?? string.Empty;
            if (processName.Length == 0)
                return TimeSpan.Zero;

            // 一覧は記録時のプロセス名で持つため、別表記の同じアプリ（soffice / soffice.bin）も探す。
            string key = AppLaunchProfileStore.GetAll()
                .Select(e => e.ProcessName)
                .FirstOrDefault(name => WindowClassifier.AreEquivalentProcessNames(name, processName))
                ?? processName;
            var coolTime = WaitWeights.Span(
                AppLaunchProfileStore.GetRequiredStableSpan(key) * 0.1,
                WaitWeights.CloseInterval);
            ExecutionLogger.Info(
                $"{logPrefix}: close cool time process={processName} launchProfileKey={key} " +
                $"coolTimeMs={(long)coolTime.TotalMilliseconds}");
            return coolTime;
        }

        /// <summary>
        /// 閉じる指示の前後で、相手の窓と本アプリ側の窓の状態を1行にまとめる。
        /// LibreOfficeの窓が本アプリの処理が終わるまで閉じない問題（2026-09-22保留、
        /// 2026-09-25全件に悪化）で、どちらが止まっているかを分けるための記録。
        /// 相手の窓へは何も送らず、読み取りだけで済ませる。
        /// </summary>
        private static string DescribeCloseState(IntPtr hWnd)
        {
            IntPtr foreground = NativeMethods.GetForegroundWindow();
            string foregroundProcess = string.Empty;
            if (foreground != IntPtr.Zero)
            {
                using var foregroundOwner = GetProcessForWindow(foreground);
                foregroundProcess = foregroundOwner?.ProcessName ?? string.Empty;
            }

            // 本アプリの見えている窓（最前面かどうか、応答不能かどうか）を並べる。
            uint ownProcessId = (uint)Environment.ProcessId;
            var ownWindows = new List<string>();
            NativeMethods.EnumWindows((ownHandle, _) =>
            {
                NativeMethods.GetWindowThreadProcessId(ownHandle, out uint processId);
                if (processId != ownProcessId || !NativeMethods.IsWindowVisible(ownHandle))
                    return true;

                var className = new System.Text.StringBuilder(256);
                NativeMethods.GetClassName(ownHandle, className, className.Capacity);
                long exStyle = NativeMethods.GetWindowLongPtr(ownHandle, NativeMethods.GWL_EXSTYLE).ToInt64();
                ownWindows.Add(
                    $"0x{ownHandle.ToInt64():X}" +
                    $"{((exStyle & NativeMethods.WS_EX_TOPMOST) != 0 ? ":topmost" : string.Empty)}" +
                    $"{(NativeMethods.IsHungAppWindow(ownHandle) ? ":hung" : string.Empty)}" +
                    $":\"{GetCurrentWindowTitle(ownHandle)}\"({className})");
                return true;
            }, IntPtr.Zero);

            return $"targetHung={NativeMethods.IsHungAppWindow(hWnd)} " +
                $"targetEnabled={NativeMethods.IsWindowEnabled(hWnd)} " +
                $"foreground=0x{foreground.ToInt64():X}({foregroundProcess}) " +
                $"ownWindows=[{string.Join(", ", ownWindows)}]";
        }

        /// <summary>
        /// 閉じる処理が終わった時点で残っていた窓を、しばらく見届けて閉じた時刻をログへ残す。
        /// 処理の終了（進行表示が消える時点）の後に閉じ始めるかを確かめる記録で、
        /// 閉じる指示の送り直しや待ちの延長はしない。
        /// </summary>
        private static void WatchLateClosedWindows(IReadOnlyList<IntPtr> remaining, string logPrefix)
        {
            if (remaining.Count == 0)
                return;

            var watchList = remaining.ToList();
            _ = Task.Run(async () =>
            {
                const int watchLimitMs = 60000;
                const int watchIntervalMs = 200;
                var clock = Stopwatch.StartNew();
                ExecutionLogger.Info($"{logPrefix}: late close watch start windows={watchList.Count}");
                try
                {
                    while (watchList.Count > 0 && clock.ElapsedMilliseconds < watchLimitMs)
                    {
                        await Task.Delay(watchIntervalMs);
                        foreach (var closedHandle in watchList.Where(h => !IsStillOpenAfterClose(h)).ToList())
                        {
                            watchList.Remove(closedHandle);
                            ExecutionLogger.Info(
                                $"{logPrefix}: late closed hwnd=0x{closedHandle.ToInt64():X} " +
                                $"afterWatchStartMs={clock.ElapsedMilliseconds}");
                        }
                    }

                    ExecutionLogger.Info(
                        $"{logPrefix}: late close watch end stillOpen={watchList.Count} " +
                        $"elapsedMs={clock.ElapsedMilliseconds}");
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn($"{logPrefix}: late close watch failed: {ex.Message}");
                }
            });
        }

        /// <summary>
        /// 閉じる処理を終えた後も、閉じる指示を送った動作単位がしばらく応答しているかを
        /// 見届け、応答しなくなった時刻と戻った時刻をログへ残す。LibreOfficeの窓を閉じた
        /// 十数秒後に同じLibreOfficeが応答しなくなり、続けて閉じた別のプロフィールの窓が
        /// 1件も閉じなかった問題（2026-09-26）で、応答しなくなった時点を確かめる記録。
        /// 相手の窓へは何も送らず、読み取りだけで済ませる。
        /// </summary>
        /// <summary>
        /// 閉じた窓のプログラムが、窓を閉じた後にいつ・どう終わったかをログへ残す（調査用）。
        /// 窓が全部閉じても本体は裏で後片付けを続けることがあり、その途中で次の起動が来ると
        /// 次回に回復画面が出ることがある（2026-10-02：「選択を閉じる」では正常に閉じたのに、
        /// 次の復元でLibreOfficeの回復画面が出た）。終わった時刻と終了コード（0以外は異常終了）、
        /// 時間内に終わらなかった場合はその旨を残す。判定や動きには使わない。
        /// </summary>
        private static void WatchProcessExit(IReadOnlyList<uint> processIds, string logPrefix)
        {
            if (processIds.Count == 0)
                return;

            _ = Task.Run(async () =>
            {
                const int watchLimitMs = 120000;
                const int watchIntervalMs = 250;
                var clock = Stopwatch.StartNew();
                var watched = new List<(uint Id, Process Process, string Name)>();
                try
                {
                    foreach (uint processId in processIds.Distinct())
                    {
                        try
                        {
                            var process = Process.GetProcessById((int)processId);
                            // 終了コードを後で読めるよう、ここで一度状態を問い合わせて掴んでおく。
                            if (process.HasExited)
                            {
                                ExecutionLogger.Info(
                                    $"{logPrefix}: process exit watch pid={processId} already exited " +
                                    $"exitCode={TryGetExitCode(process)}");
                                process.Dispose();
                                continue;
                            }
                            watched.Add((processId, process, process.ProcessName));
                            ExecutionLogger.Info(
                                $"{logPrefix}: process exit watch start pid={processId} name={process.ProcessName}");
                        }
                        catch (ArgumentException)
                        {
                            ExecutionLogger.Info(
                                $"{logPrefix}: process exit watch pid={processId} not found at close end");
                        }
                    }

                    while (watched.Count > 0 && clock.ElapsedMilliseconds < watchLimitMs)
                    {
                        foreach (var item in watched.ToList())
                        {
                            if (!item.Process.HasExited)
                                continue;
                            watched.Remove(item);
                            ExecutionLogger.Info(
                                $"{logPrefix}: process exit watch pid={item.Id} name={item.Name} exited " +
                                $"afterCloseEndMs={clock.ElapsedMilliseconds} exitCode={TryGetExitCode(item.Process)}");
                            item.Process.Dispose();
                        }
                        await Task.Delay(watchIntervalMs);
                    }

                    foreach (var item in watched)
                    {
                        ExecutionLogger.Info(
                            $"{logPrefix}: process exit watch pid={item.Id} name={item.Name} still running " +
                            $"afterCloseEndMs={clock.ElapsedMilliseconds} {DescribeProcessWindows(item.Id)}");
                        item.Process.Dispose();
                    }
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn($"{logPrefix}: process exit watch failed: {ex.Message}");
                }
            });
        }

        private static string TryGetExitCode(Process process)
        {
            try
            {
                return process.ExitCode.ToString();
            }
            catch (Exception ex)
            {
                return $"unknown({ex.GetType().Name})";
            }
        }

        // 起動対象のアプリのプログラムがいくつ動いているか（調査用）。記録された実行
        // ファイル名と、記録されたプロセス名の両方で数える（LibreOfficeは起動役と本体で
        // 名前が違う）。
        private static IEnumerable<string> GetAppProcessNames(ProfileEntry entry)
        {
            var names = new List<string> { entry.ProcessName };
            if (!string.IsNullOrWhiteSpace(entry.ProcessPath))
            {
                string fileName = Path.GetFileName(AppPaths.ExpandUserPath(entry.ProcessPath));
                if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    fileName = fileName[..^4];
                names.Add(fileName);
            }
            return names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        // 起動したプログラムが終わらずに残っているか。Windowsアプリは起動を頼んだときに
        // 返ったプログラムを、それ以外はアプリのプログラム名で見る。
        private static bool IsAppProgramRunning(ProfileEntry entry)
        {
            if (ActivatedWindowsAppProcessIds.TryGetValue(entry, out uint pid) && pid != 0)
            {
                try
                {
                    using var process = Process.GetProcessById((int)pid);
                    return !process.HasExited;
                }
                catch (Exception)
                {
                    return false;
                }
            }
            foreach (string name in GetAppProcessNames(entry))
            {
                var processes = Process.GetProcessesByName(name);
                foreach (var process in processes)
                    process.Dispose();
                if (processes.Length > 0)
                    return true;
            }
            return false;
        }

        private static string DescribeAppProcesses(ProfileEntry entry)
        {
            var parts = new List<string>();
            foreach (string name in GetAppProcessNames(entry))
            {
                var processes = Process.GetProcessesByName(name);
                try
                {
                    parts.Add($"{name}={processes.Length}[{string.Join(",", processes.Select(p => p.Id).OrderBy(id => id))}]");
                }
                finally
                {
                    foreach (var process in processes)
                        process.Dispose();
                }
            }
            return string.Join(" ", parts);
        }

        private static void WatchProcessResponsiveness(IReadOnlyList<uint> processIds, string logPrefix)
        {
            if (processIds.Count == 0)
                return;

            var watchList = processIds.Distinct().ToList();
            _ = Task.Run(async () =>
            {
                const int watchLimitMs = 60000;
                const int watchIntervalMs = 500;
                var clock = Stopwatch.StartNew();
                var lastHung = new Dictionary<uint, bool>();
                try
                {
                    while (watchList.Count > 0 && clock.ElapsedMilliseconds < watchLimitMs)
                    {
                        foreach (uint processId in watchList.ToList())
                        {
                            IntPtr probe = FindVisibleWindowOfProcess(processId);
                            if (probe == IntPtr.Zero)
                            {
                                watchList.Remove(processId);
                                ExecutionLogger.Info(
                                    $"{logPrefix}: responsiveness watch pid={processId} no visible windows " +
                                    $"afterCloseEndMs={clock.ElapsedMilliseconds}");
                                continue;
                            }

                            bool hung = NativeMethods.IsHungAppWindow(probe);
                            if (!lastHung.TryGetValue(processId, out bool previous))
                            {
                                lastHung[processId] = hung;
                                ExecutionLogger.Info(
                                    $"{logPrefix}: responsiveness watch start pid={processId} hung={hung}");
                                continue;
                            }

                            if (hung == previous)
                                continue;

                            lastHung[processId] = hung;
                            if (hung)
                            {
                                ExecutionLogger.Warn(
                                    $"{logPrefix}: responsiveness watch pid={processId} became hung " +
                                    $"afterCloseEndMs={clock.ElapsedMilliseconds} {DescribeProcessWindows(processId)}");
                            }
                            else
                            {
                                ExecutionLogger.Info(
                                    $"{logPrefix}: responsiveness watch pid={processId} responding again " +
                                    $"afterCloseEndMs={clock.ElapsedMilliseconds}");
                            }
                        }

                        await Task.Delay(watchIntervalMs);
                    }

                    foreach (uint processId in watchList)
                    {
                        ExecutionLogger.Info(
                            $"{logPrefix}: responsiveness watch end pid={processId} " +
                            $"hung={(lastHung.TryGetValue(processId, out bool hung) && hung)} " +
                            $"elapsedMs={clock.ElapsedMilliseconds}");
                    }
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn($"{logPrefix}: responsiveness watch failed: {ex.Message}");
                }
            });
        }

        private static IntPtr FindVisibleWindowOfProcess(uint processId)
        {
            IntPtr found = IntPtr.Zero;
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint owner);
                if (owner != processId || !NativeMethods.IsWindowVisible(hWnd))
                    return true;

                found = hWnd;
                return false;
            }, IntPtr.Zero);
            return found;
        }

        /// <summary>
        /// 指定した動作単位が持つ最上位の窓を、見えない窓や確認画面のような小さな窓も
        /// 含めて1行にまとめる。閉じる指示が効かないときに、相手が別の画面を出して
        /// 止まっているのかを見分けるための記録。読み取りだけで済ませる。
        /// </summary>
        private static string DescribeProcessWindows(uint processId)
        {
            const int maxListed = 40;
            var windows = new List<string>();
            int total = 0;
            int visible = 0;
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint owner);
                if (owner != processId)
                    return true;

                total++;
                bool isVisible = NativeMethods.IsWindowVisible(hWnd);
                if (isVisible)
                    visible++;
                if (windows.Count >= maxListed)
                    return true;

                var className = new System.Text.StringBuilder(256);
                NativeMethods.GetClassName(hWnd, className, className.Capacity);
                IntPtr ownerWindow = NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER);
                windows.Add(
                    $"0x{hWnd.ToInt64():X}" +
                    $":{(isVisible ? "visible" : "hidden")}" +
                    $"{(NativeMethods.IsWindowEnabled(hWnd) ? string.Empty : ":disabled")}" +
                    $"{(NativeMethods.IsHungAppWindow(hWnd) ? ":hung" : string.Empty)}" +
                    $"{(ownerWindow != IntPtr.Zero ? $":owner=0x{ownerWindow.ToInt64():X}" : string.Empty)}" +
                    $":\"{GetCurrentWindowTitle(hWnd)}\"({className})");
                return true;
            }, IntPtr.Zero);

            return $"total={total} visible={visible} windows=[{string.Join(", ", windows)}]";
        }

        /// <summary>
        /// Step 2でプロフィールと内容を確認済みの管理ウィンドウを、配置後に再確認する。
        /// 狭いChromeウィンドウではプロフィールボタンが隠れ、ウィンドウ単位の
        /// プロフィール再取得だけが一時的に失敗するため、同じ管理ハンドルについては
        /// 実行ファイルと表示中URLを確認する。初回割り当てには使用しない。
        /// </summary>
        private static bool ConfirmedManagedWindowContentMatchesEntry(
            ProfileEntry entry,
            IntPtr hWnd,
            out bool urlReadTimedOut)
        {
            urlReadTimedOut = false;
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
                return false;

            if (!WindowClassifier.IsBrowserProcess(entry.ProcessName))
                return WindowContentMatchesEntry(entry, hWnd);

            using var process = GetProcessForWindow(hWnd);
            if (process == null)
                return false;

            string processPath;
            try
            {
                processPath = process.MainModule?.FileName ?? string.Empty;
            }
            catch
            {
                return false;
            }

            if (!processPath.Equals(AppPaths.ExpandUserPath(entry.ProcessPath), StringComparison.OrdinalIgnoreCase))
                return false;

            string? target = GetPrimaryTarget(entry);
            string? currentUrl = BrowserUrlCapturer.GetUrlForComparison(hWnd, entry.ProcessName, out urlReadTimedOut);
            // 時間切れの空を、URLの無い窓として一致させない。
            if (urlReadTimedOut)
                return false;
            // 記録どおりの重なりで完全に覆われた窓は、アドレスが空で返ることがある。
            if (string.IsNullOrWhiteSpace(currentUrl) && !string.IsNullOrWhiteSpace(target))
                currentUrl = ReadUrlAfterUncovering(entry, hWnd);
            // URLの無い記録は、URLの無い窓とだけ一致させる（理由はStep1の判定と同じ）。
            if (string.IsNullOrWhiteSpace(target))
                return string.IsNullOrWhiteSpace(currentUrl);

            return !string.IsNullOrWhiteSpace(currentUrl) && AcceptsBrowserUrl(entry, hWnd, currentUrl, target);
        }

        private static string DescribeBrowserWindow(ProfileEntry entry, IntPtr hWnd)
        {
            using var process = GetProcessForWindow(hWnd);
            string actualPath = string.Empty;
            string actualProfile = string.Empty;
            int pid = 0;
            if (process != null)
            {
                pid = process.Id;
                try { actualPath = process.MainModule?.FileName ?? string.Empty; } catch { }

                // Chromeはウィンドウ管理プロセスが複数ウィンドウで共有され得るため、
                // プロセスのコマンドラインからプロファイルを推定する方式（GetProcessProfileDirectory）は
                // ウィンドウ単位の識別として信頼できない。ウィンドウのアバターボタンを直接読む
                // UI Automation方式（BrowserWindowMatchesEntryIdentityと同じ経路）に統一する。
                var identity = GetWindowProfileIdentity(entry, hWnd);
                actualProfile = identity.ProfileDirectory
                    ?? identity.ProfileName
                    ?? GetProcessProfileDirectory(process)
                    ?? "Default";
            }

            return $"hwnd=0x{hWnd.ToInt64():X} pid={pid} exe=\"{actualPath}\" " +
                   $"actualProfile=\"{actualProfile}\" expectedExe=\"{entry.ProcessPath}\" " +
                   $"expectedProfile=\"{entry.ChromeProfileDirectory}\" title=\"{GetCurrentWindowTitle(hWnd)}\"";
        }

        /// <summary>
        /// 対象ごとの判定とは別に、画面全体に何が開いていたかをそのまま記録する。
        /// 実行前(1.1直後)と実行後(finally)を対で残す（2026-09-12指摘）。
        /// </summary>
        private static WindowSnapshotOverviewRecord BuildOverviewRecord(
            string stage, ScreenCapturer.CaptureResult capture)
        {
            return new WindowSnapshotOverviewRecord
            {
                Stage = stage,
                CapturedAt = DateTime.Now,
                Windows = capture.Entries.Select(e => new WindowOverviewEntryRecord
                {
                    ProcessName = e.ProcessName,
                    Title = e.CapturedWindowTitle ?? string.Empty,
                    File = e.FilePath ?? string.Empty,
                    BrowserProfile = e.ChromeProfileDirectory ?? string.Empty,
                    BrowserAccount = e.ChromeProfileName ?? string.Empty,
                    WindowState = e.WindowState,
                    Monitor = e.Monitor ?? 0
                }).ToList()
            };
        }

        /// <summary>
        /// 実行がどう終わっても(正常終了・例外・中断)必ず1回、終了時点の画面を記録する。
        /// 再現処理の結果には影響させないため、失敗はログ警告に留める。
        /// 画面上の全ウインドウを列挙して、実行ファイル名・タイトル・表示状態・配置先画面を
        /// 残すが、表示内容(ファイル・URL・ブラウザーのアカウント)は読み直さない。
        /// 以前は状況抽出と同じ全画面の取り直しを行っており、復元対象外のウインドウまで
        /// 表示内容を読むため1回6〜25秒かかっていた(2026-09-18実機ログ。中止時は最大39秒)。
        /// 復元対象のうちステップ5で確認済みのものは、確認済みの記録値を内容として残す。
        /// </summary>
        private static void RecordExecutionAfterSnapshot(
            WindowSnapshotRecorder recorder,
            IReadOnlyDictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            ReproductionProgressService reproductionProgress,
            bool cancelled)
        {
            try
            {
                var stopwatch = Stopwatch.StartNew();
                var overview = BuildLightOverviewRecord(
                    entryHandles, reproductionProgress,
                    cancelled ? "after_execution_cancelled" : "after_execution");
                recorder.RecordOverview(overview);
                ExecutionLogger.Info(
                    $"After-execution snapshot recorded stage={overview.Stage} " +
                    $"windows={overview.Windows.Count} " +
                    $"confirmedContent={overview.Windows.Count(window => window.ContentSource == "step5_confirmed")} " +
                    $"elapsedMs={stopwatch.ElapsedMilliseconds} (window contents not re-read)");
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"After-execution window snapshot failed: {ex.Message}");
            }
        }

        private static WindowSnapshotOverviewRecord BuildLightOverviewRecord(
            IReadOnlyDictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            ReproductionProgressService reproductionProgress,
            string stage)
        {
            var screens = GetOrderedScreens();
            var managedEntries = new Dictionary<IntPtr, ProfileEntry>();
            foreach (var pair in entryHandles)
            {
                if (pair.Value.hWnd != IntPtr.Zero && !managedEntries.ContainsKey(pair.Value.hWnd))
                    managedEntries[pair.Value.hWnd] = pair.Key;
            }

            var handles = new List<IntPtr>();
            uint currentProcessId = (uint)Environment.ProcessId;
            NativeMethods.EnumWindows((hWnd, lParam) =>
            {
                if (!NativeMethods.IsWindowVisible(hWnd))
                    return true;
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                if (processId == currentProcessId)
                    return true;
                if (managedEntries.ContainsKey(hWnd))
                {
                    handles.Add(hWnd);
                    return true;
                }
                try
                {
                    using var process = Process.GetProcessById((int)processId);
                    if (ScreenCapturer.IsEligibleCaptureWindow(hWnd, process.ProcessName, allowInvisible: false))
                        handles.Add(hWnd);
                }
                catch
                {
                }
                return true;
            }, IntPtr.Zero);

            // 管理下のウインドウが最小化等で列挙から漏れても記録から落とさない。
            foreach (var hWnd in managedEntries.Keys)
            {
                if (!handles.Contains(hWnd) && NativeMethods.IsWindow(hWnd))
                    handles.Add(hWnd);
            }

            var windows = new List<WindowOverviewEntryRecord>();
            foreach (var hWnd in handles)
            {
                string processName = string.Empty;
                try
                {
                    using var process = GetProcessForWindow(hWnd);
                    if (process != null)
                        processName = process.ProcessName;
                }
                catch
                {
                }

                var bounds = WindowHelper.GetStableWindowBounds(hWnd);
                int monitor = 0;
                for (int index = 0; index < screens.Length; index++)
                {
                    if (screens[index].Bounds.Contains(
                            bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2))
                    {
                        monitor = index + 1;
                        break;
                    }
                }

                var record = new WindowOverviewEntryRecord
                {
                    ProcessName = processName,
                    Title = GetCurrentWindowTitle(hWnd),
                    WindowState = NormalizeWindowState(WindowHelper.GetWindowState(hWnd)),
                    Monitor = monitor,
                    ContentSource = "not_read"
                };
                if (managedEntries.TryGetValue(hWnd, out var entry) &&
                    reproductionProgress.IsStep5Confirmed(entry))
                {
                    record.File = GetPrimaryTarget(entry) ?? string.Empty;
                    record.BrowserProfile = entry.ChromeProfileDirectory ?? string.Empty;
                    record.BrowserAccount = entry.ChromeProfileName ?? string.Empty;
                    record.ContentSource = "step5_confirmed";
                }
                windows.Add(record);
            }

            return new WindowSnapshotOverviewRecord
            {
                Stage = stage,
                CapturedAt = DateTime.Now,
                Windows = windows
            };
        }

        private static WindowSnapshotEntryRecord? LogWindowCandidateSnapshot(
            ProfileEntry entry,
            IEnumerable<IntPtr> candidateHandles,
            HashSet<IntPtr> alreadyClaimed,
            Dictionary<uint, string> commandLineCache,
            string stage,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? browserSnapshots = null,
            WindowSnapshotRecorder? snapshotRecorder = null,
            int recordNumber = 0)
        {
            var handles = candidateHandles.Distinct().ToList();
            string target = GetPrimaryTarget(entry) ?? string.Empty;
            ExecutionLogger.Info(
                $"Window candidate snapshot stage={stage} rawCount={handles.Count} " +
                $"claimedCount={handles.Count(alreadyClaimed.Contains)} target=\"{target}\" {DescribeEntry(entry)}");

            var snapshotEntry = snapshotRecorder == null ? null : new WindowSnapshotEntryRecord
            {
                RecordNumber = recordNumber,
                Stage = stage,
                ProcessName = entry.ProcessName,
                Target = target,
                RawCandidateCount = handles.Count,
                ClaimedCandidateCount = handles.Count(alreadyClaimed.Contains)
            };

            foreach (var hWnd in handles)
            {
                try
                {
                    bool visible = NativeMethods.IsWindowVisible(hWnd);
                    bool claimed = alreadyClaimed.Contains(hWnd);
                    NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                    using var process = GetProcessForWindow(hWnd);
                    string processPath = string.Empty;
                    if (process != null)
                    {
                        try { processPath = process.MainModule?.FileName ?? string.Empty; } catch { }
                    }

                    string title = GetCurrentWindowTitle(hWnd);
                    NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT rect);
                    string bounds = $"{{X={rect.Left},Y={rect.Top},Width={rect.Right - rect.Left},Height={rect.Bottom - rect.Top}}}";
                    bool identityApplicable = WindowClassifier.IsBrowserProcess(entry.ProcessName) ||
                                              LaunchKinds.IsWindowsApp(entry);
                    bool identityMatch = true;
                    string? comparisonValue = null;
                    bool? contentMatch = null;
                    string? actualProfileDirectory = null;
                    string? actualProfileName = null;

                    if (WindowClassifier.IsBrowserProcess(entry.ProcessName))
                    {
                        identityMatch = BrowserWindowMatchesEntryIdentity(
                            entry, hWnd, browserSnapshots, out actualProfileDirectory, out actualProfileName);
                        comparisonValue = GetBrowserUrlForComparison(hWnd, entry.ProcessName, browserSnapshots);
                        contentMatch = string.IsNullOrWhiteSpace(target)
                            ? null
                            : identityMatch && !string.IsNullOrWhiteSpace(comparisonValue) &&
                              UrlsMatch(comparisonValue, target);
                    }
                    else if (LaunchKinds.IsWindowsApp(entry))
                    {
                        identityMatch = WindowMatchesEntryIdentity(entry, hWnd);
                        comparisonValue = title;
                        contentMatch = identityMatch;
                    }
                    else if (WindowClassifier.IsNotepad(entry))
                    {
                        var inspection = TabConsolidator.InspectTargetTabs(
                            hWnd, entry.ProcessName, title, new[] { target });
                        string matchedTab = inspection.TargetTabNames.TryGetValue(
                            target, out var tabName) ? tabName : string.Empty;
                        comparisonValue =
                            $"tabCount={inspection.TabCount};matchedTab=\"{matchedTab}\";" +
                            $"inspectionReason=\"{inspection.Reason}\"";
                        contentMatch = inspection.IsConfirmed;
                    }
                    else if (entry.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
                    {
                        comparisonValue = ScreenCapturer.GetExplorerFolderPath(hWnd, "復元");
                        contentMatch = string.IsNullOrWhiteSpace(target)
                            ? null
                            : !string.IsNullOrWhiteSpace(comparisonValue) &&
                              NormalizeFolderPath(comparisonValue).Equals(
                                  NormalizeFolderPath(target), StringComparison.OrdinalIgnoreCase);
                    }
                    else if (WindowClassifier.IsLibreOfficeProcess(entry.ProcessName))
                    {
                        comparisonValue = title;
                        contentMatch = string.IsNullOrWhiteSpace(target)
                            ? null
                            : LibreOfficeWindowTitleMatchesEntry(entry, hWnd);
                    }
                    else if (!string.IsNullOrWhiteSpace(target) &&
                             commandLineCache.TryGetValue(processId, out var commandLine))
                    {
                        string? extractedPath = CommandLineParser.ExtractFilePath(
                            commandLine, processPath, "復元", targetApp: entry.ProcessName);
                        comparisonValue = string.IsNullOrWhiteSpace(extractedPath)
                            ? title
                            : extractedPath;
                        string expectedFileName = Path.GetFileName(target);
                        contentMatch = (!string.IsNullOrWhiteSpace(extractedPath) &&
                                         (extractedPath.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                                          extractedPath.Equals(Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))) ||
                                        (!string.IsNullOrWhiteSpace(expectedFileName) &&
                                         WindowClassifier.TitleContainsFileName(title, expectedFileName));
                    }

                    string identityResult = !identityApplicable
                        ? "not-applicable"
                        : identityMatch ? "match" : "mismatch";
                    string contentResult = contentMatch.HasValue
                        ? contentMatch.Value ? "match" : "mismatch"
                        : "not-applicable";
                    string decision = claimed
                        ? "excluded_already_claimed"
                        : identityApplicable && !identityMatch
                            ? "excluded_identity_mismatch"
                            : contentMatch.HasValue && !contentMatch.Value
                                ? "excluded_content_mismatch"
                                : !visible
                                    ? "excluded_invisible"
                                    : "eligible_candidate";
                    ExecutionLogger.Info(
                        $"Window candidate stage={stage} target=\"{target}\" " +
                        $"hwnd=0x{hWnd.ToInt64():X} pid={processId} " +
                        $"visible={visible} claimed={claimed} identity={identityResult} content={contentResult} " +
                        $"decision={decision} value=\"{comparisonValue}\" bounds={bounds} title=\"{title}\" " +
                        $"exe=\"{processPath}\" " +
                        $"expectedProfileDir=\"{entry.ChromeProfileDirectory}\" expectedProfileName=\"{entry.ChromeProfileName}\" " +
                        $"actualProfileDir=\"{actualProfileDirectory}\" actualProfileName=\"{actualProfileName}\"");

                    snapshotEntry?.Candidates.Add(new WindowSnapshotCandidateRecord
                    {
                        Hwnd = $"0x{hWnd.ToInt64():X}",
                        ProcessId = (int)processId,
                        Visible = visible,
                        Claimed = claimed,
                        Title = title,
                        ComparisonValue = comparisonValue,
                        ContentMatch = contentMatch,
                        ExclusionReason = decision
                    });
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn(
                        $"Window candidate diagnostic failed stage={stage} hwnd=0x{hWnd.ToInt64():X}: {ex.Message}");

                    snapshotEntry?.Candidates.Add(new WindowSnapshotCandidateRecord
                    {
                        Hwnd = $"0x{hWnd.ToInt64():X}",
                        ExclusionReason = $"diagnostic_failed: {ex.Message}"
                    });
                }
            }

            return snapshotEntry;
        }

        private static string FormatStartArguments(ProcessStartInfo startInfo)
        {
            if (startInfo.ArgumentList.Count > 0)
                return string.Join(" ", startInfo.ArgumentList.Select(value => $"\"{value}\""));
            return startInfo.Arguments;
        }

        private static double CalculateWindowMatchScore(ProfileEntry entry, IntPtr handle, Screen[] orderedScreens)
        {
            if (!WindowMatchesEntryIdentity(entry, handle))
                return double.MaxValue / 2;

            var capturedBounds = GetCapturedBounds(entry, orderedScreens);
            if (!capturedBounds.HasValue)
                return double.MaxValue / 4;

            NativeMethods.GetWindowRect(handle, out NativeMethods.RECT rect);
            int currentX = rect.Left;
            int currentY = rect.Top;
            int currentWidth = rect.Right - rect.Left;
            int currentHeight = rect.Bottom - rect.Top;

            // 最小化されている場合は、復元時の座標を使用してスコア計算を行う
            var placement = new NativeMethods.WINDOWPLACEMENT();
            placement.length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>();
            if (NativeMethods.GetWindowPlacement(handle, ref placement) && placement.showCmd == 2) // SW_SHOWMINIMIZED
            {
                currentX = placement.rcNormalPosition.Left;
                currentY = placement.rcNormalPosition.Top;
                currentWidth = placement.rcNormalPosition.Right - placement.rcNormalPosition.Left;
                currentHeight = placement.rcNormalPosition.Bottom - placement.rcNormalPosition.Top;
            }

            double distanceScore = Math.Sqrt(
                Math.Pow(capturedBounds.Value.X - currentX, 2) +
                Math.Pow(capturedBounds.Value.Y - currentY, 2) +
                Math.Pow(capturedBounds.Value.Width - currentWidth, 2) +
                Math.Pow(capturedBounds.Value.Height - currentHeight, 2));

            var targetScreen = ResolveScreen(entry, orderedScreens);
            bool sameScreen = false;
            if (targetScreen != null)
            {
                var currentScreen = Screen.FromHandle(handle);
                sameScreen = string.Equals(currentScreen.DeviceName, targetScreen.DeviceName, StringComparison.OrdinalIgnoreCase);
            }

            int titleLength = NativeMethods.GetWindowTextLength(handle);
            var titleBuilder = new System.Text.StringBuilder(titleLength + 1);
            if (titleLength > 0)
                NativeMethods.GetWindowText(handle, titleBuilder, titleBuilder.Capacity);
            var currentTitle = titleBuilder.ToString();

            bool sameTitle = string.Equals(currentTitle, entry.CapturedWindowTitle, StringComparison.OrdinalIgnoreCase);
            // Teams の場合、仮想タイトルの可能性を考慮して部分一致も許容
            if (!sameTitle && (entry.ProcessName.Equals("ms-teams", StringComparison.OrdinalIgnoreCase) || entry.ProcessName.Equals("Teams", StringComparison.OrdinalIgnoreCase)))
            {
                if ((currentTitle != null && currentTitle.Contains("Microsoft Teams")) || (entry.CapturedWindowTitle != null && entry.CapturedWindowTitle.Contains("Microsoft Teams")))
                    sameTitle = true;
            }

            var classNameBuilder = new System.Text.StringBuilder(256);
            NativeMethods.GetClassName(handle, classNameBuilder, classNameBuilder.Capacity);
            bool sameClassName = string.Equals(classNameBuilder.ToString(), entry.CapturedWindowClassName, StringComparison.OrdinalIgnoreCase);

            bool sameBrowserAccount = true;

            if (!string.IsNullOrWhiteSpace(entry.ChromeProfileDirectory) ||
                !string.IsNullOrWhiteSpace(entry.ChromeProfileName))
            {
                var identity = GetWindowProfileIdentity(entry, handle);
                sameBrowserAccount = BrowserAccountMatches(
                    entry,
                    identity.ProfileDirectory,
                    identity.ProfileName,
                    identity.ProfileName);
            }

            // スコアリングの重み付けを調整
            return distanceScore
                + (sameScreen ? 0 : 1_000_000_000d) // 画面が異なる場合のペナルティを大きく
                + (sameBrowserAccount ? 0 : 100_000_000d) // アカウントが異なる場合のペナルティ
                + (sameTitle ? 0 : 10_000_000d) // タイトルが異なる場合のペナルティ
                + (sameClassName ? 0 : 1_000_000d); // クラス名が異なる場合のペナルティ
        }

        private static Dictionary<ProfileEntry, IntPtr> AssignBestWindowHandles(
            List<ProfileEntry> entries,
            List<IntPtr> handles,
            Screen[] orderedScreens)
        {
            var assignments = new Dictionary<ProfileEntry, IntPtr>();
            if (entries.Count == 0 || handles.Count == 0)
                return assignments;

            if (handles.Count < entries.Count)
            {
                return AssignWindowHandlesGreedy(entries, handles, orderedScreens, preferVisibleEntries: true);
            }

            // 総当たり探索は候補数が少ない場合だけに限定する。
            // Teams のように隠しウィンドウが多いプロセスでは組み合わせ爆発して固まりやすい。
            long combinationCount = 1;
            for (int i = 0; i < entries.Count; i++)
            {
                combinationCount *= Math.Max(1, handles.Count - i);
                if (combinationCount > 200_000)
                    break;
            }

            if (entries.Count > 6 || handles.Count > 8 || combinationCount > 200_000)
            {
                return AssignWindowHandlesGreedy(entries, handles, orderedScreens);
            }

            double bestTotalScore = double.MaxValue;
            var currentAssignments = new Dictionary<ProfileEntry, IntPtr>();
            var usedHandles = new HashSet<IntPtr>();

            void Search(int index, double totalScore)
            {
                if (index >= entries.Count)
                {
                    if (totalScore < bestTotalScore)
                    {
                        bestTotalScore = totalScore;
                        assignments = new Dictionary<ProfileEntry, IntPtr>(currentAssignments);
                    }
                    return;
                }

                if (totalScore >= bestTotalScore)
                    return;

                var entry = entries[index];
                foreach (var handle in handles)
                {
                    if (usedHandles.Contains(handle))
                        continue;

                    double score = CalculateWindowMatchScore(entry, handle, orderedScreens);
                    usedHandles.Add(handle);
                    currentAssignments[entry] = handle;
                    Search(index + 1, totalScore + score);
                    currentAssignments.Remove(entry);
                    usedHandles.Remove(handle);
                }
            }

            Search(0, 0);
            return assignments;
        }

        private static Dictionary<ProfileEntry, IntPtr> AssignWindowHandlesGreedy(
            List<ProfileEntry> entries,
            List<IntPtr> handles,
            Screen[] orderedScreens,
            bool preferVisibleEntries = false)
        {
            var assignments = new Dictionary<ProfileEntry, IntPtr>();
            var remainingHandles = new HashSet<IntPtr>(handles);
            var orderedEntries = entries
                .Select(entry => new
                {
                    Entry = entry,
                    BestScore = remainingHandles
                        .Select(handle => CalculateWindowMatchScore(entry, handle, orderedScreens))
                        .DefaultIfEmpty(double.MaxValue)
                        .Min()
                })
                .OrderByDescending(item => preferVisibleEntries && item.Entry.IsVisible)
                .ThenBy(item => item.BestScore)
                .Select(item => item.Entry)
                .ToList();

            foreach (var entry in orderedEntries)
            {
                IntPtr bestHandle = IntPtr.Zero;
                double bestScore = double.MaxValue;

                foreach (var handle in remainingHandles)
                {
                    double score = CalculateWindowMatchScore(entry, handle, orderedScreens);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestHandle = handle;
                    }
                }

                if (bestHandle != IntPtr.Zero)
                {
                    assignments[entry] = bestHandle;
                    remainingHandles.Remove(bestHandle);
                }
            }

            ExecutionLogger.Info(
                $"AssignWindowHandlesGreedy used entries={entries.Count} handles={handles.Count} assigned={assignments.Count}");

            return assignments;
        }

        private static IntPtr FindNewWindowHandle(string processName, HashSet<IntPtr> existingHandles, HashSet<IntPtr>? excludedHandles = null)
        {
            var currentHandles = GetWindowHandlesByProcessName(processName);
            foreach (var handle in currentHandles)
            {
                if (!existingHandles.Contains(handle) &&
                    (excludedHandles == null || !excludedHandles.Contains(handle)))
                    return handle;
            }

            return IntPtr.Zero;
        }

        /// <summary>
        /// Code.exeの実行ファイルパスから、同じインストール配下にある正規CLIラッパー
        /// (bin\code.cmd)のパスを導く。存在しなければnull（この場合、呼び出し側は
        /// 従来通りCode.exeへ直接渡す起動へフォールバックする）。
        /// </summary>
        private static string? ResolveVSCodeCliPath(string exePath)
        {
            try
            {
                string? directory = Path.GetDirectoryName(exePath);
                if (string.IsNullOrEmpty(directory))
                    return null;
                string cliPath = Path.Combine(directory, "bin", "code.cmd");
                return File.Exists(cliPath) ? cliPath : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsRecordedNotepadEntry(ProfileEntry entry)
        {
            return string.Equals(
                entry.ApplicationName,
                WindowClassifier.NotepadApplicationName,
                StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// メモ帳は、対象ごとに独立したウインドウを開くための起動指定を持たない。実行ファイルへ
        /// 対象を直接渡すと、直前に使ったメモ帳のウインドウへタブとして入る。一方、場所を指定せず
        /// 起動すると空白のタブ1つを持つ新しいウインドウができ、その直後に場所を指定して起動すると
        /// そのウインドウのタブとして開く。行き先を決めるのは画面の前面にあるウインドウではなく
        /// 最後に使ったメモ帳のウインドウで、間に別のアプリを前面にしても変わらない
        /// （2026-09-24実機確認：メモ帳 11.2606.15.0）。
        ///
        /// そのため記録が単独のメモ帳は、空のウインドウを作る→対象を足す→空白のタブを閉じる、の
        /// 順で1件ずつ行い、次のメモ帳の項目へ移る前にこの一巡を終える。EmEditorやVS Codeのように
        /// アプリ自身が独立したウインドウの起動指定を持つ場合はそちらを使い、持たないアプリだけが
        /// この手順に回る。
        ///
        /// ここでは空のウインドウを作り、それが現れたことを見届けるところまでを行う。
        /// </summary>
        private static async Task<IntPtr> OpenEmptyNotepadWindowAsync(
            ProfileEntry entry,
            CancellationToken cancellationToken)
        {
            var windowsBeforeLaunch = GetWindowHandlesByProcessName(entry.ProcessName);
            ExecutionLogger.Info(
                $"Step 1 Notepad separate window start {DescribeEntry(entry)} " +
                $"existingWindows={windowsBeforeLaunch.Count} waitLimitMs={SingleLaunchWaitLimit.TotalMilliseconds}");

            try
            {
                bool activated = false;
                if (WindowsApplicationSupport.IsPackagedNotepad(entry))
                {
                    try
                    {
                        WindowsApplicationSupport.ActivatePackagedNotepad(entry.AppUserModelId!, null);
                        activated = true;
                    }
                    catch (Exception ex)
                    {
                        ExecutionLogger.Warn(
                            $"Packaged Notepad activation failed; falling back to executable {DescribeEntry(entry)}: {ex.Message}");
                    }
                }

                if (!activated)
                {
                    using var launched = Process.Start(new ProcessStartInfo
                    {
                        FileName = AppPaths.ExpandUserPath(entry.ProcessPath),
                        UseShellExecute = false
                    });
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Step 1 Notepad separate window launch failed {DescribeEntry(entry)}: {ex.Message}");
                return IntPtr.Zero;
            }

            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < SingleLaunchWaitLimit)
            {
                await Task.Delay(SingleLaunchPollInterval, cancellationToken);

                var appearedWindows = GetWindowHandlesByProcessName(entry.ProcessName);
                appearedWindows.ExceptWith(windowsBeforeLaunch);
                if (appearedWindows.Count == 1)
                {
                    IntPtr handle = appearedWindows.First();
                    ExecutionLogger.Info(
                        $"Step 1 Notepad separate window opened {DescribeEntry(entry)} " +
                        $"hwnd=0x{handle.ToInt64():X} title=\"{GetCurrentWindowTitle(handle)}\" " +
                        $"elapsedMs={stopwatch.ElapsedMilliseconds}");
                    return handle;
                }

                if (appearedWindows.Count > 1)
                {
                    ExecutionLogger.Warn(
                        $"Step 1 Notepad separate window not identified {DescribeEntry(entry)} " +
                        $"newWindows={appearedWindows.Count} elapsedMs={stopwatch.ElapsedMilliseconds}");
                    return IntPtr.Zero;
                }
            }

            ExecutionLogger.Warn(
                $"Step 1 Notepad separate window not observed {DescribeEntry(entry)} " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");
            return IntPtr.Zero;
        }

        /// <summary>
        /// 用意した空のウインドウへ記録の対象が入ったことを見届け、残った空白のタブを閉じる。
        /// 対象1件だけが残ったウインドウIDを返す。成立しなかった場合は IntPtr.Zero を返し、
        /// これまでどおりステップ2の照合へ委ねる。
        /// </summary>
        private static async Task<(IntPtr Handle, bool OpenedInOwnWindow)> ConfirmNotepadSeparateWindowAsync(
            ProfileEntry entry,
            IntPtr hWnd,
            HashSet<IntPtr> windowsBeforeTargetLaunch,
            CancellationToken cancellationToken)
        {
            string expectedTitle = Path.GetFileName(entry.FilePath ?? string.Empty);
            var stopwatch = Stopwatch.StartNew();
            ExecutionLogger.Info(
                $"Step 1 Notepad target tab wait start {DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X} " +
                $"expectedTitle=\"{expectedTitle}\" waitLimitMs={SingleLaunchWaitLimit.TotalMilliseconds}");

            string titleBeforeWait = GetCurrentWindowTitle(hWnd);
            bool targetOpened = false;
            while (stopwatch.Elapsed < SingleLaunchWaitLimit)
            {
                await Task.Delay(SingleLaunchPollInterval, cancellationToken);

                if (!NativeMethods.IsWindow(hWnd))
                {
                    ExecutionLogger.Warn(
                        $"Step 1 Notepad separate window disappeared {DescribeEntry(entry)} " +
                        $"hwnd=0x{hWnd.ToInt64():X} elapsedMs={stopwatch.ElapsedMilliseconds}");
                    return (IntPtr.Zero, false);
                }

                if (GetCurrentWindowTitle(hWnd).StartsWith(expectedTitle, StringComparison.OrdinalIgnoreCase))
                {
                    targetOpened = true;
                    break;
                }

                // タブを持たないメモ帳は、対象を用意した窓のタブへ入れず、対象ごとに新しい窓で開く
                // （2026-09-28実機確認：Windows 10 メモ帳 10.0.19041、Microsoft.WindowsNotepad未導入）。
                // その窓が現れた時点で上限まで待たずに見届け、使われなかった空の窓を片付ける。
                var ownWindows = GetWindowHandlesByProcessName(entry.ProcessName)
                    .Where(handle =>
                        handle != hWnd &&
                        !windowsBeforeTargetLaunch.Contains(handle) &&
                        GetCurrentWindowTitle(handle).StartsWith(expectedTitle, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (ownWindows.Count == 1)
                {
                    ExecutionLogger.Info(
                        $"Step 1 Notepad target opened in its own window {DescribeEntry(entry)} " +
                        $"hwnd=0x{ownWindows[0].ToInt64():X} preparedHwnd=0x{hWnd.ToInt64():X} " +
                        $"elapsedMs={stopwatch.ElapsedMilliseconds}");
                    if (string.Equals(GetCurrentWindowTitle(hWnd), titleBeforeWait, StringComparison.Ordinal))
                    {
                        bool closeSent = NativeMethods.PostMessage(
                            hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        ExecutionLogger.Info(
                            $"Step 1 Notepad unused empty window close requested {DescribeEntry(entry)} " +
                            $"hwnd=0x{hWnd.ToInt64():X} accepted={closeSent}");
                    }
                    return (ownWindows[0], true);
                }
            }

            if (!targetOpened)
            {
                string titleAfterWait = GetCurrentWindowTitle(hWnd);
                ExecutionLogger.Warn(
                    $"Step 1 Notepad target tab not observed {DescribeEntry(entry)} " +
                    $"hwnd=0x{hWnd.ToInt64():X} title=\"{titleAfterWait}\" " +
                    $"elapsedMs={stopwatch.ElapsedMilliseconds}");

                // 自分で用意した空のウインドウが使われずに残ると、再現後のウインドウ数が
                // 合わなくなる。中身が入っていない（見出しが用意した時のまま）場合だけ、
                // 通常の閉じる操作で片付ける。
                if (string.Equals(titleAfterWait, titleBeforeWait, StringComparison.Ordinal))
                {
                    bool closeSent = NativeMethods.PostMessage(
                        hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                    ExecutionLogger.Info(
                        $"Step 1 Notepad unused empty window close requested {DescribeEntry(entry)} " +
                        $"hwnd=0x{hWnd.ToInt64():X} accepted={closeSent}");
                }

                return (IntPtr.Zero, false);
            }

            // 対象は今選ばれているタブに入っている。残る空白のタブは、選択中以外を閉じる
            // 共通処理でそのまま閉じられる。
            var consolidation = TabConsolidator.ConsolidateVerifiedTarget(
                hWnd, entry.ProcessName, GetCurrentWindowTitle(hWnd), DescribeEntry(entry));
            bool consolidatedToOne = consolidation.IsSuccessful && consolidation.FinalTabCount <= 1;
            ExecutionLogger.Info(
                $"Step 1 Notepad blank tab consolidation state={consolidation.State} " +
                $"closed={consolidation.ClosedTabCount} finalTabs={consolidation.FinalTabCount} " +
                $"consolidatedToOne={consolidatedToOne} {DescribeEntry(entry)} " +
                $"hwnd=0x{hWnd.ToInt64():X} elapsedMs={stopwatch.ElapsedMilliseconds}");

            return (consolidatedToOne ? hWnd : IntPtr.Zero, false);
        }

        /// <summary>
        /// 記録の対象が既にメモ帳で開かれている窓を探す。見出しに出ているファイル名で
        /// 見分け、1つに定まる場合だけ返す。定まらない場合は IntPtr.Zero を返す。
        /// </summary>
        private static IntPtr FindOpenNotepadWindowForTarget(
            ProfileEntry entry,
            HashSet<IntPtr> claimedHandles)
        {
            string expectedTitle = Path.GetFileName(entry.FilePath ?? string.Empty);
            if (string.IsNullOrEmpty(expectedTitle))
                return IntPtr.Zero;

            var matchedWindows = GetWindowHandlesByProcessName(entry.ProcessName)
                .Where(handle =>
                    !claimedHandles.Contains(handle) &&
                    GetCurrentWindowTitle(handle).StartsWith(
                        expectedTitle, StringComparison.OrdinalIgnoreCase))
                .ToList();

            ExecutionLogger.Info(
                $"Step 1 Notepad already open window search {DescribeEntry(entry)} " +
                $"expectedTitle=\"{expectedTitle}\" matches={matchedWindows.Count}");

            return matchedWindows.Count == 1 ? matchedWindows[0] : IntPtr.Zero;
        }

        /// <summary>
        /// アプリのまとまりを表す見分け。起動の並べ替えと、アプリごとの待ちの数え方で
        /// 同じものを使い、起動のまとまりと待ちのまとまりを一致させる。
        /// </summary>
        private static string GetAppGroupKey(ProfileEntry entry) =>
            LaunchKinds.IsWindowsApp(entry)
                ? $"{WindowClassifier.GetAppLaunchProfileKey(entry)}|{entry.AppUserModelId}"
                : WindowClassifier.GetAppLaunchProfileKey(entry);

        private static bool IsLibreOfficeBlankImpressEntry(ProfileEntry entry) =>
            WindowClassifier.IsLibreOfficeProcess(entry.ProcessName) &&
            string.IsNullOrWhiteSpace(entry.FilePath) &&
            WindowClassifier.GetLibreOfficeModuleName(entry.CapturedWindowTitle) == "LibreOffice Impress";

        /// <summary>
        /// 1件の起動で増えた窓が1つに定まるのを待ち、その窓IDを返す。
        /// まとめて起動すると同じアプリの窓が一度に複数現れ、どれがどの記録の分か
        /// 区別できなくなるため、ブラウザーのように同じアプリで複数の記録を持つ対象は
        /// 1件ずつ起動し、出た窓をその場で結び付ける。
        /// 1つに定まらなかった場合はIntPtr.Zeroを返し、これまでどおり一括確認へ委ねる。
        /// </summary>
        private static async Task<IntPtr> ObserveLaunchedWindowAsync(
            ProfileEntry entry,
            HashSet<IntPtr> baseline,
            HashSet<IntPtr> claimedHandles,
            CancellationToken cancellationToken)
        {
            // スピード重視では見届けの上限を短くし、間に合わない窓は一括確認へ回す（2026-09-30）。
            TimeSpan waitLimit = CurrentStartupWaitMode == RestoreMode.Speed
                ? SpeedModeLaunchObservationLimit
                : SingleLaunchWaitLimit;
            ExecutionLogger.Info(
                $"Step 1 launch window observation start {DescribeEntry(entry)} " +
                $"baselineWindows={baseline.Count} waitLimitMs={waitLimit.TotalMilliseconds}");

            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.Elapsed < waitLimit)
            {
                await Task.Delay(SingleLaunchPollInterval, cancellationToken);

                var appearedWindows = GetWindowHandlesForEntry(entry)
                    .Where(handle => !baseline.Contains(handle) && !claimedHandles.Contains(handle))
                    .ToList();
                if (appearedWindows.Count == 1)
                {
                    ExecutionLogger.Info(
                        $"Step 1 launch window observed {DescribeEntry(entry)} " +
                        $"hwnd=0x{appearedWindows[0].ToInt64():X} " +
                        $"title=\"{GetCurrentWindowTitle(appearedWindows[0])}\" " +
                        $"elapsedMs={stopwatch.ElapsedMilliseconds}");
                    return appearedWindows[0];
                }

                if (appearedWindows.Count > 1)
                {
                    ExecutionLogger.Warn(
                        $"Step 1 launch window not identified {DescribeEntry(entry)} " +
                        $"newWindows={appearedWindows.Count} elapsedMs={stopwatch.ElapsedMilliseconds}");
                    return IntPtr.Zero;
                }
            }

            ExecutionLogger.Warn(
                $"Step 1 launch window not observed {DescribeEntry(entry)} " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");
            return IntPtr.Zero;
        }

        /// <summary>
        /// 起動で出た窓の中身が開き始めるまで待ってから、次の起動へ進む。
        /// 窓の枠が出ただけの段階で同じアプリへ次の起動を頼むと、反応の重いアプリでは
        /// 後の依頼の対象が取りこぼされ、空の窓だけが開く（2026-09-27実機：Vivaldiの
        /// 6窓復元で2件目が毎回スタートページになった）。窓の見出しが出現時から
        /// 変わったこと、または記録時の見出しと一致したことを「中身が開き始めた」とみなす。
        /// 上限まで変わらなくても失敗にはせず、結果はこれまでどおり後の確認へ委ねる。
        /// </summary>
        private static async Task WaitForLaunchedWindowContentAsync(
            ProfileEntry entry,
            IntPtr hwnd,
            CancellationToken cancellationToken)
        {
            string initialTitle = GetCurrentWindowTitle(hwnd);
            var stopwatch = Stopwatch.StartNew();
            string currentTitle = initialTitle;
            while (stopwatch.Elapsed < LaunchedWindowContentWaitLimit)
            {
                if (!string.Equals(currentTitle, initialTitle, StringComparison.Ordinal) ||
                    string.Equals(currentTitle, entry.CapturedWindowTitle, StringComparison.Ordinal))
                {
                    ExecutionLogger.Info(
                        $"Step 1 launched window content started {DescribeEntry(entry)} " +
                        $"hwnd=0x{hwnd.ToInt64():X} initialTitle=\"{initialTitle}\" " +
                        $"currentTitle=\"{currentTitle}\" elapsedMs={stopwatch.ElapsedMilliseconds}");
                    return;
                }

                await Task.Delay(SingleLaunchPollInterval, cancellationToken);
                currentTitle = GetCurrentWindowTitle(hwnd);
            }

            ExecutionLogger.Warn(
                $"Step 1 launched window content not started within limit {DescribeEntry(entry)} " +
                $"hwnd=0x{hwnd.ToInt64():X} title=\"{currentTitle}\" " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}");
        }

        /// <summary>
        /// Vivaldiは既存プロセスの有無にかかわらず、プロファイルのセッション復元機能により
        /// 前回終了時の全タブを起動のたびに復元する（実機確認済み）。この復元は通常の
        /// 起動コマンドライン引数では止められない。Step 1でVivaldiプロセスが1件だけ記録
        /// されている場合に限り、起動前にプロセスを終了し、セッション復元データを退避した
        /// うえで記録対象URLのみを渡して起動することで、履歴を持たない単一タブ起動にする。
        /// 複数のVivaldi項目が記録されている場合は、どの項目のタブをまとめて開くかの設計が
        /// 未確定なため、この例外を適用せず従来の起動命令に任せる。
        /// </summary>
        private static void LaunchVivaldiWithoutSessionHistory(ProfileEntry entry)
        {
            var existingProcesses = Process.GetProcessesByName("vivaldi");
            bool vivaldiAlreadyRunning = existingProcesses.Length > 0;

            // 2026-09-17指摘：Vivaldiのセッション復元はプロセス起動時にだけ起こり、
            // 既に動いているVivaldiへ新しいウインドウを追加で開くだけなら発生しない。
            // 以前はここで無条件に全Vivaldiプロセスを終了しており、別のプロファイルの
            // 復元で既に開いていたVivaldi画面まで巻き込んで消していた（実機確認済み）。
            // 既に動いている場合は終了・作り直しを行わず、新しいウインドウとして開く。
            if (vivaldiAlreadyRunning)
            {
                foreach (var process in existingProcesses)
                    process.Dispose();

                var reuseStartInfo = new ProcessStartInfo
                {
                    FileName = AppPaths.ExpandUserPath(entry.ProcessPath),
                    UseShellExecute = false
                };
                reuseStartInfo.ArgumentList.Add("--new-window");
                if (!string.IsNullOrEmpty(entry.FilePath))
                    reuseStartInfo.ArgumentList.Add(ResolveBrowserPdfLaunchTarget(entry.FilePath));

                ExecutionLogger.Info(
                    $"LaunchVivaldiWithoutSessionHistory: Vivaldi already running, opening as new window " +
                    $"without terminating existing windows file=\"{reuseStartInfo.FileName}\" " +
                    $"args=\"{FormatStartArguments(reuseStartInfo)}\" {DescribeEntry(entry)}");
                Process.Start(reuseStartInfo);
                return;
            }

            foreach (var process in existingProcesses)
                process.Dispose();

            string userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Vivaldi", "User Data", "Default", "Sessions");
            try
            {
                if (Directory.Exists(userDataDir))
                {
                    foreach (var file in Directory.GetFiles(userDataDir))
                        File.Delete(file);
                    ExecutionLogger.Info(
                        $"LaunchVivaldiWithoutSessionHistory: session data cleared path=\"{userDataDir}\"");
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"LaunchVivaldiWithoutSessionHistory: failed to clear session data " +
                    $"path=\"{userDataDir}\": {ex.Message}");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = AppPaths.ExpandUserPath(entry.ProcessPath),
                UseShellExecute = false
            };
            if (!string.IsNullOrEmpty(entry.FilePath))
                startInfo.ArgumentList.Add(ResolveBrowserPdfLaunchTarget(entry.FilePath));

            ExecutionLogger.Info(
                $"LaunchVivaldiWithoutSessionHistory: launching file=\"{startInfo.FileName}\" " +
                $"args=\"{FormatStartArguments(startInfo)}\" {DescribeEntry(entry)}");
            Process.Start(startInfo);
        }

        /// <summary>
        /// 複数タブを持つウィンドウを閉じ、記録対象URLで単一タブとして開き直す。
        /// Vivaldi/Chromium限定。閉じたウィンドウは既存ハンドル集合から除外して観測するため、
        /// 開き直しが失敗しても呼び出し元の既存ウィンドウを誤って再利用しない。
        /// openBeforeClose=trueのときは、先に記録対象URLで新しい窓を開いてから古い窓を閉じる。
        /// 先に閉じるとアプリ自体が終わり、開き直しで前回のタブがまた戻るアプリがあるため
        /// （2026-09-24実機：Operaはタブの閉じるボタンが見えず、前回のタブが毎回増えていた）。
        /// </summary>
        private static IntPtr ReopenSingleTabWindow(
            ProfileEntry entry, IntPtr existingHandle, CancellationToken cancellationToken,
            bool openBeforeClose = false)
        {
            var baselineBeforeClose = GetWindowHandlesByProcessName(entry.ProcessName);
            if (openBeforeClose)
            {
                IntPtr openedHandle = LaunchSingleTabWindow(entry, baselineBeforeClose, cancellationToken);
                if (openedHandle == IntPtr.Zero)
                    return IntPtr.Zero;
                if (!CloseWindowForReopen(entry, existingHandle, cancellationToken))
                {
                    // 新しい窓は残す。古い窓が閉じなかったことは呼び出し元でタブ数から判断する。
                    ExecutionLogger.Warn(
                        $"ReopenSingleTabWindow: old window remained after opening new one " +
                        $"{DescribeEntry(entry)} old=0x{existingHandle.ToInt64():X} " +
                        $"new=0x{openedHandle.ToInt64():X}");
                }
                return openedHandle;
            }

            if (!CloseWindowForReopen(entry, existingHandle, cancellationToken))
                return IntPtr.Zero;
            return LaunchSingleTabWindow(entry, baselineBeforeClose, cancellationToken);
        }

        private static bool CloseWindowForReopen(
            ProfileEntry entry, IntPtr existingHandle, CancellationToken cancellationToken)
        {
            ExecutionLogger.Info(
                $"ReopenSingleTabWindow: closing hwnd=0x{existingHandle.ToInt64():X} {DescribeEntry(entry)}");
            NativeMethods.PostMessage(existingHandle, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            int closeAttempt = 0;
            for (; closeAttempt < 20 && NativeMethods.IsWindow(existingHandle); closeAttempt++)
            {
                ThrowIfCancellationRequested(cancellationToken, "reopen-single-tab-close-wait");
                Thread.Sleep(50);
            }
            var remainingWindows = GetWindowHandlesByProcessName(entry.ProcessName);
            ExecutionLogger.Info(
                $"ReopenSingleTabWindow: close wait ended attempts={closeAttempt} " +
                $"stillOpen={NativeMethods.IsWindow(existingHandle)} hwnd=0x{existingHandle.ToInt64():X} " +
                $"remainingProcessWindows=[{string.Join(",", remainingWindows.Select(h => "0x" + h.ToInt64().ToString("X")))}]");
            if (NativeMethods.IsWindow(existingHandle))
            {
                ExecutionLogger.Warn(
                    $"ReopenSingleTabWindow: window did not close {DescribeEntry(entry)} " +
                    $"hwnd=0x{existingHandle.ToInt64():X}");
                return false;
            }
            return true;
        }

        private static IntPtr LaunchSingleTabWindow(
            ProfileEntry entry, HashSet<IntPtr> baselineBeforeClose, CancellationToken cancellationToken)
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = AppPaths.ExpandUserPath(entry.ProcessPath),
                UseShellExecute = false
            };
            startInfo.ArgumentList.Add("--new-window");
            if (!string.IsNullOrEmpty(entry.ChromeProfileDirectory))
                startInfo.ArgumentList.Add(GetBrowserProfileArgument(entry.ChromeProfileDirectory!));
            if (!string.IsNullOrEmpty(entry.FilePath))
                startInfo.ArgumentList.Add(ResolveBrowserPdfLaunchTarget(entry.FilePath));

            ExecutionLogger.Info(
                $"ReopenSingleTabWindow: relaunching file=\"{startInfo.FileName}\" " +
                $"args=\"{FormatStartArguments(startInfo)}\" {DescribeEntry(entry)}");

            try
            {
                RunEntryLaunchWithTimeout(
                    "reopen-single-tab-relaunch",
                    entry,
                    () =>
                    {
                        Process.Start(startInfo);
                        return true;
                    },
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"ReopenSingleTabWindow: relaunch failed {DescribeEntry(entry)}: {ex.Message}");
                return IntPtr.Zero;
            }

            IntPtr newHandle = IntPtr.Zero;
            int openAttempt = 0;
            for (; openAttempt < 40 && newHandle == IntPtr.Zero; openAttempt++)
            {
                ThrowIfCancellationRequested(cancellationToken, "reopen-single-tab-open-wait");
                Thread.Sleep(50);
                newHandle = FindNewWindowHandle(entry.ProcessName, baselineBeforeClose);
            }
            ExecutionLogger.Info(
                $"ReopenSingleTabWindow: open wait ended attempts={openAttempt} " +
                $"newHandle=0x{newHandle.ToInt64():X} {DescribeEntry(entry)}");
            return newHandle;
        }

        private static bool IsMinimizeMode(ProfileEntry entry)
        {
            return entry.PositionMode.Equals("minimize", StringComparison.OrdinalIgnoreCase) ||
                   entry.PositionMode.Equals("minimized", StringComparison.OrdinalIgnoreCase);
        }

        private static string NormalizeWindowState(string? windowState)
        {
            return windowState switch
            {
                "Maximized" => "Maximized",
                "Minimized" => "Minimized",
                _ => "Normal"
            };
        }

        private static string GetDesiredWindowState(ProfileEntry entry)
        {
            if (IsMinimizeMode(entry))
                return "Minimized";

            return NormalizeWindowState(entry.WindowState);
        }

        private static int GetVerificationAttempts(ProfileEntry entry)
        {
            if (WindowClassifier.IsLibreOfficeProcess(entry.ProcessName))
                return ScaleRetryLimit(40);

            if (entry.ProcessName.Equals("ms-teams", StringComparison.OrdinalIgnoreCase) ||
                entry.ProcessName.Equals("Teams", StringComparison.OrdinalIgnoreCase))
                return ScaleRetryLimit(16);

            return ScaleRetryLimit(12);
        }

        private static int GetBoundsTolerance(ProfileEntry entry)
        {
            // LibreOfficeだけ許容を2にしていたが根拠の記録が無く、2026-09-23〜24の
            // 復元10回で位置の直しは一度も起きていないため、共通の値へ戻した。
            if (WindowClassifier.IsTeamsProcess(entry.ProcessName))
                return 6;

            return 12;
        }

        private static int GetRequiredStablePasses(ProfileEntry entry)
        {
            if (WindowClassifier.IsLibreOfficeProcess(entry.ProcessName))
                return 8;

            return 2;
        }

        /// <summary>
        /// entryHandlesの現在値から、他エントリに既に確定済みのウィンドウハンドル集合を導出する。
        /// 「確定」の正は entryHandles 一箇所のみとし、別の除外用集合を並存させない
        /// （確定管理の分散が取り違えの原因になる）。
        /// excludeEntry で自分自身の既存割り当ては除外集合に含めない。
        /// </summary>
        private static HashSet<IntPtr> GetHandlesConfirmedToOtherEntries(
            Dictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            ProfileEntry excludeEntry)
        {
            var confirmed = new HashSet<IntPtr>();
            foreach (var pair in entryHandles)
            {
                if (ReferenceEquals(pair.Key, excludeEntry))
                    continue;
                if (pair.Value.hWnd != IntPtr.Zero)
                    confirmed.Add(pair.Value.hWnd);
            }
            return confirmed;
        }

        /// <summary>
        /// 独立したウィンドウを確認できなかった項目のうち、確認済みの項目が持つウィンドウに
        /// タブとして開かれているものを取り出し、その旨を知らせとして記録する。
        ///
        /// メモ帳は、何個のファイルを渡しても1つのウィンドウのタブへまとめる。起動のしかたを
        /// 変えても分かれないことと、タブを別ウィンドウへ移す操作が用意されていないことを
        /// 実機で確認済み（2026-09-20 メモ帳 11.2607 / Windows 11）。対象自体は開けているため、
        /// 確認できないことを失敗とせず、まとまって表示されている事実を利用者へ伝える。
        /// 適用はメモ帳だけとし、他のタブを持つアプリへ先回りで広げない（AGENTS.md 第12章）。
        /// </summary>
        private static List<ProfileEntry> TakeTabMergedEntries(
            List<ProfileEntry> step2RequiredEntries,
            ReproductionProgressService reproductionProgress,
            Dictionary<ProfileEntry, IntPtr> tabMergedHosts)
        {
            var merged = new List<ProfileEntry>();

            // メモ帳のように1つのウィンドウへまとまるほかないアプリと、
            // 記録時にタブでまとまっていた対象を、同じ扱いにする。
            static bool SharesOneWindow(ProfileEntry entry) =>
                WindowClassifier.IsNotepadProcess(entry.ProcessName) ||
                TabHandlings.IsMerged(entry);

            var unconfirmed = step2RequiredEntries
                .Where(entry => !reproductionProgress.IsStep2IdentityConfirmed(entry))
                .Where(SharesOneWindow)
                .Where(entry => !string.IsNullOrWhiteSpace(entry.FilePath))
                .ToList();
            if (unconfirmed.Count == 0)
                return merged;

            var hostHandles = step2RequiredEntries
                .Where(entry => reproductionProgress.IsStep2IdentityConfirmed(entry))
                .Where(SharesOneWindow)
                .Select(entry => reproductionProgress.TryGetAssignedWindowHandle(entry, out IntPtr hWnd)
                    ? hWnd
                    : IntPtr.Zero)
                .Where(hWnd => hWnd != IntPtr.Zero)
                .Distinct()
                .ToList();
            if (hostHandles.Count == 0)
                return merged;

            var remaining = unconfirmed.ToList();
            foreach (var hostHandle in hostHandles)
            {
                if (remaining.Count == 0)
                    break;

                // 同じ実行ファイルのウィンドウだけを、まとまり先の候補として確かめる。
                using Process? hostProcess = GetProcessForWindow(hostHandle);
                string hostProcessName = hostProcess?.ProcessName ?? string.Empty;
                var candidates = remaining
                    .Where(entry => string.IsNullOrEmpty(hostProcessName) ||
                                    entry.ProcessName.Equals(hostProcessName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (candidates.Count == 0)
                    continue;

                var targets = candidates
                    .Select(entry => Path.GetFileName(entry.FilePath))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .ToList();

                var inspection = TabConsolidator.InspectTargetTabs(
                    hostHandle, candidates[0].ProcessName, string.Empty, targets);
                if (!inspection.IsConfirmed || inspection.TargetTabNames.Count == 0)
                    continue;

                foreach (var entry in candidates)
                {
                    string fileName = Path.GetFileName(entry.FilePath);
                    if (!inspection.TargetTabNames.ContainsKey(fileName))
                        continue;

                    // 記録どおりまとまった対象は正常として残し、知らせは出さない。
                    // 記録に無いまとまりのときだけ、これまで通り知らせる。
                    if (TabHandlings.IsMerged(entry))
                        reproductionProgress.RecordTabMergedAsRecorded(entry);
                    else
                        reproductionProgress.RecordNotice(
                            entry,
                            $"1つのウィンドウに{inspection.TabCount}タブとしてまとまって表示されています。");

                    // 知らせへ変えた項目を停止数へ残さない（アプリのみ起動と同じ扱い）。
                    reproductionProgress.ReleaseStep2Blocked(
                        entry, "A tab-merged record cannot hold an independent window.");

                    ExecutionLogger.Info(
                        $"Step 2 tab-merged target accepted hostHwnd=0x{hostHandle.ToInt64():X} " +
                        $"tabCount={inspection.TabCount} {DescribeEntry(entry)}");
                    merged.Add(entry);
                    tabMergedHosts[entry] = hostHandle;
                    remaining.Remove(entry);
                }
            }

            return merged;
        }

        /// <summary>
        /// 場所を指定しない「アプリのみ起動」の項目のうち、独立したウィンドウを
        /// 確認できなかった分を知らせへ変えて取り出す。起動そのものは済んでおり、
        /// 指定した対象を開けなかったわけではないため、ここで全体を止めない
        /// （利用者判断：アプリのみ起動でも復元は成立する／2026-09-23）。
        /// </summary>
        private static List<ProfileEntry> TakeLaunchOnlyEntries(
            List<ProfileEntry> step2RequiredEntries,
            ReproductionProgressService reproductionProgress)
        {
            var launchOnly = step2RequiredEntries
                .Where(entry => !reproductionProgress.IsStep2IdentityConfirmed(entry))
                .Where(entry => string.IsNullOrWhiteSpace(GetPrimaryTarget(entry)))
                .ToList();

            foreach (var entry in launchOnly)
            {
                reproductionProgress.RecordNotice(
                    entry,
                    "アプリのみを起動しました。独立したウィンドウを確認できないため、位置は変更していません。");
                // 知らせへ変えた項目を停止数へ残さない。残すと他の項目が揃っていても
                // 次の工程が始められず、実行が黙って終わる。
                reproductionProgress.ReleaseStep2Blocked(
                    entry, "A launch-only record does not require an independent window.");
                ExecutionLogger.Info(
                    $"Step 2 launch-only entry accepted without an independent window {DescribeEntry(entry)}");
            }

            return launchOnly;
        }

        /// <summary>確定済みの同じウィンドウだけを後続操作へ渡す。</summary>
        private static IntPtr GetAssignedWindowForOperation(
            ProfileEntry entry,
            Dictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            string stage,
            ReproductionProgressService? progress = null,
            bool allowSharedTabbedWindow = false)
        {
            if (!entryHandles.TryGetValue(entry, out var assigned) || assigned.hWnd == IntPtr.Zero)
            {
                progress?.RecordWindowIdentityCheck(entry, IntPtr.Zero, stage, false,
                    "No window has been assigned to this reproduction record.");
                ExecutionLogger.Warn($"Assigned window unavailable stage={stage} {DescribeEntry(entry)}");
                return IntPtr.Zero;
            }

            IntPtr hWnd = assigned.hWnd;
            bool exists = NativeMethods.IsWindow(hWnd);
            bool identityMatches = exists && WindowMatchesEntryIdentity(entry, hWnd);
            bool duplicated = !allowSharedTabbedWindow && entryHandles.Any(pair =>
                !ReferenceEquals(pair.Key, entry) && pair.Value.hWnd == hWnd);
            bool passed = exists && identityMatches && !duplicated;
            string? reason = !exists
                ? "The assigned window no longer exists."
                : !identityMatches
                    ? "The assigned window no longer matches the recorded application identity."
                    : duplicated
                        ? "The same window is assigned to more than one reproduction record."
                        : null;

            progress?.RecordWindowIdentityCheck(entry, hWnd, stage, passed, reason);
            ExecutionLogger.Info(
                $"Assigned window identity check stage={stage} result={(passed ? "PASS" : "FAIL")} " +
                $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X} reason=\"{reason}\"");
            return passed ? hWnd : IntPtr.Zero;
        }


        private static IntPtr ResolveHandleForEntry(
            ProfileEntry entry,
            IntPtr currentHandle,
            Screen[] orderedScreens,
            HashSet<IntPtr>? excludedHandles = null)
        {
            if (currentHandle != IntPtr.Zero && NativeMethods.IsWindow(currentHandle) &&
                WindowMatchesEntryIdentity(entry, currentHandle) &&
                (excludedHandles == null || !excludedHandles.Contains(currentHandle)))
            {
                return currentHandle;
            }

            var candidates = GetWindowHandlesForEntry(entry).ToList();
            if (excludedHandles != null)
                candidates.RemoveAll(excludedHandles.Contains);
            if (candidates.Count == 0)
                return IntPtr.Zero;

            if (candidates.Count == 1)
                return candidates[0];

            return candidates
                .OrderBy(hWnd => CalculateWindowMatchScore(entry, hWnd, orderedScreens))
                .FirstOrDefault();
        }

        private static bool IsEligibleWindow(string processName, IntPtr hWnd)
        {
            // 状況抽出と共通の絞り込み（クローク状態、タイトル空欄、デスクトップシェル、
            // タスクバー対象外の除外）を使う。非表示ウインドウの許可判定は、この関数の
            // 呼び出し前（GetWindowHandlesByProcessName）側で既に行われているため、
            // ここでは常に許可扱いで渡す。
            if (!ScreenCapturer.IsEligibleCaptureWindow(hWnd, processName, allowInvisible: true))
                return false;

            // explorer.exeはフォルダウインドウだけを対象にする。Step1の照合はフォルダパスの
            // 完全一致比較を前提とするため、状況抽出より狭い絞り込みが必要。
            if (processName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            {
                var classNameBuilder = new System.Text.StringBuilder(256);
                NativeMethods.GetClassName(hWnd, classNameBuilder, classNameBuilder.Capacity);
                var className = classNameBuilder.ToString();
                return className.Equals("CabinetWClass", StringComparison.OrdinalIgnoreCase) ||
                       className.Equals("ExploreWClass", StringComparison.OrdinalIgnoreCase);
            }

            return true;
        }

        private static Screen[] GetOrderedScreens()
        {
            return Screen.AllScreens
                .OrderBy(s => s.Bounds.X)
                .ThenBy(s => s.Bounds.Y)
                .ToArray();
        }

        private static Screen? ResolveScreen(ProfileEntry entry, Screen[] orderedScreens)
        {
            // 画面番号は編集画面で利用者が指定する復元先であるため、抽出時の
            // デバイス名より優先する。デバイス名は旧プロフィール等で番号がない場合の補助に使う。
            if (entry.Monitor.HasValue)
            {
                int monitorIndex = entry.Monitor.Value - 1;
                if (monitorIndex >= 0 && monitorIndex < orderedScreens.Length)
                    return orderedScreens[monitorIndex];
            }

            if (!string.IsNullOrWhiteSpace(entry.CapturedMonitorDeviceName))
            {
                return orderedScreens.FirstOrDefault(
                    s => string.Equals(s.DeviceName, entry.CapturedMonitorDeviceName, StringComparison.OrdinalIgnoreCase));
            }

            return null;
        }

        private static Rectangle? GetCapturedBounds(ProfileEntry entry, Screen[] orderedScreens)
        {
            if (!entry.CapturedX.HasValue || !entry.CapturedY.HasValue ||
                !entry.CapturedWidth.HasValue || !entry.CapturedHeight.HasValue)
            {
                return null;
            }

            var screen = ResolveScreen(entry, orderedScreens);
            if (screen != null)
            {
                return new Rectangle(
                    screen.Bounds.Left + entry.CapturedX.Value,
                    screen.Bounds.Top + entry.CapturedY.Value,
                    entry.CapturedWidth.Value,
                    entry.CapturedHeight.Value);
            }

            return new Rectangle(
                entry.CapturedX.Value,
                entry.CapturedY.Value,
                entry.CapturedWidth.Value,
                entry.CapturedHeight.Value);
        }

        private static Rectangle GetPreMaximizeBounds(ProfileEntry entry, Rectangle fallbackBounds, Screen[] orderedScreens)
        {
            var screen = ResolveScreen(entry, orderedScreens);
            if (screen == null)
                return fallbackBounds;

            var workingArea = screen.WorkingArea;
            int width = Math.Min(Math.Max(fallbackBounds.Width, workingArea.Width / 2), workingArea.Width);
            int height = Math.Min(Math.Max(fallbackBounds.Height, workingArea.Height / 2), workingArea.Height);

            int x = workingArea.X + Math.Max(0, (workingArea.Width - width) / 2);
            int y = workingArea.Y + Math.Max(0, (workingArea.Height - height) / 2);

            return new Rectangle(x, y, width, height);
        }

        private static bool RestoreAndMoveWindow(IntPtr hWnd, Rectangle bounds, string windowState)
        {
            return WindowHelper.ApplyWindowPlacement(hWnd, bounds, windowState);
        }

        private static bool LibreOfficeWindowTitleMatchesEntry(ProfileEntry entry, IntPtr hWnd)
        {
            // Gecko系ブラウザーのアドレス欄読み取りと同じ理由（読み取り時点でウインドウの
            // 表示内容がまだ整っていないことがある）で、LibreOfficeのタイトル読み取り前にも
            // 同じ待ちを入れる（2026-09-18指摘）。
            Thread.Sleep(WaitWeights.Ms(500, WaitWeights.LibreOfficeTitleReadDelay));

            string? targetFile = entry.FilePath;
            string expectedFileName = string.IsNullOrWhiteSpace(targetFile)
                ? string.Empty
                : Path.GetFileName(targetFile);
            if (string.IsNullOrWhiteSpace(expectedFileName))
                return false;

            string currentTitle = GetCurrentWindowTitle(hWnd);
            if (!WindowClassifier.TitleContainsFileName(currentTitle, expectedFileName))
                return false;

            string? expectedModule = WindowClassifier.GetLibreOfficeModuleName(entry.CapturedWindowTitle);
            return expectedModule == null ||
                currentTitle.Contains(expectedModule, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 既に開いているウィンドウの中から、エントリのファイル/URL/フォルダに一致するものを探す。
        /// 見つかれば再利用し、重複起動を防ぐ。
        ///
        /// 安全方針：
        ///   - マッチしない場合は従来通り新規起動（壊れない）
        ///   - 誤マッチ（別ウィンドウを奪う）を絶対に避ける
        ///   - Explorer: フォルダパス完全一致（COM経由、信頼性高い）
        ///   - 一般アプリ: WMIコマンドラインからファイルパスを抽出し完全一致
        ///   - Chrome/Edge: 対象外（UI Automationが不安定なため新規起動に回す）
        ///   - タイトル部分一致: 対象外（誤マッチリスクが高いため）
        /// </summary>
        private static IntPtr FindSharedTabbedWindow(ProfileEntry entry)
        {
            string? target = GetPrimaryTarget(entry);
            if (string.IsNullOrWhiteSpace(target)) return IntPtr.Zero;
            var matches = GetWindowHandlesForEntry(entry).Where(hWnd =>
                TabConsolidator.InspectTargetTabs(hWnd, entry.ProcessName,
                    GetCurrentWindowTitle(hWnd), new[] { target }).IsConfirmed).ToList();
            return matches.Count == 1 ? matches[0] : IntPtr.Zero;
        }

        private static IntPtr FindExistingMatchingWindow(
            ProfileEntry entry,
            Dictionary<uint, string> commandLineCache,
            HashSet<IntPtr> alreadyClaimed,
            bool useRestoreUrlCapture = false,
            string comparisonStage = "match",
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? browserSnapshots = null,
            WindowSnapshotRecorder? snapshotRecorder = null,
            int recordNumber = 0)
        {
            WindowSnapshotEntryRecord? capturedSnapshotEntry = null;
            IntPtr matchedHandle = FindExistingMatchingWindowCore(
                entry,
                commandLineCache,
                alreadyClaimed,
                useRestoreUrlCapture,
                comparisonStage,
                browserSnapshots,
                snapshotRecorder,
                recordNumber,
                out capturedSnapshotEntry);

            if (capturedSnapshotEntry != null)
            {
                capturedSnapshotEntry.Decision = matchedHandle == IntPtr.Zero
                    ? "no_match_open_command_required"
                    : "reused_existing_window";
                capturedSnapshotEntry.DecisionHwnd = matchedHandle == IntPtr.Zero
                    ? null
                    : $"0x{matchedHandle.ToInt64():X}";
                snapshotRecorder?.RecordEntry(capturedSnapshotEntry);
            }

            return matchedHandle;
        }

        private static IntPtr FindExistingMatchingWindowCore(
            ProfileEntry entry,
            Dictionary<uint, string> commandLineCache,
            HashSet<IntPtr> alreadyClaimed,
            bool useRestoreUrlCapture,
            string comparisonStage,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? browserSnapshots,
            WindowSnapshotRecorder? snapshotRecorder,
            int recordNumber,
            out WindowSnapshotEntryRecord? snapshotEntry)
        {
            snapshotEntry = null;
            try
            {
                var handles = GetWindowHandlesForEntry(entry);
                var candidateHandles = handles.ToList();
                handles.ExceptWith(alreadyClaimed);
                handles.RemoveWhere(handle => !NativeMethods.IsWindowVisible(handle));

                string? targetFile = GetPrimaryTarget(entry);
                if (!string.Equals(comparisonStage, "match", StringComparison.OrdinalIgnoreCase))
                {
                snapshotEntry = LogWindowCandidateSnapshot(
                    entry,
                    candidateHandles,
                    alreadyClaimed,
                    commandLineCache,
                    comparisonStage,
                    browserSnapshots,
                    snapshotRecorder,
                    recordNumber);
                }

                if (handles.Count == 0)
                {
                    if (!string.Equals(comparisonStage, "match", StringComparison.OrdinalIgnoreCase))
                    {
                        ExecutionLogger.Warn(
                            $"Window candidate comparison stage={comparisonStage} " +
                            $"result=no_eligible_candidates target=\"{targetFile ?? string.Empty}\" " +
                            $"{DescribeEntry(entry)}");
                    }
                    return IntPtr.Zero;
                }

                // 対象を持たないWindowsアプリは、本人確認済みの既存窓を再利用する。
                // 複数候補でも記録位置・画面・タイトル等の既存スコアで選び、重複起動を防ぐ。
                if (string.IsNullOrEmpty(targetFile))
                {
                    if (LaunchKinds.IsWindowsApp(entry))
                    {
                        IntPtr existingHandle = handles.Count == 1
                            ? handles.Single()
                            : ResolveHandleForEntry(entry, IntPtr.Zero, GetOrderedScreens(), alreadyClaimed);
                        if (existingHandle != IntPtr.Zero)
                        {
                            ExecutionLogger.Info(
                                $"Windows app existing window reused hwnd=0x{existingHandle.ToInt64():X} " +
                                $"candidateCount={handles.Count} {DescribeEntry(entry)}");
                            return existingHandle;
                        }
                    }
                    return IntPtr.Zero;
                }

                bool isExplorer = entry.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase);

                if (WindowClassifier.IsBrowserProcess(entry.ProcessName))
                {
                    handles.RemoveWhere(hWnd => !BrowserWindowMatchesEntryIdentity(entry, hWnd, browserSnapshots));
                    // 完全に同じ窓を先に取り、無ければ付け足されただけの窓を取る（2026-10-01）。
                    (IntPtr hWnd, string url)? appendedMatch = null;
                    foreach (var hWnd in handles)
                    {
                        var currentUrl = useRestoreUrlCapture
                            ? GetBrowserUrlForComparison(hWnd, entry.ProcessName, browserSnapshots)
                            : BrowserUrlCapturer.GetUrl(hWnd, entry.ProcessName, handles.Count);
                        if (string.IsNullOrWhiteSpace(currentUrl))
                            continue;
                        var level = ClassifyUrlMatch(currentUrl, targetFile);
                        if (level == UrlMatchLevel.Exact)
                        {
                            ExecutionLogger.Info(
                                $"Browser URL match found hwnd=0x{hWnd.ToInt64():X} url={currentUrl}");
                            return hWnd;
                        }
                        if (level == UrlMatchLevel.Appended && appendedMatch == null)
                            appendedMatch = (hWnd, currentUrl);
                    }
                    if (appendedMatch is { } appended)
                    {
                        _restoreUrlDifferences?.Note(entry, UrlMatchLevel.Appended, appended.url);
                        ExecutionLogger.Info(
                            $"Browser URL appended match found hwnd=0x{appended.hWnd.ToInt64():X} url={appended.url}");
                        return appended.hWnd;
                    }
                    return IntPtr.Zero;
                }

                // Explorer: Shell.Application COM でフォルダパス完全一致
                if (isExplorer)
                {
                    foreach (var hWnd in handles)
                    {
                        var folderPath = ScreenCapturer.GetExplorerFolderPath(hWnd, "復元");
                        if (!string.IsNullOrEmpty(folderPath) &&
                            NormalizeFolderPath(folderPath).Equals(
                                NormalizeFolderPath(targetFile), StringComparison.OrdinalIgnoreCase))
                        {
                            ExecutionLogger.Info(
                                $"Explorer folder match found hwnd=0x{hWnd.ToInt64():X} folder=\"{folderPath}\"");
                            return hWnd;
                        }
                    }
                    return IntPtr.Zero;
                }

                // LibreOfficeは複数文書が一つのsoffice.binプロセスを共有するため、
                // プロセスのコマンドラインを各ウィンドウの文書パスとして扱えない。
                // 保存ファイル名とLibreOfficeモジュール名が一致するウィンドウだけを候補にする。
                if (WindowClassifier.IsLibreOfficeProcess(entry.ProcessName))
                {
                    foreach (var hWnd in handles)
                    {
                        if (!LibreOfficeWindowTitleMatchesEntry(entry, hWnd))
                            continue;

                        ExecutionLogger.Info(
                            $"LibreOffice title match found hwnd=0x{hWnd.ToInt64():X} file={Path.GetFileName(targetFile)}");
                        return hWnd;
                    }
                    return IntPtr.Zero;
                }

                // 一般アプリ（Acrobat, LibreOffice等）:
                // WMIコマンドラインからファイルパスを抽出し、完全一致で照合する
                foreach (var hWnd in handles)
                {
                    NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);

                    if (!commandLineCache.TryGetValue(processId, out var cmdLine))
                        continue;

                    // プロセスパスを使ってコマンドラインからファイルパスを抽出
                    string processPath = string.Empty;
                    try
                    {
                        using var proc = Process.GetProcessById((int)processId);
                        processPath = proc.MainModule?.FileName ?? string.Empty;
                    }
                    catch { continue; }

                    // Gecko系ブラウザーのアドレス欄読み取りと同じ理由で、Adobe製品
                    // （インストール先パスに"Adobe"を含むアプリ）もコマンドライン抽出前に
                    // 待ちを入れる（2026-09-18指摘）。Adobe製品は総じて起動が遅いため、
                    // 1.0秒とする（2026-09-19指摘。Gecko系も同日0.5秒から1.0秒へ伸ばした）。
                    if (WindowClassifier.IsAdobeProcessPath(processPath))
                        Thread.Sleep(WaitWeights.Ms(1000, WaitWeights.AdobeCommandLineReadDelay));

                    var extractedPath = CommandLineParser.ExtractFilePath(cmdLine, processPath, "復元");
                    if (string.IsNullOrEmpty(extractedPath))
                        continue;

                    // 抽出したファイルパスとエントリのファイルパスを完全一致で比較
                    // （File.Exists済みのフルパス同士なので信頼性が高い）
                    if (extractedPath.Equals(targetFile, StringComparison.OrdinalIgnoreCase) ||
                        extractedPath.Equals(Path.GetFullPath(targetFile), StringComparison.OrdinalIgnoreCase))
                    {
                        ExecutionLogger.Info(
                            $"CommandLine file path match found hwnd=0x{hWnd.ToInt64():X} file=\"{extractedPath}\"");
                        return hWnd;
                    }
                }

                // セッション復元された文書はプロセスのコマンドラインに現れないことがある。
                // その場合は、保存ファイル名が表示されているウィンドウだけを補助的に照合する。
                string expectedFileName = Path.GetFileName(targetFile);
                if (!string.IsNullOrWhiteSpace(expectedFileName))
                {
                    foreach (var hWnd in handles)
                    {
                        string currentTitle = GetCurrentWindowTitle(hWnd);
                        if (currentTitle.Contains(
                            expectedFileName,
                            StringComparison.OrdinalIgnoreCase))
                        {
                            ExecutionLogger.Info(
                                $"Restored window title match found hwnd=0x{hWnd.ToInt64():X} file={expectedFileName}");
                            return hWnd;
                        }
                    }
                }

                return IntPtr.Zero;
            }
            catch (Exception ex)
            {
                // マッチング処理で予期しないエラーが発生しても、従来通り新規起動に回す（壊れない）
                ExecutionLogger.Warn(
                    $"FindExistingMatchingWindow failed, falling back to new launch: {ex.Message}");
                return IntPtr.Zero;
            }
        }

        /// <summary>
        /// URLが記録と一致しなくても、同一プロセス・同一プロフィールの既存ウィンドウがあれば
        /// それを返す。ユーザーが記録後に別ページへ遷移していた等の理由でURLが変わっていても、
        /// 既存ウィンドウが確かに存在する以上は新規起動せず、そのウィンドウを再利用してURLだけ
        /// 当て直す方針にするための探索。count/placementフォールバック（座標だけを頼りにする
        /// 最終手段）より先に、プロフィールという確実な情報を使い切る中間段階として位置づける。
        /// </summary>
        private static IntPtr FindExistingWindowByProfile(ProfileEntry entry, HashSet<IntPtr> alreadyClaimed)
        {
            if (!WindowClassifier.IsBrowserProcess(entry.ProcessName) ||
                string.IsNullOrWhiteSpace(entry.ChromeProfileDirectory))
                return IntPtr.Zero;

            var handles = GetWindowHandlesForEntry(entry);
            handles.ExceptWith(alreadyClaimed);
            return handles.FirstOrDefault(hWnd => BrowserWindowMatchesEntryIdentity(entry, hWnd));
        }

        private static string NormalizeFolderPath(string path)
        {
            return path.TrimEnd('\\', '/');
        }

        /// <summary>
        /// 判断は「今の状態」への問いに統一し、時間経過に頼る
        /// 待機構造は持ち込まない。本メソッドは固定間隔のTask.Delayによるポーリングを
        /// 行わず、状態が確認できるまで即時に問い直すだけの単純ループとする。
        /// 自己回復が起きない通常アプリでは、旧実装のような無駄な待機時間が発生しない。
        /// </summary>
        private static async Task ObserveSessionRestoreAsync(
            ProfileEntry entry,
            Dictionary<uint, string> commandLineCache,
            HashSet<IntPtr> alreadyClaimed,
            CancellationToken cancellationToken)
        {
            const int requiredStableObservations = 5;
            var restoreStopwatch = Stopwatch.StartNew();
            int retry = 0;
            string? previousSnapshot = null;
            int stableObservations = 0;

            while (true)
            {
                retry++;
                ThrowIfCancellationRequested(
                    cancellationToken,
                    $"observe-session-restore-{entry.ProcessName}-{retry}");

                var restoredHandle = FindExistingMatchingWindow(
                    entry,
                    commandLineCache,
                    alreadyClaimed,
                    useRestoreUrlCapture: true);
                if (restoredHandle != IntPtr.Zero)
                {
                    ExecutionLogger.Info(
                        $"Restore preflight completed result=REUSE_RESTORED " +
                        $"elapsedMs={restoreStopwatch.ElapsedMilliseconds} {DescribeEntry(entry)} " +
                        $"hwnd=0x{restoredHandle.ToInt64():X}");
                    return;
                }

                if (WindowClassifier.IsBrowserProcess(entry.ProcessName))
                {
                    var candidates = GetWindowHandlesForEntry(entry)
                        .Where(hWnd => !alreadyClaimed.Contains(hWnd) &&
                                       BrowserWindowMatchesEntryIdentity(entry, hWnd))
                        .OrderBy(hWnd => hWnd.ToInt64())
                        .ToList();
                    if (candidates.Count > 0)
                    {
                        // 一致判定はアドレスのみを基準とする。見出し（タブのタイトル）は
                        // 保存表示等で細かく変化し続けることがあり、これを一致条件へ含めると
                        // 変化が止まらない限り確認が完了しない待機構造を生んでしまうため含めない。
                        string snapshot = string.Join("|", candidates.Select(hWnd =>
                            $"{hWnd.ToInt64():X}:{BrowserUrlCapturer.GetUrlForRestore(hWnd, entry.ProcessName)}"));
                        stableObservations = string.Equals(snapshot, previousSnapshot, StringComparison.Ordinal)
                            ? stableObservations + 1
                            : 1;
                        previousSnapshot = snapshot;

                        if (stableObservations >= requiredStableObservations)
                        {
                            ExecutionLogger.Info(
                                $"Restore preflight completed result=STABLE_NO_MATCH " +
                                $"elapsedMs={restoreStopwatch.ElapsedMilliseconds} observations={stableObservations} " +
                                $"nextAction=NAVIGATE_RESTORED_WINDOW {DescribeEntry(entry)}");
                            return;
                        }
                    }
                    else
                    {
                        // ブラウザでまだ候補ウィンドウが1つも現れていない＝プロセス起動が
                        // OSレベルでまだ完了していないだけの状態。次の即時チェックへ進む
                        // （固定時間を空けて待つのではなく、状態を問い直す）。
                        previousSnapshot = null;
                        stableObservations = 0;
                    }
                }
                else
                {
                    // 自己回復を観測する対象がブラウザ以外で、かつ即時チェックで一致しなかった
                    // 場合、そのアプリは自己回復しない種別と判断し即座に打ち切る。
                    ExecutionLogger.Info(
                        $"Restore preflight completed result=NO_SELF_RECOVERY " +
                        $"elapsedMs={restoreStopwatch.ElapsedMilliseconds} nextAction=NAVIGATE_RESTORED_WINDOW " +
                        $"{DescribeEntry(entry)}");
                    return;
                }

                // Task.Delayによる固定時間待機は行わない。OSへ制御を一度返すだけの
                // 最小限のyieldで、次の即時状態確認へ進む。
                await Task.Yield();
            }
        }

        private static async Task<bool> NavigateBrowserWindowAsync(
            IntPtr hWnd,
            ProfileEntry entry,
            string targetUrl,
            CancellationToken cancellationToken)
        {
            try
            {
                string? beforeUrl = BrowserUrlCapturer.GetUrlForRestore(hWnd, entry.ProcessName);
                bool showResult = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_RESTORE);
                bool foregroundResult = WindowHelper.TryActivateWindowForInput(hWnd);
                ExecutionLogger.Info(
                    $"Browser navigation begin beforeUrl=\"{beforeUrl}\" show={showResult} " +
                    $"foreground={foregroundResult} target=\"{targetUrl}\" {DescribeBrowserWindow(entry, hWnd)}");
                await Task.Delay(100, cancellationToken);

                var windowElement = AutomationElement.FromHandle(hWnd);
                var inputCondition = new OrCondition(
                    new PropertyCondition(
                        AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(
                        AutomationElement.ControlTypeProperty, ControlType.ComboBox));
                var inputElements = windowElement.FindAll(TreeScope.Descendants, inputCondition);
                AutomationElement? addressBar = null;
                ValuePattern? valuePattern = null;
                foreach (AutomationElement inputElement in inputElements)
                {
                    if (!inputElement.TryGetCurrentPattern(ValuePattern.Pattern, out object? candidatePattern) ||
                        candidatePattern is not ValuePattern candidateValuePattern ||
                        candidateValuePattern.Current.IsReadOnly)
                        continue;

                    string name = inputElement.Current.Name ?? string.Empty;
                    string automationId = inputElement.Current.AutomationId ?? string.Empty;
                    string className = inputElement.Current.ClassName ?? string.Empty;
                    if (automationId.StartsWith("view_", StringComparison.OrdinalIgnoreCase) ||
                        automationId.Equals("urlbar-input", StringComparison.OrdinalIgnoreCase) ||
                        className.Contains("urlbar-input", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("address", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("URL", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Search", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("アドレス", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("検索", StringComparison.OrdinalIgnoreCase))
                    {
                        addressBar = inputElement;
                        valuePattern = candidateValuePattern;
                        break;
                    }
                }

                if (addressBar == null || valuePattern == null)
                {
                    ExecutionLogger.Warn(
                        $"Browser address bar unavailable for navigation {DescribeEntry(entry)} " +
                        $"hwnd=0x{hWnd.ToInt64():X}");
                    return false;
                }

                addressBar.SetFocus();
                await Task.Delay(50, cancellationToken);
                string focusedName = addressBar.Current.Name ?? string.Empty;
                string focusedAutomationId = addressBar.Current.AutomationId ?? string.Empty;
                valuePattern.SetValue(targetUrl);
                SendKeys.SendWait("{ENTER}");
                string? afterUrl = null;
                for (int retry = 0; retry < 12; retry++)
                {
                    await Task.Delay(250, cancellationToken);
                    afterUrl = BrowserUrlCapturer.GetUrlForRestore(hWnd, entry.ProcessName);
                    if (!string.IsNullOrWhiteSpace(afterUrl) && ClassifyUrlMatch(afterUrl, targetUrl) <= UrlMatchLevel.Appended)
                        break;
                }
                ExecutionLogger.Info(
                    $"Browser navigation submitted focusedName=\"{focusedName}\" " +
                    $"focusedAutomationId=\"{focusedAutomationId}\" target=\"{targetUrl}\" " +
                    $"afterUrl=\"{afterUrl}\" {DescribeBrowserWindow(entry, hWnd)}");
                bool confirmed = !string.IsNullOrWhiteSpace(afterUrl) && AcceptsBrowserUrl(entry, hWnd, afterUrl, targetUrl, UrlMatchLevel.Appended);
                if (!confirmed)
                    ExecutionLogger.Warn(
                        $"Browser navigation not confirmed target={targetUrl} afterUrl={afterUrl} " +
                        DescribeBrowserWindow(entry, hWnd));
                return confirmed;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Browser restored window navigation failed {DescribeEntry(entry)} " +
                    $"hwnd=0x{hWnd.ToInt64():X}: {ex.Message}");
                return false;
            }
        }


        private static string GetApplicationOnlyLaunchGroupKey(ProfileEntry entry)
        {
            if (LaunchKinds.IsWindowsApp(entry))
                return $"windowsApp|{entry.AppUserModelId}";

            return $"executable|{entry.ProcessPath}|{entry.ChromeProfileDirectory}";
        }

        // ShouldSkipEntry は「配置もスキップ」する場合のみ true にする
        // Chrome/Edgeは新規ウィンドウで配置するため false のまま
        private static bool ShouldSkipEntry(ProfileEntry entry)
        {
            return IsTeamsEntryExcluded(entry);
        }

        private static async Task VerifyAndReapplyAsync(
            List<ReapplyAction> actions,
            Dictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            Screen[] orderedScreens,
            CancellationToken cancellationToken,
            ReproductionProgressService? reproductionProgress = null)
        {
            if (actions.Count == 0)
            {
                ExecutionLogger.Info("VerifyAndReapplyAsync skipped: no actions");
                return;
            }

            ExecutionLogger.Info($"VerifyAndReapplyAsync start actions={actions.Count}");

            int retries = actions.Max(action => GetVerificationAttempts(action.Entry));
            const int intervalMs = 250;
            int stablePasses = 0;
            int requiredStablePasses = actions.Max(action => GetRequiredStablePasses(action.Entry));

            for (int attempt = 0; attempt < retries; attempt++)
            {
                ThrowIfCancellationRequested(cancellationToken, $"verify-attempt-{attempt + 1}");
                ExecutionLogger.Info(
                    $"Step 4.3 verification pass start attempt={attempt + 1} actions={actions.Count}");
                bool anyReapplied = false;

                foreach (var action in actions)
                {
                    ThrowIfCancellationRequested(cancellationToken, $"verify-entry-{action.Entry.ProcessName}");
                    ExecutionLogger.Info(
                        $"Step 4.3 comparison start attempt={attempt + 1} " +
                        $"{DescribeEntry(action.Entry)} targetBounds={action.Bounds} " +
                        $"targetState={action.WindowState} tolerance={GetBoundsTolerance(action.Entry)}");
                    if (attempt >= GetVerificationAttempts(action.Entry))
                        continue;

                    if (!entryHandles.TryGetValue(action.Entry, out var current))
                        continue;

                    var resolvedHandle = GetAssignedWindowForOperation(
                        action.Entry, entryHandles, "placement-reapply",
                        reproductionProgress,
                        allowSharedTabbedWindow: reproductionProgress?.IsDisplayGroupMember(action.Entry) ?? false);
                    if (resolvedHandle == IntPtr.Zero)
                        continue;

                    string currentState = NormalizeWindowState(WindowHelper.GetWindowState(resolvedHandle));
                    bool boundsMatch = action.WindowState == "Minimized" ||
                        WindowHelper.IsPlacementClose(resolvedHandle, action.Bounds, GetBoundsTolerance(action.Entry));
                    bool stateMatch = currentState == action.WindowState;
                    var observedBounds = WindowHelper.GetStableWindowBounds(resolvedHandle);
                    ExecutionLogger.Info(
                        $"Step 4.3 comparison result attempt={attempt + 1} " +
                        $"{DescribeEntry(action.Entry)} hwnd=0x{resolvedHandle.ToInt64():X} " +
                        $"boundsMatch={boundsMatch} stateMatch={stateMatch} " +
                        $"observedBounds={observedBounds} observedState={currentState}");

                    if (!boundsMatch || !stateMatch)
                    {
                        anyReapplied = true;
                        ExecutionLogger.Warn(
                            $"Step 4.3 reapply command start attempt={attempt + 1} " +
                            $"{DescribeEntry(action.Entry)} hwnd=0x{resolvedHandle.ToInt64():X} " +
                            $"boundsMatch={boundsMatch} stateMatch={stateMatch} currentState={currentState} " +
                            $"target={action.Bounds} current={observedBounds}");
                        bool reapplyAccepted = RestoreAndMoveWindow(
                            resolvedHandle, action.Bounds, action.WindowState);
                        ExecutionLogger.Info(
                            $"Step 4.3 reapply command result attempt={attempt + 1} " +
                            $"{DescribeEntry(action.Entry)} hwnd=0x{resolvedHandle.ToInt64():X} " +
                            $"accepted={reapplyAccepted}");
                    }
                }

                if (anyReapplied)
                {
                    stablePasses = 0;
                }
                else
                {
                    stablePasses++;
                    if (stablePasses >= requiredStablePasses)
                    {
                        ExecutionLogger.Info($"VerifyAndReapplyAsync early exit attempt={attempt + 1}");
                        break;
                    }
                }

                await Task.Delay(intervalMs, cancellationToken);
            }

            ExecutionLogger.Info("VerifyAndReapplyAsync completed");
        }


        /// <summary>
        /// 確定済みエントリ（ステップ4で位置適用まで成功したもの）だけを対象に、
        /// 記録内の相対Z順をおおまかな目安として一括で反映する。
        /// zOrderは絶対順位ではなく並び順程度の軽い情報として扱うため、
        /// 一致しなければ何度も再試行して確定済みウィンドウを何度も動かし直す、
        /// という設計はとらない。一度、奥から手前へ積み上げるだけで完了とする。
        /// </summary>
        private static Dictionary<ProfileEntry, bool> RestoreRelativeZOrder(
            IEnumerable<ProfileEntry> confirmedEntries,
            Dictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            Screen[] orderedScreens,
            CancellationToken cancellationToken,
            ReproductionProgressService? reproductionProgress = null)
        {
            ThrowIfCancellationRequested(cancellationToken, "step4-2-z-order-start");
            var results = new Dictionary<ProfileEntry, bool>();
            var orderedEntries = confirmedEntries
                .Where(e => e.ZOrder.HasValue && NormalizeWindowState(e.WindowState) != "Minimized")
                // 保存時のZ=1が最前面。前面から背面の順に直接連結する。
                .OrderBy(e => e.ZOrder!.Value)
                .ToList();

            if (orderedEntries.Count <= 1)
            {
                ExecutionLogger.Info("RestoreRelativeZOrder skipped: insufficient ordered entries");
                return results;
            }

            ExecutionLogger.Info($"RestoreRelativeZOrder start count={orderedEntries.Count}");


            var orderedWindows = new List<(ProfileEntry Entry, IntPtr Handle)>();
            foreach (var entry in orderedEntries)
            {
                ThrowIfCancellationRequested(cancellationToken, $"step4-2-z-order-entry-{entry.ProcessName}");
                if (!entryHandles.ContainsKey(entry))
                    continue;

                ExecutionLogger.Info(
                    $"Step 4.2 assigned-window comparison start {DescribeEntry(entry)}");
                var hWnd = GetAssignedWindowForOperation(
                    entry, entryHandles, "z-order",
                    reproductionProgress,
                    allowSharedTabbedWindow: reproductionProgress?.IsDisplayGroupMember(entry) ?? false);
                if (hWnd != IntPtr.Zero)
                    orderedWindows.Add((entry, hWnd));
            }

            if (orderedWindows.Count <= 1)
            {
                ExecutionLogger.Info("RestoreRelativeZOrder skipped: insufficient valid windows");
                return results;
            }

            results[orderedWindows[0].Entry] = true;
            for (int index = 1; index < orderedWindows.Count; index++)
            {
                ThrowIfCancellationRequested(cancellationToken, "step4-2-z-order-apply");
                var previous = orderedWindows[index - 1];
                var current = orderedWindows[index];
                ExecutionLogger.Info(
                    $"Step 4.2 Z-order command start front=0x{previous.Handle.ToInt64():X} " +
                    $"back=0x{current.Handle.ToInt64():X} zOrder={current.Entry.ZOrder}");
                bool result = NativeMethods.SetWindowPos(
                    current.Handle,
                    previous.Handle,
                    0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE |
                    NativeMethods.SWP_NOSIZE |
                    NativeMethods.SWP_NOACTIVATE);
                results[current.Entry] = result;

                ExecutionLogger.Info(
                    $"RestoreRelativeZOrder link front=0x{previous.Handle.ToInt64():X} " +
                    $"back=0x{current.Handle.ToInt64():X} zOrder={current.Entry.ZOrder} result={result}");
            }

            for (int index = 0; index < orderedWindows.Count; index++)
            {
                ThrowIfCancellationRequested(cancellationToken, "step4-2-z-order-verify");
                ExecutionLogger.Info(
                    $"Step 4.2 Z-order comparison start index={index} " +
                    $"hwnd=0x{orderedWindows[index].Handle.ToInt64():X} " +
                    $"zOrder={orderedWindows[index].Entry.ZOrder}");
                bool abovePrevious = index == 0 || IsWindowAbove(
                    orderedWindows[index - 1].Handle, orderedWindows[index].Handle);
                bool aboveNext = index == orderedWindows.Count - 1 || IsWindowAbove(
                    orderedWindows[index].Handle, orderedWindows[index + 1].Handle);
                var entry = orderedWindows[index].Entry;
                results[entry] = results.GetValueOrDefault(entry) && abovePrevious && aboveNext;
                ExecutionLogger.Info(
                    $"RestoreRelativeZOrder verification zOrder={entry.ZOrder} " +
                    $"abovePrevious={abovePrevious} aboveNext={aboveNext} result={results[entry]}");
            }

            ExecutionLogger.Info("RestoreRelativeZOrder completed");
            return results;
        }

        // Step5の内容・位置確認を通過した対象だけを、既存ウインドウより前へ積み直す。
        // 呼び出し側はMainFormのUIスレッドで実行するため、前面化のWindows制約を回避できる。
        private static bool BringConfirmedWindowsToForeground(
            IEnumerable<ProfileEntry> confirmedEntries,
            Dictionary<ProfileEntry, (Process? process, IntPtr hWnd)> entryHandles,
            CancellationToken cancellationToken,
            ReproductionProgressService reproductionProgress)
        {
            var orderedWindows = confirmedEntries
                .Where(entry => NormalizeWindowState(entry.WindowState) != "Minimized")
                .OrderBy(entry => entry.ZOrder ?? int.MaxValue)
                .Select(entry => (Entry: entry, Handle: GetAssignedWindowForOperation(
                    entry, entryHandles, "step5-final-z-order", reproductionProgress,
                    allowSharedTabbedWindow: reproductionProgress.IsDisplayGroupMember(entry))))
                .Where(item => item.Handle != IntPtr.Zero)
                .ToList();

            if (orderedWindows.Count == 0)
            {
                ExecutionLogger.Info("Step 5 final foreground skipped: no visible confirmed windows");
                return true;
            }

            ThrowIfCancellationRequested(cancellationToken, "step5-final-z-order-start");
            // HWND_TOPだけでは、別プロセスの既存ウインドウが前に残る環境がある。
            // 背面から順に一度だけ最前面帯へ移し、直後に通常帯へ戻すと、常時最前面に
            // 残さずに通常ウインドウ群の先頭へ積み直せる。対象アプリはアクティブ化しない。
            bool commandsAccepted = true;
            for (int index = orderedWindows.Count - 1; index >= 0; index--)
            {
                ThrowIfCancellationRequested(cancellationToken, "step5-final-z-order-apply");
                var current = orderedWindows[index];
                bool promoted = NativeMethods.SetWindowPos(
                    current.Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                bool restored = NativeMethods.SetWindowPos(
                    current.Handle, NativeMethods.HWND_NOTOPMOST, 0, 0, 0, 0,
                    NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
                commandsAccepted &= promoted && restored;
                ExecutionLogger.Info(
                    $"Step 5 final foreground reinsert hwnd=0x{current.Handle.ToInt64():X} " +
                    $"zOrder={current.Entry.ZOrder} promoted={promoted} restored={restored}");
            }

            var frontmost = orderedWindows[0];

            bool relativeOrderConfirmed = commandsAccepted;
            for (int index = 1; index < orderedWindows.Count; index++)
            {
                relativeOrderConfirmed &= IsWindowAbove(
                    orderedWindows[index - 1].Handle, orderedWindows[index].Handle);
            }

            // 積み直した対象より上に、通常のアプリウインドウが残っていないかを確かめる。
            // 常時最前面の帯(タスクバー等)は通常ウインドウより必ず上にあるため数えない。
            // StartForm自身の画面は、実行後に案内のため前面へ出す設計のため数えない。
            // それ以外で上にあったウインドウはログへ残す（2026-09-18：全実行でこの確認が
            // 不合格になっていたが、どのウインドウが原因かログに残っていなかった）。
            var targetHandles = orderedWindows.Select(item => item.Handle).ToHashSet();
            uint currentProcessId = (uint)Environment.ProcessId;
            bool existingWindowAbove = false;
            int ignoredTopmost = 0, ignoredOwn = 0, ignoredNonApp = 0;
            IntPtr above = NativeMethods.GetWindow(frontmost.Handle, NativeMethods.GW_HWNDPREV);
            while (above != IntPtr.Zero)
            {
                if (NativeMethods.IsWindowVisible(above) && !targetHandles.Contains(above))
                {
                    long exStyle = NativeMethods.GetWindowLongPtr(above, NativeMethods.GWL_EXSTYLE).ToInt64();
                    NativeMethods.GetWindowThreadProcessId(above, out uint aboveProcessId);
                    string aboveProcessName = string.Empty;
                    try
                    {
                        using var aboveProcess = Process.GetProcessById((int)aboveProcessId);
                        aboveProcessName = aboveProcess.ProcessName;
                    }
                    catch
                    {
                    }

                    if ((exStyle & NativeMethods.WS_EX_TOPMOST) != 0)
                        ignoredTopmost++;
                    else if (aboveProcessId == currentProcessId)
                        ignoredOwn++;
                    else if (string.IsNullOrEmpty(aboveProcessName) ||
                             !ScreenCapturer.IsEligibleCaptureWindow(above, aboveProcessName, allowInvisible: false))
                        ignoredNonApp++;
                    else
                    {
                        existingWindowAbove = true;
                        ExecutionLogger.Warn(
                            $"Step 5 final foreground: window above restored targets " +
                            $"hwnd=0x{above.ToInt64():X} process={aboveProcessName} " +
                            $"title=\"{GetCurrentWindowTitle(above)}\"");
                        break;
                    }
                }
                above = NativeMethods.GetWindow(above, NativeMethods.GW_HWNDPREV);
            }
            ExecutionLogger.Info(
                $"Step 5 final foreground above-check ignoredTopmost={ignoredTopmost} " +
                $"ignoredOwn={ignoredOwn} ignoredNonApp={ignoredNonApp}");

            bool confirmed = relativeOrderConfirmed && !existingWindowAbove;
            ExecutionLogger.Info(
                $"Step 5 final foreground result={confirmed} commandsAccepted={commandsAccepted} " +
                $"relativeOrderConfirmed={relativeOrderConfirmed} existingWindowAbove={existingWindowAbove} " +
                $"count={orderedWindows.Count}");
            return confirmed;
        }

        private static bool IsWindowAbove(IntPtr expectedAbove, IntPtr expectedBelow)
        {
            var visited = new HashSet<IntPtr>();
            IntPtr current = NativeMethods.GetWindow(expectedBelow, NativeMethods.GW_HWNDPREV);
            while (current != IntPtr.Zero && visited.Add(current))
            {
                if (current == expectedAbove)
                    return true;
                current = NativeMethods.GetWindow(current, NativeMethods.GW_HWNDPREV);
            }
            return false;
        }

        private static (IntPtr handle, int matchCount) FindUnclaimedExactWindowForStep2(
            ProfileEntry entry,
            Dictionary<uint, string> commandLineCache,
            HashSet<IntPtr> claimedHandles,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? browserSnapshots = null)
        {
            var first = FindExistingMatchingWindow(
                entry,
                commandLineCache,
                claimedHandles,
                useRestoreUrlCapture: true,
                browserSnapshots: browserSnapshots);
            if (first == IntPtr.Zero)
                return (IntPtr.Zero, 0);

            var claimedWithFirst = new HashSet<IntPtr>(claimedHandles) { first };
            var second = FindExistingMatchingWindow(
                entry,
                commandLineCache,
                claimedWithFirst,
                useRestoreUrlCapture: true,
                browserSnapshots: browserSnapshots);
            return second == IntPtr.Zero
                ? (first, 1)
                : (first, 2);
        }

        // Step2で一致するウインドウが見つからなかった時、「内容(URL)は合っているのに
        // アカウントだけ確定して食い違っている」候補が存在するかを調べる。存在すれば、
        // 読み込み待ちのリトライではなく確定NGとして扱ってよい根拠になる（識別できない
        // だけの場合と区別するため、アカウント名を実際に読み取れた場合のみ確定扱いにする）。
        private static bool HasConfirmedAccountMismatchCandidate(
            ProfileEntry entry,
            HashSet<IntPtr> claimedHandles,
            IReadOnlyDictionary<IntPtr, BrowserWindowComparisonSnapshot>? browserSnapshots)
        {
            if (!WindowClassifier.IsBrowserProcess(entry.ProcessName))
                return false;

            string? targetFile = GetPrimaryTarget(entry);
            if (string.IsNullOrWhiteSpace(targetFile))
                return false;

            var handles = GetWindowHandlesForEntry(entry);
            handles.ExceptWith(claimedHandles);
            handles.RemoveWhere(handle => !NativeMethods.IsWindowVisible(handle));

            foreach (var hWnd in handles)
            {
                var currentUrl = GetBrowserUrlForComparison(hWnd, entry.ProcessName, browserSnapshots);
                if (string.IsNullOrWhiteSpace(currentUrl) || !UrlsMatch(currentUrl, targetFile))
                    continue;

                bool identityMatches = BrowserWindowMatchesEntryIdentity(
                    entry, hWnd, browserSnapshots, out _, out var actualProfileName);
                if (!identityMatches && !string.IsNullOrWhiteSpace(actualProfileName))
                    return true;
            }
            return false;
        }

        private static List<IntPtr> FindNewUntargetedWindowsForStep2(
            ProfileEntry entry,
            HashSet<IntPtr> baseline,
            HashSet<IntPtr> claimedHandles)
        {
            // GetWindowHandlesForEntry は既にプロセス名一致を保証しているため、
            // baseline差分で新規に出現したウィンドウIDそのものが本人確認の根拠になる。
            // firefox等、起動要求したプロセスと実ウィンドウを持つプロセスが分離するアプリでは
            // 起動時pidとの一致を追加要求すると、本来一致すべき唯一の新規候補まで除外されるため
            // pid一致は条件に含めない。
            var candidates = GetWindowHandlesForEntry(entry)
                .Where(handle =>
                    !baseline.Contains(handle) &&
                    !claimedHandles.Contains(handle));

            // ファイル・URLを持たない項目（パネル等の対象指定なしウィンドウ）は、記録時の
            // ウィンドウタイトルだけが本人確認の手がかりになる。記録タイトルがあるのに
            // 使わず「新規に見えた同一プロセスの窓」を無条件に採用すると、同じプロセスの
            // 別項目（対象指定ありの本編集窓等）を誤って横取りする。記録タイトルがある場合は
            // 一致する候補だけに絞る。
            if (!string.IsNullOrWhiteSpace(entry.CapturedWindowTitle))
            {
                candidates = candidates.Where(handle =>
                    GetCurrentWindowTitle(handle).Equals(
                        entry.CapturedWindowTitle, StringComparison.OrdinalIgnoreCase));
            }

            return candidates
                .OrderBy(handle => handle.ToInt64())
                .ToList();
        }

        // MS OfficeとLibreOfficeを同時に使うと、LibreOffice側が不規則に応答しなくなる
        // （WindowClassifier.IsMicrosoftOfficeProcessの注記参照）。本アプリでは直せないため、
        // 記録のアプリを1つも起動する前に知らせ、中止か継続かを利用者に選んでもらう。
        // 判断材料は記録の中身と今の画面の窓で、少なくとも一方が記録に含まれる場合に限る。
        private async Task ConfirmOfficeSuiteCoexistenceAsync(IReadOnlyList<ProfileEntry> activeEntries)
        {
            var profileProcessNames = activeEntries.Select(e => e.ProcessName).ToList();
            if (!profileProcessNames.Any(name =>
                    WindowClassifier.IsMicrosoftOfficeProcess(name) || WindowClassifier.IsLibreOfficeProcess(name)))
                return;

            var (coexists, profileHasOffice, profileHasLibreOffice) = WindowClassifier.DetectOfficeSuiteCoexistence(
                profileProcessNames, ScreenCapturer.GetCurrentWindowProcessNames());
            ExecutionLogger.Info(
                $"Office suite coexistence check profileOffice={profileHasOffice} " +
                $"profileLibreOffice={profileHasLibreOffice} coexists={coexists}");
            if (!coexists)
                return;

            bool proceed = OfficeSuiteCoexistenceHandler == null || await OfficeSuiteCoexistenceHandler();
            ExecutionLogger.Info($"Office suite coexistence decision proceed={proceed}");
            if (!proceed)
                throw new OperationCanceledException("MS OfficeとLibreOfficeの同時利用の知らせで、利用者が中止を選びました。");
        }

        public async Task<ProfileExecutionResult> ExecuteAsync(
            Profile profile,
            CancellationToken cancellationToken = default)
        {
            var activeEntries = profile.Entries.Where(e => e.IsActive).ToList();
            ActivatedWindowsAppProcessIds.Clear();
            var entryHandles = new Dictionary<ProfileEntry, (Process? process, IntPtr hWnd)>();
            var launchBaselines = new Dictionary<ProfileEntry, HashSet<IntPtr>>();
            // 起動前にあったウインドウの見出し。画面安定待ちで「既存ウインドウへ新しい
            // 内容が入った（見出しが変わった）」ことを出現として数えるために使う。
            var launchBaselineTitles = new Dictionary<ProfileEntry, Dictionary<IntPtr, string>>();
            // 起動命令を出した直後に、その起動で増えた窓を1つに特定できた場合の対応表。
            // 一括確認で同じアプリの窓を取り違えないための手掛かりにする。
            var launchObservedWindows = new Dictionary<ProfileEntry, IntPtr>();
            // 起動命令を出し始めた時刻。画面安定待ちで、アプリの起動時間と打ち切りを
            // そのアプリの最初の起動から数えるために使う。
            var launchStartedAtUtc = new Dictionary<ProfileEntry, DateTime>();
            var orderedScreens = GetOrderedScreens();
            var lastPositions = _lastPositionService.Load(profile.ProfileName);
            var skippedEntries = new List<ProfileEntry>();
            var runtimeSkippedEntries = new HashSet<ProfileEntry>();
            // Step1で対象のウインドウを確認できなかったが、そのアプリのウインドウは
            // 現れていたため仮の正常として続ける対象（ウインドウ操作はしない）
            var provisionalEntries = new HashSet<ProfileEntry>();
            // Step1で、起動時に結び付けた窓のアドレスが時間切れで読めず、本人と確かめ
            // られなかった対象。窓が別物だったわけではないため仮の正常（ダイアログ等を
            // 想定した扱い）へ入れず、理由を添えて終了時に知らせる（ウインドウ操作はしない）。
            var urlReadTimedOutEntries = new HashSet<ProfileEntry>();
            // Step1で、既に動いていた同じプログラムへ起動を渡したが、窓が1つも現れなかった対象。
            // 本体が窓を出さないまま動き続けている状態で、起動の指示では窓を出させられない
            // （2026-09-29実機：閉じた後も裏に残ったOutlookが、起動・受信トレイ指定・既存窓指定の
            // いずれでも窓を出さなかった）。実行全体は止めず、手動で開くよう知らせて最後まで進める。
            var runningWithoutWindowEntries = new HashSet<ProfileEntry>();
            // Step3以降の照合し直しで、確認済みの窓のアドレスが時間切れで読めなかった対象。
            // 最終確認まで通らなかったとき、知らせの理由を「読めなかった」にするために使う。
            var comparisonUrlReadTimedOutEntries = new HashSet<ProfileEntry>();
            var processHandleAssignments = new Dictionary<string, Dictionary<ProfileEntry, IntPtr>>(StringComparer.OrdinalIgnoreCase);
            var claimedNewHandles = new HashSet<IntPtr>();
            var reusedHandles = new HashSet<IntPtr>(); // 既存ウィンドウ再利用で確保済みのハンドル
            var reapplyList = new List<ReapplyAction>(); // Moved declaration here

            ExecutionLogger.Info(
                $"ExecuteAsync start profile=\"{profile.ProfileName}\" activeEntries={activeEntries.Count} log={ExecutionLogger.LogFilePath}");
            // 調査専用：画面が完全に止まっている時間を工程ごとにログへ残す（2026-10-02）。
            using var stillnessProbe = StillnessProbe.Begin("restore");

            var reproductionProgress = ReproductionProgressService.Begin(profile, activeEntries);
            ExecutionLogger.Info("Reproduction progress initialized (in-memory)");
            _restoreUrlDifferences = new UrlDifferenceTracker();

            var windowSnapshotExecutionId = $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Environment.ProcessId}";
            var windowSnapshotRecorder = WindowSnapshotRecorder.Begin(windowSnapshotExecutionId, profile.ProfileName);
            ExecutionLogger.Info($"Window snapshot recording initialized path=\"{AppPaths.WindowSnapshotPath(windowSnapshotExecutionId)}\"");

            // 正常終了・例外・中断のいずれでも、終了時点の画面全体を必ず1回記録する
            // （2026-09-12指摘：実行前後をセットで残す方が追跡しやすい）。
            try
            {

            ThrowIfCancellationRequested(cancellationToken, "execute-start");

            var duplicateTargetGroups = activeEntries
                .Where(entry => !string.IsNullOrWhiteSpace(entry.FilePath))
                .GroupBy(
                    ScreenCapturer.GetSameApplicationTargetKey,
                    StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .Select(group => (IReadOnlyList<ProfileEntry>)group.ToList())
                .ToList();
            var duplicateTargetEntries = duplicateTargetGroups
                .SelectMany(group => group)
                .ToHashSet();

            // 同一プロセス名の項目が他に無ければ、そのウィンドウが他項目とタブを共有する
            // 可能性はない。共有タブ判定(UI Automationでの走査)は該当し得る項目だけに絞り、
            // 単独ウィンドウのアプリで無駄なタブ走査を発生させない。
            var sharedProcessNameEntries = activeEntries
                .GroupBy(entry => entry.ProcessName, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Count() > 1)
                .SelectMany(group => group)
                .ToHashSet();

            for (int groupNumber = 0; groupNumber < duplicateTargetGroups.Count; groupNumber++)
            {
                var group = duplicateTargetGroups[groupNumber];
                var first = group[0];
                var zOrders = string.Join(", ", group.Select(entry =>
                    entry.ZOrder.HasValue ? $"Z順{entry.ZOrder}" : "Z順未設定"));
                ExecutionLogger.Info(
                    $"Execution preflight duplicate target accepted for distinct-window assignment " +
                    $"group={groupNumber + 1}/{duplicateTargetGroups.Count} " +
                    $"count={group.Count} zOrders={zOrders} {DescribeEntry(first)}");
            }

            reproductionProgress.CompletePreflight(duplicateTargetGroups);
            ExecutionLogger.Info(
                $"Execution preflight completed profile={profile.ProfileName} activeEntries={activeEntries.Count} " +
                $"duplicateGroups={duplicateTargetGroups.Count} " +
                $"duplicateEntries={duplicateTargetEntries.Count}");

            await ConfirmOfficeSuiteCoexistenceAsync(activeEntries);

            // WMIコマンドラインを一括取得（既存ウィンドウのファイルパスマッチングに使用）
            var commandLineCache = CommandLineParser.GetAllCommandLines("復元");

            var primaryTeamsEntry = SelectPrimaryTeamsEntry(activeEntries);
            if (primaryTeamsEntry != null)
            {
                foreach (var teamsEntry in activeEntries.Where(e => WindowClassifier.IsTeamsProcess(e.ProcessName) && !ReferenceEquals(e, primaryTeamsEntry)))
                {
                    skippedEntries.Add(teamsEntry);
                    runtimeSkippedEntries.Add(teamsEntry);
                    entryHandles[teamsEntry] = (null, IntPtr.Zero);
                    ExecutionLogger.Warn($"Entry skipped: secondary Teams entry {DescribeEntry(teamsEntry)}");
                    reproductionProgress.RecordCommandFailed(teamsEntry, "secondary Teams entry was excluded");
                }
            }

            // ステップ1単独テストでは、事前の単体起動・復元確認を行わない。
            // 各対象の通常の起動命令だけを一巡させる。

            // VS Codeは複数対象が1ウインドウを共有し得るため（実機確認済み）、
            // 同一プロファイル内に複数ある場合は既存ウインドウの再利用対象からも外し、
            // 必ずcode.cmd --new-window経由の起動命令へ回す（メモ帳と同じ考え方）。
            int vsCodeEntryCount = activeEntries.Count(
                e => e.ProcessName.Equals("Code", StringComparison.OrdinalIgnoreCase));

            // 既存ウインドウの再利用検索も、起動後の確認と同じ「まず全画面を1回把握し、
            // 記録内容と見比べるだけ」の作りへ揃える（2026-09-09指摘。ここだけ対象ごとに
            // 生の読み取りをやり直す古い作りが残っていた）。
            var step1Stopwatch = Stopwatch.StartNew();
            reproductionProgress.SetStep1Phase(1); // 実行中ダイアログの表示「1.1」＝既存ウインドウ再利用検索中
            StillnessProbe.Mark("1.1");
            reproductionProgress.SetStep1ScanProgress(0, 0, null);
            var reuseScanProgress = new InlineProgress<CaptureProgressInfo>(info =>
                reproductionProgress.SetStep1ScanProgress(info.Completed, info.Total, info.Message));
            var reuseWindowSnapshot = ScreenCapturer.CaptureCurrentWindows(reuseScanProgress, cancellationToken);
            windowSnapshotRecorder.RecordOverview(BuildOverviewRecord("before_execution", reuseWindowSnapshot));

            reproductionProgress.SetStep1Phase(2); // 実行中ダイアログの表示「1.2」＝新規起動中
            StillnessProbe.Mark("1.2");
            foreach (var entry in activeEntries)
            {
                ThrowIfCancellationRequested(cancellationToken, $"step1-{entry.ProcessName}");
                if (ShouldSkipEntry(entry))
                {
                    skippedEntries.Add(entry);
                    runtimeSkippedEntries.Add(entry);
                    entryHandles[entry] = (null, IntPtr.Zero);
                    ExecutionLogger.Warn($"Entry skipped {DescribeEntry(entry)}");
                    reproductionProgress.RecordCommandFailed(entry, "entry was excluded from execution");
                    continue;
                }

                if (IsRecordedNotepadEntry(entry))
                {
                    entryHandles[entry] = (null, IntPtr.Zero);
                    ExecutionLogger.Info(
                        $"Step 1 Notepad reuse excluded; open command required {DescribeEntry(entry)}");
                    continue;
                }

                if (entry.ProcessName.Equals("Code", StringComparison.OrdinalIgnoreCase) &&
                    vsCodeEntryCount > 1)
                {
                    entryHandles[entry] = (null, IntPtr.Zero);
                    ExecutionLogger.Info(
                        $"Step 1 VS Code multi-window reuse excluded; open command required {DescribeEntry(entry)}");
                    continue;
                }

                IntPtr matchingHandle = IntPtr.Zero;
                // 前から開いていた窓の使い回しは、アドレスが完全に同じ窓を先に取り、無ければ
                // 付け足されただけの窓を取る。それ以外の違いは利用者の別のページとみなす（2026-10-01利用者判断）。
                var reuseLevels = WindowClassifier.IsBrowserProcess(entry.ProcessName)
                    ? new[] { UrlMatchLevel.Exact, UrlMatchLevel.Appended }
                    : new[] { UrlMatchLevel.Exact };
                foreach (var reuseLevel in reuseLevels)
                {
                    if (matchingHandle != IntPtr.Zero)
                        break;
                    foreach (var candidate in reuseWindowSnapshot.EntryHandles)
                    {
                        if (reusedHandles.Contains(candidate.Value))
                            continue;
                        if (!WindowClassifier.AreEquivalentProcessNames(candidate.Key.ProcessName, entry.ProcessName))
                            continue;
                        if (!CapturedEntryMatchesRecordedEntry(candidate.Key, entry, reuseLevel))
                            continue;
                        // すでに開いていた窓の使い回しでは、アカウントの無い記録を
                        // アカウントの分かっている窓と一致させない。空を「誰でもよい」として扱うと、
                        // 同じURLの別アカウントの窓を取ってしまう（2026-09-24実機：koita8484の
                        // Gmailの記録がmhouse.nisiのGmailの窓を取った）。自分で開いた窓の確認には
                        // 当てはめない（当てはめるとBraveの記録が自分で開いた窓と一致しなくなった）。
                        if (WindowClassifier.IsBrowserProcess(entry.ProcessName) &&
                            string.IsNullOrWhiteSpace(entry.ChromeProfileDirectory) &&
                            string.IsNullOrWhiteSpace(entry.ChromeProfileName) &&
                            (!string.IsNullOrWhiteSpace(candidate.Key.ChromeProfileDirectory) ||
                             !string.IsNullOrWhiteSpace(candidate.Key.ChromeProfileName)))
                            continue;
                        matchingHandle = candidate.Value;
                        NoteCapturedUrlDifference(candidate.Key, entry);
                        break;
                    }
                }

                matchingHandle = ResolveDocumentHostWindow(entry, matchingHandle, reusedHandles);
                if (matchingHandle != IntPtr.Zero)
                {
                    entryHandles[entry] = (GetProcessForWindow(matchingHandle), matchingHandle);
                    reusedHandles.Add(matchingHandle);
                    reproductionProgress.RecordReused(entry, matchingHandle);
                    reproductionProgress.RecordWindowAssigned(entry, matchingHandle, "existing_window_reused");
                    ExecutionLogger.Info(
                        $"Step 1 test: exact existing content reused {DescribeEntry(entry)} " +
                        $"hwnd=0x{matchingHandle.ToInt64():X}");
                }
                else
                {
                    entryHandles[entry] = (null, IntPtr.Zero);
                    ExecutionLogger.Info($"Step 1 test: exact content not open; open command required {DescribeEntry(entry)}");
                }
            }

            // 既存窓として確保したハンドルも、後段の起動・復元探索では使用済みとして扱う。
            // これを統合しないと、別エントリが同じ窓を再取得して配置とURL確認が競合する。
            claimedNewHandles.UnionWith(reusedHandles);

            // ステップ1：未割り当ての各項目へ起動命令を一回ずつ送り、結果確認はステップ2へ渡す。
            // 起動命令の中にはOS側の確認ダイアログ待ち等で同期的に長時間ブロックし得るものがある
            // （例：パッケージ化アプリのCOM起動）。1件の待ちが他の項目の起動命令送信まで止めない
            // よう、各項目の起動を並行して行う。結果の書き込み（entryHandles等の共有状態と
            // reproductionProgressへの記録）だけは launchStateLock で直列化し、破損を防ぐ。

            int vivaldiEntryCount = activeEntries.Count(
                e => e.ProcessName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase));
            var launchStateLock = new object();

            // 新規起動の確認ループで「既に他対象が確保済みのウインドウ」を除外するための
            // 共有状態。
            var step1ConfirmationClaimedHandles = new HashSet<IntPtr>(reusedHandles);

            // この実行で、メモ帳が対象ごとに新しい窓で開くと見届けたか。見届けた後は空の窓を
            // 用意せず対象だけを渡し、窓の確定はステップ2の照合へ委ねる。
            bool notepadOpensOwnWindows = false;

            void LaunchEntry(ProfileEntry entry)
            {
                // フリーズ調査用: 20件を並行起動する際、どこまで実行が
                // 進んだかを追えるよう、着手した時点をまず記録する。
                ExecutionLogger.Info(
                    $"Step 1 test: launch entry begin {DescribeEntry(entry)} " +
                    $"threadId={System.Threading.Thread.CurrentThread.ManagedThreadId}");

                // 起動前のウィンドウ一覧を記録
                var baselineBeforeLaunch = GetWindowHandlesForEntry(entry);
                var baselineTitlesBeforeLaunch = baselineBeforeLaunch.ToDictionary(h => h, GetCurrentWindowTitle);
                bool processRunningBeforeLaunch = IsProcessRunning(entry.ProcessName);

                if (vivaldiEntryCount == 1 &&
                    entry.ProcessName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        LaunchVivaldiWithoutSessionHistory(entry);
                        lock (launchStateLock)
                        {
                            launchBaselines[entry] = baselineBeforeLaunch;
                            launchBaselineTitles[entry] = baselineTitlesBeforeLaunch;
                            entryHandles[entry] = (null, IntPtr.Zero);
                            ExecutionLogger.Info(
                                $"Step 1 test: Vivaldi launched without session history {DescribeEntry(entry)}");
                            reproductionProgress.RecordCommandSent(
                                entry, entry.ProcessPath, entry.FilePath ?? string.Empty);
                        }
                    }
                    catch (Exception ex)
                    {
                        lock (launchStateLock)
                        {
                            reproductionProgress.RecordCommandFailed(entry, ex.Message);
                            ExecutionLogger.Error(
                                $"Vivaldi launch without session history failed {DescribeEntry(entry)}: {ex.Message}");
                        }
                    }
                    return;
                }

                if (LaunchKinds.IsWindowsApp(entry))
                {
                    uint activatedProcessId;
                    try
                    {
                        bool useAppSpecificFileAssociation =
                            (WindowClassifier.IsPhotosProcess(entry.ProcessName) ||
                             WindowClassifier.IsPaintProcess(entry.ProcessName)) &&
                            !string.IsNullOrWhiteSpace(entry.FilePath) &&
                            File.Exists(entry.FilePath);

                        if (useAppSpecificFileAssociation)
                        {
                            string? progId = WindowsApplicationSupport.ResolveFileAssociationProgId(
                                entry.AppUserModelId!,
                                entry.FilePath,
                                "復元",
                                targetApp: entry.ProcessName) ?? entry.FileAssociationProgId;
                            entry.FileAssociationProgId = progId;

                            // ペイントの関連付けは、作りなおした直後のアカウントにはない
                            // （2026-12-23 標準_A 実機、v1.24.06）。ないときはメモ帳と同じく、
                            // 識別名で起動し、対象を起動の引数で渡す。
                            if (string.IsNullOrWhiteSpace(progId) &&
                                WindowClassifier.IsPaintProcess(entry.ProcessName))
                            {
                                activatedProcessId = RunEntryLaunchWithTimeout(
                                    "activation-arguments",
                                    entry,
                                    () => WindowsApplicationSupport.ActivatePackagedNotepad(
                                        entry.AppUserModelId!,
                                        entry.FilePath),
                                    cancellationToken);
                                ExecutionLogger.Info(
                                    $"Paint file association missing; activated with file argument " +
                                    $"{DescribeEntry(entry)} pid={activatedProcessId}");
                            }
                            else
                            {
                                if (string.IsNullOrWhiteSpace(progId))
                                {
                                    throw new InvalidOperationException(
                                        "記録されたWindowsアプリ専用のファイル関連付けを検出できませんでした。");
                                }

                                RunEntryLaunchWithTimeout(
                                    "file-association",
                                    entry,
                                    () =>
                                    {
                                        WindowsApplicationSupport.ActivateForFileAssociation(entry.FilePath!, progId);
                                        return true;
                                    },
                                    cancellationToken);
                                activatedProcessId = 0;
                                ExecutionLogger.Info(
                                    $"Windows app file association activation requested progId={progId} " +
                                    $"{DescribeEntry(entry)}");
                            }
                        }
                        else
                        {
                            activatedProcessId = RunEntryLaunchWithTimeout(
                                "activation-manager",
                                entry,
                                () => WindowsApplicationSupport.Activate(
                                    entry.AppUserModelId!,
                                    entry.FilePath),
                                cancellationToken);
                        }
                        ActivatedWindowsAppProcessIds[entry] = activatedProcessId;
                        ExecutionLogger.Info(
                            $"Windows app activation requested {DescribeEntry(entry)} pid={activatedProcessId}");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lock (launchStateLock)
                        {
                            runtimeSkippedEntries.Add(entry);
                            skippedEntries.Add(entry);
                            entryHandles[entry] = (null, IntPtr.Zero);
                            ExecutionLogger.Error(
                                $"Windows app activation failed {DescribeEntry(entry)}: {ex.Message}");
                            reproductionProgress.RecordCommandFailed(entry, ex.Message);
                        }
                        return;
                    }

                    lock (launchStateLock)
                    {
                        launchBaselines[entry] = baselineBeforeLaunch;
                        launchBaselineTitles[entry] = baselineTitlesBeforeLaunch;
                        entryHandles[entry] = (null, IntPtr.Zero);
                        ExecutionLogger.Info(
                            $"Step 1 test: Windows app activation command sent {DescribeEntry(entry)} pid={activatedProcessId}");
                        reproductionProgress.RecordCommandSent(
                            entry,
                            $"windows-app:{entry.AppUserModelId}",
                            entry.FilePath ?? string.Empty);
                    }
                    return;
                }
                // 新しいメモ帳は識別名で開く。開けなければ、これまでどおり実行ファイルで開く。
                if (WindowsApplicationSupport.IsPackagedNotepad(entry))
                {
                    try
                    {
                        uint notepadProcessId = WindowsApplicationSupport.ActivatePackagedNotepad(
                            entry.AppUserModelId!, entry.FilePath);
                        lock (launchStateLock)
                        {
                            launchBaselines[entry] = baselineBeforeLaunch;
                            launchBaselineTitles[entry] = baselineTitlesBeforeLaunch;
                            entryHandles[entry] = (null, IntPtr.Zero);
                            if (!processRunningBeforeLaunch)
                                reproductionProgress.RecordLaunchedWithoutRunningProcess(entry);
                            ExecutionLogger.Info(
                                $"Step 1 packaged Notepad activation sent {DescribeEntry(entry)} pid={notepadProcessId}");
                            reproductionProgress.RecordCommandSent(
                                entry, $"windows-app:{entry.AppUserModelId}", entry.FilePath ?? string.Empty);
                        }
                        return;
                    }
                    catch (Exception ex)
                    {
                        ExecutionLogger.Warn(
                            $"Packaged Notepad activation failed; falling back to executable {DescribeEntry(entry)}: {ex.Message}");
                    }
                }

                // 起動引数の組み立て
                var startInfo = new ProcessStartInfo
                {
                    FileName = AppPaths.ExpandUserPath(entry.ProcessPath),
                    // 記録された実行ファイルへ対象を直接渡すことを共通の既定命令とする。
                    UseShellExecute = false
                };

                bool isChromeLike =
                    entry.ProcessName.Equals("chrome", StringComparison.OrdinalIgnoreCase) ||
                    entry.ProcessName.Equals("msedge", StringComparison.OrdinalIgnoreCase) ||
                    entry.ProcessName.Equals("opera", StringComparison.OrdinalIgnoreCase) ||
                    entry.ProcessName.Equals("brave", StringComparison.OrdinalIgnoreCase) ||
                    entry.ProcessName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase);

                if (isChromeLike)
                {
                    // ArgumentList を使うことでスペースを含むプロファイル名も安全に渡せる
                    startInfo.ArgumentList.Add("--new-window");
                    if (!string.IsNullOrEmpty(entry.ChromeProfileDirectory))
                        startInfo.ArgumentList.Add(GetBrowserProfileArgument(entry.ChromeProfileDirectory!));

                    if (!string.IsNullOrEmpty(entry.FilePath))
                    {
                        startInfo.ArgumentList.Add(ResolveBrowserPdfLaunchTarget(entry.FilePath));
                    }
                }
                else if (WindowClassifier.IsGeckoBrowserProcess(entry.ProcessName) &&
                         !string.IsNullOrEmpty(entry.FilePath))
                {
                    startInfo.ArgumentList.Add("-new-window");
                    startInfo.ArgumentList.Add(entry.FilePath);
                }
                else if (entry.ProcessName.Equals("EXCEL", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrEmpty(entry.FilePath))
                {
                    startInfo.ArgumentList.Add("/x");
                    startInfo.ArgumentList.Add(entry.FilePath);
                }
                else if (entry.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrEmpty(entry.FilePath))
                {
                    startInfo.ArgumentList.Add("/n,");
                    startInfo.ArgumentList.Add(entry.FilePath);
                }
                else if (entry.ProcessName.Equals("EmEditor", StringComparison.OrdinalIgnoreCase) &&
                         !string.IsNullOrEmpty(entry.FilePath))
                {
                    // EmEditorは実行ファイルへ対象を直接渡すと、既存インスタンスの1ウインドウへ
                    // タブとして統合される（実機確認済み）。/spで別インスタンスとして起動すると
                    // 対象ごとに独立したウインドウになる。どちらで開くかは記録に従い、
                    // 記録時にタブでまとまっていた対象は指定を付けずタブへ戻す。
                    if (!TabHandlings.IsMerged(entry))
                        startInfo.ArgumentList.Add("/sp");
                    startInfo.ArgumentList.Add(entry.FilePath);
                }
                else if (IsRecordedNotepadEntry(entry) &&
                         !string.IsNullOrEmpty(entry.FilePath))
                {
                    startInfo.ArgumentList.Add(entry.FilePath);
                }
                else if (entry.ProcessName.Equals("Code", StringComparison.OrdinalIgnoreCase) &&
                         vsCodeEntryCount > 1 &&
                         !string.IsNullOrEmpty(entry.FilePath) &&
                         ResolveVSCodeCliPath(startInfo.FileName) is string codeCmdPath)
                {
                    // VS Codeは実行ファイルへ直接複数のファイルパスを渡しても、既存インスタンスの
                    // 1ウインドウへタブとして統合される（実機確認済み）。同一プロファイル内に
                    // VS Code対象が複数ある場合だけ、正規のCLIラッパー(bin\code.cmd)経由で
                    // --new-windowを付けて起動し、対象ごとに独立したウインドウを確保する。
                    // code.cmdはバッチファイルのため、コンソールを表示させずcmd.exe /c経由で呼ぶ。
                    startInfo.FileName = "cmd.exe";
                    startInfo.ArgumentList.Add("/c");
                    startInfo.ArgumentList.Add(codeCmdPath);
                    startInfo.ArgumentList.Add("--new-window");
                    startInfo.ArgumentList.Add(entry.FilePath);
                    startInfo.CreateNoWindow = true;
                    startInfo.WindowStyle = ProcessWindowStyle.Hidden;
                }
                else
                {
                    if (!string.IsNullOrEmpty(entry.FilePath))
                    {
                        startInfo.ArgumentList.Add(entry.FilePath);
                    }
                    else if (WindowClassifier.IsLibreOfficeProcess(entry.ProcessName) &&
                             WindowClassifier.GetLibreOfficeBlankDocumentSwitch(entry.CapturedWindowTitle)
                                 is string blankDocumentSwitch)
                    {
                        // ファイルなしのLibreOfficeは、記録と同じ種類の空の文書で開く。
                        startInfo.ArgumentList.Add(blankDocumentSwitch);
                    }
                }

                // .binファイルはWindowsで直接起動できない場合があるため、.exeへフォールバックする
                // 例: soffice.bin → soffice.exe
                var fileName = startInfo.FileName;
                if (fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                {
                    var exePath = Path.ChangeExtension(fileName, ".exe");
                    if (File.Exists(exePath))
                        startInfo.FileName = exePath;
                }

                Process? process;

                lock (launchStateLock)
                {
                    reproductionProgress.RecordCommandAttempting(
                        entry, startInfo.FileName, FormatStartArguments(startInfo));
                }
                try
                {
                    try
                    {
                        process = Process.Start(startInfo);
                        ExecutionLogger.Info(
                            $"Process launch requested {DescribeEntry(entry)} file=\"{startInfo.FileName}\" args=\"{FormatStartArguments(startInfo)}\" useShell={startInfo.UseShellExecute}");
                    }
                    catch
                    {
                        // 同じ実行ファイルと対象のまま、Shell Executeで一度だけ再送する。
                        startInfo.UseShellExecute = true;
                        if (startInfo.ArgumentList.Count > 0)
                        {
                            var args = new string[startInfo.ArgumentList.Count];
                            for (int i = 0; i < args.Length; i++)
                            {
                                var argument = startInfo.ArgumentList[i];
                                args[i] = argument.Contains(" ") ? $"\"{argument}\"" : argument;
                            }
                            startInfo.Arguments = string.Join(" ", args);
                            startInfo.ArgumentList.Clear();
                        }
                        process = Process.Start(startInfo);
                        ExecutionLogger.Warn(
                            $"Process launch retried with shell execute {DescribeEntry(entry)} file=\"{startInfo.FileName}\" args=\"{startInfo.Arguments}\"");
                    }
                }
                catch (Exception ex)
                {
                    lock (launchStateLock)
                    {
                        reproductionProgress.RecordCommandFailed(entry, ex.Message);
                        ExecutionLogger.Error($"Process launch failed {DescribeEntry(entry)}: {ex.Message}");
                    }
                    return;
                }

                if (process == null)
                {
                    lock (launchStateLock)
                    {
                        reproductionProgress.RecordCommandFailed(entry, "Process.Start returned no process");
                    }
                    return;
                }

                // 各対象ごとの完了待ち（WaitForInputIdle）は廃止する。起動が本当に
                // 終わったかどうかは、起動命令を出し切った後、画面全体のウインドウ数を
                // まとめて見て判定する（2026-09-10指摘）。ここでは命令を送るところまでで
                // 終える。
                lock (launchStateLock)
                {
                    launchBaselines[entry] = baselineBeforeLaunch;
                    launchBaselineTitles[entry] = baselineTitlesBeforeLaunch;
                    entryHandles[entry] = (process, IntPtr.Zero);
                    if (!processRunningBeforeLaunch)
                        reproductionProgress.RecordLaunchedWithoutRunningProcess(entry);
                    ExecutionLogger.Info(
                        $"Step 1 test: process launch command sent {DescribeEntry(entry)} pid={process.Id} " +
                        $"processRunningBeforeLaunch={processRunningBeforeLaunch}");
                    reproductionProgress.RecordCommandSent(entry, startInfo.FileName, FormatStartArguments(startInfo));
                }
            }

            // 起動命令は時差を付けて順番に送る。画面全体のウインドウ数は起動の目安として
            // 記録するだけにし、到達数で後続処理を止めない。起動後の成立は、安定待ちと
            // 全画面の個別内容確認で判定する。
            int windowCountBeforeLaunch = CountVisibleTopLevelWindows();

            int launchedCount = 0;
            var launchedEntriesThisBatch = new List<ProfileEntry>();
            // 起動はアプリごとにまとめて出す。同じアプリの項目が全体へ散らばっていると、
            // 出てきた窓がどの記録の分か見分けにくく、アプリごとの「出そろったか」の
            // 判定もそのアプリの最後の1件を出すまで始められない（2026-09-24相談）。
            // まとまりの順番も、まとまりの中の順番も、記録された重なり順のままにする。
            // 記録そのものの並びは変えない。
            // ただしファイルなしのLibreOffice Impressだけは、そのまとまりの最後へ回す。
            // Impressは起動時にテンプレートの選択画面を出すことがあり、それが開いている間
            // LibreOfficeは後から来た起動をすべて止める（2026-09-24実機確認）。
            // Windowsアプリとして起動するまとまり（ファイルの有無を問わない）は先頭へ回す。
            // 起動が立て続けになった中では、プログラムが立ち上がり窓も作られているのに、
            // Windowsが隠したまま画面に出さないことがあった（2026-10-02実機：Microsoft
            // Store。電卓も同じ形で30秒出なかった）。混み合う前に出し終える。
            var launchOrderedEntries = activeEntries
                .GroupBy(GetAppGroupKey, StringComparer.OrdinalIgnoreCase)
                .OrderBy(group => group.Any(LaunchKinds.IsWindowsApp) ? 0 : 1)
                .SelectMany(group => group.OrderBy(entry => IsLibreOfficeBlankImpressEntry(entry) ? 1 : 0))
                .ToList();
            string launchOrderSummary = string.Join(
                ", ",
                launchOrderedEntries.Select(e => e.ZOrder?.ToString() ?? "-"));
            ExecutionLogger.Info(
                "Step 1 launch order grouped by app " +
                $"groups={activeEntries.Select(GetAppGroupKey).Distinct(StringComparer.OrdinalIgnoreCase).Count()} " +
                $"entries={launchOrderedEntries.Count} order=[{launchOrderSummary}]");

            // 起動のまとまり（レーン）の中で、並べた順に1件ずつ起動する。
            async Task LaunchLaneAsync(IReadOnlyList<ProfileEntry> laneEntries)
            {
                bool isFirstInLane = true;
                foreach (var entry in laneEntries)
                {
                    bool launched = await LaunchOrderedEntryAsync(entry, isFirstInLane);
                    if (launched)
                        isFirstInLane = false;
                }
            }

            if (CurrentStartupWaitMode == RestoreMode.Speed)
            {
                // スピード重視では、ブラウザーを種類（プロセス名）ごとのレーンに分け、ブラウザー以外を
                // まとめた1レーンと並行して進める。1件ずつ起動するのは同じアプリの窓を見分けるため
                // なので、プロセス名が違えば同時に進めても見分けはつく。ChromiumとChromeは
                // どちらもchromeのため同じレーンになる。レーンの中の順番は今までどおり（2026-09-30）。
                // Windowsアプリは、他のレーンを走らせる前に順に出し終える。ブラウザーの
                // 一斉起動と重なると、窓が隠されたまま画面に出ないことがあった（2026-10-02）。
                var windowsAppEntries = launchOrderedEntries.Where(LaunchKinds.IsWindowsApp).ToList();
                if (windowsAppEntries.Count > 0)
                {
                    ExecutionLogger.Info($"Step 1 speed mode Windows apps first count={windowsAppEntries.Count}");
                    await LaunchLaneAsync(windowsAppEntries);
                }
                var lanes = launchOrderedEntries
                    .Where(e => !LaunchKinds.IsWindowsApp(e))
                    .GroupBy(
                        e => WindowClassifier.IsBrowserProcess(e.ProcessName) ? e.ProcessName : string.Empty,
                        StringComparer.OrdinalIgnoreCase)
                    .Select(group => (IReadOnlyList<ProfileEntry>)group.ToList())
                    .ToList();
                ExecutionLogger.Info($"Step 1 speed mode parallel launch lanes={lanes.Count}");
                await Task.WhenAll(lanes.Select(LaunchLaneAsync));
            }
            else
            {
                await LaunchLaneAsync(launchOrderedEntries);
            }

            // 1件の起動。起動命令を送った場合はtrueを返す。スピード重視では複数のレーンから
            // 同時に呼ばれるため、共有の状態はlaunchStateLockの中で読み書きする。
            async Task<bool> LaunchOrderedEntryAsync(ProfileEntry entry, bool isFirstInLane)
            {
                ThrowIfCancellationRequested(cancellationToken, $"launch-{entry.ProcessName}");
                lock (launchStateLock)
                {
                    if (ShouldSkipEntry(entry) || runtimeSkippedEntries.Contains(entry))
                        return false;

                    // 既にhWndが取得済みならスキップ（ステップ1で既起動を割り当て済み）
                    if (entryHandles[entry].process != null || entryHandles[entry].hWnd != IntPtr.Zero)
                        return false;
                }

                if (!isFirstInLane)
                    await Task.Delay(WaitWeights.Ms(Step1LaunchStaggerMs, WaitWeights.LaunchStagger), cancellationToken);
                bool firstLaunchOfApp;
                lock (launchStateLock)
                {
                    firstLaunchOfApp = !launchStartedAtUtc.Keys.Any(other => string.Equals(
                        GetAppGroupKey(other), GetAppGroupKey(entry), StringComparison.OrdinalIgnoreCase));
                    launchStartedAtUtc.TryAdd(entry, DateTime.UtcNow);
                }
                // 調査用：そのアプリの最初の起動の直前に、前のプログラムがまだ残っていないかを残す
                // （2026-10-02：閉じた直後の起動でLibreOfficeの回復画面が出た）。
                if (firstLaunchOfApp)
                    ExecutionLogger.Info(
                        $"Step 1 app processes before first launch app={GetAppGroupKey(entry)} {DescribeAppProcesses(entry)}");

                // 記録が単独のメモ帳は、対象を渡す前に空のウインドウを1つ用意する。
                // ただし対象が既にメモ帳で開かれている場合は、場所を指定して起動しても
                // その窓が選ばれるだけで新しい窓は増えない。空のウインドウを用意すると
                // 使われないまま残るため、その場合は用意せず既にある窓を使う
                // （2026-09-24実機：再実行で空のウインドウが2つ残り、ウインドウ数が合わなくなった）。
                // 用意できなかった場合は通常どおり対象だけを渡し、結果はステップ2の照合へ委ねる。
                IntPtr notepadSeparateWindow = IntPtr.Zero;
                IntPtr notepadAlreadyOpenWindow = IntPtr.Zero;
                HashSet<IntPtr>? notepadWindowsBeforeTarget = null;
                if (IsRecordedNotepadEntry(entry) &&
                    !TabHandlings.IsMerged(entry) &&
                    !string.IsNullOrEmpty(entry.FilePath))
                {
                    notepadAlreadyOpenWindow = FindOpenNotepadWindowForTarget(
                        entry, step1ConfirmationClaimedHandles);
                    if (notepadAlreadyOpenWindow == IntPtr.Zero && !notepadOpensOwnWindows)
                    {
                        notepadSeparateWindow = await OpenEmptyNotepadWindowAsync(entry, cancellationToken);
                        if (notepadSeparateWindow != IntPtr.Zero)
                            notepadWindowsBeforeTarget = GetWindowHandlesByProcessName(entry.ProcessName);
                    }
                }

                try
                {
                    RunEntryLaunchWithTimeout(
                        "process-launch",
                        entry,
                        () =>
                        {
                            LaunchEntry(entry);
                            return true;
                        },
                        cancellationToken);
                    // 起動命令を実際に送れた対象（起動前の一覧を持つもの）を画面安定待ちの
                    // 対象にする。プロセスを返さない起動（Windowsアプリ等）も含める。
                    // 記録済みメモ帳は1.4の照合対象外で別経路のため、待ちにも含めない。
                    lock (launchStateLock)
                    {
                        launchedCount++;
                        if (launchBaselines.ContainsKey(entry) && !IsRecordedNotepadEntry(entry))
                            launchedEntriesThisBatch.Add(entry);
                    }

                    // 既に開かれていた窓を使った場合は、起動命令でその窓が選ばれる。
                    // 新しい窓は増えないため、その窓をそのまま確定する。
                    if (notepadAlreadyOpenWindow != IntPtr.Zero)
                    {
                        lock (launchStateLock)
                        {
                            var openedProcess = entryHandles.TryGetValue(entry, out var openHandleState)
                                ? openHandleState.process
                                : null;
                            entryHandles[entry] = (openedProcess, notepadAlreadyOpenWindow);
                            step1ConfirmationClaimedHandles.Add(notepadAlreadyOpenWindow);
                            reproductionProgress.RecordWindowAssigned(
                                entry, notepadAlreadyOpenWindow, "notepad_already_open_window");
                            ExecutionLogger.Info(
                                $"Step 1 Notepad already open window used {DescribeEntry(entry)} " +
                                $"hwnd=0x{notepadAlreadyOpenWindow.ToInt64():X}");
                        }
                    }

                    // 空のウインドウを用意できていた場合は、対象がそこへ入ったことを
                    // 見届け、残った空白のタブを閉じてからウインドウIDを確定する。
                    if (notepadSeparateWindow != IntPtr.Zero)
                    {
                        var (confirmedNotepadWindow, openedInOwnWindow) = await ConfirmNotepadSeparateWindowAsync(
                            entry, notepadSeparateWindow, notepadWindowsBeforeTarget!, cancellationToken);
                        if (openedInOwnWindow)
                            notepadOpensOwnWindows = true;
                        if (confirmedNotepadWindow != IntPtr.Zero)
                        {
                            lock (launchStateLock)
                            {
                                var launchedProcess = entryHandles.TryGetValue(entry, out var notepadHandleState)
                                    ? notepadHandleState.process
                                    : null;
                                entryHandles[entry] = (launchedProcess, confirmedNotepadWindow);
                                step1ConfirmationClaimedHandles.Add(confirmedNotepadWindow);
                                reproductionProgress.RecordWindowAssigned(
                                    entry, confirmedNotepadWindow, "notepad_separate_window");
                                ExecutionLogger.Info(
                                    $"Step 1 Notepad separate window confirmed {DescribeEntry(entry)} " +
                                    $"hwnd=0x{confirmedNotepadWindow.ToInt64():X}");
                            }
                        }
                    }

                    // ブラウザーは1件ずつ起動し、その起動で出た窓をその場で結び付ける。
                    // まとめて起動すると同じアプリの窓が一度に複数現れ、どれがどの記録の
                    // 分か区別できなくなる（2026-09-24：記録の対象が見つからないまま
                    // 確認が終わり、別のプロファイルの窓だけが候補に残った）。
                    if (WindowClassifier.IsBrowserProcess(entry.ProcessName))
                    {
                        HashSet<IntPtr>? browserBaseline;
                        HashSet<IntPtr> claimedHandlesSnapshot;
                        lock (launchStateLock)
                        {
                            launchBaselines.TryGetValue(entry, out browserBaseline);
                            // 並行するレーンが書き足しても読み取りと衝突しないよう、写しを渡す。
                            claimedHandlesSnapshot = new HashSet<IntPtr>(step1ConfirmationClaimedHandles);
                        }

                        if (browserBaseline != null)
                        {
                            IntPtr observedBrowserWindow = await ObserveLaunchedWindowAsync(
                                entry,
                                browserBaseline,
                                claimedHandlesSnapshot,
                                cancellationToken);
                            if (observedBrowserWindow != IntPtr.Zero)
                            {
                                lock (launchStateLock)
                                {
                                    launchObservedWindows[entry] = observedBrowserWindow;
                                }
                                _restoreUrlDifferences?.RecordLaunchedWindow(entry, observedBrowserWindow);

                                // スピード重視では、窓が出た時点で次の起動へ進み、中身が開き
                                // 始めるまでは待たない。取りこぼしは再度の復元で補う想定（2026-09-30）。
                                if (CurrentStartupWaitMode != RestoreMode.Speed)
                                {
                                    await WaitForLaunchedWindowContentAsync(
                                        entry, observedBrowserWindow, cancellationToken);
                                }
                            }
                        }
                    }
                }
                catch (TimeoutException ex)
                {
                    lock (launchStateLock)
                    {
                        runtimeSkippedEntries.Add(entry);
                        reproductionProgress.RecordCommandFailed(entry, ex.Message);
                    }
                    ExecutionLogger.Error($"Step 1 launch entry timed out {DescribeEntry(entry)}: {ex.Message}");
                }

                return true;
            }

            ExecutionLogger.Info(
                $"Step 1 launch commands sent count={launchedCount} windowCountBeforeLaunch={windowCountBeforeLaunch}");

            // 見込み時間の目安（利用者への進行表示用、待ちの上限そのものは変えない）。
            // 通常アプリの最長設定時間＋Webページ(ブラウザー)分の設定時間の合計。
            // Webページはアプリ自身の起動速度でなくサーバー応答に左右されるため、
            // 通常アプリと同じ扱いにせず別枠で足し合わせる（2026-09-11相談）。
            var nonBrowserSpans = activeEntries
                .Where(e => !WindowClassifier.IsBrowserProcess(e.ProcessName))
                .Select(e => AppLaunchProfileStore.GetRequiredStableSpan(WindowClassifier.GetAppLaunchProfileKey(e)))
                .ToList();
            var browserSpanTotalMs = activeEntries
                .Where(e => WindowClassifier.IsBrowserProcess(e.ProcessName))
                .Sum(e => AppLaunchProfileStore.GetRequiredStableSpan(WindowClassifier.GetAppLaunchProfileKey(e)).TotalMilliseconds);
            double longestNonBrowserMs = nonBrowserSpans.Count > 0
                ? nonBrowserSpans.Max(s => s.TotalMilliseconds)
                : 0;
            ExecutionLogger.Info(
                $"Step 1 estimated total wait longestAppMs={longestNonBrowserMs} " +
                $"browserTotalMs={browserSpanTotalMs} estimatedTotalMs={longestNonBrowserMs + browserSpanTotalMs}");

            int currentWindowCountAfterLaunch = CountVisibleTopLevelWindows();
            ExecutionLogger.Info(
                $"Step 1 launch commands dispatched count={launchedCount} " +
                $"windowCountBeforeLaunch={windowCountBeforeLaunch} currentWindowCount={currentWindowCountAfterLaunch} " +
                "next=stability-and-content-confirmation");

            // 起動直後は、多数起動時ほど開き中のウインドウが多く残る（2026-09-10指摘）。
            // 確認スキャン(1.4)に入る前に、起動したアプリごとにウインドウが揃い、
            // 落ち着くまで待つ（_works\待ち時間構想.md）。
            reproductionProgress.SetStep1Phase(3); // 実行中ダイアログの表示「1.3」＝ウインドウ安定待ち中
            StillnessProbe.Mark("1.3");
            Dictionary<ProfileEntry, HashSet<IntPtr>> settleBaselines;
            Dictionary<ProfileEntry, Dictionary<IntPtr, string>> settleBaselineTitles;
            Dictionary<ProfileEntry, DateTime> settleLaunchStartedAtUtc;
            lock (launchStateLock)
            {
                settleBaselines = new Dictionary<ProfileEntry, HashSet<IntPtr>>(launchBaselines);
                settleBaselineTitles = new Dictionary<ProfileEntry, Dictionary<IntPtr, string>>(launchBaselineTitles);
                settleLaunchStartedAtUtc = new Dictionary<ProfileEntry, DateTime>(launchStartedAtUtc);
            }
            await WaitForWindowStabilityAsync(
                launchedEntriesThisBatch, settleBaselines, settleBaselineTitles, settleLaunchStartedAtUtc,
                reproductionProgress, cancellationToken);

            // 新規起動した対象は、ここまでの時点ではウインドウIDを一つも確保できていない。
            // 本来はStep1がウインドウIDの
            // 元を作り切る責任を持つため、起動命令を送っただけで完了としない。
            //
            // 対象ごとに個別に窓を追いかける（OSの通知を待つ・対象ごとに都度スキャンする）
            // のではなく、起動を出し切った後、状況抽出と共通の判定を土台にした全ウインドウ
            // 一括取得（ScreenCapturer.CaptureCurrentWindows）を一度に走らせて画面全体を
            // 把握し、そのうえで対象ごとに一致確認を行う（2026-09-09の相談により、対象ごとの
            // 個別確認から置き換え）。全ウインドウ一括取得はブラウザーのアカウントを画面から
            // 読み取る一手間を伴う重い処理のため1回だけ行い、確認できなかった対象は下の
            // 振り分けで扱う（2026-09-13に同じ対象での取り直しをやめた）。

            var pendingConfirmationEntries = activeEntries
                .Where(entry => !runtimeSkippedEntries.Contains(entry) &&
                                entryHandles.TryGetValue(entry, out var handleState) &&
                                handleState.hWnd == IntPtr.Zero &&
                                // 1つのウィンドウを共有する対象は、対象の数だけウィンドウが
                                // 現れないため、ここでの確認対象にしない。Step2のタブ確認で
                                // 受け止める（2026-09-21：まとまる対象がイレギュラー扱いとなり、
                                // 起動待ちの見直しを促す確認が毎回出ていた）。
                                !IsRecordedNotepadEntry(entry) &&
                                !TabHandlings.IsMerged(entry))
                .ToList();
            ExecutionLogger.Info(
                $"Step 1 confirmation start count={pendingConfirmationEntries.Count}");

            var step1ConfirmStopwatch = Stopwatch.StartNew();
            var remainingConfirmationEntries = new List<ProfileEntry>(pendingConfirmationEntries);
            reproductionProgress.SetStep1ConfirmationProgress(0, pendingConfirmationEntries.Count);

            int step1ConfirmationSnapshotRecordNumber = 0;


            // 全ウインドウ一括取得を1回行い、渡された対象それぞれについて一致確認を
            // 試みる。一致した対象はentryHandlesへ確定し、一致しなかった対象だけを
            // 返す。待機前の確認ループと、待機後の再確認（下記）の両方で使う共通処理
            // にすることで、「確認を打ち切った後に再確認せず失敗確定する」構造を避ける
            // （07AP9再現にあたっての改修・評価 6.2節）。
            // スピード重視では、起動時にその場で結び付けたブラウザーの窓を、アドレスを読まずに
            // 確定する。窓の実在と実行ファイル・アカウントは確かめ、アドレスは最終確認（Step5）で
            // 確かめる。確定した窓は一括取得でも読まない（2026-09-30）。
            var launchObservedConfirmedHandles = new HashSet<IntPtr>();
            if (CurrentStartupWaitMode == RestoreMode.Speed)
            {
                foreach (var entry in remainingConfirmationEntries.ToList())
                {
                    if (!launchObservedWindows.TryGetValue(entry, out var observedHandle) ||
                        observedHandle == IntPtr.Zero ||
                        !NativeMethods.IsWindow(observedHandle) ||
                        step1ConfirmationClaimedHandles.Contains(observedHandle) ||
                        !BrowserWindowMatchesEntryIdentity(entry, observedHandle))
                        continue;

                    step1ConfirmationClaimedHandles.Add(observedHandle);
                    launchObservedConfirmedHandles.Add(observedHandle);
                    var (launchedProcess, _) = entryHandles[entry];
                    entryHandles[entry] = (GetProcessForWindow(observedHandle) ?? launchedProcess, observedHandle);
                    reproductionProgress.RecordWindowAssigned(entry, observedHandle, "launch_observed_speed");
                    remainingConfirmationEntries.Remove(entry);
                    ExecutionLogger.Info(
                        $"Step 1 confirmed by launch observation without address read {DescribeEntry(entry)} " +
                        $"hwnd=0x{observedHandle.ToInt64():X}");
                }
            }

            List<ProfileEntry> ScanAndConfirmEntries(List<ProfileEntry> targets)
            {
                reproductionProgress.SetStep1Phase(4); // 実行中ダイアログの表示「1.4」＝全ウインドウ取得中
                StillnessProbe.Mark("1.4");
                // 取得処理自体が既に持っている「今何件目を確認中か」の通知を、実行中
                // ダイアログの表示へそのまま流す。これが無いと、1回の取得（数秒〜
                // 十数秒）の間、進行状況が完全に静止して見える（2026-09-09指摘）。
                reproductionProgress.SetStep1ScanProgress(0, 0, null);
                var scanProgress = new InlineProgress<CaptureProgressInfo>(info =>
                    reproductionProgress.SetStep1ScanProgress(info.Completed, info.Total, info.Message));
                ScreenCapturer.CaptureResult windowSnapshot;
                using (CurrentStartupWaitMode == RestoreMode.Speed
                    ? BrowserUrlCapturer.EnterSpeedModeProbeScope()
                    : null)
                {
                    windowSnapshot = ScreenCapturer.CaptureCurrentWindows(
                        scanProgress, cancellationToken, launchObservedConfirmedHandles);
                }
                reproductionProgress.SetStep1Phase(5); // 実行中ダイアログの表示「1.5」＝内部管理データ更新中
                StillnessProbe.Mark("1.5");
                var stillUnconfirmed = new List<ProfileEntry>();

                foreach (var entry in targets)
                {
                    IntPtr matchedHandle = IntPtr.Zero;
                    var sameProcessCandidates = new List<ProfileEntry>();

                    // 起動時にその場で結び付けた窓があれば、まずそれを内容で確かめる。
                    // 同じアプリの窓が複数あるときに、別の窓へ取り違えないようにする。
                    if (launchObservedWindows.TryGetValue(entry, out var observedHandle) &&
                        observedHandle != IntPtr.Zero &&
                        !step1ConfirmationClaimedHandles.Contains(observedHandle))
                    {
                        foreach (var candidate in windowSnapshot.EntryHandles)
                        {
                            if (candidate.Value != observedHandle)
                                continue;
                            // 本アプリが起動して現れた窓は、アドレスの違いがどの段階でも
                            // 記録の窓として受け入れ、違いは控えて終了時に！と知らせで伝える
                            // （2026-10-01利用者判断）。
                            if (CapturedEntryMatchesRecordedEntry(candidate.Key, entry, UrlMatchLevel.Different))
                            {
                                matchedHandle = observedHandle;
                                NoteCapturedUrlDifference(candidate.Key, entry);
                                urlReadTimedOutEntries.Remove(entry);
                                ExecutionLogger.Info(
                                    $"Step 1 confirmed by launch observation {DescribeEntry(entry)} " +
                                    $"hwnd=0x{observedHandle.ToInt64():X}");
                            }
                            else if (string.IsNullOrWhiteSpace(candidate.Key.FilePath) &&
                                     !windowSnapshot.UrlReadTimedOutHandles.Contains(observedHandle) &&
                                     WindowClassifier.IsBrowserProcess(entry.ProcessName) &&
                                     GetPrimaryTarget(entry) is string uncoverTarget &&
                                     !string.IsNullOrWhiteSpace(uncoverTarget) &&
                                     BrowserWindowMatchesEntryIdentity(entry, observedHandle) &&
                                     ReadUrlAfterUncovering(entry, observedHandle) is string uncoveredUrl &&
                                     AcceptsBrowserUrl(entry, observedHandle, uncoveredUrl, uncoverTarget))
                            {
                                matchedHandle = observedHandle;
                                urlReadTimedOutEntries.Remove(entry);
                                ExecutionLogger.Info(
                                    $"Step 1 confirmed by launch observation after uncovering {DescribeEntry(entry)} " +
                                    $"hwnd=0x{observedHandle.ToInt64():X}");
                            }
                            else if (windowSnapshot.UrlReadTimedOutHandles.Contains(observedHandle))
                            {
                                // 空のアドレスとの不一致は、中身が違うのでなく読めなかっただけ。
                                urlReadTimedOutEntries.Add(entry);
                                ExecutionLogger.Warn(
                                    $"Step 1 launch-observed window address read timed out {DescribeEntry(entry)} " +
                                    $"hwnd=0x{observedHandle.ToInt64():X}");
                            }
                            break;
                        }
                    }
                    // 完全に同じ窓を先に取り、無ければ付け足されただけの窓を取る（2026-10-01）。
                    foreach (var scanLevel in new[] { UrlMatchLevel.Exact, UrlMatchLevel.Appended })
                    {
                        if (matchedHandle != IntPtr.Zero ||
                            (scanLevel != UrlMatchLevel.Exact && !WindowClassifier.IsBrowserProcess(entry.ProcessName)))
                            break;
                        foreach (var candidate in windowSnapshot.EntryHandles)
                        {
                            if (step1ConfirmationClaimedHandles.Contains(candidate.Value))
                                continue;
                            if (!WindowClassifier.AreEquivalentProcessNames(candidate.Key.ProcessName, entry.ProcessName))
                                continue;
                            if (scanLevel == UrlMatchLevel.Exact)
                                sameProcessCandidates.Add(candidate.Key);
                            if (!CapturedEntryMatchesRecordedEntry(candidate.Key, entry, scanLevel))
                                continue;
                            matchedHandle = candidate.Value;
                            NoteCapturedUrlDifference(candidate.Key, entry);
                            break;
                        }
                    }

                    // 判定が「不一致」で終わった原因を、真偽値の裏に隠さない。同じアプリの
                    // 候補があったのに一致しなかった場合は、どの項目（プロファイルかURLか）
                    // で食い違ったかをここで具体的に残す（2026-09-09指摘）。同じアプリの
                    // 候補自体が無い場合は、まだ画面に現れていないだけと分かるようにする。
                    if (matchedHandle == IntPtr.Zero)
                    {
                        if (sameProcessCandidates.Count == 0)
                        {
                            ExecutionLogger.Info(
                                $"Step 1 judgment: no same-process candidate yet {DescribeEntry(entry)}");
                        }
                        else
                        {
                            foreach (var candidateEntry in sameProcessCandidates)
                            {
                                ExecutionLogger.Info(
                                    $"Step 1 judgment: same-process candidate did not match {DescribeEntry(entry)} " +
                                    $"candidateProfile=\"{candidateEntry.ChromeProfileDirectory}\" " +
                                    $"candidateFile=\"{candidateEntry.FilePath}\"");
                            }
                        }

                    }

                    // 1.4~1.5で作った画面全体の状況データは、これまでログにしか残らず
                    // メモリ上で使い捨てられていた。追跡のためファイルにも残す
                    // （2026-09-10指摘：内部メモリーだけでなく書き出しファイルとして必要）。
                    // 判定そのものは上のループ結果をそのまま使い、ここでは記録専用に
                    // 同じ比較を読み取り直すだけで判定へは影響させない。
                    var confirmSnapshotCandidates = windowSnapshot.EntryHandles
                        .Where(candidate => WindowClassifier.AreEquivalentProcessNames(
                            candidate.Key.ProcessName, entry.ProcessName))
                        .Select(candidate => new WindowSnapshotCandidateRecord
                        {
                            Hwnd = $"0x{candidate.Value.ToInt64():X}",
                            Visible = true,
                            Claimed = step1ConfirmationClaimedHandles.Contains(candidate.Value),
                            Title = candidate.Key.CapturedWindowTitle ?? string.Empty,
                            ComparisonValue = GetPrimaryTarget(candidate.Key),
                            ContentMatch = CapturedEntryMatchesRecordedEntry(candidate.Key, entry)
                        })
                        .ToList();
                    windowSnapshotRecorder.RecordEntry(new WindowSnapshotEntryRecord
                    {
                        RecordNumber = ++step1ConfirmationSnapshotRecordNumber,
                        Stage = "step1_confirm_scan",
                        ProcessName = entry.ProcessName,
                        Target = GetPrimaryTarget(entry) ?? string.Empty,
                        RawCandidateCount = confirmSnapshotCandidates.Count,
                        ClaimedCandidateCount = confirmSnapshotCandidates.Count(c => c.Claimed),
                        Candidates = confirmSnapshotCandidates,
                        Decision = matchedHandle == IntPtr.Zero ? "no_match_still_unconfirmed" : "matched_window_scan",
                        DecisionHwnd = matchedHandle == IntPtr.Zero ? null : $"0x{matchedHandle.ToInt64():X}"
                    });

                    matchedHandle = ResolveDocumentHostWindow(entry, matchedHandle, step1ConfirmationClaimedHandles);
                    if (matchedHandle != IntPtr.Zero)
                    {
                        urlReadTimedOutEntries.Remove(entry);
                        step1ConfirmationClaimedHandles.Add(matchedHandle);
                        var (launchedProcess, _) = entryHandles[entry];
                        entryHandles[entry] = (GetProcessForWindow(matchedHandle) ?? launchedProcess, matchedHandle);
                        reproductionProgress.RecordWindowAssigned(entry, matchedHandle, "window_scan_observed");
                        ExecutionLogger.Info(
                            $"Step 1 confirmation succeeded {DescribeEntry(entry)} " +
                            $"hwnd=0x{matchedHandle.ToInt64():X} " +
                            $"elapsedMs={step1ConfirmStopwatch.ElapsedMilliseconds}");
                        continue;
                    }

                    stillUnconfirmed.Add(entry);
                }

                return stillUnconfirmed;
            }

            // 確認待ちが1件も無い（全対象を既存の窓で確定済み等）ときは、一括取得を
            // 行わない。全窓が開いたままの再実行で、確認対象0件のまま約30秒の取得を
            // していた（2026-09-27実機ログ）。
            if (remainingConfirmationEntries.Count > 0)
                remainingConfirmationEntries = ScanAndConfirmEntries(remainingConfirmationEntries);
            reproductionProgress.SetStep1ConfirmationProgress(
                pendingConfirmationEntries.Count - remainingConfirmationEntries.Count,
                pendingConfirmationEntries.Count);
            ExecutionLogger.Info(
                $"Step 1 confirmation scan completed total={pendingConfirmationEntries.Count} " +
                $"remaining={remainingConfirmationEntries.Count} " +
                $"elapsedMs={step1ConfirmStopwatch.ElapsedMilliseconds}");

            // 1.4〜1.5で確認できなかった対象は、途中で止めて利用者に尋ねない（AGENTS.md
            // 第10章：起動時に確認・選択・修復案内等のダイアログが出て1回の起動で複数の
            // ウインドウが現れた場合は、ダイアログへ操作せず仮の正常として続ける）。
            // - そのアプリのウインドウが起動後に現れている: 仮の正常として続ける。
            //   ダイアログを対象と取り違えないよう、以降の移動・大きさ変更・前後の
            //   並べ替えの対象から外し、終了時の知らせは出さず、結果に！だけ残す。
            // - 1枚も現れていない: 起動そのものができていないため、知らせを出して
            //   実行全体を中止する（2026-09-25利用者判断）。ただし既に動いていた同じ
            //   プログラムへ起動を渡した場合は、本体が窓を出さずに動き続けている状態のため、
            //   中止せず手動で開くよう知らせて最後まで進める（2026-09-29利用者判断）。
            // 設定時間はNGごとに1秒増やし、設定画面では該当アプリの行を赤くして
            // 見直せるようにする。
            // - 起動時に結び付けた窓のアドレスが時間切れで読めなかった: 窓は現れて
            //   おり起動待ちの不足でもないため、上の2つに入れない。ウインドウ操作は
            //   せず、結果に！を残し、理由を終了時に知らせる（2026-09-27利用者判断）。
            bool HasAnyWindowAppearedForApp(ProfileEntry entry)
            {
                // 同じアプリの2件目以降の起動前一覧には1件目の新しいウインドウが含まれ
                // 得るため、画面安定待ちと同じく最初に起動した対象の一覧を起動前とする
                // （起動前一覧は起動のたびに増えるだけなので、最も少ないものが最初）。
                string groupKey = GetAppGroupKey(entry);
                var baselineOwner = settleBaselines.Keys
                    .Where(candidate => string.Equals(
                        GetAppGroupKey(candidate), groupKey, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(candidate => settleBaselines[candidate].Count)
                    .FirstOrDefault();
                var baseline = baselineOwner != null
                    ? settleBaselines[baselineOwner]
                    : new HashSet<IntPtr>();
                var baselineTitles = baselineOwner != null &&
                    settleBaselineTitles.TryGetValue(baselineOwner, out var titles)
                    ? titles
                    : new Dictionary<IntPtr, string>();

                var current = GetWindowHandlesForEntry(entry);
                int newWindowCount = current.Count(h => !baseline.Contains(h));
                int retitledCount = current.Count(h =>
                    baselineTitles.TryGetValue(h, out var baselineTitle) &&
                    !string.Equals(baselineTitle, GetCurrentWindowTitle(h), StringComparison.Ordinal));
                ExecutionLogger.Info(
                    $"Step 1 unconfirmed target window appearance newWindows={newWindowCount} " +
                    $"retitledWindows={retitledCount} baselineWindows={baseline.Count} " +
                    $"{DescribeEntry(entry)}");
                return newWindowCount + retitledCount > 0;
            }

            var noWindowEntries = new List<ProfileEntry>();
            var irregularRecordedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in remainingConfirmationEntries)
            {
                ThrowIfCancellationRequested(cancellationToken, "step1-unconfirmed-classification");
                if (urlReadTimedOutEntries.Contains(entry))
                {
                    ExecutionLogger.Warn(
                        $"Step 1 unconfirmed because the address read timed out; " +
                        $"proceeding without window operations {DescribeEntry(entry)}");
                    continue;
                }
                bool anyWindowAppeared = HasAnyWindowAppearedForApp(entry);
                // 動いていた本体へ起動を渡して窓が出なかったのは、本体が窓を出さない状態の
                // ためで、待ち時間の不足ではない。待ちを延ばしても窓は出ないため、1秒足さない
                // （2026-09-29実機：止まったOutlookの失敗3回で30秒が33秒に増えていた）。
                // スピード重視は取りこぼしを想定のうちとするため、その取りこぼしで
                // 一覧の時間を延ばさない（通常起動の待ちへ持ち込まない。2026-09-30）。
                // 延ばすのは1回の実行につき1アプリ1秒まで。件数ぶん足すと、1つの原因（回復画面
                // など）で同じアプリの10件が確認できなかっただけで10秒延びる（2026-10-02実機：
                // LibreOfficeが回復画面で止まった2回で10秒が30秒になった）。
                if (CurrentStartupWaitMode != RestoreMode.Speed &&
                    (anyWindowAppeared || !IsOpenHandedToRunningProgram(entry, reproductionProgress)) &&
                    irregularRecordedApps.Add(WindowClassifier.GetAppLaunchProfileKey(entry)))
                    AppLaunchProfileStore.RecordIrregular(WindowClassifier.GetAppLaunchProfileKey(entry));

                if (anyWindowAppeared)
                {
                    provisionalEntries.Add(entry);
                    ExecutionLogger.Warn(
                        $"Step 1 unconfirmed, window appeared; proceeding as provisional normal " +
                        $"without window operations {DescribeEntry(entry)}");
                }
                else if (IsOpenHandedToRunningProgram(entry, reproductionProgress))
                {
                    LogWindowsAppLaunchDiagnostics(entry, "step1-no-window");
                    runningWithoutWindowEntries.Add(entry);
                    ExecutionLogger.Warn(
                        $"Step 1 unconfirmed, no window appeared from the already running program; " +
                        $"continuing and asking the user to open it manually {DescribeEntry(entry)}");
                }
                else
                {
                    LogWindowsAppLaunchDiagnostics(entry, "step1-no-window");
                    noWindowEntries.Add(entry);
                    ExecutionLogger.Warn(
                        $"Step 1 unconfirmed, no window appeared {DescribeEntry(entry)}");
                }
            }

            if (noWindowEntries.Count > 0)
            {
                var applicationNames = noWindowEntries
                    .Select(WindowClassifier.GetDisplayApplicationName)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                ExecutionLogger.Warn(
                    $"Step 1 aborting: no window appeared count={noWindowEntries.Count} " +
                    $"apps=[{string.Join(", ", applicationNames)}]");
                if (NoWindowAbortHandler != null)
                    await NoWindowAbortHandler(applicationNames);
                throw new OperationCanceledException("Step1で起動したアプリのウインドウが現れなかったため中止しました。");
            }
            reproductionProgress.SetStep1ConfirmationProgress(
                pendingConfirmationEntries.Count, pendingConfirmationEntries.Count);
            // Step1でウインドウIDを確保できなかった対象は、Step2の対象にしない
            // （Step2はStep1が確保したウインドウIDの検証だけを行う。探索はStep1の責任）。
            // 複数対象が1つのウインドウを共有する場合（メモ帳、および記録時にタブで
            // まとまっていた対象）は、対象の数だけウインドウが現れないため、この確認
            // ループの対象外とする。これらはStep2のタブ確認で受け止める。
            foreach (var entry in activeEntries)
            {
                if (runtimeSkippedEntries.Contains(entry) ||
                    IsRecordedNotepadEntry(entry) ||
                    TabHandlings.IsMerged(entry))
                    continue;
                if (entryHandles.TryGetValue(entry, out var handleState) && handleState.hWnd == IntPtr.Zero)
                {
                    runtimeSkippedEntries.Add(entry);
                    skippedEntries.Add(entry);
                    if (urlReadTimedOutEntries.Contains(entry))
                    {
                        reproductionProgress.RecordNotice(entry, UrlReadTimedOutNotice);
                        ExecutionLogger.Warn(
                            $"Step 1 address read timed out, excluded from Step 2 and window operations {DescribeEntry(entry)}");
                        continue;
                    }
                    if (provisionalEntries.Contains(entry))
                    {
                        reproductionProgress.RecordNotice(
                            entry,
                            IsOpenHandedToRunningProgram(entry, reproductionProgress)
                                ? PendingOpenAfterAlertNotice
                                : "起動後に対象のウインドウを確認できなかったため、位置や大きさを変えずに進めました。");
                        ExecutionLogger.Warn(
                            $"Step 1 provisional normal, excluded from Step 2 and window operations {DescribeEntry(entry)}");
                        continue;
                    }
                    if (runningWithoutWindowEntries.Contains(entry))
                    {
                        reproductionProgress.RecordCommandFailed(entry, RunningWithoutWindowNotice);
                        ExecutionLogger.Warn(
                            $"Step 1 running program showed no window, excluded from Step 2 {DescribeEntry(entry)}");
                        continue;
                    }
                    reproductionProgress.RecordCommandFailed(
                        entry, "Step 1 could not confirm a window ID for this target.");
                    ExecutionLogger.Warn(
                        $"Step 1 did not confirm a window, excluded from Step 2 {DescribeEntry(entry)}");
                }
            }

            reproductionProgress.CompleteStep1();

            {
                var step2Stopwatch = Stopwatch.StartNew();
                var step2ClaimedHandles = new HashSet<IntPtr>(reusedHandles);
                var step2CommandLineCache = CommandLineParser.GetAllCommandLines("復元");
                var step2RequiredEntries = activeEntries
                    .Where(entry => !runtimeSkippedEntries.Contains(entry))
                    .ToList();
                var tabMergedEntries = new List<ProfileEntry>();
                // タブとして確認できた項目ごとの、まとまり先のウィンドウ
                var tabMergedHosts = new Dictionary<ProfileEntry, IntPtr>();
                var launchOnlyEntries = new List<ProfileEntry>();
                int step2PassNumber = 0;
                // 「確認できない」ではなく「確認できて違うと確定した」項目は、以降のパスで
                // 何度読み直しても結果は変わらない。同じ項目を毎パス読み直す無駄を避けるため、
                // 確定した時点でこの項目だけをリトライ対象から外す（起動の遅いアプリのために
                // 確保している残りパス数を、確定済みの不一致が消費しないようにする）。
                var step2ConfirmedMismatchEntries = new HashSet<ProfileEntry>();

                // 未解決項目は、1巡して進展がなければ判定結果を保持してステップ3へ持ち越す。
                while (true)
                {
                    ThrowIfCancellationRequested(cancellationToken, "step2-pass-start");
                    step2PassNumber++;

                    // 時間やフォールバック回数を根拠にした終了条件が何らかの理由で機能しなかった
                    // 場合でも、パス数そのものに上限を設けて必ず打ち切る（過去に120パス超の
                    // ノンストップ再試行でシステムフリーズに至った事例があり、フリーズすると
                    // 記録そのものが残らないため、時間計測とは独立した最後の安全弁として設ける）。
                    if (step2PassNumber > ScaleRetryLimit(Step2MaxPasses))
                    {
                        var safetyLimitBlockedEntries = step2RequiredEntries
                            .Where(entry => !reproductionProgress.IsStep2ReadyForHandoff(entry))
                            .ToList();
                        foreach (var entry in safetyLimitBlockedEntries)
                        {
                            reproductionProgress.RecordStep2Blocked(entry);
                        }
                        ExecutionLogger.Warn(
                            $"Step 2 stopped by pass count safety limit pass={step2PassNumber} " +
                            $"limit={ScaleRetryLimit(Step2MaxPasses)} blocked={safetyLimitBlockedEntries.Count} " +
                            $"required={step2RequiredEntries.Count}");
                        break;
                    }

                    int passStartUnassigned = step2RequiredEntries.Count(
                        entry => entryHandles[entry].hWnd == IntPtr.Zero);
                    int passStartAssigned = step2RequiredEntries.Count(entry =>
                        entryHandles[entry].hWnd != IntPtr.Zero &&
                        !reproductionProgress.IsStep2IdentityConfirmed(entry));
                    int passStartPlaced = step2RequiredEntries.Count(
                        reproductionProgress.IsStep2IdentityConfirmed);
                    reproductionProgress.RecordStep2Pass(
                        step2PassNumber, passStartUnassigned, passStartAssigned, passStartPlaced);
                    StillnessProbe.Mark($"2.pass{step2PassNumber}");
                    ExecutionLogger.Info(
                        $"Step 2 pass start pass={step2PassNumber} unassigned={passStartUnassigned} " +
                        $"assignedNotConfirmed={passStartAssigned} confirmed={passStartPlaced} " +
                        $"required={step2RequiredEntries.Count}");
                    var progressedThisPass = new HashSet<ProfileEntry>();
                    step2CommandLineCache = CommandLineParser.GetAllCommandLines("復元");
                    // Step2はパス内で未確定項目を順に処理するため、対象を1件探すたびに
                    // 同一プロセス名の全ウィンドウのプロファイルをUI Automationで読み直すと、
                    // 未確定件数の二乗に近い回数の重い読み取りが発生し体感の遅延になる
                    // （実機ログで同一ウィンドウのプロファイル判定が1パス中に最大18回観測）。
                    // Step1と同じ方式で、このパスの間だけ有効なスナップショットを一度だけ取得し
                    // 使い回す。ループ対象は下のforeachと同じく未確定項目だけであり、
                    // 確認済みエントリのプロセスまでスナップショット取得の対象に含めると、
                    // 既に不要になったウィンドウの読み直しでパスごとの所要時間が伸びる。
                    // スナップショットを使うのは、ウインドウIDが未割り当てで探し直す項目だけ
                    // である。Step1で割り当て済みの項目はその結果を信用して読み直さないため、
                    // 探し直す項目が無いパスでは取得しない（2026-09-25 Brave 6窓の実機ログで、
                    // 全件割り当て済みなのに全ウインドウのアカウントを読み直し約12秒を要した）。
                    var step2SearchEntries = step2RequiredEntries
                        .Where(entry => !reproductionProgress.IsStep2IdentityConfirmed(entry) &&
                                        entryHandles[entry].hWnd == IntPtr.Zero)
                        .ToList();
                    var step2BrowserSnapshots = CaptureBrowserWindowSnapshots(
                        step2SearchEntries, cancellationToken);

                    foreach (var entry in step2RequiredEntries)
                    {
                        ThrowIfCancellationRequested(
                            cancellationToken, $"step2-pass-{step2PassNumber}-{entry.ProcessName}");
                        if (reproductionProgress.IsStep2IdentityConfirmed(entry) ||
                            step2ConfirmedMismatchEntries.Contains(entry))
                            continue;

                        var (launchedProcess, step1Handle) = entryHandles[entry];
                        IntPtr step2Handle;
                        bool assignedThisPass = false;

                    if (step1Handle != IntPtr.Zero)
                    {
                        // Step1（1.4〜1.5の一括撮影による内容一致）で割り当て済みの
                        // ウインドウは、その結果をそのまま信用する。ここでURLを別経路
                        // （CaptureBrowserWindowSnapshots／GetBrowserUrlForComparison）で
                        // 取得し直して再比較すると、取得経路の違いによる食い違いを
                        // Step1の判定と矛盾する形で拾ってしまう。存在・重複の確認は
                        // この後のGetAssignedWindowForOperationで行う。
                        step2Handle = step1Handle;
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(GetPrimaryTarget(entry)))
                        {
                            if (!launchBaselines.TryGetValue(entry, out var baseline))
                            {
                                reproductionProgress.RecordStep2State(
                                    entry,
                                    "management_state_incomplete",
                                    "An untargeted open command has no observation baseline.",
                                    null,
                                    null,
                                    step2PassNumber);
                                continue;
                            }

                            var candidates = FindNewUntargetedWindowsForStep2(
                                entry,
                                baseline,
                                step2ClaimedHandles);
                            if (candidates.Count != 1)
                            {
                                string state = candidates.Count == 0
                                    ? "window_not_observed"
                                    : "multiple_windows_observed";
                                reproductionProgress.RecordStep2State(
                                    entry,
                                    state,
                                    candidates.Count == 0
                                        ? "No new window is currently visible for the open command."
                                        : $"The open command has {candidates.Count} possible new windows; none was selected.",
                                    null,
                                    null,
                                    step2PassNumber);
                                ExecutionLogger.Warn(
                                    $"Step 2 untargeted window unresolved pass={step2PassNumber} state={state} " +
                                    $"candidateCount={candidates.Count} {DescribeEntry(entry)}");
                                continue;
                            }

                            step2Handle = candidates[0];
                        }
                        else
                        {
                            var exactMatch = FindUnclaimedExactWindowForStep2(
                                entry,
                                step2CommandLineCache,
                                step2ClaimedHandles,
                                step2BrowserSnapshots);
                            bool equivalentDuplicateCanClaimFirst =
                                exactMatch.matchCount > 1 &&
                                duplicateTargetEntries.Contains(entry) &&
                                exactMatch.handle != IntPtr.Zero;
                            if (equivalentDuplicateCanClaimFirst)
                            {
                                ExecutionLogger.Info(
                                    $"Step 2 equivalent duplicate assigned one distinct exact window " +
                                    $"pass={step2PassNumber} matchCountAtLeast={exactMatch.matchCount} " +
                                    $"{DescribeEntry(entry)} hwnd=0x{exactMatch.handle.ToInt64():X}");
                            }
                            else if (exactMatch.matchCount != 1)
                            {
                                // 内容(URL)は合っているのにアカウントだけ確定して食い違う候補が
                                // あるなら、これは「まだ確認できない」のではなく「確認できて
                                // 違うと分かった」。次のパスで読み直しても結果は変わらないため、
                                // リトライを続けず確定NGとして扱う。
                                if (exactMatch.matchCount == 0 &&
                                    HasConfirmedAccountMismatchCandidate(entry, step2ClaimedHandles, step2BrowserSnapshots))
                                {
                                    reproductionProgress.RecordStep2State(
                                        entry,
                                        "identity_mismatch_confirmed",
                                        "A window with matching content was found, but its account was confirmed to differ from the recorded one.",
                                        null,
                                        null,
                                        step2PassNumber);
                                    reproductionProgress.RecordStep2Blocked(entry);
                                    step2ConfirmedMismatchEntries.Add(entry);
                                    ExecutionLogger.Warn(
                                        $"Step 2 confirmed account mismatch, retry stopped pass={step2PassNumber} " +
                                        $"{DescribeEntry(entry)}");
                                    continue;
                                }

                                string state = exactMatch.matchCount == 0
                                    ? "window_not_observed"
                                    : "multiple_exact_windows_observed";
                                reproductionProgress.RecordStep2State(
                                    entry,
                                    state,
                                    exactMatch.matchCount == 0
                                        ? "The requested content is not currently identifiable on screen."
                                        : "More than one unclaimed window exactly matches the reproduction record.",
                                    null,
                                    null,
                                    step2PassNumber);
                                ExecutionLogger.Warn(
                                    $"Step 2 targeted window unresolved pass={step2PassNumber} state={state} " +
                                    $"matchCount={exactMatch.matchCount} {DescribeEntry(entry)}");
                                continue;
                            }

                            step2Handle = exactMatch.handle;
                        }

                        entryHandles[entry] = (
                            GetProcessForWindow(step2Handle) ?? launchedProcess,
                            step2Handle);
                        assignedThisPass = true;
                        progressedThisPass.Add(entry);
                        ExecutionLogger.Info(
                            $"Step 2 window assigned pass={step2PassNumber} source=open_command_observed " +
                            $"{DescribeEntry(entry)} hwnd=0x{step2Handle.ToInt64():X}");
                    }
                    // Step2はウインドウIDの実在・一意性・本人確認だけを行う（AGENTS.md
                    // 12章）。対象専用のウインドウが見つからない場合にタブの中身を読みに
                    // 行って救済する処理は、Step2の役割を超えるため置かない（2026-09-10
                    // 指摘：同じ対象が既に開いているならStep1側の課題として扱う）。
                    ExecutionLogger.Info(
                        $"Step 2 diag pass={step2PassNumber} {DescribeEntry(entry)} " +
                        $"hwnd=0x{step2Handle.ToInt64():X} stage=claimed-handles-add-start");
                    if (!step2ClaimedHandles.Add(step2Handle) && step2Handle != step1Handle)
                    {
                        reproductionProgress.RecordStep2State(
                            entry,
                            "window_already_used",
                            "The observed window is already used by another management record.",
                            step2Handle,
                            GetCurrentWindowTitle(step2Handle),
                            step2PassNumber);
                        if (assignedThisPass)
                            entryHandles[entry] = (launchedProcess, IntPtr.Zero);
                        ExecutionLogger.Error(
                            $"Step 2 duplicate window use prevented pass={step2PassNumber} {DescribeEntry(entry)} " +
                            $"hwnd=0x{step2Handle.ToInt64():X}");
                        continue;
                    }

                    ExecutionLogger.Info(
                        $"Step 2 diag pass={step2PassNumber} {DescribeEntry(entry)} " +
                        $"hwnd=0x{step2Handle.ToInt64():X} stage=record-window-assigned-start assignedThisPass={assignedThisPass}");
                    if (assignedThisPass)
                    {
                        reproductionProgress.RecordWindowAssigned(
                            entry, step2Handle, "open_command_observed");
                    }
                    ExecutionLogger.Info(
                        $"Step 2 diag pass={step2PassNumber} {DescribeEntry(entry)} " +
                        $"hwnd=0x{step2Handle.ToInt64():X} stage=get-assigned-window-start");
                    step2Handle = GetAssignedWindowForOperation(
                        entry, entryHandles,
                        $"step2-pass-{step2PassNumber}-before-window-operations",
                        reproductionProgress);
                    ExecutionLogger.Info(
                        $"Step 2 diag pass={step2PassNumber} {DescribeEntry(entry)} " +
                        $"stage=get-assigned-window-done hwnd=0x{step2Handle.ToInt64():X}");
                    if (step2Handle == IntPtr.Zero)
                    {
                        reproductionProgress.RecordStep2State(entry, "assigned_window_identity_failed",
                            "The assigned window failed its identity check before window operations.",
                            null, null, step2PassNumber);
                        continue;
                    }

                    ExecutionLogger.Info(
                        $"Step 2 diag pass={step2PassNumber} {DescribeEntry(entry)} " +
                        $"hwnd=0x{step2Handle.ToInt64():X} stage=record-identity-confirmed-start");
                    reproductionProgress.RecordStep2IdentityConfirmed(
                        entry, step2Handle, GetCurrentWindowTitle(step2Handle), step2PassNumber);
                    ExecutionLogger.Info(
                        $"Step 2 identity confirmed pass={step2PassNumber} " +
                        $"{DescribeEntry(entry)} hwnd=0x{step2Handle.ToInt64():X}");
                    progressedThisPass.Add(entry);
                    }

                    // 配置済み項目は再操作しないが、ステップ2を抜けるまではIDを監視対象から外さない。
                    // 一度ready_candidateへ確定した項目は、この読み取り確認自体を完了済みとして
                    // 二度と対象にしない（確定は一度読み込めた時点で成立し、以後は見に行かない）。
                    // 重複ウィンドウID検出のためのハンドル集合だけは、既にready_candidateの項目も
                    // 含めて全件から作る。
                    var exitObservedHandles = new HashSet<IntPtr>(
                        step2RequiredEntries
                            .Where(reproductionProgress.IsStep2ReadyForHandoff)
                            .Select(entry => entryHandles[entry].hWnd)
                            .Where(handle => handle != IntPtr.Zero));
                    foreach (var entry in step2RequiredEntries)
                    {
                        if (reproductionProgress.IsStep2ReadyForHandoff(entry))
                            continue;
                        if (!reproductionProgress.IsStep2IdentityConfirmed(entry))
                            continue;

                        // このパス内の直前のループ(識別確認)は対象ごとに中止確認しているが、
                        // この終了時観測ループには同じ確認が抜けていた（2026-09-12指摘：対象数が
                        // 多い実行でこのループの完走に時間がかかる間、中止操作を受け付けられない）。
                        ThrowIfCancellationRequested(
                            cancellationToken, $"step2-pass-{step2PassNumber}-exit-observation-{entry.ProcessName}");

                        // 終了時観測は対象1件ごとにUI Automationを伴い得る重い処理（共有タブ
                        // 再確認）を含み、成功時はここから次の対象へ進むまでログを一切出さない
                        // 死角になっていた（2026-09-10指摘：この空白のせいで、どの対象の処理中に
                        // 止まったかをログだけから特定できなかった）。対象ごとの開始を先に記録する。
                        ExecutionLogger.Info(
                            $"Step 2 exit observation start pass={step2PassNumber} {DescribeEntry(entry)}");

                        var (assignedProcess, assignedHandle) = entryHandles[entry];
                        bool exists = assignedHandle != IntPtr.Zero && NativeMethods.IsWindow(assignedHandle);
                        // Step2の出口ではウインドウの実在・一意性・本人確認だけを見る
                        // （AGENTS.md 12章）。タブの中身を読みに行く救済処理は置かない
                        // （2026-09-10指摘）。
                        bool unique = exists && exitObservedHandles.Add(assignedHandle);
                        bool identityMatches = unique &&
                            WindowMatchesEntryIdentity(entry, assignedHandle);
                        // 内容（URL）の再確認はしない。この項目は既にStep2の入口で一度、
                        // 実際の画面内容を読み込んで一致を確認済み（確定の定義は一度読み込めた時点で成立する）。
                        // ここでの出口確認は、ウィンドウの実在・一意性・実行ファイル一致だけを見る。
                        bool contentRequirementSatisfied = identityMatches;
                        if (!exists || !unique || !identityMatches || !contentRequirementSatisfied)
                        {
                            string reason = !exists
                                ? "The assigned window ID no longer exists at the Step 2 exit observation."
                                : !unique
                                    ? "The assigned window ID is duplicated at the Step 2 exit observation."
                                    : !identityMatches
                                        ? "The assigned window no longer matches the recorded application identity at the Step 2 exit observation."
                                        : "The assigned window no longer displays the recorded target at the Step 2 exit observation.";
                            step2ClaimedHandles.Remove(assignedHandle);
                            entryHandles[entry] = (assignedProcess, IntPtr.Zero);
                            reproductionProgress.RecordWindowAssignmentLost(
                                entry, assignedHandle, reason, step2PassNumber);
                            ExecutionLogger.Warn(
                                $"Step 2 exit observation invalidated pass={step2PassNumber} " +
                                $"{DescribeEntry(entry)} hwnd=0x{assignedHandle.ToInt64():X} reason={reason}");
                            continue;
                        }

                        reproductionProgress.RecordWindowIdentityCheck(
                            entry, assignedHandle,
                            $"step2-pass-{step2PassNumber}-exit-observation", true);
                        reproductionProgress.RecordStep2HandoffObservation(
                            entry, assignedHandle, step2PassNumber);
                        ExecutionLogger.Info(
                            $"Step 2 exit observation confirmed pass={step2PassNumber} " +
                            $"{DescribeEntry(entry)} hwnd=0x{assignedHandle.ToInt64():X}");
                    }

                    int passEndUnassigned = step2RequiredEntries.Count(
                        entry => entryHandles[entry].hWnd == IntPtr.Zero);
                    int passEndAssigned = step2RequiredEntries.Count(entry =>
                        entryHandles[entry].hWnd != IntPtr.Zero &&
                        !reproductionProgress.IsStep2IdentityConfirmed(entry));
                    int passEndPlaced = step2RequiredEntries.Count(
                        reproductionProgress.IsStep2IdentityConfirmed);
                    reproductionProgress.RecordStep2Pass(
                        step2PassNumber, passEndUnassigned, passEndAssigned, passEndPlaced);
                    reproductionProgress.RecordStep2ExitSnapshot(step2RequiredEntries);
                    int passEndReady = step2RequiredEntries.Count(
                        reproductionProgress.IsStep2ReadyForHandoff);
                    ExecutionLogger.Info(
                        $"Step 2 pass end pass={step2PassNumber} progressed={progressedThisPass.Count} " +
                        $"unassigned={passEndUnassigned} assignedNotConfirmed={passEndAssigned} " +
                        $"confirmed={passEndPlaced} readyForHandoff={passEndReady} " +
                        $"retryRequired={step2RequiredEntries.Count - passEndReady} " +
                        $"required={step2RequiredEntries.Count}");

                    if (passEndReady == step2RequiredEntries.Count)
                        break;

                    // 進展のないパスが続いたら、残っている項目が同じウィンドウのタブへ
                    // まとまっていないかをここで確かめる。まとまっていれば何度読み直しても
                    // 独立したウィンドウは現れないため、安全上限まで空回りさせない。
                    if (progressedThisPass.Count == 0 && step2PassNumber >= Step2TabMergeCheckPass)
                    {
                        var mergedDuringPass = TakeTabMergedEntries(
                            step2RequiredEntries, reproductionProgress, tabMergedHosts);
                        if (mergedDuringPass.Count > 0)
                        {
                            step2RequiredEntries = step2RequiredEntries.Except(mergedDuringPass).ToList();
                            tabMergedEntries.AddRange(mergedDuringPass);
                            ExecutionLogger.Info(
                                $"Step 2 tab-merged entries removed from required set pass={step2PassNumber} " +
                                $"merged={mergedDuringPass.Count} required={step2RequiredEntries.Count}");
                            if (step2RequiredEntries.Count(reproductionProgress.IsStep2ReadyForHandoff)
                                == step2RequiredEntries.Count)
                            {
                                break;
                            }
                        }
                    }

                    await Task.Delay(100, cancellationToken);
                }

                reproductionProgress.CompleteStep2(step2RequiredEntries);

                // メモ帳は、記録が別々の項目でも、開くと1つのウィンドウのタブへまとまる。
                // この分は独立したウィンドウを持てないため確認が通らないが、対象自体は
                // 開けている。失敗として全体を止めず、知らせへ変えて次の工程へ進む。
                // 待機の途中で見分けられなかった分を、ここでもう一度だけ確かめる。
                var mergedAtEnd = TakeTabMergedEntries(
                    step2RequiredEntries, reproductionProgress, tabMergedHosts);
                if (mergedAtEnd.Count > 0)
                {
                    step2RequiredEntries = step2RequiredEntries.Except(mergedAtEnd).ToList();
                    tabMergedEntries.AddRange(mergedAtEnd);
                }

                // 場所を指定しない「アプリのみ起動」の項目は、起動できた時点で役目を
                // 果たしている。今のメモ帳のように新しいウィンドウを作らず既存の
                // ウィンドウのタブへ入るアプリでは独立したウィンドウを確認できないが、
                // それで全体を止めず、知らせへ変えて次の工程へ進む。
                var launchOnlyAtEnd = TakeLaunchOnlyEntries(step2RequiredEntries, reproductionProgress);
                if (launchOnlyAtEnd.Count > 0)
                {
                    step2RequiredEntries = step2RequiredEntries.Except(launchOnlyAtEnd).ToList();
                    launchOnlyEntries.AddRange(launchOnlyAtEnd);
                }

                var step2BlockedEntries = step2RequiredEntries
                    .Where(entry => !reproductionProgress.IsStep2IdentityConfirmed(entry))
                    .ToList();
                if (step2BlockedEntries.Count > 0)
                {
                    ExecutionLogger.Warn(
                        $"Step 2 stopped before Step 3 required={step2RequiredEntries.Count} " +
                        $"confirmed={step2RequiredEntries.Count - step2BlockedEntries.Count} " +
                        $"blocked={step2BlockedEntries.Count}");
                    var step2Failures = step2BlockedEntries.Select(entry =>
                    {
                        return new ExecutionTargetFailure(
                            WindowClassifier.GetDisplayApplicationName(entry),
                            GetPrimaryTarget(entry) ?? string.Empty,
                            "独立した対象ウィンドウを確認できなかったため、位置変更前で終了しました。");
                    }).ToList();
                    return new ProfileExecutionResult(step2Failures);
                }

                ExecutionLogger.Info(
                    $"Step 2 handoff completed required={step2RequiredEntries.Count} " +
                    $"confirmed={step2RequiredEntries.Count} next=step3");

                if (!reproductionProgress.TryBeginStep3(
                    step2RequiredEntries, out var step3Entries, out string? step3StartReason))
                {
                    ExecutionLogger.Error(
                        $"Step 3 was not started profile={profile.ProfileName} reason={step3StartReason}");
                    // 何も知らせずに終わると、利用者には正常終了と区別がつかない。
                    // 位置変更へ進めなかったことを、対象を添えて伝える。
                    var step3NotStartedFailures = step2RequiredEntries
                        .Where(entry => !reproductionProgress.IsStep2IdentityConfirmed(entry))
                        .Select(entry => new ExecutionTargetFailure(
                            WindowClassifier.GetDisplayApplicationName(entry),
                            GetPrimaryTarget(entry) ?? string.Empty,
                            "位置変更へ進めないまま終了しました。"))
                        .ToList();
                    if (step3NotStartedFailures.Count == 0)
                    {
                        step3NotStartedFailures.Add(new ExecutionTargetFailure(
                            profile.ProfileName ?? string.Empty,
                            string.Empty,
                            "位置変更へ進めないまま終了しました。"));
                    }
                    return new ProfileExecutionResult(step3NotStartedFailures);
                }

                StillnessProbe.Mark("3");
                var step3SeenHandles = new HashSet<IntPtr>();
                var step3RecoveryAttemptCounts = new Dictionary<ProfileEntry, int>();
                int step3RecoveryMaxAttemptsPerEntry = ScaleRetryLimit(3);

                // Step2確定後にアプリ内部でウィンドウIDが入れ替わっていないかを、Step2と同じ
                // 本人確認・内容確認基準(WindowContentMatchesEntry)で掴み直す。他項目が使用中の
                // ハンドルと直前の失効ハンドルは除外し、候補が一意に1つだけ見つかった場合だけ
                // 採用する（不変条件6：誤操作を避ける）。上限は項目ごとにStep3〜Step4を通じて
                // step3RecoveryMaxAttemptsPerEntry回まで（10.12節）。位置適用済みの箇所から
                // 呼ぶ場合はreapplyBoundsで新しいハンドルへ保存位置を再適用する。
                IntPtr? TryRecoverManagedHandle(
                    ProfileEntry recoveryEntry, IntPtr staleHandle, Rectangle? reapplyBounds, string stage)
                {
                    int usedAttempts = step3RecoveryAttemptCounts.GetValueOrDefault(recoveryEntry);
                    if (usedAttempts >= step3RecoveryMaxAttemptsPerEntry)
                        return null;

                    // 消失から本編集窓の生成までに空白があるアプリでは、探した瞬間に
                    // まだ候補が無いことがある（実機確認：位置適用直後の数ミリ秒後）。
                    // 対象プロセスが生きている間は、短い間隔・回数の上限付きで待つ。
                    Process? lastKnownProcess = entryHandles.TryGetValue(recoveryEntry, out var lastAssigned)
                        ? lastAssigned.process
                        : null;
                    const int recoveryPollIntervalMs = 200;
                    int recoveryPollMaxAttempts = ScaleRetryLimit(20); // 合計最大4秒（スピード重視は2.8秒）
                    List<IntPtr> recoveryCandidates = new();
                    for (int pollAttempt = 0; pollAttempt < recoveryPollMaxAttempts; pollAttempt++)
                    {
                        ThrowIfCancellationRequested(cancellationToken, $"{stage}-recovery-poll-{pollAttempt + 1}");
                        ExecutionLogger.Info(
                            $"{stage} recovery poll start poll={pollAttempt + 1}/{recoveryPollMaxAttempts} " +
                            $"{DescribeEntry(recoveryEntry)} staleHwnd=0x{staleHandle.ToInt64():X}");
                        var claimedByOtherEntries = entryHandles
                            .Where(pair => !ReferenceEquals(pair.Key, recoveryEntry) && pair.Value.hWnd != IntPtr.Zero)
                            .Select(pair => pair.Value.hWnd)
                            .ToHashSet();
                        recoveryCandidates = GetWindowHandlesForEntry(recoveryEntry)
                            .Where(candidate => NativeMethods.IsWindow(candidate) &&
                                candidate != staleHandle &&
                                !step3SeenHandles.Contains(candidate) &&
                                !claimedByOtherEntries.Contains(candidate) &&
                                WindowContentMatchesEntry(recoveryEntry, candidate))
                            .ToList();
                        ExecutionLogger.Info(
                            $"{stage} recovery poll result poll={pollAttempt + 1}/{recoveryPollMaxAttempts} " +
                            $"{DescribeEntry(recoveryEntry)} candidates={recoveryCandidates.Count} " +
                            $"handles=[{string.Join(",", recoveryCandidates.Select(h => $"0x{h.ToInt64():X}"))}]");

                        if (recoveryCandidates.Count == 1)
                        {
                            // 候補が見つかっても、UI Automationで利用者操作可能な状態
                            // (ReadyForUserInteraction)を申告できるアプリでは、その状態に
                            // なるまで待つ。対応していないアプリ(問い合わせ不可)では、
                            // 見つかった時点で採用する（固定待機だけに頼らない、10.12節）。
                            var interactionState = TryGetWindowInteractionState(recoveryCandidates[0]);
                            if (interactionState is null || interactionState == WindowInteractionState.ReadyForUserInteraction)
                                break;
                            ExecutionLogger.Info(
                                $"{stage} recovery candidate not ready state={interactionState} " +
                                $"hwnd=0x{recoveryCandidates[0].ToInt64():X} {DescribeEntry(recoveryEntry)}");
                        }

                        bool processStillAlive;
                        try { processStillAlive = lastKnownProcess != null && !lastKnownProcess.HasExited; }
                        catch { processStillAlive = false; }
                        if (!processStillAlive || pollAttempt == recoveryPollMaxAttempts - 1)
                            break;

                        if (cancellationToken.WaitHandle.WaitOne(recoveryPollIntervalMs))
                            ThrowIfCancellationRequested(cancellationToken, $"{stage}-recovery-wait");
                    }
                    if (recoveryCandidates.Count != 1)
                        return null;

                    int attemptNumber = usedAttempts + 1;
                    IntPtr recoveredHandle = recoveryCandidates[0];
                    step3RecoveryAttemptCounts[recoveryEntry] = attemptNumber;
                    reproductionProgress.RecordStep3HandleRecovered(
                        recoveryEntry, staleHandle, recoveredHandle, attemptNumber);
                    entryHandles[recoveryEntry] = (GetProcessForWindow(recoveredHandle), recoveredHandle);
                    if (reapplyBounds.HasValue)
                    {
                        bool placementReapplied = RestoreAndMoveWindow(recoveredHandle, reapplyBounds.Value, "Normal");
                        ExecutionLogger.Info(
                            $"{stage} recovery reapplied placement accepted={placementReapplied} " +
                            $"{DescribeEntry(recoveryEntry)} hwnd=0x{recoveredHandle.ToInt64():X}");
                    }
                    ExecutionLogger.Warn(
                        $"{stage} recovery attempt={attemptNumber} " +
                        $"previousHandle=0x{staleHandle.ToInt64():X} recoveredHandle=0x{recoveredHandle.ToInt64():X} " +
                        $"{DescribeEntry(recoveryEntry)}");
                    return recoveredHandle;
                }

                foreach (var entry in step3Entries)
                {
                    ThrowIfCancellationRequested(cancellationToken, $"step3-{entry.ProcessName}");
                    ExecutionLogger.Info(
                        $"Step 3 entry processing start contentRecheckSkipped={SkipContentRecheckAtIntake} " +
                        $"{DescribeEntry(entry)}");
                    string? target = GetPrimaryTarget(entry);

                    bool hasManagedHandle;
                    IntPtr hWnd;
                    bool windowExists;
                    bool unique;
                    bool identityMatches;
                    bool contentMatches;
                    Rectangle? actualBounds;
                    string? actualState;
                    string? intakeReason;

                    while (true)
                    {
                        hasManagedHandle = reproductionProgress.TryGetAssignedWindowHandle(
                            entry, out hWnd);
                        windowExists = hasManagedHandle && NativeMethods.IsWindow(hWnd);
                        unique = windowExists && (step3SeenHandles.Add(hWnd) ||
                            (sharedProcessNameEntries.Contains(entry) && FindSharedTabbedWindow(entry) == hWnd));
                        identityMatches = unique && WindowMatchesEntryIdentity(entry, hWnd);
                        bool contentReadTimedOut = false;
                        contentMatches = identityMatches &&
                            (string.IsNullOrWhiteSpace(target) ||
                             SkipContentRecheckAtIntake ||
                             WindowContentMatchesEntryForComparison(entry, hWnd, out contentReadTimedOut));
                        if (contentReadTimedOut)
                            comparisonUrlReadTimedOutEntries.Add(entry);
                        actualBounds = windowExists
                            ? WindowHelper.GetStableWindowBounds(hWnd)
                            : null;
                        actualState = windowExists
                            ? NormalizeWindowState(WindowHelper.GetWindowState(hWnd))
                            : null;
                        intakeReason = !hasManagedHandle
                            ? "managed_window_id_missing"
                            : !windowExists
                                ? "managed_window_no_longer_exists"
                                : !unique
                                    ? "managed_window_id_duplicated"
                                    : !identityMatches
                                        ? "managed_window_identity_mismatch"
                                        : contentReadTimedOut
                                            ? "managed_window_content_read_timed_out"
                                        : !contentMatches
                                            ? "managed_window_content_mismatch"
                                            : null;

                        if (intakeReason == null)
                            break;

                        // 窓そのものは本人と確かめられており、読めなかっただけなので、
                        // 別の窓を探し直さない。
                        if (contentReadTimedOut)
                            break;

                        if (TryRecoverManagedHandle(entry, hWnd, null, "step3-intake") == null)
                            break;
                    }

                    reproductionProgress.RecordWindowIdentityCheck(
                        entry, hWnd, "step3-pre-change-inspection",
                        identityMatches, intakeReason);
                    if (intakeReason != null)
                    {
                        reproductionProgress.RecordStep3PreChangeInspection(
                            entry, "carried_over", intakeReason,
                            hasManagedHandle ? hWnd : null,
                            windowExists ? GetCurrentWindowTitle(hWnd) : null,
                            contentMatches, actualBounds, actualState);
                        reproductionProgress.RecordStep3Carryover(
                            entry,
                            "step2_result", intakeReason,
                            "The Step 2 result remains unresolved at Step 3 intake.");
                        ExecutionLogger.Warn(
                            $"Step 3 carryover reason={intakeReason} " +
                            $"userActionRequired=False {DescribeEntry(entry)}");
                        continue;
                    }

                    reproductionProgress.RecordStep3PreChangeInspection(
                        entry, "ready_for_change", null, hWnd,
                        GetCurrentWindowTitle(hWnd), true, actualBounds, actualState);

                    if (!reproductionProgress.IsDisplayGroupRepresentative(entry))
                    {
                        reproductionProgress.RecordStep3Normalization(entry, hWnd,
                            GetCurrentWindowTitle(hWnd), null, "not_required",
                            "Placement is managed by the display-group representative.");
                        continue;
                    }

                    // Chromiumは、既存プロセスへ--new-windowで起動命令を送っても新規ウィンドウに
                    // ならず既存ウィンドウへ新タブとして追加されることがある（実機確認済み）。
                    // 記録対象があり複数タブなら、ウィンドウごと閉じて記録対象URLで開き直すことで
                    // 単一タブへ戻す。位置適用より前に行い、開き直した新規ウィンドウへ以降の処理を
                    // 引き継ぐ。
                    // Vivaldiは、Step 1でプロセス終了とセッション復元データの削除を済ませたうえで
                    // 記録対象URLのみを渡して起動するため、この開き直し処理は不要（該当する
                    // LaunchVivaldiWithoutSessionHistory を参照）。
                    if (!string.IsNullOrWhiteSpace(target) &&
                        WindowClassifier.IsChromium(entry))
                    {
                        for (int reopenAttempt = 0; reopenAttempt < 3; reopenAttempt++)
                        {
                            ThrowIfCancellationRequested(cancellationToken, $"step3-reopen-{entry.ProcessName}");
                            var currentTabNames = TabConsolidator.GetTabNames(
                                hWnd, entry.ProcessName, GetCurrentWindowTitle(hWnd), "復元");
                            if (currentTabNames is not { Count: > 1 })
                                break;

                            IntPtr reopenedHandle = ReopenSingleTabWindow(entry, hWnd, cancellationToken);
                            if (reopenedHandle == IntPtr.Zero)
                            {
                                ExecutionLogger.Warn(
                                    $"Step 3 window reopen failed; keeping original window " +
                                    $"attempt={reopenAttempt} {DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
                                break;
                            }

                            hWnd = reopenedHandle;
                            reproductionProgress.RecordWindowHandleReplaced(
                                entry, hWnd, "reopened_for_duplicate_tabs");
                            // 重なりの並べ替え（Step4）と最後の積み直し（Step5）はこの対応表で
                            // 窓を引くため、開き直した窓へ差し替える（2026-10-01実機：閉じた古い窓を
                            // 見て並べ替えから外れていた）。
                            entryHandles[entry] = (GetProcessForWindow(hWnd), hWnd);
                            ExecutionLogger.Info(
                                $"Step 3 window reopened due to duplicate tabs attempt={reopenAttempt} " +
                                $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");

                            // Vivaldi自身の遅延セッション復元を観測できるだけの猶予を置く。
                            await Task.Delay(WaitWeights.Ms(1500, WaitWeights.BrowserReopenDelay), cancellationToken);
                        }
                    }

                    var capturedBounds = GetCapturedBounds(entry, orderedScreens);
                    if (!capturedBounds.HasValue)
                    {
                        reproductionProgress.RecordStep2PlacementCommand(
                            entry, hWnd, GetCurrentWindowTitle(hWnd),
                            Rectangle.Empty, "Normal", false);
                        ExecutionLogger.Error(
                            $"Step 3 placement source missing {DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
                    }
                    else
                    {
                        ExecutionLogger.Info(
                            $"Step 3 placement command start {DescribeEntry(entry)} " +
                            $"hwnd=0x{hWnd.ToInt64():X} bounds={capturedBounds.Value}");
                        bool placementAccepted = RestoreAndMoveWindow(hWnd, capturedBounds.Value, "Normal");
                        reproductionProgress.RecordStep2PlacementCommand(
                            entry, hWnd, GetCurrentWindowTitle(hWnd),
                            capturedBounds.Value, "Normal", placementAccepted);
                        ExecutionLogger.Info(
                            $"Step 3 placement command accepted={placementAccepted} {DescribeEntry(entry)} " +
                            $"hwnd=0x{hWnd.ToInt64():X} bounds={capturedBounds.Value} state=Normal");
                    }

                    if (string.IsNullOrWhiteSpace(target))
                    {
                        reproductionProgress.RecordStep3Normalization(
                            entry, hWnd, GetCurrentWindowTitle(hWnd), null,
                            "not_required", "No recorded content target requires tab adjustment.");
                        continue;
                    }

                    if (WindowClassifier.IsNotepad(entry))
                    {
                        reproductionProgress.RecordStep3Normalization(
                            entry, hWnd, GetCurrentWindowTitle(hWnd), null,
                            "not_required", "Notepad shared tabs are preserved.");
                        continue;
                    }

                    // 割り当てられたウインドウを他のどの記録とも共有していない場合、複数タブに
                    // なりようがないため、タブ探索そのものを行わない（アプリ名での判定ではなく、
                    // Step2終了時点の割り当て結果が実際に重複していたかどうかで判定する。
                    // 2026-09-15指摘：この判定材料自体は用意されていたが未配線だった）。
                    if (!reproductionProgress.IsDisplayGroupMember(entry))
                    {
                        // 未起動から開いたWebページの窓だけ、アプリ自身が前回のタブを同じ窓へ
                        // 復元していないかを確かめる（2026-09-19実機確認：Operaは未起動から
                        // 開くと、起動指定に関係なく前回のタブを戻したうえで記録URLを足す。
                        // 起動中なら新しい窓に1タブで開く）。タブを閉じられなければ窓ごと開き直し、
                        // 開き直した窓へ位置を掛け直す。
                        IntPtr restoredCheckHandle = DetectAppRestoredTabs(
                            entry, hWnd, target, reproductionProgress, cancellationToken);
                        if (restoredCheckHandle != hWnd)
                        {
                            hWnd = restoredCheckHandle;
                            // 重なりの並べ替え（Step4）と最後の積み直し（Step5）はこの対応表で
                            // 窓を引くため、開き直した窓へ差し替える（2026-10-01実機：Opera・Braveが
                            // 閉じた古い窓のまま並べ替えから外れ、記録どおりの前後にならなかった）。
                            entryHandles[entry] = (GetProcessForWindow(hWnd), hWnd);
                            if (capturedBounds.HasValue)
                            {
                                bool replacementAccepted = RestoreAndMoveWindow(hWnd, capturedBounds.Value, "Normal");
                                reproductionProgress.RecordStep2PlacementCommand(
                                    entry, hWnd, GetCurrentWindowTitle(hWnd),
                                    capturedBounds.Value, "Normal", replacementAccepted);
                                ExecutionLogger.Info(
                                    $"Step 3 placement command after reopen accepted={replacementAccepted} " +
                                    $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X} bounds={capturedBounds.Value}");
                            }
                        }
                        reproductionProgress.RecordStep3Normalization(
                            entry, hWnd, GetCurrentWindowTitle(hWnd), null,
                            "not_required", "Assigned window is not shared with another recorded entry.");
                        continue;
                    }

                    TabConsolidationResult tabResult;
                    bool postWindowExists;
                    bool postContentMatches;
                    while (true)
                    {
                        // このループはTryRecoverManagedHandleがnullを返すまで繰り返し得るが、
                        // 中止確認が抜けていた（2026-09-12指摘：タブ数が多い対象でこのループの
                        // 繰り返しが続く間、中止操作を受け付けられなかった）。
                        ThrowIfCancellationRequested(cancellationToken, $"step3-tab-normalization-{entry.ProcessName}");
                        ExecutionLogger.Info(
                            $"Step 3 tab normalization start {DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
                        tabResult = TabConsolidator.ConsolidateVerifiedTarget(
                            hWnd, entry.ProcessName, GetCurrentWindowTitle(hWnd), DescribeEntry(entry));
                        postWindowExists = NativeMethods.IsWindow(hWnd);
                        bool postIdentityMatches = postWindowExists &&
                            WindowMatchesEntryIdentity(entry, hWnd);
                        bool postReadTimedOut = false;
                        postContentMatches = postIdentityMatches &&
                            ConfirmedManagedWindowContentMatchesEntry(entry, hWnd, out postReadTimedOut);
                        if (postContentMatches)
                            break;
                        if (postReadTimedOut)
                        {
                            comparisonUrlReadTimedOutEntries.Add(entry);
                            break;
                        }

                        var recovered = TryRecoverManagedHandle(entry, hWnd, capturedBounds, "step3-post-tab-check");
                        if (recovered == null)
                            break;
                        hWnd = recovered.Value;
                    }
                    if (!postContentMatches)
                    {
                        reproductionProgress.RecordStep3Normalization(
                            entry, hWnd,
                            postWindowExists ? GetCurrentWindowTitle(hWnd) : string.Empty,
                            tabResult, "carried_over",
                            "window_replaced_after_step3_action");
                        reproductionProgress.RecordStep3Carryover(
                            entry, "window", "window_replaced_after_step3_action",
                            "The managed window ID or recorded content changed during the single Step 3 operation.");
                        continue;
                    }

                    if (tabResult.IsSuccessful)
                    {
                        string state = tabResult.State is
                            TabConsolidationState.NoTabStructure or
                            TabConsolidationState.AlreadySingle
                            ? "not_required"
                            : "completed";
                        reproductionProgress.RecordStep3Normalization(
                            entry, hWnd, GetCurrentWindowTitle(hWnd),
                            tabResult, state, tabResult.Reason);
                    }
                    else
                    {
                        reproductionProgress.RecordStep3Normalization(
                            entry, hWnd, GetCurrentWindowTitle(hWnd),
                            tabResult, "carried_over", tabResult.Reason);
                        reproductionProgress.RecordStep3Carryover(
                            entry, "tab_normalization", tabResult.State.ToString(),
                            tabResult.Reason ?? "Normal Step 3 tab adjustment did not complete.");
                    }
                }

                reproductionProgress.CompleteStep3Evaluation(step3Entries);
                ExecutionLogger.Info(
                    $"Step 3 completed profile={profile.ProfileName} received={step3Entries.Count}");

                ExecutionLogger.Info(
                    $"Step 4.1 phase transition start profile={profile.ProfileName} entries={step3Entries.Count}");
                reproductionProgress.SetStep4Phase(1);
                StillnessProbe.Mark("4.1");
                ExecutionLogger.Info("Step 4.1 phase displayed");
                await Task.Delay(StepDisplayMinimumDurationMs, cancellationToken);
                var step4Entries = new List<ProfileEntry>();
                foreach (var entry in step3Entries)
                {
                    ThrowIfCancellationRequested(cancellationToken, $"step4-1-display-state-{entry.ProcessName}");
                    ExecutionLogger.Info($"Step 4.1 entry processing start {DescribeEntry(entry)}");
                    if (!reproductionProgress.IsDisplayGroupRepresentative(entry))
                    {
                        ExecutionLogger.Info(
                            $"Step 4.1 state record start state=4.1_not_required {DescribeEntry(entry)}");
                        reproductionProgress.RecordStep4State(
                            entry, "4.1_not_required", "Managed by group representative.");
                        ExecutionLogger.Info(
                            $"Step 4.1 state recorded state=4.1_not_required {DescribeEntry(entry)}");
                        continue;
                    }
                    string? target = GetPrimaryTarget(entry);
                    ExecutionLogger.Info(
                        $"Step 4.1 intake comparison start {DescribeEntry(entry)} target=\"{target}\"");
                    bool hasManagedHandle = reproductionProgress.TryGetAssignedWindowHandle(entry, out IntPtr hWnd);
                    bool windowExists = hasManagedHandle && NativeMethods.IsWindow(hWnd);
                    bool identityMatches = windowExists && WindowMatchesEntryIdentity(entry, hWnd);
                    bool contentReadTimedOut = false;
                    bool contentMatches = identityMatches &&
                        (string.IsNullOrWhiteSpace(target) ||
                         SkipContentRecheckAtIntake ||
                         ConfirmedManagedWindowContentMatchesEntry(entry, hWnd, out contentReadTimedOut));
                    if (contentReadTimedOut)
                        comparisonUrlReadTimedOutEntries.Add(entry);
                    ExecutionLogger.Info(
                        $"Step 4.1 intake comparison result {DescribeEntry(entry)} " +
                        $"contentRecheckSkipped={SkipContentRecheckAtIntake} " +
                        $"hwnd=0x{hWnd.ToInt64():X} hasManagedHandle={hasManagedHandle} " +
                        $"windowExists={windowExists} identityMatches={identityMatches} " +
                        $"contentMatches={contentMatches} contentReadTimedOut={contentReadTimedOut}");
                    // 読めなかっただけの窓は、別の窓を探し直さない。
                    if (!contentMatches && !contentReadTimedOut)
                    {
                        ExecutionLogger.Info(
                            $"Step 4.1 managed-window recovery start {DescribeEntry(entry)} " +
                            $"staleHwnd=0x{hWnd.ToInt64():X}");
                        var recovered = TryRecoverManagedHandle(
                            entry, hWnd, GetCapturedBounds(entry, orderedScreens), "step4-intake");
                        if (recovered != null)
                        {
                            hWnd = recovered.Value;
                            hasManagedHandle = true;
                            windowExists = true;
                            identityMatches = WindowMatchesEntryIdentity(entry, hWnd);
                            contentMatches = identityMatches &&
                                (string.IsNullOrWhiteSpace(target) ||
                                 ConfirmedManagedWindowContentMatchesEntry(entry, hWnd, out contentReadTimedOut));
                            if (contentReadTimedOut)
                                comparisonUrlReadTimedOutEntries.Add(entry);
                            ExecutionLogger.Info(
                                $"Step 4.1 recovery comparison result {DescribeEntry(entry)} " +
                                $"hwnd=0x{hWnd.ToInt64():X} identityMatches={identityMatches} " +
                                $"contentMatches={contentMatches}");
                        }
                    }
                    if (!contentMatches)
                    {
                        string reason = !hasManagedHandle ? "managed_window_id_missing" :
                            !windowExists ? "managed_window_no_longer_exists" :
                            !identityMatches ? "managed_window_identity_mismatch" :
                            contentReadTimedOut ? "managed_window_content_read_timed_out" :
                            "managed_window_content_mismatch";
                        ExecutionLogger.Warn(
                            $"Step 4.1 state record start state=4.1_excluded reason={reason} " +
                            $"{DescribeEntry(entry)}");
                        reproductionProgress.RecordStep4State(entry, "4.1_excluded", reason);
                        ExecutionLogger.Warn(
                            $"Step 4.1 state recorded state=4.1_excluded reason={reason} " +
                            $"{DescribeEntry(entry)}");
                        continue;
                    }

                    string desiredState = GetDesiredWindowState(entry);
                    ExecutionLogger.Info(
                        $"Step 4.1 display state command start {DescribeEntry(entry)} " +
                        $"hwnd=0x{hWnd.ToInt64():X} desiredState={desiredState}");
                    WindowHelper.ApplyWindowState(hWnd, desiredState);
                    step4Entries.Add(entry);
                    ExecutionLogger.Info(
                        $"Step 4.1 state record start state=4.1_display_state_applied " +
                        $"{DescribeEntry(entry)} desiredState={desiredState}");
                    reproductionProgress.RecordStep4State(
                        entry, "4.1_display_state_applied", $"desiredState={desiredState}");
                    ExecutionLogger.Info(
                        $"Step 4.1 display state applied state={desiredState} " +
                        $"{DescribeEntry(entry)} hwnd=0x{hWnd.ToInt64():X}");
                }

                ExecutionLogger.Info(
                    $"Step 4.2 phase transition start profile={profile.ProfileName} eligible={step4Entries.Count}");
                reproductionProgress.SetStep4Phase(2);
                StillnessProbe.Mark("4.2");
                ExecutionLogger.Info("Step 4.2 phase displayed");
                await Task.Delay(StepDisplayMinimumDurationMs, cancellationToken);
                ThrowIfCancellationRequested(cancellationToken, "step4-2-restore-z-order");
                ExecutionLogger.Info($"Step 4.2 relative order start count={step4Entries.Count}");
                var zOrderResults = RestoreRelativeZOrder(
                    step4Entries, entryHandles, orderedScreens, cancellationToken, reproductionProgress);
                foreach (var entry in step4Entries)
                {
                    if (!entry.ZOrder.HasValue || NormalizeWindowState(entry.WindowState) == "Minimized")
                    {
                        ExecutionLogger.Info(
                            $"Step 4.2 state record start state=4.2_completed {DescribeEntry(entry)}");
                        reproductionProgress.RecordStep4State(
                            entry, "4.2_completed", "Relative Z-order is not applicable to this entry.");
                        continue;
                    }

                    bool commandAccepted = zOrderResults.TryGetValue(entry, out bool result) && result;
                    ExecutionLogger.Info(
                        $"Step 4.2 state record start " +
                        $"state={(commandAccepted ? "4.2_z_order_confirmed" : "4.2_z_order_not_confirmed")} " +
                        $"{DescribeEntry(entry)} recordedZOrder={entry.ZOrder}");
                    reproductionProgress.RecordStep4State(
                        entry,
                        commandAccepted ? "4.2_z_order_confirmed" : "4.2_z_order_not_confirmed",
                        commandAccepted
                            ? $"Recorded relative Z-order was observed: {entry.ZOrder.Value}."
                            : $"Recorded relative Z-order was not observed: {entry.ZOrder.Value}.");
                }

                ExecutionLogger.Info(
                    $"Step 4.2 completed profile={profile.ProfileName} " +
                    $"eligible={step4Entries.Count} zOrderCommands={zOrderResults.Count}");

                ExecutionLogger.Info(
                    $"Step 4.3 phase transition start profile={profile.ProfileName} eligible={step4Entries.Count}");
                reproductionProgress.SetStep4Phase(3);
                StillnessProbe.Mark("4.3");
                ExecutionLogger.Info("Step 4.3 phase displayed");
                await Task.Delay(StepDisplayMinimumDurationMs, cancellationToken);
                ThrowIfCancellationRequested(cancellationToken, "step4-3-monitor-reapply");
                ApplySinglePostOpenCorrection(
                    activeEntries, entryHandles, runtimeSkippedEntries, cancellationToken);
                var reapplyActions = step4Entries
                    .Select(entry => (Entry: entry, Bounds: GetCapturedBounds(entry, orderedScreens)))
                    .Where(item => item.Bounds.HasValue)
                    .Select(item => new ReapplyAction(
                        item.Entry, item.Bounds!.Value, GetDesiredWindowState(item.Entry)))
                    .ToList();
                await VerifyAndReapplyAsync(
                    reapplyActions, entryHandles, orderedScreens, cancellationToken, reproductionProgress);
                foreach (var entry in step3Entries)
                {
                    bool included = step4Entries.Contains(entry);
                    ExecutionLogger.Info(
                        $"Step 4.3 state record start " +
                        $"state={(included ? "4.3_completed" : "4.3_not_required")} " +
                        $"{DescribeEntry(entry)}");
                    reproductionProgress.RecordStep4State(
                        entry,
                        included ? "4.3_completed" : "4.3_not_required",
                        included ? null : "The entry was not eligible for post-processing.");
                }
                ExecutionLogger.Info(
                    $"Step 4 completion record start profile={profile.ProfileName} " +
                    $"eligible={step4Entries.Count}");
                reproductionProgress.CompleteStep4();
                ExecutionLogger.Info(
                    $"Step 4.3 completed profile={profile.ProfileName} " +
                    $"eligible={step4Entries.Count}");
                ExecutionLogger.Info(
                    $"Step 5 phase start profile={profile.ProfileName} entries={step3Entries.Count}");
                StillnessProbe.Mark("5");

                // Step5が対象なし等ですぐ完了しても、段階表示を一度は観測できるようにする。
                await Task.Delay(StepDisplayMinimumDurationMs, cancellationToken);
                int confirmedCount = 0;
                var finalConfirmedEntries = new List<ProfileEntry>();
                var finalNotices = new List<ExecutionNotice>();
                foreach (var entry in step3Entries)
                {
                    ThrowIfCancellationRequested(
                        cancellationToken, $"step5-final-confirmation-{entry.ProcessName}");
                    ExecutionLogger.Info($"Step 5 entry processing start {DescribeEntry(entry)}");
                    bool hasManagedHandle = reproductionProgress.TryGetAssignedWindowHandle(
                        entry, out IntPtr hWnd);
                    bool windowExists = hasManagedHandle && NativeMethods.IsWindow(hWnd);
                    bool identityMatches = windowExists && WindowMatchesEntryIdentity(entry, hWnd);
                    string? target = GetPrimaryTarget(entry);
                    bool finalReadTimedOut = false;
                    bool contentConfirmed = identityMatches &&
                        (string.IsNullOrWhiteSpace(target) ||
                         ConfirmedManagedWindowContentMatchesEntry(entry, hWnd, out finalReadTimedOut));
                    if (finalReadTimedOut)
                        comparisonUrlReadTimedOutEntries.Add(entry);
                    Rectangle? expectedBounds = GetCapturedBounds(entry, orderedScreens);
                    string expectedState = GetDesiredWindowState(entry);
                    string actualState = windowExists
                        ? NormalizeWindowState(WindowHelper.GetWindowState(hWnd))
                        : "Unavailable";
                    bool placementConfirmed = reproductionProgress.IsDisplayGroupMember(entry) ||
                        (windowExists && expectedBounds.HasValue &&
                        (expectedState == "Minimized" ||
                         WindowHelper.IsPlacementClose(
                             hWnd, expectedBounds.Value, GetBoundsTolerance(entry))) &&
                        actualState == expectedState);
                    bool confirmed = contentConfirmed && placementConfirmed;
                    string? reason = confirmed ? null :
                        $"content={contentConfirmed}, placement={placementConfirmed}, state={actualState}";
                    reproductionProgress.RecordStep5State(
                        entry, confirmed ? "confirmed" : "not_confirmed", reason);
                    if (confirmed)
                    {
                        confirmedCount++;
                        finalConfirmedEntries.Add(entry);
                        // 最終確認で読んだアドレスが記録と違えば、結果に！を残す。3は知らせも
                        // 出し、2は！だけにする（2026-10-01利用者判断）。
                        UrlMatchLevel urlLevel = UrlMatchLevel.Exact;
                        string actualUrl = string.Empty;
                        bool urlDifferenceNoted = _restoreUrlDifferences?.TryGet(entry, out urlLevel, out actualUrl) == true;
                        if (urlDifferenceNoted && urlLevel == UrlMatchLevel.Different &&
                            reproductionProgress.GetNoticeSummary(entry) == null)
                            reproductionProgress.RecordNotice(entry, $"記録時点と一部違うURLへ移動しました（表示中：{actualUrl}）。");
                        string? noticeSummary = reproductionProgress.GetNoticeSummary(entry);
                        if (noticeSummary != null)
                        {
                            finalNotices.Add(new ExecutionNotice(
                                WindowClassifier.GetDisplayApplicationName(entry),
                                target ?? string.Empty,
                                noticeSummary,
                                entry.ZOrder,
                                false,
                                true));
                        }
                        else if (urlDifferenceNoted && urlLevel == UrlMatchLevel.Appended)
                        {
                            reproductionProgress.RecordNotice(
                                entry, $"サイト側でURLに指定が付け足されましたが、同じページとして再現しました（表示中：{actualUrl}）。");
                        }
                        continue;
                    }

                    bool alreadyReported = finalNotices.Any(notice =>
                        notice.RecordedZOrder == entry.ZOrder &&
                        string.Equals(
                            notice.Target, target ?? string.Empty,
                            StringComparison.OrdinalIgnoreCase));
                    // 途中の照合で時間切れがあった対象は、画面を見ても理由が分からないため、
                    // 一般的な文面でなく読めなかったことを伝える（2026-09-27利用者判断）。
                    bool comparisonReadTimedOut = comparisonUrlReadTimedOutEntries.Contains(entry);
                    if (comparisonReadTimedOut)
                        reproductionProgress.RecordNotice(entry, ComparisonUrlReadTimedOutNotice);
                    if (!alreadyReported)
                    {
                        finalNotices.Add(new ExecutionNotice(
                            WindowClassifier.GetDisplayApplicationName(entry),
                            target ?? string.Empty,
                            comparisonReadTimedOut
                                ? ComparisonUrlReadTimedOutNotice
                                : "対象内容または保存位置を最終確認できませんでした。",
                            entry.ZOrder,
                            false));
                    }
                }

                // 同じウィンドウのタブへまとまった項目は、独立したウィンドウを持てないため
                // 最終確認の対象から外れている。開けている事実と、まとまって表示されている
                // ことを利用者へ伝える。
                // 記録時からタブでまとまっていた対象は、まとまり先のウィンドウが最終確認を
                // 通っていれば、記録どおりに再現できている。確認済みの数へ入れないと、
                // 画面は正しいのに全件確認済みにならず、完了記録が残らない。
                var finalConfirmedHandles = new HashSet<IntPtr>(finalConfirmedEntries
                    .Select(entry => reproductionProgress.TryGetAssignedWindowHandle(entry, out IntPtr hWnd)
                        ? hWnd
                        : IntPtr.Zero)
                    .Where(hWnd => hWnd != IntPtr.Zero));
                foreach (var entry in tabMergedEntries)
                {
                    // 記録時からタブでまとまっていた対象は、記録どおりに戻っただけなので
                    // 知らせない。記録に無いまとまりが起きた場合だけ伝える。
                    if (TabHandlings.IsMerged(entry))
                    {
                        bool hostConfirmed = tabMergedHosts.TryGetValue(entry, out IntPtr hostHandle) &&
                            finalConfirmedHandles.Contains(hostHandle);
                        if (hostConfirmed)
                            confirmedCount++;
                        ExecutionLogger.Info(
                            $"Step 5 tab-merged target as recorded hostConfirmed={hostConfirmed} " +
                            $"hostHwnd=0x{hostHandle.ToInt64():X} {DescribeEntry(entry)}");
                        continue;
                    }

                    finalNotices.Add(new ExecutionNotice(
                        WindowClassifier.GetDisplayApplicationName(entry),
                        GetPrimaryTarget(entry) ?? string.Empty,
                        reproductionProgress.GetNoticeSummary(entry)
                            ?? "1つのウィンドウにまとまって表示されています。",
                        entry.ZOrder,
                        false,
                        true));
                }

                // 場所を指定しない項目は、起動できていれば役目を果たしている。
                // 位置を変更していないことだけを伝える。
                foreach (var entry in launchOnlyEntries)
                {
                    finalNotices.Add(new ExecutionNotice(
                        WindowClassifier.GetDisplayApplicationName(entry),
                        GetPrimaryTarget(entry) ?? string.Empty,
                        reproductionProgress.GetNoticeSummary(entry)
                            ?? "アプリのみを起動しました。",
                        entry.ZOrder,
                        false,
                        true));
                }

                bool finalZOrderConfirmed = true;
                if (finalConfirmedEntries.Count > 0)
                {
                    if (FinalZOrderHandler == null)
                    {
                        finalZOrderConfirmed = false;
                        ExecutionLogger.Warn("Step 5 final foreground could not run: UI handler is unavailable");
                    }
                    else
                    {
                        finalZOrderConfirmed = await FinalZOrderHandler(() =>
                            BringConfirmedWindowsToForeground(
                                finalConfirmedEntries, entryHandles, cancellationToken, reproductionProgress));
                    }
                }

                // 実行開始時点で有効だった対象のうち、Step1でウインドウIDを確保できな
                // かった等の理由で安全のため操作対象から除外した項目を、成功項目へ
                // 読み替えない。除外理由を確認事項として最終結果へ引き継ぎ、分母からも
                // 消さない（07AP9再現にあたっての改修・評価 5.2節・10.1節・10.4節）。
                // Teams補助ウインドウ等、構造上そもそも対象に数えないもの
                // （ShouldSkipEntry）はここでは対象外にする。
                // 個別対応（2026-09-25利用者依頼の第1弾）：既に動いているプログラムへ
                // 開く指示を渡す構造のアプリ（LibreOffice・Office等）では、アラートが
                // 出ている間、StartFormの開く指示がアプリ側に残り、応答後に続きが開く。
                // 画面だけでは事情が分からないため、仮の正常のうちこの構造の項目だけ
                // 終了時に知らせる。判定はアプリ名でなく、起動時に同じプログラムが
                // 既に動いていたかという事実で行う。
                foreach (var entry in activeEntries.Where(entry =>
                    provisionalEntries.Contains(entry) &&
                    IsOpenHandedToRunningProgram(entry, reproductionProgress)))
                {
                    finalNotices.Add(new ExecutionNotice(
                        WindowClassifier.GetDisplayApplicationName(entry),
                        GetPrimaryTarget(entry) ?? string.Empty,
                        PendingOpenAfterAlertNotice,
                        entry.ZOrder,
                        false,
                        true));
                }

                // Step1でアドレスが時間切れで読めなかった対象は、画面を見ても理由が
                // 分からないため、確認できなかった項目として理由を知らせる
                // （結果は！のまま／2026-09-27利用者判断）。
                foreach (var entry in activeEntries.Where(urlReadTimedOutEntries.Contains))
                {
                    finalNotices.Add(new ExecutionNotice(
                        WindowClassifier.GetDisplayApplicationName(entry),
                        GetPrimaryTarget(entry) ?? string.Empty,
                        UrlReadTimedOutNotice,
                        entry.ZOrder,
                        false));
                }

                // それ以外の仮の正常とした対象も分母には残すが、画面を見れば分かるため
                // 終了時の知らせは出さない（結果の！だけを残す／2026-09-25利用者判断）。
                var unresolvedExcludedEntries = activeEntries
                    .Where(entry => runtimeSkippedEntries.Contains(entry) && !ShouldSkipEntry(entry) &&
                                    !provisionalEntries.Contains(entry) &&
                                    !urlReadTimedOutEntries.Contains(entry))
                    .ToList();
                foreach (var entry in unresolvedExcludedEntries)
                {
                    string applicationName = WindowClassifier.GetDisplayApplicationName(entry);
                    string reason = reproductionProgress.GetFailureReason(entry)
                        ?? "安全のため、この対象への操作を中止しました。";
                    finalNotices.Add(new ExecutionNotice(
                        applicationName,
                        GetPrimaryTarget(entry) ?? string.Empty,
                        reason,
                        entry.ZOrder,
                        true));
                    ExecutionLogger.Warn(
                        $"Excluded target carried to final result {DescribeEntry(entry)} reason=\"{reason}\"");
                }

                int requiredEntryCount = activeEntries.Count(entry => !ShouldSkipEntry(entry));
                bool allConfirmed = confirmedCount == requiredEntryCount && finalZOrderConfirmed;
                reproductionProgress.CompleteStep5(allConfirmed);

                // Step6：結果の記録と最後の案内。画面は動かさない。完了記録・最終結果・
                // 終了時の画面記録を残し、確認が必要な項目は呼び出し側の案内ダイアログへ渡す。
                ExecutionLogger.Info(
                    $"Step 6 phase start profile={profile.ProfileName} allConfirmed={allConfirmed}");
                StillnessProbe.Mark("6");
                if (allConfirmed)
                {
                    RecordCompletionConfirmedWindows(
                        activeEntries, entryHandles, windowSnapshotRecorder, reproductionProgress);
                    windowSnapshotRecorder.MarkReproductionCompleted();
                }
                ExecutionLogger.Info(
                    $"Full reproduction completed profile={profile.ProfileName} " +
                    $"required={requiredEntryCount} confirmed={confirmedCount} " +
                    $"excluded={unresolvedExcludedEntries.Count} allConfirmed={allConfirmed}");
                return new ProfileExecutionResult(
                    Array.Empty<ExecutionTargetFailure>(), finalNotices);
            }
            }
            finally
            {
                // 実行がどう終わっても（正常終了・失敗・中止・異常終了）ここを通るため、
                // 項目ごとの最終結果の書き切りはこの一か所だけで行う。工程ごとの状態は
                // 後工程の手当てで正常完了へ戻り得るので、途中経過ではなくこの時点の
                // 状態から結果を決める。
                _restoreUrlDifferences = null;
                reproductionProgress.FinalizeExecution(
                    cancellationToken.IsCancellationRequested ? "cancelled" : "execution_ended",
                    cancellationToken.IsCancellationRequested);
                RecordExecutionAfterSnapshot(
                    windowSnapshotRecorder, entryHandles, reproductionProgress,
                    cancellationToken.IsCancellationRequested);
                foreach (var process in entryHandles.Values
                    .Select(value => value.process)
                    .Where(process => process != null)
                    .Distinct())
                {
                    process!.Dispose();
                }
            }
        }

        private class ReapplyAction
        {
            public ProfileEntry Entry { get; }
            public Rectangle Bounds { get; }
            public string WindowState { get; }

            public ReapplyAction(ProfileEntry entry, Rectangle bounds, string windowState)
            {
                Entry = entry;
                Bounds = bounds;
                WindowState = windowState;
            }
        }
    }
}
