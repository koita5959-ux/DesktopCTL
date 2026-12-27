namespace DesktopCTL;

/// <summary>
/// 「仕事の範囲」の「できること」のうち、アプリの扱い（docs/企画_仕事の範囲/設計企画書.md 2-3）。
/// 正はアプリの許可（policy.Apps）の1つだけで、ここは同じものを別の見せ方で出し、変えた分だけを覚えておく。
/// 許可がなくても動く Windows の中のアプリは、拒否（WorkRange.DeniedApps）で止める。
/// </summary>
internal sealed class WorkRangeApps
{
    /// <summary>できることの束。アプリの許可の分け方をそのまま使う。</summary>
    public static readonly (string Title, string Category)[] Bundles =
    {
        ("文書や表を作る", AppCatalog.CategoryOffice), ("Web を見る", AppCatalog.CategoryBrowser), ("PDFや画像を扱う", AppCatalog.CategoryAdobe),
        ("切り取り・メモ・計算", AppCatalog.CategoryBasic), ("そのほかの業務アプリ", AppCatalog.CategoryOther)
    };
    public const string WindowsTitle = "Windowsの機能";
    public const string RemoteTitle = "ほかのPCを遠隔で操作する";

    public sealed record Row(string Title, string Key, string Name, bool Usable, bool Locked, string From, bool CanChange);

    private readonly AdminPolicy _policy;
    private readonly Profile? _record;
    private readonly List<RecordConsistency.RecordedApp> _recorded;
    public LaunchTestRecord? Test { get; }

    public WorkRangeApps(AdminPolicy policy, Profile? record)
    {
        _policy = policy;
        _record = record;
        _recorded = RecordConsistency.Apps(record);
        Test = LaunchTestRecord.LoadFor(record);
    }

    /// <summary>変えた分を当てた、アプリの許可の一覧（元の一覧には触れない）。</summary>
    public List<AdminPolicy.AllowedApp> Apps(IReadOnlyDictionary<string, bool> choice) =>
        _policy.Apps.Select(a => new AdminPolicy.AllowedApp
        {
            Key = a.Key, Name = a.Name, Source = a.Source, ScannedAt = a.ScannedAt, Components = a.Components.ToList(),
            Allowed = choice.TryGetValue(a.Key, out bool allowed) ? allowed : a.Allowed
        }).ToList();

    private AdminPolicy With(IReadOnlyDictionary<string, bool> choice, WorkRange range) => new()
    {
        Apps = Apps(choice), Range = range, Restriction = _policy.Restriction, InvestigationMode = _policy.InvestigationMode
    };

    private RecordConsistency.RecordedApp? RecordedBy(string key) => _recorded.FirstOrDefault(r => RecordConsistency.SameApp(r.Key, key));

    /// <summary>「アプリごとに決める」に並べるもの。止めるもの（設定・コマンドなど）は出さない。</summary>
    public List<Row> Rows(IReadOnlyDictionary<string, bool> choice, WorkRange range)
    {
        var view = With(choice, range);
        var rows = new List<Row>();
        foreach (var app in view.Apps)
        {
            string category = AppCatalog.CategoryOf(app.Key);
            bool inWindows = AppCatalog.IsUnder(app.Key, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            if (category == AppCatalog.CategoryRestricted || IsRemote(app.Key) || app.Key.EndsWith("GoogleIMEJaBroker.exe", StringComparison.OrdinalIgnoreCase) ||
                (inWindows && !AppCatalog.CanDeny(app.Key)) || (AppCatalog.FamilyOf(app.Key) is { } family && AppCatalog.IsWindowsFamily(family)) ||
                app.Key.StartsWith(@"%LOCALAPPDATA%\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase))
                continue;
            string title = Bundles.FirstOrDefault(b => b.Category == category).Title ?? WindowsTitle;
            string? cannot = AppLockerRestriction.CannotAllowReason(app.Key);
            var user = RecordedBy(app.Key);
            rows.Add(new Row(title, app.Key, app.Name, AppCatalog.Judge(view, app).Usable, user != null,
                cannot ?? (user != null ? $"記録した画面（{string.Join("、", user.Screens)}）"
                    : inWindows ? "許可がなくても動くため、ここで止める"
                    : category == AppCatalog.CategoryBasic ? "基本の道具" : string.Empty), cannot == null));
        }
        if (HasRemote)
            rows.Add(new Row(RemoteTitle, AppCatalog.RemoteDesktop, "リモート デスクトップ接続", !AppCatalog.IsDenied(AppCatalog.RemoteDesktop, range.DeniedApps),
                RecordedBy(AppCatalog.RemoteDesktop) != null, "許可がなくても動くため、ここで止める", true));
        return rows;
    }

    private static bool IsRemote(string key) => Path.GetFileName(key).Equals("mstsc.exe", StringComparison.OrdinalIgnoreCase);
    public static bool HasRemote => File.Exists(AppCatalog.RemoteDesktop);

    /// <summary>
    /// 1つのアプリを、使える・使えないにする。choice と range を書きかえ、できなければ理由の文を返す（書きかえない）。
    /// </summary>
    public string? Change(Dictionary<string, bool> choice, WorkRange range, string key, bool usable)
    {
        var before = With(choice, range);
        var app = before.Apps.FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ??
                  new AdminPolicy.AllowedApp { Key = key, Name = AppCatalog.NameOf(key, before.Apps) };
        var nextChoice = new Dictionary<string, bool>(choice, StringComparer.OrdinalIgnoreCase);
        var nextRange = range.Copy();
        void Allow(string k, bool value)
        {
            // 保存してある扱いと同じなら、変えた分から外す。
            if (_policy.Apps.FirstOrDefault(a => a.Key.Equals(k, StringComparison.OrdinalIgnoreCase)) is not { } saved) return;
            if (saved.Allowed == value) nextChoice.Remove(k); else nextChoice[k] = value;
        }
        if (usable)
        {
            if (AppLockerRestriction.CannotAllowReason(key) is { } cannot)
                return $"「使える」にできません。\n\n{app.Name}：{cannot}。";
            nextRange.DeniedApps.RemoveAll(d => AppCatalog.IsDenied(key, new[] { d }));
            if (!IsUsable(With(nextChoice, nextRange), key)) Allow(key, true);
        }
        else
        {
            // 同じアプリの別の入口（soffice.exe と soffice.bin など）も一緒に外す。片方が残ると、使えるままになるため。
            foreach (var same in before.Apps.Where(a => a.Allowed && RecordConsistency.SameApp(a.Key, key)).ToList())
                Allow(same.Key, false);
            if (AppCatalog.CanDeny(key) && IsUsable(With(nextChoice, nextRange), key)) nextRange.DeniedApps.Add(key);
            var after = With(nextChoice, nextRange);
            if (RecordConsistency.WhyNeeded(app, before.Apps, after.Apps, range.DeniedApps, nextRange.DeniedApps, before, _record, Test) is { } why)
                return RecordConsistency.Refusal(why);
        }
        choice.Clear();
        foreach (var (k, v) in nextChoice) choice[k] = v;
        range.DeniedApps = nextRange.DeniedApps;
        return null;
    }

    private static bool IsUsable(AdminPolicy policy, string key) =>
        AppCatalog.Judge(policy, policy.Apps.FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? new AdminPolicy.AllowedApp { Key = key }).Usable;

    /// <summary>変えた分のうち、記録しなおしてぶつかるようになったもの・一覧からなくなったものを外す。</summary>
    public void Clean(Dictionary<string, bool> choice)
    {
        foreach (var key in choice.Keys.ToList())
            if (_policy.Apps.FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is not { } saved ||
                saved.Allowed == choice[key] || (!choice[key] && RecordedBy(key) != null))
                choice.Remove(key);
    }

    /// <summary>サイトとダウンロードの決まりが効かない、使えるブラウザーの名前。</summary>
    public static List<string> OtherBrowsers(IEnumerable<Row> rows) =>
        rows.Where(r => r.Usable && r.Title == Bundles[1].Title && Path.GetFileName(r.Key).ToLowerInvariant() is not ("chrome.exe" or "msedge.exe"))
            .Select(r => r.Name).Distinct().ToList();

    /// <summary>遠隔操作のアプリのうち、許可してあるため使えるもの（リモート デスクトップ接続のほか）。</summary>
    public static List<string> OtherRemotes(IEnumerable<Row> rows) =>
        rows.Where(r => r.Usable && new[] { "rustdesk", "teamviewer", "anydesk", "vncviewer", "chromeremotedesktop", "MicrosoftCorporationII.Windows365", "Microsoft.RemoteDesktop" }
                .Any(n => (r.Key.Contains('\\') ? Path.GetFileName(r.Key) : r.Key).Contains(n, StringComparison.OrdinalIgnoreCase)))
            .Select(r => r.Name).Distinct().ToList();

    /// <summary>入力された文字を、サイトの名前（ホスト名）へ直す。直せなければ null。</summary>
    public static string? SiteOf(string text)
    {
        text = text.Trim();
        if (text.Length == 0 || text.Contains('*') || text.Any(char.IsWhiteSpace)) return null;
        if (!text.Contains("://")) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        string host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        return host == "localhost" || (host.Contains('.') && host.Split('.').All(p => p.Length > 0)) ? host : null;
    }
}
