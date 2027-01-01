using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;

namespace DesktopCTL;

/// <summary>
/// 見守り役（2026-12-28利用者合意。docs/仕様書_見守り役_v1.md）。固定中、固定したアカウントの間だけ裏で動く（--watch）。
/// ・知らせるだけで、何も止めない・閉じない・消さない。止めるのは Windows（AppLocker とアクセス権）なので、落ちても守りは弱まらない
/// ・窓で知らせるのは、アプリが止まって Windows が窓を出したときと、人が開いたファイルの中で止まったとき（FlowRecorder の記録から分かる）。
///   アプリが裏で使おうとして止まったものは、窓を出さず「試して直す」の一覧にだけ出す（2026-12-30利用者合意。見立ては Irregularity）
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
    internal sealed record Block(DateTime At, string Target, bool IsPackage, int Pid = 0);

    /// <summary>
    /// Windows が出した窓。At は、窓を出したプログラムが始まった時刻か、窓に気づいた時刻。
    /// ByHand は、窓が出る直前に人の操作があったか（人が開こうとしたものと見る）。
    /// </summary>
    internal sealed record Dialog(DateTime At, string Process, string Class, string Title, bool ByHand = false);

    private static readonly (string Log, string Ids)[] Logs =
    {
        ("Microsoft-Windows-AppLocker/EXE and DLL", "EventID=8004"),
        ("Microsoft-Windows-AppLocker/Packaged app-Execution", "EventID=8022"),
        (BlockedAppLog.InstallLog, "EventID=8007"),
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
        _signInItems = SignInItems.ReadAll();
        SignInItems.Log("見守り役の開始", _signInItems, _policy, null);
        NoticeLog.Trim();
        SupportLog.Trim();
        // 途中で起動しなおしたとき、同じものを2回書かない。
        _notedProblems = SupportLog.Read(AccountRole.CurrentAccountName).Select(e => (e.At, e.Kind)).ToHashSet();
        // 途中で起動しなおしても、このサインインで知らせたものは、もう一度出さない。
        foreach (var e in NoticeLog.Read().Where(e => e.Shown && e.At >= _since))
            _shown.Add(KeyOf(e.Target, e.WindowTitle));
        foreach (var e in NoticeLog.Read().Where(e => e.At >= _since))
        {
            _written.Add((e.At, e.Target));
            if (e.OpenedAt is { } opened) _before.Add((opened, e.Target));
        }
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
            Guard("操作", NoteInput);
            Guard("窓", PollWindows);
            if (round % 2 == 0) Guard("記録", PollEvents);
            if (round % 2 == 0) Guard("流れ", PollFlow);
            if (round % 120 == 0) Guard("流れの記録役", () => _flowRunning = FlowRecorder.EnsureRunning());
            Guard("照らし合わせ", MatchPending);
            if (round % 4 == 0)
            {
                bool wanted = true;
                Guard("設定", () => wanted = PollPolicy());
                if (!wanted) return;
            }
            if (round % 2 == 0) Guard("見立て", SettleStops);
            if (!_resultNoted && DateTime.Now - _signedIn >= TimeSpan.FromSeconds(StartupCheck.Seconds)) Guard("起動の結果", NoteStartup);
            if (_stateDue is { } due && DateTime.Now >= due) Guard("PC状況", NotePcState);
            Guard("知らせ", ShowNext);
            // サインインの直後の混み合う間を避けて1分後と、そのあとは6時間ごと。
            if (round % 43200 == 120) Guard("版", () => SupportLog.NoteVersions(_policy));
            if (round > 0 && round % 43200 == 0) _stateDue = DateTime.Now;
            if (round > 0 && round % 3600 == 0) ExecutionLogger.Detail(() => "Watcher: 重さ " + Load());
            round++;
            _stop.WaitOne(PollMs);
        }
    }

    private DateTime? _stateDue;

    /// <summary>PC状況の記録を書きかえる（サインインから2分後・設定が変わったあと・6時間ごと）。読むのに時間がかかることがあるため、見回りを待たせない。</summary>
    private void NotePcState()
    {
        _stateDue = null;
        var (policy, items) = (_policy, SignInItems.ReadAll());
        _ = Task.Run(() => PcState.Update(policy, items, "見守り役"));
    }

    private bool _resultNoted;

    /// <summary>サインインから2分後に1回だけ、「スタートアップ」の○△を残す。途中から動き始めたとき（固定した直後など）は、起動の結果ではないため残さない。</summary>
    private void NoteStartup()
    {
        _resultNoted = true;
        if (_startedAt - _signedIn < TimeSpan.FromSeconds(StartupCheck.Seconds)) StartupCheck.NoteResult(_policy);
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
        // サインインから2分は、起動のときの準備がまだ途中のため待つ。
        var settled = _signedIn.AddSeconds(StartupCheck.Seconds);
        _stateDue = settled > DateTime.Now ? settled : DateTime.Now.AddSeconds(5);
        if (IsWanted(policy)) return true;
        ExecutionLogger.Info("Watcher: 固定が解除されたため終わる");
        return false;
    }

    private void PollWindows()
    {
        var now = new HashSet<(IntPtr, int)>();
        var visible = new HashSet<(IntPtr, int)>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd)) return true;
            NoteWindow(hWnd, visible);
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
        foreach (var gone in _seenWindows.Where(w => w.Value is { ClosedAt: null } && !visible.Contains(w.Key))) gone.Value!.ClosedAt = DateTime.Now;
        foreach (var key in _seenWindows.Keys.Where(k => !visible.Contains(k)).ToList()) _seenWindows.Remove(key);
        _opened.RemoveAll(w => w.At < DateTime.Now.AddMinutes(-5));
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
                var block = new Block(record.TimeCreated ?? DateTime.Now, target, package != null, int.TryParse(data["TargetProcessId"].FirstOrDefault(), out int pid) ? pid : 0);
                if (log == BlockedAppLog.InstallLog) NoticeInstall(block); else _blocks.Add(block);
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
            // 何を開いたかは、流れの記録が1秒ほど遅れて届く。
            if (block is { Pid: > 0 } && _flowRunning && StopOf(block) == null && DateTime.Now - seenAt < TimeSpan.FromSeconds(3)) continue;
            _pending.Remove(item);
            if (block == null && !SaysBlocked(dialog.Title)) continue;
            Notice(dialog, block);
        }
    }

    private static string KeyOf(string target, string title) => target.Length > 0 ? target : "窓:" + title;

    private Block? _lastInstall;

    /// <summary>
    /// インストーラー（.msi など）が止まったとき。Windows の窓は別の部品が出し、流れの記録にも出ないため、止まった記録から直に知らせる。
    /// 1回開くと続けて何度も記録されるため、10秒以内の同じものは1回と数える。
    /// </summary>
    private void NoticeInstall(Block block)
    {
        bool same = _lastInstall is { } last && last.Target.Equals(block.Target, StringComparison.OrdinalIgnoreCase) && block.At - last.At < TimeSpan.FromSeconds(10);
        _lastInstall = block;
        if (same || !AppCatalog.IsInstallTool(block.Target)) return;
        Notice(new Dialog(block.At, "msiexec", string.Empty, string.Empty, ByHand: SecondsSinceInput() is >= 0 and <= 10), block);
    }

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
        if (block != null)
        {
            _noticed.Add(block);
            entry.Source = Irregularity.ByPerson;
            if (StopOf(block) is { Rooted: true } stop) (entry.Opened, entry.OpenedAt) = (stop.Opened, stop.RootAt);
        }
        // 登録された起動項目と、Windows が自分で動かすものは、止まっても窓を出さない（企画_スタートアップ 4章）。新しく増えたものは知らせる。
        bool startup = false;
        if (block != null && StopOf(block) is { } line)
        {
            var registered = RegisteredOf(line);
            if (registered != null || !dialog.ByHand && Irregularity.SourceOf(line, IsAuto(line)).Source == Irregularity.ByWindows)
            {
                (entry.Auto, entry.Source, entry.Opened) = (true, Irregularity.ByWindows, string.Empty);
                if (registered != null) NoteRegistered(entry, registered);
                startup = registered != null ? !entry.NewItem : !StartupPlan.IsNewOther(_policy.Startup, block.Target);
            }
        }
        // 「試して直す」で「使わない」「このまま」に決めたもの。自動で動いただけなら窓を出さず、そうでなければ短い知らせにする。
        entry.Decided = block != null && !entry.NewItem && reason.Kind != StopKind.AllowedButStopped && _policy.HasDecision(block.Target, Decision.Leave);
        // 人が開こうとしたものは毎回知らせる（2026-12-28 利用者の指摘。2回目から何も出ず、止まった理由が分からなかった）。
        // 同じ知らせがまだ出ているか待っている間と、自動で動いたものの2回目からは、記録だけにする。
        string key = KeyOf(entry.Target, entry.WindowTitle);
        bool first = _shown.Add(key);
        bool waiting = _queue.Any(q => KeyOf(q.Target, q.WindowTitle).Equals(key, StringComparison.OrdinalIgnoreCase));
        lock (_open) waiting |= _open.Contains(key, StringComparer.OrdinalIgnoreCase);
        entry.Shown = !startup && !(entry.Decided && entry.Auto) && !waiting && (first || dialog.ByHand && !entry.NewItem);
        NoticeLog.Add(entry);
        string how = entry.Shown ? "知らせる"
            : startup ? "記録だけ（起動項目か、Windows が自分で動かすもの）"
            : entry.Decided && entry.Auto ? "記録だけ（このままに決めてある）"
            : waiting ? "記録だけ（同じ知らせが出ている）" : "記録だけ（このサインインで知らせ済み）";
        ExecutionLogger.Info($"Watcher: {how} {name} target={entry.Target} 窓=「{dialog.Title}」 " +
                             $"止まった時刻={block?.At:HH:mm:ss.fff} 窓の時刻={dialog.At:HH:mm:ss.fff} 人の操作={dialog.ByHand}");
        if (entry.Shown) _queue.Add(entry);
    }

    // ===== 流れの見立て =====
    // 窓が出なくても、開いたファイルの中で止まったものと、アプリが裏で使おうとして止まったものを拾う（2026-12-30利用者合意）。

    /// <summary>止まってから、続きの止まりと、開いた窓を待つ秒数。</summary>
    private const int SettleSeconds = 4;
    private const int MaxSameBack = 10;

    private sealed class OpenedWindow
    {
        public DateTime At;
        public DateTime? ClosedAt;
        public string Path = string.Empty;
    }

    private readonly FlowRecorder.Reader _flow = new();
    private bool _flowRunning;
    private readonly List<(FlowLine Line, DateTime ReadAt)> _stops = new();
    /// <summary>窓の知らせで扱い終えた、止まった記録。</summary>
    private readonly HashSet<Block> _noticed = new();
    /// <summary>もうお知らせの記録に書いたもの（途中で起動しなおしたとき、2回書かない）。</summary>
    private readonly HashSet<(DateTime, string)> _written = new();
    /// <summary>起動しなおす前に書いた分の、開いた時刻と相手。1回の中で続けて止まった分は、はじめの1つしか書いていないため。</summary>
    private readonly HashSet<(DateTime, string)> _before = new();
    private readonly Dictionary<string, int> _backs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(IntPtr, int), OpenedWindow?> _seenWindows = new();
    private readonly List<OpenedWindow> _opened = new();

    private static bool SameStop(Block block, FlowLine line) => block.Pid == line.Pid && (block.At - line.At).Duration() < TimeSpan.FromSeconds(5);
    private FlowLine? StopOf(Block block) => _stops.Select(s => s.Line).FirstOrDefault(l => SameStop(block, l));

    /// <summary>人が最後に触った時刻の控え（直近の10分）。何を押したかは分からないし、残さない。</summary>
    private readonly List<DateTime> _inputs = new();

    private void NoteInput()
    {
        double seconds = SecondsSinceInput();
        if (seconds < 0) return;
        var at = DateTime.Now.AddSeconds(-seconds);
        if (_inputs.Count == 0 || at - _inputs[^1] > TimeSpan.FromMilliseconds(100)) _inputs.Add(at);
        if (_inputs.Count > 1200) _inputs.RemoveRange(0, 200);
    }

    /// <summary>
    /// サインインのときの自動の起動か。サインインから1分以内で、開く直前に人が触っていないもの。
    /// 登録されたものは、そのとき人が別の所を触っていても、自動と見る（2027-01-01 標準_B 実機。台本を、人が開いたものと取り違えた）。
    /// </summary>
    private bool IsAuto(FlowLine line) => RegisteredOf(line) != null || Repeats(line, false) || line.Rooted && line.RootAt - _signedIn < TimeSpan.FromSeconds(60) &&
        !_inputs.Any(i => i >= line.RootAt.AddSeconds(-3) && i <= line.RootAt.AddSeconds(0.5));

    private List<SignInItems.Item> _signInItems = new();

    /// <summary>
    /// 登録されたものが動いたか。サインインから2分以内（登録されたものは、少し遅れて順に動く）か、そのあとも決まった間隔で
    /// 繰り返しているもの（2027-01-01 標準_B 実機。30秒ごとに止まるものを、毎回、人が開いたものと取り違えた）。
    /// </summary>
    private SignInItems.Item? RegisteredOf(FlowLine line) =>
        line.Rooted && (line.RootAt - _signedIn < TimeSpan.FromMinutes(2) || Repeats(line, true)) ? SignInItems.Match(_signInItems, line) : null;

    /// <summary>開かれたものごとの、始まった時刻（新しい10回）。</summary>
    private readonly Dictionary<string, List<DateTime>> _rootStarts = new();

    private static string RootKey(FlowLine line) => StartupPlan.KeyOf(line.Chain[^1]) + "|" + line.Opened.ToUpperInvariant();

    private bool Repeats(FlowLine line, bool registered) =>
        line.Rooted && _rootStarts.TryGetValue(RootKey(line), out var starts) && starts.Contains(line.RootAt) && StartupPlan.Repeats(starts, registered);

    /// <summary>登録された起動項目の名前と、新しく増えたものかを、お知らせに書く。</summary>
    private void NoteRegistered(NoticeLog.Entry entry, SignInItems.Item registered)
    {
        entry.SignIn = registered.Label;
        entry.NewItem = StartupPlan.IsNew(_policy.Startup, registered) && StartupPlan.IsNewHere(_policy, registered, PcState.StartupFound());
        if (entry.NewItem) entry.Decided = false;   // 前に決めた「使わない」は、同じ道具で動く別の台本への答え。
        entry.Reason += $"\nサインインのときに自動で動くように登録された「{registered.Label}」が動こうとして、止まりました。" +
                        (entry.NewItem ? "\n「スタートアップ」を決めたあとに、新しく増えた起動項目です。" : "");
    }

    private void PollFlow()
    {
        foreach (var line in _flow.Next().Where(l => l.At >= _since && l.Chain.Count > 0))
        {
            _stops.Add((line, DateTime.Now));
            if (line.Rooted)
            {
                if (!_rootStarts.TryGetValue(RootKey(line), out var starts)) _rootStarts[RootKey(line)] = starts = new();
                if (!starts.Contains(line.RootAt)) starts.Add(line.RootAt);
                if (starts.Count > 10) starts.RemoveAt(0);
            }
            ExecutionLogger.Detail(() => $"Watcher: 流れ {line.At:HH:mm:ss.fff} {string.Join(" ← ", line.Chain.Select(Path.GetFileName))} 開いたもの={line.Opened} 開いた時刻={(line.Rooted ? $"{line.RootAt:HH:mm:ss.fff}" : "-")} 自動={IsAuto(line)}");
        }
    }

    /// <summary>新しく開いた窓の、アプリと時刻だけを覚える（題名は残さない）。Windows 自身の窓は除く。</summary>
    private void NoteWindow(IntPtr hWnd, HashSet<(IntPtr, int)> visible)
    {
        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
        var key = (hWnd, (int)pid);
        if (_seenWindows.ContainsKey(key)) { visible.Add(key); return; }
        if (NativeMethods.GetWindowTextLength(hWnd) == 0) return;   // 題名が付くまで待つ。
        visible.Add(key);
        string? path = _firstScan || pid == Environment.ProcessId ? null : AppObserver.PathOf((int)pid);
        if (path == null || path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\", StringComparison.OrdinalIgnoreCase))
        {
            _seenWindows[key] = null;
            return;
        }
        var window = new OpenedWindow { At = DateTime.Now, Path = path };
        _seenWindows[key] = window;
        _opened.Add(window);
    }

    private List<string> WindowsAfter(DateTime at) => _opened.Where(w => w.At >= at)
        .GroupBy(w => w.Path, StringComparer.OrdinalIgnoreCase)
        .Select(g => AppNames.Of(g.Key, apps: _policy.Apps) + (g.All(w => w.ClosedAt - w.At < TimeSpan.FromSeconds(5)) ? "（すぐに閉じた）" : "")).ToList();

    private static bool IsAlive(int pid, DateTime startedAt)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return (process.StartTime - startedAt).Duration() < TimeSpan.FromSeconds(5);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    /// <summary>落ち着いた分から、1回の出来事ごとにまとめて、お知らせの記録へ書く。</summary>
    private void SettleStops()
    {
        var old = _stops.Where(s => DateTime.Now - s.ReadAt >= TimeSpan.FromSeconds(SettleSeconds)).ToList();
        if (old.Count == 0) return;
        // 窓との照らし合わせが済んでいないものは、そちらを先にする。
        var waiting = _pending.Select(p => Match(p.Dialog, _blocks)).OfType<Block>().ToHashSet();
        foreach (var group in old.GroupBy(s => (s.Line.RootPid, s.Line.RootAt)).ToList())
        {
            // 同じ1回の続きは、まだ新しいものも一緒にする。
            var members = _stops.Where(s => (s.Line.RootPid, s.Line.RootAt) == group.Key).ToList();
            var found = members.Select(m => (m.Line, Block: _blocks.FirstOrDefault(b => SameStop(b, m.Line)))).ToList();
            if (found.Any(f => f.Block != null && waiting.Contains(f.Block))) continue;
            foreach (var m in members) _stops.Remove(m);
            foreach (var f in found.Where(f => f.Block == null))
                ExecutionLogger.Detail(() => $"Watcher: 流れにあるが、Windows の止めた記録が見つからない pid={f.Line.Pid} {f.Line.Chain[0]}");
            Report(found.Where(f => f.Block != null && !_noticed.Contains(f.Block) && !_written.Contains((f.Block.At, f.Block.Target)) &&
                                     !(f.Block.At < _startedAt && _before.Contains((f.Line.RootAt, f.Block.Target))))
                .Select(f => (f.Line, f.Block!)).ToList());
        }
    }

    private void Report(List<(FlowLine Line, Block Block)> stops)
    {
        var person = new List<NoticeLog.Entry>();
        foreach (var group in stops.GroupBy(s => (Of: Irregularity.SourceOf(s.Line, IsAuto(s.Line)), Target: s.Block.Target.ToUpperInvariant())))
        {
            var (line, block) = group.First();
            var (source, caller) = group.Key.Of;
            var windows = line.Rooted ? WindowsAfter(line.RootAt) : new();
            // 開いたアプリが、ほかのプログラムへ渡そうとして止められ、画面を出さずに消えたもの。使う人には、何も起きなかったように見える。
            bool vanished = line.Rooted && !IsAuto(line) && line.RootAt > _startedAt && windows.Count == 0 && !IsAlive(line.RootPid, line.RootAt) &&
                            (source == Irregularity.ByPerson && line.Chain.Count > 1 || source == Irregularity.ByApp && line.Chain.Count == 2);
            if (vanished) source = Irregularity.ByPerson;
            var reason = StopReason.Of(_policy, block.Target, block.IsPackage);
            var entry = new NoticeLog.Entry
            {
                At = block.At, Kind = source == Irregularity.ByPerson && line.Chain.Count > 1 ? NoticeLog.KindApp : NoticeLog.KindBack, Name = reason.Name, Reason = reason.Reason, Fix = reason.Fix,
                Target = block.Target, Source = source, Times = group.Count(), Windows = windows, Vanished = vanished,
                Caller = source == Irregularity.ByApp ? AppNames.Of(caller, apps: _policy.Apps) : string.Empty,
                Decided = reason.Kind != StopKind.AllowedButStopped && _policy.HasDecision(block.Target, Decision.Leave)
            };
            if (RegisteredOf(line) is { } registered) NoteRegistered(entry, registered);
            if (line.Rooted) entry.OpenedAt = line.RootAt;
            if (source == Irregularity.ByPerson) entry.Opened = line.Opened.Length > 0 ? line.Opened : line.Chain.Count > 1 ? line.Chain[^1] : string.Empty;
            entry.Auto = source == Irregularity.ByWindows || source == Irregularity.ByApp && block.At - _signedIn < TimeSpan.FromSeconds(60);
            if (entry.Kind == NoticeLog.KindApp)
            {
                person.Add(entry);
                continue;
            }
            // 裏のものは同じことを何度も繰り返すため、1つにつき、このサインインで10件まで。
            string key = $"{entry.Source}|{entry.Caller}|{entry.Target}";
            if ((_backs[key] = _backs.GetValueOrDefault(key) + 1) > MaxSameBack) continue;
            // 新しく増えた起動項目は、このサインインで1回だけ知らせる。
            entry.Shown = entry.NewItem && !entry.Decided && _shown.Add(KeyOf(entry.Target, entry.WindowTitle));
            Write(entry, entry.Shown ? "新しく増えた起動項目として知らせる" : "一覧にだけ出す");
            if (entry.Shown) _queue.Add(entry);
        }
        if (person.Count == 0) return;
        // 1回の出来事で、知らせの窓は1つ。決めていないものを先に出す。すべて決めてあれば、開いたもの自体は動くため、窓は出さない。
        var main = person.FirstOrDefault(e => !e.Decided);
        foreach (var e in person) e.Also = person.Where(o => o != e).Select(o => o.Name).Distinct().ToList();
        if (main != null)
        {
            string key = KeyOf(main.Target, main.WindowTitle);
            bool showing = _queue.Any(q => KeyOf(q.Target, q.WindowTitle).Equals(key, StringComparison.OrdinalIgnoreCase));
            lock (_open) showing |= _open.Contains(key, StringComparer.OrdinalIgnoreCase);
            main.Shown = !showing;
            _shown.Add(key);
        }
        foreach (var e in person) Write(e, e.Shown ? "知らせる" : e.Decided ? "記録だけ（決めてある）" : "記録だけ（同じ知らせが出ているか、まとめて知らせた）");
        if (main is { Shown: true }) _queue.Add(main);
    }

    private void Write(NoticeLog.Entry entry, string how)
    {
        _written.Add((entry.At, entry.Target));
        NoticeLog.Add(entry);
        ExecutionLogger.Info($"Watcher: 流れから {how} {entry.Name} target={entry.Target} だれのため={entry.Source} 開いたもの={entry.Opened} サインインの登録={entry.SignIn} 使おうとしたアプリ={entry.Caller} 回数={entry.Times} そのあとの画面=[{string.Join(", ", entry.Windows)}] 画面が出ないまま終わった={entry.Vanished}");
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
