using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// 起動テストで確かめられないアプリ（記録した画面にないもの）を、1つずつ自動で開いて履歴を集める
/// （2026-12-23利用者合意：開くのはアプリの仕事で、利用者に頼まない。目的は「何が動いたか」の履歴を集めること）。
/// 開く → 窓が出て、新しく動くものがなくなるまで待つ → この処理で新しく出た窓だけを通常の操作で閉じる。
/// 強制終了はしない。もとから開いているアプリは、利用者の作業を閉じないよう確かめずに理由を残す。
/// 使って初めて動く部品（印刷など）はここでは集まらない。固定後に止められた記録で見つける。
/// </summary>
internal static class AppProbe
{
    private static readonly TimeSpan WindowLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QuietTime = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SettleLimit = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CloseLimit = TimeSpan.FromSeconds(10);

    private sealed record Window(IntPtr Handle, int ProcessId, string Title, bool IsDialog);

    /// <summary>1つのアプリを開いて集める。programs には、その間に動いたものを加える。</summary>
    public static async Task<LaunchTestRecord.ProbeResult> RunAsync(
        AdminPolicy.AllowedApp app, List<LaunchTestRecord.SeenProgram> programs, CancellationToken cancel)
    {
        var result = new LaunchTestRecord.ProbeResult { Key = app.Key, Name = app.Name, At = DateTime.Now };
        ExecutionLogger.Info($"AppProbe: 開始 app={app.Name} key={app.Key}");
        using var observer = new AppObserver();
        var before = Windows();
        if (before.Any(w => AppObserver.PathOf(w.ProcessId) is { } path && AppComposition.Covers(app, path)))
            return Done(result, false, "すでに開いているため、確かめていません");

        int rootId;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(app.Key)
            {
                // 管理者の許可の画面を出さないため、直接起動する（許可が要るアプリはここで失敗し、理由に残す）。
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(app.Key) ?? string.Empty
            }) ?? throw new InvalidOperationException("起動できませんでした。");
            rootId = process.Id;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
        {
            return Done(result, false, "開くには管理者の許可が要ります");
        }
        catch (Exception ex)
        {
            return Done(result, false, "開けませんでした（" + ex.Message + "）");
        }

        var known = before.Select(w => w.Handle).ToHashSet();
        List<Window> Opened() => Windows()
            .Where(w => !known.Contains(w.Handle) && BelongsTo(app, rootId, observer, w.ProcessId)).ToList();

        // 窓が出るまで。
        var watch = Stopwatch.StartNew();
        while (Opened().Count == 0 && watch.Elapsed < WindowLimit && !cancel.IsCancellationRequested)
            await Task.Delay(300);
        bool shown = Opened().Count > 0;

        // 新しく動くものがなくなるまで。
        var settle = Stopwatch.StartNew();
        var quiet = Stopwatch.StartNew();
        int count = observer.Started.Count;
        while (quiet.Elapsed < QuietTime && settle.Elapsed < SettleLimit && !cancel.IsCancellationRequested)
        {
            await Task.Delay(300);
            if (observer.Started.Count == count) continue;
            count = observer.Started.Count;
            quiet.Restart();
        }

        var opened = Opened();
        foreach (var w in opened)
            ExecutionLogger.Detail(() => $"AppProbe: 出た窓 app={app.Name} pid={w.ProcessId} 確認の窓={w.IsDialog} title={w.Title}");
        var dialogs = opened.Where(w => w.IsDialog).ToList();
        shown |= opened.Count > 0;

        // 閉じる前に集める（閉じるときに動くものは、閉じたあとにもう一度集める）。
        bool closed = await CloseAsync(app, Opened);
        foreach (var p in LaunchTestRecord.Collect(observer).Where(p => !p.AlreadyRunning))
        {
            (p.DuringApp, p.DuringKey) = (app.Name, app.Key);
            if (!programs.Any(x => !x.AlreadyRunning && AppComposition.SamePath(x.Path, p.Path)))
                programs.Add(p);
        }

        if (cancel.IsCancellationRequested)
            return Done(result, false, "途中で中止しました");
        if (!shown)
            return Done(result, false, "窓が出ませんでした");
        if (!closed)
            return Done(result, false, "閉じられませんでした。画面を確かめて閉じてください");
        if (dialogs.Count > 0)
            return Done(result, false, "確認の窓が出ました「" + string.Join("」「", dialogs.Select(d => d.Title)) + "」");
        return Done(result, true, null);
    }

    private static LaunchTestRecord.ProbeResult Done(LaunchTestRecord.ProbeResult result, bool ok, string? note)
    {
        result.Ok = ok;
        result.Note = note;
        ExecutionLogger.Info($"AppProbe: 終了 app={result.Name} ok={ok} note={note} ms={(int)(DateTime.Now - result.At).TotalMilliseconds}");
        return result;
    }

    /// <summary>この処理で出た窓だけを、上に出ているもの（確認の窓など）から通常の操作で閉じる。</summary>
    private static async Task<bool> CloseAsync(AdminPolicy.AllowedApp app, Func<List<Window>> opened)
    {
        var asked = new HashSet<IntPtr>();
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < CloseLimit)
        {
            var windows = opened();
            if (windows.Count == 0)
                return true;
            // 1つの窓に頼むのは1回だけ（保存の確認などを、繰り返しの指示で勝手に片づけない）。
            foreach (var w in windows.Where(w => NativeMethods.IsWindowEnabled(w.Handle) && asked.Add(w.Handle)))
                NativeMethods.PostMessage(w.Handle, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            await Task.Delay(300);
        }
        var left = opened();
        if (left.Count > 0)
            ExecutionLogger.Warn($"AppProbe: 閉じない窓 app={app.Name} [{string.Join(", ", left.Select(w => w.Title))}]");
        return left.Count == 0;
    }

    /// <summary>その窓が、いま確かめているアプリのものか（アプリの場所にあるか、開いたものから動いたか）。</summary>
    private static bool BelongsTo(AdminPolicy.AllowedApp app, int rootId, AppObserver observer, int processId)
    {
        if (processId == rootId) return true;
        if (AppObserver.PathOf(processId) is { } path && AppComposition.Covers(app, path)) return true;
        var seen = observer.Started.LastOrDefault(s => s.Pid == processId);
        return seen != null && observer.Ancestors(seen).Any(a => a.Pid == rootId);
    }

    private static List<Window> Windows()
    {
        var list = new List<Window>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd) || WindowHelper.IsCloaked(hWnd))
                return true;
            int length = NativeMethods.GetWindowTextLength(hWnd);
            if (length == 0) return true;
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
            if (processId == (uint)Environment.ProcessId) return true;
            var title = new StringBuilder(length + 1);
            NativeMethods.GetWindowText(hWnd, title, title.Capacity);
            var name = new StringBuilder(64);
            NativeMethods.GetClassName(hWnd, name, name.Capacity);
            list.Add(new Window(hWnd, (int)processId, title.ToString(), name.ToString() == "#32770"));
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
