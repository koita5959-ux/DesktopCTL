using System.Diagnostics;

namespace DesktopCTL;

/// <summary>
/// 「試して直す」の下段「これまでの扱い」の1行（2026-12-28 利用者の依頼）。
/// Stale＝そのあとの変更（アプリの許可・仕事の範囲・画面の記録・決めなおし）で、決めたことと今の設定が合わなくなったもの。画面ではグレーにする。
/// </summary>
internal sealed record HandledRow(DateTime At, string Key, string What, string Decision, string Now, bool Stale, string From, string Detail);

/// <summary>試し・お知らせで決めたことを1件ずつ並べ、今の設定と照らす。照らすだけで、何も書きかえない。</summary>
internal static class HandledList
{
    private const string UsedHead = "使えた:", ScreenHead = "画面:", WindowHead = "窓:";
    internal const string TroubleHead = "困った:";

    /// <summary>決めたことの相手の、見せる名前。</summary>
    public static string Label(AdminPolicy policy, string key) =>
        key.StartsWith(TroubleHead, StringComparison.Ordinal) ? "「困った」"
        : key.StartsWith(ScreenHead, StringComparison.Ordinal) ? ScreenApp(policy, key[ScreenHead.Length..].Split('|')[0]) + " を開けなかった"
        : key.StartsWith(WindowHead, StringComparison.Ordinal) ? "どのアプリか分からない知らせ"
        : NameOf(policy, key.StartsWith(UsedHead, StringComparison.Ordinal) ? key[UsedHead.Length..] : key);

    /// <summary>新しい順。</summary>
    public static List<HandledRow> Build(AdminPolicy policy, Profile? record, PcLayout layout, IEnumerable<TrialRecord> trials)
    {
        var rows = new List<HandledRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var places = WorkRangePlan.Create(policy, record, policy.Range, layout).Rows();
        string savedAt = $"アプリの許可の保存 {When(policy.AppsSavedAt)}　仕事の範囲の保存 {When(policy.RangeSavedAt)}";

        void Add(DateTime at, string key, string id, string what, string decision, string now, bool stale, string from, string about, string place)
        {
            if (!stale && id.Length > 0 && seen.Contains(id)) (now, stale) = ("あとで決めなおした", true);
            if (id.Length > 0) seen.Add(id);
            rows.Add(new HandledRow(at, key, what, decision, now, stale, from,
                $"{what}\n" + (about.Length > 0 ? $"何か：{about}\n" : "") + $"決めたこと：{decision}（{at:yyyy/MM/dd HH:mm}、{from}）\n今の状態：{now}" +
                (stale ? $"\n　※決めたあとに設定が変わったため、グレーにしています。{savedAt}" : "") + (place.Length > 0 && AppNames.ProgramOf(place) is { Length: > 0 } program ? $"\nプログラム：{program}" : "") + (place.Length > 0 ? $"\n場所：{place}" : "")));
        }

        foreach (var t in trials.Where(t => t.EndedAt != null).OrderByDescending(t => t.StartedAt))
        {
            string from = t.FromNotices ? "お知らせから" : $"{t.StartedAt:MM/dd HH:mm} の試し（{t.Minutes}分）" + (t.Interrupted ? "・途中で終了" : "");
            var fixedIds = t.Fixes.Select(f => Id(f.Target)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var f in t.Fixes)
            {
                string now = f.Kind switch
                {
                    FixChange.Place => WorkRangePlan.Word(ProhibitionJudge.ForPlace(f.Target, places)),
                    FixChange.Site => policy.Range.CanSeeOtherSites || policy.Range.AddedSites.Contains(f.Target, StringComparer.OrdinalIgnoreCase) ? "見られる" : "見られない",
                    _ => IsUsable(policy, f.Target) ? "使える" : "使えない"
                };
                bool stale = t.Undone || now != f.After;
                // 元に戻した直しは、その前の扱いを上書きしたことにしない。
                Add(t.FixedAt ?? t.StartedAt, f.Target, t.Undone ? "" : Id(f.Target), f.Name, $"直した：{f.Before} → {f.After}",
                    t.Undone ? $"「直す前に戻す」で戻した（今は{now}）" : stale ? $"その後の変更で、今は{now}" : $"直したとおり（{now}）",
                    stale, from, f.Kind == FixChange.App ? About(f.Target) : "", f.Target);
            }
            foreach (var a in t.Answers.Where(a => !fixedIds.Contains(Id(a.Key))))
                AddAnswer(t, a.Key, a.Text, a.At, from);
            if (t.Undone && t.Fixes.Count == 0)
                Add(t.StartedAt, "", "", "試しの結果から直した分", "直したあと、元に戻した", "―", true, from, "", "");
            if (!t.FromNotices && t.Fixes.Count == 0 && t.Answers.Count == 0 && !t.Undone)
            {
                var (stopped, troubled) = MainForm.Counts(t);
                Add(t.StartedAt, "", "", $"試し（{t.Minutes}分）", $"止まったもの {stopped}件・困った {troubled}件",
                    stopped + troubled == 0 ? "決めることはなかった" : "まだ決めていない", false, from, "", "");
            }
        }
        // 古い試しの控えが消えたあとも、決めたことそのものは設定に残っている。
        foreach (var d in policy.Decisions.Where(d => string.Equals(d.Account, policy.ManagedAccount, StringComparison.OrdinalIgnoreCase) && !seen.Contains(Id(d.Target))).OrderByDescending(d => d.At).ToList())
            AddAnswer(null, d.Target, d.Answer == Decision.Keep ? "使えるまま" : "使わない", d.At, "以前の扱い");
        return rows.OrderByDescending(r => r.At).ToList();

        void AddAnswer(TrialRecord? t, string key, string text, DateTime at, string from)
        {
            if (key.StartsWith(TroubleHead, StringComparison.Ordinal))
            {
                var trouble = t?.Troubles.FirstOrDefault(x => key == $"{TroubleHead}{x.At:O}");
                Add(at, key, "", trouble == null ? "困った" : "困った：" + TrialRecord.TroubleText(trouble.Kind), text, "―", false, from,
                    trouble?.App.Length > 0 ? $"{trouble.App} を使っているとき（{trouble.At:HH:mm}）" : "", "");
                return;
            }
            if (key.StartsWith(ScreenHead, StringComparison.Ordinal))
            {
                var parts = key[ScreenHead.Length..].Split('|', 2);
                bool again = record?.UpdatedAt > at;
                Add(at, key, key, $"{ScreenApp(policy, parts[0])} を開けなかった", text, again ? "その後、画面を記録しなおした" : "記録はそのまま", again, from,
                    "記録した画面のうち、PCの起動のときに開けなかったもの", parts.Length > 1 ? parts[1] : "");
                return;
            }
            if (key.StartsWith(WindowHead, StringComparison.Ordinal))
            {
                Add(at, key, key, "どのアプリか分からない知らせ", text, "―", false, from, "Windows の表示：" + key[WindowHead.Length..], "");
                return;
            }
            string target = key.StartsWith(UsedHead, StringComparison.Ordinal) ? key[UsedHead.Length..] : key;
            bool usable = IsUsable(policy, target), wantsUse = text is "使う" or "使えるまま";
            string decision = text switch
            {
                "使う" => "使う（決めたときに、もう使える設定だった）",
                "このまま" => "使わない（自動で動くもの。お知らせも出さない）",
                "使えるまま" => "使えるままにする",
                _ => text
            };
            bool stale = usable != wantsUse;
            Add(at, key, Id(target), NameOf(policy, target), decision,
                (stale ? "その後の変更で、今は" : "決めたとおり（") + (usable ? "使える" : "使えない") + (stale ? "" : "）"), stale, from, About(target), target);
        }
    }

    private static string When(DateTime? at) => at is { } t ? $"{t:MM/dd HH:mm}" : "なし";

    /// <summary>同じアプリを1つに数えるための名前。止まった記録にはパッケージの名前だけが、許可の一覧には識別名が残るため。</summary>
    public static string Id(string target) => target.Contains('!') && !target.Contains('\\') ? target.Split('_')[0] : target;

    internal static bool IsUsable(AdminPolicy policy, string target) =>
        target.Contains('\\') ? AppCatalog.IsPathUsable(policy, target)
        : target.Contains('!') ? AppCatalog.Judge(policy, policy.Apps.FirstOrDefault(a => a.Key.Equals(target, StringComparison.OrdinalIgnoreCase)) ?? new AdminPolicy.AllowedApp { Key = target }).Usable
        : AppCatalog.IsPackageUsable(policy, target);

    private static string NameOf(AdminPolicy policy, string target) => AppNames.Of(target, apps: policy.Apps);

    /// <summary>v1.24.25 までの答えには、識別名ではなく名前が入っている。</summary>
    private static string ScreenApp(AdminPolicy policy, string app) => app.Contains('\\') || app.Contains('!') ? NameOf(policy, app) : app;

    /// <summary>名前だけでは分からないものの、短い説明。知らないものは、ファイルに書いてある説明と発行元を出す。</summary>
    public static string About(string target)
    {
        string id = Id(target), file = target.Contains('\\') ? Path.GetFileName(target) : id;
        string? known = file.ToLowerInvariant() switch
        {
            "cmd.exe" => "文字で命令を打ってPCを操作する、Windows の道具",
            "powershell.exe" or "pwsh.exe" or "microsoft.powershell" => "文字で命令を打ってPCを操作・設定する、Windows の道具",
            "microsoft.windowsterminal" => "コマンド プロンプトなどを開くための、Windows の画面",
            "windows.immersivecontrolpanel" or "systemsettings.exe" => "Windows の「設定」の画面",
            "control.exe" => "Windows の「コントロール パネル」",
            "microsoft.windowsstore" => "アプリを入れる「Microsoft Store」",
            "microsoft.xboxgamingoverlay" => "Windows のゲーム用の機能（Windows ＋ G で出る画面）",
            "microsoft.yourphone" => "スマートフォンとつなぐ、Windows の機能",
            "microsoft.microsoftofficehub" => "Microsoft 365 の入口のアプリ",
            _ => null
        };
        if (known != null) return known;
        if (target.Contains(@"\Windows Defender\", StringComparison.OrdinalIgnoreCase)) return "Windows のウイルス対策（Microsoft Defender）の部品";
        if (!target.Contains('\\')) return "ストアアプリ（Microsoft Store の形のアプリ）";
        try
        {
            var info = FileVersionInfo.GetVersionInfo(Environment.ExpandEnvironmentVariables(target));
            string text = info.FileDescription?.Trim() ?? "", maker = info.CompanyName?.Trim() ?? "";
            if (text.Length + maker.Length > 0) return text + (maker.Length > 0 ? $"（発行元：{maker}）" : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return $"{file}（説明は見つかりませんでした）";
    }
}
