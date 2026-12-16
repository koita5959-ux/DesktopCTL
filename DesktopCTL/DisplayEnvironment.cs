using System.Runtime.InteropServices;

namespace DesktopCTL
{
    /// <summary>
    /// 画面環境（モニターの位置・実際の解像度・拡大率）の取得と比較。
    ///
    /// 本アプリは拡大率をサインイン時の値で扱うため、サインインし直さずに解像度や
    /// 拡大率を変えると、Screen から読む画面の大きさは換算された値になる。一方、窓の
    /// 位置は換算の入らない実際の画素で読んでおり、両者が食い違う（2026-10-04ノートPC
    /// 実機：高解像度で並べた窓を記録したのに、画面の大きさは1920×1080で残った）。
    /// ここでは読み取りの間だけ換算を外し、実際の値を取る。
    /// </summary>
    internal static class DisplayEnvironment
    {
        public static List<DisplayMonitorRecord> Capture()
        {
            var monitors = new List<DisplayMonitorRecord>();
            IntPtr previousContext = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            try
            {
                EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (hMonitor, _, _, _) =>
                {
                    var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                    if (!GetMonitorInfo(hMonitor, ref info))
                        return true;

                    int scalePercent = 100;
                    if (GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX > 0)
                        scalePercent = (int)Math.Round(dpiX * 100.0 / 96.0);

                    monitors.Add(new DisplayMonitorRecord
                    {
                        Left = info.rcMonitor.Left,
                        Top = info.rcMonitor.Top,
                        Width = info.rcMonitor.Right - info.rcMonitor.Left,
                        Height = info.rcMonitor.Bottom - info.rcMonitor.Top,
                        ScalePercent = scalePercent
                    });
                    return true;
                }, IntPtr.Zero);
            }
            finally
            {
                if (previousContext != IntPtr.Zero)
                    SetThreadDpiAwarenessContext(previousContext);
            }

            return monitors
                .OrderBy(m => m.Left)
                .ThenBy(m => m.Top)
                .ToList();
        }

        public static bool AreSame(IReadOnlyList<DisplayMonitorRecord> recorded, IReadOnlyList<DisplayMonitorRecord> current)
        {
            if (recorded.Count != current.Count)
                return false;

            for (int i = 0; i < recorded.Count; i++)
            {
                var a = recorded[i];
                var b = current[i];
                if (a.Left != b.Left || a.Top != b.Top ||
                    a.Width != b.Width || a.Height != b.Height ||
                    a.ScalePercent != b.ScalePercent)
                    return false;
            }

            return true;
        }

        /// <summary>利用者向けの一覧（1行1モニター）。</summary>
        public static string Describe(IReadOnlyList<DisplayMonitorRecord> monitors)
        {
            return string.Join("\n", monitors.Select((m, i) =>
                $"　モニター{i + 1}：{m.Width}×{m.Height}　拡大率{m.ScalePercent}%"));
        }

        /// <summary>ログ用の1行表記。</summary>
        public static string DescribeForLog(IReadOnlyList<DisplayMonitorRecord> monitors)
        {
            return "[" + string.Join(", ", monitors.Select(m =>
                $"{m.Left},{m.Top} {m.Width}x{m.Height} {m.ScalePercent}%")) + "]";
        }

        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);
        private const int MDT_EFFECTIVE_DPI = 0;

        private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, IntPtr lprcMonitor, IntPtr dwData);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll")]
        private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    }
}
