using System.Text.Encodings.Web;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 「起動テスト」の結果（2026-12-23利用者合意）。記録した画面を閉じて開きなおし、元どおりに戻ったかと、
/// その間に動いていたプログラムを残す。許可範囲の画面は、これを使って「今のチェックで止まるもの」を出す
/// （チェックを変えても、テストをやりなおさなくてよい）。
/// 記録しなおしたら使わない（RecordedAt が今の記録と一致するときだけ有効）。
/// </summary>
internal sealed class LaunchTestRecord
{
    public DateTime StartedAt { get; set; }
    public DateTime TestedAt { get; set; }
    public DateTime RecordedAt { get; set; }
    public List<SeenProgram> Programs { get; set; } = new();
    public List<EntryResult> Entries { get; set; } = new();
    /// <summary>何も開かない記録で、何も開いていないことを確かめたか。</summary>
    public bool NothingOpened { get; set; }
    /// <summary>起動テストが済んでいるか（アプリを自動で開いて確かめただけのときは false）。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Done => Entries.Count > 0 || NothingOpened;
    /// <summary>「範囲を効かせて起動テスト」のとき、確かめた範囲を保存した日時（ふつうの起動テストでは null）。</summary>
    public DateTime? RangeSavedAt { get; set; }
    /// <summary>記録にないアプリを、1つずつ自動で開いて確かめた結果（AppProbe）。</summary>
    public List<ProbeResult> Probes { get; set; } = new();

    /// <summary>テストの間に動いていたプログラム。Parents は近い順の呼び出し元。</summary>
    public sealed class SeenProgram
    {
        public string Path { get; set; } = string.Empty;
        public List<string> Parents { get; set; } = new();
        /// <summary>窓をすべて閉じたあとも、裏で動いていたもの（常駐の部品など）。</summary>
        public bool AlreadyRunning { get; set; }
        /// <summary>自動で開いて確かめている間に動いたときの、そのアプリの名前。</summary>
        public string? DuringApp { get; set; }
        /// <summary>そのアプリの場所か識別名。</summary>
        public string? DuringKey { get; set; }
    }

    public sealed class ProbeResult
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool Ok { get; set; }
        /// <summary>確かめきれなかった理由。</summary>
        public string? Note { get; set; }
        public DateTime At { get; set; }
    }

    public sealed class EntryResult
    {
        public int Index { get; set; }
        public string Result { get; set; } = string.Empty;
        public string? Summary { get; set; }
    }

    // 置き場所はアカウントごと（AccountStore）。範囲を効かせた結果は分ける（launch_test.json は関連チェックが使うため、上書きしない）。
    private static string ReadPath(string file) => AccountStore.ReadPath(AccountRole.CurrentAccountName, file);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public void Save()
    {
        string path = AccountStore.PathFor(AccountRole.CurrentAccountName, RangeSavedAt == null ? AccountStore.TestFile : AccountStore.RangeTestFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>今の記録で行ったテストの結果。無い・古い・読めないときは null。</summary>
    public static LaunchTestRecord? LoadFor(Profile? record) => LoadFor(record, ReadPath(AccountStore.TestFile));

    /// <summary>今の記録で、範囲を効かせて行ったテストの結果。</summary>
    public static LaunchTestRecord? LoadRangeFor(Profile? record) => LoadFor(record, ReadPath(AccountStore.RangeTestFile));

    private static LaunchTestRecord? LoadFor(Profile? record, string path)
    {
        if (record == null || !File.Exists(path))
            return null;
        try
        {
            var test = JsonSerializer.Deserialize<LaunchTestRecord>(File.ReadAllText(path), JsonOptions);
            return test?.RecordedAt == record.UpdatedAt ? test : null;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("LaunchTest: 結果を読めなかった", ex);
            return null;
        }
    }

    /// <summary>集めたものを、同じプログラムは1つにまとめて取り込む（新しく動いたものを優先する）。</summary>
    public static List<SeenProgram> Collect(AppObserver observer)
    {
        var result = new Dictionary<string, SeenProgram>(StringComparer.OrdinalIgnoreCase);
        void Add(AppObserver.Seen seen, bool already) =>
            result.TryAdd(seen.Path, new SeenProgram
            {
                Path = seen.Path,
                Parents = observer.Ancestors(seen).Select(p => p.Path).ToList(),
                AlreadyRunning = already
            });
        foreach (var s in observer.Started) Add(s, false);
        foreach (var s in observer.AlreadyRunning) Add(s, true);
        return result.Values.ToList();
    }
}
