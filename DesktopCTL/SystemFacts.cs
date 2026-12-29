using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// Windows から読む小さな事実。開発用のシステムログ記録（SystemLog）と、アプリの機能（見守り役・試して直す・動きの控え）の両方が使う。
/// 開発用の記録だけを外せるよう、共通のものはここに置き、互いのクラスには頼らない（2026-12-29利用者合意）。
/// </summary>
internal static class SystemFacts
{
    public static string OneLine(string text, int max)
    {
        text = text.Replace("\r", string.Empty).Replace('\n', ' ').Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>Windows の版（更新の番号まで）。10 と 11 は、3つ目の数字で見分けられる（22000 以上が 11）。</summary>
    public static string WindowsVersion()
    {
        var v = Environment.OSVersion.Version;
        object? update = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", null);
        return $"{v.Major}.{v.Minor}.{v.Build}" + (update is int u ? $".{u}" : string.Empty);
    }

    /// <summary>このサインインの時刻（読めなければ null）。</summary>
    internal static DateTime? SignInTime(int session)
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
}
