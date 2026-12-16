using System.Runtime.InteropServices;

namespace DesktopCTL
{
    /// <summary>
    /// 指定ファイルを使用中のプロセスを、Windowsの再起動マネージャー(rstrtmgr.dll)へ問い合わせる。
    /// 読み取りだけで、対象プロセスやファイルには何もしない。
    /// </summary>
    internal static class FileInUseChecker
    {
        private const int ErrorMoreData = 234;

        [StructLayout(LayoutKind.Sequential)]
        private struct RmUniqueProcess
        {
            public int ProcessId;
            public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct RmProcessInfo
        {
            public RmUniqueProcess Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string AppName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
            public string ServiceShortName;
            public int ApplicationType;
            public uint AppStatus;
            public uint TSSessionId;
            [MarshalAs(UnmanagedType.Bool)]
            public bool Restartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmStartSession(out uint sessionHandle, int sessionFlags, string sessionKey);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmEndSession(uint sessionHandle);

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        private static extern int RmRegisterResources(
            uint sessionHandle,
            uint fileCount, string[] fileNames,
            uint applicationCount, RmUniqueProcess[]? applications,
            uint serviceCount, string[]? serviceNames);

        [DllImport("rstrtmgr.dll")]
        private static extern int RmGetList(
            uint sessionHandle,
            out uint procInfoNeeded,
            ref uint procInfo,
            [In, Out] RmProcessInfo[]? affectedApps,
            ref uint rebootReasons);

        public static bool IsUsedByProcess(string filePath, int processId)
        {
            if (RmStartSession(out uint session, 0, Guid.NewGuid().ToString("N")) != 0)
                return false;

            try
            {
                if (RmRegisterResources(session, 1, new[] { filePath }, 0, null, 0, null) != 0)
                    return false;

                uint count = 0;
                uint reasons = 0;
                int result = RmGetList(session, out uint needed, ref count, null, ref reasons);
                if (needed == 0)
                    return false;
                if (result != ErrorMoreData && result != 0)
                    return false;

                var processes = new RmProcessInfo[needed];
                count = needed;
                if (RmGetList(session, out _, ref count, processes, ref reasons) != 0)
                    return false;

                for (int i = 0; i < count; i++)
                {
                    if (processes[i].Process.ProcessId == processId)
                        return true;
                }
                return false;
            }
            finally
            {
                RmEndSession(session);
            }
        }
    }
}
