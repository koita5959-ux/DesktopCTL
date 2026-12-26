using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// システムログ記録の記録役（--system-log で起動する、画面を出さないプロセス。入り口は SystemLog）。
/// 見るだけで、ほかのアプリの窓やプロセスは変えない。残すのは変わったときだけ。
/// ・エクスプローラー：ふだんは1分ごと、異変の前後（30秒）と応答しない間は1秒ごと
/// ・文字の入力の中身と、画面の画像は残さない（窓の題名は残る）
/// ・相手のプロセスのハンドルは、読んだらすぐ閉じる（持ち続けると、終わったプロセスが残って見えるため）
/// </summary>
internal sealed class SystemLogRecorder
{
    private const long MaxFileBytes = 500L * 1024 * 1024;
    private const int PollMs = 500;
    private const int UnsettledSeconds = 30;

    private readonly SystemLog.State _state;
    private readonly int _session = Process.GetCurrentProcess().SessionId;
    private readonly object _writeLock = new();
    private readonly FileStream _file;
    private readonly ManualResetEvent _stop = new(false);
    private volatile bool _sizeOver;

    private Dictionary<int, AppObserver.Seen> _processes = new();
    private readonly Dictionary<int, DateTime> _startedAt = new();
    private Dictionary<IntPtr, WindowState> _windows = new();
    private IntPtr _foreground;
    private string? _explorerState;
    private DateTime _explorerUnsettledUntil;
    private DateTime _explorerWrittenAt;
    private const int ExplorerBadSeconds = 5;
    private DateTime? _explorerBadSince;
    private bool _explorerBadWritten;
    private string? _monitors;
    private string? _drives;
    private DateTime _policyTime;
    private AdminPolicy? _policy;
    private Dictionary<string, string>? _settings;
    private readonly Dictionary<string, string> _accounts = new();
    private (ulong Idle, ulong Total) _cpu;
    private Dictionary<string, long> _cursors = new();
    private readonly Dictionary<string, int> _failedLogs = new();

    private sealed class WindowState
    {
        public int Pid;
        public string App = string.Empty;
        public string Class = string.Empty;
        public string Title = string.Empty;
        public string SeenTitle = string.Empty;
        public string Shape = string.Empty;
        public string SeenShape = string.Empty;
        public bool Hung;
    }

    /// <summary>記録役の入口。終わるまで戻らない。</summary>
    public static void Run()
    {
        var state = SystemLog.Current();
        if (state == null || !string.Equals(state.Account, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase))
        {
            // 記録は終わっている（ほかのアカウントから終了したときなど）。残った自動起動を消す。
            if (!SystemLog.IsRequested)
                SystemLog.RemoveAutoStart();
            return;
        }
        using var own = SystemLog.TryOwn();
        if (own == null)
            return;
        // 終了・再起動のとき、ほかのアプリが閉じていく様子まで残せるよう、最後に終わらせてもらう。
        SetProcessShutdownParameters(0x100, 0);
        try
        {
            new SystemLogRecorder(state).RunCore();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SystemLog: 記録役が止まった", ex);
        }
    }

    private SystemLogRecorder(SystemLog.State state)
    {
        _state = state;
        _file = new FileStream(Path.Combine(SystemLog.Directory, Path.GetFileName(state.FileName)),
            FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        if (_file.Position == 0)
            _file.Write(Encoding.UTF8.Preamble);
    }

    private void RunCore()
    {
        Write("記録", $"=== 記録役の開始 version={typeof(Program).Assembly.GetName().Version} account={_state.Account} session={_session} " +
                      $"記録の開始={_state.StartedAt:yyyy-MM-dd HH:mm:ss} os={Environment.OSVersion.Version} " +
                      $"PCの起動={DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64):yyyy-MM-dd HH:mm:ss} ===");
        WriteSignInGap();
        LoadCursors();

        using var context = new ApplicationContext();
        using var watcher = new SessionWatcher(this);
        // 変わったことの知らせ。どれも書くだけで、何も変えない。
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionEnding += OnSessionEnding;
        var poll = new Thread(() =>
        {
            try { PollLoop(); }
            catch (Exception ex) { ExecutionLogger.Error("SystemLog: 監視が止まった", ex); }
            finally { context.ExitThread(); }
        }) { IsBackground = true };
        poll.Start();
        // Windows の記録は読むのに時間がかかることがあるため、窓やエクスプローラーの監視と分ける。
        var events = new Thread(EventLoop) { IsBackground = true };
        events.Start();
        Application.Run(context);

        _stop.Set();
        events.Join(5000);
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.SessionEnding -= OnSessionEnding;
        if (_sizeOver)
            Irregular("記録", "記録が大きさの上限に届いた", $"{MaxFileBytes / 1048576}MBまで", "超えた", "記録役を終える（ここから先は残らない）");
        Write("記録", _sizeOver ? "=== 大きさの上限のため、記録役を終了 ===" : "=== 記録役の終了 ===");
        lock (_writeLock) _file.Dispose();
    }

    /// <summary>サインインから記録役が動き出すまでの、残っていない時間の長さ。</summary>
    private void WriteSignInGap()
    {
        var signedIn = SignInTime(_session);
        Write("記録", signedIn == null ? "サインインの時刻は読めない"
            : $"サインイン={signedIn:yyyy-MM-dd HH:mm:ss.fff} 記録役が動き出すまでの秒={(DateTime.Now - signedIn.Value).TotalSeconds:F1}（この間の窓とエクスプローラーの様子は残っていない）");
    }

    private void OnSessionSwitch(object? s, SessionSwitchEventArgs e) => Write("サインイン", $"切り替わり {e.Reason}");
    private void OnPowerModeChanged(object? s, PowerModeChangedEventArgs e) => Write("電源", $"{e.Mode}");
    private void OnDisplaySettingsChanged(object? s, EventArgs e) => Write("モニター", "画面の設定が変わった知らせ");
    private void OnSessionEnding(object? s, SessionEndingEventArgs e) => Write("終了", $"Windows の終了・サインアウトの知らせ reason={e.Reason}");

    // ===== 見て回る =====

    private void PollLoop()
    {
        int round = 0;
        var gap = Stopwatch.StartNew();
        while (!_stop.WaitOne(0))
        {
            if (!SystemLog.IsRequested || _sizeOver)
                return;
            // 自分の見回りが大きく遅れたら、PC全体が固まっていた手がかりになる。
            if (round > 0 && gap.ElapsedMilliseconds > PollMs + 2500)
                Irregular("記録", "見回りの間隔が空いた", $"約{PollMs}ms", $"ms={gap.ElapsedMilliseconds}", "そのまま続ける（この間の様子は残っていない）");
            gap.Restart();

            // エクスプローラーを最初に見る（ほかの読み取りの遅れを受けないように）。
            Guard("エクスプローラー", PollExplorer);
            Guard("窓", () => PollWindows(first: round == 0));
            Guard("プログラム", () => PollProcesses(first: round == 0));
            if (round % 4 == 0)
            {
                Guard("モニター", PollMonitors);
                Guard("DesktopCTL", PollPolicy);
            }
            // 固定で書いた設定が、いつ変わったか（1秒ごと。変わったときだけ書く）。
            if (round % 2 == 0)
                Guard("設定", PollSettings);
            if (round % 10 == 0)
                Guard("ドライブ", PollDrives);
            if (round % 120 == 0)
                Guard("PC", WriteResources);
            round++;
            _stop.WaitOne(PollMs);
        }
    }

    private readonly Dictionary<string, string> _lastErrors = new();

    private void Guard(string category, Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            // 同じ失敗を繰り返し書かない。
            if (_lastErrors.TryGetValue(category, out var last) && last == ex.Message) return;
            _lastErrors[category] = ex.Message;
            Write(category, $"読めなかった {ex.GetType().Name}: {ex.Message}", warn: true);
        }
    }

    private void PollExplorer()
    {
        IntPtr tray = FindWindow("Shell_TrayWnd", null);
        IntPtr desktop = FindWindow("Progman", null);
        string trayReply = Reply(tray), desktopReply = Reply(desktop);
        var pids = new List<int>();
        var details = new List<string>();
        var now = DateTime.Now;
        foreach (var p in Process.GetProcessesByName("explorer"))
        {
            using (p)
            {
                try { if (p.SessionId != _session) continue; }
                catch { continue; }
                pids.Add(p.Id);
                details.Add(ExplorerDetail(p));
            }
        }
        pids.Sort();
        int secondary = CountWindows("Shell_SecondaryTrayWnd");
        string state = $"pids=[{string.Join(",", pids)}] タスクバー={Hex(tray)}(pid={PidOf(tray)}) {trayReply} ほかのモニター={secondary} デスクトップ={desktopReply}";
        bool bad = trayReply != "応答あり" || desktopReply != "応答あり" || pids.Count == 0;
        if (state != _explorerState)
        {
            Write("エクスプローラー", (_explorerState == null ? "はじめの状態 " : "変わった ") + state, warn: bad);
            _explorerState = state;
            _explorerUnsettledUntil = now.AddSeconds(UnsettledSeconds);
            _explorerWrittenAt = DateTime.MinValue;
        }
        // 起動しなおしで短く消えるのはふつうなので、続いたときだけ印を付ける。戻ったら、かかった長さを残す。
        if (bad)
        {
            _explorerBadSince ??= now;
            if (!_explorerBadWritten && (now - _explorerBadSince.Value).TotalSeconds >= ExplorerBadSeconds)
            {
                _explorerBadWritten = true;
                Irregular("エクスプローラー", "タスクバーかデスクトップが戻らない", $"{ExplorerBadSeconds}秒以内に戻る",
                    $"{_explorerBadSince:HH:mm:ss.fff} から続いている {state}", "見るだけ（戻ったら長さを書く）");
            }
        }
        else if (_explorerBadSince is { } since)
        {
            if (_explorerBadWritten)
                Irregular("エクスプローラー", "タスクバーとデスクトップが戻った", $"{ExplorerBadSeconds}秒以内に戻る",
                    $"{(now - since).TotalSeconds:F1}秒かかった（{since:HH:mm:ss.fff} から）", "なし");
            _explorerBadSince = null;
            _explorerBadWritten = false;
        }
        bool unsettled = bad || now < _explorerUnsettledUntil;
        if ((now - _explorerWrittenAt).TotalMilliseconds >= (unsettled ? 950 : 60000))
        {
            _explorerWrittenAt = now;
            Write("エクスプローラー", $"状態 {trayReply} {string.Join(" / ", details)}");
        }
    }

    /// <summary>スレッドの残り方と使っている量。終わりかけで残ったエクスプローラーは、スレッドの数と待ちの理由で見分ける。</summary>
    private static string ExplorerDetail(Process p)
    {
        var sb = new StringBuilder($"pid={p.Id}");
        try
        {
            var threads = p.Threads.Cast<ProcessThread>().ToList();
            var waits = new Dictionary<string, int>();
            foreach (var t in threads)
            {
                string key;
                try { key = t.ThreadState == System.Diagnostics.ThreadState.Wait ? t.WaitReason.ToString() : t.ThreadState.ToString(); }
                catch { key = "?"; }
                waits[key] = waits.GetValueOrDefault(key) + 1;
            }
            sb.Append($" スレッド={threads.Count}({string.Join(",", waits.OrderByDescending(w => w.Value).Select(w => $"{w.Key}:{w.Value}"))})");
            sb.Append($" ハンドル={p.HandleCount} メモリMB={p.WorkingSet64 / 1048576}/{p.PrivateMemorySize64 / 1048576}");
            IntPtr h = OpenProcess(0x0400 /* PROCESS_QUERY_INFORMATION */, false, (uint)p.Id);
            if (h != IntPtr.Zero)
            {
                try
                {
                    sb.Append($" GDI={GetGuiResources(h, 0)} USER={GetGuiResources(h, 1)}");
                    if (GetProcessTimes(h, out _, out long exit, out long kernel, out long user))
                    {
                        sb.Append($" CPU秒={(kernel + user) / 1e7:F1}");
                        if (exit != 0) sb.Append(" 終了済み");
                    }
                }
                finally { CloseHandle(h); }
            }
        }
        catch (Exception ex) { sb.Append(" 読めない:" + ex.Message); }
        return sb.ToString();
    }

    private static string Reply(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero)
            return "なし";
        return SendMessageTimeout(hWnd, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0x0002 /* SMTO_ABORTIFHUNG */, 500, out _) != IntPtr.Zero
            ? "応答あり" : "応答なし";
    }

    private void PollWindows(bool first)
    {
        var now = new Dictionary<IntPtr, WindowState>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd))
                return true;
            // 別の仮想デスクトップや、裏で待っているストアアプリの窓は、見えていないものとして扱う。
            if (NativeMethods.DwmGetWindowAttribute(hWnd, 14 /* DWMWA_CLOAKED */, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            var text = new StringBuilder(512);
            NativeMethods.GetWindowText(hWnd, text, text.Capacity);
            var cls = new StringBuilder(256);
            NativeMethods.GetClassName(hWnd, cls, cls.Capacity);
            string className = cls.ToString();
            if (text.Length == 0 && className is not ("#32770" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"))
                return true;
            string shape = "?";
            if (NativeMethods.GetWindowRect(hWnd, out var r))
                shape = NativeMethods.IsIconic(hWnd) ? "最小化"
                    : (IsZoomed(hWnd) ? "最大化 " : string.Empty) + $"{r.Left},{r.Top} {r.Right - r.Left}x{r.Bottom - r.Top}";
            now[hWnd] = new WindowState
            {
                Pid = PidOf(hWnd), Class = className, SeenTitle = OneLine(text.ToString(), 200), SeenShape = shape,
                Hung = NativeMethods.IsHungAppWindow(hWnd)
            };
            return true;
        }, IntPtr.Zero);

        foreach (var (hWnd, w) in now)
        {
            if (!_windows.TryGetValue(hWnd, out var old) || old.Pid != w.Pid)
            {
                w.App = NameOf(w.Pid);
                w.Title = w.SeenTitle;
                w.Shape = w.SeenShape;
                Write("窓", $"{(first ? "開いている" : "開いた")} {Label(hWnd, w)} class={w.Class} 位置={w.Shape}" +
                           (GetWindow(hWnd, 4 /* GW_OWNER */) is var owner && owner != IntPtr.Zero ? $" 親の窓={Hex(owner)}" : string.Empty));
                if (w.Hung) Irregular("窓", "応答なし", "応答する", Label(hWnd, w), "見るだけ");
                continue;
            }
            w.App = old.App;
            // 読み込み中の題名や、動かしている途中の位置は書かず、2回続けて同じになってから書く。
            w.Title = old.Title;
            w.Shape = old.Shape;
            if (w.SeenTitle == old.SeenTitle && w.SeenTitle != old.Title)
            {
                w.Title = w.SeenTitle;
                Write("窓", $"題名が変わった {Label(hWnd, w)} 前=「{old.Title}」");
            }
            if (w.SeenShape == old.SeenShape && w.SeenShape != old.Shape)
            {
                w.Shape = w.SeenShape;
                Write("窓", $"位置が変わった {Label(hWnd, w)} {old.Shape} → {w.Shape}");
            }
            if (w.Hung && !old.Hung)
                Irregular("窓", "応答なし", "応答する", Label(hWnd, w), "見るだけ");
            else if (!w.Hung && old.Hung)
                Write("窓", $"応答が戻った {Label(hWnd, w)}");
        }
        foreach (var (hWnd, old) in _windows)
            if (!now.TryGetValue(hWnd, out var w) || w.Pid != old.Pid)
                Write("窓", $"閉じた・隠れた {Label(hWnd, old)}");
        _windows = now;

        IntPtr front = NativeMethods.GetForegroundWindow();
        if (front != _foreground)
        {
            _foreground = front;
            Write("窓", front == IntPtr.Zero ? "前面の窓なし"
                : "前面 " + (now.TryGetValue(front, out var w) ? Label(front, w) : $"{Hex(front)} {NameOf(PidOf(front))}"));
        }
    }

    private static string Label(IntPtr hWnd, WindowState w) => $"{Hex(hWnd)} {w.App}({w.Pid})「{w.Title}」";

    private void PollProcesses(bool first)
    {
        var now = AppObserver.Snapshot(_session, includeUnreadable: true).ToDictionary(p => p.Pid);
        // 始まりかけ・終わりかけの間だけ場所を読めないことがある。同じプログラムなら、読めていたほうを使い続ける。
        foreach (var (pid, old) in _processes)
            if (old.PathKnown && now.TryGetValue(pid, out var p) && !p.PathKnown && SameProgram(old, p))
                now[pid] = old;
        if (first)
        {
            // 記録役より先に動いていたものは、始まった順に、その時刻を添える（起動直後の順番を追うため）。
            var began = now.Values.Select(p => (Program: p, At: AppObserver.StartTimeOf(p.Pid))).OrderBy(x => x.At ?? DateTime.MinValue);
            Write("プログラム", $"動いている {now.Count} 個（始まった順） [{string.Join(", ", began.Select(x =>
                $"{Path.GetFileName(x.Program.Path)}({x.Program.Pid}) {x.At?.ToString("MM-dd HH:mm:ss.fff") ?? "始まりは読めない"}"))}]");
        }
        var at = DateTime.Now;
        foreach (var old in _processes.Values)
        {
            if (now.TryGetValue(old.Pid, out var same) && SameProgram(old, same)) continue;
            string lived = _startedAt.Remove(old.Pid, out var began) ? $" 動いていた秒={(at - began).TotalSeconds:F1}" : string.Empty;
            Write("プログラム", $"終わった pid={old.Pid} {old.Path}{lived}");
        }
        foreach (var p in now.Values)
        {
            if (first || (_processes.TryGetValue(p.Pid, out var old) && SameProgram(old, p))) continue;
            var began = AppObserver.StartTimeOf(p.Pid);
            _startedAt[p.Pid] = began ?? at;
            string parent = now.TryGetValue(p.ParentPid, out var q) || _processes.TryGetValue(p.ParentPid, out q)
                ? $"{Path.GetFileName(q.Path)}({p.ParentPid})" : $"({p.ParentPid})";
            Write("プログラム", $"動いた pid={p.Pid} {p.Path} 呼び出し元={parent} 始まり={began?.ToString("HH:mm:ss.fff") ?? "読めない"}");
        }
        _processes = now;
    }

    /// <summary>同じ番号のものが、同じプログラムか。場所を読めないときは名前で比べる。</summary>
    private static bool SameProgram(AppObserver.Seen a, AppObserver.Seen b) =>
        a.PathKnown == b.PathKnown ? a.Path == b.Path
            : string.Equals(NameOnly(a), NameOnly(b), StringComparison.OrdinalIgnoreCase);

    private static string NameOnly(AppObserver.Seen p) => Path.GetFileNameWithoutExtension(p.Path);

    private void PollMonitors()
    {
        string now = DisplayRecovery.Snapshot();
        if (now == _monitors) return;
        Write("モニター", (_monitors == null ? "はじめの状態 " : "変わった ") + now, warn: _monitors != null);
        _monitors = now;
    }

    private void PollDrives()
    {
        string now = string.Join(" ", Environment.GetLogicalDrives());
        if (now == _drives) return;
        Write("ドライブ", (_drives == null ? "はじめの状態 " : "変わった ") + now);
        _drives = now;
    }

    /// <summary>固定・解除・調査用の許可の切り替えが、いつ保存されたか。</summary>
    private void PollPolicy()
    {
        var time = File.Exists(AdminPolicy.PolicyPath) ? File.GetLastWriteTime(AdminPolicy.PolicyPath) : DateTime.MinValue;
        if (time == _policyTime) return;
        _policyTime = time;
        var policy = _policy = AdminPolicy.Load();
        Write("DesktopCTL", $"管理者の設定 保存={time:HH:mm:ss.fff} 固定={policy?.StartupFixed} 調査用の許可={policy?.InvestigationMode} " +
                            $"アカウント={policy?.ManagedAccount} 制限={policy?.Restriction?.Status}");
    }

    /// <summary>
    /// 固定で書いた設定の今の値を見張る（SettingsCheck）。だれが変えたかは分からないため、変わった時刻と
    /// 「プログラム」の行を突き合わせる。あるべき値と合っているかは、アプリのログの「照合:」で見る。
    /// </summary>
    private void PollSettings()
    {
        var now = SettingsCheck.ReadNow(_policy);
        foreach (var (name, value) in now)
        {
            if (_settings == null)
                Write("設定", $"はじめの状態 {name}={value}");
            else if (!_settings.TryGetValue(name, out var old) || old != value)
                Write("設定", $"変わった {name} 前={old ?? "-"} 今={value}");
        }
        _settings = now;
    }

    private void WriteResources()
    {
        var memory = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        GlobalMemoryStatusEx(ref memory);
        string cpu = "-";
        if (GetSystemTimes(out long idle, out long kernel, out long user))
        {
            // kernel には idle が含まれる。
            var now = (Idle: (ulong)idle, Total: (ulong)(kernel + user));
            if (_cpu.Total != 0 && now.Total > _cpu.Total)
                cpu = $"{100.0 * (1 - (double)(now.Idle - _cpu.Idle) / (now.Total - _cpu.Total)):F0}%";
            _cpu = now;
        }
        var system = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        Write("PC", $"CPU={cpu} メモリ={memory.dwMemoryLoad}% 空きMB={memory.ullAvailPhys / 1048576} Cの空きGB={system.AvailableFreeSpace / 1073741824}");
    }

    // ===== Windows の記録を写す =====

    private const string Problems = "Level=1 or Level=2 or Level=3";

    /// <summary>写す記録と、その中で選ぶもの。どれも標準ユーザーで読める（2026-12-25 標準_A で確認）。</summary>
    private static readonly (string Log, string Filter)[] EventLogs =
    {
        // 何が動き、何が止められたか。もとの記録は約1MBで、短い時間で古いものから消える。
        ("Microsoft-Windows-AppLocker/EXE and DLL", string.Empty),
        ("Microsoft-Windows-AppLocker/Packaged app-Execution", string.Empty),
        // エクスプローラーの立ち上がりの工程。
        ("Microsoft-Windows-Shell-Core/Operational", string.Empty),
        ("Microsoft-Windows-Winlogon/Operational", string.Empty),
        ("Microsoft-Windows-User Profile Service/Operational", string.Empty),
        // アプリの異常終了・応答なし（1000〜1002）と、Windows の終了・再起動（1074 ほか）、サービスの起動方法の変更（7040）。
        ("Application", $"{Problems} or EventID=1000 or EventID=1001 or EventID=1002"),
        ("System", $"{Problems} or EventID=1074 or EventID=41 or EventID=12 or EventID=13 or EventID=42 or EventID=107 or EventID=6005 or EventID=6006 or EventID=6008 or EventID=7040"),
        ("Microsoft-Windows-AppModel-Runtime/Admin", Problems),
        ("Microsoft-Windows-AppXDeploymentServer/Operational", Problems)
    };

    private void EventLoop()
    {
        do
        {
            foreach (var (log, filter) in EventLogs)
            {
                int failed = _failedLogs.GetValueOrDefault(log);
                if (failed >= 10) continue;
                try
                {
                    CopyEvents(log, filter);
                    _failedLogs.Remove(log);
                }
                catch (Exception ex)
                {
                    // 一時的な失敗かもしれないので、続けて10回失敗するまでは読みなおす。
                    _failedLogs[log] = failed + 1;
                    if (failed is 0 or 9)
                        Irregular("Windows", $"Windows の記録を読めなかった log={log}", "読める", ex.Message,
                            failed == 9 ? "10回続いたため、以後は読まない" : "次の回にまた読む");
                }
            }
            SaveCursors();
        } while (!_stop.WaitOne(3000));
    }

    private void CopyEvents(string log, string filter)
    {
        long newest = EdgeRecordId(log, newest: true);
        if (!_cursors.TryGetValue(log, out long last))
        {
            // 新しい記録は、始めたときから。
            _cursors[log] = newest;
            return;
        }
        if (newest == last) return;
        if (newest < last)
        {
            Write("Windows", $"もとの記録が消されて、番号が最初に戻った log={log}", warn: true);
            last = 0;
        }
        else if (EdgeRecordId(log, newest: false) > last + 1)
        {
            Irregular("Windows", $"写す前に、もとの記録の古い分が消えていた log={log}", "すべて写せる", "一部が抜けた", "残っている分から写す");
        }

        string select = $"EventRecordID>{last}" + (filter.Length > 0 ? $" and ({filter})" : string.Empty);
        using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, $"*[System[{select}]]"));
        while (reader.ReadEvent() is { } record)
        {
            using (record)
            {
                if (record.RecordId is { } id && id > last)
                    last = id;
                WriteEvent(log, record);
                _cursors[log] = last;
            }
        }
        _cursors[log] = Math.Max(last, newest);
    }

    private static long EdgeRecordId(string log, bool newest)
    {
        using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName) { ReverseDirection = newest });
        using var record = reader.ReadEvent();
        return record?.RecordId ?? 0;
    }

    private void WriteEvent(string log, EventRecord record)
    {
        // 突き合わせのため、写した時刻ではなく、起きた時刻で書く。
        var at = record.TimeCreated ?? DateTime.Now;
        if (log.StartsWith("Microsoft-Windows-AppLocker/", StringComparison.Ordinal))
        {
            var data = XDocument.Parse(record.ToXml()).Descendants().ToLookup(e => e.Name.LocalName, e => e.Value);
            string? target = data["Package"].FirstOrDefault() ?? data["FullFilePath"].FirstOrDefault(s => s.Length > 0) ?? data["FilePath"].FirstOrDefault();
            bool stopped = record.Id is 8004 or 8007 or 8022 or 8025;
            // 記録だけのモードで、止まるはずだったもの（実際には動いている）。
            bool wouldStop = record.Id is 8003 or 8006 or 8021 or 8024;
            if (target != null)
            {
                // どの行で通したか・止めたか。許可と禁止を見直すときの元になる。
                string? rule = data["RuleName"].FirstOrDefault();
                Write("制限", $"{(stopped ? "止めた" : wouldStop ? "止まるはず（記録だけのモード）" : "通した")} {target} id={record.Id} " +
                              $"pid={data["TargetProcessId"].FirstOrDefault() ?? "-"} だれ={AccountOf(data["TargetUser"].FirstOrDefault())} " +
                              $"ルール={(string.IsNullOrWhiteSpace(rule) || rule == "-" ? "なし（どの許可にも当たらない）" : rule)}", stopped || wouldStop, at);
                return;
            }
        }
        string? text = null;
        try { text = record.FormatDescription(); }
        catch { }
        if (string.IsNullOrWhiteSpace(text))
            text = "値=[" + string.Join(", ", record.Properties.Select(p => p.Value?.ToString())) + "]";
        string name = log.StartsWith("Microsoft-Windows-", StringComparison.Ordinal) ? log["Microsoft-Windows-".Length..] : $"{log}/{record.ProviderName}";
        Write("Windows", $"{name} id={record.Id} {OneLine(text, 500)}", record.Level is 1 or 2 or 3, at);
    }

    /// <summary>識別子（SID）をアカウントの名前にする。分からなければ識別子のまま。</summary>
    private string AccountOf(string? sid)
    {
        if (string.IsNullOrEmpty(sid)) return "-";
        if (_accounts.TryGetValue(sid, out var known)) return known;
        string name = sid;
        try { name = Path.GetFileName(new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value); }
        catch (Exception ex) when (ex is IdentityNotMappedException or ArgumentException or SystemException) { }
        return _accounts[sid] = name;
    }

    private void LoadCursors()
    {
        try
        {
            if (File.Exists(SystemLog.CursorPath))
                _cursors = JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(SystemLog.CursorPath)) ?? new();
        }
        catch (Exception ex)
        {
            Write("Windows", $"前に読み終わった位置が分からないため、今から写す {ex.Message}", warn: true);
        }
    }

    private void SaveCursors()
    {
        try
        {
            string temp = SystemLog.CursorPath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_cursors));
            File.Move(temp, SystemLog.CursorPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 3秒ごとに試すため、続いている間は1回だけ書く。
            if (!_cursorSaveFailed)
                Irregular("Windows", "どこまで写したかを保存できない", "保存できる", ex.Message, "次の回にまた試す（この間に記録役が止まると、写しが重なることがある）");
            _cursorSaveFailed = true;
            return;
        }
        if (_cursorSaveFailed)
            Write("Windows", "どこまで写したかを、また保存できた");
        _cursorSaveFailed = false;
    }

    private bool _cursorSaveFailed;

    // ===== 書く =====

    /// <summary>想定と違う動き。アプリのログと共通の印「イレギュラー:」を付ける（ExecutionLogger.Irregular）。</summary>
    private void Irregular(string category, string what, string expected, string actual, string handled) =>
        Write(category, ExecutionLogger.IrregularText(what, expected, actual, handled), warn: true);

    // すぐに書けなかった行（_writeLock の中で使う）。
    private int _lostLines;
    private DateTime _lostFrom;
    private string _lostReason = string.Empty;

    /// <summary>アプリのログ（ExecutionLogger）と同じ書式の1行。電源が切れても残るよう、そのつど書き出す。</summary>
    private void Write(string category, string message, bool warn = false, DateTime? at = null)
    {
        byte[] line = Encoding.UTF8.GetBytes(
            $"[{at ?? DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{(warn ? "WARN" : "INFO")}][P{Environment.ProcessId}][システム][{category}] {message}{Environment.NewLine}");
        lock (_writeLock)
        {
            try
            {
                if (!_file.CanWrite) return;
                if (_lostLines > 0)
                    _file.Write(Encoding.UTF8.GetBytes(
                        $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [WARN][P{Environment.ProcessId}][システム][記録] " +
                        ExecutionLogger.IrregularText("記録の行を書けなかった", "すべて書ける",
                            $"{_lostLines}行（{_lostFrom:HH:mm:ss.fff} から。{_lostReason}）", "この行から続ける（書けなかった行は失われた可能性がある）") +
                        Environment.NewLine));
                _file.Write(line);
                _file.Flush();
                _lostLines = 0;
                if (_file.Position > MaxFileBytes) _sizeOver = true;
            }
            catch (IOException ex)
            {
                if (_lostLines++ == 0)
                {
                    _lostFrom = DateTime.Now;
                    _lostReason = ex.Message;
                }
            }
        }
    }

    private static string OneLine(string text, int max)
    {
        text = text.Replace("\r", string.Empty).Replace('\n', ' ').Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    private static string Hex(IntPtr hWnd) => $"0x{hWnd.ToInt64():X}";

    private static int PidOf(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return 0;
        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
        return (int)pid;
    }

    private string NameOf(int pid) =>
        Path.GetFileNameWithoutExtension(_processes.TryGetValue(pid, out var p) ? p.Path : AppObserver.PathOf(pid)) ?? "?";

    private static int CountWindows(string className)
    {
        int count = 0;
        IntPtr at = IntPtr.Zero;
        while ((at = FindWindowEx(IntPtr.Zero, at, className, null)) != IntPtr.Zero && count < 20)
            count++;
        return count;
    }

    /// <summary>
    /// 終了・サインアウトの知らせを受けるための、見えない窓。止めずに、すぐ「よい」と返す。
    /// 記録役は最後に終わる順番にしてあるため、ここに来るまでに、ほかのアプリが閉じる様子が残っている。
    /// </summary>
    private sealed class SessionWatcher : NativeWindow, IDisposable
    {
        private readonly SystemLogRecorder _owner;

        public SessionWatcher(SystemLogRecorder owner)
        {
            _owner = owner;
            CreateHandle(new CreateParams());
        }

        protected override void WndProc(ref Message m)
        {
            switch (m.Msg)
            {
                case 0x0011: // WM_QUERYENDSESSION
                    _owner.Write("終了", $"終了してよいかの問い合わせ 種類=0x{m.LParam.ToInt64():X}");
                    m.Result = new IntPtr(1);
                    return;
                case 0x0016: // WM_ENDSESSION
                    _owner.Write("終了", m.WParam != IntPtr.Zero ? "=== Windows が終了するため、記録役も終わる ===" : "終了は取りやめになった");
                    m.Result = IntPtr.Zero;
                    return;
            }
            base.WndProc(ref m);
        }

        public void Dispose() => DestroyHandle();
    }

    /// <summary>このサインインの時刻（読めなければ null）。</summary>
    private static DateTime? SignInTime(int session)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, session, 24 /* WTSSessionInfo */, out var buffer, out int bytes))
            return null;
        try
        {
            if (bytes < Marshal.SizeOf<WTSINFO>()) return null;
            long at = Marshal.PtrToStructure<WTSINFO>(buffer).LogonTime;
            return at > 0 ? DateTime.FromFileTime(at) : null;
        }
        finally { WTSFreeMemory(buffer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WTSINFO
    {
        public int State, SessionId, IncomingBytes, OutgoingBytes, IncomingFrames, OutgoingFrames, IncomingCompressedBytes, OutgoingCompressedBytes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string WinStationName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 17)] public string Domain;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 21)] public string UserName;
        public long ConnectTime, DisconnectTime, LastInputTime, LogonTime, CurrentTime;
    }

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX status);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll")] private static extern bool SetProcessShutdownParameters(uint level, uint flags);
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr process, uint flags);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindow(string className, string? windowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? windowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
