namespace DesktopCTL;

/// <summary>
/// 「許可範囲」のページ。上部で起動アカウントを選び、そのアカウントが使ってよいアプリを
/// チェックリストで指定する（起動アカウントの選択は独立したページから移した。2026-12-16利用者合意。
/// 対象のアカウントは1つだけ）。
/// ・候補：記録した画面にあるアプリ（最初からチェック）、スタートメニュー（全ユーザー分と
///   このアカウントの分）のショートカット、Windows標準のシステム機能（設定・コントロールパネル等。
///   スタートメニューのショートカットからは拾えないため固定で加える）、「すべてのアプリ」に並ぶストアアプリ
///   （Snipping Tool・電卓などの Windows の機能を含む）
/// ・カテゴリー別の表示と、列見出しの押下による並べ替え（2026-12-16利用者依頼）
/// ・分け方と最初のチェックは AppCatalog（基本の道具は最初から許可、止めるものは最初は許可しない）
/// 許可リストは、起動の固定中に AppLocker へ書く（AdminPolicy.Save → AppLockerRestriction）。
/// </summary>
internal sealed class AppPermissionPanel : UserControl
{
    private const string SourceRemembered = "remembered";
    private const string SourceStartMenu = "startMenu";
    private const string SourceSystem = "system";
    private const string SourceBasic = "basic";
    private const string SourceInstalled = "installed";
    private const string SourceStartup = "startup";
    /// <summary>前の記録にあって、今の記録にはないもの。</summary>
    private const string SourcePast = "past";

    private readonly Func<AdminPolicy, Task<bool>> _savePolicy;

    private readonly string _currentAccount;
    private readonly bool _currentIsAdmin;
    private readonly ListView _list;
    private readonly Label _lblCount;
    private readonly ComboBox _view;
    private readonly ListView _detail;
    private readonly Label _lblDetail;
    private int _sortColumn;
    private bool _sortDescending;

    // 見せ方（2026-12-22利用者合意。案）。チェックはどの見せ方でも共通。カテゴリーは見せ方にとどめ、許可の単位にはしない。
    private const string ViewCategory = "機能別（カテゴリー）";
    private const string ViewApp = "アプリ別（名前の順）";
    private const string ViewLocation = "置き場所別";
    private const int ColumnScope = 4;

    /// <summary>アプリごとの構成（保存済みのものと、この画面で集めた・加えたもの）。保存のときに一緒に書く。</summary>
    private readonly Dictionary<string, AdminPolicy.AllowedApp> _composition = new(StringComparer.OrdinalIgnoreCase);
    // 手順（2026-12-23利用者合意）：①チェック → ②関連チェック（起動テストの結果を使う） → ③保存。②が済むまで保存は押せない。
    // ②は、今の記録で起動テストを済ませるまで押せない（2026-12-23利用者の指示）。
    // 確かめた・保存したときの内容を覚えておき、今の内容と同じかで判断する（変えて元に戻せば、済んだ状態に戻る）。
    private string? _triedContent;
    private string? _savedContent;
    /// <summary>この画面を開いたときの内容（人がまだ何も変えていない状態）。</summary>
    private string _openedContent = string.Empty;
    private DateTime? _triedAt;
    private List<string> _unconfirmed = new();
    /// <summary>記録しなおしたあとに開いたとき、チェックがどう変わったか（なければ空）。</summary>
    private string _reviewNote = string.Empty;
    /// <summary>いま画面に出している内容のもとの設定。</summary>
    private AdminPolicy _policyShown = new();
    private Profile? _record;
    /// <summary>今の記録で行った起動テストの結果（なければ null）。</summary>
    private LaunchTestRecord? _test;
    private DateTime? _recordedAt;
    /// <summary>「起動テスト」で記録どおりに開いたアプリの鍵（関連チェックで確認済みとする）。</summary>
    private readonly HashSet<string> _launchedKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _loading = true;
    private bool _saving;
    private bool _updateQueued;
    private HashSet<string>? _lastAllowed;
    private int _lastStep = -2;
    private readonly Label[] _steps;
    private readonly Label _lblNext;
    private readonly Font _stepFont;
    private readonly Font _currentStepFont;
    private readonly Button _btnTry;
    private readonly Button _btnSave;
    private readonly Button _btnRescan;
    private readonly Button _btnRemove;

    private sealed record Candidate(string Key, string Name, string Source, string DisplayPath, string Category);

    public AppPermissionPanel(Func<AdminPolicy, Task<bool>> savePolicy)
    {
        _savePolicy = savePolicy;
        Dock = DockStyle.Fill;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };

        // 起動アカウント（候補はサインイン画面に出るアカウント）。
        var accountRow = new FlowLayoutPanel
        {
            AutoSize = true,
            WrapContents = false,
            Margin = new Padding(0, 0, 0, 8)
        };
        accountRow.Controls.Add(new Label
        {
            Text = "起動アカウント",
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 6, 10, 0)
        });
        // 起動アカウントは選ばず、いま操作しているアカウントにする（2026-12-16利用者合意。設定は
        // 利用者のアカウントで画面を準備し、その場で管理者指定起動して行うため）。
        _currentAccount = AccountRole.CurrentAccountName;
        _currentIsAdmin = AccountRole.IsAdministratorMember(_currentAccount);
        accountRow.Controls.Add(new Label
        {
            Text = _currentIsAdmin
                ? $"{_currentAccount}（管理者）　※管理者のアカウントは起動アカウントにできません。利用者のアカウントで「管理者指定起動」して行ってください。"
                : _currentAccount,
            AutoSize = true,
            Margin = new Padding(0, 6, 0, 0)
        });

        // 手順の説明。今の段階を太字にし、次にすることを下の行に出す。
        _stepFont = new Font("Meiryo UI", 9.75F);
        _currentStepFont = new Font(_stepFont, FontStyle.Bold);
        var stepRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 0, 0, 2) };
        _steps = new[] { "① 使ってよいアプリにチェックを入れる", "② 「関連チェック」で確認する", "③ 「保存」する" }
            .Select(text => new Label { Text = text, AutoSize = true, Font = _stepFont, Margin = new Padding(0, 0, 4, 2) })
            .ToArray();
        for (int i = 0; i < _steps.Length; i++)
        {
            if (i > 0)
                stepRow.Controls.Add(new Label { Text = "→", AutoSize = true, Font = _stepFont, ForeColor = SystemColors.GrayText, Margin = new Padding(0, 0, 4, 2) });
            stepRow.Controls.Add(_steps[i]);
        }
        _lblNext = new Label { AutoSize = true, MaximumSize = new Size(780, 0), Margin = new Padding(0, 0, 0, 4) };
        var guide = new Label
        {
            Text = "許可していないアプリは、起動を固定している間は止まります。",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(16, 6, 0, 0)
        };

        var viewRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 6) };
        viewRow.Controls.Add(new Label { Text = "見せ方", AutoSize = true, Margin = new Padding(0, 6, 8, 0) });
        _view = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
        _view.Items.AddRange(new object[] { ViewCategory, ViewApp, ViewLocation });
        _view.SelectedIndex = 0;
        _view.SelectedIndexChanged += (s, e) => ApplyView();
        viewRow.Controls.Add(_view);
        viewRow.Controls.Add(guide);

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            ShowGroups = true,
            Margin = new Padding(0, 0, 0, 6)
        };
        _list.Columns.Add("アプリ", 230);
        _list.Columns.Add("カテゴリー", 150);
        _list.Columns.Add("見つけた場所", 110);
        _list.Columns.Add("実行ファイル", 380);
        _list.Columns.Add("許可の範囲", 280);
        _list.ColumnClick += (s, e) => SortBy(e.Column);
        _list.ItemCheck += (s, e) => RefuseIfRecorded(e);
        _list.ItemChecked += (s, e) => { UpdateCount(); QueueUpdateSteps(); };
        _list.SelectedIndexChanged += (s, e) => ShowDetail();

        // 付帯機能（2026-12-23利用者合意：手順とは分けて、下部に説明を置く）。
        var extraTitle = new Label
        {
            Text = "補助機能（ふだんは使いません）",
            AutoSize = true,
            Font = new Font(Font, FontStyle.Bold),
            Margin = new Padding(0, 2, 8, 2)
        };
        var extraRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        extraRow.Controls.Add(extraTitle);

        // 選んだアプリの構成（入口のフォルダーと、関連して動くもの）。
        _lblDetail = new Label { AutoSize = true, Margin = new Padding(0, 2, 0, 2), ForeColor = SystemColors.GrayText };
        extraRow.Controls.Add(_lblDetail);
        _detail = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            Margin = new Padding(0, 0, 0, 4)
        };
        _detail.Columns.Add("構成", 440);
        _detail.Columns.Add("通し方", 130);
        _detail.Columns.Add("見つけ方", 160);
        _detail.SelectedIndexChanged += (s, e) => UpdateExtraButtons();
        _btnRescan = new Button { Text = "このアプリを再スキャン", AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right };
        _btnRescan.Click += (s, e) => RescanSelected();
        _btnRemove = new Button { Text = "選んだ構成を外す", AutoSize = true, Anchor = AnchorStyles.Left | AnchorStyles.Right };
        _btnRemove.Click += (s, e) => RemoveSelectedComponent();
        var extras = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(0) };
        extras.Controls.Add(_btnRescan, 0, 0);
        extras.Controls.Add(ExtraNote("アプリを入れなおしたり更新したりしたとき、一緒に通すものを集めなおします。"), 1, 0);
        extras.Controls.Add(_btnRemove, 0, 1);
        extras.Controls.Add(ExtraNote("一緒に通すもののうち、不要なものを選んで外します（アプリ本体は外せません）。"), 1, 1);

        _lblCount = new Label { AutoSize = true, Margin = new Padding(0, 4, 0, 4) };

        _btnTry = new Button
        {
            Text = "関連チェック",
            Size = new Size(150, 32),
            Anchor = AnchorStyles.Right
        };
        _btnTry.Click += (s, e) => TryApps();

        _btnSave = new Button
        {
            Text = "保存",
            Size = new Size(120, 32),
            Anchor = AnchorStyles.Right
        };
        _btnSave.Click += async (s, e) =>
        {
            _saving = true;
            UpdateSteps();
            try { await SaveAsync(); }
            finally
            {
                _saving = false;
                if (!IsDisposed) UpdateSteps();
            }
        };

        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, AutoSize = true, Margin = new Padding(0) };
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        bottom.Controls.Add(_lblCount, 0, 0);
        bottom.Controls.Add(_btnTry, 1, 0);
        bottom.Controls.Add(_btnSave, 2, 0);

        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 84));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(accountRow, 0, 0);
        layout.Controls.Add(stepRow, 0, 1);
        layout.Controls.Add(_lblNext, 0, 2);
        layout.Controls.Add(viewRow, 0, 3);
        layout.Controls.Add(_list, 0, 4);
        layout.Controls.Add(bottom, 0, 5);
        layout.Controls.Add(extraRow, 0, 6);
        layout.Controls.Add(_detail, 0, 7);
        layout.Controls.Add(extras, 0, 8);
        Controls.Add(layout);

        LoadApps();
        _openedContent = ContentOf(CurrentApps());
        _loading = false;
        UpdateSteps();
        // Windows の登録は遅れて終わることがあるため、この画面を開いたときにも見なおす（結果が出たら案内に足す）。
        StoreAppDataFixer.Checked += OnStoreAppDataChecked;
        StoreAppDataFixer.StartIfNeeded(_currentIsAdmin);
    }

    private void OnStoreAppDataChecked()
    {
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(() => { if (!IsDisposed) UpdateSteps(); });
        }
        catch (InvalidOperationException) { } // 画面を閉じるのと重なった。
    }

    /// <summary>許可しているのに、Windows 側の準備ができておらず開けないストアアプリの知らせ（なければ空）。</summary>
    private string UnreadyNote()
    {
        var names = _list.CheckedItems.Cast<ListViewItem>().Where(i => StoreAppDataFixer.IsUnready(((Candidate)i.Tag!).Key)).Select(i => i.Text).ToList();
        return names.Count == 0 ? string.Empty
            : "※ Windows 側の準備ができていないため、開けないアプリがあります：" + string.Join("、", names) +
              "\nしばらく待つか、PCを再起動してから、この画面を開きなおしてください。";
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) StoreAppDataFixer.Checked -= OnStoreAppDataChecked;
        base.Dispose(disposing);
        if (disposing)
        {
            _currentStepFont.Dispose();
            _stepFont.Dispose();
        }
    }

    private static Label ExtraNote(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Anchor = AnchorStyles.Left,
        ForeColor = SystemColors.GrayText
    };

    // ===== 手順 =====

    /// <summary>許可するアプリとその構成を、比べられる形にする（許可していないものは固定に影響しないため入れない）。</summary>
    private static string ContentOf(IEnumerable<AdminPolicy.AllowedApp> apps) =>
        string.Join("\n", apps.Where(a => a.Allowed)
            .Select(a => (a.Key + "|" + string.Join("|", a.Components.Select(c => c.Kind + ":" + c.Path)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase))).ToUpperInvariant())
            .OrderBy(x => x, StringComparer.Ordinal));

    /// <summary>
    /// 変えたか、関連チェックを済ませたのに、まだ保存していないか。別の画面へ移ると消えるため、移る前に知らせる
    /// （2026-12-29利用者合意。実機で、付けたチェック11件が何も知らせずに消えた）。
    /// </summary>
    public bool HasUnsaved
    {
        get
        {
            if (_loading || _saving) return false;
            string content = ContentOf(CurrentApps());
            return content != _savedContent && (content != _openedContent || content == _triedContent);
        }
    }

    /// <summary>
    /// チェックが変わったあとに段階を合わせる。一覧を画面に出すときは、行を入れている途中でもチェックの知らせが来る
    /// （その時点では行をまだ読めない）ため、入れ終わってから1回だけ行う。
    /// </summary>
    private void QueueUpdateSteps()
    {
        if (_loading || _updateQueued || !IsHandleCreated) return;
        _updateQueued = true;
        BeginInvoke(() =>
        {
            _updateQueued = false;
            if (!IsDisposed) UpdateSteps();
        });
    }

    /// <summary>許可してあり、「仕事の範囲」で「使えない」にもしていないか（Windows は「使えない」を先に見るため、両方あれば止まる）。</summary>
    private static bool AllowedNow(AdminPolicy policy, AdminPolicy.AllowedApp app) =>
        app.Allowed && !AppCatalog.IsDenied(app.Key, policy.Range.DeniedApps);

    /// <summary>
    /// 「許可の範囲」の列。「仕事の範囲」と同じ見方で出す（2026-12-28 利用者の指摘。2つの画面で言うことが食い違わないように）。
    /// </summary>
    private string ScopeText(string key) =>
        AppCatalog.IsDenied(key, _policyShown.Range.DeniedApps) ? "「仕事の範囲」で「使えない」に決めてある"
        : AppCatalog.IsUnder(key, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) &&
          AppCatalog.Judge(_policyShown, new AdminPolicy.AllowedApp { Key = key }).Usable ? "許可がなくても動く（止めるのは「仕事の範囲」）"
        : AppComposition.Describe(_composition.GetValueOrDefault(key), key);

    /// <summary>
    /// 起動テストがまだでも保存してよいか。前に保存した許可に、アプリを足すだけのときに限る（2026-12-28利用者合意。
    /// 画面を記録しなおすと、起動テストをするまで1つも足せなかった）。外すときと、最初の保存は、これまでどおり確かめてから。
    /// </summary>
    private bool CanAddUntested(List<AdminPolicy.AllowedApp> apps)
    {
        if (_test is { Done: true } || AdminPolicy.Load() is not { AppsSavedAt: not null } policy) return false;
        var after = apps.Where(a => a.Allowed).ToList();
        var before = policy.Apps.Where(a => AllowedNow(policy, a)).ToList();
        return after.Any(a => !before.Any(b => b.Key.Equals(a.Key, StringComparison.OrdinalIgnoreCase))) &&
               before.All(b => after.FirstOrDefault(a => a.Key.Equals(b.Key, StringComparison.OrdinalIgnoreCase)) is { } kept
                   ? b.Components.All(c => kept.Components.Any(k => AppComposition.SamePath(k.Path, c.Path)))
                   // 一覧に出していない古い起動口の行は、外したものに数えない（SaveAsync と同じ）。
                   : IsStoreAppAlias(b.Key) && !apps.Any(a => a.Key.Equals(b.Key, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>今の段階を太字にし、次にすることと押せるボタンを合わせる。</summary>
    private void UpdateSteps()
    {
        if (_loading) return;
        string content = ContentOf(CurrentApps());
        bool any = _list.CheckedItems.Count > 0;
        bool tried = any && content == _triedContent;
        bool saved = tried && content == _savedContent;
        bool tested = _test is { Done: true };
        bool adds = CanAddUntested(CurrentApps());
        int current = !any ? 0 : adds ? 2 : !tried ? 1 : saved ? -1 : 2;
        // 開発中の記録：利用者がチェックをどう変え、どの段階へ移ったか。
        var allowed = _list.CheckedItems.Cast<ListViewItem>().Select(i => $"{i.Text}<{((Candidate)i.Tag!).Key}>").ToHashSet();
        if (_lastAllowed == null || !allowed.SetEquals(_lastAllowed) || current != _lastStep)
        {
            var before = _lastAllowed;
            ExecutionLogger.Detail(() => $"AppPermission: 段階={(current < 0 ? "保存済み" : (current + 1).ToString())} 許可={allowed.Count} " +
                (before == null ? $"最初の許可=[{string.Join(", ", allowed)}]"
                    : $"加えた=[{string.Join(", ", allowed.Except(before))}] 外した=[{string.Join(", ", before.Except(allowed))}]"));
            _lastAllowed = allowed;
            _lastStep = current;
        }
        for (int i = 0; i < _steps.Length; i++)
        {
            _steps[i].Font = i == current ? _currentStepFont : _stepFont;
            _steps[i].ForeColor = i == current ? SystemColors.WindowText : SystemColors.GrayText;
        }
        _lblNext.Text = current switch
        {
            0 => "この画面で：使ってよいアプリにチェックを入れてください。",
            1 when !tested => "この画面で：先に、左の「画面の記録」で「起動テスト」を済ませてください。済むと「関連チェック」を押せるようになります。",
            1 => "この画面で：チェックを見直したら、「関連チェック」を押してください。",
            2 when adds => "この画面で：アプリを足すだけなので、「保存」を押せます。「起動テスト」はまだなので、あとで済ませてください。",
            2 => "この画面で：確かめました。「保存」を押してください。",
            _ => "保存してあります。"
        };
        if (_reviewNote.Length > 0 && !saved) _lblNext.Text = _reviewNote + "\n" + _lblNext.Text;
        string unready = UnreadyNote();
        if (unready.Length > 0) _lblNext.Text += "\n" + unready;
        _btnTry.Enabled = any && tested && !_saving;
        _btnSave.Enabled = (tried && !saved || adds) && !_saving;
        MainForm.Guide(_btnTry, _btnTry.Enabled && current == 1);
        // 関連チェックが済んだら「保存」を薄青にして、次に押すものを示す（2026-12-27利用者の依頼）。
        MainForm.Guide(_btnSave, _btnSave.Enabled);
    }

    /// <summary>記録した画面が使うアプリは、外せないようにする（外す前に、同じ理由の文を出す。2026-12-27利用者合意）。</summary>
    private void RefuseIfRecorded(ItemCheckEventArgs e)
    {
        if (_loading || e.NewValue != CheckState.Unchecked || e.CurrentValue != CheckState.Checked) return;
        var c = (Candidate)_list.Items[e.Index].Tag!;
        // 止めるものは、記録した画面にあっても外せる（最初から許可しない決まりのため）。
        if (AppCatalog.IsRestrictedTool(c.Key)) return;
        var before = CurrentApps();
        var after = CurrentApps();
        after[e.Index].Allowed = false;
        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        string? why = RecordConsistency.WhyNeeded(before[e.Index], before, after, policy.Range.DeniedApps, policy.Range.DeniedApps, policy, _record, _test);
        if (why == null) return;
        e.NewValue = CheckState.Checked;
        ExecutionLogger.Info($"AppPermission: 記録と合わないため外せない app={c.Name} why={why}");
        BeginInvoke(() => MessageBox.Show(FindForm(), RecordConsistency.Refusal(why), Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information));
    }

    /// <summary>付帯機能のボタンは、対象を選んだときだけ押せる。</summary>
    private void UpdateExtraButtons()
    {
        _btnRescan.Enabled = SelectedCandidate is { } c && CanScan(c);
        _btnRemove.Enabled = SelectedCandidate != null && _detail.SelectedItems.Count > 0 &&
                             _detail.SelectedItems[0].Tag is AdminPolicy.AppComponent;
    }

    /// <summary>再スキャンで集められるアプリか（ストアアプリはまとめて通り、通せないアプリは集めても使えない）。</summary>
    private static bool CanScan(Candidate c) =>
        c.Key.Contains('\\') && AppLockerRestriction.CannotAllowReason(c.Key) == null;

    // ===== 見せ方 =====

    /// <summary>置き場所の分け方（見せ方だけに使う）。</summary>
    private static string LocationOf(string key)
    {
        if (!key.Contains('\\')) return "ストアアプリ";
        if (AppLockerRestriction.UserLocationReason(key) != null) return "ユーザーのフォルダー（許可できない）";
        string full = Environment.ExpandEnvironmentVariables(key);
        if (AppCatalog.IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return "Windows の中";
        if (AppCatalog.IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
            AppCatalog.IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)))
            return "Program Files（PC全体のインストール先）";
        if (full.StartsWith(@"\\")) return "ネットワーク上";
        return "そのほかのドライブ・フォルダー";
    }

    private void ApplyView()
    {
        string view = _view.SelectedItem as string ?? ViewCategory;
        _list.BeginUpdate();
        _list.Groups.Clear();
        if (view == ViewApp)
        {
            _list.ShowGroups = false;
            _sortColumn = 0;
            _sortDescending = false;
        }
        else
        {
            // 分類の表示へ戻してから分類を付ける。逆の順だと、「アプリ」の並びから切り替えたときに一覧が空になる（2026-12-26 標準_A の実機、写しで再現）。
            _list.ShowGroups = true;
            var groups = new Dictionary<string, ListViewGroup>();
            var order = view == ViewCategory
                ? AppCatalog.CategoryOrder.ToList()
                : new List<string>
                {
                    "Program Files（PC全体のインストール先）", "そのほかのドライブ・フォルダー", "ネットワーク上",
                    "ストアアプリ", "Windows の中", "ユーザーのフォルダー（許可できない）"
                };
            foreach (var name in order)
                _list.Groups.Add(groups[name] = new ListViewGroup(name, name));
            foreach (ListViewItem item in _list.Items)
            {
                var c = (Candidate)item.Tag!;
                string name = view == ViewCategory ? c.Category : LocationOf(c.Key);
                if (!groups.TryGetValue(name, out var g))
                    _list.Groups.Add(groups[name] = g = new ListViewGroup(name, name));
                item.Group = g;
            }
        }
        _list.EndUpdate();
        SortBy(_sortColumn, keepDirection: true);
    }

    // ===== 構成 =====

    private AdminPolicy.AllowedApp CompositionOf(Candidate c)
    {
        if (!_composition.TryGetValue(c.Key, out var app))
            _composition[c.Key] = app = new AdminPolicy.AllowedApp { Key = c.Key, Name = c.Name, Source = c.Source };
        return app;
    }

    private Candidate? SelectedCandidate =>
        _list.SelectedItems.Count == 1 ? (Candidate)_list.SelectedItems[0].Tag! : null;

    private void ShowDetail()
    {
        FillDetail();
        UpdateExtraButtons();
    }

    private void FillDetail()
    {
        _detail.Items.Clear();
        var c = SelectedCandidate;
        if (c == null)
        {
            _lblDetail.Text = "上の一覧でアプリを選ぶと、一緒に使えるようになるもの（構成）が出ます。";
            return;
        }
        var app = CompositionOf(c);
        _lblDetail.Text = $"{c.Name} の構成" +
                          (app.ScannedAt is { } at ? $"（集めた日時 {at:yyyy/MM/dd HH:mm}）" : CanScan(c) ? "（まだ集めていません。再スキャンで集めます）" : string.Empty);
        if (AppLockerRestriction.CannotAllowReason(c.Key) is { } reason)
        {
            _detail.Items.Add(new ListViewItem(new[] { c.Key, "通せない", reason }));
            return;
        }
        if (AppComposition.SafeFolder(c.Key) is { } folder)
            _detail.Items.Add(new ListViewItem(new[] { folder, "フォルダーごと", "入口のフォルダー" }));
        else
            _detail.Items.Add(new ListViewItem(new[] { c.Key, c.Key.Contains('\\') ? "このファイルだけ" : "パッケージごと", "入口" }));
        foreach (var comp in app.Components)
        {
            _detail.Items.Add(new ListViewItem(new[]
            {
                comp.Path,
                comp.Kind == AppComposition.KindFolder ? "フォルダーごと" : "このファイルだけ",
                comp.Source switch
                {
                    AppComposition.SourceInstall => "インストールの情報",
                    AppComposition.SourceObserved => $"動かして見つけた（{comp.AddedAt:MM/dd HH:mm}）",
                    AppComposition.SourceBlocked => $"止められた記録（{comp.AddedAt:MM/dd HH:mm}）",
                    _ => comp.Source
                }
            }) { Tag = comp });
        }
    }

    private void RescanSelected()
    {
        var c = SelectedCandidate;
        if (c == null) return;
        AppComposition.Rescan(CompositionOf(c));
        RefreshScope(c.Key);
        ShowDetail();
        UpdateSteps();
    }

    private void RemoveSelectedComponent()
    {
        var c = SelectedCandidate;
        if (c == null || _detail.SelectedItems.Count == 0 || _detail.SelectedItems[0].Tag is not AdminPolicy.AppComponent comp)
            return;
        CompositionOf(c).Components.Remove(comp);
        ExecutionLogger.Info($"AppPermission: 構成から外す app={c.Name} path={comp.Path}");
        RefreshScope(c.Key);
        ShowDetail();
        UpdateSteps();
    }

    private void RefreshScope(string key)
    {
        foreach (ListViewItem item in _list.Items)
        {
            var c = (Candidate)item.Tag!;
            if (key.Length == 0 || c.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                item.SubItems[ColumnScope].Text = ScopeText(c.Key);
        }
    }

    /// <summary>いまのチェックと構成を、アプリの一覧にする（保存と確かめに使う）。</summary>
    private List<AdminPolicy.AllowedApp> CurrentApps() =>
        _list.Items.Cast<ListViewItem>()
            .Select(i => (Item: i, C: (Candidate)i.Tag!))
            .Select(x =>
            {
                var comp = CompositionOf(x.C);
                return new AdminPolicy.AllowedApp
                {
                    Key = x.C.Key,
                    Name = x.C.Name,
                    Source = x.C.Source,
                    Allowed = x.Item.Checked,
                    Components = comp.Components.ToList(),
                    ScannedAt = comp.ScannedAt
                };
            })
            .ToList();

    /// <summary>許可したアプリのうち、まだ構成を集めていないものを集める。</summary>
    private void ScanUnscanned()
    {
        foreach (ListViewItem item in _list.CheckedItems)
        {
            var c = (Candidate)item.Tag!;
            var app = CompositionOf(c);
            if (app.ScannedAt == null && c.Key.Contains('\\'))
            {
                AppComposition.Rescan(app);
                RefreshScope(c.Key);
            }
        }
    }

    private void TryApps()
    {
        // 構成を集めただけでは、人が変えたことにしない。
        bool changed = HasUnsaved;
        ScanUnscanned();
        if (!changed) _openedContent = ContentOf(CurrentApps());
        UpdateSteps();
        var apps = CurrentApps();
        using var form = new AppTrialForm(apps, AdminPolicy.Load(), _currentAccount, _test, _recordedAt, _launchedKeys);
        var result = form.ShowDialog(FindForm());
        _test = form.Test;
        if (!form.Finished)
            return;
        int added = 0;
        foreach (var (appKey, path, source) in form.Accepted)
        {
            if (!_composition.TryGetValue(appKey, out var app)) continue;
            if (app.Components.Any(c => AppComposition.SamePath(c.Path, path))) continue;
            app.Components.Add(new AdminPolicy.AppComponent
            {
                Path = path,
                Kind = AppComposition.KindFile,
                Source = source,
                AddedAt = DateTime.Now
            });
            added++;
        }
        // 確かめたあとで構成を加えた場合も、確かめた結果を受けたものとして扱う（加えたものは次の確かめで動く）。
        _triedContent = ContentOf(CurrentApps());
        _triedAt = DateTime.Now;
        _unconfirmed = form.Unconfirmed;
        RefreshScope(string.Empty);
        ShowDetail();
        UpdateSteps();
        ExecutionLogger.Info($"AppPermission: 関連チェック result={result} added={added}");
    }

    private void LoadApps()
    {
        var policy = _policyShown = AdminPolicy.Load() ?? new AdminPolicy();
        var candidates =new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        // 許可範囲を保存したあとに画面を記録しなおしていれば、今の記録に合わせなおして出す。人が変えたチェックは残し、
        // 記録とぶつかるものだけ直す（2026-12-27利用者合意。もとは標準の状態に戻していた）。保存するまで実際の設定は変わらない。
        DateTime? recordedAt = null;
        // ストアアプリの起動口（個人用フォルダー）→ そのストアアプリ。以前の版は起動口を別のアプリとして保存していた。
        var aliasOwners = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _launchedKeys.Clear();

        // 1. 記録した画面にあるアプリ。これが最初からチェックの入る側。
        foreach (var (path, name) in new[]
                 {
                     (AccountStore.ReadPath(_currentAccount, AccountStore.RecordFile), RestoreStateStore.SnapshotProfileName)
                 })
        {
            var profile = RestoreStateStore.Load(path, name);
            if (profile == null) continue;
            recordedAt = profile.UpdatedAt;
            _record = profile;
            _test = LaunchTestRecord.LoadFor(profile);
            _recordedAt = profile.UpdatedAt;
            for (int index = 0; index < profile.Entries.Count; index++)
            {
                var entry = profile.Entries[index];
                string key = KeyOf(entry);
                if (IsStoreAppAlias(entry.ProcessPath) && key != entry.ProcessPath)
                    aliasOwners[entry.ProcessPath] = key;
                if (_test?.Entries.Any(e => e.Index == index && e.Result == ReproductionFinalResults.Normal) == true)
                    _launchedKeys.Add(key);
                if (string.IsNullOrEmpty(key) || candidates.ContainsKey(key)) continue;
                string label = !string.IsNullOrWhiteSpace(entry.ApplicationName) ? entry.ApplicationName : entry.ProcessName;
                candidates[key] = new Candidate(key, label, SourceRemembered, entry.ProcessPath, AppCatalog.CategoryOf(key));
            }
        }
        int rememberedCount = candidates.Count;

        // 2. Windows標準のシステム機能（スタートメニューのショートカットからは拾えないものを含む）。
        foreach (var (target, name) in SystemFunctions())
        {
            if (!candidates.ContainsKey(target))
                candidates[target] = new Candidate(target, name, SourceSystem, target, AppCatalog.CategoryOf(target));
        }

        var (storeApps, desktopApps) = EnumerateAllApps();

        // 3. スタートメニュー（全ユーザー分とこのアカウントの分）のショートカット。
        foreach (var folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                     Environment.GetFolderPath(Environment.SpecialFolder.Programs)
                 })
        {
            foreach (var (target, name, iconFile) in EnumerateShortcuts(folder, desktopApps))
            {
                string key = Normalize(target);
                // 以前の版は、アイコン用のファイルをアプリとして保存していた。
                if (iconFile != null) aliasOwners[iconFile] = key;
                if (!candidates.ContainsKey(key))
                    candidates[key] = new Candidate(key, name, SourceStartMenu, key, AppCatalog.CategoryOf(target));
            }
        }

        // 3b. ストアアプリ（「すべてのアプリ」に並ぶもの）。スタートメニューのショートカットを持たないため、
        //     Snipping Tool・電卓・フォトなどの Windows の機能もここで拾う（2026-12-21利用者指示：
        //     一覧には Windows の機能が全部いる）。
        foreach (var (aumid, name) in storeApps)
        {
            if (!candidates.ContainsKey(aumid))
                candidates[aumid] = new Candidate(aumid, name, SourceStartMenu, aumid, AppCatalog.CategoryOf(aumid));
        }

        // 3c. 基本の道具のうち、「すべてのアプリ」に並ばないもの（フォト・文字入力の部品など）。
        foreach (var (key, name) in AppCatalog.InstalledBasicTools())
        {
            if (!candidates.ContainsKey(key))
                candidates[key] = new Candidate(key, name, SourceBasic, key, AppCatalog.CategoryOf(key));
        }

        // 3d. スタートメニューにない従来型のアプリ（Copilot など）。同じフォルダーのアプリが一覧にあれば足さない。
        foreach (var (exe, name, folder) in InstalledApps.Registered())
        {
            string key = Normalize(exe);
            if (candidates.Keys.Any(k => AppCatalog.IsUnder(k, Normalize(folder))) || AppCatalog.CompanionFolder(exe) == null) continue;
            // 同じ名前の別のアプリと取り違えないよう、実行ファイルの名前を添える。
            string label = candidates.Values.Any(c => c.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)) ? $"{name}（{Path.GetFileName(exe)}）" : name;
            candidates[key] = new Candidate(key, label, SourceInstalled, key, AppCatalog.CategoryOf(key));
            ExecutionLogger.Info($"AppPermission: スタートメニューにないアプリを足した name={label} path={exe}");
        }

        // 4. 保存済みの許可にあって、今は見つからないもの（アンインストール等）も残して見せる。
        //    ストアアプリの起動口は、ストアアプリの行と同じものなので出さない（v1.24.14 までの保存に残っている。2026-12-26）。
        foreach (var app in policy.Apps)
        {
            if (!candidates.ContainsKey(app.Key) && (IsStoreAppAlias(app.Key) || aliasOwners.ContainsKey(app.Key)))
                continue;
            if (!candidates.ContainsKey(app.Key))
                candidates[app.Key] = new Candidate(app.Key, app.Name, app.Source == SourceRemembered ? SourcePast : app.Source, app.Key, AppCatalog.CategoryOf(app.Key));
        }

        // 以前の版で保存したもの（保存日時なし）は、設定全体の更新日時で比べる。
        DateTime? appsSavedAt = policy.AppsSavedAt ?? (policy.Apps.Count > 0 ? policy.UpdatedAt : null);
        bool recordedAgain = recordedAt != null && appsSavedAt != null && recordedAt > appsSavedAt;
        var saved = policy.Apps.ToDictionary(a => a.Key, a => AllowedNow(policy, a), StringComparer.OrdinalIgnoreCase);
        // 起動口のほうだけにチェックが入っていた保存は、ストアアプリの許可として引き継ぐ。
        foreach (var (alias, owner) in aliasOwners)
            if (saved.TryGetValue(alias, out bool aliasAllowed) && aliasAllowed)
                saved[owner] = true;
        // 「スタートアップ」で先に「続ける」と決めたもの。最初の保存で、アプリの許可になる。
        if (policy.Apps.Count == 0)
            foreach (var program in policy.Startup?.Pending ?? new())
            {
                if (FixDraft.KeyFor(program, policy.Apps) is not { } found) continue;
                string key = candidates.Keys.FirstOrDefault(k => AppCatalog.IsSameProgram(k, Normalize(found))) ?? Normalize(found);
                if (!candidates.ContainsKey(key)) candidates[key] = new Candidate(key, AppNames.Of(program), SourceStartup, key, AppCatalog.CategoryOf(key));
                saved[key] = true;
            }
        var remembered = candidates.Values.Where(c => c.Source == SourceRemembered).ToList();
        if (recordedAgain)
            saved = KeepHumanChanges(policy.Apps, saved, remembered.Select(c => c.Key).ToList());
        // 保存済みの構成（記録しなおしたときも残す。構成はアプリの性質のため）。
        foreach (var app in policy.Apps)
            _composition[app.Key] = new AdminPolicy.AllowedApp
            {
                Key = app.Key, Name = app.Name, Source = app.Source,
                Components = app.Components.ToList(), ScannedAt = app.ScannedAt
            };

        // 見せる名前を、どこから見つけたかによらず同じにする（AppNames）。同じ名前が2つあるときだけ、うしろに違いを添える。
        foreach (var c in candidates.Values.ToList()) candidates[c.Key] = c with { Name = AppNames.Of(c.Key, c.Name) };
        foreach (var same in candidates.Values.GroupBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).Where(g => g.Count() > 1).ToList())
            foreach (var c in same)
                candidates[c.Key] = c with { Name = $"{c.Name}（{(c.Key.Contains('\\') ? same.Select(s => Path.GetFileName(s.Key)).Distinct(StringComparer.OrdinalIgnoreCase).Count() == same.Count() ? Path.GetFileName(c.Key) : c.Key : c.Key.Split('_')[0])}）" };

        _list.BeginUpdate();
        foreach (var c in candidates.Values)
        {
            var item = new ListViewItem(c.Name)
            {
                Tag = c,
                ForeColor = AppLockerRestriction.CannotAllowReason(c.Key) != null ? SystemColors.GrayText : SystemColors.WindowText,
                // 保存済みならその値、なければ基本の道具と記録にあるものを許可し、止めるものは記録にあっても許可しない
                // （2026-12-21利用者合意）。以前の保存になかった基本の道具にも、最初からチェックが入る。
                Checked = saved.TryGetValue(c.Key, out bool allowed)
                    ? allowed
                    : StandardCheck(c.Key, remembered.Select(r => r.Key))
            };
            item.SubItems.Add(c.Category);
            item.SubItems.Add(DescribeSource(c.Source));
            item.SubItems.Add(c.DisplayPath);
            item.SubItems.Add(ScopeText(c.Key));
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        ApplyView();
        UpdateCount();
        ShowDetail();
        _triedAt = policy.AppsTriedAt;
        // 保存してある内容。以前に確かめた印があれば、同じ内容の間は確かめ済みとする（記録しなおしたあとは確かめなおす）。
        if (recordedAgain)
        {
            var old = policy.Apps.Where(a => AllowedNow(policy, a)).Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var now = _list.CheckedItems.Cast<ListViewItem>().ToList();
            var plus = now.Where(i => !old.Contains(((Candidate)i.Tag!).Key)).Select(i => i.Text).ToList();
            var minus = _list.Items.Cast<ListViewItem>().Where(i => !i.Checked && old.Contains(((Candidate)i.Tag!).Key)).Select(i => i.Text).ToList();
            _reviewNote = "画面を記録しなおしたので、合わせなおしました（変えたチェックは残しています）。" +
                (plus.Count > 0 ? "　足したもの：" + string.Join("、", plus) : "") +
                (minus.Count > 0 ? "　外したもの：" + string.Join("、", minus) : "") +
                (plus.Count + minus.Count == 0 ? "　変わったものはありません。" : "");
            ExecutionLogger.Info("AppPermission: " + _reviewNote);
        }
        if (!recordedAgain && policy.Apps.Count > 0)
        {
            _savedContent = ContentOf(policy.Apps.Where(a => AllowedNow(policy, a)));
            if (policy.AppsTriedAt != null) _triedContent = _savedContent;
        }

        ExecutionLogger.Info(
            $"AppPermission: アプリ一覧 remembered={rememberedCount} total={candidates.Count} savedPolicy={policy.Apps.Count} " +
            $"recordedAt={recordedAt:yyyy-MM-dd HH:mm:ss} appsSavedAt={appsSavedAt:yyyy-MM-dd HH:mm:ss} recordedAgain={recordedAgain}");
    }

    /// <summary>人が触れていないときのチェック：基本の道具と、記録にあるもの（止めるものを除く）。</summary>
    private static bool StandardCheck(string key, IEnumerable<string> remembered) =>
        AppCatalog.IsBasicTool(key) ||
        (!AppCatalog.IsRestrictedTool(key) &&
         remembered.Any(r => r.Equals(key, StringComparison.OrdinalIgnoreCase) || AppCatalog.IsSameProgram(r, key)));

    /// <summary>
    /// 記録しなおしたとき：保存したチェックのうち、そのときの標準と違うもの（人が変えたもの）だけを残す。
    /// 今の記録にあるアプリを外してあれば、記録に合わせて付けなおす。
    /// </summary>
    internal static Dictionary<string, bool> KeepHumanChanges(List<AdminPolicy.AllowedApp> apps, Dictionary<string, bool> saved, List<string> recorded)
    {
        var before = apps.Where(a => a.Source == SourceRemembered).Select(a => a.Key).ToList();
        return saved.Where(s => s.Value != StandardCheck(s.Key, before) && (s.Value || !StandardCheck(s.Key, recorded) || AppCatalog.IsBasicTool(s.Key) &&
                !recorded.Any(r => RecordConsistency.SameApp(r, s.Key))))
            .ToDictionary(s => s.Key, s => s.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>起動テストで、記録どおりに開いたアプリの鍵。</summary>
    internal static HashSet<string> LaunchedKeys(Profile? record, LaunchTestRecord? test) =>
        (record?.Entries ?? new List<ProfileEntry>()).Where((_, i) => test?.Entries.Any(e => e.Index == i && e.Result == ReproductionFinalResults.Normal) == true)
            .Select(KeyOf).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static string DescribeSource(string source) => source switch
    {
        SourceRemembered => "記録した画面",
        SourceSystem => "Windows標準",
        SourceBasic => "基本の道具",
        SourcePast => "前の記録",
        SourceInstalled => "インストールの登録",
        SourceStartup => "スタートアップ",
        _ => "スタートメニュー"
    };

    /// <summary>
    /// Windows標準のシステム機能。「設定」はスタートメニューのショートカットを持たないため、
    /// 一覧に出すには固定で加える必要がある。実在するものだけを返す。
    /// </summary>
    private static IEnumerable<(string Target, string Name)> SystemFunctions()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system = Environment.SystemDirectory;
        var list = new[]
        {
            (Path.Combine(windows, "ImmersiveControlPanel", "SystemSettings.exe"), "Windowsの設定"),
            (Path.Combine(system, "control.exe"), "コントロール パネル"),
            (Path.Combine(system, "cmd.exe"), "コマンド プロンプト"),
            (Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"), "Windows PowerShell"),
            (Path.Combine(system, "Taskmgr.exe"), "タスク マネージャー"),
            (Path.Combine(windows, "regedit.exe"), "レジストリ エディター"),
            (Path.Combine(system, "mmc.exe"), "管理コンソール（コンピューターの管理など）")
        };
        foreach (var (target, name) in list)
        {
            if (File.Exists(target))
                yield return (target, name);
        }
    }

    internal static string KeyOf(ProfileEntry entry)
    {
        if (string.Equals(entry.LaunchKind, LaunchKinds.WindowsApp, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(entry.AppUserModelId))
            return entry.AppUserModelId;
        // メモ帳のように、ストアアプリを起動口（個人用フォルダー）から開く記録も、同じストアアプリとして数える
        // （別のアプリとして数え、固定中に動くのに「使えません」と出していた。2026-12-26 標準_A 実機）。
        if (IsStoreAppAlias(entry.ProcessPath) && entry.AppUserModelId is { } aumid && aumid.Contains('!'))
            return aumid;
        return entry.ProcessPath ?? string.Empty;
    }

    /// <summary>Windows がストアアプリのために個人用フォルダーへ置く起動口か。</summary>
    private static bool IsStoreAppAlias(string? path) =>
        path != null && path.StartsWith(@"%LOCALAPPDATA%\Microsoft\WindowsApps\", StringComparison.OrdinalIgnoreCase);

    /// <summary>記録（ScreenCapturer）と同じ置き換えを、このアカウントのフォルダーで行う。</summary>
    private static string Normalize(string path)
    {
        foreach (var (folder, token) in new[]
                 {
                     (Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%"),
                     (Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%"),
                     (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%")
                 })
        {
            if (string.IsNullOrEmpty(folder)) continue;
            if (path.Equals(folder, StringComparison.OrdinalIgnoreCase)) return token;
            if (path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return token + path.Substring(folder.Length);
        }
        return path;
    }

    /// <summary>
    /// フォルダー以下のショートカットのうち、実行ファイルを指すもの。アンインストーラーは除く。
    /// 相手がアイコン用のファイル（C:\Windows\Installer の中）なら、「すべてのアプリ」にある本体に直し、元の相手を IconFile に入れる。
    /// </summary>
    private static IEnumerable<(string Target, string Name, string? IconFile)> EnumerateShortcuts(string folder, IReadOnlyDictionary<string, string> desktopApps)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            yield break;

        dynamic? shell = null;
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type != null) shell = Activator.CreateInstance(type);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppPermission: ショートカットを読む部品を使えなかった", ex);
        }
        if (shell == null)
            yield break;

        string[] files;
        try
        {
            files = Directory.GetFiles(folder, "*.lnk", SearchOption.AllDirectories);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"AppPermission: スタートメニューを読めなかった folder={folder}", ex);
            yield break;
        }

        string installer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Installer");
        foreach (var file in files)
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) || name.Contains("アンインストール"))
                continue;

            string target = string.Empty;
            try
            {
                target = (string)shell.CreateShortcut(file).TargetPath;
            }
            catch { }

            if (AppCatalog.IsUnder(target, installer) && desktopApps.TryGetValue(name, out var real))
            {
                yield return (real, name, target);
                continue;
            }
            if (!string.IsNullOrWhiteSpace(target) &&
                target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(target).Contains("unins", StringComparison.OrdinalIgnoreCase))
            {
                yield return (target, name, null);
            }
        }
    }

    /// <summary>
    /// 「すべてのアプリ」（shell:AppsFolder）。Store＝ストアアプリ（パッケージファミリー名!アプリID）。
    /// Desktop＝従来型のアプリの名前と本体の場所（ショートカットから本体が分からないときだけ使う）。
    /// </summary>
    private static (List<(string Aumid, string Name)> Store, Dictionary<string, string> Desktop) EnumerateAllApps()
    {
        var store = new List<(string, string)>();
        var desktop = new Dictionary<string, string>(StringComparer.CurrentCultureIgnoreCase);
        var result = (store, desktop);
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return result;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic? folder = shell.NameSpace("shell:AppsFolder");
            if (folder == null) return result;
            dynamic items = folder.Items();
            int count = items.Count;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    dynamic item = items.Item(i);
                    string path = (string)item.Path;
                    string name = (string)item.Name;
                    if (!string.IsNullOrWhiteSpace(path) && !path.Contains('\\') && path.Contains('!') &&
                        !string.IsNullOrWhiteSpace(name))
                        store.Add((path, name));
                    else if (!string.IsNullOrWhiteSpace(name) && InstalledApps.ResolveAppsFolderPath(path) is { } exe)
                        desktop.TryAdd(name, exe);
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppPermission: すべてのアプリの一覧を読めなかった", ex);
        }
        ExecutionLogger.Info($"AppPermission: ストアアプリ count={store.Count} 従来型={desktop.Count}");
        return result;
    }

    /// <summary>
    /// 今この一覧に並ぶ、入っているアプリ（PcState が、増えた・なくなったを見るため）。一覧と同じ読み方をし、ここで決められないものを
    /// 「まだ決めていない」と言わないようにする。Windows の部品を使うため、専用のスレッドで読む。
    /// </summary>
    internal static List<(string Key, string Name)> Listed()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Exception? problem = null;
        bool done = false;
        var reader = new Thread(() =>
        {
            try
            {
                var (store, desktop) = EnumerateAllApps();
                if (store.Count == 0) throw new IOException("「すべてのアプリ」の一覧を読めなかった");
                foreach (var folder in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs })
                    foreach (var (target, name, _) in EnumerateShortcuts(Environment.GetFolderPath(folder), desktop)) found.TryAdd(Normalize(target), name);
                foreach (var (aumid, name) in store) found.TryAdd(aumid, name);
                foreach (var (exe, name, folder) in InstalledApps.Registered())
                    if (!found.Keys.Any(k => AppCatalog.IsUnder(k, Normalize(folder))) && AppCatalog.CompanionFolder(exe) != null) found.TryAdd(Normalize(exe), name);
                done = true;
            }
            catch (Exception ex) { problem = ex; }
        }) { IsBackground = true };
        reader.SetApartmentState(ApartmentState.STA);
        reader.Start();
        if (!reader.Join(15000) || !done) throw new IOException(problem?.Message ?? "15秒で読み終わらなかった");
        return found.Select(f => (f.Key, f.Value)).ToList();
    }

    // ===== 並べ替え =====

    private void SortBy(int column, bool keepDirection = false)
    {
        if (!keepDirection)
        {
            _sortDescending = column == _sortColumn && !_sortDescending;
            _sortColumn = column;
        }
        _list.ListViewItemSorter = new ItemComparer(_sortColumn, _sortDescending);
        _list.Sort();
        for (int i = 0; i < _list.Columns.Count; i++)
        {
            string text = _list.Columns[i].Text.TrimEnd(' ', '▲', '▼');
            _list.Columns[i].Text = i == _sortColumn ? text + (_sortDescending ? " ▼" : " ▲") : text;
        }
    }

    private sealed class ItemComparer : System.Collections.IComparer
    {
        private readonly int _column;
        private readonly bool _descending;

        public ItemComparer(int column, bool descending)
        {
            _column = column;
            _descending = descending;
        }

        public int Compare(object? x, object? y)
        {
            var a = (ListViewItem)x!;
            var b = (ListViewItem)y!;
            int result = string.Compare(Text(a, _column), Text(b, _column), StringComparison.CurrentCultureIgnoreCase);
            if (result == 0 && _column != 0)
                result = string.Compare(a.Text, b.Text, StringComparison.CurrentCultureIgnoreCase);
            return _descending ? -result : result;
        }

        private static string Text(ListViewItem item, int column) =>
            column < item.SubItems.Count ? item.SubItems[column].Text : string.Empty;
    }

    private void UpdateCount()
    {
        _lblCount.Text = $"許可 {_list.CheckedItems.Count} 件 ／ 全 {_list.Items.Count} 件";
    }

    private async Task SaveAsync()
    {
        if (_currentIsAdmin)
        {
            MessageBox.Show(FindForm(),
                "管理者のアカウントは起動アカウントにできません。\n利用者のアカウントで「管理者指定起動」して行ってください。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // ほかのアカウントを固定している間は、保存しない（固定の対象と制限が書き換わってしまうため）。
        if (AdminPolicy.WhyBlocked(_currentAccount, AdminPolicy.LoadActive()) is { } blocked)
        {
            MessageBox.Show(FindForm(), blocked,
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var policy = AdminPolicy.Load() ?? new AdminPolicy();
        ScanUnscanned();
        var apps = CurrentApps();
        bool adds = CanAddUntested(apps);
        if (ContentOf(apps) != _triedContent && !adds)
            return; // 確かめた内容と違う（ボタンは押せない状態のため、念のための確認）。

        // 保存の前に、変わることと、起動して確かめたかを見せて確認する（2026-12-22利用者合意：保存は利用者の確認必須）。
        var before = policy.Apps.Where(a => AllowedNow(policy, a)).Select(a => a.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var after = apps.Where(a => a.Allowed).ToList();
        // チェックを入れたものは、「仕事の範囲」の「使えない」も一緒に外す。残すと、許可したのに止まったままになる。
        var lifted = after.Where(a => AppCatalog.IsDenied(a.Key, policy.Range.DeniedApps)).ToList();
        var plus = after.Where(a => !before.Contains(a.Key)).Select(a => a.Name).ToList();
        // 一覧に出していない古い起動口の行（v1.24.14 までの保存）は、使えなくなるものに数えない。
        var minus = policy.Apps.Where(a => AllowedNow(policy, a) && !after.Any(x => x.Key.Equals(a.Key, StringComparison.OrdinalIgnoreCase)) &&
                !(IsStoreAppAlias(a.Key) && !apps.Any(x => x.Key.Equals(a.Key, StringComparison.OrdinalIgnoreCase))))
            .Select(a => a.Name).ToList();
        var changedComposition = after.Where(a =>
                policy.Apps.FirstOrDefault(p => p.Key.Equals(a.Key, StringComparison.OrdinalIgnoreCase)) is not { } old ||
                old.Components.Count != a.Components.Count)
            .Where(a => a.Components.Count > 0)
            .Select(a => a.Name).ToList();
        string unready = UnreadyNote();
        string confirm = $"{_currentAccount} のアプリの許可を保存します。\n\n" +
                         (plus.Count > 0 ? "＋ 使えるようになる：" + string.Join("、", plus) + "\n" : "") +
                         (minus.Count > 0 ? "－ 使えなくなる：" + string.Join("、", minus) + "\n" : "") +
                         (lifted.Count > 0 ? "※ 「仕事の範囲」の「使えない」も外れる：" + string.Join("、", lifted.Select(a => a.Name)) + "\n" : "") +
                         (changedComposition.Count > 0 ? "※ 構成が変わる：" + string.Join("、", changedComposition) + "\n" : "") +
                         (plus.Count + minus.Count + changedComposition.Count == 0 ? "許可するアプリは変わりません。\n" : "") +
                         (adds ? "\n今の記録では、まだ「起動テスト」と「関連チェック」をしていません。足したアプリが固定中に開けないときは、両方を済ませて保存しなおしてください。"
                             : $"\n関連チェック済み（{_triedAt:yyyy/MM/dd HH:mm}）。") +
                         (!adds && _unconfirmed.Count > 0 ? "\n\nまだ開いて確かめていないアプリ：" + string.Join("、", _unconfirmed) +
                             "\nこのまま保存して進められます。固定したあとに開けないときは、「関連チェック」をやりなおしてください。" : "") +
                         (unready.Length > 0 ? "\n\n" + unready : "") +
                         "\n\n保存しますか？";
        if (MessageBox.Show(FindForm(), confirm, Program.DisplayName, MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question) != DialogResult.OK)
        {
            ExecutionLogger.Info($"AppPermission: 保存を取りやめ");
            return;
        }

        policy.ManagedAccount = _currentAccount;
        policy.Apps = apps;
        policy.AppsSavedAt = DateTime.Now;
        policy.AppsTriedAt = _triedAt;
        policy.Startup?.Pending.Clear();   // ここからは、アプリの許可が正。
        if (lifted.Count > 0)
        {
            foreach (var a in lifted)
                policy.Range.DeniedApps.RemoveAll(d => AppCatalog.IsDenied(a.Key, new[] { d }));
            // 範囲が変わった印（範囲を効かせた起動テストの、やりなおしの目印）。記録しなおしの見直しがまだなら、その印は残す。
            if (policy.RangeSavedAt != null && !SetupProgress.NeedsReview(policy, _record, SetupProgress.Range)) policy.RangeSavedAt = DateTime.Now;
            ExecutionLogger.Info($"AppPermission: 「仕事の範囲」の「使えない」も外す [{string.Join(", ", lifted.Select(a => a.Key))}]");
        }

        if (await _savePolicy(policy))
        {
            _policyShown = AdminPolicy.Load() ?? policy;
            RefreshScope(string.Empty);
            _savedContent = _triedContent = ContentOf(apps);
            if (adds) ExecutionLogger.Info($"AppPermission: 起動テストの前に、足すだけの保存をした [{string.Join(", ", plus)}]");
            foreach (var a in apps.Where(a => a.Allowed))
                ExecutionLogger.Detail(() => $"AppPermission: 保存した許可 app={a.Name} key={a.Key} 範囲={AppComposition.Describe(a, a.Key)} 構成=[{string.Join(", ", a.Components.Select(c => $"{c.Kind}:{c.Path}({c.Source})"))}]");
            ExecutionLogger.Detail(() => $"AppPermission: 確かめていないまま許可 [{string.Join(", ", _unconfirmed)}]");
            ExecutionLogger.Info($"AppPermission: 保存 managed={policy.ManagedAccount} allowed={policy.Apps.Count(a => a.Allowed)}/{policy.Apps.Count}");
            // 許可しても固定中は使えないアプリは、この時点で理由を知らせる（2026-12-22利用者合意）。
            var saved = AdminPolicy.Load();
            var refused = policy.Apps.Where(a => a.Allowed)
                .Select(a => (a.Name, Reason: AppLockerRestriction.CannotAllowReason(a.Key)))
                .Where(x => x.Reason != null)
                .ToList();
            // ふだんは「保存しました。」だけにし、制限にいつもと違うことがあったときだけ理由を続ける（2026-12-24利用者指示）。
            string text = "保存しました。" + (AppLockerRestriction.IsOrdinary(saved) ? string.Empty : "\n\n" + AppLockerRestriction.Describe(saved));
            if (refused.Count > 0 && saved?.StartupFixed != true)
            {
                ExecutionLogger.Info($"AppPermission: 許可しても使えない [{string.Join(", ", refused.Select(x => x.Name + "=" + x.Reason))}]");
                text = text.TrimEnd() + "\n\n次のアプリは、許可しても固定中は使えません。\n" +
                       string.Join("\n", refused.Select(x => $"・{x.Name}（{x.Reason}）")) +
                       "\n\nほかのアプリの許可は保存できています。このまま進められます。";
            }
            MessageBox.Show(FindForm(), text.TrimEnd(), Program.DisplayName, MessageBoxButtons.OK,
                refused.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
    }
}
