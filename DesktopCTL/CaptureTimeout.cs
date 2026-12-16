namespace DesktopCTL
{
    /// <summary>
    /// 状況抽出時、UIAutomation/COMなど応答が悪化しうる呼び出しを
    /// 一定時間で打ち切るための共通ラッパー。
    /// タイムアウト・例外時はnull（既定値）を返し、抽出全体を止めない。
    /// </summary>
    internal static class CaptureTimeout
    {
        internal static readonly TimeSpan Default = WaitWeights.Seconds(4, WaitWeights.CaptureReadTimeout);
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> ActiveWindowCaptures = new();

        /// <summary>
        /// timeoutがnullの場合もユーザーキャンセルには応答する。
        /// 呼び出し元スレッドをブロックしている間もポーリングでキャンセルを検知するため、
        /// キャンセル時は待機を打ち切って例外を投げる（呼び出し元処理自体は生き続ける可能性がある）。
        /// </summary>
        public static T? Run<T>(
            string label,
            Func<T?> action,
            TimeSpan? timeout,
            CancellationToken cancellationToken = default,
            string? category = null,
            string? step = null,
            string? targetApp = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            // HWNDごとの外部UI確認は、時間切れ後も呼び出し先が止まらない場合がある。
            // 同じ確認を重ねると、残った作業と保持領域を増やすだけなので、完了するまで
            // 次の同一確認を開始しない。HWNDを含まない確認は、結果を共有できないため対象外にする。
            string? activeCaptureKey = label.Contains("hwnd=", StringComparison.Ordinal)
                ? label
                : null;
            if (activeCaptureKey != null && !ActiveWindowCaptures.TryAdd(activeCaptureKey, 0))
            {
                ExecutionLogger.Warn(
                    $"Capture step skipped because the same window capture is still active: {label}",
                    category, step, targetApp);
                return default;
            }

            var task = Task.Run(action);
            if (activeCaptureKey != null)
            {
                _ = task.ContinueWith(
                    completed => ActiveWindowCaptures.TryRemove(activeCaptureKey, out _),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            try
            {
                if (timeout is null)
                {
                    while (!task.Wait(TimeSpan.FromMilliseconds(200)))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                    return task.Result;
                }

                if (task.Wait(timeout.Value, cancellationToken))
                    return task.Result;

                ExecutionLogger.Warn($"Capture step timed out: {label}", category, step, targetApp);
                // 打ち切った後も呼び出し元のactionは動き続けている可能性がある
                // （このメソッドはタスク自体を中断させない）。実際にいつ終わるか、
                // または終わらずに残り続けるかをここで観測する
                // （2026-09-15指摘：裏で動き続ける処理の有無を推測でなくログで確認する）。
                task.ContinueWith(t =>
                {
                    string outcome = t.Status switch
                    {
                        TaskStatus.RanToCompletion => "completed",
                        TaskStatus.Faulted => $"faulted: {t.Exception?.InnerException?.Message}",
                        TaskStatus.Canceled => "canceled",
                        _ => t.Status.ToString()
                    };
                    ExecutionLogger.Warn(
                        $"Capture step abandoned task finished after timeout: {label} outcome={outcome} elapsedMs={sw.ElapsedMilliseconds}",
                        category, step, targetApp);
                }, TaskScheduler.Default);
                return default;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"Capture step failed: {label}: {ex.Message}", category, step, targetApp);
                return default;
            }
        }

        /// <summary>
        /// 件数が少ない場合も外部UI Automationの無制限待機を許さず、
        /// 未取得項目は呼び出し側の選択的な再確認へ回す。
        /// </summary>
        public static TimeSpan? TimeoutFor(int windowCount) => Default;
    }
}
