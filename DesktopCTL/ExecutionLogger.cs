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

    public static void Warn(string message, string? category = null, string? step = null, string? targetApp = null)
    {
        Write("WARN", message, category, step, targetApp);
    }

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

            File.AppendAllText(
                _logFilePath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [INFO] Log started pid={Environment.ProcessId}{Environment.NewLine}",
                Encoding.UTF8);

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
                }

                _logFilePath = null;
                CleanupOldLogs();
            }
            catch
            {
            }
        }

        EnsureInitialized();
    }

    private static void CleanupOldLogs()
    {
        try
        {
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
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}]{tags} {message}{Environment.NewLine}";

        lock (Sync)
        {
            File.AppendAllText(path, line, Encoding.UTF8);
        }
    }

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
