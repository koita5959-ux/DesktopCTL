using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DesktopCTL
{
    /// <summary>
    /// アプリの「開く」「名前を付けて保存」画面で選んだファイルの履歴から、
    /// 見出しと一致する実在ファイルを取り出す。
    ///
    /// <see cref="RecentDocumentCapturer"/>と<see cref="RecentAppListDocumentCapturer"/>が
    /// 見ているWindowsの「最近使った項目」は、利用者設定でオフにできる。この履歴は
    /// その設定とは別に残るため、記録がオフの端末でも場所を取れる場合がある
    /// （2026-09-23実機確認：記録がオフのPCで、拡張子ごとの履歴から実パスを取得できた）。
    ///
    /// 突き合わせ方は既存の経路と同じで、ファイル名が見出しに含まれ、かつ実在する
    /// ものだけを採る。同じファイル名の実在パスが複数見つかった場合はどれか決められ
    /// ないため、推測で採らずに見送る。
    /// </summary>
    internal static class FileDialogHistoryCapturer
    {
        private const string HistoryKeyPath =
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\ComDlg32\OpenSavePidlMRU";
        private const string MruOrderValueName = "MRUListEx";
        private const int MaxScannedEntries = 400;

        // 履歴は場所そのものでなくWindows内部の項目表現で保存されているため、
        // Windowsへ実パスへの変換を依頼する。フォルダーの項目は変換後に実在
        // ファイルでないものとして落ちる。
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SHGetPathFromIDListW(IntPtr itemIdList, StringBuilder path);

        // 履歴の読み直しはウィンドウの数だけ繰り返すと重いため、1回の状況抽出で
        // 一度だけ読み、以降は読み終えた一覧を使う。
        private static readonly object CacheLock = new();
        private static List<string>? cachedPaths;

        /// <summary>状況抽出の開始時に呼び、前回読んだ一覧を捨てる。</summary>
        public static void ResetCache()
        {
            lock (CacheLock)
                cachedPaths = null;
        }

        public static string? GetDocumentPath(string windowTitle, string? targetApp = null)
        {
            if (string.IsNullOrWhiteSpace(windowTitle))
                return null;

            List<string> historyPaths = GetHistoryPaths();
            int scanned = historyPaths.Count;

            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string candidate in historyPaths)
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
                    $"File dialog history match succeeded scanned={scanned} target=\"{matched}\" " +
                    $"title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return matched;
            }

            if (matches.Count > 1)
            {
                ExecutionLogger.Info(
                    $"File dialog history match ambiguous scanned={scanned} candidates={matches.Count} " +
                    $"title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return null;
            }

            ExecutionLogger.Info(
                $"File dialog history match failed: no filename matched scanned={scanned} " +
                $"title=\"{windowTitle}\"",
                "状況記録", "5", targetApp);
            return null;
        }

        private static List<string> GetHistoryPaths()
        {
            lock (CacheLock)
            {
                if (cachedPaths != null)
                    return cachedPaths;

                var paths = new List<string>();
                try
                {
                    using RegistryKey? historyKey = Registry.CurrentUser.OpenSubKey(HistoryKeyPath);
                    if (historyKey == null)
                    {
                        ExecutionLogger.Info(
                            "File dialog history not available", "状況記録", "5");
                        cachedPaths = paths;
                        return paths;
                    }

                    int scanned = 0;
                    foreach (string groupName in historyKey.GetSubKeyNames())
                    {
                        using RegistryKey? groupKey = historyKey.OpenSubKey(groupName);
                        if (groupKey == null)
                            continue;

                        foreach (string valueName in groupKey.GetValueNames())
                        {
                            if (scanned >= MaxScannedEntries)
                                break;

                            // 各まとまりには項目表現でない並び順の控えが1件ある。これを変換へ
                            // 渡すとWindowsが範囲外を読み、アプリごと異常終了する
                            // （2026-09-24実機：同じリストの復元を続けて実行すると落ちた）。
                            if (valueName.Equals(MruOrderValueName, StringComparison.OrdinalIgnoreCase))
                                continue;

                            if (groupKey.GetValue(valueName) is not byte[] itemIdList || itemIdList.Length == 0)
                                continue;

                            scanned++;

                            string? candidate = ResolvePath(itemIdList);
                            if (string.IsNullOrWhiteSpace(candidate) || !File.Exists(candidate))
                                continue;

                            paths.Add(Path.GetFullPath(candidate));
                        }
                    }

                    ExecutionLogger.Info(
                        $"File dialog history loaded entries={paths.Count} scanned={scanned}",
                        "状況記録", "5");
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn(
                        $"File dialog history could not be read: {ex.Message}", "状況記録", "5");
                }

                cachedPaths = paths;
                return paths;
            }
        }

        private static string? ResolvePath(byte[] itemIdList)
        {
            IntPtr buffer = Marshal.AllocHGlobal(itemIdList.Length);
            try
            {
                Marshal.Copy(itemIdList, 0, buffer, itemIdList.Length);
                var path = new StringBuilder(260);
                return SHGetPathFromIDListW(buffer, path) ? path.ToString() : null;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"File dialog history entry could not be resolved: {ex.Message}",
                    "状況記録", "5");
                return null;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        /// <summary>
        /// Windowsの「最近使った項目」を記録する設定が有効かどうか。
        /// オフの端末では、その記録に頼る経路がどれも空になるため、
        /// 場所を取れなかった理由として利用者へ添える。
        /// </summary>
        public static bool IsWindowsRecentRecordingEnabled()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
                object? value = key?.GetValue("Start_TrackDocs");
                if (value is int tracked)
                    return tracked != 0;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Recent recording setting could not be read: {ex.Message}", "状況記録", "5");
            }

            // 既定は有効。読めない場合は有効とみなし、余計な知らせを出さない。
            return true;
        }
    }
}
