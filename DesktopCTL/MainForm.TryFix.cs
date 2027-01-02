using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 「試して直す」（docs/企画_試して直す。2026-12-28利用者合意）。固定したまま、試す → 結果を見る → 選んで直す → もう一度試す、を回す。解除したあとも、決めて保存することはできる（2026-12-29利用者合意）。
/// 直したものは、アプリの許可（Apps）と仕事の範囲（Range）へ書き戻し、自分だけの許可の一覧は持たない。画面ごと外しても、直した設定はそのまま効く。
/// </summary>
public partial class MainForm
{
    private const string TryFixTitle = "試して直す";
    private TrialForm? _trialForm;
    /// <summary>左のメニューに出す、新しいお知らせの数。</summary>
    private int _newNotices;
    /// <summary>この画面を開いている間に終えた試し（止まったものがなくても、結果を見せる）。</summary>
    private DateTime? _tryJustEnded;
    /// <summary>「閉じる」を押した結果（次に DesktopCTL を開くまで出さない）。</summary>
    private DateTime? _tryClosed;

    /// <summary>次に押すボタンを薄青で示す（2026-12-27利用者の依頼）。</summary>
    internal static void Guide(Button button, bool on)
    {
        button.FlatStyle = on ? FlatStyle.Flat : FlatStyle.Standard;
        button.FlatAppearance.BorderColor = Color.FromArgb(0x00, 0x67, 0xC0);
        button.BackColor = on ? Color.FromArgb(0xCC, 0xE4, 0xF7) : SystemColors.Control;
        button.UseVisualStyleBackColor = !on;
    }

    /// <summary>「使える」などの言葉の色。</summary>
    internal static Color WordColor(string word) => word switch
    {
        "使える" or "見られる" => UsableColor,
        "見るだけ" => ReadOnlyColor,
        _ => ForbidColor
    };

    private static List<TrialRecord> TrialsHere() =>
        TrialLog.Read().Where(t => t.Account.Equals(AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>まだ決めていないお知らせ（同じ相手はまとめる）。</summary>
    private static List<FixItem> NewNotices(AdminPolicy policy, List<TrialRecord> trials)
    {
        var oldest = TrialLog.Oldest(trials);
        var items = FixItem.FromNotices(NoticeLog.Read().Where(n => n.At >= oldest && n.Account.Equals(AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase)), policy);
        FixItem.ApplyAnswers(items, trials);
        return items.Where(i => i.Decided == null).ToList();
    }

    /// <summary>お知らせに出たもののうち、「使わない」と決めてあり、今も「使える」に変えられるもの。</summary>
    private static List<FixItem> DecidedNotices(AdminPolicy policy) =>
        FixItem.FromNotices(NoticeLog.Read().Where(n => n.Account.Equals(AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase)), policy)
            .Where(i => i.Decided != null && i.Reason?.CanUse == true).ToList();

    /// <summary>PCの再起動などで途中になった試しを、そこまでの結果として仕上げる。自動では再開しない。</summary>
    private void CloseInterrupted(List<TrialRecord> trials)
    {
        foreach (var t in trials.Where(t => t.EndedAt == null && _trialForm == null))
        {
            t.EndedAt = t.LastSeenAt;
            t.Interrupted = true;
            CollectStopped(t);
            TrialLog.Put(t);
            ExecutionLogger.Irregular("試しが途中で終わっている", "「試し終わる」で終わる", $"始め={t.StartedAt:MM/dd HH:mm:ss} 最後={t.LastSeenAt:HH:mm:ss}", "そこまでを結果として残す");
        }
    }

    private static void CollectStopped(TrialRecord t)
    {
        t.Stopped = NoticeLog.Read().Where(n => n.At >= t.StartedAt && n.At <= t.EndedAt && n.Account.Equals(t.Account, StringComparison.OrdinalIgnoreCase)).OrderBy(n => n.At).ToList();
        t.Blocks = BlockedAppLog.ReadBetween(t.StartedAt, t.EndedAt!.Value).Select(b => new TrialRecord.Block { At = b.At, Target = b.Target }).ToList();
        ExecutionLogger.Info($"Trial: 止まったもの お知らせ={t.Stopped.Count} Windowsの記録={t.Blocks.Count}");
        foreach (var trouble in t.Troubles)
            ExecutionLogger.Detail(() => $"Trial: 困った {trouble.At:HH:mm:ss.fff} {trouble.Kind} の近くで止まったもの [" +
                string.Join(", ", t.Blocks.Where(b => (trouble.At - b.At).Duration() < TimeSpan.FromSeconds(60)).Select(b => $"{(b.At - trouble.At).TotalSeconds:F1}秒 {b.Target}")) + "]");
    }

    // ===== 画面 =====

    /// <summary>「試して直す」に出している内容の、もとのファイルの時刻。</summary>
    private (DateTime Notices, DateTime Policy) _tryShown;

    private static (DateTime Notices, DateTime Policy) TryFiles() =>
        (File.GetLastWriteTimeUtc(NoticeLog.FilePath), File.GetLastWriteTimeUtc(AdminPolicy.PolicyPath));

    /// <summary>お知らせの OK などで前に出たとき、開いたままの「試して直す」と左の印を、今の内容にする（2026-12-28 利用者の依頼）。</summary>
    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        if (_isAdminAccount || !CanManage || _isBusy || _trialForm != null || !CanFocus) return;
        BeginInvoke(() =>
        {
            // 質問や確認の窓を出している間（CanFocus が false）は触らない。
            if (IsDisposed || _isBusy || !CanFocus || !_content.Enabled || _tryShown == TryFiles()) return;
            if (_currentPage >= 0 && _currentPage < _pages.Count && _pages[_currentPage].Title == TryFixTitle) RefreshPage();
            else { _tryShown = TryFiles(); UpdateReviewMarks(); }
        });
    }

    private Control BuildTryFixPage()
    {
        _tryShown = TryFiles();
        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        var outer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        outer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        outer.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var page = NewPage(TryFixTitle);
        outer.Controls.Add(page, 0, 0);
        var notice = NoticeLabel();
        notice.MinimumSize = new Size(770, 0);
        notice.MaximumSize = new Size(770, 0);
        notice.Visible = true;
        var trials = TrialsHere();
        CloseInterrupted(trials);

        void Bottom(Button? left, params Button[] right)
        {
            var bar = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 1, MaximumSize = new Size(770, 0), MinimumSize = new Size(770, 0), Margin = new Padding(0, 8, 0, 0) };
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            if (left != null) bar.Controls.Add(left, 0, 0);
            var row = ButtonRow(right);
            row.Margin = new Padding(0);
            bar.Controls.Add(row, 1, 0);
            outer.Controls.Add(bar, 0, 1);
        }

        var btnStart = PageButton(TrialButton, 150);
        btnStart.Click += (_, _) => StartTrial();
        var ready = SetupProgress.AfterFixing(policy, trials)[0];
        bool isFixed = ready.State == SetupProgress.State.Done;
        // 解除したあとも、お知らせや前の結果が残っていれば、ここで決めて保存できる。試すのは固定中だけ。
        if (policy == null || !isFixed && (!SetupProgress.CanFixHere(policy) || trials.Count == 0 && NewNotices(policy, trials).Count == 0))
        {
            AddRow(page, new StepBar(0));
            notice.Text = ready.Text;
            AddRow(page, notice);
            btnStart.Enabled = false;
            Bottom(null, btnStart);
            return outer;
        }

        btnStart.Enabled = isFixed;
        Button? btnUndo = null;
        if (CanUndo(policy, record))
        {
            btnUndo = PageButton("直す前に戻す", 140);
            btnUndo.Click += async (_, _) => await UndoFixAsync();
        }

        var latest = trials.LastOrDefault(t => !t.FromNotices && t.EndedAt != null);
        var items = latest == null ? new List<FixItem>() : FixItem.FromTrial(latest, policy, record);
        FixItem.ApplyAnswers(items, trials);
        var open = items.Where(i => i.Decided == null).ToList();
        var handled = HandledList.Build(policy, record, PcLayout.Read(), trials);
        // 自動で動いただけのものしか残っていなければ、結果を開きなおさせるほどのことではない。
        if (latest != null && _tryClosed != latest.StartedAt && (open.Any(i => !i.Auto) || _tryJustEnded == latest.StartedAt))
            BuildResult(latest);
        else
            BuildTop();
        return outer;

        // ----- 結果（03・07） -----
        void BuildResult(TrialRecord trial)
        {
            int asks = open.Count(i => !i.Auto);
            var fixedBefore = trials.LastOrDefault(t => t.FixedAt < trial.StartedAt && t.Fixes.Count > 0 && !t.Undone);
            AddRow(page, new StepBar(asks > 0 ? 1 : fixedBefore != null ? 3 : 1));
            var (stopped, troubled) = Counts(trial);
            string head = $"{trial.StartedAt:MM/dd HH:mm} の試し（{trial.Minutes}分）　";
            notice.Text = (trial.Interrupted ? "この試しは、途中で終わりました（PCの再起動やサインアウトなど）。そこまでの結果です。\n" : "") +
                (asks > 0 ? head + $"直すか決めるもの {asks}件\n上から順に、1つずつ聞きます。分からないものは「あとで決める」で進めます。"
                : stopped + troubled == 0 ? head + "止まったもの 0件・困った 0件\nこの試しでは、止まったものも、困ったこともありませんでした。試していない操作のことは、まだ分かりません。"
                : head + $"止まったもの {stopped}件・困った {troubled}件\nどれも、もう決めてあります。変えるときは、下の「これまでの扱い」で行を選んで「選んだものを決めなおす」を押してください。");
            AddRow(page, notice);

            var lists = new List<ListView>();
            var btnOne = PageButton("選んだものだけ決める", 190);
            btnOne.Enabled = false;
            FixItem? Selected() => lists.SelectMany(l => l.SelectedItems.Cast<ListViewItem>()).FirstOrDefault()?.Tag as FixItem;
            void ItemList(string title, string column, List<FixItem> rows)
            {
                if (rows.Count == 0) return;
                AddRow(page, Heading(title));
                var list = TryList((column, 290), ("回数", 50), ("分かっていること", 290), ("答え", 115));
                foreach (var i in rows)
                {
                    bool quiet = i.Auto;
                    var row = new ListViewItem(i.Title) { Tag = i, UseItemStyleForSubItems = false, ForeColor = quiet ? UndecidedColor : i.Kind == FixItem.ItemKind.Used ? SystemColors.ControlText : ForbidColor };
                    if (!quiet && i.Kind != FixItem.ItemKind.Used) row.Font = new Font(Font, FontStyle.Bold);
                    row.SubItems.Add($"{i.Times.Count}回", quiet ? UndecidedColor : SystemColors.ControlText, list.BackColor, Font);
                    row.SubItems.Add(i.Known, quiet ? UndecidedColor : SystemColors.ControlText, list.BackColor, Font);
                    string answer = i.Decided ?? (quiet ? "このまま" : "まだ");
                    row.SubItems.Add(answer, answer == "まだ" ? ReadOnlyColor : UndecidedColor, list.BackColor, answer == "まだ" ? new Font(Font, FontStyle.Bold) : Font);
                    list.Items.Add(row);
                }
                FitHeight(list, 8);
                list.SelectedIndexChanged += (_, _) =>
                {
                    if (list.SelectedItems.Count > 0)
                        foreach (var other in lists.Where(l => l != list)) other.SelectedItems.Clear();
                    btnOne.Enabled = Selected() != null;
                };
                list.DoubleClick += async (_, _) => { if (Selected() is { } one) await DecideAsync(trial, new() { one }, single: true); };
                lists.Add(list);
                AddRow(page, list);
            }
            // 上には、まだ決めていないものだけを出す。決めたものは「これまでの扱い」に出る。
            ItemList("使おうとして、止まったもの", "起きたこと", open.Where(i => i.Kind != FixItem.ItemKind.Used).ToList());
            ItemList("記録した画面にないのに、使えたもの", "使えたもの", open.Where(i => i.Kind == FixItem.ItemKind.Used).ToList());
            if (lists.Count > 0)
            {
                btnOne.Click += async (_, _) => { if (Selected() is { } one) await DecideAsync(trial, new() { one }, single: true); };
                AddRow(page, ButtonRow(btnOne));
            }

            if (fixedBefore != null)
            {
                AddRow(page, Heading("前に直したもの"));
                var list = TryList(("直したもの", 330), ("直した内容", 150), ("この試しでは", 265));
                foreach (var f in fixedBefore.Fixes)
                {
                    var (text, good) = FixDraft.ResultOf(f, trial);
                    var row = new ListViewItem(f.Name) { UseItemStyleForSubItems = false };
                    var bold = new Font(Font, FontStyle.Bold);
                    row.SubItems.Add(f.After, WordColor(f.After), list.BackColor, bold);
                    row.SubItems.Add(text, good switch { true => UsableColor, false => ForbidColor, _ => text.StartsWith("まだ") ? ReadOnlyColor : UndecidedColor }, list.BackColor, good == null && !text.StartsWith("まだ") ? Font : bold);
                    list.Items.Add(row);
                    ExecutionLogger.Detail(() => $"TryFix: 前に直したもの {f.Name} {f.Before}→{f.After} 直した時刻={fixedBefore.FixedAt:HH:mm:ss} この試しでは={text} 開いた時刻={trial.Windows.FirstOrDefault(w => w.Key.Equals(f.Target, StringComparison.OrdinalIgnoreCase))?.FirstAt:HH:mm:ss}");
                }
                FitHeight(list, 6);
                AddRow(page, list);
            }
            AddHistory();

            var btnClose = PageButton("閉じる", 100);
            btnClose.Click += (_, _) => { _tryClosed = trial.StartedAt; RefreshPage(); };
            if (open.Count > 0)
            {
                var btnDecide = PageButton(DecideButton, 150);
                Guide(btnDecide, true);
                btnDecide.Click += async (_, _) => await DecideAsync(trial, open);
                Bottom(btnUndo, btnClose, btnDecide);
            }
            else
            {
                // お知らせは、この結果を閉じた先にある。
                Guide(btnClose, IsNext(TryFixTitle, NoticesButton));
                Guide(btnStart, IsNext(TryFixTitle, TrialButton));
                Bottom(btnUndo, btnClose, btnStart);
            }
        }

        // ----- 最初（01） -----
        void BuildTop()
        {
            var fresh = NewNotices(policy, trials);
            var lastFix = trials.LastOrDefault(t => t.Fixes.Count > 0);
            // 直したあとに、ほかの画面で変えていれば、その直しを確かめるようには勧めない。
            var standing = handled.Where(h => !h.Stale && lastFix?.Fixes.Any(f => f.Target.Equals(h.Key, StringComparison.OrdinalIgnoreCase)) == true && h.At == lastFix?.FixedAt).ToList();
            bool retry = lastFix is { Undone: false } && standing.Count > 0 && !(latest?.StartedAt > lastFix.FixedAt);
            AddRow(page, new StepBar(!isFixed && fresh.Count > 0 ? 2 : retry ? 3 : 0));
            string Found(Finding f, string text) => fresh.Count(i => i.Finding == f) is > 0 and var n ? $"　{text} {n}件" : "";
            string found = "記録から見つかったもの：" + (Found(Finding.Need, "改善が必要そう") + Found(Finding.Check, "確かめてほしい") + Found(Finding.AsDecided, "決めたとおり") + Found(Finding.Quiet, "気にしなくてよい")).Trim();
            notice.Text = (retry ? $"{lastFix!.FixedAt:MM/dd HH:mm} に {string.Join("、", standing.Select(h => h.What).Distinct())} を直しました。もう一度試して、直ったか確かめてください。"
                    : fresh.Count > 0 ? found : "対応が必要なお知らせはありません。") +
                (fresh.Count > 0 ? (retry ? "\n" + found : "\n行を選ぶと、見立ての理由と、できることが下に出ます。直すものは、あなたが選んで決めます。")
                    : retry ? "" : "\n「試しを始める」を押して、いつもの仕事をひと通り行うと、止まったものをここで直せます。");
            if (!isFixed)
                notice.Text = "今は固定を解除しています。" + (fresh.Count > 0
                    ? found + "\n「選んだものを直す」か「お知らせから直す」で、今のうちに決められます。決めた内容は、次に固定したときから効きます。"
                    : "対応が必要なお知らせはありません。\n「これまでの扱い」から、決めなおすことはできます。決めた内容は、次に固定したときから効きます。");
            AddRow(page, notice);
            if (fresh.Count > 0)
            {
                AddRow(page, Heading($"改善が必要か、確かめるもの（{fresh.Count}件）"));
                var list = TryList(("見立て", 105), ("起きたこと", 190), ("きっかけ", 155), ("止まった理由", 160), ("回数", 42), ("最後", 95));
                foreach (var i in fresh)
                {
                    bool quiet = i.Finding is Finding.Quiet or Finding.AsDecided;
                    var row = new ListViewItem(Irregularity.Word(i.Finding)) { UseItemStyleForSubItems = false, ForeColor = quiet ? UndecidedColor : i.Finding == Finding.Need ? ForbidColor : ReadOnlyColor, Tag = i };
                    if (!quiet) row.Font = new Font(Font, FontStyle.Bold);
                    var color = quiet ? UndecidedColor : SystemColors.ControlText;
                    row.SubItems.Add(i.Title, color, list.BackColor, Font);
                    row.SubItems.Add(i.Cause, color, list.BackColor, Font);
                    row.SubItems.Add(i.Known, color, list.BackColor, Font);
                    row.SubItems.Add($"{i.Times.Count}回", color, list.BackColor, Font);
                    row.SubItems.Add($"{i.Last:MM/dd HH:mm}", color, list.BackColor, Font);
                    list.Items.Add(row);
                }
                FitHeight(list, 8);
                AddRow(page, list);
                AddDetail(list, row => DetailOf((FixItem)row.Tag!));
                var btnPicked = PageButton("選んだものを直す", 160);
                btnPicked.Enabled = false;
                async Task Picked() { if (list.SelectedItems.Count > 0) await DecideAsync(null, new() { (FixItem)list.SelectedItems[0].Tag! }, single: true); }
                list.SelectedIndexChanged += (_, _) => btnPicked.Enabled = list.SelectedItems.Count > 0;
                list.DoubleClick += async (_, _) => await Picked();
                btnPicked.Click += async (_, _) => await Picked();
                AddRow(page, ButtonRow(btnPicked));
            }
            AddHistory();
            AddRow(page, Note(isFixed ? "「試しを始める」を押すと、この画面は閉じて、管理者の操作はできなくなります。いつもの仕事をひと通り行ってください。"
                : "「試しを始める」は、固定してから押せます。"));
            var buttons = new List<Button>();
            if (latest != null && open.Count > 0)
            {
                var btnResult = PageButton("前の結果を見る", 140);
                btnResult.Click += (_, _) => { _tryClosed = null; _tryJustEnded = latest.StartedAt; RefreshPage(); };
                buttons.Add(btnResult);
            }
            var btnNotices = PageButton(NoticesButton, 150);
            btnNotices.Enabled = fresh.Count > 0;
            Guide(btnNotices, IsNext(TryFixTitle, NoticesButton));
            btnNotices.Click += async (_, _) => await DecideAsync(null, fresh);
            buttons.Add(btnNotices);
            Guide(btnStart, isFixed && IsNext(TryFixTitle, TrialButton));
            buttons.Add(btnStart);
            Bottom(btnUndo, buttons.ToArray());
        }

        // 決めたことを1件ずつ出す。「使わない」と決めたものもここに入り、考えが変わったときの入口（決めなおす）を兼ねる。
        // 今の設定と合わなくなったものはグレーにする（2026-12-28 利用者の依頼）。
        void AddHistory()
        {
            AddRow(page, Heading("これまでの扱い"));
            var list = TryList(("日時", 90), ("何を", 185), ("決めたこと", 200), ("今の状態", 185), ("きっかけ", 95));
            foreach (var h in handled)
                list.Items.Add(new ListViewItem(new[] { $"{h.At:MM/dd HH:mm}", h.What, h.Decision, h.Now, h.From }) { Tag = h, ForeColor = h.Stale ? UndecidedColor : SystemColors.ControlText });
            if (list.Items.Count == 0) list.Items.Add(new ListViewItem(new[] { "―", "まだありません" }) { ForeColor = UndecidedColor });
            FitHeight(list, 8);
            AddRow(page, list);
            AddDetail(list, row => (row.Tag as HandledRow)?.Detail ?? string.Empty);
            if (handled.Any(h => h.Stale))
                AddRow(page, Note("※グレーの行は、決めたあとに「アプリの許可」「仕事の範囲」「画面の記録」などで変わり、今の設定と合わなくなったものです。"));

            // 決めなおせるのは、今もその決まりが生きているもの。
            var again = DecidedNotices(policy).Select(i => (Trial: (TrialRecord?)null, Item: i))
                .Concat(items.Where(i => i.Decided != null).Select(i => (Trial: latest, Item: i))).ToList();
            var btnAgain = PageButton("選んだものを決めなおす", 190);
            btnAgain.Enabled = false;
            (TrialRecord? Trial, FixItem Item)? Selected() =>
                list.SelectedItems.Count > 0 && list.SelectedItems[0].Tag is HandledRow { Stale: false, Key.Length: > 0 } h &&
                again.FindIndex(a => a.Item.Key.Equals(h.Key, StringComparison.OrdinalIgnoreCase)) is >= 0 and var at ? again[at] : null;
            async Task Again() { if (Selected() is { } one) await DecideAsync(one.Trial, new() { one.Item }, single: true); }
            list.SelectedIndexChanged += (_, _) => btnAgain.Enabled = Selected() != null;
            list.DoubleClick += async (_, _) => await Again();
            btnAgain.Click += async (_, _) => await Again();
            // あとから開けたものだけを、1つずつ閉じる（企画「一段ずつ開く」9章）。ほかの画面でそのあとに決めたことは変えない。
            var btnShut = PageButton("選んだものを開ける前に戻す", 210);
            btnShut.Enabled = false;
            List<string> Steps() => list.SelectedItems.Count > 0 && list.SelectedItems[0].Tag is HandledRow { Stale: false, Key.Length: > 0 } h
                ? policy.Opened.Where(s => s.IsOpen && (s.Target.Equals(h.Key, StringComparison.OrdinalIgnoreCase) || s.Items.Any(i => !i.Closed && i.Key.Equals(h.Key, StringComparison.OrdinalIgnoreCase)))).Select(s => s.Id).ToList() : new();
            list.SelectedIndexChanged += (_, _) => btnShut.Enabled = Steps().Count > 0;
            btnShut.Click += async (_, _) => await ShutAsync(Steps());
            AddRow(page, ButtonRow(btnShut, btnAgain));
        }

        // 一覧の列に入りきらない分を、選んだ行について下に出す。
        void AddDetail(ListView list, Func<ListViewItem, string> text)
        {
            var box = AddRow(page, new Label
            {
                AutoSize = true, MinimumSize = new Size(770, 0), MaximumSize = new Size(770, 0), BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle,
                Padding = new Padding(8, 6, 8, 6), Margin = new Padding(0, 0, 0, 8), UseMnemonic = false
            });
            const string guide = "行を選ぶと、ここに詳しい内容が出ます。";
            box.Text = guide;
            list.SelectedIndexChanged += (_, _) => box.Text = list.SelectedItems.Count > 0 && text(list.SelectedItems[0]) is { Length: > 0 } detail ? detail : guide;
        }
    }

    private static string AboutOf(FixItem i) =>
        i.Kind == FixItem.ItemKind.Screen ? "記録した画面" : i.Target.Length > 0 ? HandledList.About(i.Target) : "どのアプリかは分かりません";

    /// <summary>「対応が必要なもの」で選んだ1つの、詳しい内容。</summary>
    private static string DetailOf(FixItem i) =>
        $"見立て：{Irregularity.Word(i.Finding)}。{i.Why}\n{i.Title}" + (i.Story.Length > 0 ? "\n流れ：\n" + i.Story : "") + $"\n何か：{AboutOf(i)}\n止まった理由：{i.Reason?.Reason ?? i.Known}" +
        $"\n起きた時刻：{string.Join("、", i.Times.OrderByDescending(t => t).Take(5).Select(t => $"{t:MM/dd HH:mm:ss}"))}" + (i.Times.Count > 5 ? $" ほか（全部で{i.Times.Count}回）" : "") +
        (i.Target.Length > 0 ? $"\n場所：{i.Target}" : "") +
        "\nどうするか：" + (i.Auto ? "仕事で使っていなければ、このままで構いません。「選んだものを直す」で「使わない」を選ぶと、下の「これまでの扱い」へ移ります。"
            : i.Reason?.CanUse == true ? "「選んだものを直す」を押して、使えるようにするか、使わないかを決めます。"
            : i.Reason?.Kind == StopKind.Tool ? "止めたままで構いません。「選んだものを直す」で確認済みにします。この仕事にどうしても要るときだけ、「アプリの許可」で選べます。"
            : i.Reason?.Kind == StopKind.Install ? "止めたままで構いません。要るときは、固定を解除し、管理者のアカウントで入れるか更新してください。「選んだものを直す」で確認済みにします。"
            : i.Reason?.PlaceNote is { } place ? $"使えるようにはできません（{place}）。「選んだものを直す」で確認済みにします。"
            : "「選んだものを直す」を押すと、できることを見られます。");

    /// <summary>止まったものの種類の数と、「困った」の数（自動で動いただけのものは数えない）。</summary>
    internal static (int Stopped, int Troubled) Counts(TrialRecord t) =>
        (t.Stopped.Where(n => n.Kind != NoticeLog.KindScreen).GroupBy(n => n.Target.Length > 0 ? n.Target : n.WindowTitle, StringComparer.OrdinalIgnoreCase).Count(g => !g.All(n => n.Auto)), t.Troubles.Count);

    private static ListView TryList(params (string Title, int Width)[] columns)
    {
        var list = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false, HeaderStyle = ColumnHeaderStyle.Nonclickable, Width = 770, Margin = new Padding(0, 0, 0, 8) };
        foreach (var (title, width) in columns) list.Columns.Add(title, width);
        var spacer = new ImageList { ImageSize = new Size(1, 20) };
        list.SmallImageList = spacer;
        list.Disposed += (_, _) => spacer.Dispose();
        return list;
    }

    private static void FitHeight(ListView list, int max) => list.Height = 30 + 22 * Math.Clamp(list.Items.Count, 1, max);

    /// <summary>「試す → 結果を見る → 選んで直す → もう一度試す」の今いる所。</summary>
    private sealed class StepBar : Control
    {
        private static readonly string[] Steps = { "試す", "結果を見る", "選んで直す", "もう一度試す" };
        private readonly int _now;

        public StepBar(int now)
        {
            _now = now;
            Size = new Size(770, 34);
            Margin = new Padding(0, 0, 0, 10);
            DoubleBuffered = true;
            AccessibleName = $"今は「{Steps[now]}」";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            const int arrow = 28;
            int width = (Width - 1 - arrow * 3) / 4;
            using var bold = new Font("Meiryo UI", 9F, FontStyle.Bold);
            const TextFormatFlags center = TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
            for (int i = 0; i < Steps.Length; i++)
            {
                var box = new Rectangle(i * (width + arrow), 0, width, Height - 1);
                using (var back = new SolidBrush(i == _now ? HeaderColor : Color.White)) e.Graphics.FillRectangle(back, box);
                using (var line = new Pen(i == _now ? HeaderColor : Color.Silver)) e.Graphics.DrawRectangle(line, box);
                TextRenderer.DrawText(e.Graphics, (i < _now ? "✓ " : "") + Steps[i], i <= _now ? bold : Font, box, i == _now ? Color.White : i < _now ? UsableColor : UndecidedColor, center);
                if (i < Steps.Length - 1) TextRenderer.DrawText(e.Graphics, "→", Font, new Rectangle(box.Right, 0, arrow, Height), UndecidedColor, center);
            }
        }
    }

    // ===== 試す =====

    private void StartTrial()
    {
        if (_isBusy || _trialForm != null || StopWhileRestoring()) return;
        var policy = AdminPolicy.Load();
        if (!SetupProgress.IsFixedHere(policy))
        {
            RefreshPage();
            return;
        }
        var now = DateTime.Now;
        var trial = new TrialRecord { StartedAt = now, LastSeenAt = now, Account = AccountRole.CurrentAccountName };
        TrialLog.Put(trial);
        Watcher.EnsureRunning();
        // 管理者の操作を閉じる。開けたままだと、試す人が設定を変えられてしまう。
        _adminUnlocked = false;
        _sessionHelper?.Dispose();
        _sessionHelper = null;
        _trialForm = new TrialForm(trial, policy!);
        _trialForm.Ended += async reason => await EndTrialAsync(trial, reason);
        RebuildNavigation();
        Hide();
        _trialForm.Show();
    }

    private async Task EndTrialAsync(TrialRecord trial, string reason)
    {
        try
        {
            // 見守り役は、止まってから窓が出るまでを照らし合わせるため、少し遅れて書く。
            await Task.Delay(2500);
            await Task.Run(() => CollectStopped(trial));
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Trial: 結果をまとめられなかった", ex);
        }
        TrialLog.Put(trial);
        _tryJustEnded = trial.StartedAt;
        _tryClosed = null;
        var form = _trialForm;
        _trialForm = null;
        Show();
        WindowState = FormWindowState.Normal;
        form?.Close();
        form?.Dispose();
        RebuildNavigation();
        FrontOrder.HoldBriefly(this, "試しの終わり");
        ShowInFront(reason == TrialForm.ReasonReleased
                ? "固定が解除されたため、試しを終えました。そこまでの結果は残っています。"
                : "試しを終えました。\n結果は、上の「管理者指定起動」を押すと見られます。",
            MessageBoxButtons.OK, MessageBoxIcon.Information, "trial ended");
    }

    // ===== 選んで直す =====

    /// <param name="trial">試しの結果から直すとき。null は、お知らせから直すとき。</param>
    /// <param name="single">一覧で選んだ1つだけを決めなおす。</param>
    private async Task DecideAsync(TrialRecord? trial, List<FixItem> items, bool single = false)
    {
        if (_isBusy || StopWhileRestoring() || items.Count == 0) return;
        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        if (policy == null || !SetupProgress.CanFixHere(policy))
        {
            RefreshPage();
            return;
        }
        // 見直しの印が、ここでの保存で消えてしまわないようにする。
        if (new[] { SetupProgress.Apps, SetupProgress.Range }.Where(t => SetupProgress.NeedsReview(policy, record, t)).ToList() is { Count: > 0 } review)
        {
            MessageBox.Show(this, $"画面を記録しなおしています。\n先に{string.Join("と", review.Select(r => $"「{r}」"))}を見直して保存してください。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        UseWaitCursor = true;
        _content.Enabled = _nav.Enabled = false;
        HashSet<string> blocked;
        try
        {
            blocked = await Task.Run(() => BlockedAppLog.Read(AccountRole.CurrentAccountName, policy).Items.Where(i => i.Stopped).Select(i => i.Target).ToHashSet(StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            UseWaitCursor = false;
            _content.Enabled = _nav.Enabled = true;
        }

        foreach (var i in items) i.Answer = null;
        var autos = single ? new List<FixItem>() : items.Where(i => i.Auto).ToList();
        foreach (var i in autos) i.Answer = new FixAnswer { Code = FixAnswer.Leave };
        var questions = items.Except(autos).ToList();
        var layout = PcLayout.Read();
        using var wizard = questions.Count == 0 ? null : new FixWizardForm(policy, record, blocked, questions, path => _sessionHelper?.ListFolders(path));
        while (true)
        {
            if (wizard != null && wizard.ShowDialog(this) != DialogResult.OK)
            {
                ExecutionLogger.Info("TryFix: 決めている途中でやめた");
                if (questions.Any(i => i.Answer != null))
                    MessageBox.Show(this, "途中でやめました。何も変わっていません。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var (draft, why) = FixDraft.Build(policy, record, layout, blocked, questions.Concat(autos));
            if (why != null)
            {
                MessageBox.Show(this, why, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var changes = FixDraft.Diff(policy, draft.Policy, record, layout);
            bool decisions = JsonSerializer.Serialize(policy.Decisions.Select(d => (d.Target, d.Answer).ToString())) != JsonSerializer.Serialize(draft.Policy.Decisions.Select(d => (d.Target, d.Answer).ToString()));
            foreach (var i in items)
                ExecutionLogger.Info($"TryFix: 答え {i.Title} = {i.Answer?.Text} {i.Answer?.Path}{i.Answer?.Host}{string.Join(",", i.Answer?.Targets ?? new())}");
            if (changes.Count == 0 && !decisions)
            {
                KeepAnswers(trial, items, changes);
                MessageBox.Show(this, "変えるものはありません。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                break;
            }
            using (var confirm = new FixConfirmForm("この内容で直します", "保存する", changes, KeepLines(items),
                       changes.Count == 0 ? "答えだけを保存します。使えるもの・使えないものは変わりません。"
                           : (policy.StartupFixed ? "保存すると、すぐに効きます。" : "今は固定を解除しているため、次に固定したときから効きます。") + $"画面の記録・起動の固定は変わりません。うまくいかなければ「直す前に戻す」で、この{changes.Count}つを元に戻せます。"))
                if (confirm.ShowDialog(this) != DialogResult.OK)
                {
                    if (wizard == null) return;
                    wizard.Reopen();
                    continue;
                }
            if (!await SaveFixAsync(policy, draft.Finish(policy), "試して直す"))
            {
                if (wizard == null) return;
                wizard.Reopen();
                continue;
            }
            KeepAnswers(trial, items, changes);
            if (trial != null && !single) _tryClosed = trial.StartedAt;
            ShowInFront((changes.Count == 0 ? "答えを保存しました。" : policy.StartupFixed ? "直しました。もう一度試して、開けるか確かめてください。"
                    : "保存しました。次に固定したときから効きます。\n固定したあとに試して、確かめてください。") + SaveNotes(),
                MessageBoxButtons.OK, MessageBoxIcon.Information, "try-fix saved");
            break;
        }
        RefreshPage();
    }

    private static List<string> KeepLines(List<FixItem> items) =>
        items.Where(i => i.Answer != null).Select(i => (i, i.Answer!.Code) switch
        {
            ({ Kind: FixItem.ItemKind.Used }, FixAnswer.Keep) => $"{i.Name}：使えるまま",
            ({ Kind: FixItem.ItemKind.Stop, Auto: true }, FixAnswer.Leave) => $"{i.Name}：止めたまま（お知らせも出しません" + (BackgroundAppFixer.Covers(i.Target) ? "。Windows が自動で動かすのも止めます）" : "）"),
            ({ Kind: FixItem.ItemKind.Stop, Reason.Kind: not StopKind.AllowedButStopped }, FixAnswer.Leave) when BackgroundAppFixer.Covers(i.Target) => $"{i.Name}：止めたまま（Windows が自動で動かすのも止めます）",
            ({ Kind: FixItem.ItemKind.Stop }, FixAnswer.Leave) or ({ Kind: FixItem.ItemKind.Stop, Reason.Kind: StopKind.Tool or StopKind.Place or StopKind.Install }, FixAnswer.Noted) => $"{i.Name}：止めたまま",
            (_, FixAnswer.Leave) => $"{i.Title}：このまま",
            (_, FixAnswer.Later) => $"{i.Title}：あとで決める",
            _ => ""
        }).Where(s => s.Length > 0).ToList();

    /// <summary>出した答えと直した内容を、試しの記録に残す。「あとで決める」は残さず、次にまた聞く。</summary>
    private static void KeepAnswers(TrialRecord? trial, List<FixItem> items, List<FixChange> changes)
    {
        var now = DateTime.Now;
        trial ??= new TrialRecord { StartedAt = now, EndedAt = now, LastSeenAt = now, Account = AccountRole.CurrentAccountName, FromNotices = true };
        foreach (var i in items.Where(i => i.Answer is { Code: not FixAnswer.Later }))
        {
            trial.Answers.RemoveAll(a => a.Key.Equals(i.Key, StringComparison.OrdinalIgnoreCase));
            trial.Answers.Add(new TrialRecord.Answered { Key = i.Key, Text = i.Auto && i.Answer!.Code == FixAnswer.Leave ? "このまま" : i.Answer!.Text, At = now });
        }
        if (changes.Count > 0)
        {
            // 「直す前に戻す」で戻せるのは直前の1回分だけなので、前の分に足さずに置きかえる。
            trial.Fixes = changes;
            trial.FixedAt = now;
            trial.Undone = false;
        }
        // お知らせから直していて、どれも「あとで決める」だったときは、残すものがない。
        if (trial.FromNotices && trial.Answers.Count == 0 && trial.Fixes.Count == 0) return;
        TrialLog.Put(trial);
    }

    /// <summary>設定を保存する。仕事の範囲と同じ道を通り、エクスプローラーにもタスクバーにも触れない。</summary>
    private async Task<bool> SaveFixAsync(AdminPolicy before, AdminPolicy next, string purpose)
    {
        if (AdminPolicy.Load()?.UpdatedAt != before.UpdatedAt)
        {
            MessageBox.Show(this, "決めている間に、設定がほかから変えられました。保存していません。\nもう一度、はじめから決めてください。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
        _isBusy = true;
        _content.Enabled = _nav.Enabled = false;
        bool ok = false;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        using (var notice = new WorkingNotice("設定を保存しています"))
        {
            ExplorerRestarter.Stage = RangeStage;
            try
            {
                next.RangeOnly = true;
                notice.Show();
                ok = await SavePolicyCoreAsync(next, purpose);
            }
            finally
            {
                ExplorerRestarter.Stage = null;
                _isBusy = false;
                _content.Enabled = _nav.Enabled = true;
            }
        }
        var saved = AdminPolicy.Load();
        static string Content(AdminPolicy? p) => p == null ? "" : JsonSerializer.Serialize(new { p.Apps, Range = p.Range.ToJson() });
        ExecutionLogger.Info($"TryFix: 保存 purpose={purpose} ok={ok} ms={watch.ElapsedMilliseconds} 制限={saved?.Restriction?.Status} 反映={saved?.Restriction?.Reflected} [{string.Join(" / ", saved?.RangeMessages ?? new())}]");
        if (ok) return true;
        bool same = Content(saved) == Content(before);
        ShowInFront(same ? "保存できなかったため、直す前のままです。答えは残っています。もう一度「保存する」を押せます。"
                : "保存の途中で失敗しました。一部が変わっている可能性があります。\n" + (before.StartupFixed ? "もう一度保存するか、「起動の固定」で解除してから固定しなおしてください。" : "もう一度保存してください。"),
            MessageBoxButtons.OK, MessageBoxIcon.Warning, "try-fix failed");
        return false;
    }

    /// <summary>保存はできたが、書けなかった所があるときの文。</summary>
    private static string SaveNotes()
    {
        var saved = AdminPolicy.Load();
        if (saved == null) return "";
        var notes = saved.RangeMessages.Where(m => m.StartsWith('×')).ToList();
        if (!AppLockerRestriction.IsOrdinary(saved)) notes.Add(AppLockerRestriction.Describe(saved));
        return notes.Count == 0 ? "" : "\n\n" + string.Join("\n", notes);
    }

    // ===== 直す前に戻す =====

    /// <summary>戻せるのは直前の1回分。直したあとに画面を記録しなおしていたら、今の記録と食い違うため戻さない。</summary>
    private static bool CanUndo(AdminPolicy policy, Profile? record) => policy.Before is { } b && !(record?.UpdatedAt > b.At);

    /// <summary>あとから開けたもののうち、選んだ分だけを閉じる。</summary>
    private async Task ShutAsync(List<string> ids)
    {
        if (_isBusy || ids.Count == 0 || StopWhileRestoring()) return;
        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        if (policy == null || !SetupProgress.CanFixHere(policy))
        {
            RefreshPage();
            return;
        }
        var layout = PcLayout.Read();
        var (next, kept) = OpenedSteps.Undo(policy, ids, record, LaunchTestRecord.LoadFor(record), layout);
        var changes = FixDraft.Diff(policy, next, record, layout);
        string keptText = kept.Count == 0 ? "" : "\n\n次のものは、記録した画面で使うため閉じません。\n" + string.Join("\n", kept.Distinct());
        if (changes.Count == 0)
        {
            MessageBox.Show(this, "閉じるものはありません。" + keptText, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using (var confirm = new FixConfirmForm("開ける前に戻します", "戻す", changes, new(), "選んだ分だけを閉じます。そのあとに、ほかで決めたことは変わりません。" + keptText))
            if (confirm.ShowDialog(this) != DialogResult.OK) return;
        if (!await SaveFixAsync(policy, next, "開けたものを戻す")) return;
        ShowInFront("開ける前に戻しました。" + SaveNotes(), MessageBoxButtons.OK, MessageBoxIcon.Information, "try-fix shut");
        RefreshPage();
    }

    private async Task UndoFixAsync()
    {
        if (_isBusy || StopWhileRestoring()) return;
        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        if (policy == null || !SetupProgress.CanFixHere(policy) || !CanUndo(policy, record))
        {
            RefreshPage();
            return;
        }
        var back = policy.Before!.Restore(policy);
        var changes = FixDraft.Diff(policy, back, record, PcLayout.Read());
        using (var confirm = new FixConfirmForm("直す前に戻します", "戻す", changes, new(), $"{policy.Before.At:MM/dd HH:mm} に直す前の設定へ戻します。そのとき決めた「使わない」「使えるまま」の答えも、元に戻ります。"))
            if (confirm.ShowDialog(this) != DialogResult.OK) return;
        if (!await SaveFixAsync(policy, back, "直す前に戻す")) return;
        if (TrialsHere().LastOrDefault(t => t.Fixes.Count > 0 && !t.Undone) is { } trial)
        {
            trial.Undone = true;
            trial.Answers.Clear();
            TrialLog.Put(trial);
        }
        ShowInFront("直す前に戻しました。" + SaveNotes(), MessageBoxButtons.OK, MessageBoxIcon.Information, "try-fix undone");
        RefreshPage();
    }
}
