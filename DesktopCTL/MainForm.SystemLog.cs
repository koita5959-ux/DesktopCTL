namespace DesktopCTL;

/// <summary>
/// 開発中のシステムログ記録（2026-12-28利用者の決定）。「管理者指定起動」で自動で始め、終了と削除は管理者のアカウントの「設定状況」で行う。
/// </summary>
public partial class MainForm
{
    /// <summary>記録していなければ、知らせて始める。始められなくても、管理者の操作は続けられる。</summary>
    private void StartSystemLogIfNeeded()
    {
        try
        {
            // 印が残っていても、大きさの上限などで止まっていれば、新しい記録を始める。
            if (SystemLog.Current() != null && SystemLog.IsRunning()) return;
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

    private void AddSystemLogRows(TableLayoutPanel page)
    {
        AddRow(page, Heading("開発・システムログ"));
        var status = AddRow(page, Note(string.Empty, gray: false));
        var btnStop = PageButton("記録を終了", 130);
        var btnDelete = PageButton("記録を削除", 130);
        AddRow(page, ButtonRow(btnStop, btnDelete));
        AddRow(page, Note("※利用者のアカウントの「管理者指定起動」で始まり、終了するまで続きます。終了しても、次の「管理者指定起動」でまた始まります。窓の題名（メールの件名やファイル名が入ることがあります）も残ります。"));

        void Update()
        {
            if (page.IsDisposed) return;
            var state = SystemLog.Current();
            var files = SystemLog.LogFiles();
            string size = $"{files.Count} 件・{files.Sum(f => f.Length) / 1048576.0:F1} MB";
            status.Text = state == null
                ? "今：記録していません" + (files.Count > 0 ? $"（残っている記録 {size}）" : string.Empty)
                : SystemLog.IsRunning()
                    ? $"今：記録中（{state.StartedAt:MM/dd HH:mm} から、{state.Account}。記録 {size}）" +
                      (AdminRecorder.IsRunning() ? string.Empty : "\n管理者の権限の記録役が動いていません。一瞬で終わるプログラムなどは残りません。")
                    : $"今：記録が止まっています（{state.Account} のサインインで続きます。記録 {size}）";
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

        btnStop.Click += async (_, _) => await Run("終了", () => SystemLog.StopAsync("終了のボタン"));
        btnDelete.Click += async (_, _) =>
        {
            var files = SystemLog.LogFiles();
            if (MessageBox.Show(this,
                    $"システムログ記録 {files.Count} 件を削除します。元に戻せません。\n（アプリのログと画面の記録は消えません）\n\n続けますか？",
                    Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            await Run("削除", () => { SystemLog.DeleteAll(); return Task.CompletedTask; });
        };

        // 大きさと、動いているかの表示を新しくする。
        var timer = new System.Windows.Forms.Timer { Interval = 5000 };
        timer.Tick += (_, _) => { if (!UseWaitCursor) Update(); };
        page.Disposed += (_, _) => timer.Dispose();
        timer.Start();
        Update();
    }
}
