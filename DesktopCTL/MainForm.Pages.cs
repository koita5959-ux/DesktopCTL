namespace DesktopCTL;

/// <summary>
/// 本体の画面（左にカテゴリーのメニュー、右に内容）。2026-12-16利用者合意。
/// ・管理者のアカウント：利用アカウント／設定状況（見るだけ）
/// ・利用者のアカウントで管理者指定起動済み：画面の記録／許可範囲（起動アカウントの選択を含む）／起動の固定／試して直す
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
    /// <summary>上の帯の「次にすること」（MainForm.NextStep.cs）。</summary>
    private Label _lblNext = null!;
    /// <summary>この画面で固定を解除して、まだ再起動していないか。</summary>
    private bool _releasedNow;

    private void BuildWindow()
    {
        Text = Program.DisplayName;
        // 中身の多い画面に合わせて広げない。広げるのは利用者の任意（2027-01-01利用者）。
        Size = new Size(1040, 680);
        MinimumSize = new Size(860, 560);
        StartPosition = FormStartPosition.CenterScreen;
        // モニターが小さいときは、タスクバーに隠れない大きさにして中央へ置く。
        Load += (_, _) =>
        {
            var area = Screen.FromControl(this).WorkingArea;
            if (Width <= area.Width && Height <= area.Height) return;
            Size = new Size(Math.Min(Width, area.Width), Math.Min(Height, area.Height));
            Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        };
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
        _nav.SelectedIndexChanged += (s, e) =>
        {
            if (!StaysForUnsaved()) ShowPage(_nav.SelectedIndex);
        };

        _content = new Panel { Dock = DockStyle.Fill, Padding = new Padding(20, 16, 20, 16) };

        _lblNext = new Label
        {
            Dock = DockStyle.Top, Height = 44, Visible = false, UseMnemonic = false, TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(20, 0, 12, 0), BackColor = Color.FromArgb(0xFF, 0xF4, 0xD6), Font = new Font(Font, FontStyle.Bold)
        };

        Controls.Add(_content);
        Controls.Add(_lblNext);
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
            _pages.Add(("画面の記録", BuildRecordPage));
            _pages.Add((StartupTitle, BuildStartupPage));
            _pages.Add(("アプリの許可", () => new AppPermissionPanel(async p =>
            {
                p.Before = null;   // 古い形へ戻して、今の設定と食い違うのを防ぐ。
                bool saved = await SavePolicyAsync(p, "アプリの許可");
                UpdateReviewMarks();
                return saved;
            })));
            _pages.Add(("仕事の範囲", BuildWorkRangePage));
            _pages.Add(("起動の固定", BuildFixPage));
            _pages.Add((TryFixTitle, BuildTryFixPage));
            _pages.Add((NotePageTitle, BuildNotePage));
            var active = AdminPolicy.LoadActive();
            _lblAccount.Text = $"利用者のアカウント（{account}）　管理者指定起動中" +
                (AdminPolicy.WhyBlocked(account, active) == null ? string.Empty : $"　※{active!.ManagedAccount} で{(active.StartupFixed ? "固定中" : "試し中")}のため、変えられません");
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
            // 固定中に管理者指定起動したときは、「試して直す」を最初に開く。
            _nav.SelectedIndex = !_isAdminAccount && SetupProgress.IsFixedHere(AdminPolicy.Load()) ? _pages.FindIndex(p => p.Title == TryFixTitle) : 0;
        else
            ShowPage(0);
        ExecutionLogger.Info($"MainForm: 画面を表示 account={account} adminAccount={_isAdminAccount} unlocked={_adminUnlocked}");
    }

    /// <summary>「アプリの許可」か「スタートアップ」に保存していない変更があれば、移る前に知らせる。移らないなら、選択を元の画面へ戻して true（2026-12-29利用者合意）。</summary>
    private bool StaysForUnsaved()
    {
        if (_currentPage < 0 || _nav.SelectedIndex < 0 || _nav.SelectedIndex == _currentPage) return false;
        bool startup = _pages[_currentPage].Title == StartupTitle && _startupChoices.Count > 0;
        if (!startup && _content.Controls.OfType<AppPermissionPanel>().FirstOrDefault() is not { HasUnsaved: true })
            return false;
        bool leaves = MessageBox.Show(this, $"「{_pages[_currentPage].Title}」は、まだ保存していません。\nこのまま移ると、{(startup ? "選んだ内容" : "変えたチェック")}は消えます。\n\n保存しないで移りますか？",
            Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        ExecutionLogger.Info($"MainForm: {_pages[_currentPage].Title}を保存していないと知らせた 移る={leaves}");
        if (leaves) return false;
        _nav.SelectedIndex = _currentPage;
        return true;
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

        // ボタンの色を「次にすること」に合わせるため、画面を作る前に決める。
        UpdateReviewMarks();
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
        // 開いた直後の狭い幅で決まった高さが残り、収まる画面にもスクロール棒が出るため、今の幅で測りなおす。
        if (page is TableLayoutPanel { AutoScroll: true, VerticalScroll.Visible: true } table)
        {
            table.AutoScroll = false;
            // 縦の棒が要る画面は、棒の分だけ狭い幅で並べる。そうしないと横の棒まで出る。
            int bar = table.GetPreferredSize(new Size(table.Width, 0)).Height > table.Height ? SystemInformation.VerticalScrollBarWidth : 0;
            table.Padding = new Padding(0, 0, bar, 0);
            table.AutoScroll = true;
            table.Padding = Padding.Empty;
        }
        if (SkipsLaunchTest(from, _pages[index].Title)) BeginInvoke(TellLaunchTestFirst);
    }

    /// <summary>「画面の記録」から、起動テストが要る先の画面へ進んだか。</summary>
    internal static bool SkipsLaunchTest(string from, string to) =>
        from is "画面の記録" or StartupTitle &&
        to is "アプリの許可" or "仕事の範囲" or "起動の固定";

    /// <summary>起動テストがまだなら、先に行うよう知らせる（2026-12-28利用者の依頼。画面の中の案内だけでは伝わらなかった）。画面はそのまま見られる。</summary>
    private void TellLaunchTestFirst()
    {
        if (AdminPolicy.Load()?.StartupFixed == true || LoadRecord() is not { } record ||
            SetupProgress.LaunchTestDone(record)) return;
        ExecutionLogger.Info("MainForm: 起動テストがまだだと知らせる");
        MessageBox.Show(this, "今の記録では、まだ「起動テスト」をしていません。\n\n" +
                              "左の「画面の記録」に戻り、「起動テスト」を済ませてください。\n" +
                              "PCの状況も、このときに確かめます。済むまで、固定はできません。\n「アプリの許可」の「関連チェック」も押せません。\n前に保存した許可にアプリを足すことだけは、このままでもできます。",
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
        _reviewPages = _pages.Select(p => p.Title).Where(t => SetupProgress.NeedsReview(policy, record, t)).ToHashSet();
        _newStartup = CountNewStartup(policy);
        _newNotices = SetupProgress.CanFixHere(policy) ? NewNotices(policy!, TrialsHere()).Count(i => i.Finding <= Finding.Check) : 0;
        UpdateNextStep(policy, record);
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
        string mark = _reviewPages.Contains(title) ? "見直し" : title == TryFixTitle && _newNotices > 0 ? $"新しい {_newNotices}件" : title == StartupTitle && _newStartup > 0 ? $"新しい {_newStartup}件" : string.Empty;
        if (mark.Length == 0) return;
        int left = textBounds.Left + TextRenderer.MeasureText(e.Graphics, title, font).Width;
        using var small = new Font(Font.FontFamily, Font.Size - 0.75F);
        TextRenderer.DrawText(e.Graphics, mark, small, new Rectangle(left, e.Bounds.Top, e.Bounds.Right - left, e.Bounds.Height), ForbidColor,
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
            StartSystemLogIfNeeded();
            await PrepareShareAsync(helper);
            RebuildNavigation();
        }
        finally
        {
            _btnUnlock.Enabled = true;
        }
    }

    /// <summary>
    /// 固定する前に、共有フォルダーと入口を用意する（2027-01-01利用者。共有を使う仕事も、一度の流れで記録できるようにするため）。
    /// まだ画面を記録していなければ、共有を開いて見せる。用意できなくても、先へは進める。
    /// </summary>
    private async Task PrepareShareAsync(AdminHelper helper)
    {
        string account = AccountRole.CurrentAccountName, path = SharedFolderFixer.FolderPath(account);
        if (_isAdminAccount || AdminPolicy.LoadActive()?.StartupFixed == true || AdminPolicy.WhyBlocked(account, AdminPolicy.LoadActive()) != null) return;
        if (await Task.Run(() => helper.PrepareShare(account)) is { } problem)
        {
            MessageBox.Show(this, problem + "\n\n共有フォルダーは、固定したときに、もう一度用意します。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        // 左の一覧が変わったことを、エクスプローラーへ知らせる（SHCNE_ASSOCCHANGED）。
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
        if (LoadRecord() == null && Directory.Exists(path)) OpenSharedFolder(path);
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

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
            string app = AppNames.Of(entry);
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
    /// <summary>画面の記録（アカウントごと）。何も渡さなければ、今のアカウントの分。</summary>
    private static Profile? LoadRecord(string? account = null)
    {
        var record = RestoreStateStore.Load(RecordPath(account ?? AccountRole.CurrentAccountName), RestoreStateStore.SnapshotProfileName);
        return record;
    }

    private static string RecordPath(string account) => AccountStore.ReadPath(account, AccountStore.RecordFile);

    // ===== 1. 画面の記録 =====

    private Control BuildRecordPage()
    {
        var page = NewPage("画面の記録");
        AddRow(page, Note("今の画面を記録します。記録はアカウントごとに1つで、記録しなおすと置き換わります。" +
                          "起動を固定すると、起動アカウントでPCを起動するたびにこの画面を再現します。\n" +
                          "「起動テスト」は、開いているウィンドウを閉じて記録した画面を開きなおし、元どおりに戻るかを確かめます。\n" +
                          "画面を整える → 記録する → 起動テスト を、思いどおりに開くまで繰り返してください。起動のときに何も開かないPCでも、何も開いていない状態を記録して行います。", gray: false));
        var summary = AddRow(page, Note(string.Empty, gray: false));
        var list = AddRow(page, EntryList(), fill: true);

        var btnRecord = PageButton(RecordButton, 200);
        btnRecord.Click += async (s, e) =>
        {
            if (StopIfBlocked(AccountRole.CurrentAccountName)) { RefreshPage(); return; }
            btnRecord.Enabled = false;
            try { await RecordScreenAsync(); }
            finally { RefreshPage(); }
        };
        var btnTest = PageButton(LaunchTestPurpose, 150);
        btnTest.Click += async (s, e) => await RunLaunchTestAsync();
        Guide(btnRecord, IsNext(SetupProgress.Record, RecordButton));
        Guide(btnTest, IsNext(SetupProgress.Record, LaunchTestPurpose));
        // 済んだかどうかは、押したあとに目に入るボタンの右に出す（2026-12-23利用者の指示）。
        var next = new Label { Dock = DockStyle.Fill, Height = 54, TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(8, 0, 0, 0) };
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
        // 記録はアカウントごと。ほかのアカウントを固定している間は、見るだけ。
        string? blocked = AdminPolicy.WhyBlocked(AccountRole.CurrentAccountName, AdminPolicy.LoadActive());
        var record = LoadRecord();
        if (blocked != null)
        {
            if (record != null) FillEntryList(list, record.Entries);
            btnRecord.Enabled = btnTest.Enabled = false;
            summary.Text = record == null ? "記録はまだありません。"
                : $"記録日時 {record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件";
            next.Text = blocked.Replace("\n\n", "\n");
        }
        else if (record != null)
        {
            summary.Text = $"記録日時 {record.UpdatedAt:yyyy/MM/dd HH:mm:ss}　ウィンドウ {record.Entries.Count} 件";
            FillEntryList(list, record.Entries);
            // 結果が1件もないもの（許可範囲で確かめただけ）は、起動テストは未実施として出す。
            var test = LaunchTestRecord.LoadFor(record);
            ShowTestResults(list, summary, test?.Done == true ? test : null);
            // 次にすることは、上の帯に1つだけ出す。ここでは、済んだかどうかだけを言う。
            next.Text = test is not { Done: true } ? "記録しました。「起動テスト」がまだです。"
                : record.Entries.Count == 0 ? "何も開かない記録です。起動テストも済んでいます。"
                : test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal) == record.Entries.Count ? "記録と起動テストが完了しました。"
                : "記録どおりに開かないものがあります。";
        }
        else
        {
            btnTest.Enabled = false;
            summary.Text = "記録はまだありません。";
            next.Text = $"「{SharedFolderFixer.ShareName(AccountRole.CurrentAccountName)}」に仕事のファイルを入れ、起動時に出したい画面を整えて、「今の画面を記録する」を押してください。";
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
            : $"　起動テスト {test.TestedAt:yyyy/MM/dd HH:mm}（{(test.NothingOpened ? "何も開かないことを確かめました" : $"{list.Items.Count} 件中 {test.Entries.Count(e => e.Result == ReproductionFinalResults.Normal)} 件が記録どおり")}）";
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
        // だれを固定するかは、ここで「固定する」を押して決める。ほかの人を固定している間は断る（2027-01-01利用者）。
        bool leftover = AdminPolicy.HasLeftover(AdminPolicy.LoadActive());

        var fixArea = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Margin = new Padding(0) };
        AddRow(page, fixArea);

        AddRow(page, Heading(isFixed ? "現在：固定中" : "現在：解除中"));
        AddRow(page, Note(string.Join("\n", new[]
        {
            "起動アカウント：" + (isFixed
                ? policy!.ManagedAccount
                : currentIsAdmin
                    ? "（管理者のアカウントでは固定できません。利用者のアカウントで「管理者指定起動」して行ってください）"
                    : $"{currentAccount}（このアカウントで固定します）"),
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
                : Directory.Exists(SharedFolderFixer.FolderPath(currentAccount))
                    ? $"{SharedFolderFixer.FolderPath(currentAccount)}（ほかのパソコンからは、固定したときにつなげるようになります）"
                    : "なし（固定したときに作ります）")
        }), gray: false));
        AddRow(page, Note("※固定すると、起動アカウントのパスワードを空にして自動でサインインさせ、起動するOSをこのWindowsに決め、高速スタートアップをオフにし、ユーザーの切り替えを隠します。" +
                          "起動アカウントでは、Ctrl+Alt+Del の画面とスタートメニューから、サインアウト・ロック・パスワードの変更も隠します（シャットダウンと再起動は使えます）。" +
                          "起動アカウントのタスクバーは、記録した画面のアプリと DesktopCTL・「元の画面に戻す」・「すべて閉じる」だけにします（記録しなおすと作り直します）。" +
                          "固定と保存のとき、エクスプローラーを起動しなおすため、画面が一瞬ちらつきます。" +
                          "アプリの許可はWindowsの制限（AppLocker）へ書き込み、起動アカウントでは記録したアプリとWindowsの中だけが動きます" +
                          "（コマンド プロンプト・設定・タスク マネージャーなどは止まります）。" +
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

        // 押しても断るときは、押せない見た目にする。理由は「固定する前の確認」と、上の「次にすること」に出る。
        string? conflict = isFixed ? null : DescribeRangeConflicts(policy, record);
        bool canFix = !isFixed && !currentIsAdmin && conflict == null && SetupProgress.LaunchTestDone(record) && AdminPolicy.WhyBlocked(currentAccount, AdminPolicy.LoadActive(), enforcing: true) == null;
        var btnFix = PageButton(FixButton, 150);
        btnFix.Enabled = canFix;
        Guide(btnFix, canFix && _next?.CanFix == true);
        btnFix.Click += async (s, e) =>
        {
            if (currentIsAdmin)
            {
                MessageBox.Show(this,
                    "管理者のアカウントは起動アカウントにできません。\n利用者のアカウントで「管理者指定起動」して固定してください。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (StopIfBlocked(currentAccount, enforcing: true)) { RefreshPage(); return; }
            if (record == null)
            {
                MessageBox.Show(this, "固定するには、画面の記録が必要です。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // 「画面の記録 → 起動テスト」は、固定のための必須の手順（2027-01-02利用者の決定）。
            if (!SetupProgress.LaunchTestDone(LoadRecord()))
            {
                ExecutionLogger.Info("MainForm: 起動テストがまだのため、固定を断った");
                MessageBox.Show(this, "今の記録では、まだ「起動テスト」をしていないため、固定できません。\n\n左の「画面の記録」で「起動テスト」を済ませてください。",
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
            SignInItems.Log("固定する前", SignInItems.Read(), AdminPolicy.Load(), LoadRecord());
            // 足りない所は止めずに知らせる（企画_仕事の範囲 4-3）。
            var missing = SetupProgress.BeforeFixing(AdminPolicy.Load(), LoadRecord()).Where(c => c.Warn).Select(c => $"・{c.Name}：{c.Word}（{c.Text}）").ToList();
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
                    "続けますか？",
                    Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2)
                != DialogResult.Yes)
                return;
            await SetStartupFixedAsync(true, setBusy);
        };
        var btnRelease = PageButton(ReleaseButton, 150);
        btnRelease.Enabled = isFixed || leftover;
        Guide(btnRelease, IsNext("起動の固定", ReleaseButton));
        btnRelease.Click += async (s, e) => await SetStartupFixedAsync(false, setBusy);
        // 固定の仕上がりを、開いているアプリを丁寧に閉じてから再起動して確かめる（MainForm.Restart.cs）。
        var btnRestart = PageButton(RestartButton, 150);
        // 固定する前の再起動は手順にない（2027-01-02利用者）。解除したあとは、表示を戻すために使う。
        bool canRestart = isFixed || _releasedNow;
        btnRestart.Enabled = canRestart;
        Guide(btnRestart, IsNext("起動の固定", RestartButton) || !isFixed && _releasedNow);
        btnRestart.Click += async (s, e) => await RestartWithConfirmationAsync(setBusy);
        if (!isFixed)
        {
            fixArea.Controls.Add(Heading("固定する前の確認"));
            fixArea.Controls.Add(FixCheckList(SetupProgress.BeforeFixing(policy, record)));
            var signIn = SignInItems.Stopped(SignInItems.Read(), policy);
            if (SignInItems.Risk(signIn, record) is { } risk)
            {
                var warn = NoticeLabel();
                warn.Text = risk + "\n仕事のファイルを共有フォルダーに置いて記録しなおすと、この心配はなくなります。";
                warn.Visible = true;
                fixArea.Controls.Add(warn);
            }
            if (SignInItems.Describe(signIn) is { Length: > 0 } stops) fixArea.Controls.Add(Note(stops, gray: false));
        }
        if (conflict != null)
        {
            var notice = NoticeLabel();
            notice.Text = "記録と合わない所があるため、固定できません。\n\n" + conflict + "\n「記録に合わせる」を押すと、ぶつかっている決まりだけを外します。ほかの決まりは変わりません。";
            notice.Visible = true;
            var btnFit = PageButton(FitButton, 150);
            Guide(btnFit, true);
            btnFit.Click += async (_, _) =>
            {
                btnFit.Enabled = false;
                await FitRangeToRecordAsync();
                RefreshPage();
            };
            fixArea.Controls.Add(notice);
            fixArea.Controls.Add(ButtonRow(btnFit));
        }
        if (!isFixed) fixArea.Controls.Add(Note(PcState.Announce, gray: false));
        fixArea.Controls.Add(ButtonRow(btnFix, btnRestart, btnRelease));
        fixArea.Controls.Add(lblBusy);
        setBusy = message =>
        {
            bool busy = message != null;
            btnFix.Enabled = !busy && canFix;
            btnRestart.Enabled = !busy && canRestart;
            btnRelease.Enabled = !busy && (isFixed || leftover);
            _nav.Enabled = !busy;
            UseWaitCursor = busy;
            lblBusy.Text = message ?? string.Empty;
            lblBusy.Visible = busy;
            lblBusy.Refresh();
        };
        return page;
    }

    private static Color StateColor(SetupProgress.Check c) => c.State switch
    {
        SetupProgress.State.Done => UsableColor,
        SetupProgress.State.Wrong => ForbidColor,
        SetupProgress.State.NotNeeded => UndecidedColor,
        _ => c.Optional ? UndecidedColor : ReadOnlyColor
    };

    private ListView FixCheckList(List<SetupProgress.Check> checks)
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
            item.SubItems.Add(c.Word, StateColor(c), list.BackColor, bold);
            item.SubItems.Add(c.Text);
            list.Items.Add(item);
        }
        return list;
    }

    private async Task SetStartupFixedAsync(bool startupFixed, Action<string?> setBusy)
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
            result = await SetStartupFixedCoreAsync(startupFixed);
        }
        finally
        {
            ExplorerRestarter.Stage = null;
            notice.Dispose();
            _isBusy = false;
            setBusy(null);
        }
        if (result != null)
            ShowInFront(result, MessageBoxButtons.OK, MessageBoxIcon.Information, "fix result");
        RefreshPage();
    }

    /// <summary>保存できたら結果のお知らせの文を、できなければ null を返す。</summary>
    private async Task<string?> SetStartupFixedCoreAsync(bool startupFixed)
    {
        // 保存の前にエクスプローラーを終わらせるため、断るときはその前に止める。
        if (startupFixed && StopIfBlocked(AccountRole.CurrentAccountName, enforcing: true)) return null;
        // 解除は、どのアカウントの画面からでも、今固定しているアカウントの設定に対して行う。
        var current = (startupFixed ? AdminPolicy.Load() : AdminPolicy.LoadActive()) ?? new AdminPolicy();
        if (startupFixed)
            current.ManagedAccount = AccountRole.CurrentAccountName;
        // 「スタートアップ」を決めていなければ、今の登録だけを控える。あとから増えたものを見分けるため。
        if (startupFixed && current.Startup?.ByHand != true)
        {
            var pending = current.Startup?.Pending ?? new();
            current.Startup = NewStartupChoice(byHand: false);
            current.Startup.Pending = pending;
            current.Startup.Allowed = current.Apps.Where(a => a.Allowed).Select(a => StartupPlan.KeyOf(a.Key)).Distinct().ToList();
        }
        current.StartupFixed = startupFixed;
        // Windowsの制限は固定と一緒に実際に止め、解除で取り除く（2026-12-17利用者合意）。
        current.RestrictionEnforced = startupFixed;
        current.PasswordClearApprovedFor = startupFixed ? current.ManagedAccount : null;
        if (await SavePolicyAsync(current, startupFixed ? "起動の固定" : "起動の固定の解除"))
        {
            ExecutionLogger.Info($"MainForm: 起動の固定 startupFixed={startupFixed} managed={current.ManagedAccount}");
            _releasedNow = !startupFixed;
            if (startupFixed)
                Watcher.EnsureRunning();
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
        var notices = NoticeLog.Read().Where(n => n.Kind != NoticeLog.KindBack && n.Account.Equals(AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase)).ToList();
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
