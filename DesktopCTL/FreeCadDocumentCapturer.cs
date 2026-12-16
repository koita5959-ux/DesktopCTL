using System.Xml.Linq;

namespace DesktopCTL
{
    internal static class FreeCadDocumentCapturer
    {
        public static string? GetDocumentPath(string windowTitle)
        {
            if (string.IsNullOrWhiteSpace(windowTitle))
                return null;

            var recentPath = RecentDocumentCapturer.GetDocumentPath(windowTitle);
            if (!string.IsNullOrWhiteSpace(recentPath) &&
                recentPath.EndsWith(".FCStd", StringComparison.OrdinalIgnoreCase))
            {
                return recentPath;
            }

            string configRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "FreeCAD");
            if (!Directory.Exists(configRoot))
                return null;

            try
            {
                foreach (var configPath in Directory.EnumerateFiles(
                             configRoot, "user.cfg", SearchOption.AllDirectories)
                         .OrderByDescending(File.GetLastWriteTimeUtc))
                {
                    var document = XDocument.Load(configPath);
                    var candidates = document.Descendants()
                        .Where(element => element.Name.LocalName == "FCText")
                        .Select(element => element.Value?.Trim())
                        .Where(path => !string.IsNullOrWhiteSpace(path))
                        .Select(path => path!.Replace('/', Path.DirectorySeparatorChar));

                    foreach (var candidate in candidates)
                    {
                        if (!candidate.EndsWith(".FCStd", StringComparison.OrdinalIgnoreCase) ||
                            !File.Exists(candidate))
                        {
                            continue;
                        }

                        if (windowTitle.Contains(
                                Path.GetFileNameWithoutExtension(candidate),
                                StringComparison.OrdinalIgnoreCase))
                        {
                            return Path.GetFullPath(candidate);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"FreeCAD document path取得失敗 title=\"{windowTitle}\": {ex.Message}",
                    "状況記録", "5", "freecad");
            }

            return null;
        }
    }
}