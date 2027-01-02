using System.Diagnostics;

namespace DesktopCTL;

/// <summary>
/// 「画面の記録」の「起動テスト」（2026-12-23利用者合意）。
/// 開いているウィンドウをすべて閉じ（再起動(確認)と同じ閉じ方）、記録した画面を開きなおして（「元の画面に戻す」と同じ再現）、
/// 元どおりに戻ったかを1件ずつ残す。その間に動いたプログラムも集め、許可範囲の画面で使う。
/// Windows の制限は書き換えない。
/// </summary>
public partial class MainForm
{
    private const string LaunchTestPurpose = "起動テスト";

    private async Task RunLaunchTestAsync()
    {
        if (_isBusy || StopWhileRestoring()) return;
        var record = LoadRecord();
        if (record == null) return;
        bool empty = record.Entries.Count == 0;
        if (MessageBox.Show(this,
                (empty ? "開いているウィンドウをすべて閉じ、何も開かない状態になるかを確かめます。PCの状況も読み取ります。\n\n"
                    : "開いているウィンドウをすべて閉じてから、記録した画面を開きなおし、元どおりに戻るかを確かめます。PCの状況も読み取ります。\n\n") +
                "・保存していないデータがあるアプリは、保存の確認を出します。内容を確かめて答えてください。\n" +
                "・強制終了はしません。閉じられないものがあれば、先へ進まずに知らせます。\n" +
                "・終わるまで、マウスやキーボードの操作は控えてください。\n\n始めますか？",
                Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return;

        _isBusy = true;
        _content.Enabled = _nav.Enabled = false;
        ExecutionLogger.Info($"{LaunchTestPurpose}: 開始 entries={record.Entries.Count} recordedAt={record.UpdatedAt:yyyy-MM-dd HH:mm:ss}");
        string? message = null;
        var icon = MessageBoxIcon.Information;
        try
        {
            var before = OpenWindows();
            var processIds = before.Select(w => w.ProcessId).Distinct().ToList();
            if (!await CloseEverythingAsync(LaunchTestPurpose, empty ? "確かめていません" : "開きなおしていません",
                    empty ? null : "\n\n「キャンセル」でやめると、閉じたウィンドウを記録した画面から開きなおします。"))
            {
                // 途中でやめても、画面の準備をやりなおさなくて済むように戻す（2026-12-23利用者の要望）。
                var open = OpenWindows().Select(w => w.Handle).ToHashSet();
                int closed = before.Count(w => !open.Contains(w.Handle));
                ExecutionLogger.Info($"{LaunchTestPurpose}: 途中でやめた closed={closed}");
                if (closed == 0) return;
                if (empty)
                {
                    message = "起動テストは途中でやめました。\n\n続けるときは、もう一度「起動テスト」を押してください。";
                    return;
                }
                var reopenedAt = DateTime.Now;
                WindowState = FormWindowState.Minimized;
                await RunRestoreAsync(reopenedAt);
                bool reopened = HasNewReproductionResult(reopenedAt);
                message = reopened
                    ? "起動テストは途中でやめました。\n閉じたウィンドウは、記録した画面から開きなおしました。\n\n" +
                      "続けるときは、もう一度「起動テスト」を押してください。"
                    : "起動テストは途中でやめました。\n閉じたウィンドウを開きなおす処理が、最後まで終わりませんでした。画面を確かめてください。";
                if (!reopened) icon = MessageBoxIcon.Warning;
                return;
            }
            await WaitForExitAsync(processIds, LaunchTestPurpose);

            var startedAt = DateTime.Now;
            using var observer = new AppObserver();
            WindowState = FormWindowState.Minimized;
            if (!empty) await RunRestoreAsync(startedAt);
            // 窓が出たあとに遅れて動く部品も集める。
            await Task.Delay(5000);

            if (empty && OpenWindows() is { Count: > 0 } left)
            {
                ExecutionLogger.Warn($"{LaunchTestPurpose}: 何も開かない記録なのに開いている [{string.Join(", ", left.Select(w => w.App))}] → 結果を残さない");
                message = $"すべて閉じたあとに、自分で開いた画面があります（{string.Join("、", left.Select(w => w.App).Distinct())}）。\n\nこの画面も記録するか、閉じてから、もう一度「起動テスト」を行ってください。";
                icon = MessageBoxIcon.Warning;
                return;
            }
            if (!empty && !HasNewReproductionResult(startedAt))
            {
                ExecutionLogger.Warn($"{LaunchTestPurpose}: 再現の結果がない → 結果を残さない");
                message = "記録した画面を開きなおす処理が、最後まで終わりませんでした。\nもう一度「起動テスト」を行ってください。";
                icon = MessageBoxIcon.Warning;
                return;
            }

            // 同じ記録で前に自動で確かめたアプリの履歴は、引き継ぐ（やりなおさなくてよいように）。
            var previous = LaunchTestRecord.LoadFor(record);
            var test = new LaunchTestRecord
            {
                StartedAt = startedAt,
                TestedAt = DateTime.Now,
                RecordedAt = record.UpdatedAt,
                Programs = LaunchTestRecord.Collect(observer).Concat(previous?.Programs.Where(p => p.DuringApp != null) ?? []).ToList(),
                Probes = previous?.Probes ?? new(),
                NothingOpened = empty,
                Entries = empty ? new() : ReproductionProgressService.LoadLatestResults(RestoreStateStore.SnapshotProfileName)
                    .Select(r => new LaunchTestRecord.EntryResult { Index = r.ProfileEntryIndex, Result = r.Result, Summary = r.Summary })
                    .ToList()
            };
            test.Save();
            for (int i = 0; i < record.Entries.Count; i++)
            {
                var entry = record.Entries[i];
                var result = test.Entries.FirstOrDefault(e => e.Index == i);
                ExecutionLogger.Detail(() => $"{LaunchTestPurpose}: 結果 {i} {entry.ProcessName}「{entry.CapturedWindowTitle}」={result?.Result ?? "(なし)"} {result?.Summary}");
            }
            foreach (var w in OpenWindows())
                ExecutionLogger.Detail(() => $"{LaunchTestPurpose}: 終わったときに開いている窓 {w.App}「{w.Title}」");
            LogBlockedSince(startedAt, LaunchTestPurpose);
            int normal = test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal);
            ExecutionLogger.Info($"{LaunchTestPurpose}: 終了 normal={normal}/{record.Entries.Count} programs={test.Programs.Count} " +
                                 $"alreadyRunning={test.Programs.Count(p => p.AlreadyRunning)}");
            // PCの状況は、ここで最初に読む。ほかの画面の確認は、その結果から促す（2027-01-02利用者の決定）。
            var items = SignInItems.ReadAll();
            var policy = AdminPolicy.Load() ?? new AdminPolicy();
            bool stateRead = await Task.Run(() => PcState.Update(policy, items, LaunchTestPurpose, launchTest: true));
            message = DescribeLaunchTest(record, test, stateRead);
            if (normal < record.Entries.Count || !stateRead) icon = MessageBoxIcon.Warning;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"{LaunchTestPurpose}: 失敗", ex);
            message = "起動テストを続けられませんでした。\n" + ex.Message;
            icon = MessageBoxIcon.Error;
        }
        finally
        {
            _isBusy = false;
            if (!IsDisposed)
            {
                _content.Enabled = _nav.Enabled = true;
                WindowState = FormWindowState.Normal;
                Activate();
                RefreshPage();
                if (message != null)
                    ShowInFront(message, MessageBoxButtons.OK, icon, LaunchTestPurpose);
            }
        }
    }

    /// <summary>
    /// 記録した画面を開く処理を別に動かし、終わるまで待つ（「元の画面に戻す」と同じ入口）。
    /// 処理中の印が立っていると始まらないため、その間だけ下ろす。
    /// 画面は押せないようにしてあり、ほかの処理は再現中の印（StopWhileRestoring）でも止まる。
    /// </summary>
    private async Task RunRestoreAsync(DateTime startedAt)
    {
        _isBusy = false;
        string self = Environment.ProcessPath ?? Application.ExecutablePath;
        using (var restore = Process.Start(new ProcessStartInfo(self, StartupRegistration.RestoreArgument) { UseShellExecute = false })
                             ?? throw new InvalidOperationException("記録した画面を開く処理を始められませんでした。"))
        {
            await restore.WaitForExitAsync();
            ExecutionLogger.Info($"{LaunchTestPurpose}: 再現が終わった pid={restore.Id} exit={restore.ExitCode} ms={(int)(DateTime.Now - startedAt).TotalMilliseconds}");
        }
        _isBusy = true;
    }

    /// <summary>前回の再現の結果を、今回のものと取り違えないための確認。</summary>
    private static bool HasNewReproductionResult(DateTime startedAt) =>
        Directory.Exists(AppPaths.ReproductionProgressDirectory) &&
        new DirectoryInfo(AppPaths.ReproductionProgressDirectory)
            .EnumerateFiles("reproduction_progress_*.json").Any(f => f.LastWriteTime >= startedAt);

    /// <summary>開発中の記録：その時刻より後に、Windows の制限で止められた（記録だけのときは止まるはずだった）もの。</summary>
    private static void LogBlockedSince(DateTime since, string purpose)
    {
        if (!ExecutionLogger.DetailEnabled) return;
        var policy = AdminPolicy.Load();
        ExecutionLogger.Detail(() => $"{purpose}: 固定={policy?.StartupFixed} 許可={policy?.Apps.Count(a => a.Allowed)}");
        var blocked = BlockedAppLog.Read(AccountRole.CurrentAccountName, policy);
        var items = blocked.Items.Where(i => i.Last >= since).ToList();
        ExecutionLogger.Detail(() => $"{purpose}: 止められたもの {items.Count} 件（{since:MM/dd HH:mm:ss} 以降） {blocked.Error}");
        foreach (var i in items)
            ExecutionLogger.Detail(() => $"{purpose}: {(i.Stopped ? "止められた" : "止まるはず")} {i.Name} target={i.Target} 最後={i.Last:MM/dd HH:mm:ss} 回数={i.Count}");
    }

    private static string DescribeTestResult(string? result) => result switch
    {
        ReproductionFinalResults.Normal => "○ 記録どおり",
        ReproductionFinalResults.Attention => "△ 要確認",
        ReproductionFinalResults.Failed => "× 開けない",
        _ => "結果なし"
    };
}
