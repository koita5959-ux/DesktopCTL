using System.Runtime.InteropServices;

namespace DesktopCTL
{
    /// <summary>
    /// 1つのウィンドウで複数の文書を表示するアプリで、文書と実際に表示されるウィンドウを対応させる。
    /// 復元時は代理ウィンドウでなく大枠を文書の窓とし、閉じるときはウィンドウでなく文書だけを閉じる。
    /// PowerPoint 2007は、開いている文書を1つの大枠ウィンドウで表示し、文書ごとには最小化状態の
    /// 代理ウィンドウ(タスクバー用)しか持たない。大枠へWM_CLOSEを送ると他の文書ごとアプリが終了し、
    /// 代理ウィンドウへWM_CLOSEを送ると代理ウィンドウだけが消えて文書は残る
    /// （2026-09-19 PowerPoint 12.0 / Windows 10で実機確認）。
    /// 対象文書を前面へ出してアプリ自身の「閉じる」を実行すると、その文書だけが閉じ、
    /// 未保存なら利用者操作と同じ保存確認が出る（同日実機確認：保存済み文書で確認）。
    /// 実機確認したPowerPointだけに適用する（12章：未検証アプリへ先回りで広げない）。
    /// </summary>
    internal static class OfficeDocumentWindow
    {
        private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(4);

        [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int CLSIDFromProgID(string progId, out Guid clsid);

        [DllImport("oleaut32.dll", PreserveSig = true)]
        private static extern int GetActiveObject(
            ref Guid clsid,
            IntPtr reserved,
            [MarshalAs(UnmanagedType.IUnknown)] out object activeObject);

        public static bool IsSupportedProcess(string processName) =>
            processName.Equals("POWERPNT", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 対象文書が開いていて、同じアプリに閉じる対象でない文書も開いている場合にtrue。
        /// この場合、ウィンドウを閉じると対象外の文書まで閉じてしまう。
        /// </summary>
        public static bool HasOtherOpenDocuments(
            string processName, string targetPath, IReadOnlyCollection<string> closingPaths, string logPrefix)
        {
            if (!IsSupportedProcess(processName) || string.IsNullOrWhiteSpace(targetPath))
                return false;

            var openPaths = CaptureTimeout.Run(
                $"OfficeDocumentWindow.GetOpenDocumentPaths({processName})",
                () => GetOpenDocumentPaths(processName),
                CaptureTimeout.Default) ?? new List<string>();

            bool targetOpen = openPaths.Any(path => SamePath(path, targetPath));
            var others = openPaths
                .Where(path => !closingPaths.Any(closing => SamePath(closing, path)))
                .ToList();

            ExecutionLogger.Info(
                $"{logPrefix}: document sharing check process={processName} target=\"{targetPath}\" " +
                $"openDocuments={openPaths.Count} targetOpen={targetOpen} otherDocuments={others.Count} " +
                $"others=\"{string.Join(" | ", others)}\"");
            return targetOpen && others.Count > 0;
        }

        /// <summary>
        /// 対象文書を前面へ出し、アプリ自身の「閉じる」を実行する。
        /// 未保存で保存確認が出た場合は、利用者の応答まで戻らないため、待ち上限で打ち切って
        /// 利用者操作待ちとして記録する。戻り値は、終了時点で文書が閉じていればtrue。
        /// </summary>
        public static bool CloseDocument(string processName, string targetPath, string logPrefix)
        {
            ExecutionLogger.Info(
                $"{logPrefix}: document close start process={processName} target=\"{targetPath}\" " +
                $"method=app-close-command timeoutMs={CloseTimeout.TotalMilliseconds:0}");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            string? outcome = CaptureTimeout.Run(
                $"OfficeDocumentWindow.CloseDocument({processName})",
                () => CloseDocumentCore(processName, targetPath),
                CloseTimeout);

            var openPaths = CaptureTimeout.Run(
                $"OfficeDocumentWindow.GetOpenDocumentPaths({processName})",
                () => GetOpenDocumentPaths(processName),
                CaptureTimeout.Default);
            bool closed = openPaths is not null && !openPaths.Any(path => SamePath(path, targetPath));

            string result = closed ? "closed"
                : outcome is null ? "awaiting-user-or-timeout"
                : outcome;
            string message =
                $"{logPrefix}: document close result={result} process={processName} target=\"{targetPath}\" " +
                $"elapsedMs={sw.ElapsedMilliseconds}";
            if (closed)
                ExecutionLogger.Info(message);
            else
                ExecutionLogger.Warn(message);
            return closed;
        }

        private static string CloseDocumentCore(string processName, string targetPath)
        {
            object? application = null;
            object? presentations = null;
            try
            {
                application = GetApplication(processName);
                if (application is null)
                    return "application-unavailable";

                dynamic powerPoint = application;
                presentations = powerPoint.Presentations;
                dynamic collection = presentations;
                int count = Convert.ToInt32(collection.Count);
                for (int index = 1; index <= count; index++)
                {
                    object? presentation = null;
                    object? windows = null;
                    object? window = null;
                    try
                    {
                        presentation = collection.Item(index);
                        dynamic document = presentation;
                        string fullName = Convert.ToString(document.FullName) ?? string.Empty;
                        if (!SamePath(fullName, targetPath))
                            continue;

                        windows = document.Windows;
                        dynamic windowCollection = windows;
                        if (Convert.ToInt32(windowCollection.Count) < 1)
                            return "document-window-missing";

                        window = windowCollection.Item(1);
                        dynamic documentWindow = window;
                        documentWindow.Activate();
                        powerPoint.CommandBars.ExecuteMso("FileClose");
                        return "close-command-returned";
                    }
                    finally
                    {
                        ReleaseComObject(window);
                        ReleaseComObject(windows);
                        ReleaseComObject(presentation);
                    }
                }

                return "document-not-open";
            }
            finally
            {
                ReleaseComObject(presentations);
                ReleaseComObject(application);
            }
        }

        /// <summary>
        /// 復元時に文書の窓として見つかったものが、最小化されたままの代理ウィンドウだった場合、
        /// その文書を大枠の表へ出し、大枠ウィンドウを文書の窓として返す。
        /// 代理ウィンドウは位置を変えても画面に出ないため、配置の対象にできない
        /// （2026-09-19 実機確認：04の文書が表に出ている大枠へ03の文書を再利用したとき、
        /// 03の代理ウィンドウを割り当てて配置に失敗した）。
        /// 大枠を確かめられない場合は、元のウィンドウをそのまま返す。
        /// </summary>
        public static IntPtr ResolveDocumentHostWindow(string processName, string targetPath, IntPtr hWnd)
        {
            if (!IsSupportedProcess(processName) || string.IsNullOrWhiteSpace(targetPath) ||
                hWnd == IntPtr.Zero || !NativeMethods.IsIconic(hWnd))
            {
                return hWnd;
            }

            ExecutionLogger.Info(
                $"Document host window resolve start process={processName} target=\"{targetPath}\" " +
                $"proxyHwnd=0x{hWnd.ToInt64():X}");

            string? outcome = CaptureTimeout.Run(
                $"OfficeDocumentWindow.ActivateDocument({processName})",
                () => ActivateDocumentCore(processName, targetPath),
                CaptureTimeout.Default);

            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
            string documentName = Path.GetFileName(targetPath);
            IntPtr host = IntPtr.Zero;
            if (outcome == "activated")
            {
                NativeMethods.EnumWindows((candidate, _) =>
                {
                    if (candidate == hWnd || !NativeMethods.IsWindowVisible(candidate))
                        return true;
                    NativeMethods.GetWindowThreadProcessId(candidate, out uint candidateProcessId);
                    if (candidateProcessId != processId)
                        return true;
                    var title = new System.Text.StringBuilder(512);
                    NativeMethods.GetWindowText(candidate, title, title.Capacity);
                    if (!title.ToString().Contains(documentName, StringComparison.OrdinalIgnoreCase))
                        return true;
                    host = candidate;
                    return false;
                }, IntPtr.Zero);
            }

            string message =
                $"Document host window resolve result={(host != IntPtr.Zero ? "host-window" : outcome ?? "timeout")} " +
                $"process={processName} target=\"{targetPath}\" proxyHwnd=0x{hWnd.ToInt64():X} " +
                $"hostHwnd=0x{host.ToInt64():X}";
            if (host != IntPtr.Zero)
                ExecutionLogger.Info(message);
            else
                ExecutionLogger.Warn(message);
            return host != IntPtr.Zero ? host : hWnd;
        }

        private static string ActivateDocumentCore(string processName, string targetPath)
        {
            object? application = null;
            object? presentations = null;
            try
            {
                application = GetApplication(processName);
                if (application is null)
                    return "application-unavailable";

                dynamic powerPoint = application;
                presentations = powerPoint.Presentations;
                dynamic collection = presentations;
                int count = Convert.ToInt32(collection.Count);
                for (int index = 1; index <= count; index++)
                {
                    object? presentation = null;
                    object? windows = null;
                    object? window = null;
                    try
                    {
                        presentation = collection.Item(index);
                        dynamic document = presentation;
                        if (!SamePath(Convert.ToString(document.FullName) ?? string.Empty, targetPath))
                            continue;

                        windows = document.Windows;
                        dynamic windowCollection = windows;
                        if (Convert.ToInt32(windowCollection.Count) < 1)
                            return "document-window-missing";

                        window = windowCollection.Item(1);
                        dynamic documentWindow = window;
                        documentWindow.Activate();
                        return "activated";
                    }
                    finally
                    {
                        ReleaseComObject(window);
                        ReleaseComObject(windows);
                        ReleaseComObject(presentation);
                    }
                }

                return "document-not-open";
            }
            finally
            {
                ReleaseComObject(presentations);
                ReleaseComObject(application);
            }
        }

        private static List<string> GetOpenDocumentPaths(string processName)
        {
            var paths = new List<string>();
            object? application = null;
            object? presentations = null;
            try
            {
                application = GetApplication(processName);
                if (application is null)
                    return paths;

                dynamic powerPoint = application;
                presentations = powerPoint.Presentations;
                dynamic collection = presentations;
                int count = Convert.ToInt32(collection.Count);
                for (int index = 1; index <= count; index++)
                {
                    object? presentation = null;
                    try
                    {
                        presentation = collection.Item(index);
                        dynamic document = presentation;
                        string fullName = Convert.ToString(document.FullName) ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(fullName))
                            paths.Add(fullName);
                    }
                    finally
                    {
                        ReleaseComObject(presentation);
                    }
                }
            }
            finally
            {
                ReleaseComObject(presentations);
                ReleaseComObject(application);
            }

            return paths;
        }

        private static object? GetApplication(string processName)
        {
            if (!IsSupportedProcess(processName))
                return null;
            if (CLSIDFromProgID("PowerPoint.Application", out Guid clsid) < 0)
                return null;
            return GetActiveObject(ref clsid, IntPtr.Zero, out object application) < 0 ? null : application;
        }

        private static bool SamePath(string left, string right)
        {
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
                return false;
            try
            {
                return Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return left.Equals(right, StringComparison.OrdinalIgnoreCase);
            }
        }

        private static void ReleaseComObject(object? value)
        {
            if (value is not null && Marshal.IsComObject(value))
                Marshal.FinalReleaseComObject(value);
        }
    }
}
