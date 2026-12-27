using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace DesktopCTL;

/// <summary>
/// 見守り役（2026-12-28利用者合意。docs/仕様書_見守り役_v1.md）。固定中、固定したアカウントの間だけ裏で動く（--watch）。
/// ・知らせるだけで、何も止めない・閉じない・消さない。止めるのは Windows（AppLocker とアクセス権）なので、落ちても守りは弱まらない
/// ・知らせるのは、アプリが止まり、そのことで Windows が窓を出したときだけ。裏で止まっただけのものは current.log に残すだけ
/// ・テスト用の記録役（SystemLogRecorder）とは分ける。あちらは詳しい調査用で、「開始」を押した間だけ動く
/// ・固定の解除と、アカウントの違いに自分で気づいて終わる。更新とアンインストールでは、インストーラーが名前で終わらせる
/// </summary>
internal sealed class Watcher
{
    public const string Argument = "--watch";
    private const string InstanceName = "DesktopCTL_Watcher";
    private const int PollMs = 500;

    /// <summary>止まった記録1つ。</summary>
    internal sealed record Block(DateTime At, string Target, bool IsPackage);

    /// <summary>Windows が出した窓。At は、窓を出したプログラムが始まった時刻か、窓に気づいた時刻。</summary>
    internal sealed record Dialog(DateTime At, string Process, string Class, string Title);

    private static readonly (string Log, string Ids)[] Logs =
    {
        ("Microsoft-Windows-AppLocker/EXE and DLL", "EventID=8004"),
        ("Microsoft-Windows-AppLocker/Packaged app-Execution", "EventID=8022")
    };

    private readonly string _sid;
    private readonly DateTime _signedIn;
    private readonly DateTime _since;
    private readonly DateTime _startedAt = DateTime.Now;
    private readonly ManualResetEvent _stop = new(false);
    private readonly Dictionary<string, long> _lastIds = new();
    private readonly Dictionary<string, int> _failed = new();
    private readonly List<Block> _blocks = new();
    private readonly List<(Dialog Dialog, DateTime SeenAt)> _pending = new();
    private HashSet<(IntPtr, int)> _windows = new();
    private readonly HashSet<string> _shown = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<NoticeLog.Entry> _queue = new();
    private AdminPolicy _policy;
    private DateTime _policyTime;
    private bool _firstScan = true;
    private Control? _ui;
    private NoticeForm? _form;

    // ===== 入口 =====

    private static bool IsWanted(AdminPolicy? policy) =>
        policy?.StartupFixed == true &&
        string.Equals(policy.ManagedAccount, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase);

    private static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting(InstanceName, out var running)) return false;
        running.Dispose();
        return true;
    }

    /// <summary>固定中のアカウントなのに動いていなければ起動する（PC起動時・固定した直後・DesktopCTL を開いたとき）。</summary>
    public static void EnsureRunning()
    {
        try
        {
            if (IsRunning() || !IsWanted(AdminPolicy.Load())) return;
            string self = Environment.ProcessPath ?? Application.ExecutablePath;
            using var process = Process.Start(new ProcessStartInfo(self, Argument)
            {
                WorkingDirectory = Path.GetDirectoryName(self), UseShellExecute = false
            });
            ExecutionLogger.Info($"Watcher: 見守り役を起動 pid={process?.Id}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Watcher: 見守り役を起動できなかった", ex);
        }
    }

    /// <summary>見守り役の入口。固定が解除されるか、サインアウトするまで戻らない。</summary>
    public static void Run()
    {
        try
        {
            var policy = AdminPolicy.Load();
            if (!IsWanted(policy)) return;
            using var own = new Mutex(true, InstanceName, out bool isNew);
            if (!isNew) return;
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += (_, e) => ExecutionLogger.Error("Watcher: 画面の処理で例外", e.Exception);
            ApplicationConfiguration.Initialize();
            new Watcher(policy!).RunCore();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Watcher: 見守り役が止まった", ex);
        }
    }

    private Watcher(AdminPolicy policy)
    {
        _policy = policy;
        using (var identity = WindowsIdentity.GetCurrent())
            _sid = identity.User!.Value;
        using (var self = Process.GetCurrentProcess())
            _signedIn = SystemLogRecorder.SignInTime(self.SessionId) ?? _startedAt;
        // サインインの直後に止まったものも拾う。固定した（設定を保存した）より前のものは、固定中のことではないため使わない。
        _since = policy.UpdatedAt is { } saved && saved > _signedIn ? saved : _signedIn;
    }

    private void RunCore()
    {
        ExecutionLogger.Info($"Watcher: === 見守り役の開始 version={Program.DisplayName} サインイン={_signedIn:HH:mm:ss} 拾い始め={_since:HH:mm:ss} ===");
        NoticeLog.Trim();
        // 途中で起動しなおしても、このサインインで知らせたものは、もう一度出さない。
        foreach (var e in NoticeLog.Read().Where(e => e.Shown && e.At >= _since))
            _shown.Add(KeyOf(e.Target, e.WindowTitle));
        using var context = new ApplicationContext();
        using var ui = new Control();
        _ui = ui;
        _ = ui.Handle;
        var poll = new Thread(() =>
        {
            try { PollLoop(); }
            catch (Exception ex) { ExecutionLogger.Error("Watcher: 見回りが止まった", ex); }
            finally { context.ExitThread(); }
        }) { IsBackground = true };
        poll.Start();
        Application.Run(context);
        _stop.Set();
        poll.Join(3000);
        ExecutionLogger.Info($"Watcher: === 見守り役の終了 {Load()} ===");
    }

    /// <summary>動作の重さ（テストで確かめるため）。</summary>
    private string Load()
    {
        using var self = Process.GetCurrentProcess();
        double seconds = Math.Max(1, (DateTime.Now - _startedAt).TotalSeconds);
        double cpu = self.TotalProcessorTime.TotalSeconds;
        return $"動いた分={seconds / 60:F0} CPU秒={cpu:F1} 全体の割合={cpu / seconds / Environment.ProcessorCount * 100:F2}% メモリMB={self.WorkingSet64 / 1048576}";
    }

    // ===== 見回り =====

    private void PollLoop()
    {
        int round = 0;
        while (!_stop.WaitOne(0))
        {
            Guard("窓", PollWindows);
            if (round % 2 == 0) Guard("記録", PollEvents);
            Guard("照らし合わせ", MatchPending);
            if (round % 4 == 0)
            {
                bool wanted = true;
                Guard("設定", () => wanted = PollPolicy());
                if (!wanted) return;
            }
            Guard("知らせ", ShowNext);
            if (round > 0 && round % 3600 == 0) ExecutionLogger.Detail(() => "Watcher: 重さ " + Load());
            round++;
            _stop.WaitOne(PollMs);
        }
    }

    private readonly Dictionary<string, string> _lastErrors = new();

    private void Guard(string what, Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            // 同じ失敗を繰り返し書かない。
            if (_lastErrors.TryGetValue(what, out var last) && last == ex.Message) return;
            _lastErrors[what] = ex.Message;
            ExecutionLogger.Error($"Watcher: {what}の見回りに失敗", ex);
        }
    }

    /// <summary>設定が変わったら読みなおす。固定が解除されていれば false。</summary>
    private bool PollPolicy()
    {
        var time = File.GetLastWriteTimeUtc(AdminPolicy.PolicyPath);
        if (time == _policyTime) return true;
        // 保存の途中で読めないことがある。読めるまでは、前の設定のまま続ける。
        if (AdminPolicy.Load() is not { } policy) return File.Exists(AdminPolicy.PolicyPath);
        _policyTime = time;
        _policy = policy;
        if (IsWanted(policy)) return true;
        ExecutionLogger.Info("Watcher: 固定が解除されたため終わる");
        return false;
    }

    private void PollWindows()
    {
        var now = new HashSet<(IntPtr, int)>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd)) return true;
            var text = new StringBuilder(256);
            NativeMethods.GetClassName(hWnd, text, text.Capacity);
            string cls = text.ToString();
            if (cls is not (ProxyClass or "#32770")) return true;
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
            now.Add((hWnd, (int)pid));
            if (_windows.Contains((hWnd, (int)pid))) return true;
            string name;
            DateTime? began = null;
            try
            {
                using var process = Process.GetProcessById((int)pid);
                name = process.ProcessName;
                began = process.StartTime;
            }
            catch { return true; }
            // アプリを開けなかったことを知らせるのは、Windows のこの部品だけ。
            if (!name.Equals("explorer", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("PickerHost", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("OpenWith", StringComparison.OrdinalIgnoreCase)) return true;
            text.Clear().EnsureCapacity(512);
            NativeMethods.GetWindowText(hWnd, text, text.Capacity);
            var seen = DateTime.Now;
            // 知らせのために始まるプログラムなら、始まった時刻のほうが、止まった時刻に近い（見守り役より先に出ていた窓も合わせられる）。
            bool useStart = cls == ProxyClass && began is { } b && (_firstScan || seen - b < TimeSpan.FromSeconds(5));
            var dialog = new Dialog(useStart ? began!.Value : seen, name, cls, SystemLogRecorder.OneLine(text.ToString(), 200));
            _pending.Add((dialog, seen));
            ExecutionLogger.Detail(() => $"Watcher: 窓に気づいた {name}「{dialog.Title}」 class={cls} 基準の時刻={dialog.At:HH:mm:ss.fff}");
            return true;
        }, IntPtr.Zero);
        _windows = now;
        _firstScan = false;
    }

    private void PollEvents()
    {
        foreach (var (log, ids) in Logs)
        {
            int failed = _failed.GetValueOrDefault(log);
            if (failed >= 10) continue;
            try
            {
                ReadEvents(log, ids);
                _failed.Remove(log);
            }
            catch (Exception ex)
            {
                _failed[log] = failed + 1;
                if (failed is 0 or 9)
                    ExecutionLogger.Irregular($"Watcher Windows の記録を読めなかった log={log}", "読める", ex.Message,
                        failed == 9 ? "10回続いたため、以後は読まない（止まったアプリに気づけない）" : "次の回にまた読む");
            }
        }
        _blocks.RemoveAll(b => b.At < DateTime.Now.AddMinutes(-5) && b.At < _startedAt);
        if (_blocks.Count > 1000) _blocks.RemoveRange(0, _blocks.Count - 1000);
    }

    private void ReadEvents(string log, string ids)
    {
        long newest = 0;
        using (var edge = new EventLogReader(new EventLogQuery(log, PathType.LogName) { ReverseDirection = true }))
        using (var record = edge.ReadEvent())
            newest = record?.RecordId ?? 0;
        string select;
        if (!_lastIds.TryGetValue(log, out long last))
            select = $"({ids}) and TimeCreated[@SystemTime>='{_since.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}']";
        else if (newest == last)
            return;
        else
            select = $"({ids}) and EventRecordID>{(newest < last ? 0 : last)}";   // 番号が戻ったら、もとの記録が消されている。
        using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, $"*[System[{select}]]"));
        while (reader.ReadEvent() is { } record)
        {
            using (record)
            {
                newest = Math.Max(newest, record.RecordId ?? 0);
                var data = XDocument.Parse(record.ToXml()).Descendants().ToLookup(e => e.Name.LocalName, e => e.Value);
                if (!string.Equals(data["TargetUser"].FirstOrDefault(), _sid, StringComparison.OrdinalIgnoreCase)) continue;
                string? package = data["Package"].FirstOrDefault();
                string? target = package ?? data["FullFilePath"].FirstOrDefault(s => s.Length > 0) ?? data["FilePath"].FirstOrDefault();
                if (string.IsNullOrWhiteSpace(target)) continue;
                var block = new Block(record.TimeCreated ?? DateTime.Now, target, package != null);
                _blocks.Add(block);
                // 知らせないものも残す。知らせる・知らせないの分け方を、持ち帰った記録で見直すため。
                ExecutionLogger.Detail(() => $"Watcher: 止まった {block.At:HH:mm:ss.fff} {target} 最後の操作からの秒={SecondsSinceInput():F1}（読んだとき）");
            }
        }
        _lastIds[log] = newest;
    }

    // ===== 照らし合わせ =====

    private const string ProxyClass = "Shell_SystemDialogProxy";

    /// <summary>
    /// 窓のもとになった「止まった記録」を選ぶ。窓の直前（3秒）のうち一番近いもの。
    /// 専用の知らせの窓は、ストアアプリが止まったときに出るため、ストアアプリの記録を先に見る（2026-12-28 実機で2回）。
    /// </summary>
    internal static Block? Match(Dialog dialog, IEnumerable<Block> blocks) => blocks
        .Where(b => b.At <= dialog.At.AddMilliseconds(200) && b.At >= dialog.At.AddSeconds(-3))
        .OrderByDescending(b => dialog.Class == ProxyClass && b.IsPackage)
        .ThenByDescending(b => b.At).FirstOrDefault();

    internal static bool SaysBlocked(string title) =>
        title.Contains("ブロック", StringComparison.Ordinal) || title.Contains("blocked", StringComparison.OrdinalIgnoreCase);

    private void MatchPending()
    {
        foreach (var item in _pending.ToList())
        {
            var (dialog, seenAt) = item;
            var block = Match(dialog, _blocks);
            // Windows の記録は遅れて読めることがあるため、5秒は待つ。
            if (block == null && DateTime.Now - seenAt < TimeSpan.FromSeconds(5)) continue;
            _pending.Remove(item);
            if (block == null && !SaysBlocked(dialog.Title)) continue;
            Notice(dialog, block);
        }
    }

    private static string KeyOf(string target, string title) => target.Length > 0 ? target : "窓:" + title;

    private void Notice(Dialog dialog, Block? block)
    {
        var (name, reason, fix) = Explain(_policy, block);
        var entry = new NoticeLog.Entry
        {
            At = block?.At ?? dialog.At, Kind = block != null ? NoticeLog.KindApp : NoticeLog.KindMessage,
            Name = name, Reason = reason, Fix = fix, Target = block?.Target ?? string.Empty, WindowTitle = dialog.Title
        };
        if (block != null && block.At - _signedIn < TimeSpan.FromSeconds(60))
            entry.Reason += "\nサインインのすぐあとに、自動で動こうとしたものです。";
        entry.Shown = _shown.Add(KeyOf(entry.Target, entry.WindowTitle));
        NoticeLog.Add(entry);
        ExecutionLogger.Info($"Watcher: {(entry.Shown ? "知らせる" : "記録だけ（このサインインで知らせ済み）")} {name} target={entry.Target} 窓=「{dialog.Title}」 " +
                             $"止まった時刻={block?.At:HH:mm:ss.fff} 窓の時刻={dialog.At:HH:mm:ss.fff}");
        if (entry.Shown) _queue.Enqueue(entry);
    }

    /// <summary>名前・理由・管理者が直す所。</summary>
    internal static (string Name, string Reason, string Fix) Explain(AdminPolicy policy, Block? block)
    {
        if (block == null)
            return ("アプリ", "どのアプリが止まったかは、Windows の記録から見分けられませんでした。",
                "管理者のアカウントの「設定状況」→「実際に止まったもの」で、同じ時刻のものを確かめてください。");
        string name = BlockedAppLog.NameOf(block.Target, block.IsPackage, policy);
        if (!block.IsPackage && AppCatalog.IsDenied(block.Target, policy.Range.DeniedApps))
            return (name, "「仕事の範囲」で「使えない」に決めてあります。",
                $"使うときは「管理者指定起動」→「仕事の範囲」→「アプリごとに決める」で、「{name}」を「使える」にして保存してください。");
        bool restricted = block.IsPackage
            ? new[] { "_8wekyb3d8bbwe!App", "_cw5n1h2txyewy!App" }.Any(tail => AppCatalog.IsRestrictedTool(block.Target + tail))
            : AppCatalog.IsRestrictedTool(block.Target);
        if (restricted)
            return (name, "PCの設定や制限を変えられる道具のため、止めてあります。",
                "ふだんは、このままで問題ありません。必要な作業は、固定を解除してから管理者が行ってください。");
        if (block.IsPackage ? AppCatalog.IsPackageUsable(policy, block.Target) : AppCatalog.IsPathUsable(policy, block.Target))
            return (name, "許可してありますが、Windows が止めました。",
                "「管理者指定起動」→「アプリの許可」で「関連チェック」を行い、保存しなおしてください。続くときは、この画面と時刻を調査に使います。");
        if (!block.IsPackage && AppLockerRestriction.UserLocationReason(block.Target) is { } place)
            return (name, "「アプリの許可」に入れられない場所にあるアプリです。", $"このままでは使えません。\n{place}");
        return (name, "「アプリの許可」に入っていないため、Windows が止めました。",
            $"使うときは「管理者指定起動」→「アプリの許可」で「{name}」を選んで保存してください。使わないなら、このままで問題ありません。");
    }

    // ===== 知らせの窓 =====

    /// <summary>再現や、管理者の操作の途中には出さない。1つずつ出す。</summary>
    private void ShowNext()
    {
        if (_queue.Count == 0 || _form != null || DateTime.Now - _startedAt < TimeSpan.FromSeconds(3) || Program.IsRestoreRunning()) return;
        if (EventWaitHandle.TryOpenExisting(Program.BusyName, out var busy))
        {
            busy.Dispose();
            return;
        }
        var entry = _queue.Dequeue();
        _ui!.Invoke(() =>
        {
            var form = new NoticeForm(entry, quiet: true);
            form.FormClosed += (_, _) =>
            {
                ExecutionLogger.Info($"Watcher: 知らせが閉じられた {entry.Name} 出していた秒={(DateTime.Now - _formAt).TotalSeconds:F0}");
                _form = null;
                form.Dispose();
            };
            _formAt = DateTime.Now;
            _form = form;
            form.Show();
        });
        ExecutionLogger.Info($"Watcher: 知らせを出した {entry.Name} 待っている知らせ={_queue.Count}");
    }

    private DateTime _formAt;

    private static double SecondsSinceInput()
    {
        var info = new LASTINPUTINFO { Size = 8 };
        return GetLastInputInfo(ref info) ? unchecked((uint)Environment.TickCount - info.Time) / 1000.0 : -1;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct LASTINPUTINFO { public uint Size, Time; }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO info);
}
