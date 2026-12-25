using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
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
    private string? _monitors;
    private string? _drives;
    private DateTime _policyTime;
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
        Write("記録", _sizeOver ? "=== 大きさの上限のため、記録役を終了 ===" : "=== 記録役の終了 ===");
        lock (_writeLock) _file.Dispose();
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
                Write("記録", $"見回りの間隔が空いた ms={gap.ElapsedMilliseconds}", warn: true);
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
                if (w.Hung) Write("窓", $"応答なし {Label(hWnd, w)}", warn: true);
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
            if (w.Hung != old.Hung)
                Write("窓", $"{(w.Hung ? "応答なし" : "応答が戻った")} {Label(hWnd, w)}", warn: w.Hung);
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
        var now = AppObserver.Snapshot(_session).ToDictionary(p => p.Pid);
        if (first)
            Write("プログラム", $"動いている {now.Count} 個 [{string.Join(", ", now.Values.OrderBy(p => p.Pid).Select(p => $"{Path.GetFileName(p.Path)}({p.Pid})"))}]");
        var at = DateTime.Now;
        foreach (var old in _processes.Values)
        {
            if (now.TryGetValue(old.Pid, out var same) && same.Path == old.Path) continue;
            string lived = _startedAt.Remove(old.Pid, out var began) ? $" 動いていた秒={(at - began).TotalSeconds:F1}" : string.Empty;
            Write("プログラム", $"終わった pid={old.Pid} {old.Path}{lived}");
        }
        foreach (var p in now.Values)
        {
            if (first || (_processes.TryGetValue(p.Pid, out var old) && old.Path == p.Path)) continue;
            _startedAt[p.Pid] = at;
            string parent = now.TryGetValue(p.ParentPid, out var q) || _processes.TryGetValue(p.ParentPid, out q)
                ? $"{Path.GetFileName(q.Path)}({p.ParentPid})" : $"({p.ParentPid})";
            Write("プログラム", $"動いた pid={p.Pid} {p.Path} 呼び出し元={parent}");
        }
        _processes = now;
    }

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
        var policy = AdminPolicy.Load();
        Write("DesktopCTL", $"管理者の設定 保存={time:HH:mm:ss.fff} 固定={policy?.StartupFixed} 調査用の許可={policy?.InvestigationMode} " +
                            $"アカウント={policy?.ManagedAccount} 制限={policy?.Restriction?.Status}");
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
        // アプリの異常終了・応答なし（1000〜1002）と、Windows の終了・再起動（1074 ほか）。
        ("Application", $"{Problems} or EventID=1000 or EventID=1001 or EventID=1002"),
        ("System", $"{Problems} or EventID=1074 or EventID=41 or EventID=12 or EventID=13 or EventID=42 or EventID=107 or EventID=6005 or EventID=6006 or EventID=6008"),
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
                        Write("Windows", $"読めなかった{(failed == 9 ? "（10回続いたため、以後は読まない）" : string.Empty)} log={log} {ex.Message}", warn: true);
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
            Write("Windows", $"写す前に、もとの記録の古い分が消えていた log={log}", warn: true);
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
            if (target != null)
            {
                Write("制限", $"{(stopped ? "止めた" : "通した")} {target} id={record.Id} pid={data["TargetProcessId"].FirstOrDefault() ?? "-"}", stopped, at);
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ===== 書く =====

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
                _file.Write(line);
                _file.Flush();
                if (_file.Position > MaxFileBytes) _sizeOver = true;
            }
            catch (IOException) { }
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
