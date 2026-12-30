using Level = DesktopCTL.ProhibitionJudge.Level;

namespace DesktopCTL;

/// <summary>
/// あとから開けた1段の控え（docs/企画_一段ずつ開く/設計企画書.md 4章・9章）。
/// 許可の正は今までどおり Apps と Range で、これは「何を開けたか」の控え。使える・使えないの判定には使わない。
/// 管理者だけが書ける policy.json に置く。控えのない分は土台（はじめに決めたもの）。
/// </summary>
internal sealed class OpenedStep
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>同じ事象の続きの段は、はじめの段と同じ番号にする。</summary>
    public string Incident { get; set; } = string.Empty;
    public string Account { get; set; } = string.Empty;
    public DateTime At { get; set; }
    /// <summary>止まったもの（お知らせの Target と同じ形）と、その呼び名。</summary>
    public string Target { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public List<OpenedItem> Items { get; set; } = new();
    /// <summary>開けたために忘れた「使わない」の答え。戻すときに返す。</summary>
    public List<Decision> Forgotten { get; set; } = new();
    /// <summary>「仕事の範囲」を一度も保存していないときに開けた。全部戻したら、保存していない状態へ返す。</summary>
    public bool WasRangeUnsaved { get; set; }
    /// <summary>全部が閉じた日時（戻したか、ほかの画面で閉じた）。</summary>
    public DateTime? ClosedAt { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsOpen => ClosedAt == null;
}

/// <summary>1段で開けたもの1つ。</summary>
internal sealed class OpenedItem
{
    /// <summary>App＝許可したアプリ、Part＝許可してあるアプリに足した部品、Deny＝外した「使えない」、Place＝場所、Site＝サイト。</summary>
    public const string App = "app", Part = "part", Deny = "deny", Place = "place", Site = "site";
    /// <summary>App と Deny の Before。一覧に行がなかった。</summary>
    public const string NotListed = "notListed";
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    /// <summary>Part の、もとのアプリの Key。</summary>
    public string Owner { get; set; } = string.Empty;
    /// <summary>Place は Level の名前（決めていなければ空）。</summary>
    public string Before { get; set; } = string.Empty;
    public string After { get; set; } = string.Empty;
    public bool Closed { get; set; }

    public bool Same(OpenedItem o) => Kind == o.Kind && Is(Key, o.Key) && Is(Owner, o.Owner);
    public OpenedItem Copy() => new() { Kind = Kind, Key = Key, Owner = Owner, Before = Before, After = After };
    private static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
}

internal static class OpenedSteps
{
    private const int MaxClosed = 50;

    private static bool Is(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    private static AdminPolicy.AllowedApp? AppOf(AdminPolicy p, string key) => p.Apps.FirstOrDefault(a => Is(a.Key, key));
    private static string LevelOf(AdminPolicy p, string path) => p.Range.Places.LastOrDefault(x => PcLayout.Same(x.Path, path))?.Level.ToString() ?? string.Empty;
    private static bool IsRange(OpenedItem i) => i.Kind is OpenedItem.Deny or OpenedItem.Place or OpenedItem.Site;

    // ===== 残す =====

    /// <summary>答え1つを当てる前と後を比べ、開けたものがあれば after に1段足す。</summary>
    public static void Record(AdminPolicy before, AdminPolicy after, FixItem item)
    {
        var items = Diff(before, after);
        // ほかの段がもう開けているものを使うときは、こちらにも付ける。片方を戻しても、もう片方が残る間は閉じないため。
        var targets = item.Answer!.Code switch
        {
            FixAnswer.Use => item.Answer.Targets.Count > 0 ? item.Answer.Targets : new List<string> { item.Target },
            FixAnswer.View or FixAnswer.Write => new List<string> { item.Answer.Path },
            FixAnswer.See => new List<string> { item.Answer.Host },
            _ => new List<string>()
        };
        foreach (var held in before.Opened.Where(s => s.IsOpen).SelectMany(s => s.Items).Where(i => !i.Closed))
            if (!items.Any(held.Same) && targets.Any(t => Serves(held, t)))
                items.Add(held.Copy());
        if (items.Count == 0 || targets.Count == 0) return;
        var step = new OpenedStep
        {
            Account = after.ManagedAccount ?? string.Empty, At = DateTime.Now, Target = item.Target, Name = item.Name, Items = items,
            Forgotten = before.Decisions.Where(d => !after.Decisions.Any(a => Is(a.Account, d.Account) && Is(a.Target, d.Target))).ToList(),
            WasRangeUnsaved = before.RangeSavedAt == null && items.Any(IsRange)
        };
        step.Incident = step.Id;
        after.Opened.Add(step);
    }

    private static bool Serves(OpenedItem held, string target) => held.Kind switch
    {
        OpenedItem.Place => PcLayout.Same(held.Key, target),
        OpenedItem.App when !target.Contains('\\') => AppCatalog.FamilyOf(held.Key)?.StartsWith(target.Split('_', '!')[0] + "_", StringComparison.OrdinalIgnoreCase) == true,
        OpenedItem.App or OpenedItem.Deny => RecordConsistency.SameApp(held.Key, target),
        _ => Is(held.Key, target)
    };

    private static List<OpenedItem> Diff(AdminPolicy before, AdminPolicy after)
    {
        var result = new List<OpenedItem>();
        foreach (var app in after.Apps.Where(a => a.Allowed))
        {
            var old = AppOf(before, app.Key);
            if (old is not { Allowed: true })
                result.Add(new OpenedItem { Kind = OpenedItem.App, Key = app.Key, Before = old == null ? OpenedItem.NotListed : string.Empty });
            else
                result.AddRange(app.Components.Where(c => !old.Components.Any(o => AppComposition.SamePath(o.Path, c.Path)))
                    .Select(c => new OpenedItem { Kind = OpenedItem.Part, Key = c.Path, Owner = app.Key }));
        }
        result.AddRange(before.Range.DeniedApps.Except(after.Range.DeniedApps, StringComparer.OrdinalIgnoreCase)
            // 答えを当てるとき、許可していないままの行が一覧に足されることがある。戻すときに一緒に外す。
            .Select(k => new OpenedItem
            {
                Kind = OpenedItem.Deny, Key = k,
                Before = after.Apps.Any(a => !a.Allowed && RecordConsistency.SameApp(a.Key, k) && AppOf(before, a.Key) == null) ? OpenedItem.NotListed : string.Empty
            }));
        result.AddRange(after.Range.AddedSites.Except(before.Range.AddedSites, StringComparer.OrdinalIgnoreCase)
            .Select(h => new OpenedItem { Kind = OpenedItem.Site, Key = h }));
        foreach (var path in after.Range.Places.Select(p => p.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            if (LevelOf(before, path) is var was && LevelOf(after, path) is var now && was != now)
                result.Add(new OpenedItem { Kind = OpenedItem.Place, Key = path, Before = was, After = now });
        return result;
    }

    // ===== 保存のときの整理 =====

    /// <summary>どの画面で閉じても控えが食い違わないよう、保存のたびに、今の Apps と Range に合わせる。</summary>
    public static void Reconcile(AdminPolicy policy)
    {
        // 新しい段から。同じ場所を続けて変えた段は、あとの段が閉じたかで、前の段の答えが変わる。
        foreach (var step in policy.Opened.Where(s => s.IsOpen).Reverse().ToList())
        {
            foreach (var item in step.Items.Where(i => !i.Closed && !IsStillOpen(policy, step, i)))
                item.Closed = true;
            if (step.Items.All(i => i.Closed)) step.ClosedAt = DateTime.Now;
        }
        var old = policy.Opened.Where(s => !s.IsOpen).OrderByDescending(s => s.ClosedAt).Skip(MaxClosed).ToHashSet();
        policy.Opened.RemoveAll(old.Contains);
    }

    private static bool IsStillOpen(AdminPolicy policy, OpenedStep step, OpenedItem item) => item.Kind switch
    {
        OpenedItem.App => AppOf(policy, item.Key) is { Allowed: true },
        OpenedItem.Part => AppOf(policy, item.Owner) is { Allowed: true } owner && owner.Components.Any(c => AppComposition.SamePath(c.Path, item.Key)),
        OpenedItem.Deny => !policy.Range.DeniedApps.Contains(item.Key, StringComparer.OrdinalIgnoreCase),
        OpenedItem.Site => policy.Range.AddedSites.Contains(item.Key, StringComparer.OrdinalIgnoreCase),
        // あとの段が同じ場所をさらに変えていれば、今の強さはその段のもの。
        OpenedItem.Place => Later(policy, step, item) != null || LevelOf(policy, item.Key) == item.After,
        _ => false
    };

    private static OpenedItem? Later(AdminPolicy policy, OpenedStep step, OpenedItem item) =>
        policy.Opened.Skip(policy.Opened.IndexOf(step) + 1).Where(s => s.IsOpen).SelectMany(s => s.Items).FirstOrDefault(i => !i.Closed && i.Same(item));

    // ===== 戻す =====

    /// <summary>
    /// 選んだ段の分だけを、今の設定から引いた写しを返す（保存はしない）。昔の設定には差しかえないので、
    /// そのあとに別の画面で決めたことは残る。Kept は、記録した画面に要るため閉じなかったものの理由の文。
    /// 閉じなかったものは控えから外れ、土台になる。
    /// </summary>
    public static (AdminPolicy Policy, List<string> Kept) Undo(AdminPolicy current, IReadOnlyCollection<string> ids, Profile? record, LaunchTestRecord? test, PcLayout layout)
    {
        var policy = AdminPolicy.FromJson(current.ToSingleLineJson())!;
        Reconcile(policy);
        var kept = new List<string>();
        bool apps = false, range = false;
        // 新しい段から引く。
        foreach (var step in policy.Opened.Where(s => s.IsOpen && ids.Contains(s.Id)).Reverse().ToList())
        {
            foreach (var item in step.Items.Where(i => !i.Closed))
            {
                var others = policy.Opened.Where(s => s != step && s.IsOpen).SelectMany(s => s.Items).Where(i => !i.Closed && i.Same(item)).ToList();
                if (item.Kind == OpenedItem.Place && Later(policy, step, item) is { } later)
                {
                    // あとの段の「変える前」を、この段の前へつなぎなおす。
                    if (later.Before == item.After) later.Before = item.Before;
                }
                else if (others.Count == 0 || (item.Kind == OpenedItem.Place && others.All(o => o.After != item.After)))
                {
                    if (Close(policy, item, record, test, layout) is { } why) kept.Add(why);
                    else if (IsRange(item)) range = true;
                    else apps = true;
                }
                item.Closed = true;
            }
            step.ClosedAt = DateTime.Now;
            foreach (var d in step.Forgotten.Where(d => !policy.Decisions.Any(x => Is(x.Account, d.Account) && Is(x.Target, d.Target))))
            {
                // 同じものを開けている段がまだあれば、忘れた答えはその段へ渡す。
                if (policy.Opened.FirstOrDefault(s => s.IsOpen && s.Items.Any(i => !i.Closed && step.Items.Any(i.Same))) is { } heir) heir.Forgotten.Add(d);
                else if (StopReason.Of(policy, d.Target).Kind != StopKind.AllowedButStopped) policy.Decisions.Add(d);
            }
            if (step.WasRangeUnsaved) range |= ReturnToUnsaved(policy);
        }
        if (apps) policy.AppsSavedAt = DateTime.Now;
        if (range && policy.RangeSavedAt != null)
        {
            var plan = WorkRangePlan.Create(policy, record, policy.Range, layout);
            policy.RangeSavedAt = DateTime.Now;
            policy.RangeAutoPlaces = plan.AutoPlaces();
        }
        if (apps || range) policy.Before = null;
        return (policy, kept);
    }

    /// <summary>1つ閉じる。記録した画面が開けなくなるときは、閉じずに理由を返す。</summary>
    private static string? Close(AdminPolicy policy, OpenedItem item, Profile? record, LaunchTestRecord? test, PcLayout layout)
    {
        var next = AdminPolicy.FromJson(policy.ToSingleLineJson())!;
        switch (item.Kind)
        {
            case OpenedItem.App when item.Before == OpenedItem.NotListed:
                next.Apps.RemoveAll(a => Is(a.Key, item.Key));
                break;
            case OpenedItem.App:
                AppOf(next, item.Key)!.Allowed = false;
                break;
            case OpenedItem.Part:
                AppOf(next, item.Owner)!.Components.RemoveAll(c => AppComposition.SamePath(c.Path, item.Key));
                break;
            case OpenedItem.Deny:
                next.Range.DeniedApps.Add(item.Key);
                if (item.Before == OpenedItem.NotListed) next.Apps.RemoveAll(a => !a.Allowed && RecordConsistency.SameApp(a.Key, item.Key));
                break;
            case OpenedItem.Site:
                next.Range.AddedSites.RemoveAll(s => Is(s, item.Key));
                break;
            case OpenedItem.Place:
                next.Range.Places.RemoveAll(p => PcLayout.Same(p.Path, item.Key));
                if (Enum.TryParse<Level>(item.Before, out var level)) next.Range.Places.Add(new RangePlace { Path = item.Key, Level = level });
                break;
        }
        if (item.Kind is OpenedItem.App or OpenedItem.Part or OpenedItem.Deny)
        {
            var app = new AdminPolicy.AllowedApp { Key = item.Key, Name = AppCatalog.NameOf(item.Key, policy.Apps) };
            if (RecordConsistency.WhyNeeded(app, policy.Apps, next.Apps, policy.Range.DeniedApps, next.Range.DeniedApps, policy, record, test) is { } why)
                return why;
        }
        if (item.Kind == OpenedItem.Place)
        {
            var before = WorkRangePlan.Create(policy, record, policy.Range, layout).Conflicts();
            if (WorkRangePlan.Create(next, record, next.Range, layout).Conflicts().FirstOrDefault(c => !before.Contains(c)) is { } hit)
                return $"{hit.Folder} は、記録した画面の「{hit.Name}」（{hit.App}）で使っています。";
        }
        policy.Apps = next.Apps;
        policy.Range = next.Range;
        return null;
    }

    /// <summary>範囲を一度も保存していなかった状態へ返す。まだ開けた分や、人が決めたことが残っていれば、そのまま。</summary>
    private static bool ReturnToUnsaved(AdminPolicy policy)
    {
        if (policy.Opened.FirstOrDefault(s => s.IsOpen && s.Items.Any(i => !i.Closed && IsRange(i))) is { } other)
        {
            other.WasRangeUnsaved = true;
            return false;
        }
        var blank = new WorkRange { KnownDrives = policy.Range.KnownDrives };
        if (policy.Range.ToJson() != blank.ToJson()) return false;
        policy.RangeSavedAt = null;
        policy.RangeAutoPlaces = new();
        policy.RangeRows = new();
        policy.RangeEntrances = new();
        policy.RangeSentence = string.Empty;
        return true;
    }
}
