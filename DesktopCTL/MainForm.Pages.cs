namespace DesktopCTL;

/// <summary>
/// 本体の画面（左にカテゴリーのメニュー、右に内容）。2026-12-16利用者合意。
/// ・管理者のアカウント：利用アカウント／設定状況（見るだけ）
/// ・利用者のアカウントで管理者指定起動済み：テストの準備／画面の記録／許可範囲（起動アカウントの選択を含む）／起動の固定
/// ・利用者のアカウント：「記録の状況」の閲覧だけ。上部の「管理者指定起動」で
///   管理者のパスワードが通れば、同じ画面のまま管理者の画面になる
/// </summary>
public partial class MainForm
{
    private static readonly Color HeaderColor = ColorTranslator.FromHtml("#3E5F55");
    private static readonly Color HeaderButtonColor = ColorTranslator.FromHtml("#56786D");
    private static readonly Color NavColor = ColorTranslator.FromHtml("#EEF2F0");
    private static readonly Color NavSelectedColor = ColorTranslator.FromHtml("#D3E2DC");

    private ListBox _nav = null!;
    private Panel _content = null!;
    private Label _lblAccount = null!;
    private Button _btnUnlock = null!;
    private readonly List<(string Title, Func<Control> Build)> _pages = new();
    private int _currentPage = -1;
    /// <summary>「見直し」の印を付けるページの題。</summary>
    private HashSet<string> _reviewPages = new();

    private void BuildWindow()
    {
        Text = Program.DisplayName;
        Size = new Size(1040, 680);
        MinimumSize = new Size(860, 560);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Meiryo UI", 9F);
        try
        {
            using var stream = typeof(Program).Assembly.GetManifestResourceStream("app.ico");
            if (stream != null) Icon = new Icon(stream);
        }
        catch { }

        var header = new Panel { Dock = DockStyle.Top, Height = 44, BackColor = HeaderColor };
        _lblAccount = new Label
        {
            Dock = DockStyle.Fill,
            ForeColor = Color.White,
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(14, 0, 0, 0),
            Font = new Font(Font, FontStyle.Bold)
        };
        _btnUnlock = new Button
        {
            Text = "管理者指定起動",
            Dock = DockStyle.Right,
            Width = 150,
            FlatStyle = FlatStyle.Flat,
            BackColor = HeaderButtonColor,
            ForeColor = Color.White
        };
        _btnUnlock.FlatAppearance.BorderSize = 0;
        _btnUnlock.Click += async (s, e) => await UnlockAsAdminAsync();
        // 先に加えたものほど後から配置されるため、残りを埋める側を先に加える。
        header.Controls.Add(_lblAccount);
        header.Controls.Add(_btnUnlock);

        _nav = new ListBox
        {
            Dock = DockStyle.Left,
            Width = 190,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = 42,
            BorderStyle = BorderStyle.None,
            BackColor = NavColor,
            IntegralHeight = false
        };
        _nav.DrawItem += DrawNavItem;
        _nav.SelectedIndexChanged += (s, e) => ShowPage(_nav.SelectedIndex);

        _content = new Panel { Dock = DockStyle.Fill, Padding = new Padding(20, 16, 20, 16) };

        Controls.Add(_content);
        Controls.Add(_nav);
        Controls.Add(header);

        Shown += (s, e) => RebuildNavigation();
        Shown += (s, e) => BeginInvoke(async () => await OfferEndRangeTrialAsync());
        Shown += (s, e) =>
        {
            StandardAppLanguageFixer.StartIfNeeded(_isAdminAccount);
            StoreAppDataFixer.StartIfNeeded(_isAdminAccount);
        };
    }

    /// <summary>アカウントの種類に合わせて、メニューと上部の表示を作り直す。</summary>
    private void RebuildNavigation()
    {
        _pages.Clear();
        string account = AccountRole.CurrentAccountName;
        if (_isAdminAccount)
        {
            // 管理者のアカウントでは、利用アカウントの状況・固定の解除・プロファイルの初期化だけを行う
            // （画面の記録・許可範囲・固定は利用アカウントで行う。2026-12-18利用者合意）。
            _pages.Add(("利用アカウント", BuildAccountPage));
            _pages.Add(("設定状況", BuildStatusPage));
            _lblAccount.Text = $"管理者のアカウント（{account}）";
        }
        else if (CanManage)
        {
            _pages.Add(("テストの準備", BuildTestPage));
            _pages.Add(("画面の記録", BuildRecordPage));
            _pages.Add(("アプリの許可", () => new AppPermissionPanel(async p =>
            {
                bool saved = await SavePolicyAsync(p, "アプリの許可");
                UpdateReviewMarks();
                return saved;
            })));
            _pages.Add(("仕事の範囲", BuildWorkRangePage));
            _pages.Add(("起動の固定", BuildFixPage));
            string? designated = DesignatedAccount.Read();
            _lblAccount.Text = string.Equals(designated, account, StringComparison.OrdinalIgnoreCase)
                ? $"利用者のアカウント（{account}）　管理者指定起動中"
                : $"利用者のアカウント（{account}）　管理者指定起動中　※固定する予定のアカウントではありません";
        }
        else
        {
            _pages.Add(("記録の状況", BuildUserViewPage));
            _lblAccount.Text = $"利用者のアカウント（{account}）　閲覧のみ";
        }

        ShowInvestigationMark();
        _btnUnlock.Visible = !CanManage;
        _nav.Visible = CanManage;
        _nav.Items.Clear();
        foreach (var page in _pages)
            _nav.Items.Add(page.Title);
        _currentPage = -1;
        if (CanManage)
            _nav.SelectedIndex = 0;
        else
            ShowPage(0);
        ExecutionLogger.Info($"MainForm: 画面を表示 account={account} adminAccount={_isAdminAccount} unlocked={_adminUnlocked}");
    }

    /// <summary>調査用の許可がオンの間、画面の上部に目立つ色で出す（どのアカウントで開いても出る）。</summary>
    private void ShowInvestigationMark()
    {
        const string mark = "　【調査用の許可：オン】";
        var policy = AdminPolicy.Load();
        bool on = policy?.StartupFixed == true && policy.InvestigationMode;
        _lblAccount.Text = _lblAccount.Text.Replace(mark, string.Empty) + (on ? mark : string.Empty);
        _lblAccount.BackColor = on ? Color.FromArgb(0xB0, 0x40, 0x00) : HeaderColor;
    }

    private void ShowPage(int index)
    {
        if (index < 0 || index >= _pages.Count || index == _currentPage)
            return;
        string from = _currentPage >= 0 && _currentPage < _pages.Count ? _pages[_currentPage].Title : string.Empty;
        _currentPage = index;
        ExecutionLogger.Detail(() => $"MainForm: ページを開く {_pages[index].Title}");

        var old = _content.Controls.Cast<Control>().ToList();
        _content.Controls.Clear();
        foreach (var control in old)
            control.Dispose();

        Control page;
        try
        {
            page = _pages[index].Build();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"MainForm: ページの表示に失敗 page={_pages[index].Title}", ex);
            page = new Label { Text = "この画面を表示できませんでした。\n" + ex.Message, AutoSize = true };
        }
        page.Dock = DockStyle.Fill;
        _content.Controls.Add(page);
        UpdateReviewMarks();
        if (SkipsLaunchTest(from, _pages[index].Title)) BeginInvoke(TellLaunchTestFirst);
    }

    /// <summary>「画面の記録」までの画面から、起動テストが要る先の画面へ進んだか。</summary>
    internal static bool SkipsLaunchTest(string from, string to) =>
        from is "テストの準備" or "画面の記録" &&
        to is "アプリの許可" or "仕事の範囲" or "起動の固定";

    /// <summary>起動テストがまだなら、先に行うよう知らせる（2026-12-28利用者の依頼。画面の中の案内だけでは伝わらなかった）。画面はそのまま見られる。</summary>
    private void TellLaunchTestFirst()
    {
        if (AdminPolicy.Load()?.StartupFixed == true || LoadRecord() is not { } record ||
            LaunchTestRecord.LoadFor(record) is { Entries.Count: > 0 }) return;
        ExecutionLogger.Info("MainForm: 起動テストがまだだと知らせる");
        MessageBox.Show(this, "今の記録では、まだ「起動テスト」をしていません。\n\n" +
                              "左の「画面の記録」に戻り、「起動テスト」を済ませてください。\n" +
                              "済むまでは、「アプリの許可」の「関連チェック」と「保存」を押せません。",
            Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    /// <summary>今のページを作り直す（保存などで内容が変わったとき）。</summary>
    private void RefreshPage()
    {
        int index = _currentPage;
        _currentPage = -1;
        ShowPage(index);
    }

    private void UpdateReviewMarks()
    {
        if (!CanManage || _isAdminAccount) return;
        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        _reviewPages = _pages.Select(p => p.Title).Where(t => NeedsReview(policy, record, t)).ToHashSet();
        _nav.Invalidate();
    }

    private void DrawNavItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0) return;
        bool selected = (e.State & DrawItemState.Selected) != 0;
        using (var back = new SolidBrush(selected ? NavSelectedColor : NavColor))
            e.Graphics.FillRectangle(back, e.Bounds);
        if (selected)
        {
            using var bar = new SolidBrush(HeaderColor);
            e.Graphics.FillRectangle(bar, new Rectangle(e.Bounds.Left, e.Bounds.Top, 4, e.Bounds.Height));
        }
        var textBounds = new Rectangle(e.Bounds.Left + 18, e.Bounds.Top, e.Bounds.Width - 18, e.Bounds.Height);
        using var font = new Font(Font, selected ? FontStyle.Bold : FontStyle.Regular);
        TextRenderer.DrawText(e.Graphics, _nav.Items[e.Index].ToString(), font, textBounds, Color.Black,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
        string title = _nav.Items[e.Index].ToString()!;
        if (!_reviewPages.Contains(title)) return;
        int left = textBounds.Left + TextRenderer.MeasureText(e.Graphics, title, font).Width;
        using var small = new Font(Font.FontFamily, Font.Size - 0.75F);
        TextRenderer.DrawText(e.Graphics, "見直し", small, new Rectangle(left, e.Bounds.Top, e.Bounds.Right - left, e.Bounds.Height), ForbidColor,
            TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }

    private async Task UnlockAsAdminAsync()
    {
        _btnUnlock.Enabled = false;
        try
        {
            ExecutionLogger.Info($"MainForm: 管理者指定起動 account={AccountRole.CurrentAccountName}");
            var helper = await GetSessionHelperAsync("管理者指定起動");
            if (helper == null)
            {
                MessageBox.Show(this, "管理者のパスワードを確認できなかったため、閲覧のみのままです。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            _adminUnlocked = true;
            ExecutionLogger.Info("MainForm: 管理者指定起動 許可あり → 全機能を表示");
            RebuildNavigation();
        }
        finally
        {
            _btnUnlock.Enabled = true;
        }
    }

    // ===== ページの部品 =====

    private static TableLayoutPanel NewPage(string title)
    {
        var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true };
        page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        AddRow(page, new Label
        {
            Text = title,
            AutoSize = true,
            Font = new Font("Meiryo UI", 13F, FontStyle.Bold),
            Margin = new Padding(0, 0, 0, 10)
        });
        return page;
    }

    private static T AddRow<T>(TableLayoutPanel page, T control, bool fill = false) where T : Control
    {
        int row = page.RowCount;
        page.RowCount = row + 1;
        page.RowStyles.Add(fill ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
        if (fill)
            control.Dock = DockStyle.Fill;
        page.Controls.Add(control, 0, row);
        return control;
    }

    private static Label Note(string text, bool gray = true) => new()
    {
        Text = text,
        UseMnemonic = false, // 場所の名前の「&」を消さない
        AutoSize = true,
        MaximumSize = new Size(760, 0),
        ForeColor = gray ? SystemColors.GrayText : SystemColors.ControlText,
        Margin = new Padding(0, 0, 0, 8)
    };

    private static Label Heading(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font("Meiryo UI", 9.75F, FontStyle.Bold),
        Margin = new Padding(0, 10, 0, 4)
    };

    private static FlowLayoutPanel ButtonRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Margin = new Padding(0, 0, 0, 8)
        };
        row.Controls.AddRange(controls);
        return row;
    }

    private static Button PageButton(string text, int width = 170) => new()
    {
        Text = text,
        Size = new Size(width, 32),
        Margin = new Padding(0, 0, 8, 0)
    };

    private static ListView EntryList()
    {
        var list = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            Margin = new Padding(0, 0, 0, 8)
        };
        list.Columns.Add("アプリ", 170);
        list.Columns.Add("ウィンドウの題名", 330);
        list.Columns.Add("ファイル・URL", 330);
        list.Columns.Add("状態", 80);
        return list;
    }

    private static void FillEntryList(ListView list, IEnumerable<ProfileEntry> entries)
    {
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var entry in entries)
        {
            string app = !string.IsNullOrWhiteSpace(entry.ApplicationName) ? entry.ApplicationName : entry.ProcessName;
            var item = new ListViewItem(app);
            item.SubItems.Add(entry.CapturedWindowTitle ?? string.Empty);
            item.SubItems.Add(entry.FilePath ?? string.Empty);
            item.SubItems.Add(DescribeWindowState(entry.WindowState));
            list.Items.Add(item);
        }
        list.EndUpdate();
    }

    private static string DescribeWindowState(string? state) => state switch
    {
        "Maximized" => "最大化",
        "Minimized" => "最小化",
        _ => "通常"
    };
    private static Profile? LoadRecord()
    {
        var record = RestoreStateStore.Load(AppPaths.SnapshotPath, RestoreStateStore.SnapshotProfileName);
        return record != null && record.Entries.Count > 0 ? record : null;
    }

    // ===== 1. 画面の記録 =====

    private Control BuildRecordPage()
    {
        var page = NewPage("画面の記録");
        AddRow(page, Note("今の画面を記録します。記録は1つだけで、記録しなおすと置き換わります。" +
                          "起動を固定すると、起動アカウントでPCを起動するたびにこの画面を再現します。\n" +
                          "「起動テスト」は、開いているウィンドウを閉じて記録した画面を開きなおし、元どおりに戻るかを確かめます。\n" +
                          "画面を整える → 記録する → 起動テスト を、思いどおりに開くまで繰り返してください。", gray: false));
        var summary = AddRow(page, Note(string.Empty, gray: false));
        var list = AddRow(page, EntryList(), fill: true);

        var btnRecord = PageButton("今の画面を記録する", 200);
        btnRecord.Click += async (s, e) =>
        {
            // 記録できるのは、固定する予定のアカウントだけ（2026-12-18利用者合意。ほかのアカウントで記録すると、
            // 固定する予定のアカウントの記録が置き換わってしまうため）。
            string? designated = DesignatedAccount.Read();
            if (!string.Equals(designated, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this,
                    designated == null
                        ? "固定する予定のアカウントが指定されていません。\n管理者のアカウントで DesktopCTL のインストーラーを実行し、固定する予定のアカウントを指定してください。"
                        : $"このアカウント（{AccountRole.CurrentAccountName}）は、固定する予定のアカウントではありません。\n画面を記録できるのは、インストール時に指定した {designated} だけです。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            btnRecord.Enabled = false;
            try { await RecordScreenAsync(); }
            finally { RefreshPage(); }
        };
        var btnTest = PageButton(LaunchTestPurpose, 150);
        btnTest.Click += async (s, e) => await RunLaunchTestAsync();
        // 次にすることは、押したあとに目に入るボタンの右に出す（2026-12-23利用者の指示）。
        var next = new Label { Dock = DockStyle.Fill, Height = 54, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(8, 0, 0, 0) };
        next.Font = new Font(Font, FontStyle.Bold);
        var buttons = ButtonRow(btnRecord, btnTest);
        buttons.Anchor = AnchorStyles.Left;
        buttons.Margin = new Padding(0);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, Height = 54, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        bottom.Controls.Add(buttons, 0, 0);
        bottom.Controls.Add(next, 1, 0);
        AddRow(page, bottom);

        // 記録があれば記録を表示する。画面の読み取りは「今の画面を記録する」を押したときだけ行い、
        // 事前には行わない（2026-12-16利用者指示）。
        var record = LoadRecord();
        if (record != null)
        {
            summary.Text = $"記録日時 {record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件";
            FillEntryList(list, record.Entries);
            // 結果が1件もないもの（許可範囲で確かめただけ）は、起動テストは未実施として出す。
            var test = LaunchTestRecord.LoadFor(record);
            ShowTestResults(list, summary, test?.Entries.Count > 0 ? test : null);
            next.Text = test is not { Entries.Count: > 0 }
                ? "次は「起動テスト」を押して、元どおりに開くかを確かめてください。"
                : test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal) == record.Entries.Count
                    ? "記録と起動テストが完了しました。左の「アプリの許可」へ進んでください。"
                    : "記録どおりに開かないものがあります。画面を整えて記録しなおすか、問題なければ「アプリの許可」へ進んでください。";
        }
        else
        {
            btnTest.Enabled = false;
            summary.Text = "記録はまだありません。";
            next.Text = "起動時に出したい画面を整えて、「今の画面を記録する」を押してください。";
        }
        return page;
    }

    /// <summary>起動テストの結果を、記録の一覧に並べて出す。</summary>
    private static void ShowTestResults(ListView list, Label summary, LaunchTestRecord? test)
    {
        list.Columns.Insert(1, "起動テスト", 110);
        list.Columns.Add("起動テストで分かったこと", 320);
        foreach (ListViewItem item in list.Items)
        {
            var result = test?.Entries.FirstOrDefault(e => e.Index == item.Index);
            item.SubItems.Insert(1, new ListViewItem.ListViewSubItem(item, test == null ? "未実施" : DescribeTestResult(result?.Result)));
            item.SubItems.Add(result?.Summary ?? string.Empty);
        }
        summary.Text += test == null
            ? "　起動テスト 未実施"
            : $"　起動テスト {test.TestedAt:yyyy/MM/dd HH:mm}（{list.Items.Count} 件中 {test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal)} 件が記録どおり）";
    }

    // ===== 2. 許可範囲は AppPermissionPanel（起動アカウントの選択を含む） =====

    // ===== 3. 起動の固定 =====

    private Control BuildFixPage()
    {
        var page = NewPage("起動の固定");
        AddRow(page, Note("固定すると、起動アカウントでPCを起動するたびに、記録した画面を再現します。" +
                          "固定は管理者の指定が優先され、管理者だけが解除できます。" +
                          "解除すると、通常のWindowsの起動に戻ります。", gray: false));

        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        int allowedCount = policy?.Apps.Count(a => a.Allowed) ?? 0;
        bool isFixed = policy?.StartupFixed == true;
        // 起動アカウントは選ばず、固定の操作をしているアカウントにする（2026-12-16利用者合意）。
        // 固定中は固定したアカウントを見せる。
        string currentAccount = AccountRole.CurrentAccountName;
        bool currentIsAdmin = AccountRole.IsAdministratorMember(currentAccount);
        // 固定できるのは、インストーラーで指定した「固定する予定のアカウント」だけ（2026-12-18利用者合意）。
        string? designated = DesignatedAccount.Read();
        bool currentIsDesignated = designated != null && string.Equals(designated, currentAccount, StringComparison.OrdinalIgnoreCase);

        var fixArea = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Margin = new Padding(0) };
        AddRow(page, fixArea);

        AddRow(page, Heading(isFixed ? "現在：固定中" : "現在：解除中"));
        AddRow(page, Note(string.Join("\n", new[]
        {
            "固定する予定のアカウント：" + (designated ?? "（未指定。管理者のアカウントでインストーラーを実行し、指定してください）"),
            "起動アカウント：" + (isFixed
                ? policy!.ManagedAccount
                : currentIsAdmin
                    ? "（管理者のアカウントでは固定できません。利用者のアカウントで「管理者指定起動」して行ってください）"
                    : currentIsDesignated
                        ? $"{currentAccount}（このアカウントで固定します）"
                        : $"（このアカウント {currentAccount} は固定する予定のアカウントではないため、固定できません）"),
            "記録した画面：" + (record == null ? "なし" : $"{record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件"),
            "アプリの許可：" + (policy == null || policy.Apps.Count == 0 ? "未設定" : $"{allowedCount} 件を許可"),
            "仕事の範囲：" + (policy?.RangeSavedAt == null ? "未設定（今までどおり）"
                : !policy.HasRange ? "止めているものはありません"
                : $"保存済み（{policy.RangeSavedAt:yyyy/MM/dd HH:mm}）" + (isFixed ? "　" + string.Join(" ", policy.RangeMessages.Take(1)) : "")),
            "PC起動時の自動起動：" + (StartupRegistration.IsCommonRegistered ? "登録あり" : "登録なし"),
            "自動サインイン：" + (policy?.BootSignIn?.SignInApplied == true ? $"{policy.BootSignIn.SignInAccount} で設定済み" : "設定なし"),
            "起動するOS：" + (policy?.BootSignIn?.BootApplied == true ? "このWindowsに固定（選択画面なし）" : "固定なし"),
            "高速スタートアップ：" + (policy?.BootSignIn?.FastStartupApplied == true ? "オフに固定" : "固定なし"),
            "ユーザーの切り替え：" + (policy?.BootSignIn?.UserSwitchApplied == true ? "隠している" : "Windowsの標準"),
            "タスクバー：" + (policy?.TaskbarLayout?.Applied == true
                ? $"{policy.TaskbarLayout.Account} は記録したアプリと DesktopCTL・「{TaskbarLayoutFixer.RestoreShortcutName}」・「{TaskbarLayoutFixer.CloseAllShortcutName}」だけ（{policy.TaskbarLayout.Pins.Count} 個）"
                : "固定なし（見た目は変えていません）"),
            "Windowsの制限：" + AppLockerRestriction.ModeLabel(policy),
            "共有フォルダー：" + (policy?.SharedFolder?.Folders.FirstOrDefault(f => f.Ready &&
                    string.Equals(f.Account, isFixed ? policy.ManagedAccount : currentAccount, StringComparison.OrdinalIgnoreCase)) is { } shared
                ? $"{shared.Path}（外からは \\\\{Environment.MachineName}\\{shared.ShareName}）"
                : "なし（固定したときに作ります）")
        }), gray: false));
        AddRow(page, Note("※固定すると、起動アカウントのパスワードを空にして自動でサインインさせ、起動するOSをこのWindowsに決め、高速スタートアップをオフにし、ユーザーの切り替えを隠します。" +
                          "起動アカウントでは、Ctrl+Alt+Del の画面とスタートメニューから、サインアウト・ロック・パスワードの変更も隠します（シャットダウンと再起動は使えます）。" +
                          "起動アカウントのタスクバーは、記録した画面のアプリと DesktopCTL・「元の画面に戻す」・「すべて閉じる」だけにします（記録しなおすと作り直します）。" +
                          "固定と保存のとき、エクスプローラーを起動しなおすため、画面が一瞬ちらつきます。" +
                          "アプリの許可はWindowsの制限（AppLocker）へ書き込み、起動アカウントでは記録したアプリとWindowsの中だけが動きます" +
                          "（コマンドプロンプト・設定・タスクマネージャーなどは止まります）。" +
                          "解除するときは、タスクバーの DesktopCTL を開き「管理者指定起動」から解除してください。" +
                          "解除すると、自動サインインと起動するOSとユーザーの切り替え、サインアウト・ロック・パスワードの変更とタスクバーの固定を外し、DesktopCTLが書いた制限だけを取り除きます。固定する前の状態へは戻しません（自動サインインはなし、パスワードは空、高速スタートアップはオフ、タスクバーの見た目は固定したときのままです）。隠した表示が戻るのは、PCを再起動したあとです。" +
                          "元の状態で使うときは、プロファイルの初期化をおすすめします（管理者のアカウントでサインインし、DesktopCTL の「利用アカウント」から行えます）。" +
                          "また、固定すると C ドライブ直下に「{アカウント名}_共有」のフォルダーを作って共有し、同じネットワークの範囲から共有用のアカウント（はじめは PC／0000）でつなげるようにします" +
                          "（中の「設定（閲覧用）」には、管理者の設定と画面の記録の写しを置きます。解除しても共有は残ります）。"));

        // 固定・解除の間は「処理中」と出し、ボタンとページの切り替えを止める
        // （2026-12-17利用者報告：表示がなく、止まったように見えた）。中身はボタンを作った後で決める。
        var lblBusy = Note(string.Empty, gray: false);
        lblBusy.ForeColor = Color.FromArgb(0xC0, 0x40, 0x00);
        lblBusy.Visible = false;
        Action<string?> setBusy = _ => { };

        // 調査用の許可は「テストの準備」で選ぶ（2026-12-26利用者合意）。ここでは、固定に入る内容を見せるだけ。
        bool investigation = isFixed ? policy!.InvestigationMode : InvestigationChoice.IsOn;
        var lblInvestigation = Note("調査用の許可：" + (investigation ? "オン（制限が緩みます）" : "オフ") + "　※「テストの準備」で変えられます", gray: false);
        if (investigation)
            lblInvestigation.ForeColor = Color.FromArgb(0xC0, 0x40, 0x00);

        var btnFix = PageButton("固定する", 150);
        btnFix.Enabled = !isFixed;
        btnFix.Click += async (s, e) =>
        {
            if (currentIsAdmin)
            {
                MessageBox.Show(this,
                    "管理者のアカウントは起動アカウントにできません。\n利用者のアカウントで「管理者指定起動」して固定してください。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (!currentIsDesignated)
            {
                MessageBox.Show(this,
                    designated == null
                        ? "固定する予定のアカウントが指定されていません。\n管理者のアカウントで DesktopCTL のインストーラーを実行し、固定する予定のアカウントを指定してください。"
                        : $"このアカウント（{currentAccount}）は、固定する予定のアカウントではありません。\n固定できるのは、インストール時に指定した {designated} だけです。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (record == null)
            {
                MessageBox.Show(this, "固定するには、画面の記録が必要です。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (DescribeRangeConflicts(AdminPolicy.Load(), LoadRecord()) is { } rangeConflict)
            {
                MessageBox.Show(this, "このままでは固定できません。\n\n" + rangeConflict + "\n\n「記録に合わせる」を押してください。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                RefreshPage();
                return;
            }
            // 足りない所は止めずに知らせる（企画_仕事の範囲 4-3）。
            var missing = FixChecks(AdminPolicy.Load(), LoadRecord()).Where(c => c.Warn).Select(c => $"・{c.Name}：{c.State}（{c.Text}）").ToList();
            if (missing.Count > 0 && MessageBox.Show(this, "次の所が済んでいません。このまま固定できますが、記録した画面が開かないことがあります。\n\n" +
                    string.Join("\n", missing) + "\n\nこのまま固定へ進みますか？", Program.DisplayName, MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            // PC起動時に自動でサインインするため、パスワードがあれば空にする。消したパスワードは戻せないので確かめる。
            if (BootSignInFixer.HasPassword(currentAccount) &&
                MessageBox.Show(this,
                    $"{currentAccount} にはパスワードがあります。\n\n" +
                    "PCの起動時に自動でサインインするため、パスワードを消して空にします。" +
                    "消したパスワードは元に戻せません（固定を解除しても空のままです）。\n\n続けますか？",
                    Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes)
                return;
            // 固定と同時に実際に止める（2026-12-17利用者合意。「記録だけ」の切り替えはなくした）。
            if (MessageBox.Show(this,
                    "解除するときは、タスクバーの DesktopCTL を開き、「管理者指定起動」から解除してください。\n\n" +
                    (investigation ? InvestigationWarning + "\n\n" : string.Empty) + "続けますか？",
                    Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes)
                return;
            await SetStartupFixedAsync(true, setBusy, investigation);
        };
        var btnRelease = PageButton("解除する", 150);
        btnRelease.Enabled = isFixed;
        btnRelease.Click += async (s, e) => await SetStartupFixedAsync(false, setBusy);
        // 固定の仕上がりを、開いているアプリを丁寧に閉じてから再起動して確かめる（MainForm.Restart.cs）。
        var btnRestart = PageButton("再起動(確認)", 150);
        btnRestart.Click += async (s, e) => await RestartWithConfirmationAsync(setBusy);
        string? conflict = isFixed ? null : DescribeRangeConflicts(policy, record);
        if (!isFixed)
        {
            fixArea.Controls.Add(Heading("固定する前の確認"));
            fixArea.Controls.Add(FixCheckList(FixChecks(policy, record)));
        }
        if (conflict != null)
        {
            btnFix.Enabled = false;
            var notice = NoticeLabel();
            notice.Text = "記録と合わない所があるため、固定できません。\n\n" + conflict + "\n「記録に合わせる」を押すと、ぶつかっている決まりだけを外します。ほかの決まりは変わりません。";
            notice.Visible = true;
            var btnFit = PageButton("記録に合わせる", 150);
            btnFit.Click += async (_, _) =>
            {
                btnFit.Enabled = false;
                await FitRangeToRecordAsync();
                RefreshPage();
            };
            fixArea.Controls.Add(notice);
            fixArea.Controls.Add(ButtonRow(btnFit));
        }
        fixArea.Controls.Add(lblInvestigation);
        fixArea.Controls.Add(ButtonRow(btnFix, btnRestart, btnRelease));
        fixArea.Controls.Add(lblBusy);
        setBusy = message =>
        {
            bool busy = message != null;
            btnFix.Enabled = !busy && !isFixed && conflict == null;
            btnRestart.Enabled = !busy;
            btnRelease.Enabled = !busy && isFixed;
            _nav.Enabled = !busy;
            UseWaitCursor = busy;
            lblBusy.Text = message ?? string.Empty;
            lblBusy.Visible = busy;
            lblBusy.Refresh();
        };
        return page;
    }

    /// <summary>「固定する前の確認」の1行。Warn＝固定する前に、足りないと知らせるもの。</summary>
    private sealed record FixCheck(string Name, string State, Color Color, string Text, bool Warn);

    private static List<FixCheck> FixChecks(AdminPolicy? policy, Profile? record)
    {
        var list = new List<FixCheck>();
        void Add(string name, string state, Color color, string text, bool warn = false) => list.Add(new(name, state, color, text, warn));
        const string Done = "済み", Yet = "まだ", Review = "見直していません", Wrong = "記録と合いません";
        if (record == null) Add("画面の記録", Yet, ReadOnlyColor, "先に「画面の記録」で記録してください");
        else Add("画面の記録", Done, UsableColor, $"{record.UpdatedAt:MM/dd HH:mm}　{record.Entries.Count} 件");

        var test = LaunchTestRecord.LoadFor(record);
        if (test is not { Entries.Count: > 0 }) Add(LaunchTestPurpose, Yet, ReadOnlyColor, "今の記録では行っていません", warn: true);
        else
        {
            int ok = test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal), all = record!.Entries.Count;
            Add(LaunchTestPurpose, Done, UsableColor, ok == all ? $"{all} 件すべて記録どおり" : $"{all} 件のうち {ok} 件が記録どおり");
        }

        var notAllowed = RecordConsistency.NotAllowed(policy, record).Select(a => a.Name).Distinct().ToList();
        if (policy == null || policy.Apps.Count == 0) Add("アプリの許可", Yet, ReadOnlyColor, "先に「アプリの許可」で保存してください", warn: true);
        else if (notAllowed.Count > 0) Add("アプリの許可", Wrong, ForbidColor, $"記録した画面のアプリを許可していません：{string.Join("、", notAllowed)}", warn: true);
        else if (NeedsReview(policy, record, "アプリの許可")) Add("アプリの許可", Review, ReadOnlyColor, "記録のあとに保存していません", warn: true);
        else Add("アプリの許可", Done, UsableColor, $"{policy.Apps.Count(a => a.Allowed)} 件を許可");

        if (policy?.RangeSavedAt == null) Add("仕事の範囲", Yet, UndecidedColor, "決めていないため、今までどおりです（決めなくても固定できます）");
        else if (DescribeRangeConflicts(policy, record) != null) Add("仕事の範囲", Wrong, ForbidColor, "記録した画面のものを、止めるように決めています");
        else if (NeedsReview(policy, record, "仕事の範囲")) Add("仕事の範囲", Review, ReadOnlyColor, "記録のあとに保存していません", warn: true);
        else Add("仕事の範囲", Done, UsableColor, policy.HasRange ? $"{policy.RangeSavedAt:MM/dd HH:mm} に保存" : "止めているものはありません");

        var rangeTest = LaunchTestRecord.LoadRangeFor(record);
        if (policy == null || !CanTestRange(policy)) Add("範囲を効かせた起動テスト", "―", UndecidedColor, "効かせる範囲がないため、要りません");
        else if (rangeTest == null) Add("範囲を効かせた起動テスト", Yet, ReadOnlyColor, "行わなくても固定できます");
        else if (rangeTest.RangeSavedAt != policy.RangeSavedAt) Add("範囲を効かせた起動テスト", Yet, ReadOnlyColor, "範囲を変えたあとに行っていません（行わなくても固定できます）");
        else
        {
            int blocked = CompareRangeTest(record!, test, rangeTest, policy.RangeRows).Count(r => r.Blocked);
            Add("範囲を効かせた起動テスト", blocked == 0 ? Done : Wrong, blocked == 0 ? UsableColor : ForbidColor,
                blocked == 0 ? $"{rangeTest.TestedAt:MM/dd HH:mm}　範囲のために開けないものはありません" : $"範囲のために開けないものが {blocked} 件あります", warn: blocked > 0);
        }
        return list;
    }

    private ListView FixCheckList(List<FixCheck> checks)
    {
        var list = new ListView
        {
            View = View.Details, FullRowSelect = true, HeaderStyle = ColumnHeaderStyle.Nonclickable, Size = new Size(780, 24 + checks.Count * 22), Scrollable = true, Margin = new Padding(0, 0, 0, 10)
        };
        list.Columns.Add("項目", 170);
        list.Columns.Add("状態", 120);
        list.Columns.Add("内容", 465);
        var bold = new Font(Font, FontStyle.Bold);
        list.Disposed += (_, _) => bold.Dispose();
        // 行の高さを、字の大きさに合わせてゆったりさせる。
        var spacer = new ImageList { ImageSize = new Size(1, 20) };
        list.SmallImageList = spacer;
        list.Disposed += (_, _) => spacer.Dispose();
        foreach (var c in checks)
        {
            var item = new ListViewItem(c.Name) { UseItemStyleForSubItems = false };
            item.SubItems.Add(c.State, c.Color, list.BackColor, bold);
            item.SubItems.Add(c.Text);
            list.Items.Add(item);
        }
        return list;
    }

    private const string InvestigationWarning =
        "※調査用の許可をオンにすると、起動アカウントの制限が大きく緩みます（コマンドの画面・PowerShell・Git が動きます）。" +
        "テストの間だけ使ってください。固定を解除するとオフに戻ります。";

    /// <summary>固定中に、調査用の許可だけを切り替える。タスクバーには触れない（AdminPolicy.Save）。</summary>
    private async Task SetInvestigationAsync(bool on, Action<string?> setBusy)
    {
        if (_isBusy || StopWhileRestoring()) return;
        if (MessageBox.Show(this,
                on ? "調査用の許可をオンにします。\n\n" + InvestigationWarning + "\n\n続けますか？"
                   : "調査用の許可をオフにし、いつもの制限に戻します。\n\n続けますか？",
                Program.DisplayName, MessageBoxButtons.YesNo, on ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        var policy = AdminPolicy.Load();
        if (policy?.StartupFixed != true)
            return;
        _isBusy = true;
        setBusy("調査用の許可を切り替えています。しばらくお待ちください。");
        bool ok;
        try
        {
            policy.InvestigationMode = on;
            ok = await SavePolicyCoreAsync(policy, "調査用の許可");
        }
        finally
        {
            _isBusy = false;
            setBusy(null);
        }
        ExecutionLogger.Info($"MainForm: 調査用の許可 on={on} saved={ok}");
        ShowInvestigationMark();
        if (ok)
            MessageBox.Show(this, $"調査用の許可を{(on ? "オン" : "オフ")}にしました。\n\n" + AppLockerRestriction.Describe(AdminPolicy.Load()),
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        RefreshPage();
    }

    private async Task SetStartupFixedAsync(bool startupFixed, Action<string?> setBusy, bool investigation = false)
    {
        if (_isBusy || StopWhileRestoring()) return;
        _isBusy = true;
        setBusy(startupFixed
            ? "固定しています。しばらくお待ちください（安定を確かめるため、2分ほどかかることがあります。その間、タスクバーが消えることがあります）。"
            : "解除しています。Windowsの制限が外れるまでお待ちください（PCを起動した直後は2分ほどかかることがあります）。");
        string? result;
        ExplorerRestarter.Stage = startupFixed ? "準備しています" : "制限を取り除いています";
        var notice = new WorkingNotice(startupFixed ? "固定しています" : "解除しています");
        notice.Show();
        try
        {
            result = await SetStartupFixedCoreAsync(startupFixed, investigation);
        }
        finally
        {
            ExplorerRestarter.Stage = null;
            notice.Dispose();
            _isBusy = false;
            setBusy(null);
        }
        ShowInvestigationMark();
        if (result != null)
            ShowInFront(result, MessageBoxButtons.OK, MessageBoxIcon.Information, "fix result");
        RefreshPage();
    }

    /// <summary>保存できたら結果のお知らせの文を、できなければ null を返す。</summary>
    private async Task<string?> SetStartupFixedCoreAsync(bool startupFixed, bool investigation)
    {
        var current = AdminPolicy.Load() ?? new AdminPolicy();
        if (startupFixed)
            current.ManagedAccount = AccountRole.CurrentAccountName;
        current.StartupFixed = startupFixed;
        // Windowsの制限は固定と一緒に実際に止め、解除で取り除く（2026-12-17利用者合意）。
        current.RestrictionEnforced = startupFixed;
        current.InvestigationMode = startupFixed && investigation;
        current.PasswordClearApprovedFor = startupFixed ? current.ManagedAccount : null;
        if (await SavePolicyAsync(current, startupFixed ? "起動の固定" : "起動の固定の解除"))
        {
            ExecutionLogger.Info($"MainForm: 起動の固定 startupFixed={startupFixed} managed={current.ManagedAccount}");
            if (startupFixed)
            {
                InvestigationChoice.Clear();
                Watcher.EnsureRunning();
            }
            var saved = AdminPolicy.Load();
            // Windows の制限が外れたことまで確かめられたときだけ「解除しました」と出す（2026-12-22）。
            string head = startupFixed ? "固定しました。"
                : !AppLockerRestriction.IsReleased(saved) ? "解除しきれていません。Windowsの制限がまだ残っています。"
                : WorkRangeFixer.ReadMarks().Count > 0 ? "解除しきれていません。フォルダーの守りがまだ残っています。"
                : UserRangeFixer.ReadMarks().Count > 0 ? "解除しきれていません。サイト・ダウンロード・USBメモリーの制限がまだ残っています。"
                : "解除しました。";
            string text = (head + "\n\n" +
                BootSignInFixer.Describe(saved) + "\n\n" + TaskbarLayoutFixer.Describe(saved) + "\n\n" +
                AppLockerRestriction.Describe(saved) + "\n\n" +
                (WorkRangeFixer.Describe(saved) is { Length: > 0 } range ? range + "\n\n" : "") + SharedFolderFixer.Describe(saved)).TrimEnd();
            // 解除では、タスクバーの見た目に触れない。元の状態で使うときはプロファイルの初期化を案内する（2026-12-18利用者合意）。
            if (!startupFixed)
            {
                // システムログ記録は止めない（解除のあとの再起動まで残すため。2026-12-25利用者合意）。
                text = head + "\n\nPCを再起動してください。サインアウトなどの隠した表示は、再起動のあとに戻ります。" + text[head.Length..];
                text += "\n\nタスクバーの見た目は、固定したときのまま残っています。" +
                        "このアカウントを元の状態で使うときは、プロファイルの初期化をおすすめします。" +
                        "プロファイルの初期化は、管理者のアカウントでサインインし、DesktopCTL の「利用アカウント」の画面から行ってください（インストーラーからも行えます）。";
            }
            return text;
        }
        return null;
    }

    // ===== 利用者のアカウント：記録の状況（閲覧のみ） =====

    private Control BuildUserViewPage()
    {
        var page = NewPage("記録の状況");
        AddRow(page, Note("この画面は閲覧専用です。設定の変更は管理者が行います。"));

        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        bool isTarget = string.Equals(policy?.ManagedAccount, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase);
        string startupText = policy?.StartupFixed != true
            ? "固定されていません（通常のWindowsの起動）"
            : isTarget
                ? "固定中：このアカウントでPCを起動するたびに、下の画面を再現します"
                : $"固定中：対象は {policy.ManagedAccount} です（このアカウントは対象外）";
        AddRow(page, Note("起動：" + startupText, gray: false));
        AddRow(page, Note("Windowsの制限：" + AppLockerRestriction.ModeLabel(policy) +
                          (isTarget ? string.Empty : "（このアカウントは対象外）"), gray: false));
        if (isTarget && policy!.IsRangeActive && policy.HasRange && policy.RangeSentence.Length > 0)
            AddRow(page, Note("仕事の範囲：\n" + policy.RangeSentence, gray: false));

        AddRow(page, Heading(record != null
            ? $"記録した画面（記録日時 {record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件）"
            : "記録した画面：なし"));
        var list = AddRow(page, EntryList(), fill: true);
        if (record != null)
            FillEntryList(list, record.Entries);

        // 固定中の知らせの控え。撮り忘れても、同じ知らせをもう一度出して撮れる（2026-12-28利用者合意）。
        var notices = NoticeLog.Read().Where(n => n.Account.Equals(AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase)).ToList();
        AddRow(page, Heading($"お知らせの記録（{notices.Count} 件）"));
        var noticeList = AddRow(page, NoticeList(notices));
        noticeList.Dock = DockStyle.Top;
        noticeList.Height = 140;
        var btnAgain = PageButton("選んだお知らせをもう一度出す", 230);
        btnAgain.Enabled = false;
        noticeList.SelectedIndexChanged += (_, _) => btnAgain.Enabled = noticeList.SelectedItems.Count == 1;
        void Again()
        {
            if (noticeList.SelectedItems.Count != 1) return;
            using var form = new NoticeForm((NoticeLog.Entry)noticeList.SelectedItems[0].Tag!, quiet: false);
            form.ShowDialog(this);
        }
        btnAgain.Click += (_, _) => Again();
        noticeList.DoubleClick += (_, _) => Again();
        AddRow(page, ButtonRow(btnAgain));
        return page;
    }

    /// <summary>お知らせの記録の一覧（利用者の「記録の状況」と、管理者の「設定状況」）。</summary>
    private static ListView NoticeList(IEnumerable<NoticeLog.Entry> notices)
    {
        var list = new ListView { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
        list.Columns.Add("日時", 130);
        list.Columns.Add("内容", 120);
        list.Columns.Add("アプリ・画面", 200);
        list.Columns.Add("理由", 320);
        list.Columns.Add("アカウント", 100);
        list.Columns.Add("場所", 320);
        foreach (var n in notices)
            list.Items.Add(new ListViewItem(new[] { $"{n.At:yyyy/MM/dd HH:mm}", n.Kind, n.Name, n.Reason.Replace("\n", " "), n.Account, n.Target }) { Tag = n });
        return list;
    }
}
