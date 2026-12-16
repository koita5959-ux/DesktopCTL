using System.Runtime.InteropServices;

namespace DesktopCTL
{
    internal static class RecentDocumentCapturer
    {
        // [Photos強化] logDiagnosticsは既定でfalse。フォト等、この経路にしか頼れないアプリの
        // 未解決調査用に呼び出し側から個別に有効化する（他アプリのログ量を増やさないため）。
        public static string? GetDocumentPath(string windowTitle, bool logDiagnostics = false, string? targetApp = null)
        {
            if (string.IsNullOrWhiteSpace(windowTitle)) return null;
            string recentDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            if (!Directory.Exists(recentDirectory))
            {
                if (logDiagnostics)
                    ExecutionLogger.Warn(
                        $"Recent item match failed: recent directory missing path=\"{recentDirectory}\" title=\"{windowTitle}\"",
                        "状況記録", "5", targetApp);
                return null;
            }

            int scanned = 0;
            foreach (string shortcutPath in Directory.EnumerateFiles(recentDirectory, "*.lnk")
                         .OrderByDescending(File.GetLastWriteTimeUtc).Take(200))
            {
                scanned++;
                string? targetPath = ResolveShortcut(shortcutPath);
                if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath)) continue;
                string fileName = Path.GetFileName(targetPath);
                if (!string.IsNullOrWhiteSpace(fileName) &&
                    WindowClassifier.TitleContainsFileName(windowTitle, fileName))
                {
                    if (logDiagnostics)
                        ExecutionLogger.Info(
                            $"Recent item match succeeded scanned={scanned} target=\"{targetPath}\" title=\"{windowTitle}\"",
                            "状況記録", "5", targetApp);
                    return Path.GetFullPath(targetPath);
                }
            }

            if (logDiagnostics)
                ExecutionLogger.Info(
                    $"Recent item match failed: no shortcut filename matched title=\"{windowTitle}\" scanned={scanned}",
                    "状況記録", "5", targetApp);
            return null;
        }

        public static string? GetMostRecentImagePath(string? targetApp = null)
        {
            string recentDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            if (!Directory.Exists(recentDirectory)) return null;

            var imageExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".jfif"
            };

            foreach (string shortcutPath in Directory.EnumerateFiles(recentDirectory, "*.lnk")
                         .OrderByDescending(File.GetLastWriteTimeUtc).Take(200))
            {
                string? targetPath = ResolveShortcut(shortcutPath);
                if (string.IsNullOrWhiteSpace(targetPath) || !File.Exists(targetPath)) continue;
                if (!imageExtensions.Contains(Path.GetExtension(targetPath))) continue;

                string fullPath = Path.GetFullPath(targetPath);
                ExecutionLogger.Info(
                    $"Most recent image path matched file=\"{fullPath}\" shortcut=\"{shortcutPath}\" " +
                    $"time={File.GetLastWriteTime(shortcutPath):O}",
                    "状況記録", "5", targetApp);
                return fullPath;
            }

            return null;
        }

        private static string? ResolveShortcut(string shortcutPath)
        {
            object? shell = null;
            object? shortcut = null;
            try
            {
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return null;
                shell = Activator.CreateInstance(shellType);
                if (shell == null) return null;
                shortcut = shellType.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod,
                    null, shell, new object[] { shortcutPath });
                return shortcut?.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty,
                    null, shortcut, null)?.ToString();
            }
            catch { return null; }
            finally
            {
                if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
            }
        }
    }
}
