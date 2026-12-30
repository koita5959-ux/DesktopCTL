using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// システムログ記録の、管理者の権限で動く記録役（2026-12-27利用者合意。入り口と終わりどきは SystemLog と同じ印）。
/// 利用者の権限の記録役（SystemLogRecorder）では読めないもの（一瞬で終わるプログラム、指示の内容、終わり方、だれが止めたか、
/// ほかのアカウントの分、ネットワークの詳しい記録）を、PCの起動のときから残す。見るだけで、何も変えない。
/// ・本体と記録の置き場所は C:\Program Files\DesktopCTL。C:\MyApps は利用者が書きかえられるため、管理者の権限では
///   そこにあるものを動かさず、そこへ書かない。いつもの置き場所（data\system_log）へは、利用者の権限の側が写す
/// ・タスク（PCの起動のとき＋だれかの記録を始めたとき）で動く。記録中の印がなければ、すぐ終わる
/// ・PC全体で1本。だれかの印がある間は、ほかの人が始めても終えても、同じファイルへ続ける（2026-12-29利用者合意）
/// ・指示の内容は、パスワードにあたる部分を伏せてから書く（CommandLineMask）
/// </summary>
internal sealed class AdminRecorder
{
    public const string Argument = "--admin-recorder";
    public const string InstallArgument = "--install-recorder";
    private const string TaskName = "DesktopCTL Recorder";
    private const string ExeName = "DesktopCTLRecorder.exe";
    private const long MaxFileBytes = 500L * 1024 * 1024;

    public static string Home => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DesktopCTL");
    private static string LogHome => Path.Combine(Home, "log");
    private static string InstalledExe => Path.Combine(Home, ExeName);

    /// <summary>いま動いているのが、C:\Program Files に置いた記録役の本体か（画面は開かせない）。</summary>
    public static bool IsInstalledCopy =>
        string.Equals(Path.GetDirectoryName(Environment.ProcessPath), Home, StringComparison.OrdinalIgnoreCase);

    // ===== 利用者の権限の側から使うもの =====

    public static bool IsRunning()
    {
        try { return IsTaskRunning(TaskName); }
        catch (Exception) { return false; }
    }

    internal static bool IsTaskRunning(string task) => (int)Scheduler().GetFolder("\\").GetTask(task).State == 4;

    internal static void RunTask(string task) => Scheduler().GetFolder("\\").GetTask(task).Run(null);

    /// <summary>動かす。管理者の許可は要らない（だれでも動かせるようにタスクを登録してある。中身は変えられない）。</summary>
    public static bool Launch()
    {
        if (IsRunning()) return true;
        try
        {
            RunTask(TaskName);
            ExecutionLogger.Info("AdminRecorder: 管理者の権限の記録役を起動");
            return true;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Irregular("システムログ記録 管理者の権限の記録役を起動できない", "起動できる", ex.Message,
                "利用者の権限の記録役だけで続ける（一瞬で終わるプログラムなどが残らない）");
            return false;
        }
    }

    private static string? _lastCopyError;

    /// <summary>C:\Program Files の記録の、まだ写していない続きを、いつもの置き場所へ写す。</summary>
    public static void CopyLogs()
    {
        try
        {
            if (!System.IO.Directory.Exists(LogHome)) return;
            foreach (var source in new DirectoryInfo(LogHome).GetFiles("system_*_admin.log"))
            {
                using var from = new FileStream(source.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var to = new FileStream(Path.Combine(SystemLog.Directory, source.Name), FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
                if (to.Length >= from.Length) continue;
                from.Position = to.Position = to.Length;
                from.CopyTo(to);
            }
            _lastCopyError = null;
        }
        // 切り替えで2人がサインインしていると、もう1人の側が写している最中のことがある。次の回に続きを写せばよい。
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020)) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 数秒ごとに試すため、続いている間は1回だけ書く。
            if (_lastCopyError != ex.Message)
                ExecutionLogger.Irregular("システムログ記録 管理者の権限の記録を写せない", "写せる", ex.Message, "次の回にまた写す（元は C:\\Program Files\\DesktopCTL\\log に残る）");
            _lastCopyError = ex.Message;
        }
    }

    // ===== 登録と片付け（管理者の権限で、インストーラーから） =====

    private static dynamic Scheduler()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        return service;
    }

    /// <summary>引数：--install-recorder &lt;インストール先&gt;。C:\Program Files に置いた本体から呼ぶ。</summary>
    public static int RunInstall(string[] args)
    {
        string appDir = Path.TrimEndingDirectorySeparator(args[2].Trim('"'));
        InstallerCleanup.AttachLog(new List<string> { appDir });
        try
        {
            if (!IsInstalledCopy)
                throw new InvalidOperationException($"置き場所が違う {Environment.ProcessPath}");
            RegisterTask(TaskName, "DesktopCTL のシステムログ記録。記録していないときは、すぐ終わります。", InstalledExe, $"{Argument} \"{appDir}\"");
            FlowRecorder.Register(InstalledExe, appDir);
            ExecutionLogger.Info($"AdminRecorder: 登録した exe={InstalledExe} app={appDir}");
            // 記録中に更新したときは、そのまま続ける。
            if (SystemLog.AnyRequested(StateDirectoryOf(appDir))) Launch();
            return 0;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AdminRecorder: 登録できなかった", ex);
            return 1;
        }
    }

    internal static void RegisterTask(string task, string about, string exe, string arguments)
    {
        static string X(string s) => System.Security.SecurityElement.Escape(s);
        string xml = $"""
            <Task version="1.3" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>{X(about)}</Description></RegistrationInfo>
              <Triggers><BootTrigger><Enabled>true</Enabled></BootTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>6</Priority>
                <RestartOnFailure><Interval>PT1M</Interval><Count>3</Count></RestartOnFailure>
              </Settings>
              <Actions Context="Author"><Exec><Command>{X(exe)}</Command><Arguments>{X(arguments)}</Arguments></Exec></Actions>
            </Task>
            """;
        // 管理者と Windows は全部、サインインしている人は「見る・動かす」だけ。
        Scheduler().GetFolder("\\").RegisterTask(task, xml, 6 /* 作るか置きかえる */, "SYSTEM", null, 5 /* Windows 自身 */,
            "D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)");
    }

    internal static bool DeleteTask(string task)
    {
        var folder = Scheduler().GetFolder("\\");
        try { folder.GetTask(task); }
        catch (Exception ex) when (ex is FileNotFoundException or COMException) { return false; }
        folder.DeleteTask(task, 0);
        return true;
    }

    /// <summary>登録・動いている本体・記録を消す（初期化とアンインストール）。</summary>
    public static string Remove()
    {
        bool found = System.IO.Directory.Exists(LogHome) | DeleteTask(TaskName) | FlowRecorder.RemoveTask();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(ExeName)))
            using (p)
            {
                p.Kill();
                p.WaitForExit(5000);
                found = true;
            }
        ProcessTrace.StopSessions();
        found |= FlowRecorder.RemoveFiles();
        if (System.IO.Directory.Exists(LogHome))
            System.IO.Directory.Delete(LogHome, recursive: true);
        return found ? "登録と記録を消しました。" : "登録はありません。";
    }

    // ===== 記録役 =====

    private static string StateDirectoryOf(string appDir) => Path.Combine(appDir, "data", "system_log");

    /// <summary>引数：--admin-recorder &lt;インストール先&gt;。終わるまで戻らない。</summary>
    public static int Run(string[] args)
    {
        // 印は利用者も書ける場所にあるため、あるかどうかと始めた時刻だけを見る（ファイル名や場所は、印の中身から作らない）。
        string stateDirectory = StateDirectoryOf(args[2].Trim('"'));
        return SystemLog.AnyRequested(stateDirectory) ? Record(stateDirectory, LogHome) : 0;
    }

    internal static int Record(string stateDirectory, string logHome)
    {
        System.IO.Directory.CreateDirectory(logHome);
        string cursorPath = Path.Combine(logHome, "cursors.json");
        // 読み終わりの位置は、最後の1人が終えたときに消す。残っていれば前の続きなので、同じファイルへ書く。
        // 大きさの上限で終わっていたものは、そのあとにだれかが新しく始めたときだけ、新しいファイルにする。
        var last = File.Exists(cursorPath)
            ? new DirectoryInfo(logHome).GetFiles("system_*_admin.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault() : null;
        if (last != null && last.Length > MaxFileBytes && SystemLog.LastStartedAt(stateDirectory) > last.LastWriteTime)
            last = null;
        string name = last?.Name ?? $"system_{DateTime.Now:yyyyMMdd_HHmmss}_admin.log";
        // 前の記録は写し終えている（終了のときに写す）。残すのは今の記録だけ。
        foreach (var old in new DirectoryInfo(logHome).GetFiles())
            if (old.Name != name && !(last != null && old.FullName == cursorPath))
                old.Delete();
        var recorder = new AdminRecorder(Path.Combine(logHome, name));
        try { return recorder.RunCore(stateDirectory, cursorPath); }
        catch (Exception ex)
        {
            recorder.Write("記録", $"記録役が止まった {ex}", warn: true);
            return 1; // タスクが1分後に動かしなおす。
        }
        finally { recorder._file.Dispose(); }
    }

    // 利用者の権限の記録役が読めなかったもの。
    private const string Problems = "Level=1 or Level=2 or Level=3";
    private static readonly (string Log, string Filter)[] EventLogs =
    {
        // 共有フォルダー（ネットワークのドライブ）の、つながる・切れる・拒まれる。
        ("Microsoft-Windows-SmbClient/Connectivity", string.Empty),
        ("Microsoft-Windows-SMBClient/Operational", string.Empty),
        ("Microsoft-Windows-SmbClient/Security", string.Empty),
        ("Microsoft-Windows-NetworkProfile/Operational", string.Empty),
        ("Microsoft-Windows-WLAN-AutoConfig/Operational", string.Empty),
        ("Microsoft-Windows-Dhcp-Client/Admin", string.Empty),
        // 決まり（ポリシー）が当てられたとき。
        ("Microsoft-Windows-GroupPolicy/Operational", string.Empty),
        // だれが、いつサインイン・サインアウトしたか。起動・終了・サインインが遅い理由。
        ("Microsoft-Windows-TerminalServices-LocalSessionManager/Operational", string.Empty),
        ("Microsoft-Windows-Diagnostics-Performance/Operational", string.Empty),
        // 機器（モニター・USB など）の設定。
        ("Microsoft-Windows-Kernel-PnP/Configuration", string.Empty),
        ("Microsoft-Windows-TaskScheduler/Operational", Problems)
    };

    private sealed record Known(string Name, DateTime At, bool AtKnown, int Session, string Account);

    private readonly FileStream _file;
    private readonly object _writeLock = new();
    private readonly Dictionary<int, Known> _programs = new();
    // 止められた知らせは、終わりの知らせより後に届くことがあるため、終わったものの名前も少しの間おぼえておく。
    private readonly Dictionary<int, string> _ended = new();
    private readonly Dictionary<string, string> _accounts = new();
    private int _alreadyRunning;
    private long _events;
    private volatile bool _sizeOver;

    private AdminRecorder(string path)
    {
        _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        if (_file.Position == 0)
            _file.Write(Encoding.UTF8.Preamble);
    }

    private int RunCore(string stateDirectory, string cursorPath)
    {
        var booted = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
        Write("記録", $"=== 管理者の権限の記録役の開始 version={typeof(Program).Assembly.GetName().Version} 権限={WindowsIdentity.GetCurrent().Name} " +
                      $"os={Environment.OSVersion.Version} PCの起動={booted:yyyy-MM-dd HH:mm:ss} 起動から記録役が動き出すまでの秒={(DateTime.Now - booted).TotalSeconds:F1} ===");
        using var trace = new ProcessTrace();
        trace.OnStarted += OnStarted;
        trace.OnEnded += OnEnded;
        trace.OnKilled += OnKilled;
        trace.OnProblem += text => Irregular("プログラム", "知らせの受け取り", "すべて受け取れる", text, "そのまま続ける");
        bool failed = false;
        try { trace.Start(); }
        catch (Exception ex)
        {
            failed = true;
            Irregular("プログラム", "プログラムの始まり・終わりの知らせを受け取れない", "受け取れる", ex.Message, "Windows の記録だけを写す");
        }

        var copier = new EventLogCopier(EventLogs, cursorPath, Write);
        using var stop = new ManualResetEvent(false);
        var events = new Thread(() => copier.Loop(stop)) { IsBackground = true };
        events.Start();

        var gap = Stopwatch.StartNew();
        var load = Stopwatch.StartNew();
        uint lost = 0;
        string reason;
        for (int round = 1; ; round++)
        {
            Thread.Sleep(500);
            if (gap.ElapsedMilliseconds > 5000)
                Irregular("記録", "見回りの間隔が空いた", "約500ms", $"ms={gap.ElapsedMilliseconds}", "そのまま続ける（休止・高速スタートアップで止まっていた間も、こう残る）");
            gap.Restart();
            if (!SystemLog.AnyRequested(stateDirectory)) { reason = "記録の終了（だれも記録していない）"; break; }
            if (_sizeOver) { reason = "大きさの上限"; break; }
            if (round == 6)
                Write("プログラム", $"記録役より先に動いていたもの {_alreadyRunning} 個（上の「動いている」の行）");
            if (load.Elapsed.TotalMinutes >= 5 || round == 120)
            {
                load.Restart();
                WriteLoad();
            }
            if (!failed && round % 20 == 0 && trace.LostEvents() is var now && now > lost)
            {
                Irregular("プログラム", "知らせを受け取りきれなかった", "すべて受け取れる", $"これまでに{now}件（前は{lost}件）", "そのまま続ける（一部の始まり・終わりが残っていない）");
                lost = now;
            }
        }
        stop.Set();
        events.Join(5000);
        trace.Dispose();
        WriteLoad();
        if (_sizeOver)
            Irregular("記録", "記録が大きさの上限に届いた", $"{MaxFileBytes / 1048576}MBまで", "超えた", "記録役を終える（ここから先は残らない）");
        Write("記録", $"=== 管理者の権限の記録役の終了 理由={reason} ===");
        // 次にだれかが始めたときは、新しいファイルから。
        if (!_sizeOver) File.Delete(cursorPath);
        return 0;
    }

    /// <summary>記録役そのものが、PCの負担になっていないか。</summary>
    private void WriteLoad()
    {
        using var me = Process.GetCurrentProcess();
        Write("記録", $"記録役の負担 CPU秒={me.TotalProcessorTime.TotalSeconds:F1} 動いた秒={(DateTime.Now - me.StartTime).TotalSeconds:F0} " +
                      $"メモリーMB={me.WorkingSet64 / 1048576} 受け取った知らせ={Interlocked.Read(ref _events)} 記録MB={_file.Length / 1048576.0:F1}");
    }

    private void OnStarted(ProcessTrace.Started e)
    {
        Interlocked.Increment(ref _events);
        // 一瞬で終わるものは場所を読めないことがある。そのときは知らせにある名前だけを使う。
        string path = PathOf(e.Pid) ?? e.Name;
        string account = AccountOf(e.Sid);
        lock (_programs)
        {
            string parent = _programs.TryGetValue(e.ParentPid, out var p) ? $"{p.Name}({e.ParentPid})" : $"({e.ParentPid})";
            _programs[e.Pid] = new Known(Path.GetFileName(path), e.At, !e.AlreadyRunning, e.Session, account);
            if (e.AlreadyRunning) _alreadyRunning++;
            Write("プログラム", $"{(e.AlreadyRunning ? "動いている" : "動いた")} pid={e.Pid} {path} 呼び出し元={parent} だれ={account} サインイン番号={e.Session} " +
                                $"指示={CommandLineMask.Hide(e.CommandLine)}", at: e.At);
        }
    }

    private void OnEnded(ProcessTrace.Ended e)
    {
        Interlocked.Increment(ref _events);
        Known? known;
        lock (_programs)
        {
            _programs.Remove(e.Pid, out known);
            if (_ended.Count > 5000) _ended.Clear();
            if (known != null) _ended[e.Pid] = known.Name;
        }
        string lived = known is { AtKnown: true } ? $" 動いていた秒={(e.At - known.At).TotalSeconds:F2}" : string.Empty;
        string how = ExitText(e.ExitCode);
        Write("プログラム", $"終わった pid={e.Pid} {known?.Name ?? "?"} だれ={known?.Account ?? "-"}{lived} 終わり方={how}", warn: e.ExitCode >= 0xC0000000, at: e.At);
    }

    private void OnKilled(ProcessTrace.Killed e)
    {
        Interlocked.Increment(ref _events);
        // 自分で終わったものは、終わりの行だけで足りる。
        if (e.ByPid == e.TargetPid) return;
        lock (_programs)
            Write("プログラム", $"{(e.Result == 0 ? "止められた" : $"止めようとしたが止められなかった（0x{e.Result:X8}）")} pid={e.TargetPid} {NameOf(e.TargetPid)} 止めた側={NameOf(e.ByPid)}({e.ByPid})", at: e.At);

        string NameOf(int pid) => _programs.TryGetValue(pid, out var p) ? p.Name : _ended.GetValueOrDefault(pid, "?");
    }

    private static string ExitText(uint code) => code switch
    {
        0 => "0（ふつう）",
        0x40010004 => "0x40010004（サインアウト・終了で止められた）",
        0xC0000005 => "0xC0000005（異常終了：メモリーの読み書きの誤り）",
        0xC0000409 => "0xC0000409（異常終了：自分で異常を見つけて止まった）",
        0xC0000142 => "0xC0000142（始められなかった：部品の準備に失敗）",
        0xC000013A => "0xC000013A（Ctrl+C や窓を閉じて止められた）",
        0xC0000374 => "0xC0000374（異常終了：メモリーの管理が壊れた）",
        < 0x10000 => code.ToString(),
        _ => $"0x{code:X8}"
    };

    private string AccountOf(string? sid)
    {
        if (sid == null) return "-";
        lock (_accounts)
        {
            if (_accounts.TryGetValue(sid, out var known)) return known;
            string name = sid;
            try { name = Path.GetFileName(new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value); }
            catch (SystemException) { return sid; } // 起動の直後は引けないことがあるため、次の回にまた引く。
            return _accounts[sid] = name;
        }
    }

    internal static string? PathOf(int pid)
    {
        IntPtr handle = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var text = new StringBuilder(1024);
            int length = text.Capacity;
            return QueryFullProcessImageName(handle, 0, text, ref length) ? text.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    private void Irregular(string category, string what, string expected, string actual, string handled) =>
        Write(category, ExecutionLogger.IrregularText(what, expected, actual, handled), warn: true);

    private void Write(string category, string message, bool warn = false, DateTime? at = null) => WriteLine(category, message, warn, at);

    /// <summary>利用者の権限の記録役と同じ書式。区分の「管理者」で、どちらの記録役かを見分ける。</summary>
    private void WriteLine(string category, string message, bool warn, DateTime? at)
    {
        byte[] line = Encoding.UTF8.GetBytes(
            $"[{at ?? DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{(warn ? "WARN" : "INFO")}][P{Environment.ProcessId}][システム:管理者][{category}] {message}{Environment.NewLine}");
        lock (_writeLock)
        {
            if (!_file.CanWrite || (_sizeOver && category != "記録")) return;
            _file.Write(line);
            _file.Flush();
            if (_file.Position > MaxFileBytes) _sizeOver = true;
        }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int length);
}
