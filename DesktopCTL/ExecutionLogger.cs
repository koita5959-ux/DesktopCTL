using System.Text;

namespace DesktopCTL;

/// <summary>
/// 姉妹アプリStartFormのExecutionLoggerを移植したもの。
/// StartFormは「起動ごとに新規ファイル」が基本だが、DesktopCTLは
/// 「画面の記録→PC再起動→起動時の再現」と別プロセスをまたぐため、
/// このログはユーザーが直接読むのではなく次セッションのAIが原因調査のために読む前提で、
/// 1回のテスト分（画面の記録〜起動時の再現）が1ファイルに連続して残るようにする。
/// current.logへ常に追記し、ローテーション（アーカイブ化）は新しいセッションの開始点
/// でのみ MarkNewSession() を呼んで行う。
/// 書式（[区分][Step工程][対象アプリ]のタグ）はStartFormと揃え、両アプリのログを
/// 同じ読み方で照合できるようにする。
/// </summary>
internal static class ExecutionLogger
{
    private static readonly object Sync = new();
    private const int MaxLogFiles = 20;
    private static readonly TimeSpan MaxLogAge = TimeSpan.FromDays(14);
    private static string? _logFilePath;

    /// <summary>
    /// 開発中の詳しい記録（Detail）を残すか（2026-12-23利用者指示：開発の間は詳しく残し、リリース版では要らない）。
    /// リリース版を作るときは false にする。Info・Warn・Error はこの設定に関係なく残る。
    /// </summary>
    internal static readonly bool DetailEnabled = true;

    private static string LogDirectory => AppPaths.LogsDirectory;

    public static string LogFilePath => EnsureInitialized();

    public static void Initialize()
    {
        EnsureInitialized();
    }

    /// <summary>
    /// 通常起動を経ない子プロセス（ブラウザー等の読み取り役）が、親プロセスと同じログ
    /// ファイルへ直接書き込めるようにする（StartFormと同じ仕組み）。
    /// </summary>
    public static void Attach(string existingLogFilePath)
    {
        lock (Sync)
        {
            _logFilePath = existingLogFilePath;
        }
    }

    public static void Info(string message, string? category = null, string? step = null, string? targetApp = null)
    {
        Write("INFO", message, category, step, targetApp);
    }

    /// <summary>開発中だけ残す詳しい記録。文の組み立てに手間がかかるため、呼ぶ側は関数で渡す。</summary>
    public static void Detail(Func<string> message)
    {
        if (!DetailEnabled) return;
        string text;
        try { text = message(); }
        catch (Exception ex) { text = "詳しい記録を作れなかった " + ex.Message; }
        Write("DETAIL", text);
    }

    public static void Warn(string message, string? category = null, string? step = null, string? targetApp = null)
    {
        Write("WARN", message, category, step, targetApp);
    }

    /// <summary>
    /// 想定と違う動き。結果が正常でも残す（2026-12-26利用者合意：余分な記録より、不測のほうが問題）。
    /// 記録だけで気づけるよう、システムログ記録と共通の印「イレギュラー:」を付ける。
    /// </summary>
    public static void Irregular(string what, string expected, string actual, string handled)
    {
        Write("WARN", IrregularText(what, expected, actual, handled));
    }

    internal static string IrregularText(string what, string expected, string actual, string handled) =>
        $"イレギュラー: {what} 想定={expected} 実際={actual} 対処={handled}";

    public static void Error(
        string message,
        Exception? exception = null,
        string? category = null,
        string? step = null,
        string? targetApp = null)
    {
        if (exception != null)
        {
            message = $"{message}{Environment.NewLine}{exception}";
        }

        Write("ERROR", message, category, step, targetApp);
    }

    private static string EnsureInitialized()
    {
        if (!string.IsNullOrEmpty(_logFilePath))
            return _logFilePath;

        lock (Sync)
        {
            if (!string.IsNullOrEmpty(_logFilePath))
                return _logFilePath;

            Directory.CreateDirectory(LogDirectory);
            CleanupOldLogs();

            _logFilePath = Path.Combine(LogDirectory, "current.log");

            Append(_logFilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [INFO][P{Environment.ProcessId}] Log started pid={Environment.ProcessId}{Environment.NewLine}");

            return _logFilePath;
        }
    }

    /// <summary>
    /// 新しいセッションの開始点（「画面の記録」の開始）で呼ぶ。
    /// それまでのcurrent.logを日時付きでアーカイブし、新しいcurrent.logを開始する。
    /// これにより「今回の記録〜次回起動時の再現」が常に同じファイルに連続して残る。
    /// </summary>
    public static void MarkNewSession()
    {
        string? previous = null;
        lock (Sync)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);

                var currentPath = Path.Combine(LogDirectory, "current.log");
                if (File.Exists(currentPath))
                {
                    var archiveName = $"desktopctl_{DateTime.Now:yyyyMMdd_HHmmss}.log";
                    File.Move(currentPath, Path.Combine(LogDirectory, archiveName), overwrite: true);
                    previous = archiveName;
                }

                _logFilePath = null;
                CleanupOldLogs();
            }
            catch
            {
            }
        }

        EnsureInitialized();
        if (previous != null)
            Info($"ログ: ここより前の続きは {previous}");
    }

    private static void CleanupOldLogs()
    {
        try
        {
            // システムログ記録が残っている間は、突き合わせる相手のアプリのログも消さない
            // （2026-12-25利用者合意。システムログ記録を「削除」すれば、また整理される）。
            if (SystemLog.LogFiles().Count > 0)
                return;

            var directory = new DirectoryInfo(LogDirectory);
            var files = directory.GetFiles("desktopctl_*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            var deleteBefore = DateTime.UtcNow - MaxLogAge;
            foreach (var file in files.Where(f => f.LastWriteTimeUtc < deleteBefore))
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                }
            }

            files = directory.GetFiles("desktopctl_*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            foreach (var file in files.Skip(MaxLogFiles))
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private static void Write(
        string level,
        string message,
        string? category = null,
        string? step = null,
        string? targetApp = null)
    {
        var path = EnsureInitialized();
        var tags = BuildTags(category, step, targetApp);
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}][P{Environment.ProcessId}]{tags} {message}{Environment.NewLine}";

        lock (Sync)
        {
            Append(path, line);
        }
    }

    /// <summary>
    /// 1行を書き足す。本体・再現・補助役が同じファイルへ書くため、ほかが書いている間は少し待って書きなおす。
    /// 書けなくても（最長約1秒）、記録のために本来の処理を止めない。失われた行は数えておき、次に書けたときに残す。
    /// </summary>
    private static void Append(string path, string line)
    {
        string lost = _lostLines == 0 ? string.Empty
            : $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [WARN][P{Environment.ProcessId}] " +
              IrregularText("ログの行が失われた", "すべて書ける", $"{_lostLines}行（{_lostFrom:HH:mm:ss.fff} から。{_lostReason}）", "この行から続ける") +
              Environment.NewLine;
        byte[] body = Encoding.UTF8.GetBytes(lost + line);
        string reason = "ほかが書いている間に書けなかった";
        for (int attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
                if (stream.Position == 0)
                    stream.Write(Encoding.UTF8.Preamble);
                stream.Write(body);
                _lostLines = 0;
                return;
            }
            catch (IOException ex)
            {
                reason = ex.Message;
                Thread.Sleep(10);
            }
            catch (UnauthorizedAccessException ex)
            {
                reason = ex.Message;
                break;
            }
        }
        if (_lostLines++ == 0)
        {
            _lostFrom = DateTime.Now;
            _lostReason = reason;
        }
    }

    // 失われた行（Append だけが、Sync の中で使う）。
    private static int _lostLines;
    private static DateTime _lostFrom;
    private static string _lostReason = string.Empty;

    // 用途分類（状況記録/復元）・工程番号・対象アプリを、メッセージ本文と切り離して
    // 構造化タグとして先頭へ付与する（StartFormと同じ書式）。
    private static string BuildTags(string? category, string? step, string? targetApp)
    {
        if (string.IsNullOrEmpty(category) && string.IsNullOrEmpty(step) && string.IsNullOrEmpty(targetApp))
            return string.Empty;

        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(category))
            sb.Append('[').Append(category).Append(']');
        if (!string.IsNullOrEmpty(step))
            sb.Append("[Step").Append(step).Append(']');
        if (!string.IsNullOrEmpty(targetApp))
            sb.Append('[').Append(targetApp).Append(']');

        return sb.ToString();
    }
}
