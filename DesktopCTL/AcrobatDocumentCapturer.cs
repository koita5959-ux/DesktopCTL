using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DesktopCTL
{
    /// <summary>
    /// Acrobat（Acrobat.exe）のウィンドウで開いている文書の完全パスを取得する。
    /// Acrobatは文書内の表題をタイトルに出すことがあり、タイトルからはファイルを特定できない。
    /// 1. 起動中のAcrobatへ自動操作の窓口(AcroExch.App)で接続し、タイトルが一致する文書のファイル名を得る。
    ///    Acrobatが返すのはファイル名だけで、置き場所は返さない（2026-09-19 Acrobat 10.0 / Windows 10で確認）
    /// 2. Acrobat自身の最近使ったファイルの記録から、同じファイル名の完全パス候補を集める
    /// 3. 候補のうち、このAcrobatプロセスが使用中だとWindowsが答えるものが1つだけなら採用する。
    ///    同じファイル名が別フォルダーにもある場合があるため（同日実機で確認）、名前だけで確定しない
    /// </summary>
    internal static class AcrobatDocumentCapturer
    {
        public static string? GetDocumentPath(string processName, int processId, string windowTitle, int windowCount, CancellationToken cancellationToken = default)
        {
            if (!processName.Equals("Acrobat", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(windowTitle))
            {
                return null;
            }

            return CaptureTimeout.Run(
                $"AcrobatDocumentCapturer.GetDocumentPath({processName})",
                () => GetDocumentPathCore(processName, processId, windowTitle),
                CaptureTimeout.TimeoutFor(windowCount),
                cancellationToken,
                "状況記録", "5", processName);
        }

        private static string? GetDocumentPathCore(string processName, int processId, string windowTitle)
        {
            try
            {
                string? fileName = GetFileNameFromAcrobat(windowTitle);
                if (string.IsNullOrWhiteSpace(fileName))
                    return null;

                var candidates = GetRecentFilePaths()
                    .Where(path => Path.GetFileName(path).Equals(fileName, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var inUse = candidates
                    .Where(path => FileInUseChecker.IsUsedByProcess(path, processId))
                    .ToList();

                ExecutionLogger.Info(
                    $"Acrobat document path lookup process={processName} pid={processId} title=\"{windowTitle}\" " +
                    $"fileName=\"{fileName}\" recentCandidates={candidates.Count} inUse={inUse.Count}",
                    "状況記録", "5", processName);

                return inUse.Count == 1 ? Path.GetFullPath(inUse[0]) : null;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"Acrobat document path取得失敗 process={processName} title=\"{windowTitle}\": {ex.Message}",
                    "状況記録", "5", processName);
                return null;
            }
        }

        /// <summary>
        /// 開いている文書のうち、ウィンドウタイトルと一致する文書のファイル名を返す。
        /// 一致が0件、または別々のファイルに複数一致する場合はnull。
        /// </summary>
        private static string? GetFileNameFromAcrobat(string windowTitle)
        {
            Type? appType = Type.GetTypeFromProgID("AcroExch.App");
            if (appType is null)
                return null;

            object? application = null;
            var matchedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                application = Activator.CreateInstance(appType);
                if (application is null)
                    return null;

                dynamic acrobat = application;
                int count = acrobat.GetNumAVDocs();
                for (int i = 0; i < count; i++)
                {
                    object? avDoc = null;
                    object? pdDoc = null;
                    try
                    {
                        avDoc = acrobat.GetAVDoc(i);
                        if (avDoc is null)
                            continue;

                        dynamic view = avDoc;
                        string title = Convert.ToString(view.GetTitle()) ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(title) ||
                            !(windowTitle.Equals(title, StringComparison.OrdinalIgnoreCase) ||
                              windowTitle.StartsWith(title + " - ", StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }

                        pdDoc = view.GetPDDoc();
                        if (pdDoc is null)
                            continue;

                        dynamic document = pdDoc;
                        string name = Convert.ToString(document.GetFileName()) ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(name))
                            matchedNames.Add(Path.GetFileName(name));
                    }
                    finally
                    {
                        if (pdDoc is not null && Marshal.IsComObject(pdDoc))
                            Marshal.FinalReleaseComObject(pdDoc);
                        if (avDoc is not null && Marshal.IsComObject(avDoc))
                            Marshal.FinalReleaseComObject(avDoc);
                    }
                }
            }
            finally
            {
                if (application is not null && Marshal.IsComObject(application))
                    Marshal.FinalReleaseComObject(application);
            }

            return matchedNames.Count == 1 ? matchedNames.First() : null;
        }

        /// <summary>
        /// HKCU\Software\Adobe\Adobe Acrobat\{版}\AVGeneral\cRecentFiles の記録を完全パスへ直して返す。
        /// 記録は "/H/フォルダー/文書.pdf" の形。ドライブ文字で始まらない形式は推測で変換しない。
        /// </summary>
        private static IEnumerable<string> GetRecentFilePaths()
        {
            using RegistryKey? acrobatRoot = Registry.CurrentUser.OpenSubKey(@"Software\Adobe\Adobe Acrobat");
            if (acrobatRoot is null)
                yield break;

            foreach (string version in acrobatRoot.GetSubKeyNames())
            {
                using RegistryKey? recentFiles = acrobatRoot.OpenSubKey($@"{version}\AVGeneral\cRecentFiles");
                if (recentFiles is null)
                    continue;

                foreach (string entryName in recentFiles.GetSubKeyNames())
                {
                    using RegistryKey? entry = recentFiles.OpenSubKey(entryName);
                    string? recorded = entry?.GetValue("tDIText")?.ToString();
                    if (string.IsNullOrWhiteSpace(recorded) ||
                        recorded.Length < 4 || recorded[0] != '/' || !char.IsLetter(recorded[1]) || recorded[2] != '/')
                    {
                        continue;
                    }

                    string path = $"{recorded[1]}:\\{recorded[3..].Replace('/', '\\')}";
                    if (File.Exists(path))
                        yield return path;
                }
            }
        }
    }
}
