using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopCTL;

/// <summary>
/// 「試して直す」の試し1回分（docs/企画_試して直す/設計企画書.md 5章）。data\trials.jsonl に、1回1行で新しい20回分を残す。
/// 利用者も書きかえられる場所なので控えとして扱い、これだけを根拠に許可を足さない（FixDraft が Windows の記録と照らす）。
/// </summary>
internal sealed class TrialRecord
{
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>試している間、ときどき書く。途中で終わったとき、どこまで見ていたかになる。</summary>
    public DateTime LastSeenAt { get; set; }
    public string Account { get; set; } = string.Empty;
    /// <summary>PCの再起動などで、途中で終わった。</summary>
    public bool Interrupted { get; set; }
    /// <summary>試さずに、お知らせから直したもの。</summary>
    public bool FromNotices { get; set; }
    /// <summary>試している間のお知らせ。</summary>
    public List<NoticeLog.Entry> Stopped { get; set; } = new();
    /// <summary>試している間に Windows が止めたもの（窓が出なかったものも含む）。</summary>
    public List<Block> Blocks { get; set; } = new();
    public List<Trouble> Troubles { get; set; } = new();
    /// <summary>試している間に、新しく窓を開いたアプリ。</summary>
    public List<Opened> Windows { get; set; } = new();
    /// <summary>「順に決める」の答え（一覧に出し、次から飛ばすため）。</summary>
    public List<Answered> Answers { get; set; } = new();
    /// <summary>この結果から直した内容。</summary>
    public List<FixChange> Fixes { get; set; } = new();
    public DateTime? FixedAt { get; set; }
    /// <summary>「直す前に戻す」を押した。</summary>
    public bool Undone { get; set; }

    [JsonIgnore]
    public int Minutes => (int)Math.Max(1, Math.Round(((EndedAt ?? LastSeenAt) - StartedAt).TotalMinutes));

    public sealed class Block
    {
        public DateTime At { get; set; }
        public string Target { get; set; } = string.Empty;
    }

    public enum TroubleKind { Open, File, Site, Other }

    /// <summary>「困った」1回分。</summary>
    public sealed class Trouble
    {
        public DateTime At { get; set; }
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public TroubleKind Kind { get; set; }
        /// <summary>そのとき手前にあったアプリ。</summary>
        public string App { get; set; } = string.Empty;
    }

    public sealed class Opened
    {
        /// <summary>実行ファイルの場所か、ストアアプリの識別名（AllowedApp.Key と同じ形）。</summary>
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int Count { get; set; }
        public DateTime FirstAt { get; set; }
    }

    public sealed class Answered
    {
        public string Key { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public DateTime At { get; set; }
    }

    public static string TroubleText(TroubleKind kind) => kind switch
    {
        TroubleKind.Open => "押しても、開かない・動かない",
        TroubleKind.File => "ファイルを開けない・保存できない",
        TroubleKind.Site => "サイトが見られない",
        _ => "そのほか"
    };
}

/// <summary>変わるもの1つ（確認の画面・直した内容・もう一度試した結果が使う）。</summary>
internal sealed class FixChange
{
    public const string App = "app", Place = "place", Site = "site";
    public string Kind { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Before { get; set; } = string.Empty;
    public string After { get; set; } = string.Empty;
}

internal static class TrialLog
{
    /// <summary>残す回数（アカウントごと。ほかの人の試しで、前の人の分が消えないように）。</summary>
    private const int MaxTrials = 20;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string FilePath => Path.Combine(AppPaths.DataDirectory, "trials.jsonl");

    /// <summary>古い順。読めない行と、プロファイルを初期化する前の分は飛ばす。</summary>
    public static List<TrialRecord> Read()
    {
        var usable = AccountReset.Filter();
        return ReadAll().Where(t => usable(t.Account, t.StartedAt)).ToList();
    }

    private static List<TrialRecord> ReadAll()
    {
        var result = new List<TrialRecord>();
        try
        {
            if (!File.Exists(FilePath)) return result;
            foreach (var line in File.ReadAllLines(FilePath).Where(l => l.Length > 0))
                try { if (JsonSerializer.Deserialize<TrialRecord>(line, JsonOptions) is { } t) result.Add(t); }
                catch (JsonException) { }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("TrialLog: 読めなかった", ex);
        }
        return result.OrderBy(t => t.StartedAt).ToList();
    }

    /// <summary>同じ回があれば置きかえ、なければ足す。記録に失敗しても、仕事は止めない。</summary>
    public static void Put(TrialRecord trial)
    {
        try
        {
            var all = ReadAll();
            all.RemoveAll(t => t.StartedAt == trial.StartedAt);
            all.Add(trial);
            string temp = FilePath + ".tmp";
            File.WriteAllLines(temp, all.GroupBy(t => t.Account, StringComparer.OrdinalIgnoreCase)
                .SelectMany(g => g.OrderBy(t => t.StartedAt).TakeLast(MaxTrials)).OrderBy(t => t.StartedAt).Select(t => JsonSerializer.Serialize(t, JsonOptions)), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("TrialLog: 書けなかった", ex);
        }
    }

    /// <summary>trials は1つのアカウントの分。これより古いお知らせは、答えの控えが残っていないことがあるため、新しいものとして出さない。</summary>
    public static DateTime Oldest(List<TrialRecord> trials) => trials.Count >= MaxTrials ? trials[0].StartedAt : DateTime.MinValue;
}
