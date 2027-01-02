using System.Diagnostics;

namespace DesktopCTL;

/// <summary>
/// 「スタートアップ」（docs/企画_スタートアップ。2027-01-02利用者合意）。画面には出ないが、PCの起動のときに働いている「いつもの準備」を、固定する前に見せ、
/// 続けるものの承認を受ける。決めなくても固定できる。「続ける」はアプリの許可へ書き、ここだけの許可の一覧は持たない。
/// 起動項目の登録そのものには触れない。
/// </summary>
public partial class MainForm
{
    private const string StartupTitle = "スタートアップ";
    private const string KeepWord = "続ける", StopWord = "止める";
    /// <summary>「気にするものはありません」のときに、一覧まで見せるか。</summary>
    private bool _startupDetail;
    /// <summary>左のメニューに出す、新しく増えた起動項目の数。</summary>
    private int _newStartup;
    /// <summary>「スタートアップ」で選んだが、まだ保存していない分（プログラムの場所 → 続けるか）。</summary>
    private readonly Dictionary<string, bool> _startupChoices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>一覧の1行。Program が空なら、知らせるだけの行。</summary>
    private sealed record StartupRow(string Doing, string Name, string Program, bool Keeps, bool CanChange, string Why, bool New, string? Result, string Detail);

    internal static int CountNewStartup(AdminPolicy? policy) => NewStartup(policy).Count;

    private static List<SignInItems.Item> NewStartup(AdminPolicy? policy)
    {
        if (policy?.Startup == null) return new();
        var found = PcState.StartupFound();
        return SignInItems.ReadAll().Where(i => StartupPlan.IsNewHere(policy, i, found)).ToList();
    }

    /// <summary>固定したあとに動くか。アプリの許可をまだ保存していない間は、預けてある分と、記録した画面のアプリも数える。</summary>
    private static bool KeepsRunning(AdminPolicy policy, Profile? record, string program) =>
        AppCatalog.IsPathUsable(policy, program) ||
        policy.Apps.Count == 0 && (policy.Startup?.Pending.Any(p => AppComposition.SamePath(p, program)) == true ||
                                   !AppCatalog.IsRestrictedTool(program) && RecordConsistency.Apps(record).Any(a => RecordConsistency.SameApp(a.Key, program)));

    /// <summary>止めると開けなくなる、記録した画面のファイル。</summary>
    private static List<string> FilesOn(Profile? record, IReadOnlyCollection<string> drives) => (record?.Entries ?? new List<ProfileEntry>())
        .Select(e => e.FilePath ?? string.Empty).Where(f => drives.Any(d => f.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase)))
        .Select(f => Path.GetFileName(f.TrimEnd('\\'))).Distinct().ToList();

    private static (List<StartupRow> Items, List<StartupRow> Others) StartupRows(AdminPolicy policy, Profile? record, StartupCheck.Outcome? outcome)
    {
        var rows = WorkRangePlan.Create(policy, record, policy.Range, PcLayout.Read()).Rows();
        var letters = (record?.Entries ?? new List<ProfileEntry>()).Select(e => e.FilePath ?? string.Empty).Where(f => f.Length > 2 && f[1] == ':' && f[0] != 'C')
            .Select(f => f[..2].ToUpperInvariant()).Concat(StartupCheck.NetworkDrives()).Distinct().ToList();
        string share = SharedFolderFixer.ShareName(AccountRole.CurrentAccountName);

        StartupRow RowOf(string program, string name, SignInItems.Item? item, bool isNew)
        {
            var drives = item == null ? new List<string>() : SignInItems.DrivesOf(item, letters);
            string company = string.Empty, description = string.Empty;
            if (!SignInItems.IsNetwork(program) && File.Exists(program))
            {
                var info = FileVersionInfo.GetVersionInfo(program);
                (company, description) = (info.CompanyName?.Trim() ?? "", info.FileDescription?.Trim() ?? "");
            }
            string doing = StartupPlan.Doing(item ?? new SignInItems.Item(name, program, string.Empty, true), drives, company, description);
            bool keeps = KeepsRunning(policy, record, program);
            bool own = StartupPlan.OwnerOf(policy, program) != null || policy.Startup?.Pending.Any(p => AppComposition.SamePath(p, program)) == true;
            string why = keeps
                ? own ? string.Empty : AppCatalog.IsUnder(program, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ? "Windows の中のもののため、固定しても動きます。"
                    : policy.Apps.Count == 0 ? "記録した画面のアプリのため、固定しても動きます。" : "許可したアプリの一部のため、固定しても動きます。"
                : StartupPlan.WhyNotKeep(policy, program, rows) ?? string.Empty;
            var files = FilesOn(record, drives);
            string label = item?.Label ?? name;
            string detail = (drives.Count > 0 ? $"{label} を止めると、{string.Join("・", drives)} のファイルは開けません" +
                                                (files.Count > 0 ? "：" + string.Join("、", files.Take(5)) + (files.Count > 5 ? " など" : "") : "") + "\n" : "") +
                            (why.Length > 0 ? why + "\n" : "") +
                            (drives.Count > 0 && !keeps ? $"{string.Join("・", drives)} の仕事のファイルは「{share}」に置いて、画面を記録しなおしてください。\n" : "") +
                            (isNew ? "「スタートアップ」を決めたあとに、新しく増えたものです。だれが、何のために入れたかを確かめてください。「保存」を押すと、確かめたものになります。\n" : "") +
                            (doing == StartupPlan.Unknown ? "分からないものは、このまま固定してかまいません。\n" : "") +
                            (item?.File.Length > 0 ? $"開くもの：{item.File}\n" : "") + $"プログラム：{program}";
            return new StartupRow(doing, label + (item != null ? $"（{item.Owner}）" : ""), program, keeps, keeps ? own : why.Length == 0, why, isNew,
                item == null ? null : outcome?.Results.GetValueOrDefault(StartupPlan.IdOf(item)), detail);
        }

        var all = SignInItems.ReadAll();
        var fresh = NewStartup(policy).Select(StartupPlan.IdOf).ToHashSet();
        StartupRow Registered(SignInItems.Item i) => RowOf(i.Program, i.Name, i, fresh.Contains(StartupPlan.IdOf(i)));
        var items = all.Where(i => !i.Task).Select(Registered).ToList();
        var others = all.Where(i => i.Task).Select(Registered).ToList();
        var known = all.Select(i => StartupPlan.KeyOf(i.Program)).ToHashSet();
        // 固定中に、Windows が自分で動かそうとして止まったもの。1つずつ決めることはないため、1行にまとめる。
        var windows = NoticeLog.Read().Where(n => n.Account.Equals(AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase) && n.Auto && n.SignIn.Length == 0 &&
                n.Source == Irregularity.ByWindows && n.Target.Length > 0 && !known.Contains(StartupPlan.KeyOf(n.Target)))
            .Where(n => StopReason.Of(policy, n.Target).Kind != StopKind.AllowedButStopped).Select(n => AppNames.Of(n.Target, n.Name)).Distinct().ToList();
        if (windows.Count > 0)
            others.Add(new StartupRow("Windows が自分で動かすもの", windows[0] + (windows.Count > 1 ? $" など {windows.Count} 件" : ""), string.Empty, false, false, string.Empty, false, null,
                "固定中に、Windows が自分で動かそうとして止まったもの：" + string.Join("、", windows) + "\n止めたままで構いません。仕事で使うときは「アプリの許可」で選んでください。"));
        return (items, others);
    }

    private Control BuildStartupPage()
    {
        _startupChoices.Clear();
        string account = AccountRole.CurrentAccountName;
        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        var record = LoadRecord();
        bool isFixed = SetupProgress.IsFixedHere(policy), blocked = AdminPolicy.WhyBlocked(account, AdminPolicy.LoadActive()) != null;
        var (items, others) = StartupRows(policy, record, isFixed ? StartupCheck.LoadOutcome() : null);
        int added = items.Concat(others).Count(r => r.New);
        string? risk = SignInItems.Risk(SignInItems.Stopped(SignInItems.ReadAll(), policy), record);
        ExecutionLogger.Info($"Startup: 画面を表示 起動項目={items.Count} ほか={others.Count} 新しい={added} 関わり={(risk != null ? "あり" : "なし")}");

        var page = NewPage(StartupTitle);
        var notice = NoticeLabel();
        notice.MinimumSize = notice.MaximumSize = new Size(770, 0);
        notice.Visible = true;
        AddRow(page, notice);

        if (record == null)
        {
            notice.Text = "先に「画面の記録」で、起動時に出したい画面を記録してください。\n記録した画面が、起動のときに動くものを使っているかを、ここで見分けます。";
            return page;
        }
        if (added > 0) notice.Text = $"新しく増えたものが {added} 件あります。\n前に決めたときにはなかったものです。行を選んで、何かを確かめてください。";
        else if (risk != null)
            notice.Text = risk + $"\n\n仕事のファイルを「{SharedFolderFixer.ShareName(account)}」へ置いて、画面を記録しなおしてください。";
        else if (policy.Startup?.ByHand != true && !_startupDetail)
        {
            notice.Text = "気にするものはありません。\n記録した画面と、起動のときに動くものとの関わりは見つかりませんでした。ここは決めずに、先へ進んでください。";
            var btnMore = PageButton("起動のときに動くものを見る", 200);
            btnMore.Click += (_, _) => { _startupDetail = true; RefreshPage(); };
            AddRow(page, ButtonRow(btnMore));
            return page;
        }
        else notice.Text = isFixed ? "固定中です。「前回の起動」は、固定したあとの起動で「動いた」か「止めた」かです。確かに言えないものは「―」と出します。"
            : "記録した画面と、起動のときに動くものとの関わりは見つかりませんでした。このまま固定してかまいません。\n固定したあとも続けたいものがあるときだけ、選んで保存してください。";

        var lists = new List<ListView>();
        var detail = new Label
        {
            AutoSize = true, MinimumSize = new Size(770, 0), MaximumSize = new Size(770, 0), BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
            Padding = new Padding(8, 6, 8, 6), Margin = new Padding(0, 0, 0, 8), UseMnemonic = false, Text = "行を選ぶと、ここに詳しい内容が出ます。"
        };
        var btnKeep = PageButton(KeepWord, 100);
        var btnStop = PageButton(StopWord, 110);
        var btnSave = PageButton("保存", 130);
        var bold = new Font(Font, FontStyle.Bold);
        page.Disposed += (_, _) => bold.Dispose();
        ListViewItem? Selected() => lists.SelectMany(l => l.SelectedItems.Cast<ListViewItem>()).FirstOrDefault();
        bool Keeps(StartupRow r) => _startupChoices.TryGetValue(r.Program, out bool keep) ? keep : r.Keeps;
        void Paint(ListViewItem item)
        {
            var r = (StartupRow)item.Tag!;
            bool keeps = Keeps(r);
            item.SubItems[2].Text = keeps != r.Keeps ? (keeps ? KeepWord : StopWord) + "（未保存）" : keeps ? KeepWord : isFixed ? "止めている" : "固定すると止まる";
            item.SubItems[2].ForeColor = keeps ? UsableColor : ForbidColor;
        }
        void Refresh()
        {
            var r = Selected()?.Tag as StartupRow;
            btnKeep.Enabled = !blocked && r is { CanChange: true } && !Keeps(r);
            btnStop.Enabled = !blocked && r is { CanChange: true } && Keeps(r);
            // 保存するものがあるときだけ押せる。見直しは、そのままの保存で済む。
            btnSave.Enabled = !blocked && (_startupChoices.Count > 0 || added > 0 || SetupProgress.NeedsReview(policy, record, StartupTitle));
            Guide(btnSave, btnSave.Enabled);
            if (r != null) detail.Text = r.Detail;
        }
        void Choose(bool keep)
        {
            if (Selected() is not { Tag: StartupRow r }) return;
            if (r.Keeps == keep) _startupChoices.Remove(r.Program); else _startupChoices[r.Program] = keep;
            foreach (var item in lists.SelectMany(l => l.Items.Cast<ListViewItem>()).Where(i => i.Tag is StartupRow)) Paint(item);
            Refresh();
        }
        btnKeep.Click += (_, _) => Choose(true);
        btnStop.Click += (_, _) => Choose(false);
        btnSave.Click += async (_, _) => await SaveStartupAsync();

        void Section(string title, string note, string column, List<StartupRow> rows)
        {
            AddRow(page, Heading(title));
            AddRow(page, Note(note));
            var list = TryList(("していること", 220), (column, 240), ("固定したあと", 165), ("前回の起動", 120));
            foreach (var r in rows)
            {
                var item = new ListViewItem(r.Doing) { Tag = r, UseItemStyleForSubItems = false, ForeColor = r.Doing == StartupPlan.Unknown ? UndecidedColor : SystemColors.ControlText };
                item.SubItems.Add(r.Name);
                item.SubItems.Add(string.Empty, ForbidColor, list.BackColor, bold);
                item.SubItems.Add(r.New ? "新しく増えた" : r.Result ?? "―",
                    r.New ? ForbidColor : r.Result switch { StartupCheck.Ran => UsableColor, StartupCheck.Stopped => ForbidColor, _ => UndecidedColor }, list.BackColor, r.New || r.Result != null ? bold : Font);
                list.Items.Add(item);
                Paint(item);
            }
            if (rows.Count == 0) list.Items.Add(new ListViewItem("ありません") { ForeColor = UndecidedColor });
            FitHeight(list, 6);
            list.SelectedIndexChanged += (_, _) =>
            {
                if (list.SelectedItems.Count > 0)
                    foreach (var other in lists.Where(l => l != list)) other.SelectedItems.Clear();
                Refresh();
            };
            lists.Add(list);
            AddRow(page, list);
        }
        Section("スタートアップ", "サインインのときに動くように登録されたもの", "起動項目", items);
        Section("その他の自動起動", "決まった時刻や、ほかのアプリの裏で動くもの", "名前", others);
        AddRow(page, detail);
        AddRow(page, ButtonRow(btnKeep, btnStop, btnSave));

        var heading = AddRow(page, Heading("このアカウントにはない起動項目"));
        var admin = AddRow(page, Note("管理者のアカウントだけに登録されていて、ここでは動きません。"));
        heading.Visible = admin.Visible = false;
        if (_sessionHelper is { IsAlive: true } helper) page.HandleCreated += async (_, _) =>
        {
            if (await Task.Run(helper.AdminStartupItems) is not { } found || page.IsDisposed || found.Account.Equals(account, StringComparison.OrdinalIgnoreCase)) return;
            var here = SignInItems.ReadAll().Select(i => (i.Label, StartupPlan.KeyOf(i.Program))).ToHashSet();
            var only = found.Items.Where(i => !here.Contains((i.Label, StartupPlan.KeyOf(i.Program)))).Select(i => $"・{i.Label}（{found.Account} だけ）").Distinct().ToList();
            if (only.Count == 0) return;
            admin.Text += "\n" + string.Join("\n", only);
            heading.Visible = admin.Visible = true;
        };
        Refresh();
        return page;
    }

    private async Task SaveStartupAsync()
    {
        if (_isBusy || StopWhileRestoring() || StopIfBlocked(AccountRole.CurrentAccountName)) return;
        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        var record = LoadRecord();
        var layout = PcLayout.Read();
        var next = NewStartupChoice(byHand: true);
        var (draft, why) = FixDraft.ForStartup(policy, record, layout, _startupChoices, next);
        if (why != null)
        {
            MessageBox.Show(this, why, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var changes = FixDraft.Diff(policy, draft.Policy, record, layout);
        if (changes.Count > 0)
            using (var confirm = new FixConfirmForm("スタートアップを保存します", "保存する", changes, new(), "「続ける」にしたアプリは、「アプリの許可」でも使えるようになります。「止める」にしたアプリは、ふつうに開くこともできなくなります。"))
                if (confirm.ShowDialog(this) != DialogResult.OK) return;
        // 画面を記録しなおしたあとの「アプリの許可」の見直しは、済んだことにしない。
        bool review = SetupProgress.NeedsReview(policy, record, SetupProgress.Apps);
        var result = draft.Finish(policy);
        if (review) result.AppsSavedAt = policy.AppsSavedAt;
        result.Before = null;
        result.ManagedAccount = AccountRole.CurrentAccountName;
        if (!await SaveFixAsync(policy, result, StartupTitle)) return;
        _startupChoices.Clear();
        ShowInFront("保存しました。" + (next.Pending.Count > 0 ? "\n「続ける」にしたものは、「アプリの許可」に最初からチェックが入ります。" : "") +
                    SaveNotes() + NextNote(), MessageBoxButtons.OK, MessageBoxIcon.Information, "startup saved");
        RefreshPage();
    }

    /// <summary>今の登録を控える。ここにないものが、あとで「新しく増えた」になる。</summary>
    private static StartupChoice NewStartupChoice(bool byHand) => new()
    {
        SavedAt = DateTime.Now, ByHand = byHand,
        Known = SignInItems.ReadAll().Select(StartupPlan.IdOf).Distinct().ToList()
    };
}
