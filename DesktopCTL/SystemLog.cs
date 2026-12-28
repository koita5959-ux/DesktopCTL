using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// システムログ記録（2026-12-25利用者合意）。開発の間、画面の外で起きたこと（窓・プログラム・エクスプローラー・
/// モニター・Windows の記録）を data\system_log に残し、アプリのログ（current.log）と時刻で突き合わせる。
/// ・「管理者指定起動」のとき、記録していなければ始める（2026-12-28利用者の決定。公開する版では、この自動の開始を外す）。画面を閉じても、再起動しても続く
/// ・終了は、管理者のアカウントの「設定状況」のボタンだけ
/// ・削除は、ボタンを押したときだけ（自動では消さない）。固定を解除しても続く（解除のあとの再起動まで残すため）
/// ・制限は緩めない。ふだんと同じ状態を記録する
/// 記録中の印は recording.json。印を消すと、動いている記録役（SystemLogRecorder）が気づいて終わる。
/// </summary>
internal static class SystemLog
{
    /// <summary>記録役として自分自身を起動するときの引数。</summary>
    public const string Argument = "--system-log";
    /// <summary>再起動のあとも続けるための、サインイン時の自動起動（このアカウントだけ）。印がなければ記録役が自分で消す。</summary>
    public const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValueName = "DesktopCTL_SystemLog";
    private const string InstanceName = "DesktopCTL_SystemLog";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public sealed class State
    {
        public DateTime StartedAt { get; set; }
        public string Account { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
    }

    public static string Directory => Path.Combine(AppPaths.DataDirectory, "system_log");
    private static string StatePath => Path.Combine(Directory, "recording.json");
    public static string CursorPath => Path.Combine(Directory, "cursors.json");

    /// <summary>記録中の印。記録していなければ null。</summary>
    public static State? Current()
    {
        try
        {
            return File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) : null;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SystemLog: 記録中の印を読めなかった", ex);
            return null;
        }
    }

    /// <summary>印があるか（記録役が終わりどきを知るために、短い間隔で見る）。</summary>
    public static bool IsRequested => File.Exists(StatePath);

    /// <summary>このサインインで、記録役が動いているか。</summary>
    public static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting(InstanceName, out var running))
            return false;
        running.Dispose();
        return true;
    }

    /// <summary>記録役が自分の印として持つ。すでに動いていれば null。</summary>
    public static Mutex? TryOwn()
    {
        var mutex = new Mutex(true, InstanceName, out bool isNew);
        if (isNew)
            return mutex;
        mutex.Dispose();
        return null;
    }

    public static void Start()
    {
        System.IO.Directory.CreateDirectory(Directory);
        var now = DateTime.Now;
        // 前の記録の読み終わりの位置は使わない（新しい記録は、押したときから始める）。
        File.Delete(CursorPath);
        var state = new State
        {
            StartedAt = now,
            Account = AccountRole.CurrentAccountName,
            FileName = $"system_{now:yyyyMMdd_HHmmss}.log"
        };
        File.WriteAllText(StatePath, JsonSerializer.Serialize(state, JsonOptions));
        using (var key = Registry.CurrentUser.CreateSubKey(RunSubKey))
            key.SetValue(RunValueName, $"\"{ExePath}\" {Argument}", RegistryValueKind.String);
        ExecutionLogger.Info($"SystemLog: 開始 account={state.Account} file={state.FileName}");
        Launch();
        AdminRecorder.Launch();
    }

    /// <summary>終わらせる。記録役が最後の内容を書き終えるまで少し待つ（最長10秒）。</summary>
    public static async Task StopAsync(string reason)
    {
        if (!IsRequested)
            return;
        File.Delete(StatePath);
        RemoveAutoStart();
        for (int i = 0; i < 50 && (IsRunning() || AdminRecorder.IsRunning()); i++)
            await Task.Delay(200);
        // 管理者の権限の記録の、最後の分まで写す。
        AdminRecorder.CopyLogs();
        ExecutionLogger.Info($"SystemLog: 終了 reason={reason} stillRunning={IsRunning()} 管理者の権限の記録役={AdminRecorder.IsRunning()}");
    }

    /// <summary>記録中なのに記録役が動いていなければ起動する（更新のあとや、PC起動時の再現が先に始まったとき）。</summary>
    public static void EnsureRunning()
    {
        try
        {
            var state = Current();
            if (state != null)
                AdminRecorder.Launch();
            if (state != null && !IsRunning() &&
                string.Equals(state.Account, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase))
                Launch();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SystemLog: 記録役を起動できなかった", ex);
        }
    }

    /// <summary>これまでの記録を消す。記録中は消さない。消した件数を返す。</summary>
    public static int DeleteAll()
    {
        if (IsRequested || IsRunning())
            throw new InvalidOperationException("記録中のため削除できません。先に「記録を終了」を押してください。");
        var files = LogFiles();
        long bytes = files.Sum(f => f.Length);
        foreach (var file in files)
            file.Delete();
        File.Delete(CursorPath);
        ExecutionLogger.Info($"SystemLog: 削除 files={files.Count} bytes={bytes}");
        return files.Count;
    }

    public static List<FileInfo> LogFiles() =>
        System.IO.Directory.Exists(Directory)
            ? new DirectoryInfo(Directory).GetFiles("system_*.log").ToList()
            : new();

    public static void RemoveAutoStart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunSubKey, writable: true);
        key?.DeleteValue(RunValueName, throwOnMissingValue: false);
    }

    private static string ExePath => Environment.ProcessPath ?? Application.ExecutablePath;

    private static void Launch()
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = ExePath,
            Arguments = Argument,
            WorkingDirectory = Path.GetDirectoryName(ExePath),
            UseShellExecute = false
        });
        ExecutionLogger.Info($"SystemLog: 記録役を起動 pid={process?.Id}");
    }
}
