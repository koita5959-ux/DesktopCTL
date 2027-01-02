using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// プロファイルを初期化したアカウントを、DesktopCTL の側でも「はじめから」にする（2027-01-02利用者合意）。
/// Windows の側だけが新しくなると、前の許可や「使わない」の決定が黙って効き、前のテストで「済み」と出るため。
/// ・画面の記録・起動テスト・PC状況・動きの控えと、人ごとの設定（アプリの許可・仕事の範囲・決定・スタートアップ）は、admin\resets へよける
/// ・お知らせ・変更・試しの履歴は、ほかの人の分と同じファイルにあるため書きかえず、初期化より前の分を読まないようにする（Filter）
/// ・メモは、消すと選んだときだけよける。共有フォルダーに置かれたものと、ほかのアカウントの分には触れない
/// 何度呼んでもよい。途中で失敗したときは例外を投げる（もう一度行えば、残りを片付ける）。管理者の権限が要る。
/// </summary>
internal static class AccountReset
{
    public const string ClearNoteArgument = "clear-note";
    public const string Kind = "プロファイルの初期化";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string Folder => Path.Combine(AdminPolicy.Directory, "resets");
    private static string TimesPath => Path.Combine(Folder, "times.json");

    /// <summary>そのアカウントの、いつより後の記録を使うか。初期化したことがなければ、すべて使う。</summary>
    public static DateTime Since(string account) => ReadTimes().GetValueOrDefault(account);

    /// <summary>（アカウント, 日時）が、今の記録として使えるものか。</summary>
    public static Func<string, DateTime, bool> Filter()
    {
        var times = ReadTimes();
        return (account, at) => !times.TryGetValue(account, out var since) || at > since;
    }

    private static Dictionary<string, DateTime> ReadTimes()
    {
        var result = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(TimesPath))
                foreach (var (account, at) in JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(TimesPath)) ?? new())
                    result[account] = at;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AccountReset: 初期化した日時を読めなかった", ex);
        }
        return result;
    }

    /// <summary>よけた分を置いたフォルダーを返す。</summary>
    public static string Run(string account, bool clearNote)
    {
        AdminPolicy.EnsureProtectedDirectory();
        // 以前の形の画面の記録が残っていると、消したあとにそれを読んでしまうため、先に持ち主の場所へ移す。
        if (!AccountStore.TakeOver()) throw new IOException("以前の画面の記録を片付けられませんでした。");
        string name = AccountStore.SafeName(account);
        string kept = Path.Combine(Folder, $"{DateTime.Now:yyyyMMdd_HHmmss}_{name}");
        Directory.CreateDirectory(kept);

        // 前の許可が残るのが一番困るため、設定から行う。
        AdminPolicy.ForgetPersonal(account, Path.Combine(kept, "settings.json"));
        string own = Path.GetDirectoryName(AccountStore.PathFor(account, AccountStore.RecordFile))!;
        if (Directory.Exists(own))
        {
            string to = Directory.CreateDirectory(Path.Combine(kept, "data")).FullName;
            foreach (string file in Directory.GetFiles(own))
                File.Move(file, Path.Combine(to, Path.GetFileName(file)));
        }
        foreach (string file in SupportLog.FilesOf(account).Where(File.Exists))
            File.Move(file, Path.Combine(kept, Path.GetFileName(file)));
        if (clearNote && File.Exists(AccountNote.PathOf(account)))
            File.Move(AccountNote.PathOf(account), Path.Combine(kept, "note.jsonl"));
        SharedFolderFixer.RemoveCopies(account);

        var times = ReadTimes();
        var at = DateTime.Now;
        times[account] = at;
        File.WriteAllText(TimesPath + ".tmp", JsonSerializer.Serialize(times, JsonOptions), new UTF8Encoding(false));
        File.Move(TimesPath + ".tmp", TimesPath, overwrite: true);
        ChangeLog.Add(new[] { new ChangeLog.Entry { At = at.AddMilliseconds(1), Account = account, Kind = Kind, Name = Kind, Before = "前の設定", After = "はじめから" } });
        ExecutionLogger.Info($"AccountReset: はじめからにした account={account} メモも={clearNote} よけた所={kept}");
        return kept;
    }
}
