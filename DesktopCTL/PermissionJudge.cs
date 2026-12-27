namespace DesktopCTL;

/// <summary>
/// いまの許可範囲で、その実行ファイルが固定中に動くか（2026-12-22 設計書 4-1）。
/// AppLockerRestriction が書くルールと同じ答えになることが唯一の基準。ルールの作り方を変えたら、ここも合わせる。
/// 「どのアプリのものか」は AppComposition.Covers で見る（こちらは「動くか」だけ）。
/// 署名のルール（発行元＋製品＋ファイル名）は、入口そのもの・構成のファイルそのものとしてだけ見る
/// （ほかの場所の同じ名前まで通るかは数えない。迷ったら「止まる」と答える側に倒す）。
/// </summary>
internal static class PermissionJudge
{
    public static bool Passes(string path, IReadOnlyCollection<AdminPolicy.AllowedApp> apps, AdminPolicy? policy,
        IReadOnlyCollection<string>? denied = null)
    {
        // 1. DesktopCTL 本体
        string self = Environment.ProcessPath ?? Application.ExecutablePath;
        if (AppComposition.SamePath(path, self))
            return true;

        // 1b. 「仕事の範囲」で使えないにしたもの。Windows は拒否を先に見る。
        if (AppCatalog.IsDenied(path, denied ?? policy?.Range.DeniedApps))
            return false;

        // 2. Windows の中（止めている場所を除く）
        if (AppCatalog.IsUnder(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows)))
            return !WindowsExceptions.Stops(path, policy?.Restriction?.WindowsExceptions);

        // 6. 許可したストアアプリの中身（%PROGRAMFILES%\WindowsApps\<名前>_<版>_…）
        string windowsApps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        if (AppCatalog.IsUnder(path, windowsApps))
        {
            string folder = path.Substring(windowsApps.Length + 1).Split('\\')[0];
            return apps.Any(a => a.Allowed && AppCatalog.FamilyOf(a.Key) is { } family &&
                                 folder.StartsWith(family[..family.LastIndexOf('_')] + "_", StringComparison.OrdinalIgnoreCase));
        }

        // 7. 調査用の許可がオンのときの Git（AppLockerRestriction.GitRow と同じ場所）
        if (policy?.InvestigationMode == true &&
            AppCatalog.IsUnder(path, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git")))
            return true;

        foreach (var app in apps.Where(a => a.Allowed))
        {
            if (EntryPasses(app, path, apps) || ComponentPasses(app, path, apps, policy))
                return true;
        }
        return false;
    }

    /// <summary>入口の行（AppLockerRestriction.BuildRow）：入口そのものと、入口のフォルダー（一覧にあって許可していないアプリは例外）。</summary>
    private static bool EntryPasses(AdminPolicy.AllowedApp app, string path, IReadOnlyCollection<AdminPolicy.AllowedApp> apps)
    {
        string key = app.Key;
        if (!key.Contains('\\') || AppLockerRestriction.UserLocationReason(key) != null)
            return false;
        string full;
        try { full = Path.GetFullPath(key); }
        catch { return false; }
        if (AppComposition.SamePath(full, path))
            return true;
        string? folder = AppCatalog.CompanionFolder(full);
        return folder != null && InFolderRule(path, folder, apps);
    }

    /// <summary>構成の行（AppLockerRestriction.ComponentRows）。通さないもの・アプリのフォルダーと言えない場所は行を作らない。</summary>
    private static bool ComponentPasses(AdminPolicy.AllowedApp app, string path, IReadOnlyCollection<AdminPolicy.AllowedApp> apps, AdminPolicy? policy)
    {
        foreach (var c in app.Components)
        {
            if (AppComposition.RefuseReason(c.Path, policy) != null)
                continue;
            if (c.Kind == AppComposition.KindFolder)
            {
                if (AppComposition.IsAppFolder(c.Path) && InFolderRule(path, c.Path, apps))
                    return true;
            }
            else if (AppComposition.SamePath(c.Path, path))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>フォルダーごと通すルール（フォルダー\*）に当たり、例外（AppCatalog.CompanionExceptions）に入らないか。</summary>
    private static bool InFolderRule(string path, string folder, IReadOnlyCollection<AdminPolicy.AllowedApp> apps) =>
        AppCatalog.IsUnder(path, folder) &&
        !AppCatalog.CompanionExceptions(folder, apps).Any(e => AppComposition.SamePath(e, path));
}
