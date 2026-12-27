namespace DesktopCTL;

/// <summary>「テストの準備」の画面にある、システムログ記録の開始・終了・削除（2026-12-25利用者合意）。</summary>
public partial class MainForm
{
    private void AddSystemLogRows(TableLayoutPanel page)
    {
        AddRow(page, Heading("システムログ記録（テストの間だけ使います）"));
        var status = AddRow(page, Note(string.Empty, gray: false));
        var btnStart = PageButton("開始", 110);
        var btnStop = PageButton("終了", 110);
        var btnDelete = PageButton("削除", 110);
        AddRow(page, ButtonRow(btnStart, btnStop, btnDelete));
        AddRow(page, Note("※窓の開閉と題名、動いたプログラムとその指示（パスワードは伏せます）、エクスプローラーとモニターの状態、Windowsの記録を残します。入力した文字と画面の画像は残しません（題名には、メールの件名やファイル名が入ることがあります）。" +
                          "開始すると、この画面を閉じても、PCを再起動しても続きます。固定を解除しても続くので、要らなくなったら「終了」を押してください。"));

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
                    : $"今：記録が止まっています（{state.Account} のサインインで続きます。大きさの上限で止まったときは「終了」を押してください。記録 {size}）";
            status.ForeColor = state == null ? SystemColors.ControlText : Color.FromArgb(0xC0, 0x40, 0x00);
            btnStart.Enabled = state == null;
            btnStop.Enabled = state != null;
            btnDelete.Enabled = state == null && files.Count > 0;
        }

        async Task Run(string what, Func<Task> action)
        {
            btnStart.Enabled = btnStop.Enabled = btnDelete.Enabled = false;
            try { await action(); }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"SystemLog: {what}できなかった", ex);
                MessageBox.Show(this, $"システムログ記録を{what}できませんでした。\n{ex.Message}", Program.DisplayName,
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            Update();
        }

        btnStart.Click += async (_, _) => await Run("開始", async () =>
        {
            SystemLog.Start();
            // 記録役が立ち上がるまで少し待ってから、状態を出す。
            for (int i = 0; i < 25 && !SystemLog.IsRunning(); i++)
                await Task.Delay(200);
        });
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
        timer.Tick += (_, _) => { if (btnStart.Enabled || btnStop.Enabled) Update(); };
        page.Disposed += (_, _) => timer.Dispose();
        timer.Start();
        Update();
    }
}
