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
/// ・落ちたアプリ・応答しなくなったアプリ・版の変化も、裏で控えに残す（SupportLog。知らせは出さない。2026-12-29利用者合意）
/// ・開発用の記録役（SystemLogRecorder）とは分ける。あちらは開発側の詳しい調査用で、公開する版では外す
/// ・固定の解除と、アカウントの違いに自分で気づいて終わる。更新とアンインストールでは、インストーラーが名前で終わらせる
/// </summary>
internal sealed class Watcher
{
    public const string Argument = "--watch";
    private const string InstanceName = "DesktopCTL_Watcher";
    private const int PollMs = 500;

    /// <summary>止まった記録1つ。</summary>
    internal sealed record Block(DateTime At, string Target, bool IsPackage);

    /// <summary>
    /// Windows が出した窓。At は、窓を出したプログラムが始まった時刻か、窓に気づいた時刻。
    /// ByHand は、窓が出る直前に人の操作があったか（人が開こうとしたものと見る）。
    /// </summary>
    internal sealed record Dialog(DateTime At, string Process, string Class, string Title, bool ByHand = false);

    private static readonly (string Log, string Ids)[] Logs =
    {
        ("Microsoft-Windows-AppLocker/EXE and DLL", "EventID=8004"),
        ("Microsoft-Windows-AppLocker/Packaged app-Execution", "EventID=8022"),
        (ProblemLog, "Provider[@Name='Application Error' or @Name='Application Hang'] and (EventID=1000 or EventID=1002)")
    };
    /// <summary>落ちた・応答しなくなった記録があるところ。</summary>
    private const string ProblemLog = "Application";
    private const int MaxSameProblems = 10;
    private readonly Dictionary<string, int> _problems = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<(DateTime, string)> _notedProblems = new();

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
    private readonly List<NoticeLog.Entry> _queue = new();
    /// <summary>いま出ている知らせ（見回りと画面の両方から触るため、使うときは lock する）。</summary>
    private readonly List<string> _open = new();
    private const int MaxOpen = 5;
    private AdminPolicy _policy;
    private DateTime _policyTime;
    private bool _firstScan = true;
    private Control? _ui;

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
            _signedIn = SystemFacts.SignInTime(self.SessionId) ?? _startedAt;
        // サインインの直後に止まったものも拾う。固定した（設定を保存した）より前のものは、固定中のことではないため使わない。
        _since = policy.UpdatedAt is { } saved && saved > _signedIn ? saved : _signedIn;
    }

    private void RunCore()
    {
        ExecutionLogger.Info($"Watcher: === 見守り役の開始 version={Program.DisplayName} サインイン={_signedIn:HH:mm:ss} 拾い始め={_since:HH:mm:ss} ===");
        NoticeLog.Trim();
        SupportLog.Trim();
        // 途中で起動しなおしたとき、同じものを2回書かない。
        _notedProblems = SupportLog.Read(AccountRole.CurrentAccountName).Select(e => (e.At, e.Kind)).ToHashSet();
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
            // サインインの直後の混み合う間を避けて1分後と、そのあとは6時間ごと。
            if (round % 43200 == 120) Guard("版", () => SupportLog.NoteVersions(_policy));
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
            // 見守り役より先に出ていた窓は、人の操作で出たものか分からない（サインイン直後の自動の起動が多い）。
            double input = SecondsSinceInput();
            bool byHand = !_firstScan && input is >= 0 and <= 3;
            var dialog = new Dialog(useStart ? began!.Value : seen, name, cls, SystemFacts.OneLine(text.ToString(), 200), byHand);
            _pending.Add((dialog, seen));
            ExecutionLogger.Detail(() => $"Watcher: 窓に気づいた {name}「{dialog.Title}」 class={cls} 基準の時刻={dialog.At:HH:mm:ss.fff} 最後の操作からの秒={input:F1} 人の操作={byHand}");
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
                if (log == ProblemLog)
                {
                    NoteProblem(record);
                    continue;
                }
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

    /// <summary>落ちた・応答しなくなったアプリを、控えに残す（知らせは出さない）。繰り返し落ちるものは、1つにつき10件まで。</summary>
    private void NoteProblem(EventRecord record)
    {
        var entry = SupportLog.FromProblem(record.Id, record.TimeCreated, record.UserId?.Value, _sid,
            record.Properties.Select(p => p.Value?.ToString() ?? string.Empty).ToList());
        if (entry == null || !_notedProblems.Add((entry.At, entry.Kind))) return;
        string key = entry.Kind + "|" + entry.Name;
        if ((_problems[key] = _problems.GetValueOrDefault(key) + 1) > MaxSameProblems) return;
        if (entry.Target.Length > 0) entry.Name = StopReason.Of(_policy, entry.Target, false).Name;
        SupportLog.Add(entry);
    }

    // ===== 照らし合わせ =====

    private const string ProxyClass = "Shell_SystemDialogProxy";

    /// <summary>
    /// 窓のもとになった「止まった記録」を選ぶ。窓の直前（3秒）のうち一番近いもの。
    /// 専用の知らせの窓は、ストアアプリでも、ふつうのプログラムでも出る（2026-12-28 実機）ため、種類では選ばない。
    /// </summary>
    internal static Block? Match(Dialog dialog, IEnumerable<Block> blocks) => blocks
        .Where(b => b.At <= dialog.At.AddMilliseconds(200) && b.At >= dialog.At.AddSeconds(-3))
        .OrderBy(b => b.At > dialog.At).ThenBy(b => (dialog.At - b.At).Duration()).FirstOrDefault();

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
            // 窓とほぼ同時（実機では0.02秒以内）の記録でなければ、3秒は待って、もっと近い記録が読めるかを見る
            // （2026-12-29実機：EmEditor の窓を、約2秒前に止まった Microsoft Store のものとして知らせた）。
            if (block != null && dialog.At - block.At > TimeSpan.FromMilliseconds(500) && DateTime.Now - seenAt < TimeSpan.FromSeconds(3)) continue;
            _pending.Remove(item);
            if (block == null && !SaysBlocked(dialog.Title)) continue;
            Notice(dialog, block);
        }
    }

    private static string KeyOf(string target, string title) => target.Length > 0 ? target : "窓:" + title;

    private void Notice(Dialog dialog, Block? block)
    {
        var reason = StopReason.Of(_policy, block?.Target, block?.IsPackage == true);
        string name = reason.Name;
        var entry = new NoticeLog.Entry
        {
            At = block?.At ?? dialog.At, Kind = block != null ? NoticeLog.KindApp : NoticeLog.KindMessage,
            Name = name, Reason = reason.Reason, Fix = reason.Fix, Target = block?.Target ?? string.Empty, WindowTitle = dialog.Title
        };
        if (block != null && !dialog.ByHand && block.At - _signedIn < TimeSpan.FromSeconds(60))
        {
            entry.Reason += "\nサインインのすぐあとに、自動で動こうとしたものです。";
            entry.Auto = true;
        }
        // 「試して直す」で「使わない」「このまま」に決めたもの。自動で動いただけなら窓を出さず、そうでなければ短い知らせにする。
        entry.Decided = block != null && reason.Kind != StopKind.AllowedButStopped && _policy.HasDecision(block.Target, Decision.Leave);
        // 人が開こうとしたものは毎回知らせる（2026-12-28 利用者の指摘。2回目から何も出ず、止まった理由が分からなかった）。
        // 同じ知らせがまだ出ているか待っている間と、自動で動いたものの2回目からは、記録だけにする。
        string key = KeyOf(entry.Target, entry.WindowTitle);
        bool first = _shown.Add(key);
        bool waiting = _queue.Any(q => KeyOf(q.Target, q.WindowTitle).Equals(key, StringComparison.OrdinalIgnoreCase));
        lock (_open) waiting |= _open.Contains(key, StringComparer.OrdinalIgnoreCase);
        entry.Shown = !(entry.Decided && entry.Auto) && !waiting && (first || dialog.ByHand);
        NoticeLog.Add(entry);
        string how = entry.Shown ? "知らせる"
            : entry.Decided && entry.Auto ? "記録だけ（このままに決めてある）"
            : waiting ? "記録だけ（同じ知らせが出ている）" : "記録だけ（このサインインで知らせ済み）";
        ExecutionLogger.Info($"Watcher: {how} {name} target={entry.Target} 窓=「{dialog.Title}」 " +
                             $"止まった時刻={block?.At:HH:mm:ss.fff} 窓の時刻={dialog.At:HH:mm:ss.fff} 人の操作={dialog.ByHand}");
        if (entry.Shown) _queue.Add(entry);
    }

    // ===== 知らせの窓 =====

    /// <summary>
    /// 再現や、管理者の操作の途中には出さない。人が開こうとしたものは、前の知らせが残っていても、少しずらして出す。
    /// 自動で動いたものは、前の知らせが閉じられてから出す。
    /// </summary>
    private void ShowNext()
    {
        if (_queue.Count == 0 || DateTime.Now - _startedAt < TimeSpan.FromSeconds(3) || Program.IsRestoreRunning()) return;
        int open;
        lock (_open) open = _open.Count;
        if (open >= MaxOpen) return;
        int next = open == 0 ? 0 : _queue.FindIndex(q => !q.Auto);
        if (next < 0) return;
        if (EventWaitHandle.TryOpenExisting(Program.BusyName, out var busy))
        {
            busy.Dispose();
            return;
        }
        var entry = _queue[next];
        _queue.RemoveAt(next);
        string key = KeyOf(entry.Target, entry.WindowTitle);
        _ui!.Invoke(() =>
        {
            var form = new NoticeForm(entry, quiet: true, step: open);
            var at = DateTime.Now;
            form.FormClosed += (_, _) =>
            {
                ExecutionLogger.Info($"Watcher: 知らせが閉じられた {entry.Name} OK={form.Accepted} 出していた秒={(DateTime.Now - at).TotalSeconds:F0}");
                lock (_open) _open.Remove(key);
                // 管理者が決めてあるものは、することが残っていないため、閉じるだけにする（2026-12-29利用者合意）。
                if (form.Accepted && !entry.Decided) OpenMain();
                form.Dispose();
            };
            form.Show();
            lock (_open) _open.Add(key);
        });
        ExecutionLogger.Info($"Watcher: 知らせを出した {entry.Name} 出ている知らせ={open + 1} 待っている知らせ={_queue.Count}");
    }

    /// <summary>
    /// 知らせの OK のあと、DesktopCTL の画面を開く（2026-12-28 利用者の指示）。開いていれば、その画面が前に出る（Program.ShowExistingInstance）。
    /// 開くのは閲覧だけの画面で、直すには今までどおり「管理者指定起動」が要る。
    /// </summary>
    private static void OpenMain()
    {
        try
        {
            string self = Environment.ProcessPath ?? Application.ExecutablePath;
            using var process = Process.Start(new ProcessStartInfo(self) { WorkingDirectory = Path.GetDirectoryName(self), UseShellExecute = false });
            ExecutionLogger.Info($"Watcher: 知らせの OK で DesktopCTL を開く pid={process?.Id}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Watcher: 知らせの OK で DesktopCTL を開けなかった", ex);
        }
    }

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
