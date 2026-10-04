namespace Resume;

/// <summary>
/// ウィンドウ一覧の詳細表示フォーム。
/// 「現在状況」（ScreenCapturerの取得結果をそのまま表示）と
/// 「保存された状態」（state.json / snapshot.jsonの内容をダークテーマ・チェックボックス付きで表示）の
/// 2モードを共通のListView構成で扱う。
/// </summary>
public class WindowListForm : Form
{
    private ListView _listView;
    private Label _summaryLabel;
    private AppSettings? _settings;
    private readonly bool _showCheckBoxes;

    // ダークテーマ用カラーパレット（保存状態モードのみ使用）
    private static readonly Color FormBgColor = ColorTranslator.FromHtml("#2D2D3D");
    private static readonly Color TextColor = ColorTranslator.FromHtml("#E0E0E0");
    private static readonly Color AccentColor = ColorTranslator.FromHtml("#4CAF82");
    private static readonly Color SubTextColor = ColorTranslator.FromHtml("#8888AA");

    /// <summary>
    /// 現在状況モード：ScreenCapturerの取得結果を加工せず表示する。チェックボックスなし。
    /// </summary>
    public static WindowListForm ForCurrentStatus(List<ProfileEntry> windows)
    {
        string summary = "認識しているウィンドウ: " + windows.Count + "件　　"
            + DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
        string clipboardHeader = "ReDesktop 現在状況　" + DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss")
            + Environment.NewLine + "認識ウィンドウ: " + windows.Count + "件";
        return new WindowListForm(windows, Program.DisplayName + " - 現在状況（詳細）", summary, clipboardHeader, showCheckBoxes: false);
    }

    /// <summary>
    /// 保存状態モード：state.json / snapshot.jsonの内容をダークテーマで表示する。
    /// チェックを外すとそのプロセスをAppSettings.AppRestoreMethodsで除外登録する。
    /// </summary>
    public static WindowListForm ForSavedState(List<ProfileEntry> windows, DateTime? saveTime, string modeLabel)
    {
        string timeText = saveTime?.ToString("yyyy/MM/dd HH:mm:ss") ?? "不明";
        string summary = "保存日時: " + timeText + " " + modeLabel + "　　ウィンドウ数: " + windows.Count + "件";
        string clipboardHeader = "ReDesktop 保存された状態　" + timeText + " " + modeLabel
            + Environment.NewLine + "ウィンドウ数: " + windows.Count + "件";
        return new WindowListForm(windows, Program.DisplayName + " - 保存された状態 (" + timeText + ")", summary, clipboardHeader, showCheckBoxes: true);
    }

    private WindowListForm(List<ProfileEntry> windows, string title, string summaryText, string clipboardHeader, bool showCheckBoxes)
    {
        _showCheckBoxes = showCheckBoxes;
        if (_showCheckBoxes)
        {
            _settings = AppSettings.Load();
        }

        this.Text = title;
        this.Width = 1100;
        this.Height = 600;
        this.StartPosition = FormStartPosition.CenterScreen;
        this.MinimumSize = new Size(800, 400);

        if (_showCheckBoxes)
        {
            this.BackColor = FormBgColor;
            this.ForeColor = TextColor;
        }

        _summaryLabel = new Label
        {
            Text = summaryText,
            Dock = DockStyle.Top,
            Height = 30,
            Padding = new Padding(8, 8, 0, 0),
            Font = new Font("Meiryo UI", 9, FontStyle.Bold)
        };
        if (_showCheckBoxes)
        {
            _summaryLabel.ForeColor = AccentColor;
            _summaryLabel.BackColor = FormBgColor;
        }

        _listView = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            CheckBoxes = _showCheckBoxes,
            Font = new Font("Consolas", 9),
        };

        _listView.Columns.Add("No.", 35);
        _listView.Columns.Add("ProcessPath", 300);
        _listView.Columns.Add("ProcessName", 100);
        _listView.Columns.Add("ClassName", 120);
        _listView.Columns.Add("WindowTitle", 280);
        _listView.Columns.Add("App", 110);
        _listView.Columns.Add("FilePath", 250);
        _listView.Columns.Add("Account", 220);
        _listView.Columns.Add("State", 70);
        _listView.Columns.Add("Position", 120);

        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            var item = new ListViewItem((i + 1).ToString());
            item.SubItems.Add(w.ProcessPath ?? "");
            item.SubItems.Add(w.ProcessName ?? "");
            item.SubItems.Add(w.CapturedWindowClassName ?? "");
            item.SubItems.Add(w.CapturedWindowTitle ?? "");
            item.SubItems.Add(w.ApplicationName ?? "");
            item.SubItems.Add(w.FilePath ?? "");
            item.SubItems.Add(DescribeAccount(w));
            item.SubItems.Add(w.WindowState ?? "");
            item.SubItems.Add((w.CapturedX ?? 0) + "," + (w.CapturedY ?? 0) + " " + (w.CapturedWidth ?? 0) + "x" + (w.CapturedHeight ?? 0));

            if (_showCheckBoxes)
            {
                item.Checked = string.IsNullOrEmpty(w.ProcessName) || _settings!.GetRestoreMethod(w.ProcessName) != "Excluded";
            }

            // 管理者権限で動いていたウインドウは復元の対象外（StartFormと同じ扱い）。
            if (w.RunsElevated)
            {
                item.ForeColor = SystemColors.GrayText;
            }

            _listView.Items.Add(item);
        }

        if (_showCheckBoxes)
        {
            // チェック変更で除外設定を保存
            _listView.ItemCheck += (s, e) =>
            {
                if (e.Index < 0 || e.Index >= windows.Count) return;
                var processName = windows[e.Index].ProcessName;
                if (string.IsNullOrEmpty(processName)) return;

                if (e.NewValue == CheckState.Unchecked)
                {
                    _settings!.AppRestoreMethods[processName] = "Excluded";
                }
                else
                {
                    _settings!.AppRestoreMethods.Remove(processName);
                }
                _settings!.Save();
            };
        }

        // ボタンパネル
        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom,
            Height = 40,
            FlowDirection = FlowDirection.RightToLeft,
            Padding = new Padding(4)
        };

        var btnClose = new Button
        {
            Text = "閉じる",
            Width = 100,
            Height = 30,
            FlatStyle = FlatStyle.Flat
        };
        btnClose.Click += (s, e) => this.Close();

        var btnCopy = new Button
        {
            Text = "クリップボードにコピー",
            Width = 180,
            Height = 30,
            FlatStyle = FlatStyle.Flat
        };
        btnCopy.Click += (s, e) => CopyToClipboard(windows, clipboardHeader);

        if (_showCheckBoxes)
        {
            buttonPanel.BackColor = FormBgColor;
            btnClose.BackColor = FormBgColor;
            btnClose.ForeColor = TextColor;
            btnClose.FlatAppearance.BorderColor = SubTextColor;
            btnCopy.BackColor = FormBgColor;
            btnCopy.ForeColor = TextColor;
            btnCopy.FlatAppearance.BorderColor = SubTextColor;
        }

        buttonPanel.Controls.Add(btnClose);
        buttonPanel.Controls.Add(btnCopy);

        this.Controls.Add(_listView);
        this.Controls.Add(_summaryLabel);
        this.Controls.Add(buttonPanel);
    }

    // ブラウザーのアカウント（ログインメール、無ければプロフィールの表示名とフォルダー名）。
    private static string DescribeAccount(ProfileEntry w)
    {
        if (!string.IsNullOrWhiteSpace(w.ChromeLoginEmail))
            return w.ChromeLoginEmail!;
        if (!string.IsNullOrWhiteSpace(w.ChromeProfileName) || !string.IsNullOrWhiteSpace(w.ChromeProfileDirectory))
            return $"{w.ChromeProfileName} ({w.ChromeProfileDirectory})".Trim();
        return string.Empty;
    }

    /// <summary>
    /// 一覧をタブ区切りテキストとしてクリップボードにコピーする。
    /// </summary>
    private void CopyToClipboard(List<ProfileEntry> windows, string clipboardHeader)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(clipboardHeader);
        sb.AppendLine();
        sb.AppendLine("No.\tProcessPath\tProcessName\tClassName\tWindowTitle\tApp\tFilePath\tAccount\tState\tPosition");

        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            sb.AppendLine(
                (i + 1) + "\t" +
                (w.ProcessPath ?? "") + "\t" +
                (w.ProcessName ?? "") + "\t" +
                (w.CapturedWindowClassName ?? "") + "\t" +
                (w.CapturedWindowTitle ?? "") + "\t" +
                (w.ApplicationName ?? "") + "\t" +
                (w.FilePath ?? "") + "\t" +
                DescribeAccount(w) + "\t" +
                (w.WindowState ?? "") + "\t" +
                (w.CapturedX ?? 0) + "," + (w.CapturedY ?? 0) + " " + (w.CapturedWidth ?? 0) + "x" + (w.CapturedHeight ?? 0)
            );
        }

        Clipboard.SetText(sb.ToString());
        MessageBox.Show("コピーしました", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
