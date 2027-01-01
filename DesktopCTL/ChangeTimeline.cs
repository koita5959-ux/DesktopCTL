namespace DesktopCTL;

/// <summary>「変わったこと・直したこと」の1行。Need＝まだ対応が要りそうなもの、Old＝そのあとの変更で、今とは違うもの（画面ではグレー）。</summary>
internal sealed record TimelineRow(DateTime At, string What, string Change, string Now, bool Need, bool Old, string Detail);

/// <summary>
/// 設定の変更（ChangeLog）と困りごと（お知らせ・裏で止まったもの・「困った」・動きの控え）を、1人分ずつ新しい順に1本で並べる
/// （2026-12-29利用者合意）。並べて今の設定と照らすだけで、何も書きかえない。
/// </summary>
internal static class ChangeTimeline
{
    /// <summary>policy は、この人の設定。まだなければ null。</summary>
    public static List<TimelineRow> Build(AdminPolicy? policy, Profile? record, IReadOnlyList<ChangeLog.Entry> changes,
        IEnumerable<NoticeLog.Entry> notices, IEnumerable<BlockedAppLog.Item> blocked, IEnumerable<TrialRecord> trials,
        IReadOnlyList<SupportLog.Entry> support)
    {
        var rows = new List<TimelineRow>();
        var saves = changes.GroupBy(c => c.At).OrderByDescending(g => g.Key).ToList();

        // 1. 変えたこと。同じ相手の、一番新しいものが今の設定。
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in changes.OrderByDescending(c => c.At))
        {
            bool latest = seen.Add($"{c.Kind}|{(c.Target.Length > 0 ? c.Target : c.Name)}");
            string what = c.Kind == c.Name ? c.Name : $"{c.Kind}：{c.Name}";
            string change = $"{c.Before} → {c.After}";
            string now = latest ? "そのまま" : "あとでまた変えた";
            rows.Add(new TimelineRow(c.At, what, change, now, false, !latest,
                $"{what}\n変えた内容：{change}\n今：{now}" + Line("詳しく", c.Detail) + Line("プログラム", AppNames.ProgramOf(c.Target)) + Line("場所", c.Target)));
        }

        // 2. お知らせ。同じ日の同じものは1行にまとめる。
        var noticed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in notices.GroupBy(n => (n.At.Date, n.Kind, Name: n.Target.Length + n.AppId.Length > 0 ? n.AppId.ToUpperInvariant() : n.Name, Target: n.Target.ToUpperInvariant())))
        {
            var n = g.OrderByDescending(x => x.At).First();
            bool isApp = n.Kind == NoticeLog.KindApp && n.Target.Length > 0;
            if (isApp) noticed.Add(HandledList.Id(n.Target));
            string name = isApp ? AppNames.Of(n.Target, n.Name, policy?.Apps) : n.AppId.Length > 0 ? AppNames.Of(n.AppId, n.Name, policy?.Apps) : n.Name;
            string what = n.Kind switch
            {
                NoticeLog.KindApp => $"{name} が止まった",
                NoticeLog.KindScreen => $"{name} を開けなかった",
                _ => $"Windows の知らせ：{n.Name}"
            };
            var (now, need) = isApp ? NowOf(n.Target, n.At)
                : n.Kind == NoticeLog.KindScreen && record?.UpdatedAt > n.At ? ("そのあと、画面を記録しなおした", false)
                : ("―", n.Kind == NoticeLog.KindScreen);
            AddTrouble(n.At, what, g.Count(), now, need, n.Reason.Replace("\n", " "), n.Target, name != n.Name ? n.Name : "");
        }

        // 3. お知らせに出ずに、裏で止まったもの。
        foreach (var b in blocked.Where(b => b.Stopped && !noticed.Contains(HandledList.Id(b.Target))))
        {
            var (now, _) = NowOf(b.Target, b.Last);
            // 使っている人が気づいていないため、対応が要るとは決めつけない。
            AddTrouble(b.Last, $"{b.Name} が裏で止まった", b.Count, now, false, "お知らせの窓は出ていません。自動で動こうとしたものが多く、困っていなければそのままでかまいません。", b.Target);
        }

        // 4. 「試して直す」で押した「困った」。
        foreach (var t in trials)
            foreach (var trouble in t.Troubles)
            {
                string? answer = t.Answers.LastOrDefault(a => a.Key == $"{HandledList.TroubleHead}{trouble.At:O}")?.Text;
                AddTrouble(trouble.At, "困った：" + TrialRecord.TroubleText(trouble.Kind), 1, answer ?? "まだ決めていない", answer == null,
                    trouble.App.Length > 0 ? $"{trouble.App} を使っているとき" : "", "");
            }

        // 5. 動きの控え。うまくいった起動は並べず、困りごとの詳しい内容で「前にうまくいった起動」として使う。
        foreach (var u in support.Where(e => e.Kind == SupportLog.KindUpdate))
            rows.Add(new TimelineRow(u.At, $"新しくなった：{u.Name}", $"{u.Before} → {u.After}", "―", false, false,
                $"{u.Name} の版が変わった\n前：{u.Before}\n後：{u.After}\n（気づいた日時です。変わったのは、その前のことがあります）{Line("場所", u.Target.Contains('\\') ? u.Target : "")}"));
        foreach (var u in support.Where(e => e.Kind == SupportLog.KindName))
            rows.Add(new TimelineRow(u.At, $"名前が変わった：{u.After}", $"{u.Before} → {u.After}", "同じアプリ", false, false,
                $"同じアプリの、Windows での名前が変わった\n前：{u.Before}\n後：{u.After}\n許可などの設定は、名前ではなく場所と識別名で決めているため、そのままです" + Line("プログラム", AppNames.ProgramOf(u.Target))));
        foreach (var g in support.Where(e => e.Kind is SupportLog.KindCrash or SupportLog.KindHang)
                     .GroupBy(e => (e.At.Date, e.Kind, Id: e.Target.Length > 0 ? e.Target.ToUpperInvariant() : e.Name)))
        {
            var last = g.First();
            string name = last.Target.Length > 0 ? AppNames.Of(last.Target, last.Name, policy?.Apps) : last.Name;
            AddTrouble(g.Max(e => e.At), g.Key.Kind == SupportLog.KindCrash ? $"{name} が落ちた" : $"{name} が応答しなくなった",
                g.Count(), "―", false, last.Detail, last.Target, name != last.Name ? last.Name : "");
        }
        foreach (var s in support.Where(e => e.Kind == SupportLog.KindStart && !e.Finished))
            AddTrouble(s.At, "起動のとき、画面を開く処理が最後まで終わらなかった", 1, support.Any(e => IsGoodStart(e) && e.At > s.At) ? "そのあとの起動では、すべて開いた" : "―",
                !support.Any(e => IsGoodStart(e) && e.At > s.At), "", "");
        return rows.OrderByDescending(r => r.At).ToList();

        (string Now, bool Need) NowOf(string target, DateTime at)
        {
            if (policy == null) return ("この人の設定は、まだない", false);
            var fix = changes.Where(c => c.At > at && c.Target.Length > 0 && HandledList.Id(c.Target).Equals(HandledList.Id(target), StringComparison.OrdinalIgnoreCase)).MaxBy(c => c.At);
            bool usable = HandledList.IsUsable(policy, target);
            if (usable) return (fix != null ? $"{fix.At:MM/dd HH:mm} に直した（使える）" : "今は使える", false);
            if (policy.HasDecision(target, Decision.Leave)) return ("使わないと決めてある", false);
            return ("今も使えない", true);
        }

        void AddTrouble(DateTime at, string what, int count, string now, bool need, string reason, string target, string oldName = "")
        {
            // その前の保存で変えたことを添える（いつから・何を変えたせいかを追うため）。関係があるとは言い切らない。
            string before = "";
            if (saves.FirstOrDefault(g => g.Key <= at) is { } save)
                before = $"\nこの前に変えたこと（{save.Key:MM/dd HH:mm}。関係があるとは限りません）：\n" +
                         string.Join("\n", save.Take(8).Select(c => $"　・{(c.Kind == c.Name ? c.Name : $"{c.Kind}：{c.Name}")}　{c.Before} → {c.After}")) +
                         (save.Count() > 8 ? $"\n　・ほか {save.Count() - 8} 件" : "");
            var updates = support.Where(e => e.Kind == SupportLog.KindUpdate && e.At <= at && e.At > at.AddDays(-7)).Take(5).ToList();
            if (updates.Count > 0)
                before += "\nこの前の7日に新しくなったもの（関係があるとは限りません）：\n" + string.Join("\n", updates.Select(u => $"　・{u.At:MM/dd HH:mm}　{u.Name}　{u.Before} → {u.After}"));
            if (support.FirstOrDefault(e => IsGoodStart(e) && e.At < at) is { } good)
                before += $"\n前にすべて開いた起動：{good.At:MM/dd HH:mm}（{good.Screens} 件）";
            rows.Add(new TimelineRow(at, what + (count > 1 ? $"（{count}回）" : ""), "―", now, need, false,
                $"{what}{(count > 1 ? $"（{count}回。最後 {at:HH:mm:ss}）" : "")}{Line("理由", reason)}\n今：{now}{Line("そのときの名前", oldName)}{Line("プログラム", AppNames.ProgramOf(target))}{Line("場所", target)}{before}"));
        }
    }

    /// <summary>PC状況の記録から、固定したときからの変化を並べる。「今」は、決めた結果で書きかわる（PcState）。</summary>
    public static IEnumerable<TimelineRow> FromPcState(PcState.Store? store) => (store?.Changes ?? new()).Select(c =>
        new TimelineRow(c.At, c.Title, c.Before.Length + c.After.Length > 0 ? $"{c.Before} → {c.After}" : "―", c.Now, c.Open, false,
            $"{c.Title}\n今：{c.Now}{Line("関わり", c.Effect)}{Line("場所", c.Target)}\n（気づいた日時です。比べたのは {store!.BaseAt:yyyy/MM/dd HH:mm} の状態です）"));

    /// <summary>記録した画面が、すべて開いた起動か。</summary>
    internal static bool IsGoodStart(SupportLog.Entry e) => e.Kind == SupportLog.KindStart && e.Finished && e.Unopened.Count == 0;

    private static string Line(string head, string text) => text.Length > 0 ? $"\n{head}：{text}" : "";
}
