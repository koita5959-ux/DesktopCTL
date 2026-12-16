using System.Diagnostics;
using System.Text;

namespace DesktopCTL
{
    /// <summary>
    /// 調査専用：画面が完全に止まっている時間をログへ残す（2026-10-02相談）。
    /// 復元や閉じる処理の中で、窓が何も変わらないまま時間だけ過ぎている箇所を
    /// 見つけるために使う。待ちや判定には一切使わず、記録するだけ。
    /// 画面上の見えている窓の顔ぶれ・見出し・位置と大きさ・重なり順を短い間隔で
    /// 見比べ、どれも変わらない間を静止として数える。本アプリ自身の窓（進行表示の
    /// カウントダウン等）は数えない。窓の一覧を読むだけで外部アプリへ問い合わせを
    /// 送らないため、応答しないアプリがあっても見張りの側は止まらない。
    /// 使い方: 処理の最初でBegin、工程の区切りでMark、終わりでDispose。
    /// 入れ子のBeginは外側の見張りをそのまま使い、工程名だけを切り替える。
    /// </summary>
    internal static class StillnessProbe
    {
        private const int PollIntervalMs = 250;
        private const int MinLoggedStillnessMs = 1000;

        private static readonly object Sync = new();
        private static readonly uint OwnProcessId = (uint)Environment.ProcessId;
        private static Thread? _thread;
        private static int _depth;
        private static string _scope = string.Empty;
        private static string _section = string.Empty;
        private static Stopwatch _clock = new();
        private static TimeSpan _sectionStartedAt;
        private static TimeSpan _stillSince;
        private static string _lastSignature = string.Empty;
        private static List<SectionSummary> _summaries = new();

        private sealed class SectionSummary
        {
            public required string Name { get; init; }
            public TimeSpan Elapsed { get; set; }
            public TimeSpan Still { get; set; }
            public int StillCount { get; set; }
            public TimeSpan LongestStill { get; set; }
        }

        public static IDisposable Begin(string scope)
        {
            lock (Sync)
            {
                _depth++;
                if (_depth > 1)
                {
                    string previous = _section;
                    MarkLocked(scope);
                    return new Session(previous);
                }

                _scope = scope;
                _summaries = new List<SectionSummary>();
                _clock = Stopwatch.StartNew();
                _section = scope;
                _sectionStartedAt = TimeSpan.Zero;
                _stillSince = TimeSpan.Zero;
                _lastSignature = TakeSignature();
                _thread = new Thread(PollLoop) { IsBackground = true, Name = "StillnessProbe" };
                _thread.Start();
                ExecutionLogger.Info($"Stillness probe start scope={scope} pollMs={PollIntervalMs} minLoggedMs={MinLoggedStillnessMs}");
                return new Session(null);
            }
        }

        /// <summary>工程の区切り。静止の区間は区切りで分け、それぞれの工程へ数える。</summary>
        public static void Mark(string section)
        {
            lock (Sync)
            {
                if (_depth == 0)
                    return;
                MarkLocked(section);
            }
        }

        private static void MarkLocked(string section)
        {
            var now = _clock.Elapsed;
            CloseStillIntervalLocked(now, "section-boundary");
            CloseSectionLocked(now);
            _section = section;
            _sectionStartedAt = now;
            _stillSince = now;
        }

        private sealed class Session : IDisposable
        {
            private readonly string? _restoreSection;
            private bool _disposed;

            public Session(string? restoreSection) => _restoreSection = restoreSection;

            public void Dispose()
            {
                lock (Sync)
                {
                    if (_disposed)
                        return;
                    _disposed = true;
                    _depth--;
                    if (_depth > 0)
                    {
                        if (_restoreSection != null)
                            MarkLocked(_restoreSection);
                        return;
                    }

                    var now = _clock.Elapsed;
                    CloseStillIntervalLocked(now, "end");
                    CloseSectionLocked(now);
                    _thread = null;
                    LogSummaryLocked(now);
                }
            }
        }

        private static void PollLoop()
        {
            while (true)
            {
                Thread.Sleep(PollIntervalMs);
                string signature;
                try
                {
                    signature = TakeSignature();
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn($"Stillness probe read failed: {ex.Message}");
                    continue;
                }

                lock (Sync)
                {
                    if (_depth == 0 || _thread != Thread.CurrentThread)
                        return;
                    if (string.Equals(signature, _lastSignature, StringComparison.Ordinal))
                        continue;
                    var now = _clock.Elapsed;
                    CloseStillIntervalLocked(now, "screen-changed");
                    _stillSince = now;
                    _lastSignature = signature;
                }
            }
        }

        private static void CloseStillIntervalLocked(TimeSpan now, string endReason)
        {
            var still = now - _stillSince;
            if (still.TotalMilliseconds < MinLoggedStillnessMs)
                return;
            var summary = GetSummaryLocked(_section);
            summary.Still += still;
            summary.StillCount++;
            if (still > summary.LongestStill)
                summary.LongestStill = still;
            ExecutionLogger.Info(
                $"Stillness interval scope={_scope} section={_section} " +
                $"startMs={(long)_stillSince.TotalMilliseconds} endMs={(long)now.TotalMilliseconds} " +
                $"durationMs={(long)still.TotalMilliseconds} end={endReason}");
        }

        private static void CloseSectionLocked(TimeSpan now)
        {
            GetSummaryLocked(_section).Elapsed += now - _sectionStartedAt;
        }

        private static SectionSummary GetSummaryLocked(string section)
        {
            var summary = _summaries.FirstOrDefault(s => s.Name == section);
            if (summary == null)
            {
                summary = new SectionSummary { Name = section };
                _summaries.Add(summary);
            }
            return summary;
        }

        private static void LogSummaryLocked(TimeSpan now)
        {
            foreach (var summary in _summaries)
            {
                ExecutionLogger.Info(
                    $"Stillness summary scope={_scope} section={summary.Name} " +
                    $"elapsedMs={(long)summary.Elapsed.TotalMilliseconds} stillMs={(long)summary.Still.TotalMilliseconds} " +
                    $"stillCount={summary.StillCount} longestStillMs={(long)summary.LongestStill.TotalMilliseconds}");
            }
            long totalStill = (long)_summaries.Sum(s => s.Still.TotalMilliseconds);
            ExecutionLogger.Info(
                $"Stillness summary scope={_scope} total elapsedMs={(long)now.TotalMilliseconds} stillMs={totalStill}");
        }

        // 見えている窓を重なり順に並べ、見出し・位置と大きさ・最小化の有無をつないだ文字列。
        // 見張り自体は記録専用だが、この見比べ方はStep1の打ち切り後の画面変化の確認でも使う。
        internal static string TakeSignature()
        {
            var builder = new StringBuilder();
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (!NativeMethods.IsWindowVisible(hWnd) || WindowHelper.IsCloaked(hWnd))
                    return true;
                NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
                if (processId == OwnProcessId)
                    return true;
                int length = NativeMethods.GetWindowTextLength(hWnd);
                var title = new StringBuilder(length + 1);
                if (length > 0)
                    NativeMethods.GetWindowText(hWnd, title, title.Capacity);
                NativeMethods.GetWindowRect(hWnd, out var rect);
                builder.Append(hWnd.ToInt64().ToString("X")).Append('|')
                    .Append(title).Append('|')
                    .Append(rect.Left).Append(',').Append(rect.Top).Append(',')
                    .Append(rect.Right).Append(',').Append(rect.Bottom).Append('|')
                    .Append(NativeMethods.IsIconic(hWnd) ? '1' : '0').Append('\n');
                return true;
            }, IntPtr.Zero);
            return builder.ToString();
        }
    }
}
