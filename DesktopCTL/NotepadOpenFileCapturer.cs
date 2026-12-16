using System.Management;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopCTL
{
    /// <summary>
    /// 今のメモ帳が開いているファイルの場所を、メモ帳自身の起動情報から取り出す。
    ///
    /// 新しいメモ帳は、ファイルを開くたびに受け渡し役のプロセスと本体のプロセスが
    /// 動き、どちらかの起動情報に開いたファイルの場所が入る。受け渡し役には場所が
    /// そのまま入り、本体には折りたたまれた控えとして入る（2026-09-23実機確認：
    /// メモ帳 11.2606.15.0 で、2つのファイルを開いた状態から両方の場所を取得）。
    /// 窓がタブでまとまっても、開いている間はそれぞれのプロセスが残る。
    ///
    /// ウィンドウ本体の起動情報だけを見る経路では、複数の窓が1つのプロセスを共有
    /// するため1件しか取れない。ここでは動いているメモ帳のプロセス全体から候補を
    /// 集め、見出しのファイル名と一致し、実在し、候補が1つに決まるものだけを採る。
    /// Windowsの「最近使った項目」の記録がオフでも残る。
    /// </summary>
    internal static class NotepadOpenFileCapturer
    {
        private const string SessionArgumentMarker = "/SESSION:";

        // 拡張子で終わらないファイル名（services など）も対象になるため、
        // 拡張子を手がかりにしない。取り出した候補は呼び出し側で実在を確かめる。
        private static readonly Regex PathPattern = new(
            @"(?:[A-Za-z]:\\|\\\\[^\\\x00-\x1f]+\\)[^\x00-\x1f*?""<>|]{1,240}",
            RegexOptions.Compiled);

        // 起動情報の読み取りはウィンドウの数だけ繰り返すと重いため、
        // 1回の状況抽出で一度だけ集め、以降は集めた一覧を使う。
        private static readonly object CacheLock = new();
        private static List<string>? cachedPaths;

        /// <summary>状況抽出の開始時に呼び、前回集めた一覧を捨てる。</summary>
        public static void ResetCache()
        {
            lock (CacheLock)
                cachedPaths = null;
        }

        public static string? GetDocumentPath(string processName, string windowTitle, string? targetApp = null)
        {
            if (!WindowClassifier.IsNotepadProcess(processName) || string.IsNullOrWhiteSpace(windowTitle))
                return null;

            List<string> openPaths = GetOpenFilePaths();

            var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string candidate in openPaths)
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
                    $"Notepad open file match succeeded candidates={openPaths.Count} target=\"{matched}\" " +
                    $"title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return matched;
            }

            if (matches.Count > 1)
            {
                ExecutionLogger.Info(
                    $"Notepad open file match ambiguous candidates={matches.Count} title=\"{windowTitle}\"",
                    "状況記録", "5", targetApp);
                return null;
            }

            ExecutionLogger.Info(
                $"Notepad open file match failed: no filename matched candidates={openPaths.Count} " +
                $"title=\"{windowTitle}\"",
                "状況記録", "5", targetApp);
            return null;
        }

        private static List<string> GetOpenFilePaths()
        {
            lock (CacheLock)
            {
                if (cachedPaths != null)
                    return cachedPaths;

                var paths = new List<string>();
                int processCount = 0;
                try
                {
                    using var searcher = new ManagementObjectSearcher(
                        "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'Notepad.exe'");
                    using var collection = searcher.Get();

                    foreach (ManagementObject item in collection)
                    {
                        processCount++;
                        string? commandLine = item["CommandLine"]?.ToString();
                        if (string.IsNullOrWhiteSpace(commandLine))
                            continue;

                        foreach (string candidate in ExtractPaths(commandLine))
                        {
                            if (!File.Exists(candidate))
                                continue;

                            string full = Path.GetFullPath(candidate);
                            if (!paths.Contains(full, StringComparer.OrdinalIgnoreCase))
                                paths.Add(full);
                        }
                    }

                    ExecutionLogger.Info(
                        $"Notepad open files collected processes={processCount} paths={paths.Count}",
                        "状況記録", "5");
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Warn(
                        $"Notepad open files could not be collected: {ex.Message}", "状況記録", "5");
                }

                cachedPaths = paths;
                return paths;
            }
        }

        private static IEnumerable<string> ExtractPaths(string commandLine)
        {
            // 実行ファイル自身の場所は対象にしない。
            string arguments = commandLine;
            if (arguments.StartsWith('"'))
            {
                int closeQuote = arguments.IndexOf('"', 1);
                arguments = closeQuote > 0 && closeQuote + 1 < arguments.Length
                    ? arguments[(closeQuote + 1)..]
                    : string.Empty;
            }

            if (string.IsNullOrWhiteSpace(arguments))
                yield break;

            // 受け渡し役のプロセスは、場所をそのまま持っている。引用符で囲まれた
            // 指定をそのまま候補にし、囲みが無い場合に備えて拾い出しも行う。
            string plainArgument = arguments.Trim().Trim('"').Trim();
            if (plainArgument.Length > 0)
                yield return plainArgument;

            foreach (Match match in PathPattern.Matches(arguments))
                yield return match.Value.Trim().Trim('"').Trim();

            // 本体のプロセスは、折りたたまれた控えの中に場所を持っている。
            int markerIndex = arguments.IndexOf(SessionArgumentMarker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
                yield break;

            string encoded = arguments[(markerIndex + SessionArgumentMarker.Length)..].Trim().Trim('"');
            int separator = encoded.IndexOf(' ');
            if (separator > 0)
                encoded = encoded[..separator];

            string decoded;
            try
            {
                decoded = Encoding.Unicode.GetString(Convert.FromBase64String(encoded));
            }
            catch (Exception ex)
            {
                ExecutionLogger.Info(
                    $"Notepad session argument could not be decoded: {ex.Message}", "状況記録", "5");
                yield break;
            }

            foreach (Match match in PathPattern.Matches(decoded))
                yield return match.Value.Trim();
        }
    }
}
