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
    public sealed record Seen(int Pid, int ParentPid, string Path, DateTime At);

    private readonly int _session;
    private readonly Dictionary<int, Seen> _known = new();
    private readonly List<Seen> _started = new();
    private readonly object _lock = new();
    private readonly System.Threading.Timer _timer;
    private bool _disposed;

    public AppObserver()
    {
        _session = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        // 始めた時点で動いていたものは、親をたどるためだけに覚える（新しく動いたものには数えない）。
        foreach (var p in Snapshot())
            _known[p.Pid] = p;
        _timer = new System.Threading.Timer(_ => Poll(), null, 500, 500);
        ExecutionLogger.Info($"AppObserver: 開始 session={_session} running={_known.Count}");
    }

    /// <summary>始めてから新しく動いたもの（古い順）。</summary>
    public List<Seen> Started
    {
        get { lock (_lock) return _started.ToList(); }
    }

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
            var now = Snapshot();
            lock (_lock)
            {
                foreach (var p in now)
                {
                    if (_known.TryGetValue(p.Pid, out var old) && SamePath(old.Path, p.Path))
                        continue;
                    _known[p.Pid] = p;
                    _started.Add(p);
                }
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppObserver: プロセスの一覧を読めなかった", ex);
        }
    }

    private List<Seen> Snapshot()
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
                if (pid <= 4 || !ProcessIdToSessionId((uint)pid, out uint session) || session != _session)
                    continue;
                string? path = ImagePath(pid);
                if (path == null) continue;
                list.Add(new Seen(pid, (int)entry.th32ParentProcessID, path, now));
            } while (Process32NextW(snap, ref entry));
        }
        finally
        {
            CloseHandle(snap);
        }
        return list;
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
    private static extern bool CloseHandle(IntPtr handle);
}
