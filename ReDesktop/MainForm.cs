using Microsoft.Win32;

namespace Resume;

/// <summary>
/// タスクトレイ常駐の本体。画面は持たない（非表示）。
/// 記録（状況抽出）と再現（復元）は姉妹アプリStartFormの現行実装
/// （ScreenCapturer.CaptureCurrentWindows / ProfileExecutor）をそのまま使い、
/// ここではReDesktop固有の役割だけを受け持つ。
/// ・「PC終了」「PC再起動」：記録→保存→復元予約→アプリを閉じる→OS終了
/// ・次回起動時：復元予約があれば確認なしで復元する
/// ・定例状態（snapshot.json）の保存と、今すぐの復元
/// OS標準のシャットダウン（SessionEnding）では記録しない。終了処理中は他のアプリが
/// 先に閉じ始めるうえ、ブラウザー等の読み取りに十数秒かかり間に合わないため
/// （2026-10-04の調査。実機ログでSessionEnding自体が来ないケースも確認済み）。
/// </summary>
public class MainForm : Form
{
    private NotifyIcon _trayIcon;
    private AppSettings _settings;
    private bool _startupRestoreScheduled;
    // 記録・閉じる・復元のいずれかを実行中。メニューからの二重実行を防ぐ。
    private bool _isBusy;

    public MainForm()
    {
        ExecutionLogger.Info("MainForm: コンストラクタ開始");

        // フォーム自体は非表示。最後の重なり順の確定など、Windowsの前面化の制約上
        // 「自分が前面にいる」必要がある操作のためにだけ一時的に通常表示へ戻すので、
        // 画面外の1ピクセルに置いて利用者からは見えないようにする。
        this.StartPosition = FormStartPosition.Manual;
        this.Location = new Point(-32000, -32000);
        this.Size = new Size(1, 1);
        this.WindowState = FormWindowState.Minimized;
        this.ShowInTaskbar = false;
        this.FormBorderStyle = FormBorderStyle.None;
        this.Opacity = 0;

        // 設定の読み込み
        _settings = AppSettings.Load();

        // 設定上は自動起動ONでも、インストール直後など一度も設定画面を
        // 開いていない場合はスタートアップショートカットが未作成のことがあるため同期する
        _settings.EnsureAutoStartApplied();

        // タスクトレイアイコン
        Icon? appIcon = null;
        try
        {
            var stream = System.Reflection.Assembly.GetExecutingAssembly()
                .GetManifestResourceStream("app.ico");
            if (stream != null)
            {
                appIcon = new Icon(stream);
            }
        }
        catch { }

        _trayIcon = new NotifyIcon
        {
            Icon = appIcon ?? SystemIcons.Application,
            Text = Program.DisplayName,
            Visible = true,
            ContextMenuStrip = CreateMenu()
        };
        // 左クリックでも右クリックと同じメニューを出す。NotifyIconの右クリック表示と
        // 同じ内部処理を使い、位置と「外側クリックで閉じる」動作をそろえる。
        _trayIcon.MouseUp += (s, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            typeof(NotifyIcon)
                .GetMethod("ShowContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.Invoke(_trayIcon, null);
        };

        // OS標準のシャットダウン・ログオフは記録しない。発生した事実だけをログへ残す。
        SystemEvents.SessionEnding += OnSessionEnding;

        // 起動時の復元フローは初回表示直後に実行（--installed 引数時はスキップ）
        var args = Environment.GetCommandLineArgs();
        bool isInstalledLaunch = args.Any(a => a.Equals("--installed", StringComparison.OrdinalIgnoreCase));
        ExecutionLogger.Info($"MainForm: isInstalledLaunch={isInstalledLaunch}");
        if (!isInstalledLaunch)
        {
            Shown += ScheduleStartupRestore;
            ExecutionLogger.Info("MainForm: 初回表示直後の復元を予約");
        }
        else
        {
            DeleteRestoreRequest("--installed起動");
            ExecutionLogger.Info("MainForm: --installed起動のため復元フローをスキップ");
        }

        ExecutionLogger.Info("MainForm: コンストラクタ完了");
    }

    private void ScheduleStartupRestore(object? sender, EventArgs e)
    {
        if (_startupRestoreScheduled) return;
        _startupRestoreScheduled = true;
        Shown -= ScheduleStartupRestore;
        BeginInvoke(RestoreOnStartup);
    }

    private ContextMenuStrip CreateMenu()
    {
        var menu = new ContextMenuStrip();

        var statusItem = new ToolStripMenuItem("現在状況");
        statusItem.Click += (s, e) => ShowCurrentStatus();

        var settingsItem = new ToolStripMenuItem("設定");
        settingsItem.Click += (s, e) => ShowSettings();

        var exitItem = new ToolStripMenuItem("終了");
        exitItem.Click += async (s, e) =>
        {
            if (_isBusy) return;

            var result = MessageBox.Show(
                "開いているアプリを正常終了させますか？\n\n" +
                "「はい」→ 各アプリに終了の指示を送ります\n" +
                "　（保存の確認が出たアプリは、そのまま残します）\n" +
                "「いいえ」→ アプリはそのまま残します",
                Program.DisplayName,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (result == DialogResult.Yes)
            {
                await CloseAllWindowsWithProgressAsync("アプリ終了");
            }

            SystemEvents.SessionEnding -= OnSessionEnding;
            _trayIcon.Visible = false;
            Application.Exit();
        };

        var shutdownItem = new ToolStripMenuItem("PC終了");
        shutdownItem.Click += (s, e) => ShutdownOrRestart(BootController.BootAction.Shutdown);

        var restartItem = new ToolStripMenuItem("PC再起動");
        restartItem.Click += (s, e) => ShutdownOrRestart(BootController.BootAction.Restart);

        var statusItem2 = new ToolStripMenuItem("保存状況を確認");
        statusItem2.Click += (s, e) => ShowSavedSnapshot();

        var restoreNowItem = new ToolStripMenuItem("保存を復元する");
        restoreNowItem.Click += (s, e) => RestoreSnapshotNow();

        // 管理者の名前とパスワードで開く管理画面（利用者がサインインしたまま開ける）。
        var adminConsoleItem = new ToolStripMenuItem("管理画面");
        adminConsoleItem.Click += (s, e) => OpenAdminConsole();

        menu.Items.Add(statusItem);
        menu.Items.Add(statusItem2);
        menu.Items.Add(restoreNowItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(adminConsoleItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(shutdownItem);
        menu.Items.Add(restartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        return menu;
    }

    /// <summary>
    /// 「PC終了」「PC再起動」の実行順序を担う。
    /// OSのSessionEnding通知には依存せず、ReDesktop自身が記録の完了を確認してから
    /// アプリを閉じ、BootController経由でOSを終了・再起動する。
    /// </summary>
    private async void ShutdownOrRestart(BootController.BootAction action)
    {
        if (_isBusy) return;
        var actionName = action == BootController.BootAction.Restart ? "PC再起動" : "PC終了";

        var confirm = MessageBox.Show(
            $"開いているアプリの状況を記録してから{actionName}します。よろしいですか？\n\n" +
            "（記録には、開いている画面の数に応じて数秒～数十秒かかります。\n" +
            "　管理者権限の確認画面が表示される場合があります）",
            Program.DisplayName,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;

        _isBusy = true;
        bool committed = false;
        AdminHelper? adminHelper = null;
        try
        {
            // 新しいテストの開始点。ここで前回分のログをアーカイブし、
            // 「今回の記録〜次回起動時の復元」が1本のcurrent.logに連続して残るようにする。
            ExecutionLogger.MarkNewSession();
            ExecutionLogger.Info($"=== {actionName}メニュー選択 ===");

            // 管理者として動くアプリの窓があるか、同じOSで起動する設定のときだけ、記録より前の
            // ここで管理者の許可を1回求める。許可した後は電源が切れるまで操作が要らないようにする。
            // 許可を得た補助役が、管理者のアプリを閉じる指示とOSの固定を行う。
            // 許可がなければ従来どおり進む（管理者のアプリは閉じられず、OSは固定しない）。
            int elevatedWindows = AdminHelper.FindElevatedWindows().Count;
            if (elevatedWindows > 0 || _settings.FixNextBootToCurrentOs)
            {
                ExecutionLogger.Info(
                    $"{actionName}: 管理者の許可が必要 elevatedWindows={elevatedWindows} fixNextBoot={_settings.FixNextBootToCurrentOs}");
                adminHelper = await StartAdminHelperAsync(actionName);
                if (adminHelper == null)
                    ExecutionLogger.Warn($"{actionName}: 管理者の許可なしで続行（管理者のアプリは閉じず、OSも固定しない）");
            }

            var profile = await CaptureProfileAsync(RestoreStateStore.ShutdownProfileName, actionName);
            if (profile == null)
            {
                ExecutionLogger.Warn($"{actionName}: 記録できなかったためOS終了処理を中止");
                return;
            }

            try
            {
                RestoreStateStore.Save(AppPaths.StatePath, profile);
                ExecutionLogger.Info($"{actionName}: 記録を保存 path={AppPaths.StatePath} entries={profile.Entries.Count}");
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"{actionName}: 記録の保存に失敗したためOS終了処理を中止", ex);
                MessageBox.Show(
                    "記録を保存できなかったため、PCの終了処理を中止しました。\n\n" + ex.Message,
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!CreateRestoreRequest())
            {
                ExecutionLogger.Warn($"{actionName}: 復元予約を記録できないためOS終了処理を中止");
                MessageBox.Show(
                    "次回起動時の復元予約を記録できなかったため、PCの終了処理を中止しました。\n\n" +
                    "ログを確認してから、もう一度実行してください。",
                    Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // アプリを閉じる。強制終了はせず、保存の確認等が出たウインドウは残る。
            // 残った場合はOSへ進む前に利用者へ知らせ、未保存の内容を失わせない。
            while (true)
            {
                // 管理者のアプリは補助役から先に閉じる。残った窓は続く閉じる処理が数え、下の知らせに含まれる。
                if (adminHelper != null)
                {
                    var helper = adminHelper;
                    await Task.Run(() => helper.CloseElevatedWindows(actionName));
                }

                var closeResult = await CloseAllWindowsWithProgressAsync(actionName);
                int remaining = closeResult.StillOpen + closeResult.AwaitingUser;
                if (remaining == 0)
                    break;

                var answer = MessageBox.Show(
                    $"閉じられなかったウインドウが{remaining}件あります" +
                    (closeResult.AwaitingUser > 0 ? $"（うち保存の確認などの応答待ち{closeResult.AwaitingUser}件）" : "") +
                    "。\n\n" +
                    "［はい］　このまま" + actionName + "を続けます（Windowsが未保存の確認を出すことがあります）\n" +
                    "［いいえ］もう一度閉じる指示を送ります（先に保存などを済ませてください）\n" +
                    "［キャンセル］" + actionName + "を中止します",
                    Program.DisplayName,
                    MessageBoxButtons.YesNoCancel,
                    MessageBoxIcon.Warning);
                ExecutionLogger.Info($"{actionName}: 閉じられなかったウインドウの知らせ remaining={remaining} answer={answer}");
                if (answer == DialogResult.Yes)
                    break;
                if (answer == DialogResult.Cancel)
                {
                    DeleteRestoreRequest($"{actionName}の中止");
                    return;
                }
            }

            committed = true;
            SystemEvents.SessionEnding -= OnSessionEnding;
            _trayIcon.Visible = false;

            // 終了直前の残存確認用。LibreOfficeは本体(soffice.bin)と起動役(soffice)の両方を見る。
            var closedProcessNames = profile.Entries
                .Select(e => e.ProcessName)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!)
                .ToList();
            if (closedProcessNames.Any(n => n.Equals("soffice.bin", StringComparison.OrdinalIgnoreCase)))
                closedProcessNames.Add("soffice");
            closedProcessNames = closedProcessNames.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            BootController.Execute(action, _settings.FixNextBootToCurrentOs, adminHelper, closedProcessNames);

            Application.Exit();
        }
        finally
        {
            adminHelper?.Dispose();
            if (!committed)
                _isBusy = false;
        }
    }

    /// <summary>
    /// 管理者の許可を求めて補助役を起動する。許可の画面が背後に隠れてタスクバーで点滅する
    /// だけにならないよう、見えない本体を前面扱いにしてから求める。
    /// </summary>
    private async Task<AdminHelper?> StartAdminHelperAsync(string purpose)
    {
        ActivateSelfForUserAction("admin consent");
        var owner = Handle;
        try
        {
            return await Task.Run(() => AdminHelper.TryStart(purpose, owner));
        }
        finally
        {
            ReturnSelfToBackground();
        }
    }

    /// <summary>
    /// 管理画面を管理者として開く。許可の画面が背後に隠れないよう、補助役と同じく
    /// 見えない本体を前面扱いにしてから求める。開いた後の管理画面は別のプロセスで動く。
    /// </summary>
    private void OpenAdminConsole()
    {
        ActivateSelfForUserAction("admin console");
        try
        {
            AdminConsoleForm.Launch(Handle);
        }
        finally
        {
            ReturnSelfToBackground();
        }
    }

    /// <summary>
    /// OS標準のシャットダウン・再起動・ログオフ。記録はしない（クラス冒頭の説明参照）。
    /// </summary>
    private void OnSessionEnding(object sender, SessionEndingEventArgs e)
    {
        ExecutionLogger.Info($"OnSessionEnding発生: Reason={e.Reason}（OS標準の終了では記録しない）");
    }

    /// <summary>
    /// ReDesktopの「PC終了」「PC再起動」で復元予約された次回起動時だけ、
    /// 確認なしで画面配置をそのまま再現する。
    /// OSのスタートアップで先に開いた窓は、StartFormの再現（Step1）が記録と同じ内容の
    /// 窓として見つければそのまま使い、二重に開かない。
    /// </summary>
    private async void RestoreOnStartup()
    {
        // 管理画面の「次回の起動では再現しない」予約（1回限り）。復元予約は残さず片付ける。
        if (AdminPolicy.ConsumeSkipNextRestore())
        {
            ConsumeValidRestoreRequest();
            ExecutionLogger.Info("RestoreOnStartup: 管理者の予約により復元スキップ");
            return;
        }

        if (!ConsumeValidRestoreRequest())
        {
            ExecutionLogger.Info("RestoreOnStartup: 有効な復元予約なし → 復元スキップ");
            return;
        }

        var profile = RestoreStateStore.Load(AppPaths.StatePath, RestoreStateStore.ShutdownProfileName);
        if (profile == null || profile.Entries.Count == 0)
        {
            ExecutionLogger.Info("RestoreOnStartup: state.jsonに記録なし → 復元スキップ");
            return;
        }

        ExecutionLogger.Info($"RestoreOnStartup: state.jsonから{profile.Entries.Count}件を読み込み 確認なしで復元");
        if (await RestoreProfileAsync(profile, "起動時の復元"))
            await RestoreElevatedAppsAsync(profile, "起動時の復元");
    }

    /// <summary>
    /// 記録時に管理者として動いていたアプリを、管理者の許可を1回だけ求めて開き、記録した位置へ
    /// 戻す（ReDesktopの再起動時だけの扱い。2026-10-06利用者合意）。該当アプリがなければ
    /// 許可は求めない。普通のアプリの再現（StartFormと同じ処理）が終わった後に行うため、
    /// 管理者のアプリは普通のアプリより上に重なる。再現は開いて位置を戻すところまで。
    /// </summary>
    private async Task RestoreElevatedAppsAsync(Profile profile, string purpose)
    {
        var targets = profile.Entries
            .Where(e => e.RunsElevated && _settings.GetRestoreMethod(e.ProcessName) != "Excluded")
            // 重なり順の番号は小さいほど上。下になるものから開き、最後に開いたものを一番上にする。
            .OrderByDescending(e => e.ZOrder ?? 0)
            .ToList();
        if (targets.Count == 0)
        {
            ExecutionLogger.Info($"{purpose}: 管理者のアプリなし → 管理者の許可は求めない");
            return;
        }

        if (_isBusy) return;
        _isBusy = true;
        try
        {
            ExecutionLogger.Info(
                $"{purpose}: 管理者のアプリ{targets.Count}件 [{string.Join(", ", targets.Select(e => e.ProcessName))}] のため管理者の許可を求める");
            var helper = await StartAdminHelperAsync(purpose);
            if (helper == null)
            {
                ExecutionLogger.Warn($"{purpose}: 管理者の許可なし → 管理者のアプリは開かない");
                return;
            }

            using (helper)
            {
                int succeeded = 0;
                foreach (var entry in targets)
                {
                    if (await Task.Run(() => helper.Launch(entry)))
                        succeeded++;
                }
                ExecutionLogger.Info($"{purpose}: 管理者のアプリの再現 完了 targets={targets.Count} succeeded={succeeded}");
            }
        }
        finally
        {
            _isBusy = false;
        }
    }

    private bool CreateRestoreRequest()
    {
        try
        {
            var requestedAtUtc = DateTime.UtcNow;
            File.WriteAllText(AppPaths.RestoreRequestPath, requestedAtUtc.ToString("O"));
            ExecutionLogger.Info($"復元予約を作成 path={AppPaths.RestoreRequestPath} requestedAtUtc={requestedAtUtc:O}");
            return true;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("復元予約の作成に失敗", ex);
            return false;
        }
    }

    private bool ConsumeValidRestoreRequest()
    {
        if (!File.Exists(AppPaths.RestoreRequestPath)) return false;

        try
        {
            var text = File.ReadAllText(AppPaths.RestoreRequestPath).Trim();
            if (!DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var requestedAtUtc))
            {
                ExecutionLogger.Warn($"復元予約の日時が不正 path={AppPaths.RestoreRequestPath}");
                return false;
            }

            requestedAtUtc = requestedAtUtc.ToUniversalTime();
            var currentBootAtUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
            var isNextWindowsSession = currentBootAtUtc > requestedAtUtc;
            ExecutionLogger.Info($"復元予約を判定 requestedAtUtc={requestedAtUtc:O} currentBootAtUtc={currentBootAtUtc:O} valid={isNextWindowsSession}");
            return isNextWindowsSession;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("復元予約の読み込みに失敗", ex);
            return false;
        }
        finally
        {
            DeleteRestoreRequest("起動時の予約判定完了");
        }
    }

    private void DeleteRestoreRequest(string reason)
    {
        try
        {
            if (!File.Exists(AppPaths.RestoreRequestPath)) return;
            File.Delete(AppPaths.RestoreRequestPath);
            ExecutionLogger.Info($"復元予約を削除 reason={reason} path={AppPaths.RestoreRequestPath}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"復元予約の削除に失敗 reason={reason}", ex);
        }
    }

    /// <summary>
    /// 今すぐ定例状態（snapshot.json）に戻す
    /// </summary>
    private async void RestoreSnapshotNow()
    {
        if (_isBusy) return;

        var profile = RestoreStateStore.Load(AppPaths.SnapshotPath, RestoreStateStore.SnapshotProfileName);
        if (profile == null || profile.Entries.Count == 0)
        {
            MessageBox.Show(
                "定例状態が保存されていません。\n設定画面から「現在状況保存」を実行してください。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var confirm = MessageBox.Show(
            "現在のアプリをすべて閉じて定例状態に戻します。よろしいですか？\n\n" +
            "（保存の確認が出たアプリは閉じずに残します）",
            Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (confirm != DialogResult.Yes) return;

        _isBusy = true;
        try
        {
            await CloseAllWindowsWithProgressAsync("定例状態の復元");
        }
        finally
        {
            _isBusy = false;
        }
        await RestoreProfileAsync(profile, "定例状態の復元");
    }

    /// <summary>
    /// 設定画面の「現在状況保存」。今の画面を記録して定例状態（snapshot.json）にする。
    /// </summary>
    private async Task SaveSnapshotAsync()
    {
        if (_isBusy) return;
        _isBusy = true;
        try
        {
            var profile = await CaptureProfileAsync(RestoreStateStore.SnapshotProfileName, "定例状態の保存");
            if (profile == null)
                return;

            RestoreStateStore.Save(AppPaths.SnapshotPath, profile);
            ExecutionLogger.Info($"定例状態を保存 path={AppPaths.SnapshotPath} entries={profile.Entries.Count}");
            MessageBox.Show($"現在の状態を保存しました。\n({profile.Entries.Count}件)", Program.DisplayName,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("定例状態の保存に失敗", ex);
            MessageBox.Show("保存に失敗しました: " + ex.Message, Program.DisplayName,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _isBusy = false;
        }
    }

    private void ShowSavedSnapshot()
    {
        var profile = RestoreStateStore.Load(AppPaths.SnapshotPath, RestoreStateStore.SnapshotProfileName);
        if (profile == null || profile.Entries.Count == 0)
        {
            MessageBox.Show("保存されたデータはありません。", Program.DisplayName,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var form = WindowListForm.ForSavedState(profile.Entries, profile.UpdatedAt, "（保存状態）");
        form.ShowDialog();
    }

    /// <summary>
    /// 設定画面を表示する
    /// </summary>
    private void ShowSettings()
    {
        var form = new SettingsForm(_settings, SaveSnapshotAsync, ShowSavedSnapshot);
        var result = form.ShowDialog();
        _settings = AppSettings.Load();

        // 「今すぐ復元」が押された場合、設定画面が閉じた後に復元処理を実行
        if (result == DialogResult.Yes)
        {
            RestoreSnapshotNow();
        }
    }

    /// <summary>
    /// 現在状況を詳細表示する。状況抽出の結果をそのまま一覧表示する。
    /// </summary>
    private async void ShowCurrentStatus()
    {
        if (_isBusy) return;
        _isBusy = true;
        ScreenCapturer.CaptureResult? captureResult;
        try
        {
            captureResult = await RunCaptureWithProgressAsync("確認中", "現在状況");
        }
        finally
        {
            _isBusy = false;
        }
        if (captureResult == null)
            return;

        using var form = WindowListForm.ForCurrentStatus(captureResult.Entries);
        form.ShowDialog();
    }

    // ===== 記録（状況抽出） =====

    /// <summary>
    /// 今の画面を記録し、保存できる形（Profile）にして返す。
    /// 記録できなかった・利用者が中止した場合はnull。記録に漏れがある場合は
    /// 内容を知らせ、このまま使うかを利用者に確かめる（使わない場合もnull）。
    /// </summary>
    private async Task<Profile?> CaptureProfileAsync(string profileName, string purpose)
    {
        var captureResult = await RunCaptureWithProgressAsync("記録中", purpose);
        if (captureResult == null)
        {
            MessageBox.Show(
                $"画面の状況を記録できなかったため、{purpose}を中止しました。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }

        if (captureResult.Entries.Count == 0)
        {
            ExecutionLogger.Warn($"{purpose}: 記録できた項目が0件 targetWindows={captureResult.TargetWindowCount}");
            MessageBox.Show(
                $"記録できるアプリのウインドウが見つからなかったため、{purpose}を中止しました。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return null;
        }

        var notice = BuildCaptureNotice(captureResult);
        if (!string.IsNullOrEmpty(notice))
        {
            ActivateSelfForUserAction($"{purpose} capture notice");
            var answer = MessageBox.Show(
                notice + "\n\nこの記録のまま" + purpose + "を続けますか？\n（はい：継続　いいえ：中止）",
                Program.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            ExecutionLogger.Info($"{purpose}: 記録の知らせ answer={answer}");
            if (answer != DialogResult.Yes)
                return null;
        }

        var displayEnvironment = DisplayEnvironment.Capture();
        ExecutionLogger.Info(
            $"Display environment recorded monitors={DisplayEnvironment.DescribeForLog(displayEnvironment)}",
            "状況記録", "6");

        return new Profile
        {
            ProfileName = profileName,
            CreatedAt = DateTime.Now,
            Entries = captureResult.Entries,
            DisplayEnvironment = displayEnvironment
        };
    }

    /// <summary>
    /// 状況抽出（StartFormと同じ処理）を、進行表示と中断ボタン付きで実行する。
    /// 中断・エラー時はnull。
    /// </summary>
    private async Task<ScreenCapturer.CaptureResult?> RunCaptureWithProgressAsync(string title, string purpose)
    {
        using var cancellation = new CancellationTokenSource();
        using var overlayStatus = new ExecutionOverlayStatusForm(title);
        overlayStatus.SetStepText(purpose);
        overlayStatus.CancelRequested += (_, _) => cancellation.Cancel();
        var progress = new Progress<CaptureProgressInfo>(info =>
        {
            if (overlayStatus.IsDisposed) return;
            if (info.Total > 0)
                overlayStatus.SetProgress(Math.Min(info.Completed, info.Total), info.Total);
            overlayStatus.SetDetailText(info.Message);
            overlayStatus.ReassertTopMost();
        });
        overlayStatus.Show();
        await Task.Yield();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await Task.Run(() => ScreenCapturer.CaptureCurrentWindows(progress, cancellation.Token));
            ExecutionLogger.Info(
                $"{purpose}: 状況抽出完了 entries={result.Entries.Count} targetWindows={result.TargetWindowCount} " +
                $"failures={result.Failures.Count} urlTimeouts={result.UrlReadTimedOutHandles.Count} " +
                $"elapsedMs={stopwatch.ElapsedMilliseconds}",
                "状況記録", "6");
            return result;
        }
        catch (OperationCanceledException)
        {
            ExecutionLogger.Info($"{purpose}: 状況抽出を利用者が中断 elapsedMs={stopwatch.ElapsedMilliseconds}", "状況記録");
            return null;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"{purpose}: 状況抽出に失敗", ex, "状況記録");
            return null;
        }
        finally
        {
            if (!overlayStatus.IsDisposed) overlayStatus.Close();
        }
    }

    /// <summary>
    /// 記録に漏れ・不確かさがある場合の知らせ文。無ければ空文字。
    /// StartFormの状況抽出後の知らせのうち、記録内容そのものに関わるものをまとめる。
    /// </summary>
    private static string BuildCaptureNotice(ScreenCapturer.CaptureResult captureResult)
    {
        var sections = new List<string>();

        if (captureResult.Failures.Count > 0)
        {
            const int maxDisplayed = 5;
            var lines = captureResult.Failures.Take(maxDisplayed).Select(failure =>
            {
                string appName = WindowClassifier.GetDisplayNameForProcess(
                    WindowClassifier.GetApplicationName(
                        WindowClassifier.GetApplicationKind(failure.ProcessName, failure.ProcessPath ?? string.Empty),
                        failure.ProcessName));
                string title = string.IsNullOrWhiteSpace(failure.WindowTitle) ? string.Empty : $"「{failure.WindowTitle}」";
                return $"・{appName}{title}\n  {failure.Reason}";
            }).ToList();
            if (captureResult.Failures.Count > maxDisplayed)
                lines.Add($"・ほか{captureResult.Failures.Count - maxDisplayed}件");
            sections.Add("記録できなかったウインドウ：\n" + string.Join("\n", lines));
        }

        if (captureResult.UrlReadTimedOutHandles.Count > 0)
        {
            sections.Add(
                $"ブラウザーのアドレスを時間内に読めなかったウインドウが{captureResult.UrlReadTimedOutHandles.Count}件あります。" +
                "\n  これらはアドレスなしで記録され、復元ではブラウザーだけを開きます。");
        }

        if (captureResult.UnreadableContentNotices.Count > 0)
        {
            sections.Add("開いている対象を確認できなかったウインドウ（ファイル欄は空になります）：\n" +
                string.Join("\n", captureResult.UnreadableContentNotices.Select(n => $"・{n}")));
        }

        if (captureResult.MultipleTabWindowNotices.Count > 0)
        {
            sections.Add("複数のタブが開かれているウインドウ（選択中のタブだけを記録します）：\n" +
                string.Join("\n", captureResult.MultipleTabWindowNotices.Select(n => $"・{n}")));
        }

        return string.Join("\n\n", sections);
    }

    // ===== 閉じる =====

    /// <summary>
    /// 画面のアプリをStartFormと同じ方法で閉じる（強制終了しない。保存の確認等が出た
    /// ウインドウは応答待ちとして残す）。
    /// </summary>
    private async Task<(int Requested, int Closed, int StillOpen, int AwaitingUser)> CloseAllWindowsWithProgressAsync(string purpose)
    {
        var progress = new CloseWindowsProgress();
        using var overlayStatus = new ExecutionOverlayStatusForm("閉じています");
        overlayStatus.SetStepText(purpose);
        using var cancellation = new CancellationTokenSource();
        overlayStatus.CancelRequested += (_, _) => cancellation.Cancel();
        using var timer = new System.Windows.Forms.Timer { Interval = 200 };
        timer.Tick += (_, _) =>
        {
            if (overlayStatus.IsDisposed) return;
            if (progress.CloseTotal > 0)
                overlayStatus.SetProgress(Math.Min(progress.Closed, progress.CloseTotal), progress.CloseTotal);
            overlayStatus.ReassertTopMost();
        };
        overlayStatus.Show();
        timer.Start();
        await Task.Yield();

        try
        {
            ExecutionLogger.Info($"{purpose}: 閉じる処理開始");
            var result = await Task.Run(() => ProfileExecutor.CloseAllWindowsAsync(progress, cancellation.Token));
            ExecutionLogger.Info(
                $"{purpose}: 閉じる処理完了 requested={result.Requested} closed={result.Closed} " +
                $"stillOpen={result.StillOpen} awaitingUser={result.AwaitingUser}");
            return (result.Requested, result.Closed, result.StillOpen, result.AwaitingUser);
        }
        catch (OperationCanceledException)
        {
            ExecutionLogger.Info($"{purpose}: 閉じる処理を利用者が中断");
            // 中断した場合は、残っている窓の数が分からないため「残りあり」として返す。
            return (0, 0, 1, 0);
        }
        finally
        {
            timer.Stop();
            if (!overlayStatus.IsDisposed) overlayStatus.Close();
        }
    }

    // ===== 再現（復元） =====

    /// <summary>
    /// 記録をStartFormと同じ処理（ProfileExecutor）で再現する。
    /// 再現へ進んだ場合はtrue（画面環境の違いの確認で中止した場合などはfalse）。
    /// </summary>
    private async Task<bool> RestoreProfileAsync(Profile profile, string purpose)
    {
        if (_isBusy) return false;
        _isBusy = true;
        try
        {
            // 設定の「対象外」にしたアプリは復元しない（WindowListFormのチェックで登録）。
            foreach (var entry in profile.Entries)
            {
                if (entry.IsActive && _settings.GetRestoreMethod(entry.ProcessName) == "Excluded")
                {
                    entry.IsActive = false;
                    ExecutionLogger.Info($"{purpose}: 設定で対象外のため復元しない process={entry.ProcessName}");
                }
            }

            ExecutionLogger.Info(
                $"{purpose}: 開始 profile=\"{profile.ProfileName}\" entries={profile.Entries.Count} " +
                $"active={profile.Entries.Count(e => e.IsActive)} " +
                $"[{string.Join(", ", profile.Entries.Where(e => e.IsActive).Select(e => e.ProcessName))}]");

            if (!ConfirmDisplayEnvironment(profile))
                return false;

            await ExecuteProfileWithProgressAsync(profile, purpose);
            return true;
        }
        finally
        {
            _isBusy = false;
        }
    }

    // 記録したときと画面環境（モニターの数・位置・解像度・拡大率）が違うと、窓が画面から
    // はみ出したり別のモニターへ寄ったりする。違う場合だけ続けるかを聞く（StartFormと同じ）。
    private bool ConfirmDisplayEnvironment(Profile profile)
    {
        if (profile.DisplayEnvironment == null || profile.DisplayEnvironment.Count == 0)
        {
            ExecutionLogger.Info("Display environment check skipped reason=not-recorded");
            return true;
        }

        var current = DisplayEnvironment.Capture();
        bool same = DisplayEnvironment.AreSame(profile.DisplayEnvironment, current);
        ExecutionLogger.Info(
            $"Display environment check same={same} " +
            $"recorded={DisplayEnvironment.DescribeForLog(profile.DisplayEnvironment)} " +
            $"current={DisplayEnvironment.DescribeForLog(current)}");
        if (same)
            return true;

        ActivateSelfForUserAction("display environment mismatch");
        var answer = MessageBox.Show(
            "記録したときと画面の環境が違います。\n" +
            "窓が画面からはみ出したり、別のモニターに置かれたりすることがあります。\n\n" +
            "記録したとき：\n" + DisplayEnvironment.Describe(profile.DisplayEnvironment) + "\n\n" +
            "今：\n" + DisplayEnvironment.Describe(current) + "\n\n" +
            "復元を続けますか？\n（はい：継続　いいえ：中止）",
            Program.DisplayName,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);
        bool proceed = answer == DialogResult.Yes;
        ExecutionLogger.Info($"Display environment notice closed proceed={proceed}");
        return proceed;
    }

    private async Task ExecuteProfileWithProgressAsync(Profile profile, string purpose)
    {
        // 前回実行分の進行状況が一瞬表示されないよう、先に消しておく（StartFormと同じ）。
        ReproductionProgressService.ResetCurrent();

        using var executionCts = new CancellationTokenSource();
        using var overlay = new ExecutionOverlayForm();
        using var overlayStatus = new ExecutionOverlayStatusForm();
        overlay.Show();
        overlayStatus.Show();
        overlayStatus.BringToFront();

        void UpdateStepDisplay()
        {
            if (overlayStatus.IsDisposed || overlay.IsDisposed)
                return;

            // 新しく起動したアプリのウインドウへ隠れることがあるため、最前面へ置き直す。
            overlayStatus.ReassertTopMost();

            var (state, step1PhaseNumber, step1ConfirmedCount, step1PendingTotalCount,
                    _, _, step1MeasuredWaitMs,
                    step1StabilityWaitActive, step1StabilityWaitRemainingMs,
                    step2PassNumber, step4PhaseNumber) =
                ReproductionProgressService.Current?.GetExecutionSnapshot()
                    ?? (null, 0, 0, 0, 0, 0, 0, false, 0, 0, 0);
            int stepNumber = MapExecutionStateToStepNumber(state);
            overlayStatus.SetStepText(FormatStepText(state, step1PhaseNumber, step2PassNumber, step4PhaseNumber));

            if (step1MeasuredWaitMs > 0)
                overlayStatus.SetMeasuredWaitText($"Wait {step1MeasuredWaitMs / 1000.0:0.0}s");

            if (step1StabilityWaitActive)
                overlayStatus.SetStabilityWaitRemainingText(
                    $"{Math.Max(0, step1StabilityWaitRemainingMs) / 1000.0:0.0}s");
            else
                overlayStatus.HideStabilityWaitRemaining();

            var (scanCompleted, scanTotal, scanMessage) =
                ReproductionProgressService.Current?.GetStep1ScanSnapshot() ?? (0, 0, null);
            bool scanning = stepNumber == 1 && (step1PhaseNumber == 1 || step1PhaseNumber == 4);
            if (scanning && scanTotal > 0)
                overlayStatus.SetProgress(scanCompleted, scanTotal);
            else if (stepNumber == 1 && step1PhaseNumber == 5 && step1PendingTotalCount > 0)
                overlayStatus.SetProgress(step1ConfirmedCount, step1PendingTotalCount);
            else
                overlayStatus.HideProgress();
            overlayStatus.SetDetailText(scanning ? scanMessage ?? string.Empty : string.Empty);
        }

        UpdateStepDisplay();
        using var stepDisplayTimer = new System.Windows.Forms.Timer { Interval = 50 };
        stepDisplayTimer.Tick += (_, _) => UpdateStepDisplay();
        stepDisplayTimer.Start();

        // 進行表示の終了を一か所にまとめる。中断したときは後片付けを待たずに表示を終える。
        bool executionDisplayFinished = false;
        void FinishExecutionDisplay(string reason)
        {
            if (executionDisplayFinished)
                return;

            executionDisplayFinished = true;
            stepDisplayTimer.Stop();
            if (!overlayStatus.IsDisposed) overlayStatus.Close();
            if (!overlay.IsDisposed) overlay.Close();
            ExecutionLogger.Info($"Execution display finished ({reason})");
        }

        void HideExecutionDisplay()
        {
            if (executionDisplayFinished) return;
            overlay.Hide();
            overlayStatus.Hide();
        }

        void ShowExecutionDisplay()
        {
            if (executionDisplayFinished) return;
            overlay.Show();
            overlayStatus.Show();
            overlayStatus.BringToFront();
            overlayStatus.ReassertTopMost();
        }

        overlayStatus.CancelRequested += (_, _) =>
        {
            executionCts.Cancel();
            FinishExecutionDisplay("cancel requested");
        };

        await Task.Yield();

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        ProfileExecutionResult? executionResult = null;
        try
        {
            var executor = new ProfileExecutor(new LastPositionService());
            // バックグラウンドスレッドからは直接ダイアログを開けないため、UIスレッドへ橋渡しする。
            executor.NoWindowAbortHandler = applicationNames =>
            {
                Invoke(() =>
                {
                    HideExecutionDisplay();
                    ActivateSelfForUserAction("step1 no window abort");
                    ExecutionLogger.Info(
                        $"Step 1 no window abort notice shown apps=[{string.Join(", ", applicationNames)}]");
                    MessageBox.Show(
                        "次のアプリのウインドウが表示されませんでした。復元を中止します。\n\n" +
                        string.Join("\n", applicationNames.Select(name => "・" + name)),
                        Program.DisplayName,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                    ExecutionLogger.Info("Step 1 no window abort notice closed");
                });
                return Task.CompletedTask;
            };

            executor.OfficeSuiteCoexistenceHandler = () =>
            {
                bool proceed = false;
                Invoke(() =>
                {
                    HideExecutionDisplay();
                    ActivateSelfForUserAction("office suite coexistence");
                    ExecutionLogger.Info("Office suite coexistence notice shown");
                    var answer = MessageBox.Show(
                        "MS OfficeとLibreOfficeを同時に使うと、アプリ側が不規則な動きになるため、お勧めできません。\n\n" +
                        "復元を続けますか？\n（はい：継続　いいえ：中止）",
                        Program.DisplayName,
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    proceed = answer == DialogResult.Yes;
                    ExecutionLogger.Info($"Office suite coexistence notice closed proceed={proceed}");
                    if (proceed)
                        ShowExecutionDisplay();
                });
                return Task.FromResult(proceed);
            };

            executor.FinalZOrderHandler = action =>
            {
                bool result = false;
                Invoke(() =>
                {
                    // 最後の重なり順の確定は、Windowsの前面化の制約上、このアプリが前面に
                    // いる状態で行う必要がある（StartFormはメイン画面を前面へ出して行う）。
                    // ReDesktopは画面を持たないため、見えない本体を一時的に前面扱いにする。
                    HideExecutionDisplay();
                    ActivateSelfForUserAction("final z-order");
                    result = action();
                    ReturnSelfToBackground();
                    ShowExecutionDisplay();
                });
                return Task.FromResult(result);
            };

            // 起動命令の一部はOS側のダイアログ待ちで長時間止まり得るため、裏のスレッドで実行する。
            executionResult = await Task.Run(() => executor.ExecuteAsync(profile, executionCts.Token));
        }
        catch (OperationCanceledException)
        {
            ReproductionProgressService.Current?.MarkCancelled();
            ExecutionLogger.Info($"{purpose}: 利用者の中断により終了");
        }
        catch (Exception ex)
        {
            FinishExecutionDisplay("execution error");
            ExecutionLogger.Error($"{purpose}: 実行中にエラー", ex);
            ActivateSelfForUserAction("execution error");
            MessageBox.Show($"復元中にエラーが発生しました：\n{ex.Message}",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            FinishExecutionDisplay("execution ended");
        }

        ExecutionLogger.Info(
            $"{purpose}: 結果 isNull={executionResult == null} " +
            $"targetFailures={executionResult?.TargetFailures.Count ?? -1} " +
            $"notices={executionResult?.Notices.Count ?? -1} elapsedMs={stopwatch.ElapsedMilliseconds}");

        if (executionResult != null &&
            (executionResult.TargetFailures.Count > 0 || executionResult.Notices.Count > 0))
        {
            ActivateSelfForUserAction("execution result notices");
            MessageBox.Show(
                BuildExecutionResultMessage(executionResult),
                Program.DisplayName,
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    // 実行結果の知らせ文（StartFormのイレギュラー対応オン時と同じ並び）。
    private static string BuildExecutionResultMessage(ProfileExecutionResult executionResult)
    {
        static string ShortenTarget(string target)
        {
            const int maxLength = 180;
            return target.Length <= maxLength ? target : target[..maxLength] + "…";
        }

        string nl = Environment.NewLine;
        var failureDetails = string.Join(nl + nl,
            executionResult.TargetFailures.Select(failure =>
                $"・{failure.ApplicationName}{nl}  {ShortenTarget(failure.Target)}{nl}  {failure.Reason}"));
        var userActionDetails = string.Join(nl + nl,
            executionResult.Notices.Where(notice => notice.RequiresUserAction).Select(notice =>
                $"・{(notice.RecordedZOrder.HasValue ? $"Z順{notice.RecordedZOrder} " : "")}{notice.ApplicationName}{nl}" +
                $"  {ShortenTarget(notice.Target)}{nl}  {notice.Reason}"));
        var noticeDetails = string.Join(nl + nl,
            executionResult.Notices.Where(notice => !notice.RequiresUserAction && !notice.IsInformation).Select(notice =>
                $"・{notice.ApplicationName}{nl}  {ShortenTarget(notice.Target)}{nl}  {notice.Reason}"));
        var informationDetails = string.Join(nl + nl,
            executionResult.Notices.Where(notice => !notice.RequiresUserAction && notice.IsInformation).Select(notice =>
                $"・{notice.ApplicationName}{nl}  {ShortenTarget(notice.Target)}{nl}  {notice.Reason}"));

        var sections = new List<string>();
        if (!string.IsNullOrEmpty(failureDetails))
            sections.Add("指定ファイル／URLを開けなかったアプリ" + nl + nl + failureDetails);
        if (!string.IsNullOrEmpty(userActionDetails))
            sections.Add("利用者の操作が必要な項目" + nl + nl + userActionDetails);
        if (!string.IsNullOrEmpty(noticeDetails))
            sections.Add("再現状態を確認できなかった項目" + nl + nl + noticeDetails);
        if (!string.IsNullOrEmpty(informationDetails))
            sections.Add("再現はできましたが、お知らせがある項目" + nl + nl + informationDetails);

        return "復元結果に確認が必要な項目があります。" + nl + nl +
            string.Join(nl + nl, sections) + nl + nl +
            "画面の表示内容を確認してください。";
    }

    private static int MapExecutionStateToStepNumber(string? state)
    {
        if (string.IsNullOrEmpty(state) || state == "running")
            return 1;
        if (state == "step1_completed")
            return 2;
        if (state is "step2_completed" or "step2_blocked_before_step3" or "step3_management_handoff_count_mismatch" or "step3_running")
            return 3;
        if (state.StartsWith("step3_completed", StringComparison.Ordinal) || state == "step3_carried_over")
            return 4;
        if (state == "step4_completed")
            return 5;
        if (state is "step6_running" or "completed" or "completed_with_unresolved_items")
            return 6;
        return 5;
    }

    private static string FormatStepText(string? state, int step1PhaseNumber, int step2PassNumber, int step4PhaseNumber)
    {
        int stepNumber = MapExecutionStateToStepNumber(state);
        if (stepNumber == 1)
            return $"{stepNumber}.{step1PhaseNumber}";
        if (stepNumber == 2 && step2PassNumber > 0)
            return $"{stepNumber}.{step2PassNumber}";
        if (stepNumber == 4 && step4PhaseNumber > 0)
            return $"{stepNumber}.{step4PhaseNumber}";
        return stepNumber.ToString();
    }

    // ===== 前面化 =====

    /// <summary>
    /// 利用者の判断が必要な知らせを出す直前や、最後の重なり順を確定する直前に、
    /// 見えない本体を前面扱いにする。他アプリの起動を挟んだ直後は、普通に
    /// MessageBox.Showを呼んでもWindowsの制限で前面に出ないことがある（StartFormで実機確認）。
    /// </summary>
    private bool ActivateSelfForUserAction(string context)
    {
        if (IsDisposed || Disposing)
            return false;

        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        // 最小化を解くとWindowsが既定の位置へ戻すことがあるため、画面外へ置き直す。
        Location = new Point(-32000, -32000);
        Show();
        bool foreground = WindowHelper.TryActivateWindowForInput(Handle);
        ExecutionLogger.Info($"Foreground forced for {context} result={foreground} handle=0x{Handle.ToInt64():X}");
        return foreground;
    }

    private void ReturnSelfToBackground()
    {
        if (IsDisposed || Disposing)
            return;
        WindowState = FormWindowState.Minimized;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // OS標準の終了・タスクマネージャー・インストーラーからの終了要求など。
        // 記録はしない（クラス冒頭の説明参照）。経路の判別のためCloseReasonだけを残す。
        ExecutionLogger.Info($"OnFormClosing発生: CloseReason={e.CloseReason}");

        SystemEvents.SessionEnding -= OnSessionEnding;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        base.OnFormClosing(e);
    }
}
