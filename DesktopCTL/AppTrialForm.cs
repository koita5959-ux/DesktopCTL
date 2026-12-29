namespace DesktopCTL;

/// <summary>
/// 「関連チェック」の画面。今のチェックで止まるものを確かめる（2026-12-23利用者合意。もとの「起動して確かめる」を置き換えた）。
/// 「起動テスト」（画面の記録）で集めたプログラムを、今の許可範囲（チェックとアプリの構成）で判定し、
/// 止まるはずのものを、どのアプリから動いたかとあわせて出す。Windows の制限は書き換えない（止めない）。
/// 記録した画面にないアプリは「未確認」と出し、ボタン1つで1つずつ自動で開いて履歴を集める（AppProbe）。固定中は、実際に止められたものも Windows の記録から加える。
/// 利用者が選んだものを、そのアプリの構成に加える（保存は許可範囲の「保存」で行う）。
/// </summary>
internal sealed class AppTrialForm : Form
{
    /// <summary>構成に加えると決めたもの（アプリの鍵、パス、加えた理由）。</summary>
    public List<(string AppKey, string Path, string Source)> Accepted { get; } = new();
    /// <summary>「確認を終える」まで進んだか。</summary>
    public bool Finished { get; private set; }
    /// <summary>許可しているが、動くところを確かめていないアプリの名前。</summary>
    public List<string> Unconfirmed { get; private set; } = new();

    private const string NoApp = "（加えない）";
    private const string FromBlocked = "止められた記録";

    private readonly List<AdminPolicy.AllowedApp> _apps;
    private readonly AdminPolicy? _policy;
    private readonly string _account;
    private readonly DateTime? _recordedAt;
    /// <summary>「起動テスト」で記録どおりに開いたアプリの鍵。</summary>
    private readonly IReadOnlySet<string> _launchedKeys;
    private readonly DateTime _startedAt = DateTime.Now;
    private CancellationTokenSource? _probing;
    /// <summary>集めた履歴（自動で確かめた分を含む。まだ何もなければ null）。</summary>
    public LaunchTestRecord? Test { get; private set; }
    private readonly Label _lblStatus;
    private readonly Label _lblGuide;
    private readonly DataGridView _grid;
    private readonly Button _btnProbe;
    private readonly Button _btnFinish;
    private readonly Button _btnCancel;

    public AppTrialForm(List<AdminPolicy.AllowedApp> apps, AdminPolicy? policy, string account, LaunchTestRecord? test, DateTime? recordedAt,
        IReadOnlySet<string> launchedKeys)
    {
        _apps = apps;
        _policy = policy;
        _account = account;
        Test = test;
        _recordedAt = recordedAt;
        _launchedKeys = launchedKeys;
        Text = Program.DisplayName + " - 関連チェック";
        Size = new Size(980, 620);
        MinimumSize = new Size(760, 420);
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Meiryo UI", 9F);

        _lblGuide = new Label { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(8, 8, 8, 4) };
        _lblStatus = new Label { AutoSize = true, Dock = DockStyle.Fill, ForeColor = SystemColors.GrayText, Margin = new Padding(8, 0, 8, 6) };

        _grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            BackgroundColor = SystemColors.Window,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill
        };
        var appColumn = new DataGridViewComboBoxColumn { HeaderText = "加えるアプリ", FillWeight = 22, FlatStyle = FlatStyle.Flat };
        appColumn.Items.Add(NoApp);
        foreach (var label in _apps.Where(a => a.Allowed && a.Key.Contains('\\')).Select(Label).Distinct())
            appColumn.Items.Add(label);
        _grid.Columns.Add(appColumn);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "止まるプログラム", FillWeight = 44, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "どこから", FillWeight = 16, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "判定", FillWeight = 18, ReadOnly = true });

        _btnProbe = new Button { Text = "未確認のアプリを自動で確かめる", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        _btnProbe.Click += async (s, e) => await ProbeAsync();
        _btnFinish = new Button { Text = "確認を終える", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        _btnFinish.Click += (s, e) => Finish();
        _btnCancel = new Button { Text = "やめる", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        _btnCancel.Click += (s, e) =>
        {
            if (_probing != null) _probing.Cancel();
            else Close();
        };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
        buttons.Controls.Add(_btnCancel);
        buttons.Controls.Add(_btnFinish);
        buttons.Controls.Add(_btnProbe);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(_lblGuide, 0, 0);
        layout.Controls.Add(_lblStatus, 0, 1);
        layout.Controls.Add(_grid, 0, 2);
        layout.Controls.Add(buttons, 0, 3);
        Controls.Add(layout);

        // 確かめている途中で閉じようとしたら、まず中止する（開いたアプリを片づけてから閉じられるように）。
        FormClosing += (s, e) =>
        {
            if (_probing == null) return;
            _probing.Cancel();
            e.Cancel = true;
        };
        FormClosed += (s, e) => ExecutionLogger.Info($"AppTrial: 閉じた finished={Finished}");
        ExecutionLogger.Info($"AppTrial: 開始 account={_account} allowed={_apps.Count(a => a.Allowed)} testedAt={Test?.TestedAt:yyyy-MM-dd HH:mm:ss}");
        Judge();
    }

    private static string Label(AdminPolicy.AllowedApp a) => $"{a.Name}（{Path.GetFileName(a.Key)}）";

    /// <summary>未確認のアプリを1つずつ自動で開き、動いたものを集めて判定しなおす。</summary>
    private async Task ProbeAsync()
    {
        if (_probing != null) return;
        _probing = new CancellationTokenSource();
        _btnProbe.Enabled = _btnFinish.Enabled = _grid.Enabled = false;
        _btnCancel.Text = "中止";
        MainForm.Guide(_btnFinish, false);
        _lblStatus.Font = Font;
        _lblStatus.ForeColor = SystemColors.GrayText;
        var results = new List<LaunchTestRecord.ProbeResult>();
        bool stopped = false, error = false;
        var test = Test ??= new LaunchTestRecord { RecordedAt = _recordedAt ?? default };
        if (test.StartedAt == default) test.StartedAt = _startedAt;
        // もう一度押したときは、確かめきれなかったものをやりなおす。
        test.Probes.RemoveAll(p => !p.Ok);
        try
        {
            // 実行ファイルが .exe のものから。同じアプリの別の入口は、先に確かめた分で済む。
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var targets = FindUnconfirmed().OrderBy(a => a.Key.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
            for (int i = 0; i < targets.Count && !_probing.IsCancellationRequested; i++)
            {
                if (!FindUnconfirmed().Contains(targets[i]) || !tried.Add(targets[i].Key)) continue;
                _lblStatus.Text = $"自動で確かめています（{i + 1}／{targets.Count}）：{targets[i].Name}　※終わるまで、マウスやキーボードの操作は控えてください。";
                var result = await AppProbe.RunAsync(targets[i], test.Programs, _probing.Token);
                test.Probes.Add(result);
                results.Add(result);
            }
            stopped = _probing.IsCancellationRequested;
            if (_recordedAt != null) test.Save();
        }
        catch (Exception ex)
        {
            error = true;
            ExecutionLogger.Error("AppTrial: 自動の確かめに失敗", ex);
            MessageBox.Show(this, "自動で確かめる処理を続けられませんでした。\n" + ex.Message, Program.DisplayName,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _probing.Dispose();
            _probing = null;
            _btnCancel.Text = "やめる";
            _btnFinish.Enabled = _grid.Enabled = true;
            Activate();
            Judge();
            ShowProbed(results, stopped, error);
        }
    }

    /// <summary>自動の確認が終わったことを、一覧の上に出す（2026-12-29利用者の指摘。終わったことが伝わらなかった）。</summary>
    private void ShowProbed(List<LaunchTestRecord.ProbeResult> results, bool stopped, bool error)
    {
        bool good = !stopped && !error && results.Count > 0 && results.All(r => r.Ok);
        string names = string.Join("、", results.Where(r => r.Ok).Select(r => r.Name).Distinct());
        string text = (error ? "自動の確認は、途中で止まりました" : stopped ? "自動の確認を、途中で中止しました" : (good ? "✓ " : "") + "自動の確認が終わりました") +
            $"（{DateTime.Now:HH:mm}）" + (names.Length > 0 ? $"　開けました：{names}" : "") +
            (results.Any(r => !r.Ok) ? "\n確かめきれなかったアプリは、上に出しています。" : "") +
            (good && Unconfirmed.Count == 0 ? "\n次は「確認を終える」を押してください。" : "");
        _lblStatus.Font = new Font(Font, FontStyle.Bold);
        _lblStatus.ForeColor = good ? Color.FromArgb(0x1E, 0x7B, 0x34) : Color.FromArgb(0x9A, 0x5B, 0x00);
        _lblStatus.Text = text + (_lblStatus.Text.StartsWith("よければ", StringComparison.Ordinal) || _lblStatus.Text.Length == 0 ? "" : "\n" + _lblStatus.Text);
        MainForm.Guide(_btnFinish, good && Unconfirmed.Count == 0);
        ExecutionLogger.Info($"AppTrial: 自動の確認の終わりを出した 件数={results.Count} 開けた={results.Count(r => r.Ok)} 中止={stopped} 失敗={error}");
    }

    /// <summary>集めたものを今の許可範囲で判定し、止まるはずのものを一覧にする。選びかけの内容は残す。</summary>
    private void Judge()
    {
        var chosen = _grid.Rows.Cast<DataGridViewRow>()
            .ToDictionary(r => (string)r.Tag!, r => r.Cells[0].Value as string, StringComparer.OrdinalIgnoreCase);

        var programs = Test?.Programs ?? new();
        var rows = new List<(string Path, AdminPolicy.AllowedApp? App, string From, string Judge)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int passes = 0;
        foreach (var p in programs)
        {
            if (seenPaths.Contains(p.Path))
                continue;
            var owner = OwnerOf(p);
            // 裏で動いていたものは、許可したアプリに関わるものだけを見る（ほかの常駐アプリまで並べない）。
            if (p.AlreadyRunning && owner == null)
                continue;
            seenPaths.Add(p.Path);
            bool pass = PermissionJudge.Passes(p.Path, _apps, _policy);
            ExecutionLogger.Detail(() => $"AppTrial: 判定 {(pass ? "動く" : "止まる")} path={p.Path} app={owner?.Name ?? "-"} 裏で={p.AlreadyRunning} 呼び出し元=[{string.Join(" < ", p.Parents)}]");
            if (pass)
            {
                passes++;
                continue;
            }
            string from = p.AlreadyRunning ? "裏で動いていた"
                : owner == null && p.DuringApp != null ? $"{AppNames.Of(p.DuringKey, p.DuringApp)} を開いている間"
                : p.Parents.Count > 0 ? Path.GetFileName(p.Parents[0]) : "（不明）";
            rows.Add((p.Path, owner, from, JudgeText(p.Path)));
        }

        // 実際に止められたもの（固定中に確かめたとき）。親は分からない。
        var since = Test?.StartedAt ?? _startedAt;
        var blocked = BlockedAppLog.Read(_account, _policy);
        foreach (var item in blocked.Items.Where(i => i.Stopped && !i.IsPackage && i.Last >= since))
        {
            string path = Environment.ExpandEnvironmentVariables(item.Target);
            // 今の許可範囲なら動くもの（止められたあとに許可したもの）は出さない。
            if (!seenPaths.Add(path) || PermissionJudge.Passes(path, _apps, _policy))
                continue;
            var owner = AppCatalog.IsListedNotAllowed(path, _apps) ? null : _apps.FirstOrDefault(a => a.Allowed && AppComposition.Covers(a, path));
            rows.Add((path, owner, FromBlocked, "止められた：" + JudgeText(path)));
        }

        _grid.Rows.Clear();
        foreach (var r in rows)
        {
            bool refused = AppComposition.RefuseReason(r.Path, _policy) != null;
            string value = refused ? NoApp
                : chosen.TryGetValue(r.Path, out var kept) && kept != null ? kept
                // 更新用のプログラムは仕事に要らないため、最初は加えない（2026-12-27利用者合意）。
                : IsUpdater(r.Path) ? NoApp
                : r.App != null && r.App.Key.Contains('\\') ? Label(r.App) : NoApp;
            int i = _grid.Rows.Add(value, r.Path, r.From, r.Judge);
            _grid.Rows[i].Tag = r.Path;
            _grid.Rows[i].Cells[0].ReadOnly = refused;
        }

        var unconfirmed = FindUnconfirmed();
        var failed = (Test?.Probes ?? new()).Where(p => !p.Ok && unconfirmed.Any(a => a.Key == p.Key)).ToList();
        var notYet = unconfirmed.Where(a => failed.All(p => p.Key != a.Key)).Select(a => a.Name).Distinct().ToList();
        Unconfirmed = unconfirmed.Select(a => a.Name).Distinct().ToList();
        bool launched = Test?.Entries.Count > 0;
        // 意味が分からない利用者は、そのまま進む。それでよいときは、先頭にそう書く（2026-12-27利用者合意）。
        bool canGoOn = rows.Count > 0 && launched && notYet.Count == 0;
        string head = rows.Count > 0 ? (canGoOn ? "分からなければ、このまま「確認を終える」を押してください。\n\n" : "") +
                $"今のチェックでは、次の {rows.Count} 件が止まります。" +
                "\n「加えるアプリ」に名前があるものは、そのアプリと一緒に使えるようにします。「（加えない）」のものは止まります。変えたいときだけ選びなおしてください。" +
                // 許可したアプリが、止めたものを必要とするとき：許可は許可のまま、残る部分を「対象外」と告知する（2026-12-28利用者の考え）。
                (rows.Any(r => r.App != null || AppComposition.RefuseReason(r.Path, _policy) != null)
                    ? "\n許可したアプリは使えます。ただし、止まったままのもの（「（加えない）」「加えられない」）を使う機能は対象外で、動かないことがあります。" : "") +
                (rows.Any(r => r.Path.Contains(@"\GitKrakenCLI\", StringComparison.OrdinalIgnoreCase))
                    ? "\nGitKrakenCLI は拡張機能の道具で、Git 本体ではありません。これが止まっても、Git の保存には影響しません。" : "")
            : programs.Count > 0 ? "これまでに集めた履歴では、止まるものはありません。"
            : "まだ履歴がありません。";
        if (!launched)
            head += "\n※この記録では、まだ「起動テスト」をしていません。先に「画面の記録」で行うと、記録した画面をまとめて確かめられます。";
        if (notYet.Count > 0)
            head += $"\n\n未確認のアプリ：{string.Join("、", notYet)}" +
                    "\n「未確認のアプリを自動で確かめる」を押すと、1つずつ開いて履歴を集め、閉じます。";
        if (failed.Count > 0)
            head += "\n\n確かめきれなかったアプリ：" + string.Join("、", failed.Select(p => $"{p.Name}（{p.Note}）")) +
                    "\nこのまま進められます。固定したあとに開けないときは、もう一度ここで確かめてください。";
        _btnProbe.Enabled = unconfirmed.Count > 0;
        _lblGuide.Text = head;
        _lblStatus.Text = blocked.Error ?? (canGoOn ? "" : "よければ「確認を終える」を押してください。");
        ExecutionLogger.Info($"AppTrial: 判定 passes={passes} stops={rows.Count} probes={Test?.Probes.Count ?? 0} unconfirmed=[{string.Join(", ", Unconfirmed)}] " +
                             $"[{string.Join(", ", rows.Select(r => (r.App?.Name ?? "-") + "=" + r.Path))}]");
    }

    /// <summary>
    /// 加える先の候補。そのプログラム自身と呼び出し元を近い順に見て、最初に見つかった「許可したアプリ」。
    /// 一覧にあってチェックしていないアプリと、そのアプリから動いた部品には、候補を出さない（2026-12-29利用者合意。前に自動で確かめて
    /// チェックを外したアプリが、エクスプローラーの部品として加わるところだった）。ただし、許可したアプリが自分で動かした同じフォルダーの
    /// もの（LibreOffice の soffice.exe など）は、一覧に別の名前であっても、そのアプリの部品とする。
    /// </summary>
    private AdminPolicy.AllowedApp? OwnerOf(LaunchTestRecord.SeenProgram p)
    {
        // 裏で動いていたものの呼び出し元のエクスプローラーは数えない。サインイン時の自動起動は、どのアプリも
        // エクスプローラーが始めるため、関わりのない常駐アプリ（RustDesk など）まで加える候補になる（2026-12-24 実機）。
        var chain = p.Parents
            .Where(path => !p.AlreadyRunning || !Path.GetFileName(path).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
            .Prepend(p.Path).ToList();
        for (int i = 0; i < chain.Count; i++)
        {
            string path = chain[i];
            if (!p.AlreadyRunning && AppCatalog.IsListedNotAllowed(path, _apps))
                return _apps.FirstOrDefault(a => a.Allowed && AppComposition.Covers(a, path) && chain.Skip(i + 1).Any(caller => AppComposition.Covers(a, caller)));
            if (_apps.FirstOrDefault(a => a.Allowed && AppComposition.Covers(a, path)) is { } owner) return owner;
        }
        return null;
    }

    /// <summary>許可したアプリのうち、動くところを確かめきれていないもの。基本の道具・Windows の中・ストアアプリは数えない。</summary>
    private List<AdminPolicy.AllowedApp> FindUnconfirmed()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var probes = Test?.Probes ?? new();
        var opened = (Test?.Programs ?? new()).Where(p => !p.AlreadyRunning).Select(p => p.Path).ToList();
        return _apps.Where(a => a.Allowed && a.Key.Contains('\\') &&
                                !AppCatalog.IsBasicTool(a.Key) && !AppCatalog.IsUnder(a.Key, windows) &&
                                AppLockerRestriction.CannotAllowReason(a.Key) == null &&
                                // 起動テストで記録どおりに開いたものは確認済み。窓を閉じても裏で動き続けるアプリ（Copilot など）は、
                                // 「新しく動いたもの」に出ないため、これを見ないと未確認のままになる（2026-12-26 標準_A 実機）。
                                !_launchedKeys.Contains(a.Key))
            .Where(a => probes.FirstOrDefault(p => p.Key == a.Key) is { } probe
                ? !probe.Ok
                : !opened.Any(path => AppComposition.Covers(a, path)))
            .ToList();
    }

    private void Finish()
    {
        _grid.EndEdit();
        Accepted.Clear();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            string? label = row.Cells[0].Value as string;
            ExecutionLogger.Detail(() => $"AppTrial: 利用者の選択 加えるアプリ={label} path={row.Tag} 判定={row.Cells[3].Value}");
            if (label == null || label == NoApp || row.Tag is not string path)
                continue;
            var app = _apps.FirstOrDefault(a => a.Allowed && Label(a) == label);
            if (app == null) continue;
            string source = (row.Cells[2].Value as string) == FromBlocked
                ? AppComposition.SourceBlocked
                : AppComposition.SourceObserved;
            Accepted.Add((app.Key, path, source));
        }
        Finished = true;
        ExecutionLogger.Info($"AppTrial: 確認を終えた 構成に加える [{string.Join(", ", Accepted.Select(a => a.AppKey + "<=" + a.Path))}]");
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>更新用のプログラムか（GoogleUpdater の updater.exe、MicrosoftEdgeUpdate.exe など。名前の終わりで見る）。</summary>
    private static bool IsUpdater(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        return name.EndsWith("updater", StringComparison.OrdinalIgnoreCase) || name.EndsWith("update", StringComparison.OrdinalIgnoreCase);
    }

    private string JudgeText(string path) =>
        AppComposition.RefuseReason(path, _policy) is { } reason ? "加えられない：" + reason : "許可していない";
}
