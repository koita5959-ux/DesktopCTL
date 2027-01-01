using Level = DesktopCTL.ProhibitionJudge.Level;

namespace DesktopCTL;

/// <summary>
/// 「順に決める」（docs/企画_試して直す/設計企画書.md 3章 04・05、4章）。1件に1つの質問で、選ぶだけで直せるようにする。
/// ここでは保存しない。答えは FixItem.Answer にため、最後に FixConfirmForm でまとめて見せる。
/// </summary>
internal sealed class FixWizardForm : Form
{
    private static readonly Color HeaderColor = ColorTranslator.FromHtml("#3E5F55");
    private const int BodyWidth = 760;

    private readonly AdminPolicy _policy;
    private readonly Profile? _record;
    private readonly PcLayout _layout = PcLayout.Read();
    private readonly IReadOnlySet<string> _blocked;
    private readonly List<FixItem> _items;
    private readonly Func<string, List<string>?> _listFolders;
    private readonly Label _header;
    private readonly FlowLayoutPanel _body;
    private readonly Button _btnBack, _btnNext;
    private int _index;
    private bool _rendering;

    /// <summary>答えをすべて当てた設定の写し（最後の「次へ」のあと）。</summary>
    public FixDraft? Draft { get; private set; }

    public FixWizardForm(AdminPolicy policy, Profile? record, IReadOnlySet<string> blocked, List<FixItem> items, Func<string, List<string>?> listFolders)
    {
        _policy = policy;
        _record = record;
        _blocked = blocked;
        _items = items;
        _listFolders = listFolders;
        Text = "順に決める";
        Font = new Font("Meiryo UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(BodyWidth + 76, 560);
        MinimumSize = Size;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;

        _header = new Label { Dock = DockStyle.Top, Height = 40, BackColor = HeaderColor, ForeColor = Color.White, Font = new Font(Font, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(14, 0, 0, 0) };
        _body = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = Color.White, BorderStyle = BorderStyle.FixedSingle, Padding = new Padding(16, 14, 0, 8) };
        var frame = new Panel { Dock = DockStyle.Fill, Padding = new Padding(16, 14, 16, 8) };
        frame.Controls.Add(_body);

        _btnBack = new Button { Text = "戻る", Size = new Size(90, 32), Margin = new Padding(0, 0, 8, 0) };
        _btnNext = new Button { Text = "次へ", Size = new Size(120, 32), Margin = new Padding(0) };
        _btnBack.Click += (_, _) => { _index--; Render(); };
        _btnNext.Click += (_, _) => Next();
        var bottom = new TableLayoutPanel { Dock = DockStyle.Bottom, Height = 52, ColumnCount = 3, RowCount = 1, Padding = new Padding(16, 2, 16, 10) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(new Label { Text = "まだ保存はしていません。最後にまとめて保存します。", AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(0, 8, 0, 0) }, 0, 0);
        bottom.Controls.Add(_btnBack, 1, 0);
        bottom.Controls.Add(_btnNext, 2, 0);

        Controls.Add(frame);
        Controls.Add(bottom);
        Controls.Add(_header);
        Render();
    }

    /// <summary>保存の確認から「戻る」を押したとき、最後の質問から続ける。</summary>
    public void Reopen()
    {
        _index = Math.Max(0, _items.Count - 1);
        DialogResult = DialogResult.None;
        Render();
    }

    private FixItem Current => _items[_index];

    private (FixDraft Draft, string? Why) BuildDraft(int count) => FixDraft.Build(_policy, _record, _layout, _blocked, _items.Take(count));

    private void Next()
    {
        if (Current.Answer == null) return;
        if (_index < _items.Count - 1)
        {
            _index++;
            Render();
            return;
        }
        // 前の答えに戻って変えると、あとの答えが合わなくなることがある。最後に、全部をもう一度当てて確かめる。
        for (int i = 0; i < _items.Count; i++)
            if (BuildDraft(i + 1).Why is { } why)
            {
                _index = i;
                _items[i].Answer = null;
                Render();
                MessageBox.Show(this, why, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
        Draft = BuildDraft(_items.Count).Draft;
        DialogResult = DialogResult.OK;
    }

    // ===== 1件分を描く =====

    private void Render()
    {
        _rendering = true;
        _body.SuspendLayout();
        var old = _body.Controls.Cast<Control>().ToList();
        _body.Controls.Clear();
        foreach (var c in old) c.Dispose();
        var item = Current;
        _header.Text = $"順に決める　{_index + 1}／{_items.Count}";
        _btnBack.Enabled = _index > 0;
        _btnNext.Text = "次へ";
        switch (item.Kind)
        {
            case FixItem.ItemKind.Stop: RenderStop(item); break;
            case FixItem.ItemKind.Used: RenderUsed(item); break;
            case FixItem.ItemKind.Screen:
                Line("開けなかった画面" + TimesOf(item), gray: true);
                Explain($"記録した {item.Name} を、PCの起動のときに開けませんでした。",
                    "ファイルを動かしたり、名前を変えたりしていないかを確かめてください。\n変えたときは、画面の記録からやりなおします。" + (item.Target.Length > 0 ? "\n\n" + item.Target : ""));
                break;
            default: RenderTrouble(item); break;
        }
        _body.ResumeLayout(true);
        _rendering = false;
        MainForm.Guide(_btnNext, item.Answer != null);
        _btnNext.Enabled = item.Answer != null;
    }

    private static string TimesOf(FixItem item) =>
        item.Times.Count == 0 ? "" : $"（{string.Join(" と ", item.Times.Select(t => t.Date == DateTime.Today ? $"{t:HH:mm}" : $"{t:MM/dd HH:mm}").Distinct().TakeLast(3))}）";

    private void RenderStop(FixItem item)
    {
        var reason = item.Reason!;
        string x = item.Name;
        Line("使おうとして、止まったもの" + TimesOf(item), gray: true);
        if (item.Story.Length > 0 || item.Finding == Finding.Need) Line($"見立て：{Irregularity.Word(item.Finding)}。{item.Why}" + (item.Story.Length > 0 ? "\n" + item.Story : ""));
        switch (reason.Kind)
        {
            case StopKind.Tool:
                // ここでは「使う」を選ばせない（2027-01-01利用者合意。2026-12-28 に選べるようにしたのを改めた）。理由は StopReason.CanUse。
                Explain($"{x} は、止めたままにします。",
                    "PCの設定や制限を変えられる道具のためです。DesktopCTL を使ううえで、許可する必要はありません。\n\n" +
                    "この仕事にどうしても要るときだけ、管理者が「アプリの許可」で選べます。使う人もこの道具を動かせるようになり、固定の守りは弱くなります。");
                return;
            case StopKind.Install:
                Explain($"{x} は、止めたままにします。",
                    "アプリを入れる・更新するためのものです。固定したアカウントでは行わず、管理者が行います。\n\n" +
                    "要るときは、固定を解除し、管理者のアカウントで入れるか更新してから、もう一度固定してください。");
                return;
            case StopKind.Place:
                Explain($"{x} は、だれでも書きかえられる場所に入っているため、使えるようにできません。",
                    "止めたままになります。\n\n使いたいときは、解除してから、すべてのユーザー向けに入れなおしてください（Program Files に入ります）。入れたあと、画面の記録からやりなおします。\n\n" + item.Target);
                return;
            case StopKind.AllowedButStopped:
                Explain($"{x} は使えるようにしてありますが、止まりました。",
                    "設定が効くまで数分かかることがあります。PCを再起動して、もう一度試してください。\n\nそれでも止まるときは、「アプリの許可」で「関連チェック」と保存をやりなおしてください。");
                return;
            case StopKind.Unknown:
                Explain("何かが止まりましたが、名前は分かりませんでした。",
                    "仕事に困っていなければ、このままで問題ありません。\n\n困ったときは、もう一度試して、止まったらすぐ「困った」を押してください。近くで止まったものが見つかります。");
                return;
            case StopKind.PartOfAllowed:
                Question($"{x} は、{reason.Owner} の一部のようです。一緒に使えるようにしますか？");
                Line(reason.Reason);
                Card(FixAnswer.Use, "使えるようにする", $"{reason.Owner} と一緒に動くようになります。" + AlsoText(item));
                Card(FixAnswer.Leave, "このまま", $"止めたままにします。{reason.Owner} は使えますが、{x} を使う機能は対象外で、動かないことがあります。");
                break;
            case StopKind.Denied:
                Question($"{x} は「使えない」に決めてあります。使えるようにしますか？");
                Card(FixAnswer.Use, "使えるようにする", "開けるようになります。" + AlsoText(item));
                Card(FixAnswer.Leave, "使えないまま", "決めたとおり止めます。次からのお知らせは、「管理者が確認済みです」だけの短いものになるか、出なくなります。");
                break;
            default:
                Question($"{x} を、この仕事で使いますか？");
                Line(reason.Reason);
                Card(FixAnswer.Use, "使う", $"{x} を開けるようになります。" + AlsoText(item));
                Card(FixAnswer.Leave, "使わない", "止めたままにします。次からのお知らせは、「管理者が確認済みです」だけの短いものになるか、出なくなります。");
                break;
        }
        LaterCard();
    }

    /// <summary>「使う」で、ほかのアプリの扱いも変わるか。本当に変わらないときだけ、変わらないと書く。</summary>
    private string AlsoText(FixItem item)
    {
        var keep = item.Answer;
        try
        {
            item.Answer = null;
            var before = BuildDraft(_index + 1);
            item.Answer = new FixAnswer { Code = FixAnswer.Use };
            var after = BuildDraft(_index + 1);
            if (before.Why != null || after.Why != null) return "";
            var also = FixDraft.Diff(before.Draft.Policy, after.Draft.Policy, _record, _layout)
                .Where(c => !RecordConsistency.SameApp(c.Target, item.Target) && !HandledList.Id(c.Target).Equals(HandledList.Id(item.Target), StringComparison.OrdinalIgnoreCase)).Select(c => c.Name).Distinct().ToList();
            return also.Count == 0 ? "ほかのアプリの扱いは変わりません。" : "一緒に使えるようになるもの：" + string.Join("、", also) + "。";
        }
        finally { item.Answer = keep; }
    }

    private void RenderUsed(FixItem item)
    {
        Line("記録した画面にないのに、使えたもの" + TimesOf(item), gray: true);
        Question($"{item.Name} を、このまま使えるようにしておきますか？");
        Line(item.Known + "。");
        Card(FixAnswer.Keep, "使えるまま", "何も変えません。");
        Card(FixAnswer.Deny, "使えないようにする", "次から開けなくなります。");
        LaterCard();
    }

    // ===== 困った =====

    private void RenderTrouble(FixItem item)
    {
        Line($"{item.Title}（{item.Known}）", gray: true);
        switch (item.Trouble!.Kind)
        {
            case TrialRecord.TroubleKind.Open: RenderOpen(item); break;
            case TrialRecord.TroubleKind.File: RenderFile(item); break;
            case TrialRecord.TroubleKind.Site: RenderSite(item); break;
            default:
                Explain("ここから直せるものは見つかりませんでした。",
                    $"{item.Times[0]:HH:mm}" + (item.Trouble.App.Length > 0 ? $" に、{item.Trouble.App} を使っているときでした。" : " のことでした。") +
                    "\n\nどんな操作だったかを試した人に聞き、もう一度試してください。");
                break;
        }
    }

    private void RenderOpen(FixItem item)
    {
        if (item.Candidates.Count == 0)
        {
            if (item.AskedElsewhere.Count > 0)
                Explain($"そのとき止まっていたのは、{string.Join("、", item.AskedElsewhere)} です。", "ほかの質問で決めるため、ここで選ぶものはありません。");
            else
                Explain("そのとき、止めたものはありませんでした。",
                    "アプリが起動に時間をかけているか、別の理由で閉じた可能性があります。\n\nもう一度試し、同じなら、固定を解除した状態でも開くかを確かめてください。" +
                    (_policy.IsRangeActive && _policy.HasPlaceRows
                        ? "\n\n解除すると開くときは、「仕事の範囲」で触らせない場所を、アプリが必要としている可能性があります。その場合、アプリの許可はそのままで、その場所を使う機能は対象外です。" : ""));
            return;
        }
        Question("次のものが、そのとき裏で止まっていました。使いますか？");
        Line("画面に知らせが出ずに止まったものです。関係ないかもしれません。心当たりがなければ「このまま」にしてください。" +
             (item.AskedElsewhere.Count > 0 ? $"\n（{string.Join("、", item.AskedElsewhere)} は、ほかの質問で決めます）" : ""));
        var boxes = new List<CheckBox>();
        foreach (var c in item.Candidates.Take(8))
        {
            string note = !c.Reason.CanUse ? c.Reason.Short : c.Repeats ? "ほかの時刻にも止まっています。関係はうすそうです" : c.Reason.Short;
            boxes.Add(Add(new CheckBox
            {
                Text = $"{c.Reason.Name}　（{c.At:HH:mm:ss}　{note}）", Tag = c.Target, AutoSize = true, MaximumSize = new Size(BodyWidth - 40, 0), UseMnemonic = false,
                Enabled = c.Reason.CanUse, Checked = item.Answer?.Targets.Contains(c.Target) == true, Margin = new Padding(6, 2, 0, 4)
            }));
        }
        var use = Card(FixAnswer.Use, "選んだものを使う", "上でチェックを付けたものを、開けるようにします。", () => new FixAnswer { Code = FixAnswer.Use, Targets = boxes.Where(b => b.Checked).Select(b => (string)b.Tag!).ToList() });
        Card(FixAnswer.Leave, "このまま", "止めたままにします。");
        LaterCard();
        use.Enabled = boxes.Any(b => b.Checked);
        foreach (var box in boxes)
            box.CheckedChanged += (_, _) =>
            {
                if (_rendering) return;
                use.Enabled = boxes.Any(b => b.Checked);
                // 選びなおしたら、答えも当てなおす。
                if (use.Checked) { use.Checked = false; Choose(null, null); }
            };
    }

    private void RenderFile(FixItem item)
    {
        Question("どのフォルダーで困りましたか？");
        var text = new TextBox { Width = 560, Margin = new Padding(0, 4, 8, 0), Text = item.Answer?.Path ?? "", PlaceholderText = @"D:\資料\単価表　のように入れるか、「選ぶ…」を押す" };
        var pick = new Button { Text = "選ぶ…", Size = new Size(90, 30), Margin = new Padding(0) };
        Row(text, pick);
        var rest = AddArea();
        void Show()
        {
            string path = Clean(text.Text);
            rest.SuspendLayout();
            Empty(rest);
            RenderPlace(item, path, rest);
            rest.ResumeLayout(true);
        }
        Debounce(text, () => { Choose(null, null); Show(); });
        pick.Click += (_, _) =>
        {
            using var form = new FolderPickForm(_listFolders) { Font = Font };
            if (form.ShowDialog(this) == DialogResult.OK) text.Text = form.SelectedPath;
        };
        Show();
    }

    private static string Clean(string text)
    {
        text = text.Trim().Trim('"').Replace('/', '\\');
        return text.Length > 3 ? text.TrimEnd('\\') : text;
    }

    private void RenderPlace(FixItem item, string path, Control area)
    {
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            if (path.Length > 0) Line("場所は、D:\\資料 のように、ドライブから入れてください。", gray: true, area: area);
            LaterCard(area, "どのフォルダーか、あとで確かめます。次に開いたときに、また出します。");
            return;
        }
        // ファイルを入れたときは、そのフォルダーのこととして扱う。
        if (File.Exists(path)) path = Path.GetDirectoryName(path) ?? path;
        path = path.StartsWith(@"\\", StringComparison.Ordinal) ? path : FolderAcl.FinalPath(path) ?? path;
        var draft = BuildDraft(_index).Draft;
        var plan = WorkRangePlan.Create(draft.Policy, _record, draft.Policy.Range, _layout);
        string? refused = plan.RefuseReason(path);
        var rows = _policy.IsRangeActive ? plan.Rows() : new List<AdminPolicy.Prohibition>();
        var level = refused == null ? ProhibitionJudge.ForPlace(path, rows) : Level.None;
        ExecutionLogger.Info($"FixWizard: 困った場所 path={path} 扱い={level} 決められない理由={refused ?? "なし"}");
        if (refused == PcLayout.ReasonOtherWindows)
        {
            Explain("別の Windows のドライブのため、ここからは変えられません。", "使えるようにするときは、「仕事の範囲」の「このPCではどうなるか」で決めてください。", area);
            return;
        }
        if (level == Level.None)
        {
            Explain("このフォルダーは、使えるようになっています。止めているのは DesktopCTL ではありません。",
                "ほかの人がファイルを開いていないか、共有している側のPCで書き込みが許されているかを確かめてください。", area);
            return;
        }
        var cause = rows.Where(r => r.Kind == AdminPolicy.Prohibition.KindPlace && r.Level != Level.None && (PcLayout.Same(r.Target, path) || PcLayout.Contains(r.Target, path)))
            .OrderByDescending(r => r.Target.Length).FirstOrDefault()?.Target ?? path;
        Line($"このフォルダーは、「仕事の範囲」で「{WorkRangePlan.Word(level)}」になっています。", bold: true, area: area, bottom: 2);
        Line((draft.Policy.Range.Places.Any(p => PcLayout.Same(p.Path, cause)) ? $"{_layout.DisplayName(cause)} を「{WorkRangePlan.Word(level)}」に決めてあるためです。"
            : PcLayout.Same(cause, path) && level == Level.ReadOnly ? "守りの強さで決まっています。"
            : $"{_layout.DisplayName(cause)} が、仕事で使う場所のほかに入っているためです。") + "どう使いますか？", area: area);
        if (level == Level.Forbid)
            Card(FixAnswer.View, "開いて見るだけ", "中のファイルを開けます。書きかえ・追加・削除はできません。", () => new FixAnswer { Code = FixAnswer.View, Path = path }, area);
        Card(FixAnswer.Write, "書き込みもする", $"ふつうに使えます。{path} の外は、今までどおりです。", () => new FixAnswer { Code = FixAnswer.Write, Path = path }, area);
        Card(FixAnswer.Leave, "このままにする", $"{WorkRangePlan.Word(level)}ままにします。".Replace("見るだけまま", "見るだけのまま") + "許可したアプリは使えますが、この場所を使う機能は対象外です。", () => new FixAnswer { Code = FixAnswer.Leave, Path = path }, area);
        LaterCard(area);
    }

    private void RenderSite(FixItem item)
    {
        if (!_policy.IsRangeActive || _policy.Range.CanSeeOtherSites)
        {
            Explain("サイトの制限はしていません。", "アドレスの間違いや、サイトの側の都合、ネットワークを確かめてください。");
            return;
        }
        Question("どのサイトですか？");
        var text = new TextBox { Width = 560, Margin = new Padding(0, 4, 8, 0), Text = item.Answer?.Host ?? "", PlaceholderText = "https://… を貼り付け　または　example.co.jp" };
        Row(text);
        var rest = AddArea();
        void Show()
        {
            rest.SuspendLayout();
            Empty(rest);
            string? host = WorkRangeApps.SiteOf(text.Text);
            if (host == null)
            {
                if (text.Text.Trim().Length > 0) Line("サイトのアドレスとして読めません。ブラウザーの上の欄から、そのまま貼り付けてください。", gray: true, area: rest);
                LaterCard(rest, "どのサイトか、あとで確かめます。次に開いたときに、また出します。");
            }
            else
            {
                var draft = BuildDraft(_index).Draft.Policy;
                var plan = WorkRangePlan.Create(draft, _record, draft.Range, _layout);
                if (ProhibitionJudge.ForSite("https://" + host + "/", plan.Rows()) == Level.None)
                    Explain($"{host} は、見られるようになっています。止めているのは DesktopCTL ではありません。",
                        "アドレスの間違いや、サイトの側の都合、ネットワークを確かめてください。\n\nページの中で、別のサイトへ移っていることもあります。そのときのアドレスを貼り付けると、確かめられます。", rest);
                else
                {
                    Line($"{host} は、見てよいサイトに入っていません。", bold: true, area: rest);
                    Card(FixAnswer.See, "見られるようにする", $"{host} を見てよいサイトに足します。ほかのサイトは変わりません。", () => new FixAnswer { Code = FixAnswer.See, Host = host }, rest);
                    Card(FixAnswer.Leave, "このまま", "見られないままにします。", () => new FixAnswer { Code = FixAnswer.Leave, Host = host }, rest);
                    LaterCard(rest);
                }
            }
            rest.ResumeLayout(true);
        }
        Debounce(text, () => { Choose(null, null); Show(); });
        Show();
    }

    // ===== 部品 =====

    private T Add<T>(T control, Control? area = null) where T : Control
    {
        (area ?? _body).Controls.Add(control);
        return control;
    }

    private Label Line(string text, bool gray = false, bool bold = false, Control? area = null, int bottom = 10) => Add(new Label
    {
        Text = text, AutoSize = true, MaximumSize = new Size(BodyWidth - 10, 0), UseMnemonic = false, ForeColor = gray ? Color.DimGray : SystemColors.ControlText,
        Font = bold ? new Font(Font, FontStyle.Bold) : Font, Margin = new Padding(0, 0, 0, bottom)
    }, area);

    private void Question(string text) => Add(new Label
    {
        Text = text, AutoSize = true, MaximumSize = new Size(BodyWidth - 10, 0), UseMnemonic = false, Font = new Font("Meiryo UI", 12F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 8)
    });

    private void Row(params Control[] controls)
    {
        var row = Add(new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 10) });
        row.Controls.AddRange(controls);
    }

    private FlowLayoutPanel AddArea() => Add(new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0) });

    private static void Empty(Control area)
    {
        var old = area.Controls.Cast<Control>().ToList();
        area.Controls.Clear();
        foreach (var c in old) c.Dispose();
    }

    /// <summary>選べることがないもの。何が起きたか → 放っておくとどうなるか → 自分でするなら、の順の文と「分かりました」だけ。</summary>
    private void Explain(string what, string text, Control? area = null)
    {
        Add(new Label { Text = what, AutoSize = true, MaximumSize = new Size(BodyWidth - 10, 0), UseMnemonic = false, Font = new Font("Meiryo UI", area == null ? 12F : 9.75F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 10) }, area);
        Line(text, area: area);
        Choose(new FixAnswer { Code = FixAnswer.Noted }, null);
        _btnNext.Text = "分かりました";
    }

    private ChoiceCard Card(string code, string title, string text, Func<FixAnswer>? make = null, Control? area = null)
    {
        make ??= () => new FixAnswer { Code = code };
        var card = Add(new ChoiceCard(title, text, BodyWidth - 24, Font) { Margin = new Padding(0, 0, 0, 8) }, area);
        // 前の答えを見せるとき（「戻る」や、場所を入れなおしたとき）は、同じ内容のときだけ選んだ形にする。
        if (Current.Answer is { } now && now.Code == code && now.Path == make().Path && now.Host == make().Host) card.Checked = true;
        card.CheckedChanged += (_, _) => { if (card.Checked && !_rendering) Choose(make(), card); };
        return card;
    }

    private void LaterCard(Control? area = null, string text = "今は何も変えません。次に開いたときに、また出します。") => Card(FixAnswer.Later, "あとで決める", text, area: area);

    /// <summary>答えを選んだ。その場で設定の写しに当てて、できないことなら理由を出して選びなおしてもらう。</summary>
    private void Choose(FixAnswer? answer, ChoiceCard? card)
    {
        Current.Answer = answer;
        if (answer != null && card != null && BuildDraft(_index + 1).Why is { } why)
        {
            ExecutionLogger.Info($"FixWizard: 拒んだ {Current.Title} 答え={answer.Text}：{why.Replace("\n", " ")}");
            Current.Answer = null;
            card.Checked = false;
            MessageBox.Show(this, why, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        if (answer?.Code != FixAnswer.Noted) _btnNext.Text = "次へ";
        _btnNext.Enabled = Current.Answer != null;
        MainForm.Guide(_btnNext, Current.Answer != null);
    }

    /// <summary>入力が止まってから行う。</summary>
    private static void Debounce(TextBox box, Action action)
    {
        var timer = new System.Windows.Forms.Timer { Interval = 400 };
        timer.Tick += (_, _) => { timer.Stop(); if (!box.IsDisposed) action(); };
        box.TextChanged += (_, _) => { timer.Stop(); timer.Start(); };
        box.Disposed += (_, _) => timer.Dispose();
    }

    /// <summary>選ぶ札1つ。左に答え、右にどうなるか。</summary>
    internal sealed class ChoiceCard : RadioButton
    {
        private readonly string _title, _text;
        private const int TitleWidth = 180;

        public ChoiceCard(string title, string text, int width, Font font)
        {
            _title = title;
            _text = text;
            Font = font;
            AccessibleName = title + "：" + text;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            int height = TextRenderer.MeasureText(text, font, new Size(width - TitleWidth - 28, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            Size = new Size(width, Math.Max(44, height + 22));
            Cursor = Cursors.Hand;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(Color.White);
            int split = TitleWidth * Width / Math.Max(1, Width);
            using (var left = new SolidBrush(!Enabled ? Color.WhiteSmoke : Checked ? Color.FromArgb(0xCC, 0xE4, 0xF7) : ColorTranslator.FromHtml("#F2F4F3")))
                g.FillRectangle(left, 0, 0, split, Height);
            using (var pen = new Pen(Checked ? Color.FromArgb(0x00, 0x67, 0xC0) : Color.Silver, Checked ? 2 : 1))
                g.DrawRectangle(pen, Checked ? 1 : 0, Checked ? 1 : 0, Width - (Checked ? 2 : 1), Height - (Checked ? 2 : 1));
            var color = Enabled ? Color.Black : Color.Gray;
            using var bold = new Font(Font, FontStyle.Bold);
            TextRenderer.DrawText(g, _title, bold, new Rectangle(12, 0, split - 16, Height), color, TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            var area = new Rectangle(split + 14, 0, Width - split - 28, Height);
            int height = TextRenderer.MeasureText(_text, Font, new Size(area.Width, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            TextRenderer.DrawText(g, _text, Font, new Rectangle(area.X, Math.Max(0, (Height - height) / 2), area.Width, height), color, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, new Rectangle(3, 3, Width - 6, Height - 6));
        }
    }
}

/// <summary>「この内容で直します」（3章 06）。「直す前に戻す」の確認にも使う。</summary>
internal sealed class FixConfirmForm : Form
{
    public FixConfirmForm(string title, string button, List<FixChange> changes, List<string> keeps, string note)
    {
        Text = title;
        Font = new Font("Meiryo UI", 9F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(800, 470);
        MinimumSize = Size;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        var header = new Label { Text = title, Dock = DockStyle.Top, Height = 40, BackColor = ColorTranslator.FromHtml("#3E5F55"), ForeColor = Color.White, Font = new Font(Font, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(14, 0, 0, 0) };

        var list = new ListView { View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 0, 10) };
        list.Columns.Add("変えるもの", 420);
        list.Columns.Add("今", 120);
        list.Columns.Add("直したあと", 160);
        var bold = new Font(Font, FontStyle.Bold);
        Disposed += (_, _) => bold.Dispose();
        foreach (var c in changes)
        {
            var row = new ListViewItem(c.Name) { UseItemStyleForSubItems = false };
            row.SubItems.Add(c.Before, MainForm.WordColor(c.Before), list.BackColor, bold);
            row.SubItems.Add(c.After, MainForm.WordColor(c.After), list.BackColor, bold);
            list.Items.Add(row);
        }
        if (changes.Count == 0) list.Items.Add("（使える・使えないが変わるものはありません）");
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(16, 14, 16, 12) };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        void Row(Control c, SizeType size = SizeType.AutoSize, float value = 0)
        {
            page.RowStyles.Add(new RowStyle(size, value));
            page.Controls.Add(c, 0, page.RowCount++ - 1);
        }
        page.RowCount = 1;
        Row(list, SizeType.Percent, 100);
        if (keeps.Count > 0)
        {
            Row(new Label { Text = "変えないもの", AutoSize = true, Font = new Font("Meiryo UI", 9.75F, FontStyle.Bold), Margin = new Padding(0, 0, 0, 4) });
            Row(new TextBox { Text = string.Join(Environment.NewLine, keeps), Multiline = true, ReadOnly = true, ScrollBars = keeps.Count > 4 ? ScrollBars.Vertical : ScrollBars.None, BackColor = Color.White, Height = 12 + 17 * Math.Clamp(keeps.Count, 1, 4), Dock = DockStyle.Top, Margin = new Padding(0, 0, 0, 10), TabStop = false });
        }
        Row(new Label { Text = note, AutoSize = true, MaximumSize = new Size(760, 0), ForeColor = Color.DimGray, Margin = new Padding(0, 0, 0, 10) });
        var back = new Button { Text = "戻る", Size = new Size(90, 32), DialogResult = DialogResult.Cancel, Margin = new Padding(0, 0, 8, 0) };
        var save = new Button { Text = button, Size = new Size(130, 32), DialogResult = DialogResult.OK, Margin = new Padding(0) };
        MainForm.Guide(save, true);
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Right, Margin = new Padding(0) };
        buttons.Controls.Add(back);
        buttons.Controls.Add(save);
        Row(buttons);
        Controls.Add(page);
        Controls.Add(header);
        CancelButton = back;
        AcceptButton = save;
    }
}

/// <summary>
/// フォルダーを選ぶ。固定中の利用者のアカウントからは開けない場所も選べるよう、自分で読めないときは補助役に名前だけを聞く。
/// </summary>
internal sealed class FolderPickForm : Form
{
    private readonly Func<string, List<string>?> _listFolders;
    private readonly TreeView _tree;

    public string SelectedPath { get; private set; } = string.Empty;

    public FolderPickForm(Func<string, List<string>?> listFolders)
    {
        _listFolders = listFolders;
        Text = "困ったフォルダーを選ぶ";
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(520, 480);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = MaximizeBox = ShowInTaskbar = false;
        _tree = new TreeView { Dock = DockStyle.Fill, HideSelection = false, Margin = new Padding(0, 0, 0, 8) };
        var note = new Label { Text = "固定中は開けないフォルダーも、ここでは選べます。", AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(0, 0, 0, 6) };
        var ok = new Button { Text = "選ぶ", Size = new Size(110, 32), Enabled = false, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "やめる", Size = new Size(90, 32), DialogResult = DialogResult.Cancel };
        var buttons = new FlowLayoutPanel { AutoSize = true, Anchor = AnchorStyles.Right, WrapContents = false, Margin = new Padding(0) };
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(ok);
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(14) };
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        page.Controls.Add(note, 0, 0);
        page.Controls.Add(_tree, 0, 1);
        page.Controls.Add(buttons, 0, 2);
        Controls.Add(page);
        CancelButton = cancel;
        AcceptButton = ok;

        void Root(string name, string path)
        {
            if (path.Length > 0) AddNode(_tree.Nodes, name, path);
        }
        Root("デスクトップ", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        Root("ドキュメント", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        Root("ピクチャ", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Network or DriveType.Removable))
            Root(drive.Name[..2] + " ドライブ", drive.Name);
        _tree.BeforeExpand += (_, e) => ReadFolders(e.Node!);
        _tree.AfterSelect += (_, e) =>
        {
            SelectedPath = (string)e.Node!.Tag!;
            ok.Enabled = true;
        };
    }

    private static void AddNode(TreeNodeCollection nodes, string name, string path)
    {
        var node = new TreeNode(name) { Tag = path };
        node.Nodes.Add(new TreeNode());   // 開いたときに読む印
        nodes.Add(node);
    }

    private void ReadFolders(TreeNode node)
    {
        if (node.Nodes.Count != 1 || node.Nodes[0].Tag != null) return;
        string path = (string)node.Tag!;
        List<string>? names = null;
        UseWaitCursor = true;
        try { names = AdminHelper.VisibleFolders(path); }
        catch (Exception ex) { ExecutionLogger.Detail(() => $"FolderPick: 自分では読めない path={path} {ex.GetType().Name} → 補助役に聞く"); }
        names ??= _listFolders(path);
        UseWaitCursor = false;
        node.Nodes.Clear();
        foreach (var name in names ?? new()) AddNode(node.Nodes, name, Path.Combine(path, name));
    }
}
