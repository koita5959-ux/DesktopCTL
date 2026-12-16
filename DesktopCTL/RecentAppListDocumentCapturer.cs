using System.Text;
using System.Text.RegularExpressions;

namespace DesktopCTL
{
    /// <summary>
    /// Windowsの「最近使った項目」のうち、アプリごとにまとめられている一覧から、
    /// 見出しと一致する実在ファイルを取り出す。
    ///
    /// <see cref="RecentDocumentCapturer"/>が見ているのは同じ「最近使った項目」でも
    /// 個別のショートカットの方で、アプリごとのまとまりは別に保存されている。
    /// 画面からもプロセスからも場所を取れないウィンドウ（フォトの編集画面など）でも、
    /// こちらには開いた実パスが残っていることがある（2026-09-22実機確認）。
    ///
    /// 突き合わせ方は既存の経路と同じで、ファイル名が見出しに含まれ、かつ実在する
    /// ものだけを採る。同じファイル名の実在パスが複数見つかった場合はどれか決められ
    /// ないため、推測で採らずに見送る。
    /// </summary>
    internal static class RecentAppListDocumentCapturer
    {
        private const int MaxScannedLists = 60;
        private const long MaxListSizeBytes = 16 * 1024 * 1024;

        // 一覧はアプリごとのまとまりとして保存され、中身はWindowsの内部形式だが、
        // 実パスはそのままの文字列で含まれる。ドライブ名またはネットワーク上の
        // 場所で始まり、区切り文字で終わるものだけを取り出す。
        private static readonly Regex PathPattern = new(
            @"(?:[A-Za-z]:\\|\\\\[^\\\x00-\x1f]+\\)[^\x00-\x1f*?""<>|]{1,240}\.[A-Za-z0-9]{1,8}(?=\x00|$)",
            RegexOptions.Compiled);

        public static string? GetDocumentPath(string windowTitle, string? targetApp = null)
        {
            if (string.IsNullOrWhiteSpace(windowTitle))
                return null;

            string recentDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Recent);
            string listDirectory = Path.Combine(recentDirectory, "AutomaticDestinations");
            if (!Directory.Exists(listDirectory))
            {
                ExecutionLogger.Info(
                    $"Recent app list match failed: directory missing path=\"{listDirectory}\" title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return null;
            }

            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int scanned = 0;

            foreach (string listPath in EnumerateLists(listDirectory))
            {
                scanned++;
                foreach (string candidate in ExtractPaths(listPath))
                {
                    string fileName = Path.GetFileName(candidate);
                    if (string.IsNullOrWhiteSpace(fileName) ||
                        !WindowClassifier.TitleContainsFileName(windowTitle, fileName))
                        continue;

                    if (!File.Exists(candidate))
                        continue;

                    matches.Add(Path.GetFullPath(candidate));
                }
            }

            if (matches.Count == 1)
            {
                string matched = matches.First();
                ExecutionLogger.Info(
                    $"Recent app list match succeeded scanned={scanned} target=\"{matched}\" title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return matched;
            }

            if (matches.Count > 1)
            {
                ExecutionLogger.Info(
                    $"Recent app list match ambiguous scanned={scanned} candidates={matches.Count} " +
                    $"title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return null;
            }

            ExecutionLogger.Info(
                $"Recent app list match failed: no filename matched scanned={scanned} title=\"{windowTitle}\"",
                "状況記録", "5", targetApp);
            return null;
        }

        private static IEnumerable<string> EnumerateLists(string listDirectory)
        {
            List<FileInfo> files;
            try
            {
                files = new DirectoryInfo(listDirectory)
                    .EnumerateFiles("*.automaticDestinations-ms")
                    .Where(file => file.Length > 0 && file.Length <= MaxListSizeBytes)
                    .OrderByDescending(file => file.LastWriteTimeUtc)
                    .Take(MaxScannedLists)
                    .ToList();
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Recent app list enumeration failed path=\"{listDirectory}\": {ex.Message}",
                    "状況記録", "5");
                yield break;
            }

            foreach (var file in files)
                yield return file.FullName;
        }

        private static IEnumerable<string> ExtractPaths(string listPath)
        {
            string text;
            try
            {
                text = Encoding.Unicode.GetString(File.ReadAllBytes(listPath));
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Recent app list read failed path=\"{listPath}\": {ex.Message}",
                    "状況記録", "5");
                yield break;
            }

            foreach (Match match in PathPattern.Matches(text))
                yield return match.Value;
        }
    }
}
