using System.Diagnostics;

namespace DesktopCTL;

/// <summary>
/// 許可範囲を、保存の前に起動して確かめる画面（2026-12-22利用者合意。案）。
/// 確かめている間は Windows の制限を書き換えない（止めない）。新しく動いたプログラムを親子のつながりで追い、
/// 今の許可範囲（チェックとアプリの構成）なら止まるはずのものを、どのアプリから動いたかとあわせて出す。
/// 利用者が選んだものを、そのアプリの構成に加える（保存は許可範囲の「保存」で行う）。
/// 固定中に確かめると、実際に止められたものも Windows の記録から加えて出す。
/// </summary>
internal sealed class AppTrialForm : Form
{
    /// <summary>構成に加えると決めたもの（アプリの鍵、パス、加えた理由）。</summary>
    public List<(string AppKey, string Path, string Source)> Accepted { get; } = new();
    /// <summary>「確認を終える」まで進んだか。</summary>
    public bool Finished { get; private set; }

    private const string NoApp = "（加えない）";

    private readonly List<AdminPolicy.AllowedApp> _apps;
    private readonly AdminPolicy? _policy;
    private readonly string _account;
    private readonly DateTime _startedAt = DateTime.Now;
    private readonly AppObserver _observer = new();
    private readonly Label _lblStatus;
    private readonly Label _lblGuide;
    private readonly DataGridView _grid;
    private readonly Button _btnRestore;
    private readonly Button _btnFinish;
    private readonly Button _btnAccept;
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };

    public AppTrialForm(List<AdminPolicy.AllowedApp> apps, AdminPolicy? policy, string account)
    {
        _apps = apps;
        _policy = policy;
        _account = account;
        Text = Program.DisplayName + " - 起動して確かめる";
        Size = new Size(980, 620);
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Meiryo UI", 9F);

        _lblGuide = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 70,
            Padding = new Padding(8),
            Text = "いま許可範囲でチェックしているアプリを、ふだんどおりに開いて使ってください（閉じて開きなおす、使う機能を操作する）。\n" +
                   "確かめている間は止めません。許可範囲のままなら止まるはずのものを集め、どのアプリから動いたかとあわせて出します。\n" +
                   "終わったら「確認を終える」を押してください。"
        };
        _lblStatus = new Label { Dock = DockStyle.Top, Height = 24, Padding = new Padding(8, 4, 8, 0) };

        _grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            Visible = false
        };
        var appColumn = new DataGridViewComboBoxColumn { HeaderText = "加えるアプリ", FillWeight = 22, FlatStyle = FlatStyle.Flat };
        appColumn.Items.Add(NoApp);
        foreach (var a in _apps.Where(a => a.Allowed && a.Key.Contains('\\')))
            appColumn.Items.Add(Label(a));
        _grid.Columns.Add(appColumn);
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "プログラム", FillWeight = 44, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "どこから", FillWeight = 16, ReadOnly = true });
        _grid.Columns.Add(new DataGridViewTextBoxColumn { HeaderText = "判定", FillWeight = 18, ReadOnly = true });

        _btnRestore = new Button { Text = "記録した画面を開く", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        _btnRestore.Click += (s, e) => OpenRecordedScreen();
        _btnFinish = new Button { Text = "確認を終える", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        _btnFinish.Click += (s, e) => Finish();
        _btnAccept = new Button { Text = "選んだものを構成に加える", AutoSize = true, Padding = new Padding(8, 2, 8, 2), Visible = false };
        _btnAccept.Click += (s, e) => AcceptSelected();
        var btnClose = new Button { Text = "閉じる", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
        btnClose.Click += (s, e) => Close();

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 44, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
        buttons.Controls.Add(btnClose);
        buttons.Controls.Add(_btnAccept);
        buttons.Controls.Add(_btnFinish);
        buttons.Controls.Add(_btnRestore);

        Controls.Add(_grid);
        Controls.Add(_lblStatus);
        Controls.Add(_lblGuide);
        Controls.Add(buttons);

        _tick.Tick += (s, e) =>
            _lblStatus.Text = $"確かめています（{(int)(DateTime.Now - _startedAt).TotalSeconds} 秒）。新しく動いたもの {_observer.Started.Count} 件";
        _tick.Start();
        FormClosed += (s, e) => { _tick.Dispose(); _observer.Dispose(); };
        ExecutionLogger.Info($"AppTrial: 開始 account={_account} allowed={_apps.Count(a => a.Allowed)}");
    }

    private static string Label(AdminPolicy.AllowedApp a) => $"{a.Name}（{Path.GetFileName(a.Key)}）";

    /// <summary>「元の画面に戻す」と同じく、記録した画面を開く（開いているものはそのまま）。</summary>
    private void OpenRecordedScreen()
    {
        try
        {
            string self = Environment.ProcessPath ?? Application.ExecutablePath;
            Process.Start(new ProcessStartInfo(self, StartupRegistration.RestoreArgument) { UseShellExecute = false });
            ExecutionLogger.Info("AppTrial: 記録した画面を開く");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppTrial: 記録した画面を開けなかった", ex);
            MessageBox.Show(this, "記録した画面を開けませんでした。\n" + ex.Message, Program.DisplayName,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void Finish()
    {
        _tick.Stop();
        Finished = true;
        _btnFinish.Enabled = false;
        _btnRestore.Enabled = false;

        var rows = new List<(string Path, AdminPolicy.AllowedApp? App, string From, string Judge)>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int covered = 0;
        string self = Environment.ProcessPath ?? Application.ExecutablePath;

        foreach (var s in _observer.Started)
        {
            if (!seenPaths.Add(s.Path))
                continue;
            if (AppComposition.SamePath(s.Path, self) || IsCovered(s.Path))
            {
                covered++;
                continue;
            }
            // 親を順にたどり、最初に見つかった「許可したアプリ」を、加える先の候補にする。
            var owner = _observer.Ancestors(s)
                .Select(p => _apps.FirstOrDefault(a => a.Allowed && AppComposition.Covers(a, p.Path)))
                .FirstOrDefault(a => a != null);
            var parent = _observer.Ancestors(s).FirstOrDefault();
            rows.Add((s.Path, owner, parent == null ? "（不明）" : Path.GetFileName(parent.Path), JudgeText(s.Path)));
        }

        // 実際に止められたもの（固定中に確かめたとき）。親は分からない。
        var blocked = BlockedAppLog.Read(_account, _policy);
        foreach (var item in blocked.Items.Where(i => i.Stopped && !i.IsPackage && i.Last >= _startedAt))
        {
            string path = Environment.ExpandEnvironmentVariables(item.Target);
            if (!seenPaths.Add(path))
                continue;
            rows.Add((path, null, "止められた記録", "止められた：" + JudgeText(path)));
        }

        _grid.Rows.Clear();
        foreach (var r in rows)
        {
            int i = _grid.Rows.Add(r.App != null && AppComposition.RefuseReason(r.Path, _policy) == null ? Label(r.App) : NoApp,
                r.Path, r.From, r.Judge);
            _grid.Rows[i].Tag = r.Path;
            if (AppComposition.RefuseReason(r.Path, _policy) != null)
                _grid.Rows[i].Cells[0].ReadOnly = true;
        }
        _grid.Visible = true;
        _btnAccept.Visible = rows.Count > 0;
        _lblGuide.Text = rows.Count == 0
            ? $"新しく動いた {covered} 件は、どれも今の許可範囲で動きます。止まるはずのものはありませんでした。\n「閉じる」で許可範囲に戻り、保存してください。"
            : $"新しく動いた {covered + rows.Count} 件のうち、{rows.Count} 件は今の許可範囲では止まるはずです。\n" +
              "アプリの一部として通すものは「加えるアプリ」を選び、「選んだものを構成に加える」を押してください。加えないものは止まります。";
        _lblStatus.Text = blocked.Error ?? string.Empty;
        ExecutionLogger.Info($"AppTrial: 終了 covered={covered} notCovered={rows.Count} " +
                             $"[{string.Join(", ", rows.Select(r => (r.App?.Name ?? "-") + "=" + r.Path))}]");
    }

    private void AcceptSelected()
    {
        Accepted.Clear();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            string? label = row.Cells[0].Value as string;
            if (label == null || label == NoApp || row.Tag is not string path)
                continue;
            var app = _apps.FirstOrDefault(a => Label(a) == label);
            if (app == null) continue;
            string source = (row.Cells[2].Value as string) == "止められた記録"
                ? AppComposition.SourceBlocked
                : AppComposition.SourceObserved;
            Accepted.Add((app.Key, path, source));
        }
        ExecutionLogger.Info($"AppTrial: 構成に加える [{string.Join(", ", Accepted.Select(a => a.AppKey + "<=" + a.Path))}]");
        DialogResult = DialogResult.OK;
        Close();
    }

    /// <summary>今の許可範囲（チェックと構成、Windows の中、ストアアプリの中身）で動くか。</summary>
    private bool IsCovered(string path)
    {
        if (_apps.Any(a => a.Allowed && AppComposition.Covers(a, path)))
            return true;
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (AppCatalog.IsUnder(path, windows))
            return !WindowsExceptions.Stops(path, _policy?.Restriction?.WindowsExceptions);
        // ストアアプリの中身（%PROGRAMFILES%\WindowsApps\<名前>_<版>_…）
        string apps = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps");
        if (AppCatalog.IsUnder(path, apps))
        {
            string folder = path.Substring(apps.Length + 1).Split('\\')[0];
            return _apps.Any(a => a.Allowed && AppCatalog.FamilyOf(a.Key) is { } family &&
                                  folder.StartsWith(family[..family.LastIndexOf('_')] + "_", StringComparison.OrdinalIgnoreCase));
        }
        return false;
    }

    private string JudgeText(string path) =>
        AppComposition.RefuseReason(path, _policy) is { } reason ? "加えられない：" + reason : "許可範囲の外";
}
