using Level = DesktopCTL.ProhibitionJudge.Level;
using Strength = DesktopCTL.RangeBuilder.Strength;

namespace DesktopCTL;

/// <summary>
/// 「仕事の範囲」の計算（docs/企画_仕事の範囲/設計企画書.md）。人が決めたこと（WorkRange）と、画面の記録・アプリの許可・
/// PCの構成から、場所の一覧と、書き込む行を毎回作りなおす。画面・保存・固定・記録しなおしが同じものを使う。
/// 自分のフォルダーの場所を使うため、起動アカウントの画面で呼ぶ（書き込みは管理者が行い、ここで作った行をそのまま使う）。
/// </summary>
internal sealed class WorkRangePlan
{
    /// <summary>記録した画面が使う場所。</summary>
    public sealed record RecordedPlace(string Folder, string Name, string App, string? Reason);

    /// <summary>「仕事で使う場所」の1行。Reason があれば、決められない場所。Name は、いつも先頭に出す作業場所の呼び名。</summary>
    public sealed record Item(string Path, Level Level, string From, bool Added, bool Changed, bool IsApp, string? Reason, string? Name = null);

    private readonly PcLayout _layout;
    private readonly WorkRange _range;
    private readonly List<string> _apps;

    public IReadOnlyList<RecordedPlace> Recorded { get; }
    /// <summary>記録した画面が見ているサイト。</summary>
    public IReadOnlyList<RecordedSite> Sites { get; }
    /// <summary>「使えない」にしたアプリの名前。</summary>
    private readonly List<string> _denied;

    public sealed record RecordedSite(string Host, string Name);

    public WorkRangePlan(PcLayout layout, WorkRange range, IReadOnlyList<RecordedPlace> recorded, IEnumerable<string> appFolders,
        IReadOnlyList<RecordedSite>? sites = null, List<string>? denied = null)
    {
        _layout = layout;
        _range = range;
        Recorded = recorded;
        Sites = sites ?? new List<RecordedSite>();
        _denied = denied ?? new();
        // アプリの場所は、守りの中にあるときだけ関係する。
        _apps = appFolders.Where(a => layout.RefuseReason(a) == null &&
                (layout.Elsewhere.Any(e => PcLayout.Same(e, a) || PcLayout.Contains(e, a)) ||
                 range.Places.Any(p => PcLayout.Same(p.Path, a) || PcLayout.Contains(p.Path, a))))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static WorkRangePlan Create(AdminPolicy policy, Profile? record, WorkRange range, PcLayout? layout = null)
    {
        layout ??= PcLayout.Read();
        return new WorkRangePlan(layout, range, RecordedPlaces(record, layout), AppFolders(policy, record),
            (record?.Entries ?? new List<ProfileEntry>()).Where(e => RecordConsistency.Site(e) != null)
                .Select(e => new RecordedSite(RecordConsistency.Site(e)!.IdnHost.ToLowerInvariant(), RecordConsistency.ScreenName(e))).ToList(),
            range.DeniedApps.Select(d => AppCatalog.NameOf(d, policy.Apps)).Distinct().ToList());
    }

    /// <summary>保存の前に、書き込む行を今の記録・アプリの許可・PCの構成から作りなおす。</summary>
    public static void Refresh(AdminPolicy policy, Profile? record)
    {
        if (policy.RangeSavedAt == null)
            return;
        var plan = Create(policy, record, policy.Range);
        policy.RangeRows = plan.Rows();
        policy.RangeEntrances = plan.Entrances();
        policy.RangeSentence = plan.Sentence();
        ExecutionLogger.Info($"WorkRange: 行を作りなおした 強さ={policy.Range.Strength} 行={policy.RangeRows.Count} 入口={policy.RangeEntrances.Count}");
        foreach (var row in policy.RangeRows)
            ExecutionLogger.Detail(() => $"WorkRange: 行 {row.Level} {row.Target} 例外=[{string.Join(" | ", row.Except)}]");
    }

    private static List<RecordedPlace> RecordedPlaces(Profile? record, PcLayout layout)
    {
        var result = new List<RecordedPlace>();
        foreach (var entry in record?.Entries ?? new List<ProfileEntry>())
        {
            // 「PC」などの Windows の場所（::{…}）と、サイトは行にしない。
            if (RecordConsistency.LocalPath(entry) is not { } path)
                continue;
            bool network = layout.RefuseReason(path) == PcLayout.ReasonNetwork;
            bool isFolder = RecordConsistency.IsFolder(entry, path);
            string folder = isFolder ? path : Path.GetDirectoryName(path) ?? path;
            if (!network)
                folder = FolderAcl.FinalPath(folder) ?? folder;
            string app = AppNames.Of(entry);
            result.Add(new RecordedPlace(folder.Length > 3 ? folder.TrimEnd('\\') : folder,
                isFolder ? "フォルダーの窓" : Path.GetFileName(path), app, layout.RefuseReason(folder)));
        }
        return result;
    }

    private static List<string> AppFolders(AdminPolicy policy, Profile? record)
    {
        var folders = new List<string>();
        void Add(string? file, bool isFolder = false)
        {
            string path = AppPaths.ExpandUserPath(file);
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                return;
            string? folder = isFolder ? path : AppComposition.SafeFolder(path) ?? Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder))
                folders.Add(FolderAcl.FinalPath(folder) ?? folder);
        }
        foreach (var app in policy.Apps.Where(a => a.Allowed))
        {
            Add(app.Key);
            foreach (var part in app.Components)
                Add(part.Path, part.Kind == AppComposition.KindFolder);
        }
        foreach (var entry in record?.Entries ?? new List<ProfileEntry>())
            Add(entry.ProcessPath);
        return folders;
    }

    // ===== 計算 =====

    /// <summary>人が決めた扱い。アプリの場所はいつも使える。別のドライブへ移した自分のフォルダーは、強さに合わせる。</summary>
    private Dictionary<string, Level> Chosen(Strength strength)
    {
        var chosen = new Dictionary<string, Level>(StringComparer.OrdinalIgnoreCase);
        void Own(string path, Level level)
        {
            if (_layout.Elsewhere.Any(e => PcLayout.Same(e, path) || PcLayout.Contains(e, path)))
                chosen[path] = level;
        }
        foreach (var path in _layout.OwnFolders) Own(path, Level.None);
        foreach (var path in _layout.Documents) Own(path, strength == Strength.Strong ? Level.ReadOnly : Level.None);
        if (_layout.Desktop.Length > 0) Own(_layout.Desktop, strength == Strength.Strong ? Level.ReadOnly : Level.None);
        foreach (var r in Recorded.Where(r => r.Reason == null && chosen.ContainsKey(r.Folder)))
            chosen[r.Folder] = Level.None;
        // ネットワークの場所は一覧に出すだけで、守りの計算には入れない。
        foreach (var place in _range.Places.Where(p => !IsNetwork(p.Path))) chosen[place.Path] = place.Level;
        foreach (var app in _apps) chosen[app] = Level.None;
        return chosen;
    }

    public List<AdminPolicy.Prohibition> Rows(Strength? strength = null)
    {
        var s = strength ?? _range.Strength;
        var rows = RangeBuilder.Places(s, Chosen(s), Recorded.Where(r => r.Reason == null).Select(r => r.Folder),
            _layout.Elsewhere, _layout.Desktop, _layout.Documents);
        if (!_range.CanSeeOtherSites)
            rows.Add(new AdminPolicy.Prohibition { Kind = AdminPolicy.Prohibition.KindOtherSites, Level = Level.Forbid, Except = AllowedSites() });
        return rows;
    }

    /// <summary>見てよいサイト（記録した画面のサイトと、足したサイト）。</summary>
    public List<string> AllowedSites() =>
        Sites.Select(s => s.Host).Concat(_range.AddedSites).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>記録から自動で入ったもの（場所とサイト）。記録しなおしたときに、前と比べる。</summary>
    public List<string> AutoPlaces() =>
        Recorded.Where(r => r.Reason == null).Select(r => r.Folder).Concat(Sites.Select(s => s.Host))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>入口だけ閉じる、別の Windows のドライブ。</summary>
    public List<string> Entrances(Strength? strength = null) =>
        (strength ?? _range.Strength) >= Strength.Medium
            ? _layout.OtherWindows.Where(w => !_range.OpenWindowsDrives.Contains(w, StringComparer.OrdinalIgnoreCase)).ToList()
            : new List<string>();

    /// <summary>記録した画面のうち、この範囲では開けなくなるもの。</summary>
    public List<RecordedPlace> Conflicts()
    {
        var rows = Rows();
        return Recorded.Where(r => r.Reason == null && ProhibitionJudge.ForPlace(r.Folder, rows) == Level.Forbid).ToList();
    }

    /// <summary>「記録に合わせる」：ぶつかった、人が決めた禁止だけを外す。</summary>
    public static void FitToRecord(WorkRange range, IEnumerable<RecordedPlace> conflicts)
    {
        foreach (var c in conflicts)
            range.Places.RemoveAll(p => p.Level == Level.Forbid && (PcLayout.Same(p.Path, c.Folder) || PcLayout.Contains(p.Path, c.Folder)));
    }

    // ===== 画面に出すもの =====

    public static string Word(Level level) => level switch
    {
        Level.ReadOnly => "見るだけ",
        Level.Forbid => "開けない",
        _ => "使える"
    };

    public List<Item> Items()
    {
        var rows = Rows();
        var items = new List<Item>();
        RangePlace? Human(string path) => _range.Places.FirstOrDefault(p => PcLayout.Same(p.Path, path));
        // ネットワークの場所は、足した場所が記録の場所の上なら1行にまとめる（扱いは決められず、どちらも使えるため）。
        // 中に入って見えなくなった場所も WorkRange には残し、上の場所をやめたときに元へ戻るようにする。
        var recordedNetwork = Recorded.Where(r => r.Reason == PcLayout.ReasonNetwork)
            .Select(r => (Path: PcLayout.NetworkPath(r.Folder), r.Folder)).Distinct().ToList();
        var network = _range.Places.Select(p => p.Path).Where(IsNetwork).ToList();
        var wide = network.Where(p => !network.Any(n => PcLayout.Contains(n, p)) &&
            !recordedNetwork.Any(r => PcLayout.Same(r.Path, p) || PcLayout.Contains(r.Path, p))).ToList();
        void AddWide(string path)
        {
            if (items.Any(i => PcLayout.Same(i.Path, path))) return;
            var inside = recordedNetwork.Where(r => PcLayout.Contains(path, r.Path))
                .Select(r => Path.GetFileName(r.Folder.TrimEnd('\\')) is { Length: > 0 } name ? name : r.Folder).Distinct().ToList();
            items.Add(new Item(path, Level.None, inside.Count > 0 ? $"広げた場所（元の記録：{string.Join("、", inside)}）" : "足した場所",
                inside.Count == 0, inside.Count > 0, false, PcLayout.ReasonNetwork));
        }
        foreach (var group in Recorded.GroupBy(r => r.Folder, StringComparer.OrdinalIgnoreCase))
        {
            if (group.First().Reason == PcLayout.ReasonNetwork)
            {
                if (wide.FirstOrDefault(w => PcLayout.Contains(w, PcLayout.NetworkPath(group.Key))) is { } upper)
                {
                    AddWide(upper);
                    continue;
                }
                items.Add(new Item(group.Key, Level.None, $"記録した画面（{string.Join("、", group.Select(r => r.Name).Distinct())}）", false, false, false, PcLayout.ReasonNetwork));
                continue;
            }
            string from = $"記録した画面（{string.Join("、", group.Select(r => r.Name).Distinct())}）";
            if (group.Key.Length == 3 && group.First().Reason == null)
                from += $"　※{group.Key[..1]} ドライブ全体が使えます";
            items.Add(new Item(group.Key, ProhibitionJudge.ForPlace(group.Key, rows), from + (Human(group.Key) != null ? "・変更した" : ""),
                false, Human(group.Key) != null, _apps.Contains(group.Key, StringComparer.OrdinalIgnoreCase), group.First().Reason));
        }
        foreach (var app in _apps.Where(a => !items.Any(i => PcLayout.Same(i.Path, a))))
            items.Add(new Item(app, Level.None, "許可したアプリの場所（変えられません）", false, false, true, null));
        foreach (var path in wide)
            AddWide(path);
        foreach (var place in _range.Places.Where(p => !IsNetwork(p.Path) && !items.Any(i => PcLayout.Same(i.Path, p.Path))))
            items.Add(new Item(place.Path, ProhibitionJudge.ForPlace(place.Path, rows), "足した場所", true, false, false, null));
        AddWorkplaces(items, rows);
        return items;
    }

    /// <summary>
    /// 作業する場所を、いつも先頭に出す：共有フォルダーが先、次にデスクトップ（2026-12-31利用者合意）。
    /// 記録した画面や足した場所と同じ所なら、1行にまとめる。
    /// </summary>
    private void AddWorkplaces(List<Item> items, List<AdminPolicy.Prohibition> rows)
    {
        string Take(string path)
        {
            var same = items.Where(i => PcLayout.Same(i.Path, path)).ToList();
            items.RemoveAll(same.Contains);
            return string.Concat(same.Where(i => !i.Added && !i.IsApp).Select(i => "　" + i.From));
        }
        int at = 0;
        if (_layout.Shared.Length > 0)
        {
            string from = Take(_layout.Shared);
            items.Insert(at++, new Item(_layout.Shared, Level.None, "まずここで作業します（いつも使えます）" + from,
                false, false, false, PcLayout.ReasonShared, Path.GetFileName(_layout.Shared)));
        }
        if (_layout.Desktop.Length > 0)
        {
            string from = Take(_layout.Desktop);
            var level = ProhibitionJudge.ForPlace(_layout.Desktop, rows);
            bool changed = _range.Places.Any(p => PcLayout.Same(p.Path, _layout.Desktop));
            items.Insert(at, new Item(_layout.Desktop, level,
                (level == Level.None ? "途中のものを広げる場所です" : "ここには保存できません。共有で作業します") + (changed && from.Length == 0 ? "・変更した" : "") + from,
                false, changed, false, _layout.RefuseReason(_layout.Desktop), "デスクトップ"));
        }
    }

    private bool IsNetwork(string path) => _layout.RefuseReason(path) == PcLayout.ReasonNetwork;

    /// <summary>ネットワークの場所を、すでに使える場所として含んでいる行。なければ null。</summary>
    public Item? NetworkItemOver(string path)
    {
        string target = PcLayout.NetworkPath(path);
        return Items().FirstOrDefault(i => i.Reason == PcLayout.ReasonNetwork &&
            (PcLayout.Same(PcLayout.NetworkPath(i.Path), target) || PcLayout.Contains(PcLayout.NetworkPath(i.Path), target)));
    }

    /// <summary>「このPCではどうなるか」の1行。Paths が空なら、変えられない行。</summary>
    public sealed record PcRow(string Name, string Found, List<string> Paths, bool IsWindowsDrive, Func<Strength, (string Text, Level? Level)> Show);

    public List<PcRow> PcRows()
    {
        var result = new List<PcRow>();
        static (string, Level?) Gray(string text) => (text, null);
        result.Add(new PcRow($"Windows とアプリ（{_layout.SystemDrive[..2]}）", "この Windows", new(), false, _ => Gray("今までどおり")));

        bool Inside(string folder, string path) => PcLayout.Same(folder, path) || PcLayout.Contains(folder, path);
        foreach (var place in _layout.Elsewhere)
        {
            bool hasApp = _apps.Any(a => Inside(place, a));
            bool hasRecord = Recorded.Any(r => r.Reason == null && Inside(place, r.Folder));
            string found = hasApp && hasRecord ? "許可したアプリと、記録した画面の場所がある"
                : hasApp ? "許可したアプリの場所がある"
                : hasRecord ? "記録した画面のファイルがある"
                : place.Length == 3 ? "そのほか" : "C の直下に作ったフォルダー";
            result.Add(new PcRow(_layout.DisplayName(place), found, new() { place }, false, s =>
            {
                var level = ProhibitionJudge.ForPlace(place, Rows(s));
                bool changed = _range.Places.Any(p => PcLayout.Same(p.Path, place));
                if (changed) return ($"{Word(level)}（変えた）", level);
                if (level == Level.None || !(hasApp || hasRecord)) return (Word(level), level);
                string only = hasApp && hasRecord ? "仕事とアプリの場所だけ使える" : hasApp ? "アプリの場所だけ使える" : "そのフォルダーだけ使える";
                return (only, Level.None);
            }));
        }
        foreach (var root in _layout.OtherWindows)
            result.Add(new PcRow($"別の Windows（{_layout.Labels.GetValueOrDefault(root)} {root[..2]}）", "別の Windows", new() { root }, true, s =>
                s < Strength.Medium ? Gray("今までどおり")
                : Entrances(s).Contains(root) ? ("入口だけ閉じる", Level.ReadOnly) : ("使える（変えた）", Level.None)));
        foreach (var root in _layout.OtherFormats)
            result.Add(new PcRow(_layout.DisplayName(root), "NTFS ではないドライブ", new(), false, _ => Gray("ここでは決められない")));
        foreach (var net in Items().Where(i => i.Reason == PcLayout.ReasonNetwork).Select(i => Path.GetPathRoot(i.Path) ?? i.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            result.Add(new PcRow(net, "ネットワーク", new(), false, _ => Gray("ここでは決められない")));
        void Own(string name, List<string> paths) => result.Add(new PcRow(name, "自分のフォルダー", paths, false, s =>
        {
            var rows = Rows(s);
            var level = paths.Max(p => ProhibitionJudge.ForPlace(p, rows));
            return (Word(level) + (_range.Places.Any(p => paths.Any(x => PcLayout.Same(x, p.Path))) ? "（変えた）" : ""), level);
        }));
        if (_layout.Desktop.Length > 0)
            Own("デスクトップ", new() { _layout.Desktop });
        if (_layout.Documents.Count > 0)
            Own("ドキュメント・ピクチャ", _layout.Documents);
        result.Add(new PcRow("ダウンロード", "自分のフォルダー", new(), false, _ => Gray("今までどおり")));
        return result;
    }

    /// <summary>「固定すると、こうなります」の3行。</summary>
    public sealed record Summary(List<string> Usable, List<string> ReadOnly, List<string> Forbidden, string Note);

    public Summary Summarize()
    {
        // 記録した画面の場所は、アプリの場所と同じでも出す（出さないと、使えなくなると読める。2026-12-27）。
        // 共有フォルダーなど、変えられないが使える場所も、同じ「使える」に入れる。
        var items = Items().Where(i => PcLayout.StaysAsBefore(i.Reason) || i.Reason == null && (!i.IsApp || Recorded.Any(r => PcLayout.Same(r.Folder, i.Path)))).ToList();
        // 場所はフォルダーの名前だけにし、同じ名前が2つあるときだけ全体を出す。
        static string Short(string path) => path.Length <= 3 ? path : Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } name ? name : path;
        var twice = items.GroupBy(i => Short(i.Path), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string NameOf(Item i) => i.Name ?? (twice.Contains(Short(i.Path)) ? i.Path : i.Path.Length == 3 ? _layout.DisplayName(i.Path) : Short(i.Path)) +
                                 (i.Reason == PcLayout.ReasonNetwork ? "（共有）" : "");
        List<string> Names(Level level) => items.Where(i => (i.Reason != null ? Level.None : i.Level) == level).Select(NameOf).Distinct().ToList();
        List<string> usable = Names(Level.None), readOnly = Names(Level.ReadOnly), forbidden = Names(Level.Forbid);

        // 自分のフォルダーは、守りの強さで「見るだけ」になるときだけ出す。
        var rows = Rows();
        void Own(string name, string path)
        {
            if (path.Length == 0 || items.Any(i => PcLayout.Same(i.Path, path))) return;
            var level = ProhibitionJudge.ForPlace(path, rows);
            if (level != Level.None) (level == Level.Forbid ? forbidden : readOnly).Add(name);
        }
        Own("デスクトップ", _layout.Desktop);
        foreach (var path in _layout.Documents) Own(Short(path) switch { "Documents" => "ドキュメント", "Pictures" => "ピクチャ", var n => n }, path);

        const string others = "ほかのドライブとフォルダー";
        if (_range.Strength == Strength.None) usable.Add("ほかの場所（今までどおり）");
        else (_range.Strength == Strength.Weak ? readOnly : forbidden).Add(others);
        if (!_range.CanSeeOtherSites)
            forbidden.Add(AllowedSites().Count is > 0 and var n ? $"決めていないサイト（見られるのは{n}か所）" : "サイト");
        if (!_range.CanDownload) forbidden.Add("ファイルのダウンロード");
        if (!_range.CanUseUsb) forbidden.Add("USBメモリーなど");
        forbidden.AddRange(_denied);
        string note = (_range.CanUseUsb ? "" : "USBメモリーなどは、PCを再起動してから効きます。") +
                      (rows.Any(r => r.Kind == AdminPolicy.Prohibition.KindPlace && r.Level == Level.ReadOnly) || readOnly.Count > 0 ? "「見るだけ」でも、写して持ち出すことは止められません。" : "") +
                      // 許可したアプリが、止めた所を必要とするとき：許可も守りも変えず、残る部分を「対象外」と告知する（2026-12-28利用者の考え）。
                      (readOnly.Count + forbidden.Count > 0 ? "許可したアプリは使えますが、「見るだけ」「使えない」にしたものを使う機能は対象外で、動かないことがあります。" : "");
        return new Summary(usable, readOnly, forbidden, note);
    }

    /// <summary>「固定すると、こうなります」の文（保存の確認・記録の状況・設定状況）。</summary>
    public string Sentence()
    {
        var s = Summarize();
        return string.Join("\n", new[] { ("使える", s.Usable), ("見るだけ", s.ReadOnly), ("使えない", s.Forbidden) }
            .Where(x => x.Item2.Count > 0).Select(x => $"{x.Item1}：{string.Join("、", x.Item2)}").Concat(s.Note.Length > 0 ? new[] { "※" + s.Note } : Array.Empty<string>()));
    }

    public List<string> NewDrives() =>
        _range.KnownDrives.Count == 0 ? new() : _layout.DataDrives.Where(d => !_range.KnownDrives.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();

    public string? RefuseReason(string path) => _layout.RefuseReason(path);
    public bool IsAppPlace(string path) => _apps.Any(a => PcLayout.Same(a, path));
    public List<string> DataDrives => _layout.DataDrives;
}
