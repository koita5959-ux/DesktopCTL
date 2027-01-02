using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// PC状況の記録（2027-01-02利用者合意）。アプリは使ううちに動きが増えることがあるため、固定したときからの変化を知らせ、範囲に入れるかは管理者が決める。
/// 公開する版にも入れる、アプリの機能（開発システムログとは別）。専用の画面は作らず、data\accounts\{アカウント} の「PC状況.txt」と「設定状況」に出す。
/// ・最初に読むのは「起動テスト」（2027-01-02利用者の決定）。固定するまでは、保存のたびに読みなおしてもとを置きかえ、固定したときの状態を確定する
/// ・固定したあとは、そのもとと比べる。もう一度起動テストか固定をしたら、もとを置きかえる
/// ・「決めた結果」はここで決めない。スタートアップ・アプリの許可・お知らせの扱いから、書くたびに読みなおす
/// ・見るだけで、何も変えない。起動項目への指示の全文・窓の題名・ファイルの中身は残さない
/// </summary>
internal static class PcState
{
    public const string StoreFile = "pc_state.json", ReportFile = "PC状況.txt";
    public const string Startup = "起動項目", Apps = "アプリ", Drives = "ドライブ", Defaults = "既定のアプリ", Printers = "プリンター", Folders = "自分のフォルダー";
    public const string Added = "増えた", Gone = "なくなった", Altered = "変わった";

    /// <summary>1つのもの。Value が前と違えば「変わった」になる。</summary>
    public sealed record Row(string Key, string Name, string Target = "", string Value = "");

    public sealed class Change
    {
        /// <summary>気づいた日時。</summary>
        public DateTime At { get; set; }
        public string Section { get; set; } = string.Empty;
        public string What { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string Before { get; set; } = string.Empty;
        public string After { get; set; } = string.Empty;
        /// <summary>今の決まりではどうなっているか。</summary>
        public string Now { get; set; } = string.Empty;
        /// <summary>分かる範囲での、仕事への関わりと、決める所。</summary>
        public string Effect { get; set; } = string.Empty;
        /// <summary>まだ決めていない。</summary>
        public bool Open { get; set; }
        public string Title => $"{Section}が{What}：{Name}";
    }

    public sealed class Store
    {
        public DateTime BaseAt { get; set; }
        /// <summary>もとが、固定したときの状態ならその日時。まだ固定していなければ null。</summary>
        public DateTime? FixedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public Dictionary<string, List<Row>> Base { get; set; } = new();
        public List<Change> Changes { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static Store? Load(string account)
    {
        try
        {
            string path = AccountStore.PathFor(account, StoreFile);
            return File.Exists(path) ? JsonSerializer.Deserialize<Store>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ExecutionLogger.Warn($"PcState: 読めない error={ex.Message}");
            return null;
        }
    }

    /// <summary>今のアカウントで、増えた起動項目に気づいた日時（StartupPlan.IdOf → 日時）。</summary>
    public static Dictionary<string, DateTime> StartupFound() => FoundIn(Load(AccountRole.CurrentAccountName));

    private static Dictionary<string, DateTime> FoundIn(Store? store) =>
        store?.Changes.Where(c => c.Section == Startup && c.What == Added).GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First().At) ?? new();

    /// <summary>
    /// 今の状態と、決めた結果で、記録を書きかえる（今のアカウントの分）。起動テストも固定もまだなら、何もしない。書けたら true。
    /// 起動項目の読み取りは、呼ぶ側で済ませて渡す。失敗しても、もとの処理は止めない。
    /// </summary>
    public static bool Update(AdminPolicy policy, List<SignInItems.Item> items, string when, bool justFixed = false, bool launchTest = false)
    {
        try
        {
            string account = AccountRole.CurrentAccountName;
            using var mutex = new Mutex(false, "DesktopCTL_PcState");
            bool owned = false;
            try
            {
                try { owned = mutex.WaitOne(20000); }
                catch (AbandonedMutexException) { owned = true; }
                if (!owned) return false;
                var old = Load(account);
                bool isFixed = SetupProgress.IsFixedHere(policy);
                if (old == null && !isFixed && !launchTest) return false;
                bool rebase = Rebases(old, isFixed, justFixed, launchTest);
                var record = RestoreStateStore.Load(AccountStore.ReadPath(account, AccountStore.RecordFile), RestoreStateStore.SnapshotProfileName);
                var found = FoundIn(old);
                var open = items.Where(i => StartupPlan.IsNewHere(policy, i, found)).Select(StartupPlan.IdOf).ToHashSet();
                var store = Merge(old, Collect(items), DateTime.Now, rebase, open);
                store.FixedAt = isFixed && (rebase || old == null) ? store.BaseAt : rebase ? null : old?.FixedAt;
                store.Changes.RemoveAll(c => !Explain(c, policy, record, items, FoundIn(store)));
                foreach (var c in store.Changes.Where(c => old?.Changes.Any(o => o.Section == c.Section && o.Key == c.Key && o.What == c.What && o.Now == c.Now) != true))
                    ExecutionLogger.Info($"PcState: {c.Title} 今={c.Now} target={c.Target}");
                string path = AccountStore.PathFor(account, StoreFile);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                Replace(path, JsonSerializer.Serialize(store, JsonOptions));
                Replace(AccountStore.PathFor(account, ReportFile), Report(store, policy, account));
                ExecutionLogger.Info($"PcState: 書いた 時点={when} もと={store.BaseAt:MM/dd HH:mm} 固定={store.FixedAt:MM/dd HH:mm} 変化={store.Changes.Count} まだ決めていない={store.Changes.Count(c => c.Open)}");
                return true;
            }
            finally { if (owned) mutex.ReleaseMutex(); }
        }
        catch (Exception ex) { ExecutionLogger.Error("PcState: 書けなかった", ex); return false; }
    }

    /// <summary>もとを、今の状態に置きかえるか。固定中は、固定した瞬間だけ。固定する前は、起動テストと、そのあとの保存のたび。</summary>
    internal static bool Rebases(Store? old, bool isFixed, bool justFixed, bool launchTest) =>
        justFixed || !isFixed && (launchTest || old is { FixedAt: null });

    private static void Replace(string path, string text)
    {
        File.WriteAllText(path + ".tmp", text, new UTF8Encoding(true));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    // ===== 比べる =====

    /// <summary>
    /// 前の記録と今の状態から、新しい記録を作る。読めなかった項目（null）は、変わったと言わずに前のまま残す。
    /// open は、まだ決めていない起動項目。固定しなおしても、決めていないものは「増えた」のまま残す。
    /// </summary>
    internal static Store Merge(Store? old, Dictionary<string, List<Row>?> current, DateTime now, bool rebase, IReadOnlySet<string> open)
    {
        bool fresh = old == null || rebase;
        var store = new Store { BaseAt = fresh ? now : old!.BaseAt, UpdatedAt = now, Base = new(old?.Base ?? new()) };
        foreach (var (section, rows) in current)
        {
            if (rows == null)
            {
                store.Changes.AddRange(old?.Changes.Where(c => c.Section == section) ?? Enumerable.Empty<Change>());
                continue;
            }
            if (fresh || !store.Base.ContainsKey(section)) store.Base[section] = rows.Where(r => section != Startup || !open.Contains(r.Key)).ToList();
            var before = store.Base[section];
            void Note(string what, Row row, string was, string after) => store.Changes.Add(new Change
            {
                At = old?.Changes.FirstOrDefault(c => c.Section == section && c.What == what && c.Key == row.Key && c.After == after)?.At ?? now,
                Section = section, What = what, Key = row.Key, Name = row.Name, Target = row.Target, Before = was, After = after
            });
            foreach (var r in rows)
                if (before.FirstOrDefault(b => b.Key == r.Key) is not { } b) Note(Added, r, string.Empty, r.Value);
                else if (b.Value != r.Value) Note(Altered, r, b.Value, r.Value);
            foreach (var b in before.Where(b => !rows.Any(r => r.Key == b.Key))) Note(Gone, b, b.Value, string.Empty);
        }
        return store;
    }

    /// <summary>今の決まりではどうなっているかを、設定から読んで入れる。知らせることがなければ false。</summary>
    internal static bool Explain(Change c, AdminPolicy policy, Profile? record, List<SignInItems.Item> items, IReadOnlyDictionary<string, DateTime> found)
    {
        (c.Open, c.Now, c.Effect) = (false, "決めることはありません", string.Empty);
        if (c.Section == Startup && c.What == Added)
        {
            if (items.FirstOrDefault(i => StartupPlan.IdOf(i) == c.Key) is not { } item) return true;
            bool usable = AppCatalog.IsPathUsable(policy, item.Program);
            // 許可したアプリが自分で足す、決まった時刻の予定（更新など）は、ここでも数えない（StartupPlan.IsNewHere と同じ）。
            if (usable && item.Task && !item.IsScript) return false;
            c.Open = StartupPlan.IsNewHere(policy, item, found);
            c.Now = usable ? c.Open ? "まだ確かめていません（今の許可では、固定しても動きます）" : "範囲に入っています"
                : c.Open ? "まだ決めていません（決めるまでは、固定すると止まります）" : "入れないと決めました（固定すると止まります）";
            var drives = SignInItems.DrivesOf(item, FileDrives(record));
            c.Effect = (usable ? "" : drives.Count > 0 ? $"入れないと、{string.Join("・", drives)} にあるファイルは開けません。" : "入れないと何に困るかは、ここでは分かりません。いつもの仕事ができるなら、入れなくてかまいません。") +
                       (c.Open ? "「スタートアップ」で確かめて、「保存」を押してください。" : "");
        }
        else if (c.Section == Apps && c.What == Added)
        {
            bool usable = HandledList.IsUsable(policy, c.Target);
            string key = StartupPlan.KeyOf(c.Target);
            bool refused = policy.LeftAt(t => StartupPlan.KeyOf(t) == key) != null || policy.Range.DeniedApps.Concat(policy.Apps.Where(a => !a.Allowed).Select(a => a.Key)).Any(k => StartupPlan.KeyOf(k) == key);
            c.Open = !usable && !refused;
            c.Now = usable ? "範囲に入っています" : refused ? "入れないと決めました（固定すると開けません）" : "まだ決めていません（決めるまでは、固定すると開けません）";
            c.Effect = c.Open ? "仕事で使うときは「アプリの許可」で選んで「保存」を押してください。使わないなら、選ばずに保存すれば決まります。" : "";
        }
        else if (c.Section == Apps && c.What == Gone)
        {
            string key = StartupPlan.KeyOf(c.Target);
            if (policy.Apps.Any(a => a.Allowed && StartupPlan.KeyOf(a.Key) == key)) c.Effect = "許可してあるアプリです。仕事で使うなら、入れなおしてください。";
        }
        else if (c.Section == Drives && c.What != Added)
        {
            var files = (record?.Entries ?? new List<ProfileEntry>()).Select(e => e.FilePath ?? string.Empty).Where(f => f.StartsWith(c.Key + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
            if (files.Count > 0)
                c.Effect = $"記録した画面の {files.Count} 件が、ここにあるファイルです。" + (c.What == Gone ? SignInItems.HintFor(files[0], policy).Trim() : "");
        }
        return true;
    }

    private static List<string> FileDrives(Profile? record) => (record?.Entries ?? new List<ProfileEntry>()).Select(e => e.FilePath ?? string.Empty)
        .Where(f => f.Length > 2 && f[1] == ':').Select(f => f[..2].ToUpperInvariant()).Concat(StartupCheck.NetworkDrives()).Distinct().ToList();

    // ===== 書く =====

    public const string Announce = "アプリは、使ううちに動きが増えることがあります。DesktopCTL は、固定したときからの変化をお知らせします。増えたものを範囲に入れるかどうかは、管理者が決めます。";

    internal static string Report(Store store, AdminPolicy policy, string account)
    {
        var text = new StringBuilder();
        text.AppendLine($"PC状況（{account}）　{store.UpdatedAt:yyyy/MM/dd HH:mm} 現在").AppendLine();
        text.AppendLine(Announce);
        text.AppendLine($"{(store.FixedAt != null || SetupProgress.IsFixedHere(policy) ? $"比べるもと：{store.BaseAt:yyyy/MM/dd HH:mm} に固定したときの状態" : $"{store.BaseAt:yyyy/MM/dd HH:mm} に読んだ状態（固定すると、そのときの状態で確定します）")}　／　今は{(SetupProgress.IsFixedHere(policy) ? "固定中" : "固定していません")}");
        void Part(string title, IEnumerable<Change> changes)
        {
            text.AppendLine().AppendLine($"■ {title}");
            var list = changes.OrderByDescending(c => c.At).ToList();
            if (list.Count == 0) text.AppendLine("ありません");
            foreach (var c in list)
            {
                text.AppendLine($"・{c.Title}（{c.At:MM/dd HH:mm} に気づきました）");
                if (c.Before.Length > 0 || c.After.Length > 0) text.AppendLine($"　　前 → 後：{Or(c.Before)} → {Or(c.After)}");
                text.AppendLine($"　　今：{c.Now}");
                if (c.Effect.Length > 0) text.AppendLine($"　　{c.Effect.Replace("\n", " ")}");
                if (c.Target.Length > 0) text.AppendLine($"　　場所：{c.Target}");
            }
        }
        static string Or(string value) => value.Length > 0 ? value : "なし";
        Part("まだ決めていないもの", store.Changes.Where(c => c.Open));
        Part("決めたもの", store.Changes.Where(c => !c.Open && IsChoice(c)));
        Part("そのほかに変わったこと（決めることはありません）", store.Changes.Where(c => !c.Open && !IsChoice(c)));
        text.AppendLine().AppendLine("※気づけるのは、起動項目・アプリ・ドライブなどとして現れた変化です。アプリの画面の中だけで増えた機能には、気づけません。");
        return text.ToString();
    }

    private static bool IsChoice(Change c) => c.What == Added && c.Section is Startup or Apps;

    // ===== 集める =====

    private static Dictionary<string, List<Row>?> Collect(List<SignInItems.Item> items)
    {
        var result = new Dictionary<string, List<Row>?>();
        void Section(string name, Func<IEnumerable<Row>> read)
        {
            try { result[name] = read().GroupBy(r => r.Key).Select(g => g.First()).ToList(); }
            catch (Exception ex)
            {
                result[name] = null;
                ExecutionLogger.Warn($"PcState: 読めない {name} error={ex.Message}");
            }
        }
        Section(Startup, () => items.Select(i => new Row(StartupPlan.IdOf(i), $"{i.Label}（{i.Owner}）", i.File.Length > 0 ? i.File : i.Program)));
        Section(Apps, () => AppPermissionPanel.Listed().Select(a => new Row(StartupPlan.KeyOf(a.Key), AppNames.Of(a.Key, a.Name), a.Key)));
        // 抜き差しするもの（USBメモリーやディスク）は、変化として数えない。
        Section(Drives, () => DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Network).Select(d =>
            new Row(d.Name[..2].ToUpperInvariant(), d.Name[..2], "", d.DriveType == DriveType.Network ? "ほかの機器 " + PcLayout.NetworkPath(d.Name) : "内蔵")));
        Section(Defaults, () => new[] { (".pdf", "PDF"), (".txt", "テキスト"), (".docx", "Word の文書"), (".xlsx", "Excel の表"), (".csv", "CSV"), (".jpg", "写真"), ("http", "Web ページ"), ("mailto", "メール") }
            .Select(k => new Row(k.Item1, k.Item2, "", DefaultApp(k.Item1))));
        Section(Printers, () =>
        {
            string standard = new System.Drawing.Printing.PrinterSettings().PrinterName;
            return System.Drawing.Printing.PrinterSettings.InstalledPrinters.Cast<string>().Select(p => new Row(p, p, "", p == standard ? "いつも使うプリンター" : "")).ToList();
        });
        Section(Folders, () => new[] { ("デスクトップ", Environment.SpecialFolder.DesktopDirectory), ("ドキュメント", Environment.SpecialFolder.MyDocuments), ("ピクチャ", Environment.SpecialFolder.MyPictures) }
            .Select(f => new Row(f.Item1, f.Item1, "", Environment.GetFolderPath(f.Item2))));
        return result;
    }

    /// <summary>決めてあるアプリの名前。分からなければ、Windows の中の印のまま。</summary>
    private static string DefaultApp(string kind)
    {
        using var key = Registry.CurrentUser.OpenSubKey(kind.StartsWith('.')
            ? $@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{kind}\UserChoice" : $@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\{kind}\UserChoice");
        if (key?.GetValue("ProgId") is not string id) return "決めていない";
        using var app = Registry.ClassesRoot.OpenSubKey($@"{id}\Application");
        string? name = app?.GetValue("ApplicationName") as string;
        if (name?.StartsWith('@') == true && app!.GetValue("AppUserModelID") is string model) name = AppNames.FromWindows(model);
        return string.IsNullOrWhiteSpace(name) || name.StartsWith('@') ? id : name;
    }
}
