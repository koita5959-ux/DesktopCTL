using Level = DesktopCTL.ProhibitionJudge.Level;

namespace DesktopCTL;

/// <summary>「順に決める」の答え1つ。</summary>
internal sealed class FixAnswer
{
    public const string Use = "use", Leave = "leave", Keep = "keep", Deny = "deny", View = "view", Write = "write", See = "see", Later = "later", Noted = "ok";
    public string Code { get; init; } = string.Empty;
    /// <summary>「困った：開かない」で選んだもの。</summary>
    public List<string> Targets { get; init; } = new();
    public string Path { get; init; } = string.Empty;
    public string Host { get; init; } = string.Empty;

    /// <summary>一覧の「答え」に出す言葉。</summary>
    public string Text => Code switch
    {
        Use => "使う", Leave => "使わない", Keep => "使えるまま", Deny => "使えないようにする", View => "開いて見るだけ",
        Write => "書き込みもする", See => "見られるようにする", Later => "まだ", _ => "確認済み"
    };
}

/// <summary>「試して直す」で聞くこと1つ。同じ相手はまとめてある。</summary>
internal sealed class FixItem
{
    public enum ItemKind { Stop, Screen, Trouble, Used }

    public ItemKind Kind { get; init; }
    /// <summary>答えを覚えておくための鍵。止まったものは、お知らせの Target と同じ。</summary>
    public string Key { get; init; } = string.Empty;
    /// <summary>止まったもの・使えたものの相手（なければ空）。</summary>
    public string Target { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public List<DateTime> Times { get; init; } = new();
    public StopReason? Reason { get; init; }
    public TrialRecord.Trouble? Trouble { get; init; }
    /// <summary>「困った：開かない」の直前に止まったもの。</summary>
    public List<Candidate> Candidates { get; init; } = new();
    /// <summary>その直前に止まったが、ほかの質問で決めるもの。</summary>
    public List<string> AskedElsewhere { get; init; } = new();
    /// <summary>サインインのすぐあとに、自動で動こうとしただけのもの（聞かない）。</summary>
    public bool Auto { get; init; }
    public string Known { get; init; } = string.Empty;
    /// <summary>見立てと、その理由（Irregularity）。</summary>
    public Finding Finding { get; init; } = Finding.Check;
    public string Why { get; init; } = string.Empty;
    /// <summary>流れで分かったこと（いつ・何を開いて・そのあとどの画面が開いたか）。新しい順に3件まで。</summary>
    public string Story { get; init; } = string.Empty;
    /// <summary>前に決めた答えの言葉。まだなら null。</summary>
    public string? Decided { get; set; }
    public FixAnswer? Answer { get; set; }

    /// <summary>Repeats＝「困った」を押していないときにも止まっている（関係がうすい）。</summary>
    public sealed record Candidate(string Target, StopReason Reason, DateTime At, bool Repeats);

    /// <summary>一覧の「きっかけ」。</summary>
    public string Cause { get; init; } = string.Empty;
    /// <summary>人が開いたことは一度もなく、アプリが裏で使おうとしただけのもの。</summary>
    public bool Back { get; init; }

    public DateTime Last => Times.Count > 0 ? Times.Max() : DateTime.MinValue;

    public string Title => Kind switch
    {
        ItemKind.Trouble => "困った：" + TrialRecord.TroubleText(Trouble!.Kind),
        ItemKind.Used => Name,
        ItemKind.Screen => $"{Name} を開けなかった",
        _ => Auto || Back ? $"{Name} が止まった" : $"{Name} が開けなかった"
    };

    // ===== 作る =====

    private const string AutoText = "サインインのすぐあとに";

    private static string KeyOf(NoticeLog.Entry n) =>
        n.Kind == NoticeLog.KindScreen ? "画面:" + (n.AppId.Length > 0 ? n.AppId : n.Name) + "|" + n.Target : n.Target.Length > 0 ? n.Target : "窓:" + n.WindowTitle;

    /// <summary>お知らせを、同じ相手でまとめる。直したあとに止まっていないものは出さない。</summary>
    public static List<FixItem> FromNotices(IEnumerable<NoticeLog.Entry> notices, AdminPolicy policy)
    {
        var savedAt = new[] { policy.AppsSavedAt, policy.RangeSavedAt }.Max() ?? DateTime.MinValue;
        var items = new List<FixItem>();
        foreach (var group in notices.GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase))
        {
            var first = group.First();
            var times = group.Select(n => n.At).OrderBy(t => t).ToList();
            if (first.Kind == NoticeLog.KindScreen)
            {
                string hint = SignInItems.HintFor(first.Target, policy);
                items.Add(new FixItem { Kind = ItemKind.Screen, Key = group.Key, Name = first.AppId.Length > 0 ? AppNames.Of(first.AppId, first.Name, policy.Apps) : first.Name, Target = first.Target, Times = times, Known = "PCの起動のときに、開けませんでした", Finding = Finding.Need, Why = "記録した画面を、PCの起動のときに開けませんでした。" + hint });
                continue;
            }
            var reason = StopReason.Of(policy, first.Target);
            if (reason.Kind == StopKind.AllowedButStopped && times[^1] < savedAt) continue;
            bool auto = first.Target.Length > 0 && reason.Kind != StopKind.AllowedButStopped &&
                        group.All(n => n.Auto || n.Reason.Contains(AutoText, StringComparison.Ordinal));
            var entries = group.ToList();
            var (finding, why) = Irregularity.Judge(entries, reason);
            if (auto) (finding, why) = (Finding.Quiet, "人が開いたものではなく、裏で自動で動こうとしただけです。");
            // 登録された起動項目と、Windows が自分で動かすもの。「スタートアップ」で見せてあり、決めることはない（お知らせの記録には残る。
            // 企画_スタートアップ 4章）。控えたときになかったものだけは、決めてもらう。
            var newer = entries.Where(e => e.NewItem && e.At > policy.Startup?.SavedAt).ToList();
            // 増えたものが出てくる前に決めた「使わない」は、その増えたものへの答えではない（同じ PowerShell で動く、別の台本など）。
            bool added = newer.Count > 0 && !(policy.LeftAt(t => t.Equals(first.Target, StringComparison.OrdinalIgnoreCase)) >= newer.GroupBy(e => e.SignIn).Max(g => g.Min(e => e.At)));
            bool startup = auto && !added && (entries.All(e => e.SignIn.Length > 0) ||
                entries.All(e => e.SignIn.Length > 0 || e.Source == Irregularity.ByWindows) && !StartupPlan.IsNewOther(policy.Startup, first.Target));
            if (added)
            {
                auto = false;
                (finding, why) = (Finding.Check, $"「スタートアップ」を決めたあとに、新しく増えた起動項目です（{newer.MaxBy(e => e.At)!.SignIn}）。だれが、何のために入れたかを確かめてください。");
            }
            items.Add(new FixItem
            {
                Kind = ItemKind.Stop, Key = group.Key, Target = first.Target, Name = reason.Name, Times = times, Reason = reason, Auto = auto, Finding = finding, Why = why, Story = StoryOf(entries), Cause = CauseOf(entries), Back = added || entries.All(e => e.Source == Irregularity.ByApp),
                Known = added ? "新しく増えた起動項目" : auto ? "裏で自動で動こうとしたもの" : reason.Short,
                Decided = startup ? "止めたまま" : !added && first.Target.Length > 0 && reason.Kind != StopKind.AllowedButStopped && policy.HasDecision(first.Target, Decision.Leave)
                    ? auto ? "このまま" : "使わない" : null
            });
        }
        return items.OrderBy(i => i.Auto).ThenBy(i => i.Finding).ThenBy(i => i.Times[0]).ToList();
    }

    private static string CauseOf(List<NoticeLog.Entry> entries) => entries.OrderByDescending(e => e.At).Select(e =>
        e.SignIn.Length > 0 ? $"「{e.SignIn}」（自動）" : e.Opened.Length > 0 ? Irregularity.Quote(e.Opened) + "を開いた" : e.Caller.Length > 0 ? e.Caller + "（裏で）" : e.Auto ? "自動" : "開こうとした").First();

    private static string StoryOf(List<NoticeLog.Entry> entries) => string.Join("\n", entries.Where(e => e.Opened.Length > 0 || e.Caller.Length > 0 || e.SignIn.Length > 0).OrderByDescending(e => e.At).Take(3).Select(e =>
        (e.SignIn.Length > 0 ? $"{e.At:MM/dd HH:mm:ss} に「{e.SignIn}」がサインインのときに自動で動こうとした → 止まった" : e.Opened.Length > 0 ? $"{e.OpenedAt ?? e.At:MM/dd HH:mm:ss} に {Irregularity.Quote(e.Opened)}を開いた → 止まった" : $"{e.At:MM/dd HH:mm:ss} に {e.Caller} が裏で使おうとした → 止まった") +
        (e.Times > 1 ? $"（続けて{e.Times}回）" : "") +
        (e.Also.Count > 0 ? $"。一緒に止まったもの：{string.Join("、", e.Also)}" : "") +
        (e.Windows.Count > 0 && e.Opened.Length > 0 ? $"。そのあと開いた画面：{string.Join("、", e.Windows)}" : "")));

    /// <summary>試し1回分から、聞くことを並べる。上＝止まったものと「困った」、下＝使えたもの。</summary>
    public static List<FixItem> FromTrial(TrialRecord trial, AdminPolicy policy, Profile? record)
    {
        var stops = FromNotices(trial.Stopped.Where(n => n.Kind != NoticeLog.KindScreen), policy);
        var asked = stops.Where(s => !s.Auto && s.Target.Length > 0).ToDictionary(s => s.Target, s => s.Name, StringComparer.OrdinalIgnoreCase);
        var items = stops.Where(s => !s.Auto).ToList();
        foreach (var t in trial.Troubles.OrderBy(t => t.At))
        {
            bool Near(DateTime at) => at >= t.At.AddSeconds(-TroubleSeconds) && at <= t.At.AddSeconds(1);
            var near = t.Kind == TrialRecord.TroubleKind.Open
                ? trial.Blocks.Where(b => Near(b.At)).GroupBy(b => b.Target, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderBy(b => b.At).Last()).ToList()
                : new List<TrialRecord.Block>();
            items.Add(new FixItem
            {
                Kind = ItemKind.Trouble, Key = $"困った:{t.At:O}", Name = TrialRecord.TroubleText(t.Kind), Times = new() { t.At }, Trouble = t,
                Known = $"{t.At:HH:mm}" + (t.App.Length > 0 ? $"　{t.App} を使っているとき" : ""),
                AskedElsewhere = near.Where(b => asked.ContainsKey(b.Target)).Select(b => asked[b.Target]).Distinct().ToList(),
                Candidates = near.Where(b => !asked.ContainsKey(b.Target))
                    .Select(b => new Candidate(b.Target, StopReason.Of(policy, b.Target), b.At,
                        trial.Blocks.Any(o => o.Target.Equals(b.Target, StringComparison.OrdinalIgnoreCase) && !Near(o.At))))
                    // 関係のうすいもの・選べないものは、うしろへ。
                    .OrderBy(c => !c.Reason.CanUse).ThenBy(c => c.Repeats).ThenByDescending(c => c.At).ToList()
            });
        }
        items.AddRange(stops.Where(s => s.Auto));
        items.AddRange(Used(trial, policy, record));
        return items;
    }

    /// <summary>「困った」を押す前の、何秒までの「止めた」記録を並べるか。</summary>
    public const int TroubleSeconds = 10;

    /// <summary>新しく窓を開いたアプリのうち、記録した画面のアプリと、変えられないものを除いたもの。</summary>
    private static IEnumerable<FixItem> Used(TrialRecord trial, AdminPolicy policy, Profile? record)
    {
        var recorded = RecordConsistency.Apps(record);
        var found = new Dictionary<string, FixItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in trial.Windows)
        {
            if (OwnerOf(w.Key, policy) is not { } app || recorded.Any(r => RecordConsistency.SameApp(r.Key, app.Key))) continue;
            string key = "使えた:" + app.Key;
            if (found.TryGetValue(key, out var same)) { same.Times.AddRange(Enumerable.Repeat(w.FirstAt, w.Count)); continue; }
            found[key] = new FixItem
            {
                Kind = ItemKind.Used, Key = key, Target = app.Key, Name = app.Name, Times = Enumerable.Repeat(w.FirstAt, w.Count).ToList(),
                Known = AppCatalog.CanDeny(app.Key) ? "Windows の機能のため、許可がなくても開けます"
                    : AppCatalog.IsBasicTool(app.Key) ? "基本の道具として、許可しています" : "「アプリの許可」で、許可しています",
                Decided = policy.HasDecision(app.Key, Decision.Keep) ? "使えるまま" : null
            };
        }
        return found.Values;
    }

    /// <summary>窓を開いたプログラムを、扱いを変えられるアプリに直す。変えられないものは null。</summary>
    private static AdminPolicy.AllowedApp? OwnerOf(string key, AdminPolicy policy)
    {
        if (AppCatalog.CanDeny(key))
            return AppCatalog.IsDenied(key, policy.Range.DeniedApps) ? null
                : new AdminPolicy.AllowedApp { Key = key, Name = AppCatalog.NameOf(key, policy.Apps) };
        if (AppCatalog.FamilyOf(key) is { } family)
            return policy.Apps.FirstOrDefault(a => a.Allowed && family.Equals(AppCatalog.FamilyOf(a.Key), StringComparison.OrdinalIgnoreCase));
        return policy.Apps.FirstOrDefault(a => a.Allowed && (AppComposition.SamePath(a.Key, key) || AppCatalog.IsSameProgram(a.Key, key))) ??
               policy.Apps.FirstOrDefault(a => a.Allowed && AppComposition.Covers(a, key));
    }

    /// <summary>前の試しと「お知らせから直す」で出した答えを当てる。答えのあとにまた起きたものは、まだ決めていないものに戻す。</summary>
    public static void ApplyAnswers(IEnumerable<FixItem> items, IEnumerable<TrialRecord> trials)
    {
        var answers = trials.SelectMany(t => t.Answers).ToLookup(a => a.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var item in items.Where(i => i.Decided == null))
            item.Decided = answers[item.Key].Where(a => a.At >= item.Last).OrderBy(a => a.At).LastOrDefault()?.Text;
    }
}

/// <summary>
/// 選んだ答えを、設定の写しに当てる（保存はしない）。画面で選ぶたびに最初から当てなおすので、答えを変えても前の答えが残らない。
/// 変えるのは、アプリの許可（Apps）と仕事の範囲（Range）と、覚えておく答え（Decisions）だけ。
/// </summary>
internal sealed class FixDraft
{
    /// <summary>答えを当てた設定の写し。</summary>
    public AdminPolicy Policy { get; }
    private readonly Profile? _record;
    private readonly PcLayout _layout;
    private bool _appsChanged, _rangeChanged;

    private FixDraft(AdminPolicy policy, Profile? record, PcLayout layout)
    {
        Policy = AdminPolicy.FromJson(policy.ToSingleLineJson())!;
        _record = record;
        _layout = layout;
    }

    /// <param name="blocked">Windows の「止めた」記録にあるもの。ここにないものは許可に足さない。</param>
    /// <returns>当てられない答えがあれば、その理由の文。</returns>
    public static (FixDraft Draft, string? Why) Build(AdminPolicy policy, Profile? record, PcLayout layout, IReadOnlySet<string> blocked, IEnumerable<FixItem> items)
    {
        var draft = new FixDraft(policy, record, layout);
        foreach (var item in items.Where(i => i.Answer != null))
        {
            var before = AdminPolicy.FromJson(draft.Policy.ToSingleLineJson())!;
            if (draft.Apply(item, blocked) is { } why)
                return (draft, why);
            OpenedSteps.Record(before, draft.Policy, item);
        }
        return (draft, null);
    }

    private string? Apply(FixItem item, IReadOnlySet<string> blocked)
    {
        var answer = item.Answer!;
        switch (answer.Code)
        {
            case FixAnswer.Use:
                foreach (var target in answer.Targets.Count > 0 ? answer.Targets : new List<string> { item.Target })
                    if (Use(target, blocked) is { } why) return why;
                return null;
            case FixAnswer.Deny:
                Policy.Forget(item.Target);
                return ChangeApp(item.Target, false);
            case FixAnswer.Keep:
                Policy.Decide(item.Target, Decision.Keep);
                return null;
            case FixAnswer.View:
                return SetPlace(answer.Path, Level.ReadOnly);
            case FixAnswer.Write:
                return SetPlace(answer.Path, Level.None);
            case FixAnswer.See:
                if (!Policy.Range.AddedSites.Contains(answer.Host, StringComparer.OrdinalIgnoreCase)) Policy.Range.AddedSites.Add(answer.Host);
                _rangeChanged = true;
                return null;
            case FixAnswer.Leave or FixAnswer.Noted when item.Kind == FixItem.ItemKind.Stop && item.Target.Length > 0 && item.Reason!.Kind != StopKind.AllowedButStopped:
                Policy.Decide(item.Target, Decision.Leave);
                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// 「スタートアップ」で変えた分を、設定の写しに当てる（保存はしない）。「続ける」の正はアプリの許可だけなので、許可の一覧を直す。
    /// 許可をまだ一度も保存していないときは、一覧が空で判定できないため、Pending に預ける。
    /// </summary>
    public static (FixDraft Draft, string? Why) ForStartup(AdminPolicy policy, Profile? record, PcLayout layout, IReadOnlyDictionary<string, bool> choices, StartupChoice next)
    {
        var draft = new FixDraft(policy, record, layout);
        next.Pending = policy.Startup?.Pending.ToList() ?? new();
        foreach (var (program, keep) in choices)
        {
            if (keep && StartupPlan.WhyNotKeep(draft.Policy, program, draft.Plan(draft.Policy).Rows()) is { } cannot) return (draft, cannot);
            if (policy.Apps.Count == 0)
            {
                next.Pending.RemoveAll(p => AppComposition.SamePath(p, program));
                if (keep) next.Pending.Add(program);
            }
            else if (keep)
            {
                if (draft.Use(program, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { program }) is { } why) return (draft, why);
            }
            else if (StartupPlan.OwnerOf(draft.Policy, program) is { } owner && draft.ChangeApp(owner.Key, false) is { } why) return (draft, why);
        }
        next.Allowed = draft.Policy.Apps.Where(a => a.Allowed).Select(a => StartupPlan.KeyOf(a.Key)).Distinct().ToList();
        draft.Policy.Startup = next;
        return (draft, null);
    }

    private string? ChangeApp(string key, bool usable)
    {
        var apps = new WorkRangeApps(Policy, _record);
        var choice = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var range = Policy.Range.Copy();
        if (apps.Change(choice, range, key, usable) is { } why) return why;
        Policy.Apps = apps.Apps(choice);
        Policy.Range = range;
        _appsChanged = true;
        return null;
    }

    private string? Use(string target, IReadOnlySet<string> blocked)
    {
        var reason = StopReason.Of(Policy, target);
        if (!blocked.Contains(target))
            return $"「使える」にできません。\n\n{reason.Name} を止めた記録が、Windows に見つかりません。\n\nもう一度試して、止まったあとに決めてください。";
        if (reason.Kind == StopKind.AllowedButStopped) return null;   // 前の答えで、もう使えるようになっている。
        if (!reason.CanUse)
            return $"「使える」にできません。\n\n{reason.Name}：{reason.PlaceNote ?? reason.Short}。";
        string? key = KeyFor(target, Policy.Apps);
        if (key == null)
            return $"「使える」にできません。\n\n{reason.Name} が、このアカウントに入っているか確かめられませんでした。\n\n「アプリの許可」の一覧から選んでください。";
        Policy.Forget(target);
        if (reason.Kind == StopKind.PartOfAllowed && Policy.Apps.First(a => a.Allowed && AppComposition.Covers(a, target)) is var owner &&
            AppComposition.RefuseReason(target, Policy) == null)
        {
            owner.Components.Add(new AdminPolicy.AppComponent { Path = target, Kind = AppComposition.KindFile, Source = AppComposition.SourceBlocked, AddedAt = DateTime.Now });
            _appsChanged = true;
            if (PermissionJudge.Passes(target, Policy.Apps, Policy)) return null;
        }
        if (!Policy.Apps.Any(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase)))
        {
            var app = new AdminPolicy.AllowedApp { Key = key, Name = reason.Name, Source = "blocked" };
            Policy.Apps.Add(app);
        }
        if (Policy.Apps.First(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { ScannedAt: null } fresh && key.Contains('\\'))
            AppComposition.Rescan(fresh);
        if (ChangeApp(key, true) is { } why) return why;
        return StopReason.Of(Policy, target).Kind == StopKind.AllowedButStopped ? null
            : $"「使える」にできません。\n\n{reason.Name} は、許可に入れても、この場所のままでは動きません。";
    }

    /// <summary>
    /// 止まった記録の相手を、許可の一覧の鍵に直す。ストアアプリの記録には、パッケージの名前（大文字）しか残らないため、
    /// 一覧か、このアカウントに入っているストアアプリから、正しい識別名を探す。
    /// </summary>
    internal static string? KeyFor(string target, IEnumerable<AdminPolicy.AllowedApp> apps)
    {
        if (!StopReason.IsPackage(target))
        {
            string store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
            if (!AppCatalog.IsUnder(target, store)) return target;
            // <名前>_<版>_<種類>_<言語>_<発行元>
            var parts = target[(store.Length + 1)..].Split('\\')[0].Split('_');
            if (parts.Length < 3) return null;
            string family = parts[0] + "_" + parts[^1];
            return apps.FirstOrDefault(a => family.Equals(AppCatalog.FamilyOf(a.Key), StringComparison.OrdinalIgnoreCase))?.Key ?? family + "!App";
        }
        return apps.FirstOrDefault(a => AppCatalog.FamilyOf(a.Key)?.StartsWith(target + "_", StringComparison.OrdinalIgnoreCase) == true)?.Key
               ?? (AppCatalog.InstalledFamily(target) is { } found ? found + "!App" : null);
    }

    private string? SetPlace(string path, Level level)
    {
        var before = Plan(Policy).Conflicts();
        Policy.Range.Places.RemoveAll(p => PcLayout.Same(p.Path, path));
        Policy.Range.Places.Add(new RangePlace { Path = path, Level = level });
        _rangeChanged = true;
        var plan = Plan(Policy);
        if (plan.Conflicts().FirstOrDefault(c => !before.Contains(c)) is { } blocked)
            return $"「{WorkRangePlan.Word(level)}」にできません。画面の記録と合わなくなります。\n\n{blocked.Folder} は、記録した画面の「{blocked.Name}」（{blocked.App}）で使っています。";
        return ProhibitionJudge.ForPlace(path, plan.Rows()) == level ? null
            : $"「{WorkRangePlan.Word(level)}」にできません。\n\n{path} は、外側の場所の決まりが先に効いています。「仕事の範囲」の「このPCではどうなるか」で確かめてください。";
    }

    private WorkRangePlan Plan(AdminPolicy policy) => WorkRangePlan.Create(policy, _record, policy.Range, _layout);

    /// <summary>保存する設定に仕上げる。直す前の設定を1回分だけ残す。</summary>
    public AdminPolicy Finish(AdminPolicy original)
    {
        var now = DateTime.Now;
        if (_appsChanged)
            Policy.AppsSavedAt = now;
        if (_rangeChanged)
        {
            var plan = Plan(Policy);
            Policy.RangeSavedAt = now;
            Policy.Range.KnownDrives = plan.DataDrives.ToList();
            Policy.RangeAutoPlaces = plan.AutoPlaces();
        }
        if (_appsChanged || _rangeChanged)
            Policy.Before = BeforeFix.Of(original, now);
        return Policy;
    }

    // ===== 変わるもの =====

    /// <summary>2つの設定で、使えるかどうかが変わるもの。</summary>
    public static List<FixChange> Diff(AdminPolicy before, AdminPolicy after, Profile? record, PcLayout layout)
    {
        var result = new List<FixChange>();
        static bool Usable(AdminPolicy p, string key) =>
            AppCatalog.Judge(p, p.Apps.FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) ?? new AdminPolicy.AllowedApp { Key = key }).Usable;
        static string Word(bool usable) => usable ? "使える" : "使えない";
        var known = before.Apps.Concat(after.Apps).ToList();
        foreach (var key in known.Select(a => a.Key).Concat(before.Range.DeniedApps).Concat(after.Range.DeniedApps).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            bool was = Usable(before, key), now = Usable(after, key);
            string name = AppCatalog.NameOf(key, known);
            // 同じアプリの別の入口（soffice.exe と soffice.bin など）は1つにする。名前が同じだけの別のアプリは、両方出す。
            if (was != now && !result.Any(r => RecordConsistency.SameApp(r.Target, key)))
                result.Add(new FixChange { Kind = FixChange.App, Target = key, Name = name, Before = Word(was), After = Word(now) });
        }
        foreach (var (from, to, added) in new[] { (before, after, true), (after, before, false) })
            foreach (var app in to.Apps.Where(a => a.Allowed))
                foreach (var part in app.Components.Where(c => c.Source == AppComposition.SourceBlocked &&
                             from.Apps.FirstOrDefault(a => a.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase)) is { Allowed: true } old &&
                             !old.Components.Any(o => AppComposition.SamePath(o.Path, c.Path))))
                    if (!result.Any(r => r.Target.Equals(part.Path, StringComparison.OrdinalIgnoreCase)))
                        result.Add(new FixChange { Kind = FixChange.App, Target = part.Path, Name = $"{BlockedAppLog.NameOf(part.Path, false, to)}（{app.Name} の一部）", Before = Word(!added), After = Word(added) });

        var rowsBefore = WorkRangePlan.Create(before, record, before.Range, layout).Rows();
        var rowsAfter = WorkRangePlan.Create(after, record, after.Range, layout).Rows();
        foreach (var path in before.Range.Places.Concat(after.Range.Places).Select(p => p.Path).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            Level was = ProhibitionJudge.ForPlace(path, rowsBefore), now = ProhibitionJudge.ForPlace(path, rowsAfter);
            if (was != now)
                result.Add(new FixChange { Kind = FixChange.Place, Target = path, Name = path, Before = WorkRangePlan.Word(was), After = WorkRangePlan.Word(now) });
        }
        foreach (var host in before.Range.AddedSites.Union(after.Range.AddedSites, StringComparer.OrdinalIgnoreCase))
        {
            bool was = before.Range.AddedSites.Contains(host, StringComparer.OrdinalIgnoreCase), now = after.Range.AddedSites.Contains(host, StringComparer.OrdinalIgnoreCase);
            if (was != now)
                result.Add(new FixChange { Kind = FixChange.Site, Target = host, Name = host, Before = was ? "見られる" : "見られない", After = now ? "見られる" : "見られない" });
        }
        return result;
    }

    /// <summary>直したものが、そのあとの試しでどうなったか。この試しで分かったことだけを言う。Good は、よい・わるい・まだ分からない。</summary>
    public static (string Text, bool? Good) ResultOf(FixChange fix, TrialRecord trial)
    {
        if (fix.Kind != FixChange.App)
        {
            var kind = fix.Kind == FixChange.Place ? TrialRecord.TroubleKind.File : TrialRecord.TroubleKind.Site;
            return trial.Troubles.Any(t => t.Kind == kind) ? ("「困った」がありました", false) : ("「困った」はありませんでした", null);
        }
        bool Same(string target) => fix.Target.Equals(target, StringComparison.OrdinalIgnoreCase) || AppCatalog.IsSameProgram(fix.Target, target) ||
            (StopReason.IsPackage(target) && AppCatalog.FamilyOf(fix.Target)?.StartsWith(target.Split('_', '!')[0] + "_", StringComparison.OrdinalIgnoreCase) == true);
        bool stopped = trial.Blocks.Any(b => Same(b.Target)) || trial.Stopped.Any(n => n.Target.Length > 0 && Same(n.Target));
        bool opened = trial.Windows.Any(w => Same(w.Key));
        if (fix.After == "使える")
            return stopped ? ("× まだ止まります", false) : opened ? ("✓ 開けました", true) : ("まだ試していません", null);
        return opened ? ("× まだ開きます", false) : stopped ? ("✓ 止まりました", true) : ("まだ試していません", null);
    }
}
