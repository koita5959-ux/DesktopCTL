using Level = DesktopCTL.ProhibitionJudge.Level;
using Strength = DesktopCTL.RangeBuilder.Strength;

namespace DesktopCTL;

/// <summary>
/// 「仕事の範囲」の画面（docs/企画_仕事の範囲。2026-12-27利用者合意）。
/// 強さを1つ選んで保存すれば使える。場所ごとに変えたいときだけ、一覧か「このPCではどうなるか」で変える。
/// 記録した画面が開けなくなる変更は、変えた瞬間に理由を出して拒む。
/// </summary>
public partial class MainForm
{
    private static readonly Color UsableColor = ColorTranslator.FromHtml("#1F6B3A");
    private static readonly Color ReadOnlyColor = ColorTranslator.FromHtml("#8A5A00");
    private static readonly Color ForbidColor = ColorTranslator.FromHtml("#A32B00");
    private static readonly Color UndecidedColor = ColorTranslator.FromHtml("#666666");

    /// <summary>保存していない変更（ほかのページへ移っても残す）。</summary>
    private WorkRange? _rangeDraft;
    /// <summary>「できること」で変えた、アプリの扱い（保存してある扱いと違うものだけ）。</summary>
    private readonly Dictionary<string, bool> _appChoice = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>保存していない変更が、どの保存をもとにしているか。</summary>
    private string? _draftRangeBase;
    private DateTime? _draftAppsBase;

    /// <summary>
    /// ほかの画面（アプリの許可・試して直す・記録に合わせる）で保存されていたら、古い内容をもとにした変更を捨てる
    /// （2026-12-28 利用者の指摘。残したまま保存すると、ほかの画面で直した分が元に戻っていた）。捨てた変更があれば true。
    /// </summary>
    private bool DropStaleDraft(AdminPolicy policy)
    {
        string saved = policy.Range.ToJson();
        bool dropped = false;
        if (_rangeDraft != null && _draftRangeBase != saved)
        {
            dropped = _rangeDraft.ToJson() != _draftRangeBase;
            _rangeDraft = null;
        }
        if (_draftAppsBase != policy.AppsSavedAt)
        {
            dropped |= _appChoice.Count > 0;
            _appChoice.Clear();
        }
        _draftRangeBase = saved;
        _draftAppsBase = policy.AppsSavedAt;
        if (dropped) ExecutionLogger.Info("WorkRange: ほかの画面で保存されたため、保存していない変更を取り消した");
        return dropped;
    }

    private static Color LevelColor(Level? level) => level switch
    {
        Level.None => UsableColor,
        Level.ReadOnly => ReadOnlyColor,
        Level.Forbid => ForbidColor,
        _ => UndecidedColor
    };

    private Control BuildWorkRangePage()
    {
        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        var record = LoadRecord();
        var layout = PcLayout.Read();
        bool dropped = DropStaleDraft(policy);
        var range = _rangeDraft ??= policy.Range.Copy();
        var apps = new WorkRangeApps(policy, record);
        apps.Clean(_appChoice);
        WorkRangePlan Plan(WorkRange r) => WorkRangePlan.Create(new AdminPolicy { Apps = apps.Apps(_appChoice), Restriction = policy.Restriction }, record, r, layout);
        bool review = policy.RangeSavedAt != null && record?.UpdatedAt > policy.RangeSavedAt;
        // アプリの許可が古いままでは、束のチェックを正しく出せない。
        string? appsNotReady = policy.Apps.Count == 0 ? "先に「アプリの許可」を保存すると、ここで変えられます。"
            : SetupProgress.NeedsReview(policy, record, "アプリの許可") ? "画面を記録しなおしています。先に「アプリの許可」を見直して保存すると、ここで変えられます。" : null;

        var outer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var page = NewPage("仕事の範囲");
        outer.Controls.Add(page, 0, 0);
        AddRow(page, Note("固定している間、オペレーターがどこで作業し、ほかをどのくらい守るかを決めます。強さを1つ選んで「保存」するだけで使えます。", gray: false));

        var notice = NoticeLabel();
        AddRow(page, notice);
        var btnFit = PageButton("記録に合わせる", 150);
        btnFit.Visible = false;
        AddRow(page, btnFit);

        // ----- フォルダーの守り -----
        AddRow(page, Heading("フォルダーの守り"));
        var strengths = new TableLayoutPanel { Dock = DockStyle.Top, Height = 90, ColumnCount = 4, RowCount = 1, MaximumSize = new Size(800, 90), Margin = new Padding(0, 0, 0, 8) };
        var radios = new List<StrengthButton>();
        foreach (var (value, name, text) in new[]
                 {
                     (Strength.None, "なし", "どこでも作業できる\n今までどおり"),
                     (Strength.Weak, "弱い", "作業は共有とデスクトップ\nほかは見るだけ"),
                     (Strength.Medium, "中", "作業は共有とデスクトップ\nほかは開けない"),
                     (Strength.Strong, "強い", "作業は共有だけ\nほかは開けない\nデスクトップなどは見るだけ")
                 })
        {
            strengths.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            var radio = new StrengthButton(name, text, HeaderColor) { Dock = DockStyle.Fill, Tag = value, Checked = range.Strength == value, Margin = new Padding(0, 0, 4, 0) };
            radios.Add(radio);
            strengths.Controls.Add(radio);
        }
        AddRow(page, strengths);
        var btnPc = PageButton("このPCではどうなるか…", 190);
        AddRow(page, ButtonRow(btnPc));

        // ----- 仕事で使う場所 -----
        AddRow(page, Heading("仕事で使う場所"));
        AddRow(page, Note("作業する場所は、共有が先、次にデスクトップです。記録した画面の場所も自動で入ります。扱いを変えたり、足したりできます。"));
        var list = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, Dock = DockStyle.Top, Height = 170, Margin = new Padding(0, 0, 0, 8) };
        list.Columns.Add("場所", 300);
        list.Columns.Add("扱い", 90);
        list.Columns.Add("どこから", 400);
        AddRow(page, list);
        var lblSelected = new Label { Text = "選んだ場所を", AutoSize = true, Margin = new Padding(0, 8, 8, 0) };
        var levelButtons = new[] { Level.None, Level.ReadOnly, Level.Forbid }
            .Select(l => { var b = PageButton(WorkRangePlan.Word(l), 90); b.Tag = l; return b; }).ToArray();
        var btnReset = PageButton("元に戻す", 100);
        var btnAdd = PageButton("場所を足す…", 120);
        AddRow(page, ButtonRow(levelButtons.Cast<Control>().Prepend(lblSelected).Append(btnReset).Append(btnAdd).ToArray()));

        // ----- できること -----
        AddRow(page, Heading("できること"));
        AddRow(page, Note("チェックを外したことは、固定している間できなくなります。錠の絵は、記録した画面で使っているため外せないものです。" +
                          (appsNotReady == null ? "" : "\n※左の列：" + appsNotReady)));
        var abilities = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, MaximumSize = new Size(800, 0), Margin = new Padding(0, 0, 0, 8) };
        abilities.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 400));
        abilities.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 400));
        var lockImage = LockImage(16);
        page.Disposed += (_, _) => lockImage.Dispose();
        (CheckBox Box, Label Text) Ability(string title, int column, int row)
        {
            var box = new CheckBox { Text = title, AutoCheck = false, AutoSize = true, Margin = new Padding(0, 2, 0, 2), TextImageRelation = TextImageRelation.ImageBeforeText };
            var text = new Label { AutoSize = true, MaximumSize = new Size(190, 0), ForeColor = UndecidedColor, Margin = new Padding(2, 4, 0, 0) };
            var cell = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            cell.Controls.Add(box);
            cell.Controls.Add(text);
            abilities.Controls.Add(cell, column, row);
            return (box, text);
        }
        var bundles = WorkRangeApps.Bundles.Select((b, i) => (b.Title, Cell: Ability(b.Title, 0, i))).ToList();
        var others = Ability("記録した画面にないサイトを見る", 1, 0);
        var download = Ability("ファイルをダウンロードする", 1, 1);
        var usb = Ability("USBメモリーなどを使う", 1, 2);
        var remote = Ability(WorkRangeApps.RemoteTitle, 1, 3);
        AddRow(page, abilities);
        var lblAbility = AddRow(page, Note(string.Empty));
        var btnApps = PageButton("アプリごとに決める…", 160);
        var btnSites = PageButton("見てよいサイト…", 160);
        btnApps.Enabled = appsNotReady == null;
        AddRow(page, ButtonRow(btnApps, btnSites));

        var sentence = AddRow(page, new TableLayoutPanel
        {
            AutoSize = true, ColumnCount = 2, BackColor = Color.White, CellBorderStyle = TableLayoutPanelCellBorderStyle.None, Padding = new Padding(10, 8, 10, 6),
            MinimumSize = new Size(780, 0), MaximumSize = new Size(780, 0), Margin = new Padding(0, 6, 0, 8)
        });
        sentence.Paint += (_, e) => ControlPaint.DrawBorder(e.Graphics, sentence.ClientRectangle, Color.Silver, ButtonBorderStyle.Solid);

        var btnSave = PageButton("保存", 110);
        var btnTest = PageButton(RangeTestPurpose, 200);
        var lblState = new Label { AutoSize = true, MaximumSize = new Size(470, 0), Margin = new Padding(4, 0, 0, 0) };
        var bottom = ButtonRow(btnSave, btnTest, lblState);
        bottom.Margin = new Padding(0, 8, 0, 0);
        outer.Controls.Add(bottom, 0, 1);

        // ----- 動き -----
        bool filling = false;
        WorkRangePlan.Item? Selected() => list.SelectedItems.Count == 1 ? (WorkRangePlan.Item)list.SelectedItems[0].Tag! : null;

        void UpdateButtons()
        {
            var item = Selected();
            bool can = item is { Reason: null, IsApp: false };
            foreach (var b in levelButtons) b.Enabled = can && item!.Level != (Level)b.Tag!;
            btnReset.Text = item?.Added == true ? "外す" : "元に戻す";
            // ネットワークの場所は扱いを決められないが、足したものを外す・広げたものを戻すことはできる。
            btnReset.Enabled = (can || item?.Reason == PcLayout.ReasonNetwork) && (item!.Added || item.Changed);
        }

        void Fill()
        {
            filling = true;
            string? keep = Selected()?.Path;
            var plan = Plan(range);
            foreach (var r in radios) r.Checked = (Strength)r.Tag! == range.Strength;
            list.BeginUpdate();
            list.Items.Clear();
            foreach (var item in plan.Items())
            {
                var row = new ListViewItem(item.Name ?? layout.DisplayName(item.Path)) { Tag = item, UseItemStyleForSubItems = false };
                // 変えられない場所でも、使えるものはグレーの「使える」と出す（「―」では使えないように見える。2026-12-27利用者の案）。
                // アプリの場所も変えられないため、同じグレーにする。
                bool asBefore = PcLayout.StaysAsBefore(item.Reason);
                bool fixedApp = item is { Reason: null, IsApp: true };
                row.SubItems.Add(asBefore ? WorkRangePlan.Word(Level.None) : item.Reason != null ? "―" : WorkRangePlan.Word(item.Level),
                    item.Reason != null || fixedApp ? UndecidedColor : LevelColor(item.Level),
                    list.BackColor, new Font(Font, FontStyle.Bold));
                row.SubItems.Add(item is { Name: not null, Reason: null or PcLayout.ReasonShared } ? item.From : item.Reason != null ? $"※{item.Reason}　{item.From}"
                    : fixedApp && plan.Recorded.Any(r => PcLayout.Same(r.Folder, item.Path)) ? $"※許可したアプリの場所のため変えられません　{item.From}" : item.From);
                if (item.Reason != null && !asBefore) row.ForeColor = UndecidedColor;
                if (item.Path == keep) row.Selected = true;
                list.Items.Add(row);
            }
            list.EndUpdate();
            FillSummary(sentence, plan.Summarize());
            FillAbilities(plan);

            var conflicts = plan.Conflicts();
            var denied = RecordConsistency.DeniedButRecorded(range, record);
            var newDrives = plan.NewDrives();
            var lines = new List<string>();
            if (dropped)
                lines.Add("ほかの画面で設定を保存したため、今の設定を出しなおしました。ここで保存していなかった変更は取り消しました。");
            if (review)
            {
                var auto = plan.AutoPlaces();
                string added = string.Join("、", auto.Except(policy.RangeAutoPlaces, StringComparer.OrdinalIgnoreCase));
                string gone = string.Join("、", policy.RangeAutoPlaces.Except(auto, StringComparer.OrdinalIgnoreCase));
                lines.Add("画面を記録しなおしたので、合わせなおしました（決めた扱いは残っています）。\n" +
                          (added.Length + gone.Length == 0 ? "使う場所とサイトは変わっていません。"
                              : string.Join("　／　", new[] { added.Length > 0 ? "足した所：" + added : "", gone.Length > 0 ? "なくなった所：" + gone : "" }.Where(s => s.Length > 0))) +
                          (conflicts.Count + denied.Count == 0 ? "\n直すことがなければ、「保存」だけを押してください。" : ""));
            }
            if (conflicts.Count + denied.Count > 0)
                lines.Add(ConflictText(conflicts, denied) + "\n「記録に合わせる」を押すと、ぶつかっている決まりだけを外します。");
            if (newDrives.Count > 0)
                lines.Add("新しいドライブが増えています。保存すると守りに入ります：" + string.Join("、", newDrives.Select(layout.DisplayName)));
            if (record == null)
                lines.Add("画面の記録がまだありません。先に「画面の記録」で記録すると、仕事で使う場所が自動で入ります。");
            notice.Text = string.Join("\n\n", lines);
            notice.Visible = lines.Count > 0;
            btnFit.Visible = conflicts.Count + denied.Count > 0;

            bool changed = policy.RangeSavedAt == null || range.ToJson() != policy.Range.ToJson() || _appChoice.Count > 0 || newDrives.Count > 0 || review;
            btnSave.Enabled = changed && conflicts.Count + denied.Count == 0;
            Guide(btnSave, btnSave.Enabled);
            btnTest.Enabled = !changed && !policy.StartupFixed && CanTestRange(policy) && apps.Test?.Entries.Count > 0;
            lblState.Text = policy.RangeSavedAt == null ? "まだ保存していません。保存するまで、守りは効きません。"
                : review && range.ToJson() == policy.Range.ToJson() && _appChoice.Count == 0 ? "記録しなおしたあとに、まだ保存していません。"
                : changed ? "変更があります。「保存」を押すと決まります。"
                : $"保存済み（{policy.RangeSavedAt:yyyy/MM/dd HH:mm}）。" + (policy.StartupFixed ? "固定中のため、もう効いています。"
                    : !CanTestRange(policy) ? "次は左の「起動の固定」へ進んでください。"
                    : apps.Test?.Entries.Count > 0 ? "固定する前に試すときは「範囲を効かせて起動テスト」、試さないときは左の「起動の固定」へ進んでください。"
                    : "試すときは、先に「画面の記録」で「起動テスト」を済ませてください。試さないときは、左の「起動の固定」へ進んでください。");
            UpdateButtons();
            filling = false;
        }

        void FillAbilities(WorkRangePlan plan)
        {
            var rows = apps.Rows(_appChoice, range);
            foreach (var (title, cell) in bundles)
            {
                var mine = rows.Where(r => r.Title == title && r.CanChange).ToList();
                int on = mine.Count(r => r.Usable);
                bool locked = mine.Any(r => r.Locked && r.Usable);
                cell.Box.CheckState = on == 0 ? CheckState.Unchecked : on == mine.Count ? CheckState.Checked : CheckState.Indeterminate;
                cell.Box.Image = locked ? lockImage : null;
                cell.Box.Enabled = appsNotReady == null && mine.Count > 0;
                var names = mine.Where(r => r.Usable).Select(r => r.Name).Distinct().ToList();
                cell.Text.Text = mine.Count == 0 ? "（ありません）" : on == 0 ? $"0 / {mine.Count}" : names.Count <= 2 ? string.Join("、", names) : $"{names.Count} つのアプリ";
            }
            others.Box.Checked = range.CanSeeOtherSites;
            int sites = plan.AllowedSites().Count;
            others.Text.Text = range.CanSeeOtherSites ? "" : $"見てよいサイト {sites} か所だけ";
            btnSites.Text = $"見てよいサイト（{sites}）…";
            download.Box.Checked = range.CanDownload;
            usb.Box.Checked = range.CanUseUsb;
            usb.Text.Text = range.CanUseUsb ? "" : "PCの再起動のあとに効く";
            remote.Box.Enabled = WorkRangeApps.HasRemote;
            var remoteRow = rows.FirstOrDefault(r => r.Title == WorkRangeApps.RemoteTitle);
            remote.Box.Checked = remoteRow?.Usable == true;
            remote.Box.Image = remoteRow?.Locked == true ? lockImage : null;
            remote.Text.Text = WorkRangeApps.HasRemote ? "" : "このPCには入っていません";
            var notes = new List<string>();
            if ((!range.CanSeeOtherSites || !range.CanDownload) && WorkRangeApps.OtherBrowsers(rows) is { Count: > 0 } browsers)
                notes.Add($"※サイトとダウンロードの決まりは、{string.Join("・", browsers)} には効きません（効くのは Chrome と Edge です）。");
            if (WorkRangeApps.OtherRemotes(rows) is { Count: > 0 } remotes && remoteRow?.Usable != true)
                notes.Add($"※遠隔操作のアプリ {string.Join("・", remotes)} は許可してあるため、使えます。止めるときは「アプリごとに決める」で変えてください。");
            lblAbility.Text = string.Join("\n", notes);
            lblAbility.Visible = notes.Count > 0;
        }

        // アプリの扱いを1つ変える。できなければ理由の文を返す。
        string? ChangeApp(string key, bool usable)
        {
            var next = range.Copy();
            string? why = apps.Change(_appChoice, next, key, usable);
            ExecutionLogger.Info($"WorkRange: アプリ {(usable ? "使える" : "使えない")} key={key} {(why == null ? "変えた" : "拒んだ：" + why.Replace("\n", " "))}");
            if (why != null) return why;
            range = _rangeDraft = next;
            Fill();
            return null;
        }

        foreach (var (title, cell) in bundles)
            cell.Box.Click += (_, _) =>
            {
                var mine = apps.Rows(_appChoice, range).Where(r => r.Title == title && r.CanChange).ToList();
                var free = mine.Where(r => r.Usable && !r.Locked).ToList();
                if (free.Count == 0 && mine.FirstOrDefault(r => r.Usable && r.Locked) is { } used)
                {
                    MessageBox.Show(this, $"「{title}」は外せません。画面の記録と合わなくなります。\n\n{used.Name} は、{used.From}で使っています。\n\n" +
                        "止めるときは、この画面を閉じてから記録しなおしてください。\nほかのアプリを足すときは、「アプリごとに決める」を押してください。",
                        Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                // 使えるものがあれば外す（記録した画面のアプリは残す）。1つもなければ、まとめて使えるようにする。
                foreach (var row in free.Count > 0 ? free : mine)
                    if (ChangeApp(row.Key, free.Count == 0) is { } why)
                        MessageBox.Show(this, why, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            };
        others.Box.Click += (_, _) => Try(r => r.CanSeeOtherSites = !r.CanSeeOtherSites, "記録した画面にないサイトを見る", this);
        download.Box.Click += (_, _) => Try(r => r.CanDownload = !r.CanDownload, "ファイルをダウンロードする", this);
        usb.Box.Click += (_, _) => Try(r => r.CanUseUsb = !r.CanUseUsb, "USBメモリーなどを使う", this);
        remote.Box.Click += (_, _) =>
        {
            if (ChangeApp(AppCatalog.RemoteDesktop, !remote.Box.Checked) is { } why)
                MessageBox.Show(this, why, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        btnApps.Click += (_, _) =>
        {
            using var form = AppDecideForm(() => apps.Rows(_appChoice, range), ChangeApp, apps.Test?.Entries.Count > 0);
            form.ShowDialog(this);
        };
        btnSites.Click += (_, _) =>
        {
            using var form = SitesForm(Plan(range).Sites, () => range.AddedSites, (host, add) => Try(r =>
            {
                r.AddedSites.RemoveAll(h => h.Equals(host, StringComparison.OrdinalIgnoreCase));
                if (add) r.AddedSites.Add(host);
            }, (add ? "サイトを足す " : "サイトを外す ") + host, this), !range.CanSeeOtherSites);
            form.ShowDialog(this);
        };
        btnTest.Click += async (_, _) => await RunRangeTestAsync();

        // 変えてみて、記録した画面が開けなくなるなら拒む。
        bool Try(Action<WorkRange> change, string what, IWin32Window owner)
        {
            var next = range.Copy();
            change(next);
            var before = Plan(range).Conflicts();
            var blocked = Plan(next).Conflicts().Where(c => !before.Contains(c)).ToList();
            if (blocked.Count > 0)
            {
                ExecutionLogger.Info($"WorkRange: 記録と合わないため拒んだ what={what} [{string.Join(", ", blocked.Select(b => b.Folder + "=" + b.Name))}]");
                MessageBox.Show(owner, $"{what}にできません。画面の記録と合わなくなります。\n\n" +
                    string.Join("\n", blocked.Take(5).Select(b => $"{b.Folder} は、記録した画面の「{b.Name}」（{b.App}）で使っています。")) +
                    "\n\n止めるときは、この画面を閉じてから記録しなおしてください。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            ExecutionLogger.Info($"WorkRange: 変えた what={what}");
            range = _rangeDraft = next;
            Fill();
            return true;
        }

        static void Set(WorkRange r, string path, Level level)
        {
            r.Places.RemoveAll(p => PcLayout.Same(p.Path, path));
            r.Places.Add(new RangePlace { Path = path, Level = level });
        }

        foreach (var radio in radios)
            radio.CheckedChanged += (_, _) =>
            {
                if (filling || !radio.Checked) return;
                var value = (Strength)radio.Tag!;
                if (!Try(r => r.Strength = value, $"「{radio.Title}」", this)) Fill();
            };
        list.SelectedIndexChanged += (_, _) => { if (!filling) UpdateButtons(); };
        foreach (var b in levelButtons)
            b.Click += (_, _) =>
            {
                if (Selected() is not { } item) return;
                var level = (Level)b.Tag!;
                // 記録した場所を「使える」にするのは、変更をやめるのと同じ。
                if (level == Level.None && !item.Added && item.Changed &&
                    WouldBe(r => r.Places.RemoveAll(p => PcLayout.Same(p.Path, item.Path)), item.Path) == Level.None)
                    Try(r => r.Places.RemoveAll(p => PcLayout.Same(p.Path, item.Path)), "「使える」", this);
                else
                    Try(r => Set(r, item.Path, level), $"「{WorkRangePlan.Word(level)}」", this);
            };
        Level WouldBe(Action<WorkRange> change, string path)
        {
            var next = range.Copy();
            change(next);
            return ProhibitionJudge.ForPlace(path, Plan(next).Rows());
        }
        btnReset.Click += (_, _) =>
        {
            if (Selected() is { } item)
                Try(r => r.Places.RemoveAll(p => PcLayout.Same(p.Path, item.Path)), btnReset.Text, this);
        };
        btnFit.Click += (_, _) =>
        {
            var conflicts = Plan(range).Conflicts();
            Try(r => FitToRecord(r, conflicts, record), "記録に合わせる", this);
        };
        void SelectPlace(string path)
        {
            foreach (ListViewItem row in list.Items)
                if (row.Tag is WorkRangePlan.Item i && PcLayout.Same(i.Path, path)) { row.Selected = true; row.EnsureVisible(); }
        }
        btnAdd.Click += (_, _) =>
        {
            using var dialog = new FolderBrowserDialog { Description = "扱いを決めるフォルダーを選んでください", UseDescriptionForTitle = true, ShowNewFolderButton = false };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            string path = FolderAcl.FinalPath(dialog.SelectedPath) ?? dialog.SelectedPath;
            var plan = Plan(range);
            string? reason = plan.RefuseReason(path);
            bool network = reason == PcLayout.ReasonNetwork;
            if (network)
            {
                // 扱いは貸している側で決まるが、使う場所として足せる（2026-12-28利用者合意）。
                path = PcLayout.NetworkPath(dialog.SelectedPath);
                if (plan.NetworkItemOver(path) is { } over)
                {
                    ExecutionLogger.Info($"WorkRange: 場所を足す 選んだ場所={dialog.SelectedPath} すでに使える場所={over.Path}");
                    SelectPlace(over.Path);
                    MessageBox.Show(this, $"この場所は、足さなくてもすでに使えます。\n{path}\n\n" +
                        $"一覧の次の場所に入っています。\n{over.Path}", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    list.Focus();
                    return;
                }
                reason = null;
            }
            if (reason == null && plan.IsAppPlace(path))
                reason = "許可したアプリの場所のため、いつも使えます";
            ExecutionLogger.Info($"WorkRange: 場所を足す 選んだ場所={dialog.SelectedPath} path={path} ネットワーク={network} 断った理由={reason ?? "なし"}");
            if (reason != null)
            {
                MessageBox.Show(this, $"この場所は選べません。\n{path}\n\n{reason}。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // 足したばかりの場所は「使える」。下のボタンで変える。
            if (!range.Places.Any(p => PcLayout.Same(p.Path, path)) && Try(r => Set(r, path, Level.None), "場所を足す", this))
                SelectPlace(path);
            list.Focus();
        };
        btnPc.Click += (_, _) =>
        {
            using var form = new PcRangeForm(() => (Plan(range), range), (change, what, owner) => Try(change, what, owner)) { Font = Font };
            form.ShowDialog(this);
        };
        btnSave.Click += async (_, _) =>
        {
            btnSave.Enabled = false;
            _nav.Enabled = false;
            UseWaitCursor = true;
            bool saved = false;
            try { saved = await SaveWorkRangeAsync(range, Plan(range), apps); }
            finally
            {
                UseWaitCursor = false;
                _nav.Enabled = true;
                if (saved) RefreshPage(); else Fill();
            }
        };
        Fill();
        return outer;
    }

    /// <summary>「固定すると、こうなります」の3行（docs/企画_試して直す 画面 08）。</summary>
    private void FillSummary(TableLayoutPanel box, WorkRangePlan.Summary summary)
    {
        box.SuspendLayout();
        var old = box.Controls.Cast<Control>().ToList();
        box.Controls.Clear();
        foreach (var c in old) c.Dispose();
        box.RowStyles.Clear();
        box.ColumnStyles.Clear();
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        box.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        int row = 0;
        void Wide(string text, Color color, FontStyle style, float size = 9F)
        {
            var label = new Label { Text = text, AutoSize = true, MaximumSize = new Size(750, 0), UseMnemonic = false, ForeColor = color, Font = new Font("Meiryo UI", size, style), Margin = new Padding(0, 0, 0, 6) };
            box.Controls.Add(label, 0, row++);
            box.SetColumnSpan(label, 2);
        }
        Wide("固定すると、こうなります", SystemColors.ControlText, FontStyle.Bold, 9.75F);
        foreach (var (word, items, color) in new[] { ("使える", summary.Usable, UsableColor), ("見るだけ", summary.ReadOnly, ReadOnlyColor), ("使えない", summary.Forbidden, ForbidColor) })
        {
            if (items.Count == 0) continue;
            box.Controls.Add(new Label { Text = word, AutoSize = true, ForeColor = color, Font = new Font("Meiryo UI", 9F, FontStyle.Bold), Margin = new Padding(6, 0, 0, 6) }, 0, row);
            box.Controls.Add(new Label { Text = string.Join("、", items), AutoSize = true, MaximumSize = new Size(650, 0), UseMnemonic = false, Margin = new Padding(0, 0, 0, 6) }, 1, row++);
        }
        if (summary.Note.Length > 0) Wide(summary.Note, UndecidedColor, FontStyle.Regular);
        box.RowCount = row;
        box.ResumeLayout(true);
    }

    private async Task<bool> SaveWorkRangeAsync(WorkRange range, WorkRangePlan plan, WorkRangeApps rangeApps)
    {
        if (_isBusy || StopWhileRestoring()) return false;
        // 保存できるのは、固定する予定のアカウントだけ（ほかのアカウントで計算すると、場所が違ってしまうため）。
        string? designated = DesignatedAccount.Read();
        if (!string.Equals(designated, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, designated == null
                    ? "固定する予定のアカウントが指定されていません。\n管理者のアカウントで DesktopCTL のインストーラーを実行し、固定する予定のアカウントを指定してください。"
                    : $"仕事の範囲を保存できるのは、インストール時に指定した {designated} だけです。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        // 読みなおしてから、範囲の項目だけを差しかえる。
        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        string appText = string.Empty;
        if (_appChoice.Count > 0)
        {
            var apps = rangeApps.Apps(_appChoice);
            var added = apps.Where(a => a.Allowed && _appChoice.ContainsKey(a.Key)).ToList();
            var removed = apps.Where(a => !a.Allowed && _appChoice.ContainsKey(a.Key)).Select(a => a.Name).Distinct().ToList();
            // 新しく使えるようにしたアプリは、アプリの許可と同じく、一緒に通すものを確かめてから保存する。
            if (added.Count > 0 && !RunRelatedCheck(apps, added, policy, rangeApps.Test))
                return false;
            if (added.Count > 0) policy.AppsTriedAt = DateTime.Now;
            policy.Apps = apps;
            policy.AppsSavedAt = DateTime.Now;
            appText = (added.Count > 0 ? "\n＋ 使えるようになるアプリ：" + string.Join("、", added.Select(a => a.Name).Distinct()) : "") +
                      (removed.Count > 0 ? "\n－ 使えなくなるアプリ：" + string.Join("、", removed) : "");
        }
        if (MessageBox.Show(this, "仕事の範囲を保存します。\n\n" + plan.Sentence() + appText +
                (policy.StartupFixed ? "\n\n固定中のため、すぐに効きます（ファイルが多いと時間がかかります）。" : "\n\n効くのは「固定する」を押したときからです。") + "\n\n保存しますか？",
                Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            return false;
        _isBusy = true;
        using var notice = policy.StartupFixed ? new WorkingNotice("仕事の範囲を保存しています") : null;
        try
        {
            policy.Range = range.Copy();
            policy.Range.KnownDrives = plan.DataDrives.ToList();
            policy.RangeSavedAt = DateTime.Now;
            policy.RangeAutoPlaces = plan.AutoPlaces();
            policy.RangeOnly = true;
            policy.Before = null;
            notice?.Show();
            if (policy.StartupFixed) ExplorerRestarter.Stage = RangeStage;
            if (!await SavePolicyCoreAsync(policy, "仕事の範囲"))
                return false;
        }
        finally
        {
            ExplorerRestarter.Stage = null;
            _isBusy = false;
        }
        _rangeDraft = null;
        _appChoice.Clear();
        notice?.Hide();
        var saved = AdminPolicy.Load();
        MessageBox.Show(this, ("保存しました。\n\n" + (saved?.StartupFixed == true
                ? WorkRangeFixer.Describe(saved) + (AppLockerRestriction.IsOrdinary(saved) ? "" : "\n\n" + AppLockerRestriction.Describe(saved))
                : "固定する前に試すときは「範囲を効かせて起動テスト」、試さないときは「起動の固定」へ進んでください。")).TrimEnd(),
            Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return true;
    }

    private const string RangeStage = "仕事の範囲を効かせています（ファイルが多いと、数分かかることがあります）";

    /// <summary>エクスプローラーが戻ったあとに、範囲だけを効かせる（SavePolicyAsync の続き）。</summary>
    private async Task ApplyRangeAsync(string purpose)
    {
        var policy = AdminPolicy.Load();
        if (policy == null) return;
        ExplorerRestarter.Stage = RangeStage;
        try
        {
            policy.RangeOnly = true;
            bool ok = await SavePolicyCoreAsync(policy, purpose + "（仕事の範囲）");
            ExecutionLogger.Info($"{purpose}: 仕事の範囲を効かせた ok={ok}");
        }
        finally
        {
            ExplorerRestarter.Stage = null;
        }
    }

    /// <summary>新しく使えるようにしたアプリの関連チェック（アプリの許可の画面と同じもの）。やめたら false。</summary>
    private bool RunRelatedCheck(List<AdminPolicy.AllowedApp> apps, List<AdminPolicy.AllowedApp> added, AdminPolicy policy, LaunchTestRecord? test)
    {
        if (test is not { Entries.Count: > 0 })
        {
            MessageBox.Show(this, "新しく使えるようにするアプリがあります。\n先に、左の「画面の記録」で「起動テスト」を済ませてから、もう一度保存してください。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return false;
        }
        foreach (var app in added.Where(a => a.ScannedAt == null && a.Key.Contains('\\')))
            AppComposition.Rescan(app);
        var record = LoadRecord();
        using var form = new AppTrialForm(apps, policy, AccountRole.CurrentAccountName, test, record?.UpdatedAt, AppPermissionPanel.LaunchedKeys(record, test));
        form.ShowDialog(this);
        if (!form.Finished) return false;
        foreach (var (key, path, source) in form.Accepted)
            if (apps.FirstOrDefault(a => a.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is { } app &&
                !app.Components.Any(c => AppComposition.SamePath(c.Path, path)))
                app.Components.Add(new AdminPolicy.AppComponent { Path = path, Kind = AppComposition.KindFile, Source = source, AddedAt = DateTime.Now });
        ExecutionLogger.Info($"WorkRange: 関連チェック済み 新しく使える=[{string.Join(", ", added.Select(a => a.Name))}] 確かめていない=[{string.Join(", ", form.Unconfirmed)}]");
        return true;
    }

    // ===== 記録との食い違い（仕事の範囲・記録しなおし・起動の固定が同じものを使う） =====

    private static string ConflictText(List<WorkRangePlan.RecordedPlace> places, List<RecordConsistency.RecordedApp> apps) =>
        "画面の記録と合いません。次のものを止めるように決めてあるため、記録した画面が開きません。\n" +
        string.Join("\n", places.Select(c => $"・{c.Folder} は「開けない」（{c.Name}）").Distinct()
            .Concat(apps.Select(a => $"・{a.Name} は「使えない」（{string.Join("、", a.Screens)}）")));

    private static void FitToRecord(WorkRange range, List<WorkRangePlan.RecordedPlace> places, Profile? record)
    {
        WorkRangePlan.FitToRecord(range, places);
        foreach (var app in RecordConsistency.DeniedButRecorded(range, record))
            range.DeniedApps.RemoveAll(d => RecordConsistency.SameApp(d, app.Key));
    }

    /// <summary>今の記録とぶつかっているものの文。なければ null。</summary>
    internal static string? DescribeRangeConflicts(AdminPolicy? policy, Profile? record)
    {
        if (policy?.RangeSavedAt == null) return null;
        var places = WorkRangePlan.Create(policy, record, policy.Range).Conflicts();
        var apps = RecordConsistency.DeniedButRecorded(policy.Range, record);
        return places.Count + apps.Count == 0 ? null : ConflictText(places, apps);
    }

    /// <summary>「記録に合わせる」：ぶつかっている決まりだけを外して保存する（ほかの画面から押したとき）。</summary>
    private async Task<bool> FitRangeToRecordAsync()
    {
        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        if (policy == null || record == null) return false;
        var plan = WorkRangePlan.Create(policy, record, policy.Range);
        FitToRecord(policy.Range, plan.Conflicts(), record);
        policy.RangeSavedAt = DateTime.Now;
        policy.RangeAutoPlaces = plan.AutoPlaces();
        policy.RangeOnly = true;
        policy.Before = null;
        if (!await SavePolicyCoreAsync(policy, "記録に合わせる")) return false;
        _rangeDraft = null;
        return true;
    }

    /// <summary>「なし・弱い・中・強い」の1つ。1行目を太字にするため、文字は自分で描く。</summary>
    private sealed class StrengthButton : RadioButton
    {
        public string Title { get; }
        private readonly string _text;
        private readonly Color _selected;

        public StrengthButton(string title, string text, Color selected)
        {
            Title = title;
            _text = text;
            _selected = selected;
            Appearance = Appearance.Button;
            AccessibleName = $"フォルダーの守り {title}";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            var box = new Rectangle(0, 0, Width - 1, Height - 1);
            using (var back = new SolidBrush(Checked ? _selected : Color.White)) g.FillRectangle(back, box);
            using (var pen = new Pen(Checked ? _selected : Color.Gray)) g.DrawRectangle(pen, box);
            var color = Checked ? Color.White : SystemColors.ControlText;
            using var bold = new Font(Font.FontFamily, Font.Size + 1.5F, FontStyle.Bold);
            int pad = Font.Height / 2, top = pad / 2 + 1;
            TextRenderer.DrawText(g, Title, bold, new Point(pad, top), color);
            TextRenderer.DrawText(g, _text, Font, new Rectangle(pad, top + bold.Height + 1, Width - pad - 2, Height - top - bold.Height), color, TextFormatFlags.WordBreak);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(box, -3, -3));
        }
    }

    /// <summary>サブ画面「このPCではどうなるか」。強さごとの違いを並べ、行ごとに扱いを変えられる。</summary>
    private sealed class PcRangeForm : Form
    {
        public PcRangeForm(Func<(WorkRangePlan Plan, WorkRange Range)> now, Func<Action<WorkRange>, string, IWin32Window, bool> change)
        {
            Text = "このPCではどうなるか";
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(980, 560);
            MinimumSize = new Size(760, 420);
            MinimizeBox = false;
            ShowInTaskbar = false;
            var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(16) };
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.Controls.Add(Note("強さによる違いです。色の付いた列が、今選んでいる強さです。", gray: false), 0, 0);
            var list = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 8) };
            list.Columns.Add("場所", 210);
            list.Columns.Add("アプリが見分けたこと", 220);
            foreach (var name in new[] { "弱い", "中", "強い" }) list.Columns.Add(name, 165);
            page.Controls.Add(list, 0, 1);
            var buttons = new[] { Level.None, Level.ReadOnly, Level.Forbid }
                .Select(l => { var b = PageButton(WorkRangePlan.Word(l), 90); b.Tag = l; return b; }).ToArray();
            var btnReset = PageButton("元に戻す", 100);
            var btnClose = PageButton("閉じる", 100);
            btnClose.DialogResult = DialogResult.OK;
            CancelButton = btnClose;
            page.Controls.Add(ButtonRow(buttons.Cast<Control>().Prepend(new Label { Text = "変えたい所だけ選んで", AutoSize = true, Margin = new Padding(0, 8, 8, 0) })
                .Append(btnReset).Append(btnClose).ToArray()), 0, 2);
            Controls.Add(page);

            WorkRangePlan.PcRow? Selected() => list.SelectedItems.Count == 1 ? (WorkRangePlan.PcRow)list.SelectedItems[0].Tag! : null;
            void UpdateButtons()
            {
                var row = Selected();
                bool can = row is { Paths.Count: > 0 };
                foreach (var b in buttons) b.Enabled = can && (!row!.IsWindowsDrive || (Level)b.Tag! == Level.None);
                btnReset.Enabled = can;
            }
            void Fill()
            {
                int keep = list.SelectedIndices.Count == 1 ? list.SelectedIndices[0] : -1;
                var (plan, range) = now();
                list.BeginUpdate();
                list.Items.Clear();
                foreach (var row in plan.PcRows())
                {
                    var item = new ListViewItem(row.Name) { Tag = row, UseItemStyleForSubItems = false };
                    item.SubItems.Add(row.Found).ForeColor = UndecidedColor;
                    foreach (var s in new[] { Strength.Weak, Strength.Medium, Strength.Strong })
                    {
                        var (text, level) = row.Show(s);
                        item.SubItems.Add(text, LevelColor(level), s == range.Strength ? ColorTranslator.FromHtml("#E3EEEA") : list.BackColor, Font);
                    }
                    list.Items.Add(item);
                }
                if (keep >= 0 && keep < list.Items.Count) list.Items[keep].Selected = true;
                list.EndUpdate();
                UpdateButtons();
            }
            void Change(Level? level)
            {
                if (Selected() is not { } row) return;
                string what = level == null ? "元に戻す" : $"「{WorkRangePlan.Word(level.Value)}」";
                if (change(r =>
                    {
                        foreach (var path in row.Paths)
                        {
                            r.Places.RemoveAll(p => PcLayout.Same(p.Path, path));
                            r.OpenWindowsDrives.RemoveAll(p => PcLayout.Same(p, path));
                            if (level == null) continue;
                            if (row.IsWindowsDrive) r.OpenWindowsDrives.Add(path);
                            else r.Places.Add(new RangePlace { Path = path, Level = level.Value });
                        }
                    }, what, this))
                    Fill();
            }
            list.SelectedIndexChanged += (_, _) => UpdateButtons();
            foreach (var b in buttons) b.Click += (_, _) => Change((Level)b.Tag!);
            btnReset.Click += (_, _) => Change(null);
            Load += (_, _) => Fill();
        }
    }
}
