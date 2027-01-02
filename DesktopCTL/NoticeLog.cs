using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// お知らせの記録（2026-12-28利用者合意）。固定中に、見守り役（Watcher）が知らせたことと、起動時の再現で開けなかった画面を残す。
/// 管理者があとから見て、設定を良くするための控え。システムログ記録（テストの間だけの詳しい調査用）とは分ける。
/// 1件1行で書き足す。利用者も書きかえられる場所にあるため、証拠としては使えない。
/// </summary>
internal static class NoticeLog
{
    public const string KindApp = "止まったアプリ";
    public const string KindMessage = "Windows の知らせ";
    public const string KindScreen = "開けなかった画面";
    /// <summary>知らせの窓は出さず、一覧にだけ出すもの。</summary>
    public const string KindBack = "裏で止まったもの";
    private const int MaxEntries = 500;

    public sealed class Entry
    {
        public DateTime At { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        /// <summary>管理者が見る所・直す所。</summary>
        public string Fix { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        /// <summary>開けなかった画面のアプリ（場所か識別名）。名前は変わることがあるため、見分けるのに使う。</summary>
        public string AppId { get; set; } = string.Empty;
        /// <summary>そのとき Windows が出していた窓の題名。</summary>
        public string WindowTitle { get; set; } = string.Empty;
        public string Account { get; set; } = string.Empty;
        public string Pc { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        /// <summary>知らせの窓を出したか（同じアプリの2回目からは、記録だけにする）。</summary>
        public bool Shown { get; set; }
        /// <summary>サインインのすぐあとに、自動で動こうとしたもの。</summary>
        public bool Auto { get; set; }
        /// <summary>管理者が「使わない」と決めてあるもの（短い知らせにする）。</summary>
        public bool Decided { get; set; }

        // ここから下は、流れの記録（FlowRecorder）で分かったこと。分からなければ空。
        /// <summary>だれのために動こうとしたか（Irregularity の ByPerson など）。</summary>
        public string Source { get; set; } = string.Empty;
        /// <summary>人が開いたファイルかアプリの場所と、開いた時刻。</summary>
        public string Opened { get; set; } = string.Empty;
        public DateTime? OpenedAt { get; set; }
        /// <summary>裏で使おうとしたアプリの名前。</summary>
        public string Caller { get; set; } = string.Empty;
        /// <summary>同じ1回の中で、続けて止まった回数。</summary>
        public int Times { get; set; } = 1;
        /// <summary>同じ1回の中で、ほかに止まったもの。</summary>
        public List<string> Also { get; set; } = new();
        /// <summary>そのあとに開いた画面（アプリの名前と、すぐ閉じたか）。</summary>
        public List<string> Windows { get; set; } = new();
        /// <summary>開いたアプリが、画面を出さないまま終わった。</summary>
        public bool Vanished { get; set; }
        /// <summary>サインインのときに動くように登録されたものなら、その名前（SignInItems）。</summary>
        public string SignIn { get; set; } = string.Empty;
        /// <summary>「スタートアップ」を決めたあとに、新しく増えた起動項目か。</summary>
        public bool NewItem { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string FilePath => Path.Combine(AppPaths.DataDirectory, "notices.jsonl");

    /// <summary>書き足す。記録のために本来の処理を止めないよう、失敗してもログに残すだけにする。</summary>
    public static void Add(Entry entry)
    {
        entry.Account = AccountRole.CurrentAccountName;
        entry.Pc = Environment.MachineName;
        entry.Version = Program.DisplayName;
        try
        {
            Locked(() => File.AppendAllText(FilePath, JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine, new UTF8Encoding(false)));
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("NoticeLog: 書けなかった", ex);
        }
    }

    /// <summary>新しい順。読めない行と、プロファイルを初期化する前の分は飛ばす。</summary>
    public static List<Entry> Read()
    {
        var result = new List<Entry>();
        try
        {
            if (!File.Exists(FilePath)) return result;
            string[] lines = Array.Empty<string>();
            Locked(() => lines = File.ReadAllLines(FilePath));
            var usable = AccountReset.Filter();
            foreach (var line in lines.Where(l => l.Length > 0))
                try { if (JsonSerializer.Deserialize<Entry>(line, JsonOptions) is { } e && usable(e.Account, e.At)) result.Add(e); }
                catch (JsonException) { }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("NoticeLog: 読めなかった", ex);
        }
        return result.OrderByDescending(e => e.At).ToList();
    }

    /// <summary>古い分を消し、アカウントごとに新しい500件までにする。</summary>
    public static void Trim()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            Locked(() =>
            {
                var lines = File.ReadAllLines(FilePath);
                if (lines.Length <= MaxEntries) return;
                static string AccountOf(string line)
                {
                    try { return JsonSerializer.Deserialize<Entry>(line, JsonOptions)?.Account ?? string.Empty; }
                    catch (JsonException) { return string.Empty; }
                }
                var kept = lines.Select((line, index) => (line, index)).GroupBy(x => AccountOf(x.line), StringComparer.OrdinalIgnoreCase)
                    .SelectMany(g => g.TakeLast(MaxEntries)).OrderBy(x => x.index).Select(x => x.line).ToList();
                if (kept.Count == lines.Length) return;
                string temp = FilePath + ".tmp";
                File.WriteAllLines(temp, kept, new UTF8Encoding(false));
                File.Move(temp, FilePath, overwrite: true);
            });
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("NoticeLog: 古い分を消せなかった", ex);
        }
    }

    /// <summary>見守り役と、起動時の再現が同時に書いても混ざらないようにする。</summary>
    private static void Locked(Action action)
    {
        using var mutex = new Mutex(false, "DesktopCTL_NoticeLog");
        bool owned = false;
        try
        {
            try { owned = mutex.WaitOne(2000); }
            catch (AbandonedMutexException) { owned = true; }
            action();
        }
        finally { if (owned) mutex.ReleaseMutex(); }
    }
}
