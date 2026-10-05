namespace Resume;

public class SettingsForm : Form
{
    private CheckBox _chkAutoStart;
    private CheckBox _chkFixNextBoot;
    private Button _btnSaveSnapshot;
    private Button _btnViewState;
    private Button _btnRestoreNow;
    private Button _btnOk;
    private Label _lblSavedApps;
    private Label _lblViewStateGuide;
    private AppSettings _settings;
    // 定例状態の保存と表示は、記録の進行表示を持つMainForm側で行う。
    private readonly Func<Task> _saveSnapshotAsync;
    private readonly Action _showSnapshot;

    public SettingsForm(AppSettings settings, Func<Task> saveSnapshotAsync, Action showSnapshot)
    {
        _settings = settings;
        _saveSnapshotAsync = saveSnapshotAsync;
        _showSnapshot = showSnapshot;

        this.Text = Program.DisplayName + " - 設定";
        this.Size = new Size(400, 500);
        this.StartPosition = FormStartPosition.CenterScreen;
        this.FormBorderStyle = FormBorderStyle.FixedDialog;
        this.MaximizeBox = false;
        this.MinimizeBox = false;

        int y = 20;

        // 起動モード ラベル
        var lblStartupMode = new Label
        {
            Text = "起動モード",
            Location = new Point(20, y),
            AutoSize = true,
            Font = new Font(this.Font, FontStyle.Bold)
        };
        this.Controls.Add(lblStartupMode);
        y += 25;

        // PC起動時に自動起動する
        _chkAutoStart = new CheckBox
        {
            Text = "PC起動時に自動起動する",
            Location = new Point(20, y),
            AutoSize = true,
            Checked = _settings.AutoStartWithWindows
        };
        this.Controls.Add(_chkAutoStart);
        y += 42;

        // セパレーター
        var separator = new Label
        {
            BorderStyle = BorderStyle.Fixed3D,
            Location = new Point(20, y),
            Size = new Size(345, 2)
        };
        this.Controls.Add(separator);
        y += 15;

        // 保存と復元 ラベル
        var lblSaveRestore = new Label
        {
            Text = "保存と復元",
            Location = new Point(20, y),
            AutoSize = true,
            Font = new Font(this.Font, FontStyle.Bold)
        };
        this.Controls.Add(lblSaveRestore);
        y += 22;

        // 説明文
        var lblDescription = new Label
        {
            Text = "※起動に関係なく保存された画面構成に切り替える機能",
            Location = new Point(20, y),
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        this.Controls.Add(lblDescription);
        y += 23;

        // 現在状況保存 ボタン
        _btnSaveSnapshot = new Button
        {
            Text = "現在状況保存",
            Location = new Point(20, y),
            Size = new Size(160, 30)
        };
        _btnSaveSnapshot.Click += BtnSaveSnapshot_Click;
        this.Controls.Add(_btnSaveSnapshot);

        // 保存状況を確認 ボタン
        _btnViewState = new Button
        {
            Text = "保存状況を確認",
            Location = new Point(195, y),
            Size = new Size(160, 30)
        };
        _btnViewState.Click += (s, e) => _showSnapshot();
        this.Controls.Add(_btnViewState);
        y += 35;

        // 保存済みのアプリ名（保存がある場合のみ表示）
        _lblSavedApps = new Label
        {
            Location = new Point(20, y),
            Size = new Size(345, 18),
            AutoEllipsis = true
        };
        this.Controls.Add(_lblSavedApps);
        y += 20;

        // 保存状況を確認する前の案内（保存がある場合のみ表示）
        _lblViewStateGuide = new Label
        {
            Text = "※詳細と、復元しないアプリの指定は「保存状況を確認」で",
            Location = new Point(20, y),
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        this.Controls.Add(_lblViewStateGuide);
        y += 28;

        RefreshSavedApps();

        // 保存状態を今すぐ復元する ボタン
        _btnRestoreNow = new Button
        {
            Text = "保存状態を今すぐ復元する",
            Location = new Point(20, y),
            Size = new Size(335, 30)
        };
        _btnRestoreNow.Click += BtnRestoreNow_Click;
        this.Controls.Add(_btnRestoreNow);
        y += 33;

        // 注意書き
        var lblWarning = new Label
        {
            Text = "※今すぐ復元では、現在のアプリに閉じる指示を送ります\n　（保存の確認が出たアプリは閉じずに残します）",
            Location = new Point(20, y),
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        this.Controls.Add(lblWarning);
        y += 45;

        // 次回も同じOSで起動する（マルチブート用）
        _chkFixNextBoot = new CheckBox
        {
            Text = "PC終了・PC再起動の後も同じOSで起動する",
            Location = new Point(20, y),
            AutoSize = true,
            Checked = _settings.FixNextBootToCurrentOs
        };
        this.Controls.Add(_chkFixNextBoot);
        y += 25;

        var lblFixNextBoot = new Label
        {
            Text = "※複数のOSを切り替えて使う環境向け。トレイの「PC終了」\n　「PC再起動」のとき、管理者の確認画面が表示されます",
            Location = new Point(20, y),
            AutoSize = true,
            ForeColor = SystemColors.GrayText
        };
        this.Controls.Add(lblFixNextBoot);
        y += 45;

        // OKボタン（中央配置）
        _btnOk = new Button
        {
            Text = "OK",
            Location = new Point(152, y),
            Size = new Size(80, 30)
        };
        _btnOk.Click += BtnOk_Click;
        this.Controls.Add(_btnOk);
        this.AcceptButton = _btnOk;
    }

    private void BtnOk_Click(object? sender, EventArgs e)
    {
        _settings.AutoStartWithWindows = _chkAutoStart.Checked;
        _settings.FixNextBootToCurrentOs = _chkFixNextBoot.Checked;
        _settings.Save();
        _settings.ApplyAutoStart();

        this.DialogResult = DialogResult.OK;
        this.Close();
    }

    private async void BtnSaveSnapshot_Click(object? sender, EventArgs e)
    {
        // 記録中（数秒～数十秒）に二重に押されないよう、終わるまで操作を止める。
        Enabled = false;
        try
        {
            await _saveSnapshotAsync();
        }
        finally
        {
            Enabled = true;
            RefreshSavedApps();
        }
    }

    /// <summary>
    /// 定例状態（snapshot.json）に保存されたアプリ名を1行で並べる。
    /// 収まらない分は末尾を「…」で省略する。保存がなければ非表示。
    /// </summary>
    private void RefreshSavedApps()
    {
        List<string> names = new();
        try
        {
            var profile = RestoreStateStore.Load(AppPaths.SnapshotPath, RestoreStateStore.SnapshotProfileName);
            if (profile != null)
            {
                names = profile.Entries
                    .Select(e => !string.IsNullOrWhiteSpace(e.ApplicationName) ? e.ApplicationName! : e.ProcessName ?? "")
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("設定画面: 保存済みアプリ名の読み込みに失敗", ex);
        }

        bool hasSaved = names.Count > 0;
        _lblSavedApps.Text = hasSaved ? "保存済み: " + string.Join("、", names) : "";
        _lblSavedApps.Visible = hasSaved;
        _lblViewStateGuide.Visible = hasSaved;
    }

    private void BtnRestoreNow_Click(object? sender, EventArgs e)
    {
        // DialogResult.Yesを返して閉じる。MainForm側で復元処理を実行する。
        this.DialogResult = DialogResult.Yes;
        this.Close();
    }
}
