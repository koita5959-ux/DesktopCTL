using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 管理者がアカウントごとに残すメモ（2027-01-01利用者の依頼）。何の仕事用か・どこを目指すか・今どうなっているかを、自分の言葉で書く。
/// admin\notes\{アカウント名}.jsonl に、保存のたびに1行足す。書けるのは管理者だけ。管理者のアカウントの画面からは、許可の画面なしで書ける
/// （2027-01-01利用者。メモが変わっても、パソコンの動きは変わらないため）。利用者のアカウントからは、管理者の許可が要る。見せるのは最後の1行で、前のメモも消えずに残る。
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

    private static string Folder => Path.Combine(AdminPolicy.Directory, "notes");
    internal static string PathOf(string account) => Path.Combine(Folder, AccountStore.SafeName(account) + ".jsonl");

    public const string PrepareArgument = "--prepare-notes";

    /// <summary>メモの置き場所を作り、今の管理者本人に書く権限を足す（管理者の権限が要る）。ほかの人の権限は変えない。</summary>
    private static void PrepareFolder()
    {
        AdminPolicy.EnsureProtectedDirectory();
        using var me = WindowsIdentity.GetCurrent();
        var folder = Directory.CreateDirectory(Folder);
        var security = folder.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(me.User!, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(security);
    }

    /// <summary>インストールの終わりに呼ばれる入口。失敗しても、はじめの1回だけ許可を求めれば書ける。</summary>
    public static int RunPrepare()
    {
        string log = Path.Combine(AppPaths.ApplicationDirectory, "data", "logs");
        ExecutionLogger.Attach(Directory.Exists(log) ? Path.Combine(log, "current.log") : Path.Combine(Path.GetTempPath(), "DesktopCTL_installer.log"));
        try
        {
            if (!AccountRole.IsElevated()) return 1;
            PrepareFolder();
            ExecutionLogger.Info("AccountNote: メモの置き場所を用意した");
            return 0;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AccountNote: メモの置き場所を用意できない", ex);
            return 1;
        }
    }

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

    /// <summary>書き足す。管理者の権限がないときは、本人に書く権限がある場合だけ書ける（なければ UnauthorizedAccessException）。日時と設定の様子は、ここで付ける。書けなければ例外。</summary>
    public void Save()
    {
        if (AccountRole.IsElevated()) PrepareFolder();
        else if (!Directory.Exists(Folder)) throw new UnauthorizedAccessException("メモの置き場所がまだありません。");
        SavedAt = DateTime.Now;
        By = WindowsIdentity.GetCurrent().Name;
        State = StateOf(Account);
        string path = PathOf(Account);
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
