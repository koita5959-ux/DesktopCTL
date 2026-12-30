using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// Windows の中心（カーネル）が出す、プログラムの始まり・終わりの知らせを受け取る（管理者の権限が要る）。
/// 見回りでは取りこぼす、一瞬で終わるものも残せる。だれがだれを止めたかも、別の知らせで受け取る。
/// </summary>
internal sealed class ProcessTrace : IDisposable
{
    public sealed record Started(DateTime At, int Pid, int ParentPid, int Session, string? Sid, string Name, string CommandLine, bool AlreadyRunning);
    public sealed record Ended(DateTime At, int Pid, uint ExitCode);
    public sealed record Killed(DateTime At, int ByPid, int TargetPid, uint Result);

    public event Action<Started>? OnStarted;
    public event Action<Ended>? OnEnded;
    public event Action<Killed>? OnKilled;
    /// <summary>知らせの読み取りに失敗したとき（同じ内容は1回だけ）。</summary>
    public event Action<string>? OnProblem;

    private const string ProcessSession = "DesktopCTL Process Trace";
    private const string KillSession = "DesktopCTL Kill Trace";
    private static readonly Guid ProcessGuid = new("3d6fa8d0-fe05-11d0-9dda-00c04fd7ba7c");
    private static readonly Guid AuditGuid = new("e02a841c-75a3-4fa7-afc8-ae09cf9b7f23");

    private readonly EventRecordCallback _callback;
    private readonly List<(string Name, ulong Trace, Thread Thread)> _running = new();
    private readonly HashSet<string> _problems = new();

    private readonly string _tail;
    private readonly bool _kills;

    /// <param name="tail">受け口の名前に付ける印。別の記録役と同時に動いても、互いの受け口を止めないように分ける。</param>
    /// <param name="kills">だれが止めたかも受け取るか。</param>
    public ProcessTrace(string tail = "", bool kills = true)
    {
        (_tail, _kills) = (tail, kills);
        _callback = OnRecord;
    }

    /// <summary>受け取りを始める。前に止まりきらなかった自分の受け口があれば、片付けてから始める。</summary>
    public void Start()
    {
        StopSessions(_tail);
        // だれが止めたかは、始まり・終わりより先に受け取れるようにしておく。取れなくても、始まり・終わりは残す。
        if (_kills) try
        {
            ulong kill = StartSession(KillSession, Guid.NewGuid(), RealTime, 0);
            int code = EnableTraceEx2(kill, AuditGuid, 1, 5, ulong.MaxValue, 0, 0, IntPtr.Zero);
            if (code != 0) throw new Win32Exception(code);
            Open(KillSession);
        }
        catch (Win32Exception ex) { Problem($"だれが止めたかの知らせを受け取れない {ex.Message}"); }
        StartSession(ProcessSession + _tail, Guid.NewGuid(), RealTime | SystemLogger, 0x1 /* PROCESS */);
        Open(ProcessSession + _tail);
    }

    /// <summary>受け取りきれずに失われた知らせの数。</summary>
    public uint LostEvents()
    {
        uint lost = 0;
        foreach (var (name, _, _) in _running)
        {
            IntPtr p = NewProperties(name, Guid.Empty, 0, 0);
            try
            {
                if (ControlTrace(0, name, p, 0 /* QUERY */) == 0)
                    lost += (uint)Marshal.ReadInt32(p, 48 + 40) + (uint)Marshal.ReadInt32(p, 48 + 52);
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        return lost;
    }

    public void Dispose()
    {
        StopSessions(_tail);
        foreach (var (_, trace, thread) in _running)
        {
            // 受け口を止めると、たまっている分を渡し終えてから、読み取りが自分で終わる。
            thread.Join(3000);
            CloseTrace(trace);
        }
        _running.Clear();
    }

    /// <summary>自分の名前の受け口を止める（初期化・アンインストールからも呼ぶ）。</summary>
    public static void StopSessions(string tail = "")
    {
        foreach (string name in new[] { ProcessSession + tail, KillSession + tail })
        {
            IntPtr p = NewProperties(name, Guid.Empty, 0, 0);
            try { ControlTrace(0, name, p, 1 /* STOP */); }
            finally { Marshal.FreeHGlobal(p); }
        }
    }

    private static ulong StartSession(string name, Guid id, uint mode, uint flags)
    {
        IntPtr p = NewProperties(name, id, mode, flags);
        try
        {
            int code = StartTrace(out ulong handle, name, p);
            return code == 0 ? handle : throw new Win32Exception(code);
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    // EVENT_TRACE_PROPERTIES（64ビットで120バイト）の後ろに、名前の入る場所を付ける。
    private static IntPtr NewProperties(string name, Guid id, uint mode, uint flags)
    {
        const int head = 120, room = 1024;
        int size = head + room * 2;
        IntPtr p = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, p, size);
        Marshal.WriteInt32(p, 0, size);
        Marshal.Copy(id.ToByteArray(), 0, p + 24, 16);
        Marshal.WriteInt32(p, 40, 1);          // 時刻の細かさ
        Marshal.WriteInt32(p, 44, 0x20000);    // WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);         // 1つの置き場の大きさ（KB）
        Marshal.WriteInt32(p, 52, 16);         // 置き場の数（最小）
        Marshal.WriteInt32(p, 56, 64);         // 置き場の数（最大）
        Marshal.WriteInt32(p, 64, (int)mode);
        Marshal.WriteInt32(p, 68, 1);          // 1秒ごとに渡す
        Marshal.WriteInt32(p, 72, (int)flags);
        Marshal.WriteInt32(p, 112, head + room);
        Marshal.WriteInt32(p, 116, head);
        return p;
    }

    // EVENT_TRACE_LOGFILEW（64ビットで448バイト）。使う欄だけを場所で書く。
    private void Open(string name)
    {
        IntPtr p = Marshal.AllocHGlobal(448);
        IntPtr text = Marshal.StringToHGlobalUni(name);
        ulong trace;
        try
        {
            Marshal.Copy(new byte[448], 0, p, 448);
            Marshal.WriteIntPtr(p, 8, text);
            Marshal.WriteInt32(p, 28, 0x10000100); // その場で受け取る・新しい形
            Marshal.WriteIntPtr(p, 424, Marshal.GetFunctionPointerForDelegate(_callback));
            trace = OpenTrace(p);
            if (trace == ulong.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Marshal.FreeHGlobal(p);
            Marshal.FreeHGlobal(text);
        }
        var thread = new Thread(() =>
        {
            int code = ProcessTraceNative(new[] { trace }, 1, IntPtr.Zero, IntPtr.Zero);
            if (code != 0) Problem($"知らせの受け取りが止まった {name} code={code}");
        }) { IsBackground = true, Name = name };
        _running.Add((name, trace, thread));
        thread.Start();
    }

    private void OnRecord(IntPtr record)
    {
        try
        {
            var provider = Marshal.PtrToStructure<Guid>(record + 24);
            var at = DateTime.FromFileTime(Marshal.ReadInt64(record, 16));
            int length = (ushort)Marshal.ReadInt16(record, 86);
            IntPtr data = Marshal.ReadIntPtr(record, 96);
            if (provider == ProcessGuid)
            {
                int opcode = Marshal.ReadByte(record, 45);
                if (opcode is not (1 or 2 or 3) || length < 36) return;
                int pid = Marshal.ReadInt32(data, 8);
                if (opcode == 2)
                {
                    OnEnded?.Invoke(new Ended(at, pid, (uint)Marshal.ReadInt32(data, 20)));
                    return;
                }
                int offset = 36;
                string? sid = null;
                if (Marshal.ReadInt32(data, offset) == 0)
                    offset += 4;
                else
                {
                    offset += 16; // TOKEN_USER
                    int bytes = 8 + 4 * Marshal.ReadByte(data, offset + 1);
                    var raw = new byte[bytes];
                    Marshal.Copy(data + offset, raw, 0, bytes);
                    sid = new SecurityIdentifier(raw, 0).Value;
                    offset += bytes;
                }
                int end = offset;
                while (end < length && Marshal.ReadByte(data, end) != 0) end++;
                var name = new byte[end - offset];
                Marshal.Copy(data + offset, name, 0, name.Length);
                offset = Math.Min(end + 1, length);
                var line = new StringBuilder();
                for (; offset + 1 < length; offset += 2)
                {
                    char c = (char)Marshal.ReadInt16(data, offset);
                    if (c == 0) break;
                    line.Append(c);
                }
                OnStarted?.Invoke(new Started(at, pid, Marshal.ReadInt32(data, 12), Marshal.ReadInt32(data, 16), sid,
                    Encoding.Default.GetString(name), line.ToString(), opcode == 3));
            }
            else if (provider == AuditGuid && Marshal.ReadInt16(record, 40) == 2 && length >= 8)
            {
                OnKilled?.Invoke(new Killed(at, Marshal.ReadInt32(record, 12), Marshal.ReadInt32(data, 0), (uint)Marshal.ReadInt32(data, 4)));
            }
        }
        catch (Exception ex)
        {
            Problem($"知らせを1つ読めなかった {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void Problem(string text)
    {
        lock (_problems)
            if (!_problems.Add(text)) return;
        OnProblem?.Invoke(text);
    }

    private const uint RealTime = 0x100, SystemLogger = 0x02000000;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void EventRecordCallback(IntPtr record);

    [DllImport("advapi32.dll", EntryPoint = "StartTraceW", CharSet = CharSet.Unicode)]
    private static extern int StartTrace(out ulong handle, string name, IntPtr properties);
    [DllImport("advapi32.dll", EntryPoint = "ControlTraceW", CharSet = CharSet.Unicode)]
    private static extern int ControlTrace(ulong handle, string name, IntPtr properties, uint code);
    [DllImport("advapi32.dll")]
    private static extern int EnableTraceEx2(ulong handle, in Guid provider, uint control, byte level, ulong any, ulong all, uint timeout, IntPtr parameters);
    [DllImport("advapi32.dll", EntryPoint = "OpenTraceW", SetLastError = true)]
    private static extern ulong OpenTrace(IntPtr logFile);
    [DllImport("advapi32.dll", EntryPoint = "ProcessTrace")]
    private static extern int ProcessTraceNative(ulong[] handles, uint count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")]
    private static extern int CloseTrace(ulong handle);
}
