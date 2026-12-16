using System.Xml.Linq;

namespace DesktopCTL
{
    internal static class LibreOfficeDocumentCapturer
    {
        public static string? GetDocumentPath(string windowTitle, string? commandLinePath)
        {
            if (PathMatchesWindowTitle(commandLinePath, windowTitle))
                return Path.GetFullPath(commandLinePath!);

            var recentPath = RecentDocumentCapturer.GetDocumentPath(windowTitle);
            if (PathMatchesWindowTitle(recentPath, windowTitle))
                return Path.GetFullPath(recentPath!);

            string historyPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "LibreOffice", "4", "user", "registrymodifications.xcu");
            if (!File.Exists(historyPath))
                return null;

            try
            {
                var document = XDocument.Load(historyPath);
                foreach (var node in document.Descendants()
                             .Where(element => element.Name.LocalName == "node"))
                {
                    var nameAttribute = node.Attributes()
                        .FirstOrDefault(attribute => attribute.Name.LocalName == "name");
                    string? uriText = nameAttribute?.Value;
                    if (string.IsNullOrWhiteSpace(uriText) ||
                        !Uri.TryCreate(uriText, UriKind.Absolute, out var uri) ||
                        !uri.IsFile)
                    {
                        continue;
                    }

                    string candidate = uri.LocalPath;
                    if (PathMatchesWindowTitle(candidate, windowTitle))
                        return Path.GetFullPath(candidate);
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"LibreOffice document history取得失敗 title=\"{windowTitle}\": {ex.Message}",
                    "状況記録", "5", "soffice");
            }

            return null;
        }

        private static bool PathMatchesWindowTitle(string? path, string windowTitle)
        {
            if (string.IsNullOrWhiteSpace(path) ||
                string.IsNullOrWhiteSpace(windowTitle) ||
                !File.Exists(path))
            {
                return false;
            }

            string fileName = Path.GetFileName(path);
            return !string.IsNullOrWhiteSpace(fileName) &&
                   WindowClassifier.TitleContainsFileName(windowTitle, fileName);
        }
    }
}