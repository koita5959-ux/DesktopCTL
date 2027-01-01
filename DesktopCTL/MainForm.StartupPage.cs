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
    private const string StartupRestart = "起動の確かめ";
    private const string KeepWord = "続ける", StopWord = "止めたまま";
    /// <summary>「気にするものはありません」のときに、一覧まで見せるか。</summary>
    private bool _startupDetail;
    /// <summary>左のメニューに出す、新しく増えた起動項目の数。</summary>
    private int _newStartup;
    /// <summary>「スタートアップ」で選んだが、まだ保存していない分（プログラムの場所 → 続けるか）。</summary>
    private readonly Dictionary<string, bool> _startupChoices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>一覧の1行。Program が空なら、知らせるだけの行。</summary>
    private sealed record StartupRow(string Doing, string Name, string Program, bool Keeps, bool CanChange, string Why, bool New, bool? Same, string Detail);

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

    private static (List<StartupRow> Items, List<StartupRow> Others) StartupRows(AdminPolicy policy, Profile? record, StartupCheck.Report? report, StartupCheck.Outcome? outcome)
    {
        var rows = WorkRangePlan.Create(policy, record, policy.Range, PcLayout.Read()).Rows();
        var letters = (record?.Entries ?? new List<ProfileEntry>()).Select(e => e.FilePath ?? string.Empty).Where(f => f.Length > 2 && f[1] == ':' && f[0] != 'C')
            .Select(f => f[..2].ToUpperInvariant()).Concat(StartupCheck.NetworkDrives()).Distinct().ToList();
        string share = SharedFolderFixer.ShareName(AccountRole.CurrentAccountName);

        StartupRow RowOf(string program, string name, SignInItems.Item? item, bool isNew)
        {
            var seen = item == null ? null : report?.Items.GetValueOrDefault(StartupPlan.IdOf(item));
            var drives = item == null ? new List<string>() : SignInItems.DrivesOf(item, letters).Union(seen?.Drives ?? new()).ToList();
            string company = string.Empty, description = string.Empty;
            if (!SignInItems.IsNetwork(program) && File.Exists(program))
            {
                var info = FileVersionInfo.GetVersionInfo(program);
                (company, description) = (info.CompanyName?.Trim() ?? "", info.FileDescription?.Trim() ?? "");
            }
            string doing = StartupPlan.Doing(item ?? new SignInItems.Item(name, program, string.Empty, true), drives, company, description, seen?.Window);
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
                            (doing == StartupPlan.Unknown ? "分からないものは、止めたままで固定してかまいません。\n" : "") +
                            (seen != null ? $"確かめたとき：{(!seen.Ran ? "動きませんでした" : seen.StillRunning ? "動き続けていました" : "動いて、終わりました")}{(seen.Window ? "。画面を出しました" : "")}{(seen.Drives.Count > 0 ? $"。{string.Join("・", seen.Drives)} がつながりました" : "")}\n" : "") +
                            (item?.File.Length > 0 ? $"開くもの：{item.File}\n" : "") + $"プログラム：{program}";
            return new StartupRow(doing, label + (item != null ? $"（{item.Owner}）" : ""), program, keeps, keeps ? own : why.Length == 0, why, isNew,
                item != null && outcome?.Same.TryGetValue(StartupPlan.IdOf(item), out bool same) == true ? same : null, detail);
        }

        var all = SignInItems.ReadAll();
        var fresh = NewStartup(policy).Select(StartupPlan.IdOf).ToHashSet();
        StartupRow Registered(SignInItems.Item i) => RowOf(i.Program, i.Name, i, fresh.Contains(StartupPlan.IdOf(i)));
        var items = all.Where(i => !i.Task).Select(Registered).ToList();
        var others = all.Where(i => i.Task).Select(Registered).ToList();
        var known = all.Select(i => StartupPlan.KeyOf(i.Program)).ToHashSet();
        foreach (var o in report?.Others ?? new())
            if (known.Add(StartupPlan.KeyOf(o.Path)))
                others.Add(RowOf(o.Path, AppNames.Of(o.Path, apps: policy.Apps), null, StartupPlan.IsNewOther(policy.Startup, o.Path) && !StartupPlan.IsDecided(policy, o.Path)));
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
        var report = StartupCheck.Load();
        bool isFixed = SetupProgress.IsFixedHere(policy), blocked = AdminPolicy.WhyBlocked(account, AdminPolicy.LoadActive()) != null, checking = StartupCheck.IsRunning();
        var (items, others) = StartupRows(policy, record, report, isFixed ? StartupCheck.LoadOutcome() : null);
        int added = items.Concat(others).Count(r => r.New);
        string? risk = SignInItems.Risk(SignInItems.Stopped(SignInItems.ReadAll(), policy), record);
        ExecutionLogger.Info($"Startup: 画面を表示 起動項目={items.Count} ほか={others.Count} 新しい={added} 関わり={(risk != null ? "あり" : "なし")} 確かめ={report?.CheckedAt:MM/dd HH:mm}");

        var page = NewPage(StartupTitle);
        var notice = NoticeLabel();
        notice.MinimumSize = notice.MaximumSize = new Size(770, 0);
        notice.Visible = true;
        AddRow(page, notice);
        var btnCheck = PageButton(report == null ? "確かめる（再起動）…" : "確かめなおす（再起動）…", 190);
        btnCheck.Enabled = !isFixed && !blocked && !checking && record != null;
        btnCheck.Click += async (_, _) => await RestartToCheckAsync();

        if (record == null)
        {
            notice.Text = "先に「画面の記録」で、起動時に出したい画面を記録してください。\n記録した画面が、起動のときに動くものを使っているかを、ここで見分けます。";
            return page;
        }
        if (checking) notice.Text = "起動のときの準備を、確かめています。終わるまで（サインインから2分ほど）、PCに触らずにお待ちください。";
        else if (added > 0) notice.Text = $"新しく増えたものが {added} 件あります。\n前に決めたときにはなかったものです。行を選んで、何かを確かめてください。";
        else if (report != null)
            notice.Text = $"このPCは、起動のときに次の準備をしています（{report.CheckedAt:MM/dd HH:mm} の再起動で確かめました）\n固定したあとも続けるものを選べます。分からないものは、止めたままで固定してかまいません。";
        else if (risk != null)
            notice.Text = risk + "\n\n「確かめる（再起動）」を押すと、起動のときに何が準備されているかを確かめられます。確かめなくても、固定へは進めます。";
        else if (policy.Startup?.ByHand != true && !_startupDetail)
        {
            notice.Text = "気にするものはありません。\n記録した画面は、起動のときに動くものを使っていません。ここは決めずに、「アプリの許可」へ進んでください。";
            var btnMore = PageButton("起動のときに動くものを見る", 200);
            btnMore.Click += (_, _) => { _startupDetail = true; RefreshPage(); };
            AddRow(page, ButtonRow(btnMore));
            return page;
        }
        else notice.Text = "記録した画面は、起動のときに動くものを使っていません。このまま固定してかまいません。\n固定したあとも続けたいものがあるときだけ、選んで保存してください。";
        if (!checking && StartupCheck.WasInterrupted()) notice.Text += "\n\n前の確かめは、途中で終わりました。もう一度行ってください。";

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
            item.SubItems[2].Text = (keeps ? KeepWord : StopWord) + (keeps != r.Keeps ? "（未保存）" : "");
            item.SubItems[2].ForeColor = keeps ? UsableColor : ForbidColor;
        }
        void Refresh()
        {
            var r = Selected()?.Tag as StartupRow;
            btnKeep.Enabled = !blocked && r is { CanChange: true } && !Keeps(r);
            btnStop.Enabled = !blocked && r is { CanChange: true } && Keeps(r);
            btnSave.Enabled = !blocked && !checking;
            Guide(btnSave, btnSave.Enabled && (_startupChoices.Count > 0 || added > 0));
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
        btnSave.Click += async (_, _) => await SaveStartupAsync(report);

        void Section(string title, string note, string column, List<StartupRow> rows)
        {
            AddRow(page, Heading(title));
            AddRow(page, Note(note));
            var list = TryList(("していること", 235), (column, 245), ("固定したあと", 135), ("前回の起動", 130));
            foreach (var r in rows)
            {
                var item = new ListViewItem(r.Doing) { Tag = r, UseItemStyleForSubItems = false, ForeColor = r.Doing == StartupPlan.Unknown ? UndecidedColor : SystemColors.ControlText };
                item.SubItems.Add(r.Name);
                item.SubItems.Add(string.Empty, ForbidColor, list.BackColor, bold);
                item.SubItems.Add(r.New ? "新しく増えた" : r.Same switch { true => "○ 同じ結果", false => "△ 違う結果", _ => "―" },
                    r.New ? ForbidColor : r.Same switch { true => UsableColor, false => ReadOnlyColor, _ => UndecidedColor }, list.BackColor, r.New || r.Same != null ? bold : Font);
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
        AddRow(page, ButtonRow(btnKeep, btnStop, btnCheck, btnSave));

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

    private async Task SaveStartupAsync(StartupCheck.Report? report)
    {
        if (_isBusy || StopWhileRestoring() || StopIfBlocked(AccountRole.CurrentAccountName)) return;
        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        var record = LoadRecord();
        var layout = PcLayout.Read();
        var next = NewStartupChoice(report, byHand: true);
        var (draft, why) = FixDraft.ForStartup(policy, record, layout, _startupChoices, next);
        if (why != null)
        {
            MessageBox.Show(this, why, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var changes = FixDraft.Diff(policy, draft.Policy, record, layout);
        if (changes.Count > 0)
            using (var confirm = new FixConfirmForm("スタートアップを保存します", "保存する", changes, new(), "「続ける」にしたアプリは、「アプリの許可」でも使えるようになります。「止めたまま」にしたアプリは、ふつうに開くこともできなくなります。"))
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
                    (policy.StartupFixed ? "" : "\n続けて、「アプリの許可」へ進んでください。") + SaveNotes(), MessageBoxButtons.OK, MessageBoxIcon.Information, "startup saved");
        RefreshPage();
    }

    /// <summary>今の登録を控える。ここにないものが、あとで「新しく増えた」になる。</summary>
    private static StartupChoice NewStartupChoice(StartupCheck.Report? report, bool byHand) => new()
    {
        SavedAt = DateTime.Now, ByHand = byHand, CheckedAt = report?.CheckedAt,
        Known = SignInItems.ReadAll().Select(StartupPlan.IdOf).Distinct().ToList(),
        Seen = report?.Others.Select(o => StartupPlan.KeyOf(o.Path)).Distinct().ToList() ?? new()
    };

    /// <summary>開いているものを丁寧に閉じてから再起動し、次のサインインで、起動のときの準備を確かめる。</summary>
    private async Task RestartToCheckAsync()
    {
        if (_isBusy || StopWhileRestoring() || StopIfBlocked(AccountRole.CurrentAccountName)) return;
        if (MessageBox.Show(this, "PCを再起動して、起動のときに何が準備されているかを確かめます。\n\n" +
                "・開いているウィンドウを、すべて閉じてから再起動します。保存の確認が出たら答えてください。\n" +
                $"・再起動したら、{AccountRole.CurrentAccountName} でサインインし、2分ほどPCに触らずにお待ちください。終わると知らせます。\n" +
                "・起動項目の登録は変えません。画面の記録と設定も、そのまま残ります。" +
                (_startupChoices.Count > 0 ? "\n\n※まだ保存していない選択は消えます。" : "") + "\n\n続けますか？",
                Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        _isBusy = true;
        _content.Enabled = _nav.Enabled = false;
        bool restarting = false;
        try
        {
            var processIds = OpenWindows().Select(w => w.ProcessId).Distinct().ToList();
            if (!await CloseEverythingAsync(StartupRestart, "再起動していません")) return;
            await WaitForExitAsync(processIds, StartupRestart);
            StartupCheck.Ask();
            await RunRestartAsync();
            restarting = true;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"{StartupRestart}: 失敗", ex);
            MessageBox.Show(this, "再起動できませんでした。\n" + ex.Message, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!restarting) StartupCheck.Cancel();
            _isBusy = false;
            if (!IsDisposed) _content.Enabled = _nav.Enabled = true;
        }
    }
}
