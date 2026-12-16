using System.Text.Json;

namespace DesktopCTL
{
    internal static class VisualStudioCodeWorkspaceCapturer
    {
        private static readonly HashSet<string> SupportedProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "VSCodium", "Code", "Code - Insiders"
        };

        public static string? GetWorkspacePath(string processName, string processPath, string windowTitle)
        {
            if (!SupportedProcesses.Contains(processName))
                return null;

            foreach (var storagePath in GetStoragePaths(processName, processPath))
            {
                string? workspacePath = ReadMatchingWorkspace(storagePath, windowTitle, processName);
                if (!string.IsNullOrWhiteSpace(workspacePath))
                    return workspacePath;
            }

            return null;
        }

        private static IEnumerable<string> GetStoragePaths(string processName, string processPath)
        {
            string? applicationDirectory = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrWhiteSpace(applicationDirectory))
            {
                yield return Path.Combine(
                    applicationDirectory,
                    "data", "user-data", "User", "globalStorage", "storage.json");
            }

            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string productFolder = processName.Equals("VSCodium", StringComparison.OrdinalIgnoreCase)
                ? "VSCodium"
                : processName.Equals("Code - Insiders", StringComparison.OrdinalIgnoreCase)
                    ? "Code - Insiders"
                    : "Code";

            yield return Path.Combine(
                roaming,
                productFolder,
                "User", "globalStorage", "storage.json");
        }

        private static string? ReadMatchingWorkspace(string storagePath, string windowTitle, string processName)
        {
            if (!File.Exists(storagePath))
                return null;

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(storagePath));
                var candidates = new List<string>();
                JsonElement root = document.RootElement;

                if (root.TryGetProperty("windowsState", out JsonElement windowsState) &&
                    windowsState.TryGetProperty("lastActiveWindow", out JsonElement lastActiveWindow))
                {
                    AddWorkspaceCandidate(lastActiveWindow, candidates);
                }

                if (root.TryGetProperty("backupWorkspaces", out JsonElement backupWorkspaces) &&
                    backupWorkspaces.TryGetProperty("folders", out JsonElement folders) &&
                    folders.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement folder in folders.EnumerateArray())
                        AddWorkspaceCandidate(folder, candidates);
                }

                return candidates
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault(path => WindowTitleMatches(path, windowTitle));
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"VS Code系workspace取得失敗 storage=\"{storagePath}\": {ex.Message}",
                    "状況記録", "5", processName);
                return null;
            }
        }

        private static void AddWorkspaceCandidate(JsonElement element, List<string> candidates)
        {
            foreach (string propertyName in new[] { "folder", "folderUri", "workspace" })
            {
                if (!element.TryGetProperty(propertyName, out JsonElement value) ||
                    value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string? converted = ConvertWorkspaceValue(value.GetString());
                if (!string.IsNullOrWhiteSpace(converted))
                    candidates.Add(converted);
            }
        }

        private static string? ConvertWorkspaceValue(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && uri.IsFile)
            {
                string localPath = Uri.UnescapeDataString(uri.LocalPath);
                if (localPath.Length >= 3 &&
                    localPath[0] == '/' &&
                    char.IsLetter(localPath[1]) &&
                    localPath[2] == ':')
                {
                    localPath = localPath[1..];
                }
                return Path.GetFullPath(localPath);
            }

            if (Path.IsPathFullyQualified(value))
                return Path.GetFullPath(value);

            return null;
        }

        private static bool WindowTitleMatches(string workspacePath, string windowTitle)
        {
            string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(workspacePath));
            return !string.IsNullOrWhiteSpace(name) &&
                   windowTitle.Contains(name, StringComparison.OrdinalIgnoreCase);
        }
    }
}
