namespace DesktopCTL;

/// <summary>
/// 開発システムログ（2026-12-28利用者の決定）。「管理者指定起動」で自動で始め、終了と削除は管理者のアカウントの「設定状況」で行う。
/// 記録は人ごとで、「設定状況」で選んでいるアカウントの分だけを終了・削除する（2026-12-29利用者合意）。公開する版では、このファイルごと外す。
/// </summary>
public partial class MainForm
{
    /// <summary>記録していなければ、知らせて始める。始められなくても、管理者の操作は続けられる。</summary>
    private void StartSystemLogIfNeeded()
    {
        try
        {
            // 印が残っていても、大きさの上限などで止まっていれば、新しい記録を始める。
            if (SystemLog.Current(AccountRole.CurrentAccountName) != null && SystemLog.IsRunning()) return;
            SystemLog.Start();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SystemLog: 自動で始められなかった", ex);
            MessageBox.Show(this, $"開発・システムログを開始できませんでした。このまま操作は続けられます。\n{ex.Message}", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        MessageBox.Show(this, "開発・システムログを開始します。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private void AddSystemLogRows(TableLayoutPanel page, string account)
    {
        AddRow(page, Heading($"開発・システムログ（{account}）"));
        var status = AddRow(page, Note(string.Empty, gray: false));
        var btnStop = PageButton("記録を終了", 130);
        var btnDelete = PageButton("記録を削除", 130);
        AddRow(page, ButtonRow(btnStop, btnDelete));
        AddRow(page, Note("※利用者のアカウントの「管理者指定起動」で始まり、終了するまで続きます。終了・削除は、上で選んでいるアカウントの分だけです（PC全体の記録は、だれも記録していないときだけ一緒に消えます）。終了しても、次の「管理者指定起動」でまた始まります。窓の題名（メールの件名やファイル名が入ることがあります）も残ります。"));

        void Update()
        {
            if (page.IsDisposed) return;
            var state = SystemLog.Current(account);
            var files = state == null ? SystemLog.DeletableFiles(account) : SystemLog.LogFilesOf(account);
            string size = $"{files.Count} 件・{files.Sum(f => f.Length) / 1048576.0:F1} MB";
            bool someone = SystemLog.AnyRequested(SystemLog.Directory);
            status.Text = state == null
                ? "今：記録していません" + (files.Count > 0 ? $"（残っている記録 {size}）" : string.Empty)
                : SystemLog.IsRunning(state)
                    ? $"今：記録中（{state.StartedAt:MM/dd HH:mm} から。記録 {size}）"
                    : $"今：待っています（{account} がサインインすると続きます。記録 {size}）";
            var others = SystemLog.RecordingAccounts().Where(a => !a.Equals(account, StringComparison.OrdinalIgnoreCase)).ToList();
            if (others.Count > 0)
                status.Text += $"\nほかに記録を続けている人：{string.Join("、", others)}（上のアカウントを切り替えると、終了できます）";
            if (someone && !AdminRecorder.IsRunning())
                status.Text += "\n管理者の権限の記録役が動いていません。一瞬で終わるプログラムなどは残りません。";
            status.ForeColor = state == null ? SystemColors.ControlText : Color.FromArgb(0xC0, 0x40, 0x00);
            btnStop.Enabled = state != null;
            btnDelete.Enabled = state == null && files.Count > 0;
        }

        async Task Run(string what, Func<Task> action)
        {
            btnStop.Enabled = btnDelete.Enabled = false;
            try { await action(); }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"SystemLog: {what}できなかった", ex);
                MessageBox.Show(this, $"システムログ記録を{what}できませんでした。\n{ex.Message}", Program.DisplayName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            Update();
        }

        btnStop.Click += async (_, _) => await Run("終了", () => SystemLog.StopAsync(account, "終了のボタン"));
        btnDelete.Click += async (_, _) =>
        {
            var files = SystemLog.DeletableFiles(account);
            if (MessageBox.Show(this,
                    $"{account} のシステムログ記録 {files.Count} 件を削除します。元に戻せません。\n（アプリのログと画面の記録は消えません）\n\n続けますか？",
                    Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            await Run("削除", () => { SystemLog.Delete(account); return Task.CompletedTask; });
        };

        // 大きさと、動いているかの表示を新しくする。
        var timer = new System.Windows.Forms.Timer { Interval = 5000 };
        timer.Tick += (_, _) => { if (!UseWaitCursor) Update(); };
        page.Disposed += (_, _) => timer.Dispose();
        timer.Start();
        Update();
    }
}
