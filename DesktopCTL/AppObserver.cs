using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// 起動して確かめている間、このサインインの画面（セッション）で新しく動いたプログラムを、
/// 親子のつながりとあわせて集める（2026-12-22利用者合意。案）。0.5秒ごとにプロセスの一覧を取り、
/// 前にいなかったものを記録する。親が先に終わっていても、記録した親の情報でたどれるようにする。
/// どのアプリの構成かの判断は AppTrialForm が行う。
/// </summary>
internal sealed class AppObserver : IDisposable
{
    /// <summary>PathKnown が false なら、場所を読めなかったもの（Path は名前だけ）。システムログ記録だけが使う。</summary>
    public sealed record Seen(int Pid, int ParentPid, string Path, DateTime At, bool PathKnown = true);

    private readonly int _session;
    private readonly Dictionary<int, Seen> _known = new();
    private readonly List<Seen> _started = new();
    private readonly object _lock = new();
    private readonly System.Threading.Timer _timer;
    private readonly List<Seen> _initial;
    private HashSet<int> _alive;
    private bool _disposed;

    public AppObserver()
    {
        _session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        // 始めた時点で動いていたものは、親をたどるためだけに覚える（新しく動いたものには数えない）。
        _initial = Snapshot(_session);
        foreach (var p in _initial)
            _known[p.Pid] = p;
        _alive = _initial.Select(p => p.Pid).ToHashSet();
        ExecutionLogger.Detail(() => $"AppObserver: 始めた時点で動いていたもの [{string.Join(", ", _initial.Select(p => p.Path).Distinct(StringComparer.OrdinalIgnoreCase))}]");
        _timer = new System.Threading.Timer(_ => Poll(), null, 500, 500);
        ExecutionLogger.Info($"AppObserver: 開始 session={_session} running={_known.Count}");
    }

    /// <summary>始めてから新しく動いたもの（古い順）。</summary>
    public List<Seen> Started
    {
        get { lock (_lock) return _started.ToList(); }
    }

    /// <summary>始めた時点で、すでに動いていたもの。</summary>
    public IReadOnlyList<Seen> AlreadyRunning => _initial;

    /// <summary>親を順にたどる（自分は含まない。始めた時点で動いていたものも含む）。</summary>
    public List<Seen> Ancestors(Seen seen)
    {
        var chain = new List<Seen>();
        lock (_lock)
        {
            int pid = seen.ParentPid;
            var visited = new HashSet<int> { seen.Pid };
            while (pid > 0 && visited.Add(pid) && _known.TryGetValue(pid, out var parent))
            {
                // 番号が使い回された別のプログラムを親と取り違えない（親は子より先に動いている）。
                if (parent.At > seen.At) break;
                chain.Add(parent);
                pid = parent.ParentPid;
            }
        }
        return chain;
    }

    private void Poll()
    {
        if (_disposed) return;
        try
        {
            var now = Snapshot(_session);
            var added = new List<Seen>();
            var ended = new List<Seen>();
            lock (_lock)
            {
                foreach (var p in now)
                {
                    if (_known.TryGetValue(p.Pid, out var old) && SamePath(old.Path, p.Path))
                        continue;
                    _known[p.Pid] = p;
                    _started.Add(p);
                    added.Add(p);
                }
                var alive = now.Select(p => p.Pid).ToHashSet();
                ended.AddRange(_alive.Where(id => !alive.Contains(id) && _known.ContainsKey(id)).Select(id => _known[id]));
                _alive = alive;
            }
            // 0.5秒より短く終わったものは、ここには出ない（固定中なら Windows の記録で追える）。
            foreach (var p in added)
                ExecutionLogger.Detail(() => $"AppObserver: 動いた pid={p.Pid} path={p.Path} 呼び出し元=[{string.Join(" < ", Ancestors(p).Select(a => $"{Path.GetFileName(a.Path)}({a.Pid})"))}] parentPid={p.ParentPid}");
            foreach (var p in ended)
                ExecutionLogger.Detail(() => $"AppObserver: 終わった pid={p.Pid} path={p.Path}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppObserver: プロセスの一覧を読めなかった", ex);
        }
    }

    /// <summary>
    /// そのサインインの画面で、今動いているプログラムの一覧（システムログ記録でも使う）。
    /// 場所を読めないもの（管理者として動く補助役など）は、includeUnreadable のときだけ名前で入れる。
    /// 許可範囲の集め方では使わない（場所のないものが候補に出てしまうため）。
    /// </summary>
    public static List<Seen> Snapshot(int targetSession, bool includeUnreadable = false)
    {
        var list = new List<Seen>();
        var now = DateTime.Now;
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == INVALID_HANDLE_VALUE)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry))
                return list;
            do
            {
                int pid = (int)entry.th32ProcessID;
                if (pid <= 4 || !ProcessIdToSessionId((uint)pid, out uint session) || session != targetSession)
                    continue;
                string? path = ImagePath(pid);
                if (path == null && !includeUnreadable) continue;
                list.Add(new Seen(pid, (int)entry.th32ParentProcessID, path ?? $"{entry.szExeFile}（場所は読めない）", now, path != null));
            } while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }
        return list;
    }

    /// <summary>動いているプログラムの場所（読めなければ null）。</summary>
    public static string? PathOf(int pid) => ImagePath(pid);

    /// <summary>プログラムが始まった時刻（読めなければ null）。</summary>
    public static DateTime? StartTimeOf(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            return GetProcessTimes(h, out long created, out _, out _, out _) ? DateTime.FromFileTime(created) : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static string? ImagePath(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Dispose();
        ExecutionLogger.Info($"AppObserver: 終了 started={_started.Count}");
    }

    private const uint TH32CS_SNAPPROCESS = 0x2;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
