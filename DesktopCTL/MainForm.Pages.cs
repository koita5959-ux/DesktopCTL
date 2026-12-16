namespace DesktopCTL;

/// <summary>
/// 本体の画面（左にカテゴリーのメニュー、右に内容）。2026-12-16利用者合意。
/// ・管理者のアカウント（または管理者指定起動済み）：画面の記録／起動アカウント／許可範囲／起動の固定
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
    // 「状況」で最後に取得した現在の状況（ページを切り替えるたびに取り直さないため）。
    private List<ProfileEntry>? _lastCapturedEntries;
    private DateTime _lastCapturedAt;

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
    }

    /// <summary>アカウントの種類に合わせて、メニューと上部の表示を作り直す。</summary>
    private void RebuildNavigation()
    {
        _pages.Clear();
        string account = AccountRole.CurrentAccountName;
        if (CanManage)
        {
            _pages.Add(("画面の記録", BuildRecordPage));
            _pages.Add(("起動アカウント", BuildAccountPage));
            _pages.Add(("許可範囲", () => new AppPermissionPanel(p => SavePolicyAsync(p, "許可範囲"))));
            _pages.Add(("起動の固定", BuildFixPage));
            _lblAccount.Text = _isAdminAccount
                ? $"管理者のアカウント（{account}）"
                : $"利用者のアカウント（{account}）　管理者指定起動中";
        }
        else
        {
            _pages.Add(("記録の状況", BuildUserViewPage));
            _lblAccount.Text = $"利用者のアカウント（{account}）　閲覧のみ";
        }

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

    private void ShowPage(int index)
    {
        if (index < 0 || index >= _pages.Count || index == _currentPage)
            return;
        _currentPage = index;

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
    }

    /// <summary>今のページを作り直す（保存などで内容が変わったとき）。</summary>
    private void RefreshPage()
    {
        int index = _currentPage;
        _currentPage = -1;
        ShowPage(index);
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
                          "起動を固定すると、起動アカウントでPCを起動するたびにこの画面を再現します。", gray: false));
        var summary = AddRow(page, Note(string.Empty, gray: false));
        var list = AddRow(page, EntryList(), fill: true);

        var btnRecord = PageButton("今の画面を記録する", 200);
        btnRecord.Click += async (s, e) =>
        {
            btnRecord.Enabled = false;
            try { await RecordScreenAsync(); }
            finally { RefreshPage(); }
        };
        AddRow(page, ButtonRow(btnRecord));

        void ShowCaptured(List<ProfileEntry> entries, DateTime at)
        {
            summary.Text = $"記録はまだありません。今の画面の状況（{at:yyyy/MM/dd HH:mm:ss} 取得、ウィンドウ {entries.Count} 件）";
            FillEntryList(list, entries);
        }

        // 記録があれば記録を、なければ今の画面の状況を取得して表示する（2026-12-16利用者合意）。
        var record = LoadRecord();
        if (record != null)
        {
            summary.Text = $"記録日時 {record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件";
            FillEntryList(list, record.Entries);
        }
        else if (_lastCapturedEntries != null)
        {
            ShowCaptured(_lastCapturedEntries, _lastCapturedAt);
        }
        else
        {
            summary.Text = "記録がないため、今の画面の状況を取得します…";
            BeginInvoke(async () =>
            {
                var entries = await CaptureCurrentStatusAsync();
                if (entries == null || list.IsDisposed)
                    return;
                _lastCapturedEntries = entries;
                _lastCapturedAt = DateTime.Now;
                ShowCaptured(entries, _lastCapturedAt);
            });
        }
        return page;
    }

    // ===== 2. 起動アカウント =====

    private Control BuildAccountPage()
    {
        var page = NewPage("起動アカウント");
        AddRow(page, Note("記録した画面と許可範囲で起動させるアカウントを選びます。" +
                          "候補は、サインイン画面に出るアカウントです。", gray: false));

        var policy = AdminPolicy.Load();
        var accounts = AccountRole.ListSignInAccounts();
        var group = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Margin = new Padding(0, 4, 0, 8)
        };
        foreach (var (name, isAdmin) in accounts)
        {
            group.Controls.Add(new RadioButton
            {
                Text = isAdmin ? $"{name}（管理者）" : name,
                Tag = name,
                AutoSize = true,
                Checked = string.Equals(name, policy?.ManagedAccount, StringComparison.OrdinalIgnoreCase),
                Margin = new Padding(0, 0, 0, 6)
            });
        }
        if (accounts.Count == 0)
            group.Controls.Add(Note("サインイン画面のアカウントを読めませんでした。ログを確認してください。"));
        AddRow(page, group);

        var btnSave = PageButton("保存", 120);
        btnSave.Click += async (s, e) =>
        {
            var selected = group.Controls.OfType<RadioButton>().FirstOrDefault(r => r.Checked);
            if (selected == null)
            {
                MessageBox.Show(this, "アカウントを選んでください。", Program.DisplayName,
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            var current = AdminPolicy.Load() ?? new AdminPolicy();
            current.ManagedAccount = (string)selected.Tag!;
            if (await SavePolicyAsync(current, "起動アカウントの指定"))
            {
                ExecutionLogger.Info($"MainForm: 起動アカウントを指定 managed={current.ManagedAccount}");
                MessageBox.Show(this, "保存しました。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };
        AddRow(page, ButtonRow(btnSave));
        return page;
    }

    // ===== 4. 起動の固定 =====

    private Control BuildFixPage()
    {
        var page = NewPage("起動の固定");
        AddRow(page, Note("固定すると、起動アカウントでPCを起動するたびに、記録した画面を再現します。" +
                          "固定は管理者の指定が優先され、管理者だけが解除できます。" +
                          "解除すると、通常のWindowsの起動に戻ります。", gray: false));

        var policy = AdminPolicy.Load();
        var record = LoadRecord();
        bool hasAccount = !string.IsNullOrWhiteSpace(policy?.ManagedAccount);
        int allowedCount = policy?.Apps.Count(a => a.Allowed) ?? 0;
        bool isFixed = policy?.StartupFixed == true;

        AddRow(page, Heading(isFixed ? "現在：固定中" : "現在：解除中"));
        AddRow(page, Note(string.Join("\n", new[]
        {
            "起動アカウント：" + (hasAccount ? policy!.ManagedAccount : "未指定"),
            "記録した画面：" + (record == null ? "なし" : $"{record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件"),
            "許可範囲：" + (policy == null || policy.Apps.Count == 0 ? "未設定" : $"{allowedCount} 件を許可"),
            "PC起動時の自動起動：" + (StartupRegistration.IsCommonRegistered ? "登録あり" : "登録なし")
        }), gray: false));
        AddRow(page, Note("※許可範囲は保存だけで、許可していないアプリを止める仕組みはまだ働きません。"));

        var btnFix = PageButton("固定する", 150);
        btnFix.Enabled = !isFixed;
        btnFix.Click += async (s, e) =>
        {
            if (!hasAccount || record == null)
            {
                MessageBox.Show(this, "固定するには、起動アカウントの指定と画面の記録が必要です。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            await SetStartupFixedAsync(true);
        };
        var btnRelease = PageButton("解除する", 150);
        btnRelease.Enabled = isFixed;
        btnRelease.Click += async (s, e) => await SetStartupFixedAsync(false);
        AddRow(page, ButtonRow(btnFix, btnRelease));
        return page;
    }

    private async Task SetStartupFixedAsync(bool startupFixed)
    {
        var current = AdminPolicy.Load() ?? new AdminPolicy();
        current.StartupFixed = startupFixed;
        if (await SavePolicyAsync(current, startupFixed ? "起動の固定" : "起動の固定の解除"))
        {
            ExecutionLogger.Info($"MainForm: 起動の固定 startupFixed={startupFixed} managed={current.ManagedAccount}");
            MessageBox.Show(this, startupFixed ? "固定しました。" : "解除しました。", Program.DisplayName,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        RefreshPage();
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

        AddRow(page, Heading(record != null
            ? $"記録した画面（記録日時 {record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件）"
            : "記録した画面：なし"));
        var list = AddRow(page, EntryList(), fill: true);
        if (record != null)
            FillEntryList(list, record.Entries);
        return page;
    }
}
