using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace DesktopCTL
{
    /// <summary>
    /// メモ帳自身が持っている「最近使ったファイル」の一覧から、見出しと一致する
    /// 実在ファイルを取り出す。
    ///
    /// 今のメモ帳は、開いたファイルの場所を自分の設定の中へ実パスのまま残す。
    /// Windowsの「最近使った項目」の記録がオフでも残り、開き方（ファイルからの
    /// 起動、アプリを指定して開く、窓へ放り込む）にもよらない。メモ帳を閉じても
    /// 残るため、起動情報が消えた後でもここから取れる
    /// （2026-09-23実機確認：メモ帳 11.2606.15.0。記録がオフの端末で、右クリック
    /// から開いたファイルの実パスを取得）。
    ///
    /// 設定の保管場所はメモ帳が開いたまま掴んでいるため、通常の読み取りでは開け
    /// ない。Windowsにその保管場所を読み取り専用で貸してもらう形で読む。
    ///
    /// 採る条件は他の経路と同じで、ファイル名が見出しに含まれ、実在し、候補が
    /// 1つに決まるものだけ。過去に開いた分も残るため、同じ名前の候補が複数ある
    /// 場合はどれか決められないものとして見送る。
    /// </summary>
    internal static class NotepadSessionCapturer
    {
        private const string PackageFolderPattern = "Microsoft.WindowsNotepad_*";
        private const string RecentFilesValueName = "RecentFiles";
        private const int KeyRead = 0x20019;

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegLoadAppKeyW(
            string file, out IntPtr key, int samDesired, int options, int reserved);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegOpenKeyExW(
            IntPtr key, string subKey, int options, int samDesired, out IntPtr result);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegQueryValueExW(
            IntPtr key, string valueName, IntPtr reserved, out int type, byte[] data, ref int dataLength);

        [DllImport("advapi32.dll")]
        private static extern int RegCloseKey(IntPtr key);

        // 読み取りはウィンドウの数だけ繰り返すと重いため、
        // 1回の状況抽出で一度だけ読み、以降は読み終えた一覧を使う。
        private static readonly object CacheLock = new();
        private static List<string>? cachedPaths;

        /// <summary>状況抽出の開始時に呼び、前回読んだ一覧を捨てる。</summary>
        public static void ResetCache()
        {
            lock (CacheLock)
                cachedPaths = null;
        }

        public static string? GetDocumentPath(string processName, string windowTitle, string? targetApp = null)
        {
            if (!WindowClassifier.IsNotepadProcess(processName) || string.IsNullOrWhiteSpace(windowTitle))
                return null;

            List<string> recentPaths = GetRecentFilePaths();

            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string candidate in recentPaths)
            {
                string fileName = Path.GetFileName(candidate);
                if (string.IsNullOrWhiteSpace(fileName) ||
                    !WindowClassifier.TitleContainsFileName(windowTitle, fileName))
                    continue;

                matches.Add(candidate);
            }

            if (matches.Count == 1)
            {
                string matched = matches.First();
                ExecutionLogger.Info(
                    $"Notepad recent files match succeeded candidates={recentPaths.Count} " +
                    $"target=\"{matched}\" title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return matched;
            }

            if (matches.Count > 1)
            {
                ExecutionLogger.Info(
                    $"Notepad recent files match ambiguous candidates={matches.Count} title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return null;
            }

            ExecutionLogger.Info(
                $"Notepad recent files match failed: no filename matched candidates={recentPaths.Count} " +
                $"title=\"{windowTitle}\"",
                "状況記録", "5", targetApp);
            return null;
        }

        private static List<string> GetRecentFilePaths()
        {
            lock (CacheLock)
            {
                if (cachedPaths != null)
                    return cachedPaths;

                var paths = new List<string>();
                try
                {
                    foreach (string settingsFile in EnumerateSettingsFiles())
                    {
                        string? json = ReadRecentFilesJson(settingsFile);
                        if (string.IsNullOrWhiteSpace(json))
                            continue;

                        foreach (string candidate in ParsePaths(json))
                        {
                            if (!File.Exists(candidate))
                                continue;

                            string full = Path.GetFullPath(candidate);
                            if (!paths.Contains(full, StringComparer.OrdinalIgnoreCase))
                                paths.Add(full);
                        }
                    }

                    ExecutionLogger.Info(
                        $"Notepad recent files loaded paths={paths.Count}", "状況記録", "5");
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn(
                        $"Notepad recent files could not be read: {ex.Message}", "状況記録", "5");
                }

                cachedPaths = paths;
                return paths;
            }
        }

        private static IEnumerable<string> EnumerateSettingsFiles()
        {
            string packagesDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages");
            if (!Directory.Exists(packagesDirectory))
                yield break;

            string[] packageDirectories;
            try
            {
                packageDirectories = Directory.GetDirectories(
                    packagesDirectory, PackageFolderPattern, SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Notepad settings location could not be listed: {ex.Message}", "状況記録", "5");
                yield break;
            }

            foreach (string packageDirectory in packageDirectories)
            {
                string settingsFile = Path.Combine(packageDirectory, "Settings", "settings.dat");
                if (File.Exists(settingsFile))
                    yield return settingsFile;
            }
        }

        /// <summary>
        /// メモ帳が掴んだままの設定を、読み取り専用で借りて「最近使ったファイル」を取り出す。
        /// 値の末尾には保存時刻が付くため、一覧の部分だけを切り出す。
        /// </summary>
        private static string? ReadRecentFilesJson(string settingsFile)
        {
            IntPtr rootKey = IntPtr.Zero;
            IntPtr stateKey = IntPtr.Zero;
            try
            {
                int loadResult = RegLoadAppKeyW(settingsFile, out rootKey, KeyRead, 0, 0);
                if (loadResult != 0)
                {
                    ExecutionLogger.Info(
                        $"Notepad settings could not be opened path=\"{settingsFile}\" result={loadResult}",
                        "状況記録", "5");
                    return null;
                }

                if (RegOpenKeyExW(rootKey, "LocalState", 0, KeyRead, out stateKey) != 0)
                    return null;

                var buffer = new byte[64 * 1024];
                int length = buffer.Length;
                if (RegQueryValueExW(stateKey, RecentFilesValueName, IntPtr.Zero, out _, buffer, ref length) != 0)
                    return null;

                string text = Encoding.Unicode.GetString(buffer, 0, Math.Max(0, Math.Min(length, buffer.Length)));
                int start = text.IndexOf('[');
                int end = text.LastIndexOf(']');
                return start >= 0 && end > start ? text[start..(end + 1)] : null;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Notepad settings read failed path=\"{settingsFile}\": {ex.Message}", "状況記録", "5");
                return null;
            }
            finally
            {
                if (stateKey != IntPtr.Zero)
                    RegCloseKey(stateKey);
                if (rootKey != IntPtr.Zero)
                    RegCloseKey(rootKey);
            }
        }

        private static List<string> ParsePaths(string json)
        {
            var paths = new List<string>();
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                    return paths;

                foreach (var item in document.RootElement.EnumerateArray())
                {
                    string? path = item.GetString();
                    if (!string.IsNullOrWhiteSpace(path))
                        paths.Add(path);
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Notepad recent files could not be parsed: {ex.Message}", "状況記録", "5");
            }

            return paths;
        }
    }
}
