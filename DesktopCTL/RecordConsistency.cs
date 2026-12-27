using Level = DesktopCTL.ProhibitionJudge.Level;

namespace DesktopCTL;

/// <summary>
/// 画面の記録と、決めた範囲・アプリの許可が食い違わないかを見る（docs/企画_仕事の範囲/設計企画書.md 4章）。
/// 仕事の範囲・アプリの許可・起動の固定が、同じ見方を使う。
/// </summary>
internal static class RecordConsistency
{
    /// <summary>記録した画面のアプリ1つと、それを使っている画面の名前。</summary>
    public sealed record RecordedApp(string Key, string Name, List<string> Screens);

    public static List<RecordedApp> Apps(Profile? record) =>
        (record?.Entries ?? new List<ProfileEntry>())
            .Select(e => (Key: AppPermissionPanel.KeyOf(e), Entry: e))
            .Where(x => x.Key.Length > 0)
            .GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RecordedApp(g.Key, AppName(g.First().Entry), g.Select(x => ScreenName(x.Entry)).Distinct().ToList()))
            .ToList();

    private static string AppName(ProfileEntry e) => string.IsNullOrWhiteSpace(e.ApplicationName) ? e.ProcessName : e.ApplicationName;

    /// <summary>記録した画面の呼び名。ファイルがあればその名前、なければ題名。</summary>
    public static string ScreenName(ProfileEntry e)
    {
        string? path = LocalPath(e);
        if (path != null)
            return Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } name ? name : path;
        string title = e.CapturedWindowTitle ?? string.Empty;
        foreach (var tail in new[] { " - Google Chrome", " - Microsoft​ Edge", " - Microsoft Edge" })
            if (title.EndsWith(tail, StringComparison.Ordinal)) title = title[..^tail.Length];
        return title.Length > 0 ? title : AppName(e);
    }

    /// <summary>記録した画面が開いている場所（file:// の形も直す）。サイトや「PC」などは null。</summary>
    public static string? LocalPath(ProfileEntry e)
    {
        string path = AppPaths.ExpandUserPath(e.FilePath);
        if (path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(path, UriKind.Absolute, out var uri))
            path = uri.LocalPath;
        path = path.Replace('/', '\\');
        return path.StartsWith("::", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path) ? null : path;
    }

    /// <summary>記録した画面が見ているサイト。サイトでなければ null。</summary>
    public static Uri? Site(ProfileEntry e) =>
        Uri.TryCreate(e.FilePath, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri!.Host.Length > 0 ? uri : null;

    /// <summary>記録した画面の1つが、その行でどうなるか。</summary>
    public static Level LevelOf(ProfileEntry e, IReadOnlyCollection<AdminPolicy.Prohibition> rows)
    {
        if (rows.Count == 0) return Level.None;
        if (Site(e) is { } site) return ProhibitionJudge.ForSite(site.AbsoluteUri, rows);
        if (LocalPath(e) is not { } path || path.StartsWith(@"\\", StringComparison.Ordinal)) return Level.None;
        string? folder = IsFolder(e, path) ? path : Path.GetDirectoryName(path);
        return folder == null ? Level.None : ProhibitionJudge.ForPlace(FolderAcl.FinalPath(folder) ?? folder, rows);
    }

    public static bool IsFolder(ProfileEntry e, string path) =>
        e.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase) || path.Length <= 3 ||
        (!path.StartsWith(@"\\", StringComparison.Ordinal) && Directory.Exists(path));

    /// <summary>同じアプリか（soffice.exe と soffice.bin、同じストアアプリの別の入口も同じとみなす）。</summary>
    public static bool SameApp(string a, string b) =>
        a.Equals(b, StringComparison.OrdinalIgnoreCase) || AppCatalog.IsSameProgram(a, b) ||
        (AppCatalog.FamilyOf(a) is { } family && family.Equals(AppCatalog.FamilyOf(b), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// そのアプリを「使えない」にすると、記録した画面が開かなくなる理由。なければ null。
    /// ① 記録した画面のアプリそのもの ② 起動テストで、記録した画面のアプリから動いたプログラムが止まるようになる
    /// </summary>
    public static string? WhyNeeded(AdminPolicy.AllowedApp app, List<AdminPolicy.AllowedApp> before, List<AdminPolicy.AllowedApp> after,
        List<string> deniedBefore, List<string> deniedAfter, AdminPolicy policy, Profile? record, LaunchTestRecord? test)
    {
        var recorded = Apps(record);
        if (recorded.FirstOrDefault(r => SameApp(r.Key, app.Key)) is { } self)
            return $"{app.Name} は、記録した画面の{Quote(self.Screens)}で使っています。";
        foreach (var program in test?.Programs.Where(p => p.DuringApp == null && !p.AlreadyRunning) ?? [])
        {
            // 記録した画面のアプリから動いたものだけを見る（関係のない常駐の部品で拒まない）。
            var chain = program.Parents.Prepend(program.Path).ToList();
            var owner = recorded.FirstOrDefault(r => !Path.GetFileName(r.Key).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                chain.Any(p => before.Any(a => a.Allowed && SameApp(a.Key, r.Key) && AppComposition.Covers(a, p))));
            if (owner != null && PermissionJudge.Passes(program.Path, before, policy, deniedBefore) &&
                !PermissionJudge.Passes(program.Path, after, policy, deniedAfter))
                return $"{app.Name} の中の {Path.GetFileName(program.Path)} を、記録した画面の{Quote(owner.Screens)}（{owner.Name}）が使っています。";
        }
        return null;
    }

    private static string Quote(List<string> screens) =>
        string.Join("", screens.Take(3).Select(s => $"「{s}」")) + (screens.Count > 3 ? "など" : "");

    /// <summary>拒むときの文。いつも、何が・なぜ・どうすれば の順。</summary>
    public static string Refusal(string why) =>
        "「使えない」にできません。画面の記録と合わなくなります。\n\n" + why + "\n\n止めるときは、この画面を閉じてから記録しなおしてください。";

    /// <summary>「使えない」に決めたアプリのうち、今の記録が使っているもの。</summary>
    public static List<RecordedApp> DeniedButRecorded(WorkRange range, Profile? record) =>
        Apps(record).Where(r => range.DeniedApps.Any(d => SameApp(d, r.Key))).ToList();

    /// <summary>記録した画面にあるのに、許可していないアプリ（止めるもの・許可できない場所のものは数えない）。</summary>
    public static List<RecordedApp> NotAllowed(AdminPolicy? policy, Profile? record) =>
        policy == null ? new() : Apps(record).Where(r =>
                !AppCatalog.IsRestrictedTool(r.Key) && AppLockerRestriction.CannotAllowReason(r.Key) == null &&
                !AppCatalog.Judge(policy, policy.Apps.FirstOrDefault(a => a.Key.Equals(r.Key, StringComparison.OrdinalIgnoreCase)) ??
                                          new AdminPolicy.AllowedApp { Key = r.Key, Name = r.Name }).Usable)
            .ToList();
}
