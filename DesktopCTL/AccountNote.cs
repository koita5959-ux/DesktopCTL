using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 管理者がアカウントごとに残すメモ（2027-01-01利用者の依頼）。何の仕事用か・どこを目指すか・今どうなっているかを、自分の言葉で書く。
/// admin\notes\{アカウント名}.jsonl に、保存のたびに1行足す（管理者だけが書ける）。見せるのは最後の1行で、前のメモも消えずに残る。
/// オペレーターのふだんの画面（閲覧のみ）には出さない。
/// </summary>
internal sealed class AccountNote
{
    public const int MaxTitle = 30, MaxText = 4000;

    public string Account { get; set; } = string.Empty;
    /// <summary>呼び名（「受付・伝票入力」など）。アカウントを選ぶ一覧にも出す。</summary>
    public string Title { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public DateTime SavedAt { get; set; }
    public string By { get; set; } = string.Empty;
    /// <summary>保存したときの設定の様子（StateOf）。</summary>
    public string State { get; set; } = string.Empty;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string PathOf(string account) => Path.Combine(AdminPolicy.Directory, "notes", AccountStore.SafeName(account) + ".jsonl");

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    public static AccountNote? FromJson(string json) => JsonSerializer.Deserialize<AccountNote>(json, JsonOptions);

    /// <summary>今のメモ。まだなければ null。</summary>
    public static AccountNote? Load(string account)
    {
        string path = PathOf(account);
        try
        {
            if (!File.Exists(path)) return null;
            foreach (var line in File.ReadAllLines(path).Where(l => l.Length > 0).Reverse())
                try { if (FromJson(line) is { } note) return note; }
                catch (JsonException) { }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"AccountNote: 読めなかった path={path}", ex);
        }
        return null;
    }

    /// <summary>書き足す（管理者の権限が要る）。日時と設定の様子は、ここで付ける。書けなければ例外。</summary>
    public void Save()
    {
        AdminPolicy.EnsureProtectedDirectory();
        SavedAt = DateTime.Now;
        By = WindowsIdentity.GetCurrent().Name;
        State = StateOf(Account);
        string path = PathOf(Account);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllLines(path, new[] { ToJson() }, new UTF8Encoding(false));
        // 中身はログに書かない。
        ExecutionLogger.Info($"AccountNote: 保存 account={Account} 呼び名={Title.Length}字 メモ={Text.Length}字 {State}");
    }

    /// <summary>そのアカウントの設定の様子を、1行で。</summary>
    public static string StateOf(string account)
    {
        var active = AdminPolicy.LoadActive();
        bool isFixed = active?.StartupFixed == true && string.Equals(active.ManagedAccount, account, StringComparison.OrdinalIgnoreCase);
        var own = AdminPolicy.LoadFor(account);
        return (isFixed ? "固定中" : "解除中") +
               "・アプリの許可 " + (own?.AppsSavedAt == null ? "まだ" : $"{own.Apps.Count(a => a.Allowed)} 件") +
               "・フォルダーの守り " + (own?.RangeSavedAt == null ? "まだ" : ChangeLog.StrengthWord(own.Range.Strength));
    }

    /// <summary>メモのあとに、そのアカウントの設定が変わった数。</summary>
    public int ChangesSince() =>
        ChangeLog.Read().Count(c => c.At > SavedAt && c.Account.Equals(Account, StringComparison.OrdinalIgnoreCase));
}
