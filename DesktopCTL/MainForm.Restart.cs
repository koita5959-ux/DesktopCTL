using System.Diagnostics;

namespace DesktopCTL;

/// <summary>
/// 「起動の固定」の「再起動(確認)」（2026-12-22利用者指示）。
/// 開いているウィンドウを、強制終了ではなく通常の閉じる操作で1件ずつ閉じ、全部閉じたことを確かめてから再起動する。
/// 保存の確認が残ったまま再起動すると、ファイルが記録と食い違ったり、次の起動で回復画面が出たりして、
/// 記録した画面を再現できないため。1件でも残っていれば再起動しない。
/// 閉じ方と対象の選び方は、StartForm から移した ProfileExecutor.CloseAllWindowsAsync をそのまま使う。
/// </summary>
public partial class MainForm
{
    private const string RestartPurpose = "再起動(確認)";
    private const string CloseAllPurpose = TaskbarLayoutFixer.CloseAllShortcutName;
    // 閉じた後に新しい窓が出ていないかを確かめ直す回数（自分で開き直すアプリで終わらなくならないように）。
    private const int MaxClosePasses = 3;

    private async Task RestartWithConfirmationAsync(Action<string?> setBusy)
    {
        if (_isBusy || StopWhileRestoring()) return;
        bool isFixed = AdminPolicy.Load()?.StartupFixed == true;
        if (MessageBox.Show(this,
                "開いているウィンドウをすべて閉じてから、PCを再起動します。\n\n" +
                "・保存していないデータがあるアプリは、保存の確認を出します。内容を確かめて答えてください。\n" +
                "・すべて閉じるまで再起動しません（強制終了はしません）。\n\n" +
                (isFixed
                    ? "再起動すると、記録した画面を再現します。"
                    : "今は固定していないため、再起動しても記録した画面は再現しません。") +
                "\n\n続けますか？",
                Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        _isBusy = true;
        setBusy("開いているウィンドウを閉じています。保存の確認が出たら答えてください。");
        ExecutionLogger.Info($"{RestartPurpose}: 開始 startupFixed={isFixed}");
        try
        {
            var processIds = OpenWindows().Select(w => w.ProcessId).Distinct().ToList();
            if (!await CloseEverythingAsync(RestartPurpose, "再起動していません"))
                return;
            await WaitForExitAsync(processIds, RestartPurpose);
            await RunRestartAsync();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"{RestartPurpose}: 失敗", ex);
            MessageBox.Show(this, "再起動できませんでした。\n" + ex.Message, Program.DisplayName,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _isBusy = false;
            if (!IsDisposed)
                setBusy(null);
        }
    }

    /// <summary>
    /// タスクバーの「すべて閉じる」（2026-12-26利用者指示）。再起動(確認)と同じ閉じ方で閉じるだけで、再起動はしない。
    /// 押す前の確認は出さない（保存していないものは、各アプリが確認を出す）。後片付けが終わるのも待つ
    /// （続けて電源を切っても、次の起動で回復画面が出ないように）。
    /// </summary>
    private async Task CloseAllOnDemandAsync()
    {
        var windows = OpenWindows();
        ExecutionLogger.Info($"{CloseAllPurpose}: 開始 count={windows.Count} account={AccountRole.CurrentAccountName}");
        bool closed = await CloseEverythingAsync(CloseAllPurpose, "すべては閉じていません");
        if (closed)
            await WaitForExitAsync(windows.Select(w => w.ProcessId).Distinct().ToList(), CloseAllPurpose);
        ExecutionLogger.Info($"{CloseAllPurpose}: 終わり closed={closed}");
    }

    /// <summary>全部閉じたら true。利用者がやめたら false。再起動(確認)・起動テスト・すべて閉じるで使う。</summary>
    private async Task<bool> CloseEverythingAsync(string purpose, string notDone, string? cancelNote = null)
    {
        // 窓の中に確認が出ている間は、閉じる指示を送りなおさない（送ると、出ている確認が消える。2026-12-23実機：ペイント）。
        bool confirming = false;
        while (true)
        {
            int unanswered = 0;
            for (int pass = 1; pass <= MaxClosePasses && !confirming; pass++)
            {
                var (cancelled, requested, stillOpen, awaitingUser) = await CloseAllWithProgressAsync(purpose);
                if (cancelled)
                {
                    ExecutionLogger.Info($"{purpose}: 利用者が中止 → 先へ進まない");
                    return false;
                }
                unanswered = awaitingUser;
                if (requested == 0)
                    return true;
                if (stillOpen > 0)
                    break;
            }

            var remaining = OpenWindows();
            if (remaining.Count == 0 && unanswered == 0)
                return true;

            var asking = new HashSet<IntPtr>();
            foreach (var w in remaining)
                if (await CloseConfirmation.IsShownAsync(w.Handle))
                    asking.Add(w.Handle);
            // 答え終わっていれば、残りの窓へもう一度閉じる指示を送る（ここで知らせると、答えたのにまた出たように見える）。
            if (confirming && asking.Count == 0)
            {
                confirming = false;
                continue;
            }
            confirming = asking.Count > 0;

            const int maxShown = 8;
            string list = string.Join("\n", remaining.OrderByDescending(w => asking.Contains(w.Handle)).Take(maxShown)
                .Select(w => $"・{AppNames.OfWindow(w.Handle, w.ProcessId, w.App, w.Title)}「{w.Title}」" + (asking.Contains(w.Handle) ? "　← 確認が出ています" : "")));
            if (remaining.Count > maxShown)
                list += $"\n・ほか {remaining.Count - maxShown} 件";
            ExecutionLogger.Warn(
                $"{purpose}: 閉じていないウィンドウあり count={remaining.Count} awaitingUser={unanswered} confirming={asking.Count} " +
                $"[{string.Join(", ", remaining.Select(w => w.App + ":" + w.Title))}]");
            // 確認が出ている窓がほかの窓に隠れないよう、前に出してから知らせる。
            foreach (var handle in asking)
            {
                if (NativeMethods.IsIconic(handle))
                    NativeMethods.ShowWindow(handle, NativeMethods.SW_RESTORE);
                WindowHelper.TryActivateWindowForInput(handle);
            }
            // 「すべて閉じる」は画面を出していないため、見えない画面を知らせの持ち主にしない。
            if (_closeAllMode)
                ActivateSelfForUserAction("close all remaining");
            else
                Activate();
            // 確認を出しているアプリの画面を隠さないよう、この知らせだけは「常に手前」にしない。
            var answer = System.Windows.Forms.MessageBox.Show(_closeAllMode ? null : this,
                $"まだ閉じていないウィンドウがあるため、{notDone}。\n\n" + list + "\n\n" +
                (confirming
                    ? "この知らせは開いたままで、確認の出ているアプリに答えてください。答えたら「再試行」を押してください。\n\n"
                    : "保存の確認などが出ていれば答えてから、「再試行」を押してください。\n\n") +
                "※新しい名前や別の場所に保存したファイルは、今の記録では開き直せません。" +
                "「キャンセル」でやめて、そのファイルを開いた画面を記録しなおしてください。" + cancelNote,
                Program.DisplayName, MessageBoxButtons.RetryCancel, MessageBoxIcon.Warning);
            ExecutionLogger.Info($"{purpose}: 残ったウィンドウの知らせ answer={answer}");
            if (answer != DialogResult.Retry)
                return false;
        }
    }

    private static async Task<(bool Cancelled, int Requested, int StillOpen, int AwaitingUser)> CloseAllWithProgressAsync(string purpose)
    {
        var progress = new CloseWindowsProgress();
        using var cancellation = new CancellationTokenSource();
        using var overlay = new ExecutionOverlayStatusForm("閉じています");
        overlay.SetStepText(purpose);
        overlay.CancelRequested += (_, _) => cancellation.Cancel();
        using var timer = new System.Windows.Forms.Timer { Interval = 200 };
        timer.Tick += (_, _) =>
        {
            if (overlay.IsDisposed) return;
            if (progress.CloseTotal > 0)
                overlay.SetProgress(Math.Min(progress.Closed, progress.CloseTotal), progress.CloseTotal, "閉じた数 ");
            overlay.ReassertTopMost();
        };
        overlay.Show();
        timer.Start();
        try
        {
            var result = await Task.Run(() => ProfileExecutor.CloseAllWindowsAsync(progress, cancellation.Token));
            return (cancellation.IsCancellationRequested, result.Requested, result.StillOpen, result.AwaitingUser);
        }
        catch (OperationCanceledException)
        {
            return (true, 0, 0, 0);
        }
        finally
        {
            timer.Stop();
            if (!overlay.IsDisposed) overlay.Close();
        }
    }

    /// <summary>閉じる対象になる、今開いているウィンドウ（選び方は CloseAllWindowsAsync と同じ）。</summary>
    private static List<(string App, string Title, int ProcessId, IntPtr Handle)> OpenWindows()
    {
        var result = new List<(string, string, int, IntPtr)>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd))
                return true;
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
            if (processId == (uint)Environment.ProcessId)
                return true;
            try
            {
                using var process = Process.GetProcessById((int)processId);
                if (!ScreenCapturer.IsEligibleCaptureWindow(hWnd, process.ProcessName, allowInvisible: false))
                    return true;
                var title = new System.Text.StringBuilder(NativeMethods.GetWindowTextLength(hWnd) + 1);
                NativeMethods.GetWindowText(hWnd, title, title.Capacity);
                result.Add((WindowClassifier.GetDisplayNameForProcess(process.ProcessName), title.ToString(), (int)processId, hWnd));
            }
            catch (ArgumentException)
            {
                // 調べている間に終わったアプリ。
            }
            return true;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>
    /// 窓が閉じた後の後片付けが終わるのを少し待つ（最長5秒）。途中で再起動すると、次の起動で回復画面が出ることがあるため。
    /// 窓を閉じても動き続けるアプリ（エクスプローラー・ブラウザーなど）もあるので、残っていても先へ進む。
    /// </summary>
    private static async Task WaitForExitAsync(List<int> processIds, string purpose)
    {
        static string? RunningName(int id)
        {
            try
            {
                using var process = Process.GetProcessById(id);
                return process.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) ? null : process.ProcessName;
            }
            catch (ArgumentException) { return null; }
            catch (InvalidOperationException) { return null; }
        }

        var watch = Stopwatch.StartNew();
        List<string> running;
        while ((running = processIds.Select(RunningName).OfType<string>().ToList()).Count > 0 && watch.ElapsedMilliseconds < 5000)
            await Task.Delay(250);
        ExecutionLogger.Info($"{purpose}: 閉じたアプリの終わりを確認 ms={watch.ElapsedMilliseconds} 動いているもの=[{string.Join(", ", running)}]");
        if (running.Count > 0)
            ExecutionLogger.Irregular($"{purpose} 窓を閉じたアプリが終わらない", "5秒以内に終わる",
                $"残り=[{string.Join(", ", running)}]", "待たずに先へ進む（窓を閉じても動き続けるアプリもある）");
    }

    private async Task RunRestartAsync()
    {
        // 待ち時間0なら、ほかのアプリを強制終了しない通常の再起動になる（1秒以上だと強制終了が付く）。
        ExecutionLogger.Info($"{RestartPurpose}: すべて閉じたため再起動する");
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "shutdown.exe"),
            Arguments = "/r /t 0",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("再起動の指示を出せませんでした。");
        string error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        ExecutionLogger.Info($"{RestartPurpose}: 再起動の指示 exit={process.ExitCode} {error.Trim()}");
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(error) ? $"Windows が再起動を受け付けませんでした（{process.ExitCode}）。" : error.Trim());
    }
}
