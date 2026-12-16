using Microsoft.Win32;

namespace DesktopCTL
{
    internal static class AdobeRecentDocumentCapturer
    {
        public static string? GetDocumentPath(string processName, string windowTitle)
        {
            if (!processName.Equals("photoshop", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(windowTitle))
            {
                return null;
            }

            const string fileListPath = @"Software\Adobe\MediaBrowser\MRU\Photoshop\FileList";

            try
            {
                using RegistryKey? fileList = Registry.CurrentUser.OpenSubKey(fileListPath);
                if (fileList is null)
                    return null;

                foreach (string subKeyName in fileList.GetSubKeyNames().OrderByDescending(name => name))
                {
                    using RegistryKey? entryKey = fileList.OpenSubKey(subKeyName);
                    string? candidatePath = entryKey?.GetValue(null)?.ToString();
                    if (string.IsNullOrWhiteSpace(candidatePath) || !File.Exists(candidatePath))
                        continue;

                    string fileName = Path.GetFileName(candidatePath);
                    if (!string.IsNullOrWhiteSpace(fileName) &&
                        WindowClassifier.TitleContainsFileName(windowTitle, fileName))
                    {
                        string fullPath = Path.GetFullPath(candidatePath);
                        ExecutionLogger.Info(
                            $"Adobe recent document path matched process={processName} file=\"{fullPath}\"",
                            "状況記録", "5", processName);
                        return fullPath;
                    }
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Adobe recent document lookup failed process={processName} title=\"{windowTitle}\": {ex.Message}",
                    "状況記録", "5", processName);
            }

            return null;
        }
    }
}
