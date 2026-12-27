using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopCTL;

/// <summary>終わらないプログラムが、何を待っているかを読む（Windows の待ち合わせの調べ。見るだけ）。</summary>
internal static class WaitChain
{
    private static readonly string[] Kinds = { "?", "排他", "窓への問い合わせ", "Mutex", "ALPC", "COM", "スレッドの終わり", "プロセスの終わり", "スレッド", "COMの受け口", "不明", "ソケット", "SMB" };

    /// <summary>スレッドの様子の数と、ほかを待っているスレッドの、待ち先のつながり。</summary>
    public static string Describe(int pid)
    {
        using var process = Process.GetProcessById(pid);
        var states = new Dictionary<string, int>();
        var threads = new List<uint>();
        foreach (ProcessThread thread in process.Threads)
            using (thread)
            {
                threads.Add((uint)thread.Id);
                string state;
                try { state = thread.ThreadState == System.Diagnostics.ThreadState.Wait ? "待ち:" + thread.WaitReason : thread.ThreadState.ToString(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { state = "読めない"; }
                states[state] = states.GetValueOrDefault(state) + 1;
            }

        IntPtr ole = GetModuleHandle("ole32.dll");
        if (ole != IntPtr.Zero)
            RegisterWaitChainCOMCallback(GetProcAddress(ole, "CoGetCallState"), GetProcAddress(ole, "CoGetActivationState"));
        IntPtr session = OpenThreadWaitChainSession(0, IntPtr.Zero);
        if (session == IntPtr.Zero)
            throw new System.ComponentModel.Win32Exception();
        var chains = new List<string>();
        try
        {
            const int size = 280, max = 16;
            IntPtr nodes = Marshal.AllocHGlobal(size * max);
            try
            {
                foreach (uint tid in threads)
                {
                    int count = max;
                    if (!GetThreadWaitChain(session, IntPtr.Zero, 7 /* ほかのプロセス・COM・排他もたどる */, tid, ref count, nodes, out bool cycle))
                        continue;
                    count = Math.Min(count, max);
                    // 自分だけなら、ほかを待っていない（仕事が来るのを待っているだけ）。
                    if (count <= 1) continue;
                    chains.Add(string.Join("→", Enumerable.Range(0, count).Select(i => Node(nodes + size * i))) + (cycle ? "（互いに待っていて進めない）" : string.Empty));
                }
            }
            finally { Marshal.FreeHGlobal(nodes); }
        }
        finally { CloseThreadWaitChainSession(session); }
        return $"スレッド{threads.Count}個[{string.Join(", ", states.OrderByDescending(s => s.Value).Select(s => $"{s.Key}:{s.Value}"))}] " +
               $"ほかを待っている{chains.Count}個[{string.Join(" | ", chains.Take(20))}]";
    }

    private static string Node(IntPtr node)
    {
        int kind = Marshal.ReadInt32(node);
        string name = kind > 0 && kind < Kinds.Length ? Kinds[kind] : kind.ToString();
        if (kind == 8)
        {
            int pid = Marshal.ReadInt32(node, 8);
            return $"{NameOf(pid)}({pid}):{Marshal.ReadInt32(node, 12)}";
        }
        string text = Marshal.PtrToStringUni(node + 8, 128);
        int end = text.IndexOf('\0');
        if (end >= 0) text = text[..end];
        return text.Length > 0 ? $"{name}「{text}」" : name;
    }

    private static string NameOf(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return "?"; }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr OpenThreadWaitChainSession(uint flags, IntPtr callback);
    [DllImport("advapi32.dll")]
    private static extern void CloseThreadWaitChainSession(IntPtr session);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetThreadWaitChain(IntPtr session, IntPtr context, uint flags, uint threadId, ref int count, IntPtr nodes, out bool cycle);
    [DllImport("advapi32.dll")]
    private static extern void RegisterWaitChainCOMCallback(IntPtr callState, IntPtr activationState);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
}
