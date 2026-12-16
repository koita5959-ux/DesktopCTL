using System.Diagnostics;
using System.Text;
using System.Xml.Linq;

namespace DesktopCTL
{
    /// <summary>
    /// 実行中のOneNoteから、いま表示しているセクションのファイルパスを取得する。
    ///
    /// OneNoteは1つの文書ファイルを開くのではなく、ノートブック（フォルダー）の中の
    /// セクション（.oneファイル）の中のページ、という階層を表示する。この階層のうち
    /// ファイルとして実体があるのはセクションで、そのパスを実行ファイルへ渡すと
    /// 同じセクションが開く（2026-09-20 OneNote 2019 / Windows 11で実機確認）。
    ///
    /// 階層の問い合わせはOneNote側の型情報が32ビット側にしか登録されておらず、
    /// 64ビットのStartForm本体からは直接呼び出せない。応答待ちで固まり得る外部読み取りを
    /// 子プロセスで行うという既定の方針（TabConsolidator参照）に合わせ、
    /// Windows PowerShellの子プロセス経由で取得し、時間切れでは確実に終了させる。
    /// </summary>
    internal static class OneNoteSectionCapturer
    {
        private const string OneNoteNamespace = "http://schemas.microsoft.com/office/onenote/2013/onenote";

        /// <summary>階層すべて（ページまで）を要求する区分。</summary>
        private const int HierarchyScopePages = 4;

        /// <summary>2013形式の階層。OneNote 2016/2019はこの形式を返す。</summary>
        private const int HierarchySchema2013 = 2;

        public static bool IsSupportedProcess(string processName) =>
            processName.Equals("ONENOTE", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 子プロセスの起動とOneNoteへの接続に、負荷が重なった実機で4.4秒かかった
        /// （2026-09-20実機確認）。共通の4秒では毎回わずかに間に合わないため、
        /// この読み取りだけ余裕を持たせる。打ち切りは子プロセスを終了させる側で一度だけ行い、
        /// 同じ役目の制限を二重に置かない。
        /// </summary>
        private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

        public static string? GetSectionPath(
            string processName, int windowCount, CancellationToken cancellationToken = default)
        {
            if (!IsSupportedProcess(processName))
                return null;

            return GetSectionPathCore(processName, cancellationToken);
        }

        private static string? GetSectionPathCore(string processName, CancellationToken cancellationToken)
        {
            string? hierarchyXml = ReadHierarchyXml(processName, cancellationToken);
            if (string.IsNullOrWhiteSpace(hierarchyXml))
                return null;

            try
            {
                XNamespace ns = OneNoteNamespace;
                var viewedSection = XDocument.Parse(hierarchyXml)
                    .Descendants(ns + "Section")
                    .FirstOrDefault(section =>
                        string.Equals((string?)section.Attribute("isCurrentlyViewed"), "true",
                            StringComparison.OrdinalIgnoreCase));

                string path = (string?)viewedSection?.Attribute("path") ?? string.Empty;
                bool usable = !string.IsNullOrWhiteSpace(path)
                    && Path.IsPathFullyQualified(path)
                    && File.Exists(path);

                ExecutionLogger.Info(
                    $"OneNote section path読み取り process={processName} " +
                    $"hierarchyLength={hierarchyXml.Length} viewedSection={(viewedSection is null ? "none" : "found")} " +
                    $"path=\"{path}\" usable={usable}",
                    "状況記録", "5", processName);

                return usable ? Path.GetFullPath(path) : null;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"OneNote section path解析失敗 process={processName}: {ex.Message}",
                    "状況記録", "5", processName);
                return null;
            }
        }

        /// <summary>
        /// 子プロセスでOneNoteへ問い合わせ、ノートブックの階層を表す内容を受け取る。
        /// </summary>
        private static string? ReadHierarchyXml(string processName, CancellationToken cancellationToken)
        {
            string script =
                "$ErrorActionPreference='Stop';" +
                // 受け取り側はUTF-8で読む。指定しないと日本語を含むパスが文字化けし、
                // 実在しないパスとして捨てられる（2026-09-20実機確認）。
                "[Console]::OutputEncoding=[System.Text.Encoding]::UTF8;" +
                "$app=New-Object -ComObject OneNote.Application;" +
                "$xml='';" +
                $"$app.GetHierarchy('',{HierarchyScopePages},[ref]$xml,{HierarchySchema2013});" +
                "[Console]::Out.Write($xml)";

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System),
                    "WindowsPowerShell", "v1.0", "powershell.exe"),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-OutputFormat");
            psi.ArgumentList.Add("Text");
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));

            Process? process = null;
            try
            {
                process = Process.Start(psi);
                if (process is null)
                    return null;

                var output = process.StandardOutput.ReadToEndAsync();
                if (!WaitForExit(process, cancellationToken))
                {
                    ExecutionLogger.Warn(
                        $"OneNote section path取得を時間切れで打ち切り process={processName} probePid={process.Id}",
                        "状況記録", "5", processName);
                    try { process.Kill(); } catch { }
                    return null;
                }

                return output.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn(
                    $"OneNote section path取得失敗 process={processName}: {ex.Message}",
                    "状況記録", "5", processName);
                try { if (process is not null && !process.HasExited) process.Kill(); } catch { }
                return null;
            }
            finally
            {
                process?.Dispose();
            }
        }

        /// <summary>
        /// 待っている間も利用者の中止に応答する。中止された場合は時間切れと同じ扱いにする。
        /// </summary>
        private static bool WaitForExit(Process process, CancellationToken cancellationToken)
        {
            var deadline = DateTime.UtcNow + ReadTimeout;
            while (DateTime.UtcNow < deadline)
            {
                if (cancellationToken.IsCancellationRequested)
                    return false;
                if (process.WaitForExit(200))
                    return true;
            }
            return false;
        }
    }
}
