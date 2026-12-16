using Microsoft.Data.Sqlite;

namespace DesktopCTL
{
    internal static class ChromiumHistoryUrlCapturer
    {
        public static string? GetUrl(string processName, string windowTitle)
        {
            string? pageTitle = GetPageTitle(processName, windowTitle);
            string? userDataPath = GetUserDataPath(processName);
            if (string.IsNullOrWhiteSpace(pageTitle) || string.IsNullOrWhiteSpace(userDataPath))
            {
                // 2026-09-21診断強化：空振りしたことだけでなく、どこで止まったかを残す。
                // 見出しから題名を切り出せない場合と、保存場所が分からない場合を区別する。
                ExecutionLogger.Info(
                    $"Browser history URL lookup skipped process={processName} " +
                    $"reason={(string.IsNullOrWhiteSpace(pageTitle) ? "page-title-not-derived" : "user-data-path-unknown")} " +
                    $"windowTitle=\"{windowTitle}\"",
                    "状況記録", "4", processName);
                return null;
            }

            int checkedHistoryFiles = 0;
            try
            {
                foreach (string historyPath in EnumerateHistoryPaths(userDataPath))
                {
                    checkedHistoryFiles++;
                    string? url = ReadMatchingUrl(historyPath, pageTitle, processName);
                    if (!string.IsNullOrWhiteSpace(url))
                        return url;
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Browser history URL capture failed process={processName}: {ex.Message}",
                    "状況記録", "4", processName);
                return null;
            }

            // 2026-09-21診断強化：題名は切り出せたが履歴に一致が無かった場合を、
            // 読み取りそのものの失敗と区別できるようにする。
            ExecutionLogger.Info(
                $"Browser history URL lookup no match process={processName} " +
                $"pageTitle=\"{pageTitle}\" checkedHistoryFiles={checkedHistoryFiles}",
                "状況記録", "4", processName);
            return null;
        }

        private static string? GetUserDataPath(string processName)
        {
            string localAppData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);

            if (processName.Equals("brave", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(
                    localAppData,
                    "BraveSoftware",
                    "Brave-Browser",
                    "User Data");
            }

            if (processName.Equals("vivaldi", StringComparison.OrdinalIgnoreCase))
            {
                return Path.Combine(localAppData, "Vivaldi", "User Data");
            }

            return null;
        }

        private static string? GetPageTitle(string processName, string windowTitle)
        {
            if (string.IsNullOrWhiteSpace(windowTitle))
                return null;

            string suffix = processName.Equals("brave", StringComparison.OrdinalIgnoreCase)
                ? " - Brave"
                : " - Vivaldi";

            return windowTitle.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                ? windowTitle[..^suffix.Length].Trim()
                : null;
        }

        private static IEnumerable<string> EnumerateHistoryPaths(string userDataPath)
        {
            if (!Directory.Exists(userDataPath))
                yield break;

            foreach (string profilePath in Directory.EnumerateDirectories(userDataPath))
            {
                string profileName = Path.GetFileName(profilePath);
                if (!profileName.Equals("Default", StringComparison.OrdinalIgnoreCase) &&
                    !profileName.StartsWith("Profile ", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string historyPath = Path.Combine(profilePath, "History");
                if (File.Exists(historyPath))
                    yield return historyPath;
            }
        }

        private static string? ReadMatchingUrl(string historyPath, string pageTitle, string processName)
        {
            string tempPath = Path.Combine(
                Path.GetTempPath(),
                $"DesktopCTL-history-{Guid.NewGuid():N}.db");

            try
            {
                File.Copy(historyPath, tempPath, true);

                using var connection = new SqliteConnection(
                    new SqliteConnectionStringBuilder
                    {
                        DataSource = tempPath,
                        Mode = SqliteOpenMode.ReadOnly,
                        Pooling = false
                    }.ToString());
                connection.Open();

                using var command = connection.CreateCommand();
                command.CommandText =
                    "SELECT url FROM urls " +
                    "WHERE title = $title " +
                    "ORDER BY last_visit_time DESC LIMIT 1";
                command.Parameters.AddWithValue("$title", pageTitle);

                return command.ExecuteScalar() as string;
            }
            catch (Exception ex)
            {
                // 2026-09-21診断強化：ここは黙って空を返していたため、履歴に一致が
                // 無かったのか、控えの作成や読み取りに失敗したのかが分からなかった。
                ExecutionLogger.Warn(
                    $"Browser history read failed process={processName} " +
                    $"history=\"{historyPath}\": {ex.Message}",
                    "状況記録", "4", processName);
                return null;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }
    }
}
