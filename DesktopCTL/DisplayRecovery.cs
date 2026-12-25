using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;

namespace DesktopCTL;

/// <summary>
/// 開発用（ExecutionLogger.DetailEnabled のときだけ）。PC起動時の再現の前後でモニターを調べてログに残し、
/// 正常でなければ Windows キー＋Ctrl＋Shift＋B（画面の表示のやりなおし）を送る（2026-12-23利用者指示）。
/// 固定したままの再起動で、サインインとほぼ同時に1台が外れ、映らなくなることがある（12/21・12/23 標準_A 実機）。
/// 原因は未確定で、これは繰り返しのテストを続けるための手当て。
/// </summary>
internal static class DisplayRecovery
{
    private sealed record MonitorState(uint Target, string Name, bool Identified, uint Technology, string Path);

    /// <summary>調べて残し、異常なら1回だけ表示をやりなおす。戻り値は、最後に見た状態（次の比較用）。</summary>
    /// <param name="previous">前に見た状態。同じ異常のままなら、もう送らない。</param>
    public static async Task<string?> CheckAsync(string stage, int recordedCount, string? previous = null)
    {
        if (!ExecutionLogger.DetailEnabled)
            return null;
        try
        {
            var monitors = Read();
            string state = Describe(monitors);
            string? problem = Problem(monitors, recordedCount);
            if (problem == null)
            {
                ExecutionLogger.Info($"モニター: 正常 stage={stage} recorded={recordedCount} {state}");
                return state;
            }
            ExecutionLogger.Warn($"モニター: 異常 stage={stage} 内容={problem} recorded={recordedCount} {state}");
            await Task.Run(LogRemovals);
            if (state == previous)
            {
                ExecutionLogger.Info($"モニター: 前と同じ状態のため、表示のやりなおしは送らない stage={stage}");
                return state;
            }

            uint sent = SendRefreshKeys();
            ExecutionLogger.Info($"モニター: Windows キー＋Ctrl＋Shift＋B を送った stage={stage} sent={sent}/8 error={(sent == 8 ? 0 : Marshal.GetLastWin32Error())}");
            // 画面が暗くなって戻るまで待つ。戻る前に窓を開くと、位置が崩れる。
            for (int second = 1; second <= 10; second++)
            {
                await Task.Delay(1000);
                monitors = Read();
                if (second >= 4 && Problem(monitors, recordedCount) == null)
                    break;
            }
            state = Describe(monitors);
            problem = Problem(monitors, recordedCount);
            if (problem == null)
                ExecutionLogger.Info($"モニター: やりなおしで正常に戻った stage={stage} {state}");
            else
                ExecutionLogger.Warn($"モニター: やりなおしても情報は異常のまま（映っているかは画面で確かめる） stage={stage} 内容={problem} {state}");
            return state;
        }
        catch (Exception ex)
        {
            // モニターの確かめで、再現を止めない。
            ExecutionLogger.Error($"モニター: 調べられなかった stage={stage}", ex);
            return previous;
        }
    }

    private static string? Problem(List<MonitorState> monitors, int recordedCount)
    {
        if (monitors.Count < recordedCount)
            return $"台数が足りない（{monitors.Count}/{recordedCount}）";
        var unknown = monitors.Where(m => !m.Identified).ToList();
        return unknown.Count > 0 ? $"機種名を読めない（{string.Join(", ", unknown.Select(m => m.Target))}）" : null;
    }

    /// <summary>今のモニターの状態（システムログ記録用。読むだけ）。</summary>
    public static string Snapshot()
    {
        var monitors = Read();
        return $"count={monitors.Count} {Describe(monitors)}";
    }

    private static string Describe(List<MonitorState> monitors) =>
        $"count={monitors.Count} [" + string.Join(" / ", monitors.Select(m =>
            $"target={m.Target} name=\"{m.Name}\" identified={m.Identified} tech={m.Technology} path={m.Path}")) + "]";

    /// <summary>PCを起動してから、モニターが「突然取り外された」Windows の記録（Kernel-PnP 1010）。</summary>
    private static void LogRemovals()
    {
        try
        {
            var bootedAt = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            foreach (string log in new[] { "Microsoft-Windows-Kernel-PnP/Configuration", "Microsoft-Windows-Kernel-PnP/Device Management" })
            {
                try
                {
                    using var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName,
                        $"*[System[(EventID=1010) and TimeCreated[@SystemTime>='{bootedAt:yyyy-MM-ddTHH:mm:ss.fffZ}']]]"));
                    while (reader.ReadEvent() is { } record)
                    {
                        using (record)
                        {
                            string text = string.Join(" | ", record.Properties.Select(p => p.Value?.ToString()));
                            if (text.Contains("DISPLAY\\", StringComparison.OrdinalIgnoreCase))
                                ExecutionLogger.Warn($"モニター: 突然取り外された記録 at={record.TimeCreated:HH:mm:ss.fff} {text}");
                        }
                    }
                }
                catch (EventLogException ex)
                {
                    ExecutionLogger.Info($"モニター: Windows の記録を読めない log={log} error={ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"モニター: Windows の記録を読めない error={ex.Message}");
        }
    }

    private static uint SendRefreshKeys()
    {
        ushort[] keys = { 0x5B /* Windows */, 0x11 /* Ctrl */, 0x10 /* Shift */, 0x42 /* B */ };
        var inputs = keys.Select(k => Key(k, false)).Concat(keys.Reverse().Select(k => Key(k, true))).ToArray();
        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
        {
            // 途中までしか送れなかったとき、押したままのキーを残さない。
            var release = keys.Reverse().Select(k => Key(k, true)).ToArray();
            SendInput((uint)release.Length, release, Marshal.SizeOf<INPUT>());
        }
        return sent;
    }

    private static INPUT Key(ushort key, bool up) => new()
    {
        type = 1,
        ki = new KEYBDINPUT { wVk = key, dwFlags = (up ? 2u : 0u) | (key == 0x5B ? 1u : 0u) }
    };

    private static List<MonitorState> Read()
    {
        const uint onlyActive = 2;
        const int pathSize = 72, modeSize = 64, targetOffset = 20;
        int error = GetDisplayConfigBufferSizes(onlyActive, out uint pathCount, out uint modeCount);
        if (error != 0)
            throw new System.ComponentModel.Win32Exception(error);
        var paths = new byte[pathCount * pathSize];
        var modes = new byte[modeCount * modeSize];
        error = QueryDisplayConfig(onlyActive, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
        if (error != 0)
            throw new System.ComponentModel.Win32Exception(error);

        var result = new List<MonitorState>();
        for (int i = 0; i < pathCount; i++)
        {
            int at = i * pathSize + targetOffset;
            var name = new TARGET_NAME
            {
                type = 2,
                size = Marshal.SizeOf<TARGET_NAME>(),
                adapterLow = BitConverter.ToUInt32(paths, at),
                adapterHigh = BitConverter.ToInt32(paths, at + 4),
                id = BitConverter.ToUInt32(paths, at + 8)
            };
            bool ok = DisplayConfigGetDeviceInfo(ref name) == 0;
            result.Add(new MonitorState(name.id, name.friendlyName ?? string.Empty,
                ok && (name.flags & 4) != 0 /* 機種の情報（EDID）が正しい */, name.technology, name.devicePath ?? string.Empty));
        }
        return result.OrderBy(m => m.Target).ToList();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TARGET_NAME
    {
        public int type;
        public int size;
        public uint adapterLow;
        public int adapterHigh;
        public uint id;
        public uint flags;
        public uint technology;
        public ushort manufacturer;
        public ushort product;
        public uint connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string friendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string devicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // 共用体の大きさ（64ビットで全体40バイト）に合わせる。
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] byte[] paths,
        ref uint modeCount, [Out] byte[] modes, IntPtr topology);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DisplayConfigGetDeviceInfo(ref TARGET_NAME name);
}
