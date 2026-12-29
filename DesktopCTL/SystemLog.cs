using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 開発システムログ（2026-12-25利用者合意）。開発の間、画面の外で起きたこと（窓・プログラム・エクスプローラー・
/// モニター・Windows の記録）を data\system_log に残し、アプリのログ（current.log）と時刻で突き合わせる。
/// 開発側が不具合の原因を追うためのもので、公開する版ではそっくり外す。管理者を手助けするためのアプリの機能の記録
/// （SupportLog・NoticeLog・ChangeLog）とは別のもので、互いに頼らない（2026-12-29利用者合意）。
/// ・「管理者指定起動」のとき、記録していなければ始める（2026-12-28利用者の決定）。画面を閉じても、再起動しても続く
/// ・記録は人ごと。1人が始めても終えても、ほかの人の記録は止まらない（2026-12-29利用者合意）
/// ・終了は、管理者のアカウントの「設定状況」のボタンだけ。選んでいる人の分だけ終える
/// ・削除は、ボタンを押したときだけ（自動では消さない）。固定を解除しても続く（解除のあとの再起動まで残すため）
/// ・制限は緩めない。ふだんと同じ状態を記録する
/// 記録中の印は recording_{アカウント}.json。印を消すと、動いている記録役（SystemLogRecorder）が気づいて終わる。
/// 管理者の権限の記録役（AdminRecorder）はPC全体で1本で、だれかの印がある間だけ続く。
/// </summary>
internal static class SystemLog
{
    /// <summary>記録役として自分自身を起動するときの引数。</summary>
    public const string Argument = "--system-log";
    /// <summary>再起動のあとも続けるための、サインイン時の自動起動（このアカウントだけ）。印がなければ記録役が自分で消す。</summary>
    public const string RunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValueName = "DesktopCTL_SystemLog";
    private const string InstanceName = "DesktopCTL_SystemLog";
    /// <summary>記録中の印。v1.24.25 までの、PCで1つの印（recording.json）も当てはまる。</summary>
    private const string StatePattern = "recording*.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public sealed class State
    {
        public DateTime StartedAt { get; set; }
        public string Account { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
    }

    public static string Directory => Path.Combine(AppPaths.DataDirectory, "system_log");
    private static string OldStatePath => Path.Combine(Directory, "recording.json");
    private static string OldCursorPath => Path.Combine(Directory, "cursors.json");
    private static string StatePathOf(string account) => Path.Combine(Directory, $"recording_{SafeName(account)}.json");
    public static string CursorPathOf(string account) => Path.Combine(Directory, $"cursors_{SafeName(account)}.json");

    private static string SafeName(string account) => string.Concat(account.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // ===== 記録中の印 =====

    private static State? ReadState(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<State>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"SystemLog: 記録中の印を読めなかった {Path.GetFileName(path)}", ex);
            return null;
        }
    }

    /// <summary>この人の記録中の印。記録していなければ null。</summary>
    public static State? Current(string account) =>
        ReadState(StatePathOf(account)) ?? (ReadState(OldStatePath) is { } old && Same(old.Account, account) ? old : null);

    /// <summary>だれかの印があるか（管理者の権限の記録役の終わりどき）。</summary>
    public static bool AnyRequested(string directory) =>
        System.IO.Directory.Exists(directory) && System.IO.Directory.EnumerateFiles(directory, StatePattern).Any();

    /// <summary>一番新しく始めた記録の時刻。</summary>
    public static DateTime? LastStartedAt(string directory) =>
        System.IO.Directory.EnumerateFiles(directory, StatePattern).Select(ReadState).Max(s => s?.StartedAt);

    /// <summary>記録中の人。</summary>
    public static List<string> RecordingAccounts() =>
        System.IO.Directory.Exists(Directory)
            ? System.IO.Directory.EnumerateFiles(Directory, StatePattern).Select(ReadState).OfType<State>()
                .Select(s => s.Account).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new();

    /// <summary>印があるか（記録役が終わりどきを知るために、短い間隔で見る）。</summary>
    public static bool IsRequested(string account) => File.Exists(StatePathOf(account));

    /// <summary>PCで1つだった印と読み終わりの位置を、その人の分に直す（記録中に更新したとき。その人の記録役が行う）。</summary>
    public static void MoveOldState()
    {
        string account = AccountRole.CurrentAccountName;
        if (ReadState(OldStatePath) is not { } old || !Same(old.Account, account)) return;
        try
        {
            if (!File.Exists(StatePathOf(account)))
                File.WriteAllText(StatePathOf(account), JsonSerializer.Serialize(old, JsonOptions));
            if (File.Exists(OldCursorPath) && !File.Exists(CursorPathOf(account)))
                File.Move(OldCursorPath, CursorPathOf(account));
            File.Delete(OldStatePath);
            ExecutionLogger.Info($"SystemLog: 記録中の印を、人ごとの形に直した account={account} file={old.FileName}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ExecutionLogger.Error("SystemLog: 記録中の印を、人ごとの形に直せなかった", ex);
        }
    }

    // ===== 動かす =====

    /// <summary>このサインインで、記録役が動いているか（印の名前は、サインインごとに別になる）。</summary>
    public static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting(InstanceName, out var running))
            return false;
        running.Dispose();
        return true;
    }

    /// <summary>この人の記録役が動いているか。ほかのサインインの分も分かるよう、記録のファイルが書くために開かれているかで見る。</summary>
    public static bool IsRunning(State state)
    {
        try
        {
            using var file = new FileStream(Path.Combine(Directory, Path.GetFileName(state.FileName)), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return false;
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020)) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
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

    /// <summary>今のアカウントの記録を始める。</summary>
    public static void Start()
    {
        System.IO.Directory.CreateDirectory(Directory);
        var now = DateTime.Now;
        string account = AccountRole.CurrentAccountName;
        // 前の記録の読み終わりの位置は使わない（新しい記録は、押したときから始める）。
        File.Delete(CursorPathOf(account));
        var state = new State { StartedAt = now, Account = account, FileName = $"system_{SafeName(account)}_{now:yyyyMMdd_HHmmss}.log" };
        File.WriteAllText(StatePathOf(account), JsonSerializer.Serialize(state, JsonOptions));
        if (ReadState(OldStatePath) is { } old && Same(old.Account, account))
            File.Delete(OldStatePath);
        using (var key = Registry.CurrentUser.CreateSubKey(RunSubKey))
            key.SetValue(RunValueName, $"\"{ExePath}\" {Argument}", RegistryValueKind.String);
        ExecutionLogger.Info($"SystemLog: 開始 account={state.Account} file={state.FileName}");
        Launch();
        AdminRecorder.Launch();
    }

    /// <summary>この人の記録を終わらせる。記録役が最後の内容を書き終えるまで少し待つ（最長10秒）。</summary>
    public static async Task StopAsync(string account, string reason)
    {
        if (Current(account) is not { } state)
            return;
        File.Delete(StatePathOf(account));
        if (ReadState(OldStatePath) is { } old && Same(old.Account, account))
            File.Delete(OldStatePath);
        if (Same(account, AccountRole.CurrentAccountName))
            RemoveAutoStart();
        // PC全体の記録は、ほかの人が続けていれば続く。
        bool last = !AnyRequested(Directory);
        for (int i = 0; i < 50 && (IsRunning(state) || (last && AdminRecorder.IsRunning())); i++)
            await Task.Delay(200);
        // 管理者の権限の記録の、最後の分まで写す。
        AdminRecorder.CopyLogs();
        ExecutionLogger.Info($"SystemLog: 終了 account={account} reason={reason} stillRunning={IsRunning(state)} 最後の1人={last} 管理者の権限の記録役={AdminRecorder.IsRunning()}");
    }

    /// <summary>記録中なのに記録役が動いていなければ起動する（更新のあとや、PC起動時の再現が先に始まったとき）。</summary>
    public static void EnsureRunning()
    {
        try
        {
            if (!AnyRequested(Directory)) return;
            AdminRecorder.Launch();
            if (Current(AccountRole.CurrentAccountName) != null && !IsRunning())
                Launch();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SystemLog: 記録役を起動できなかった", ex);
        }
    }

    // ===== 残っている記録 =====

    private static readonly Regex UserFile = new(@"^system_(.+)_\d{8}_\d{6}\.log$", RegexOptions.IgnoreCase);

    public static List<FileInfo> LogFiles() => LogFiles(Directory);

    private static List<FileInfo> LogFiles(string directory) =>
        System.IO.Directory.Exists(directory) ? new DirectoryInfo(directory).GetFiles("system_*.log").ToList() : new();

    /// <summary>ファイルの名前から、だれの記録か（名前に使った形）。PC全体の記録と、v1.24.25 までのものは null。</summary>
    internal static string? OwnerOf(string fileName) => UserFile.Match(fileName) is { Success: true } m ? m.Groups[1].Value : null;

    /// <summary>この人の記録だけ。</summary>
    public static List<FileInfo> LogFilesOf(string account) =>
        LogFiles().Where(f => OwnerOf(f.Name) is { } owner && Same(owner, SafeName(account))).ToList();

    /// <summary>
    /// この人の分として消せるもの。だれの分でもないもの（PC全体の記録と、人ごとに分ける前の記録）は、
    /// だれも記録しておらず、ほかの人の記録も残っていないときだけ一緒に消す（残っている記録と突き合わせるため）。
    /// </summary>
    public static List<FileInfo> DeletableFiles(string account)
    {
        var mine = LogFilesOf(account);
        var others = LogFiles().Where(f => OwnerOf(f.Name) is { } owner && !Same(owner, SafeName(account)));
        if (!AnyRequested(Directory) && !others.Any())
            mine.AddRange(LogFiles().Where(f => OwnerOf(f.Name) == null));
        return mine;
    }

    /// <summary>この人の記録を消す。記録中は消さない。消した件数を返す。</summary>
    public static int Delete(string account)
    {
        if (Current(account) != null)
            throw new InvalidOperationException("記録中のため削除できません。先に「記録を終了」を押してください。");
        var files = DeletableFiles(account);
        long bytes = files.Sum(f => f.Length);
        foreach (var file in files)
            file.Delete();
        File.Delete(CursorPathOf(account));
        ExecutionLogger.Info($"SystemLog: 削除 account={account} files={files.Count} bytes={bytes}");
        return files.Count;
    }

    /// <summary>最後に書かれた記録が、この人のものか（ほかの人がその間に使っていないか）。</summary>
    internal static bool LastWasMine(string directory, string account) =>
        LogFiles(directory).Where(f => OwnerOf(f.Name) != null).OrderByDescending(f => f.LastWriteTimeUtc).Select(f => OwnerOf(f.Name)).FirstOrDefault()
            is not { } last || Same(last, SafeName(account));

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
