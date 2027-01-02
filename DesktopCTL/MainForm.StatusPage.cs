using System.Text;

namespace DesktopCTL;

/// <summary>
/// 管理者のアカウントで開いたときの画面「設定状況」（2026-12-21利用者合意。v1.24）。見るだけで、何も変えない。
/// 変わったこと・直したこと・固定した画面・使えるアプリ・使えないアプリ・実際に止まったものを、1人分ずつ見せ、まとめて文章でコピーできる。
/// 設定と画面の記録はアカウントごとにあり、選んだ人の分を出す（2027-01-01利用者の依頼）。
/// </summary>
public partial class MainForm
{
    private Control BuildStatusPage()
    {
        var page = NewPage("設定状況");
        // 設定と記録は、見ているアカウントの分を読む。
        var active = AdminPolicy.LoadActive();
        string? fixedAccount = active?.StartupFixed == true ? active.ManagedAccount : null;
        string? account = AddAccountPicker(page, active?.SettingsOf ?? DesignatedAccount.Read(), fixedAccount, out _);
        var policy = account == null ? null : AdminPolicy.LoadFor(account);
        var record = account == null ? null : LoadRecord(account);
        // ほかの人で固定していても、このアカウントには効いていない。
        bool isFixed = fixedAccount != null && string.Equals(fixedAccount, account, StringComparison.OrdinalIgnoreCase);
        if (policy != null && !isFixed)
            policy.StartupFixed = false;

        var summary = new List<string>
        {
            "起動の固定：" + (isFixed ? "固定中" : "解除中（今は制限がかかっていません。「使える・使えない」は、固定したときのものです）" +
                (fixedAccount != null ? $"　※固定しているのは {fixedAccount}" : string.Empty)),
            "Windowsの制限：" + (isFixed ? AppLockerRestriction.ModeLabel(policy) : "制限なし"),
            "アプリの許可：" + (policy == null || policy.Apps.Count == 0
                ? "まだ保存していません（利用者のアカウントで「管理者指定起動」し、「アプリの許可」で保存してください）"
                : policy.AppsSavedAt is { } at ? $"{at:yyyy/MM/dd HH:mm:ss} に保存" : "保存済み")
        };
        if (record != null && policy?.AppsSavedAt is { } savedAt && record.UpdatedAt > savedAt)
            summary.Add("※アプリの許可を保存したあとに画面を記録しなおしています。アプリの許可を確かめて保存しなおしてください。");
        summary.Add("仕事の範囲：" + (policy?.RangeSavedAt == null ? "決めていません（今までどおり）"
            : !policy.HasRange ? "止めているものはありません"
            : $"{policy.RangeSavedAt:yyyy/MM/dd HH:mm:ss} に保存" + (policy.IsRangeActive ? "" : "（固定したときに効きます）") + "\n" + policy.RangeSentence));
        if (policy?.RangeTrial == true)
            summary.Add("※試しの範囲が残っています。DesktopCTL を開きなおすと外せます。");
        foreach (var warning in (isFixed ? policy?.Restriction?.Warnings : null) ?? new List<string>())
            summary.Add("※" + warning);
        // 動きの控えは画面に出さず、結果だけを見せる（2026-12-29利用者の決定）。
        var support = account == null ? new List<SupportLog.Entry>() : SupportLog.Read(account);
        if (support.FirstOrDefault(e => e.Kind == SupportLog.KindStart) is { } start)
            summary.Add($"最後のPCの起動：{start.At:yyyy/MM/dd HH:mm}　" + (!start.Finished ? "画面を開く処理が最後まで終わりませんでした"
                : start.Screens == 0 && start.Finished ? "記録どおり、何も開いていません" : start.Unopened.Count == 0 ? $"記録した画面はすべて開きました（{start.Screens} 件）"
                : $"{start.Screens} 件のうち {start.Unopened.Count} 件が開きませんでした（{string.Join("、", start.Unopened.Distinct())}）"));
        AddRow(page, Note(string.Join("\n", summary), gray: false));

        var judged = (policy?.Apps ?? new List<AdminPolicy.AllowedApp>())
            .Select(a => (App: a, Result: AppCatalog.Judge(policy!, a), Category: AppCatalog.CategoryOf(a.Key)))
            .OrderBy(x => Array.IndexOf(AppCatalog.CategoryOrder, x.Category))
            .ThenBy(x => x.App.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var usable = judged.Where(x => x.Result.Usable).ToList();
        // 許可したのに使えないものは見落としやすいため、先頭に出す。
        var unusable = judged.Where(x => !x.Result.Usable).OrderByDescending(x => x.App.Allowed).ToList();

        var tabs = new TabControl { Margin = new Padding(0, 0, 0, 8) };
        AddRow(page, tabs, fill: true);
        // 一覧の高さは、ほかを置いた残り。説明が長くて足りないときもつぶさず、画面全体を下へ送って見る。
        var tabStyle = page.RowStyles[page.GetRow(tabs)];
        void FitTabs()
        {
            int others = page.Controls.Cast<Control>().Where(c => c != tabs).Sum(c => c.Height + c.Margin.Vertical);
            int height = Math.Max(340, page.ClientSize.Height - others - 2);
            if (tabStyle.SizeType == SizeType.Absolute && tabStyle.Height == height) return;
            (tabStyle.SizeType, tabStyle.Height) = (SizeType.Absolute, height);
        }
        page.Layout += (_, _) => FitTabs();

        var changes = ChangeLog.Read().Where(c => string.Equals(c.Account, account, StringComparison.OrdinalIgnoreCase)).ToList();
        var trials = TrialLog.Read().Where(t => string.Equals(t.Account, account, StringComparison.OrdinalIgnoreCase)).ToList();
        var timeline = new List<TimelineRow>();
        var timelineList = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
        timelineList.Columns.Add("日時", 100);
        timelineList.Columns.Add("起きたこと", 290);
        timelineList.Columns.Add("前 → 後", 170);
        timelineList.Columns.Add("今", 190);
        var timelineTab = AddStatusTab(tabs, "変わったこと・直したこと（読み取り中）", timelineList);
        var timelineDetail = new TextBox
        {
            Dock = DockStyle.Bottom, Height = 104, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window,
            Text = "行を選ぶと、ここに詳しい内容を出します。"
        };
        timelineTab.Controls.Add(timelineDetail);
        timelineList.SelectedIndexChanged += (_, _) =>
        {
            if (timelineList.SelectedItems.Count == 1)
                timelineDetail.Text = ((TimelineRow)timelineList.SelectedItems[0].Tag!).Detail.Replace("\n", Environment.NewLine);
        };

        var screenList = EntryList();
        if (record != null)
            FillEntryList(screenList, record.Entries);
        AddStatusTab(tabs, $"固定した画面（{record?.Entries.Count ?? 0}）", screenList);

        var usableList = AppStatusList();
        FillAppStatusList(usableList, usable);
        AddStatusTab(tabs, $"使えるアプリ（{usable.Count}）", usableList);

        var unusableList = AppStatusList();
        FillAppStatusList(unusableList, unusable);
        AddStatusTab(tabs, $"使えないアプリ（{unusable.Count}）", unusableList);

        var blockedList = new ListView { View = View.Details, FullRowSelect = true };
        blockedList.Columns.Add("アプリ", 230);
        blockedList.Columns.Add("最後の日時", 130);
        blockedList.Columns.Add("回数", 50);
        blockedList.Columns.Add("結果", 130);
        blockedList.Columns.Add("今の設定では", 90);
        blockedList.Columns.Add("場所", 360);
        var blockedTab = AddStatusTab(tabs, "実際に止まったもの（読み取り中）", blockedList);

        var notices = NoticeLog.Read().Where(n => string.Equals(n.Account, account, StringComparison.OrdinalIgnoreCase)).ToList();
        AddStatusTab(tabs, $"お知らせの記録（{notices.Count}）", NoticeList(notices));

        var blocked = new BlockedAppLog.Result(new(), null);

        string BuildReport()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{Program.DisplayName} 設定状況（{DateTime.Now:yyyy/MM/dd HH:mm}）");
            sb.AppendLine($"対象のアカウント：{account ?? "未指定"}　Windows {SystemFacts.WindowsVersion()}");
            foreach (var line in summary)
                sb.AppendLine(line);
            sb.AppendLine().AppendLine($"■ 変わったこと・直したこと（{timeline.Count} 件。新しい順）");
            foreach (var t in timeline)
                sb.AppendLine($"・{t.At:yyyy/MM/dd HH:mm:ss}｜{t.What}｜{t.Change}｜{t.Now}");
            sb.AppendLine().AppendLine(record == null
                ? "■ 固定した画面：記録なし"
                : $"■ 固定した画面（{record.UpdatedAt:yyyy/MM/dd HH:mm:ss} に記録、{record.Entries.Count} 件）");
            foreach (var entry in record?.Entries ?? new List<ProfileEntry>())
            {
                string app = AppNames.Of(entry);
                sb.AppendLine($"・{app}｜{entry.CapturedWindowTitle}｜{entry.FilePath}｜{DescribeWindowState(entry.WindowState)}");
            }
            foreach (var (title, rows) in new[] { ("使えるアプリ", usable), ("使えないアプリ", unusable) })
            {
                sb.AppendLine().AppendLine($"■ {title}（{rows.Count} 件）");
                foreach (var x in rows)
                    sb.AppendLine($"・{x.App.Name}（{AppNames.ProgramOf(x.App.Key)}）｜{x.Category}｜{x.Result.Note}");
            }
            sb.AppendLine().AppendLine($"■ お知らせの記録（{notices.Count} 件）");
            foreach (var n in notices)
                sb.AppendLine($"・{n.At:yyyy/MM/dd HH:mm:ss}｜{n.Account}｜{n.Kind}｜{n.Name}｜{n.Reason.Replace("\n", " ")}｜{n.Target}");
            sb.AppendLine().AppendLine($"■ 実際に止まったもの（{blocked.Items.Count} 件。以前の設定で止まったものも含む）");
            if (blocked.Error != null)
                sb.AppendLine("※" + blocked.Error);
            foreach (var b in blocked.Items)
                sb.AppendLine($"・{b.Name}｜最後 {b.Last:yyyy/MM/dd HH:mm}｜{b.Count} 回｜{DescribeStopped(b)}｜今の設定では{DescribeNow(policy, b)}｜{b.Target}");
            return sb.ToString();
        }

        var btnCopy = PageButton("報告用にコピー", 170);
        btnCopy.Enabled = false;
        btnCopy.Click += (s, e) =>
        {
            try
            {
                Clipboard.SetText(BuildReport());
                MessageBox.Show(this, "設定状況をコピーしました。そのまま貼り付けて報告に使えます。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error("StatusPage: コピーに失敗", ex);
                MessageBox.Show(this, "コピーできませんでした。もう一度押してください。\n" + ex.Message,
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        };
        AddRow(page, ButtonRow(btnCopy));
        AddRow(page, Note("※この画面は見るだけです。使えるアプリを変えるときは、利用者のアカウントで「管理者指定起動」し、「アプリの許可」で保存してください。" +
                          "「変わったこと・直したこと」の赤い字は、まだ使えないままのもの、グレーは、あとでまた変えたものです。" +
                          "「お知らせの記録」は、固定中に利用者の画面へ出したお知らせの控えです。" +
                          "「実際に止まったもの」は Windows に残っている記録で、プロファイルを初期化する前の分は出しません。固定しなおす前の設定で止まったものは、含むことがあります。" +
                          "コピーした文章には、開いていたファイルの場所や Web ページの題名も入ります。"));

        // 記録の読み取りは時間がかかることがあるため、画面を出してから行う。
        async void LoadBlocked()
        {
            try
            {
                blocked = account == null
                    ? new BlockedAppLog.Result(new(), "対象のアカウントが未指定のため、読んでいません。")
                    : await Task.Run(() => BlockedAppLog.Read(account, policy));
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error("StatusPage: 止まった記録の読み取りに失敗", ex);
                blocked = new BlockedAppLog.Result(new(), "Windows の記録を読めませんでした（" + ex.Message + "）。");
            }
            if (page.IsDisposed)
                return;
            if (blocked.Error != null)
                blockedList.Items.Add("※" + blocked.Error);
            foreach (var b in blocked.Items)
            {
                var item = new ListViewItem(b.Name);
                item.SubItems.Add($"{b.Last:yyyy/MM/dd HH:mm}");
                item.SubItems.Add(b.Count.ToString());
                item.SubItems.Add(DescribeStopped(b));
                item.SubItems.Add(DescribeNow(policy, b));
                item.SubItems.Add(b.Target);
                blockedList.Items.Add(item);
            }
            blockedTab.Text = $"実際に止まったもの（{blocked.Items.Count}）";
            timeline.AddRange(ChangeTimeline.Build(policy, record, changes, notices, blocked.Items, trials, support));
            if (account != null)
            {
                timeline.AddRange(ChangeTimeline.FromPcState(PcState.Load(account)));
                timeline.Sort((a, b) => b.At.CompareTo(a.At));
            }
            foreach (var t in timeline)
                timelineList.Items.Add(new ListViewItem(new[] { $"{t.At:MM/dd HH:mm}", t.What, t.Change, t.Now })
                {
                    Tag = t, ForeColor = t.Need ? Color.FromArgb(0xC0, 0x40, 0x00) : t.Old ? SystemColors.GrayText : SystemColors.WindowText
                });
            timelineTab.Text = $"変わったこと・直したこと（{timeline.Count}）";
            btnCopy.Enabled = true;
        }
        LoadBlocked();
        ExecutionLogger.Info($"StatusPage: account={account} fixed={isFixed} screen={record?.Entries.Count ?? 0} usable={usable.Count} unusable={unusable.Count}");
        return page;
    }

    private static string DescribeStopped(BlockedAppLog.Item item) => item.Stopped ? "止まった" : "止まるはずだった";

    private static string DescribeNow(AdminPolicy? policy, BlockedAppLog.Item item) =>
        policy != null && (item.IsPackage
            ? AppCatalog.IsPackageUsable(policy, item.Target)
            : AppCatalog.IsPathUsable(policy, item.Target))
            ? "使える"
            : "使えない";

    private static TabPage AddStatusTab(TabControl tabs, string title, ListView list)
    {
        list.Dock = DockStyle.Fill;
        var tab = new TabPage(title);
        tab.Controls.Add(list);
        tabs.TabPages.Add(tab);
        return tab;
    }

    private static ListView AppStatusList()
    {
        var list = new ListView { View = View.Details, FullRowSelect = true };
        list.Columns.Add("アプリ", 230);
        list.Columns.Add("分け方", 190);
        list.Columns.Add("理由", 260);
        list.Columns.Add("場所", 360);
        return list;
    }

    private static void FillAppStatusList(ListView list,
        IEnumerable<(AdminPolicy.AllowedApp App, (bool Usable, string Note) Result, string Category)> rows)
    {
        foreach (var x in rows)
        {
            var item = new ListViewItem(x.App.Name);
            item.SubItems.Add(x.Category);
            item.SubItems.Add(x.Result.Note);
            item.SubItems.Add(x.App.Key);
            list.Items.Add(item);
        }
    }
}
