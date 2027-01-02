namespace DesktopCTL;

/// <summary>
/// DesktopCTLの本体。常駐せず、起動すると画面が開くアプリ（2026-12-16利用者合意）。
/// 本筋は「指定したアカウントを、許可した範囲だけで起動させる」こと（利用者権限指定アプリ）。
/// 記録と再現は姉妹アプリStartFormの現行実装（ScreenCapturer.CaptureCurrentWindows /
/// ProfileExecutor）をそのまま使い、記録は1種類（snapshot.json）だけ持つ。
/// 管理者のできること：
///   1. 現在画面の記録　2. 起動アカウントの指定　3. 起動許可範囲の指定
///   4. 以降その起動だけに固定（指定を優先し、解除もできる）
/// 利用者のアカウント：記録の状況を見るだけ（「管理者指定起動」でパスワードが通れば管理者の画面）。
/// 起動の種類
///   - PC起動時の自動起動（--startup）：画面を出さず、固定中かつ起動アカウントなら記録を再現して閉じる
///   - タスクバーの「元の画面に戻す」（--restore）：画面を出さず、記録を再現して閉じる（段階A）
///   - タスクバーの「すべて閉じる」（--close-all）：画面を出さず、開いているウインドウを閉じて終わる
///   - それ以外：画面を開く
/// 画面の中身（カテゴリーごとのページ）は MainForm.Pages.cs。
/// </summary>
public partial class MainForm : Form
{
    private bool _startupRestoreScheduled;
    // 記録・復元を実行中。画面からの二重実行を防ぐ。
    // 実行中は、別に動く「元の画面に戻す」からも分かるよう名前を出しておく（アプリが終われば自動で消える）。
    private EventWaitHandle? _busyMark;
    private bool _isBusy
    {
        get => _busyMark != null;
        set
        {
            if (value)
            {
                _busyMark ??= new EventWaitHandle(false, EventResetMode.ManualReset, Program.BusyName);
                return;
            }
            _busyMark?.Dispose();
            _busyMark = null;
        }
    }

    /// <summary>「元の画面に戻す」か「すべて閉じる」が動いている途中なら、知らせて true を返す（記録・固定・再起動を始めない）。</summary>
    private bool StopWhileRestoring()
    {
        if (!Program.IsRestoreRunning())
        {
            if (AdminPolicy.Load()?.RangeTrial != true)
                return false;
            // 前の試しが途中で終わっている。外すまで、記録・固定・保存は始めない。
            BeginInvoke(async () => await OfferEndRangeTrialAsync());
            return true;
        }
        ExecutionLogger.Info("MainForm: 画面の再現を実行中のため始めない");
        MessageBox.Show(this, "画面の再現か「すべて閉じる」を実行中です。\n終わってから、もう一度行ってください。",
            Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return true;
    }
    // PC起動時の自動起動（画面を出さずに再現だけ行う）。
    private readonly bool _startupMode;
    // タスクバーの「元の画面に戻す」（画面を出さずに再現だけ行う。段階A）。
    private readonly bool _restoreMode;
    // タスクバーの「すべて閉じる」（画面を出さずに閉じるだけ）。
    private readonly bool _closeAllMode;
    // 管理者のグループに属するアカウントか。
    private readonly bool _isAdminAccount;
    // 利用者のアカウントで「管理者指定起動」のパスワードが通った。
    private bool _adminUnlocked;
    // 管理者の権限で動く補助役。管理者指定起動・管理者の設定の保存で得て、画面を閉じるまで保つ。
    private AdminHelper? _sessionHelper;
    // 前面化の制約のため「自分が前面にいる」必要がある操作に使う、見えない窓（旧版の見えない本体と同じ扱い）。
    private readonly AnchorForm _anchor = new();

    /// <summary>管理者の画面を使える状態か（管理者のアカウント、または管理者指定起動済み）。</summary>
    private bool CanManage => _isAdminAccount || _adminUnlocked;

    public MainForm()
    {
        ExecutionLogger.Info("MainForm: コンストラクタ開始");

        _isAdminAccount = AccountRole.IsAdministratorAccount();

        var args = Environment.GetCommandLineArgs();
        _startupMode = args.Any(a => a.Equals(StartupRegistration.StartupArgument, StringComparison.OrdinalIgnoreCase));
        _restoreMode = !_startupMode &&
            args.Any(a => a.Equals(StartupRegistration.RestoreArgument, StringComparison.OrdinalIgnoreCase));
        _closeAllMode = !_startupMode && !_restoreMode &&
            args.Any(a => a.Equals(StartupRegistration.CloseAllArgument, StringComparison.OrdinalIgnoreCase));
        ExecutionLogger.Info(
            $"MainForm: startupMode={_startupMode} restoreMode={_restoreMode} closeAllMode={_closeAllMode} account={AccountRole.CurrentAccountName} adminAccount={_isAdminAccount}");

        if (_startupMode || _restoreMode || _closeAllMode)
        {
            // 画面は出さない。再現の知らせだけを前面に出せるよう、画面外の1ピクセルに置く。
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            WindowState = FormWindowState.Minimized;
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            Opacity = 0;
            // 題名は空（2つ目の起動が「再現中」と判断できるように。Program.ShowExistingInstance参照）。
            Text = string.Empty;
            Shown += ScheduleStartupRestore;
            ExecutionLogger.Info(_closeAllMode
                ? "MainForm: すべて閉じるを予約（終わったら閉じる）"
                : _restoreMode
                ? "MainForm: 元の画面に戻す再現を予約（終わったら閉じる）"
                : "MainForm: PC起動時の再現を予約（終わったら閉じる）");
        }
        else
        {
            BuildWindow();
        }

        ExecutionLogger.Info("MainForm: コンストラクタ完了");
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // 見えない窓は、前面化に使うため最初から作っておく。
        _anchor.Show();
        _anchor.WindowState = FormWindowState.Minimized;
    }

    private void ScheduleStartupRestore(object? sender, EventArgs e)
    {
        if (_startupRestoreScheduled) return;
        _startupRestoreScheduled = true;
        Shown -= ScheduleStartupRestore;
        BeginInvoke(async () =>
        {
            try
            {
                if (_closeAllMode)
                    await CloseAllOnDemandAsync();
                else if (_restoreMode)
                    await RestoreOnDemandAsync();
                else
                    await RestoreOnStartupAsync();
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error("RestoreOnStartup: 予期しない例外", ex);
            }
            finally
            {
                ExecutionLogger.Info(_closeAllMode ? "MainForm: すべて閉じるが終わったため閉じる" : "MainForm: PC起動時の再現が終わったため閉じる");
                Close();
            }
        });
    }

    /// <summary>
    /// 管理者の許可を求めて補助役を起動する。許可の画面が背後に隠れてタスクバーで点滅する
    /// だけにならないよう、見えない本体を前面扱いにしてから求める。
    /// </summary>
    private async Task<AdminHelper?> StartAdminHelperAsync(string purpose)
    {
        // 画面が出ているときは、その画面を許可の画面の持ち主にする（前面にいるため）。
        bool useWindow = !_startupMode && Visible && WindowState != FormWindowState.Minimized;
        if (!useWindow)
            ActivateSelfForUserAction("admin consent");
        var owner = useWindow ? Handle : _anchor.Handle;
        try
        {
            return await Task.Run(() => AdminHelper.TryStart(purpose, owner));
        }
        finally
        {
            if (!useWindow)
                ReturnSelfToBackground();
        }
    }

    /// <summary>
    /// 画面を閉じるまで保つ補助役を得る（管理者指定起動・管理者の設定の保存）。
    /// すでに得ていればそれを返す。許可が得られなければnull。
    /// </summary>
    private async Task<AdminHelper?> GetSessionHelperAsync(string purpose)
    {
        if (_sessionHelper?.IsAlive == true)
            return _sessionHelper;
        _sessionHelper?.Dispose();
        _sessionHelper = await StartAdminHelperAsync(purpose);
        return _sessionHelper;
    }

    /// <summary>
    /// 管理者の設定を保存する。管理者の権限で動いていれば直接、そうでなければ補助役が書く
    /// （管理者のアカウントでも、ふだんは権限を絞って動くため許可の画面が出る）。
    /// </summary>
    private async Task<bool> SavePolicyAsync(AdminPolicy policy, string purpose)
    {
        // 起動アカウント自身の画面で、固定・固定中の保存をするときは、エクスプローラーを終わらせてから保存し、
        // 起動しなおしてタスクバーをその場で作り直す（docs/回答_段階Aの報告へ_v1.md 2章）。
        // 解除では、エクスプローラーに触れない（2026-12-25利用者合意。不安定になるきっかけを減らす）。
        // 隠していた表示は、PCの再起動で戻る。
        bool wasFixed = AdminPolicy.Load()?.StartupFixed == true;
        bool restartExplorer = !AccountRole.IsElevated() &&
                               policy.StartupFixed &&
                               string.Equals(policy.ManagedAccount, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase);
        if (restartExplorer)
        {
            // 範囲は、エクスプローラーが戻ってから効かせる（ApplyRangeAsync）。
            policy.RangeLater = policy.RangeSavedAt != null;
            ExecutionLogger.Info($"{purpose}: エクスプローラーを終わらせて保存し、起動しなおす");
            var (saved, result) = await ExplorerRestarter.AroundAsync(() => SavePolicyCoreAsync(policy, purpose));
            ExecutionLogger.Info($"{purpose}: 保存={saved} エクスプローラー={result}");
            if (saved)
                await Task.Run(() => SettingsCheck.Log("エクスプローラーを起動しなおしたあと", AdminPolicy.Load()));
            if (result == ExplorerRestartResult.OldRemains)
            {
                ShowUnstable(wasFixed
                    ? "PCが不安定になっています。設定は保存していません。\n\nPCを再起動してから、もう一度保存してください。"
                    : "PCが不安定になっています。固定はしていません。\n\nPCを再起動してから、もう一度「固定する」を試してください。\n（画面の記録とアプリの許可は残っています）");
                return false;
            }
            if (result == ExplorerRestartResult.TaskbarNotReady && saved && !wasFixed)
            {
                await UndoUnstableFixAsync(purpose);
                return false;
            }
            if (result == ExplorerRestartResult.TaskbarNotReady)
                ShowTaskbarNotReady(saved ? "設定の保存は済んでいます。" : "設定は保存していません。");
            if (saved && policy.RangeSavedAt != null)
                await ApplyRangeAsync(purpose);
            return saved;
        }
        return await SavePolicyCoreAsync(policy, purpose);
    }

    /// <summary>
    /// PCが不安定になったときの知らせ（2026-12-24利用者指示）。タスクバーが固まっていると、ほかの窓の後ろに
    /// 出たり押しにくかったりするため、最前面に出す。Enter キーでも閉じられる。
    /// </summary>
    private void ShowUnstable(string text)
    {
        ExecutionLogger.Warn("PCが不安定になっている知らせを出す");
        bool topMost = TopMost;
        TopMost = true;
        Activate();
        MessageBox.Show(this, text, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        TopMost = topMost;
    }

    private void ShowTaskbarNotReady(string saved) =>
        ShowInFront("タスクバーが戻っていません。\n" + saved + "\n\nPCを再起動してください。",
            MessageBoxButtons.OK, MessageBoxIcon.Warning, "taskbar not ready");

    /// <summary>
    /// 固定したがタスクバーが戻らなかったとき、固定を取り消して、もう一度固定するよう知らせる
    /// （2026-12-23利用者指示。不安定なまま「固定しました」と出したり、再起動へ進めたりしない）。
    /// </summary>
    private async Task UndoUnstableFixAsync(string purpose)
    {
        ExplorerRestarter.Stage = "安定しないため、固定を取り消しています";
        ExecutionLogger.Warn($"{purpose}: タスクバーが戻らないため、固定を取り消す");
        var policy = AdminPolicy.LoadActive() ?? new AdminPolicy();
        policy.StartupFixed = false;
        policy.RestrictionEnforced = false;
        policy.PasswordClearApprovedFor = null;
        policy.RestoreOriginals = true;
        bool undone = await SavePolicyCoreAsync(policy, purpose + "の取り消し") &&
                      AppLockerRestriction.IsReleased(AdminPolicy.Load());
        bool ready = await ExplorerRestarter.RestartAsync();
        ExecutionLogger.Info($"{purpose}: 固定の取り消し undone={undone} タスクバー={ready}");
        ShowInFront(
            undone
                ? "固定が安定しなかったため、固定を取り消しました。\n（タスクバーが戻りませんでした）\n\n" +
                  (ready ? "もう一度「固定する」を押してください。" : "PCを再起動してから、もう一度「固定する」を押してください。")
                : "固定が安定しなかったため取り消そうとしましたが、取り消しきれていません。\n\n「解除する」を押してください。",
            MessageBoxButtons.OK, MessageBoxIcon.Warning, "fix undone");
    }

    /// <summary>ほかのアカウントを固定しているなどの理由で進めないとき、知らせて true。</summary>
    private bool StopIfBlocked(string account, bool enforcing = false)
    {
        if (AdminPolicy.WhyBlocked(account, AdminPolicy.LoadActive(), enforcing) is not { } why) return false;
        ExecutionLogger.Info($"MainForm: 断った account={account} [{why.Replace("\n", " / ")}]");
        ShowInFront(why, MessageBoxButtons.OK, MessageBoxIcon.Information, "blocked by other account");
        return true;
    }

    private async Task<bool> SavePolicyCoreAsync(AdminPolicy policy, string purpose)
    {
        bool wasFixed = SetupProgress.IsFixedHere(AdminPolicy.Load());
        // 決めた結果を、PC状況の記録に反映する（2027-01-02利用者合意）。保存は待たせない。
        void NotePcState()
        {
            if (_isAdminAccount || AdminPolicy.Load() is not { } saved) return;
            var items = SignInItems.ReadAll();
            _ = Task.Run(() => PcState.Update(saved, items, purpose, justFixed: !wasFixed && SetupProgress.IsFixedHere(saved)));
        }
        try
        {
            // 自分の分を保存するときは、許可の画面を出す前に確かめる（書く側でも、もう一度確かめる）。
            if (!_isAdminAccount && StopIfBlocked(policy.SettingsOf ?? AccountRole.CurrentAccountName, policy.StartupFixed || policy.RangeTrial)) return false;
            // 範囲の行は、起動アカウントのフォルダーの場所を使って作るため、管理者のアカウントの画面では作りなおさない。
            // ほかの人の分を保存するとき（ほかの人の画面からの解除）も、場所が違ってしまうため作りなおさない。
            if (!_isAdminAccount)
            {
                policy.SettingsOf ??= AccountRole.CurrentAccountName;
                if (string.Equals(policy.SettingsOf, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase))
                    await Task.Run(() => WorkRangePlan.Refresh(policy, LoadRecord()));
            }
            if (AccountRole.IsElevated())
            {
                policy.Save();
                ExecutionLogger.Info($"{purpose}: 管理者の設定を直接保存");
                NotePcState();
                return true;
            }

            var helper = await GetSessionHelperAsync(purpose);
            if (helper == null)
            {
                ShowInFront("管理者の許可が得られなかったため、保存していません。",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning, "policy not permitted");
                return false;
            }

            var ok = await Task.Run(() => helper.SavePolicy(policy));
            if (!ok)
            {
                ShowInFront("保存できませんでした。ログを確認してください。",
                    MessageBoxButtons.OK, MessageBoxIcon.Error, "policy not saved");
            }
            else NotePcState();
            return ok;
        }
        catch (PolicyBlockedException ex)
        {
            ShowInFront(ex.Message, MessageBoxButtons.OK, MessageBoxIcon.Warning, "policy blocked");
            return false;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"{purpose}: 管理者の設定の保存に失敗", ex);
            ShowInFront("保存できませんでした。\n" + ex.Message,
                MessageBoxButtons.OK, MessageBoxIcon.Error, "policy save error");
            return false;
        }
    }

    /// <summary>
    /// PC起動時の再現。管理者が「起動の固定」をしていて、今のアカウントが起動アカウントなら、
    /// 記録した画面（snapshot.json）を確認なしで再現する。それ以外は何もしない。
    /// 管理者として動いていたアプリは、管理者のアカウントのときだけ管理者の許可を求めて開く
    /// （利用者のアカウントで起動のたびに管理者のパスワードを求めないため）。
    /// OSのスタートアップで先に開いた窓は、StartFormの再現（Step1）が記録と同じ内容の
    /// 窓として見つければそのまま使い、二重に開かない。
    /// </summary>
    private async Task RestoreOnStartupAsync()
    {
        var policy = AdminPolicy.Load();
        await Task.Run(() => SettingsCheck.Log("再現の前", AdminPolicy.LoadActive()));
        if (policy == null || !policy.StartupFixed)
        {
            ExecutionLogger.Info("RestoreOnStartup: 起動の固定なし → 復元スキップ");
            return;
        }

        if (!string.Equals(policy.ManagedAccount, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase))
        {
            ExecutionLogger.Info(
                $"RestoreOnStartup: 起動アカウントではない account={AccountRole.CurrentAccountName} " +
                $"managed={policy.ManagedAccount} → 復元スキップ");
            return;
        }

        var profile = RestoreStateStore.Load(RecordPath(AccountRole.CurrentAccountName), RestoreStateStore.SnapshotProfileName);
        if (profile == null)
        {
            ExecutionLogger.Info("RestoreOnStartup: 記録なし → 復元スキップ");
            return;
        }
        if (profile.Entries.Count == 0)
        {
            // 何も開かないことも、正しい記録（2027-01-02利用者の決定）。
            ExecutionLogger.Info("RestoreOnStartup: 何も開かない記録 → 何も開かない");
            SupportLog.Add(new SupportLog.Entry { At = DateTime.Now, Kind = SupportLog.KindStart, Name = "PCの起動", Screens = 0, Finished = true });
            return;
        }

        await WaitForDrivesAsync(profile);
        await Task.Run(() => SkipForbidden(profile, policy));
        // 開発用：映らなくなったモニターを、窓を開く前に戻す（DisplayRecovery）。
        int recordedMonitors = profile.DisplayEnvironment?.Count ?? 0;
        var monitorState = await DisplayRecovery.CheckAsync("再現の前", recordedMonitors);
        ExecutionLogger.Info($"RestoreOnStartup: 記録から{profile.Entries.Count}件を確認なしで復元");
        // 開発中の記録：再起動後の再現で動いたものと、PCを起動してから止められたもの。
        using var observer = ExecutionLogger.DetailEnabled ? new AppObserver() : null;
        var restoreStarted = DateTime.Now;
        if (await RestoreProfileAsync(profile, "起動時の復元") && _isAdminAccount)
            await RestoreElevatedAppsAsync(profile, "起動時の復元");
        await Task.Run(() => NoteUnopenedScreens(profile, restoreStarted));
        await DisplayRecovery.CheckAsync("再現の後", recordedMonitors, monitorState);
        await Task.Run(() => SettingsCheck.Log("再現の後", policy));
        if (observer != null)
        {
            await Task.Delay(5000);
            var bootedAt = DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);
            await Task.Run(() => LogBlockedSince(bootedAt, "起動時の復元"));
        }
    }

    /// <summary>起動時の再現の結果を控えに、開けなかった画面をお知らせの記録に残す（知らせは、再現の処理が自分で出す）。</summary>
    private static void NoteUnopenedScreens(Profile profile, DateTime startedAt)
    {
        var start = new SupportLog.Entry
        {
            At = startedAt, Kind = SupportLog.KindStart, Name = "PCの起動", Screens = profile.Entries.Count(e => e.IsActive),
            Finished = HasNewReproductionResult(startedAt)
        };
        var failed = !start.Finished ? new() : ReproductionProgressService.LoadLatestResults(RestoreStateStore.SnapshotProfileName)
            .Where(r => r.Result == ReproductionFinalResults.Failed).ToList();
        string AppOf(ReproductionEntryResult r) => profile.Entries.ElementAtOrDefault(r.ProfileEntryIndex) is { } e ? AppNames.Of(e) : "記録した画面";
        start.Unopened = failed.Select(AppOf).ToList();
        SupportLog.Add(start);
        foreach (var r in failed)
        {
            var entry = profile.Entries.ElementAtOrDefault(r.ProfileEntryIndex);
            string app = AppOf(r);
            NoticeLog.Add(new NoticeLog.Entry
            {
                At = DateTime.Now, Kind = NoticeLog.KindScreen, Name = app, AppId = entry == null ? string.Empty : AppPermissionPanel.KeyOf(entry),
                Reason = "PCを起動したときに、記録した画面を開けませんでした。" + (string.IsNullOrWhiteSpace(r.Summary) ? "" : "\n" + r.Summary),
                Fix = "タスクバーの「元の画面に戻す」で開くか確かめてください。開かないときは、ファイルの場所が変わっていないかを確かめ、画面を記録しなおしてください。",
                Target = entry?.FilePath ?? string.Empty, WindowTitle = entry?.CapturedWindowTitle ?? string.Empty
            });
        }
    }

    /// <summary>
    /// 固定中、仕事の範囲で「開けない」に決めた画面は開かない（開かない窓を待ち続けないため）。
    /// 範囲を効かせた起動テストの間は、開けないことを確かめるため除かない。
    /// </summary>
    private static void SkipForbidden(Profile profile, AdminPolicy? policy)
    {
        if (policy is not { StartupFixed: true, RangeSavedAt: not null } ||
            !string.Equals(policy.ManagedAccount, AccountRole.CurrentAccountName, StringComparison.OrdinalIgnoreCase))
            return;
        foreach (var entry in profile.Entries.Where(e => e.IsActive && RecordConsistency.LevelOf(e, policy.RangeRows) == ProhibitionJudge.Level.Forbid))
        {
            entry.IsActive = false;
            ExecutionLogger.Irregular("画面の再現 範囲のために開かない", "記録した画面がすべて開ける", $"{entry.ProcessName} {entry.FilePath}", "この画面だけ除いて再現する");
        }
    }

    /// <summary>
    /// 記録したファイルとアプリのあるドライブ（ネットワークの場所も）が使えるようになるまで待つ（2026-12-27利用者合意）。
    /// サインインの直後は、ネットワークのドライブがまだつながっていないことがあるため。つながらなくても、15秒で先へ進む。
    /// </summary>
    private static async Task WaitForDrivesAsync(Profile profile)
    {
        var waiting = profile.Entries.Where(e => e.IsActive)
            .SelectMany(e => new[] { e.FilePath, e.ProcessPath })
            .Select(p => p != null && Path.IsPathFullyQualified(p) ? Path.GetPathRoot(p) : null)
            .Where(r => !string.IsNullOrEmpty(r)).Select(r => r!.ToUpperInvariant()).Distinct().ToList();
        string all = string.Join(" ", waiting);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // つながらない相手への問い合わせは長く戻らないことがあるため、1か所ずつ別に調べ、待つ時間は全体で区切る。
        var checks = waiting.ToDictionary(r => r, r => Task.Run(async () =>
        {
            while (sw.ElapsedMilliseconds < 15000 && !Directory.Exists(r))
                await Task.Delay(500);
        }));
        await Task.WhenAny(Task.WhenAll(checks.Values), Task.Delay(15000));
        long ms = sw.ElapsedMilliseconds;
        waiting.RemoveAll(r => checks[r].IsCompleted && ms < 15000);
        if (waiting.Count > 0)
            ExecutionLogger.Irregular("ドライブ 使えるようにならない", "15秒以内に使える", string.Join(" ", waiting), "待つのをやめて再現へ進む（そこにあるファイルは開けないことがある）");
        else
            ExecutionLogger.Info($"RestoreOnStartup: 使うドライブを確かめた [{all}] ms={ms}");
    }

    /// <summary>
    /// タスクバーの「元の画面に戻す」（段階A）。利用者の権限のまま、記録した画面を確認なしで再現する。
    /// 開いているウインドウはそのまま使い、閉じたものだけを開き直す（StartFormの再現 Step1）。
    /// 設定を変えるものではないため、起動の固定やアカウントでは止めない。
    /// </summary>
    private async Task RestoreOnDemandAsync()
    {
        var profile = RestoreStateStore.Load(RecordPath(AccountRole.CurrentAccountName), RestoreStateStore.SnapshotProfileName);
        if (profile is { Entries.Count: 0 })
        {
            ExecutionLogger.Info("RestoreOnDemand: 何も開かない記録 → 知らせて終わる");
            ShowInFront("「何も開かない」と記録してあるため、開く画面はありません。", MessageBoxButtons.OK, MessageBoxIcon.Information, "empty record", fromBackground: true);
            return;
        }
        if (profile == null)
        {
            ExecutionLogger.Info("RestoreOnDemand: 記録なし → 知らせて終わる");
            ShowInFront("記録した画面がないため、元の画面に戻せません。\n先に、DesktopCTL の「管理者指定起動」から画面を記録してください。",
                MessageBoxButtons.OK, MessageBoxIcon.Information, "no record", fromBackground: true);
            return;
        }

        ExecutionLogger.Info(
            $"RestoreOnDemand: 記録から{profile.Entries.Count}件を確認なしで再現 account={AccountRole.CurrentAccountName}");
        await Task.Run(() => SkipForbidden(profile, AdminPolicy.Load()));
        if (await RestoreProfileAsync(profile, "元の画面に戻す") && _isAdminAccount)
            await RestoreElevatedAppsAsync(profile, "元の画面に戻す");
    }
    /// <summary>
    /// 記録時に管理者として動いていたアプリを、管理者の許可を1回だけ求めて開き、記録した位置へ
    /// 戻す（DesktopCTLの再起動時だけの扱い。2026-10-06利用者合意）。該当アプリがなければ
    /// 許可は求めない。普通のアプリの再現（StartFormと同じ処理）が終わった後に行うため、
    /// 管理者のアプリは普通のアプリより上に重なる。再現は開いて位置を戻すところまで。
    /// </summary>
    private async Task RestoreElevatedAppsAsync(Profile profile, string purpose)
    {
        var targets = profile.Entries
            .Where(e => e.RunsElevated)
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

    /// <summary>記録しなおしたことを、変更履歴に残す。残せなくても、記録は続ける。</summary>
    private async Task NoteRecordChangeAsync(Profile? before, Profile after)
    {
        try
        {
            var entry = ChangeLog.CompareRecords(before, after, AccountRole.CurrentAccountName);
            if (AccountRole.IsElevated())
            {
                AdminPolicy.EnsureProtectedDirectory();
                ChangeLog.Add(new[] { entry });
            }
            // 履歴のためだけに、管理者の許可を求めなおすことはしない。
            else if (_sessionHelper is not { IsAlive: true } helper || !await Task.Run(() => helper.NoteChange(entry)))
                ExecutionLogger.Warn("画面の記録: 変更履歴に残せなかった");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("画面の記録: 変更履歴に残せなかった", ex);
        }
    }

    /// <summary>
    /// 「画面の記録」。今の画面を記録し、このアカウントの唯一の記録（snapshot.json）として保存する。
    /// 記録しなおすと前の記録は置き換わる。
    /// </summary>
    private async Task RecordScreenAsync()
    {
        if (_isBusy || StopWhileRestoring()) return;
        _isBusy = true;
        try
        {
            // 新しいテストの開始点。前回分のログをアーカイブし、「記録〜次回起動時の再現」が
            // 1本のcurrent.logに続けて残るようにする。
            ExecutionLogger.MarkNewSession();
            ExecutionLogger.Info("=== 画面の記録 ===");

            var profile = await CaptureProfileAsync(RestoreStateStore.SnapshotProfileName, "画面の記録");
            if (profile == null)
                return;

            var previous = LoadRecord();
            string recordPath = AccountStore.PathFor(AccountRole.CurrentAccountName, AccountStore.RecordFile);
            RestoreStateStore.Save(recordPath, profile);
            await NoteRecordChangeAsync(previous, profile);
            ExecutionLogger.Info($"画面の記録を保存 path={recordPath} entries={profile.Entries.Count}");
            // 固定する前は台本も動くため、つながった状態で記録できてしまう。固定したあとに開けなくなりそうなら、ここで知らせる。
            var signInItems = SignInItems.Read();
            SignInItems.Log("画面の記録", signInItems, AdminPolicy.Load(), profile);
            string signInRisk = SignInItems.Risk(SignInItems.Stopped(signInItems, AdminPolicy.Load()), profile) is { } risk
                ? "\n\n※" + risk + "\n仕事のファイルを共有フォルダーに置いて記録しなおすことをおすすめします。" : string.Empty;
            ShowInFront($"今の画面を記録しました。\n（{profile.Entries.Count}件）\n\n続けて「起動テスト」で、元どおりに開くかを確かめてください。{signInRisk}", MessageBoxButtons.OK, MessageBoxIcon.Information, "record saved");

            // 固定中なら、タスクバーの並びも新しい記録から作り直す（段階A。次の起動から反映）。
            // 作り直しは管理者の権限が要るため、管理者の設定を保存しなおして行う。
            var policy = AdminPolicy.Load();
            if (CanManage && policy?.StartupFixed == true)
            {
                ExecutionLogger.Info("画面の記録: 固定中のためタスクバーの並びを作り直す");
                if (await SavePolicyAsync(policy, "記録しなおしでのタスクバーの作り直し"))
                {
                    var text = TaskbarLayoutFixer.Describe(AdminPolicy.Load());
                    if (text.Length > 0)
                        MessageBox.Show(this, text, Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    if (DescribeRangeConflicts(AdminPolicy.Load(), LoadRecord()) is { } conflict &&
                        MessageBox.Show(this, conflict + "\n\n「OK」を押すと、記録に合わせて、ぶつかっている決まりだけを外します。\n「キャンセル」を押すと、そのままにします（この画面は開きません）。",
                            Program.DisplayName, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) == DialogResult.OK)
                        await FitRangeToRecordAsync();
                }
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("画面の記録の保存に失敗", ex);
            ShowInFront("記録の保存に失敗しました: " + ex.Message, MessageBoxButtons.OK, MessageBoxIcon.Error, "record save failed");
        }
        finally
        {
            _isBusy = false;
        }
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
            ShowInFront(
                $"画面の状況を記録できなかったため、{purpose}を中止しました。",
                MessageBoxButtons.OK, MessageBoxIcon.Warning, $"{purpose} capture failed");
            return null;
        }

        // 何も開いていないことも記録できる（2027-01-02利用者の決定）。窓はあるのに読めなかったときは、取り違えないよう、これまでどおり止める。
        if (captureResult.Entries.Count == 0 && captureResult.TargetWindowCount == 0 && captureResult.Failures.Count == 0)
        {
            var empty = ShowInFront("開いているアプリの画面がありません。\n\n「PCを起動したときに、何も開かない」と記録しますか？",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, $"{purpose} capture nothing");
            ExecutionLogger.Info($"{purpose}: 何も開いていない answer={empty}");
            if (empty != DialogResult.Yes) return null;
        }
        else if (captureResult.Entries.Count == 0)
        {
            ExecutionLogger.Warn($"{purpose}: 記録できた項目が0件 targetWindows={captureResult.TargetWindowCount}");
            ShowInFront(
                $"記録できるアプリのウインドウが見つからなかったため、{purpose}を中止しました。",
                MessageBoxButtons.OK, MessageBoxIcon.Warning, $"{purpose} capture empty");
            return null;
        }

        var notice = BuildCaptureNotice(captureResult);
        if (!string.IsNullOrEmpty(notice))
        {
            var answer = ShowInFront(
                notice + "\n\nこの記録のまま" + purpose + "を続けますか？\n（はい：継続　いいえ：中止）",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, $"{purpose} capture notice");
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
                string appName = AppNames.Of(failure.ProcessPath, WindowClassifier.GetDisplayNameForProcess(
                    WindowClassifier.GetApplicationName(
                        WindowClassifier.GetApplicationKind(failure.ProcessName, failure.ProcessPath ?? string.Empty),
                        failure.ProcessName)));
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

        var answer = ShowInFront(
            "記録したときと画面の環境が違います。\n" +
            "窓が画面からはみ出したり、別のモニターに置かれたりすることがあります。\n\n" +
            "記録したとき：\n" + DisplayEnvironment.Describe(profile.DisplayEnvironment) + "\n\n" +
            "今：\n" + DisplayEnvironment.Describe(current) + "\n\n" +
            "復元を続けますか？\n（はい：継続　いいえ：中止）",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning, "display environment mismatch", fromBackground: true);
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
                    ExecutionLogger.Info(
                        $"Step 1 no window abort notice shown apps=[{string.Join(", ", applicationNames)}]");
                    ShowInFront(
                        "次のアプリのウインドウが表示されませんでした。復元を中止します。\n\n" +
                        string.Join("\n", applicationNames.Select(name => "・" + AppNames.ForMessages(profile)(name))),
                        MessageBoxButtons.OK, MessageBoxIcon.Warning, "step1 no window abort", fromBackground: true);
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
                    ExecutionLogger.Info("Office suite coexistence notice shown");
                    var answer = ShowInFront(
                        "MS OfficeとLibreOfficeを同時に使うと、アプリ側が不規則な動きになるため、お勧めできません。\n\n" +
                        "復元を続けますか？\n（はい：継続　いいえ：中止）",
                        MessageBoxButtons.YesNo, MessageBoxIcon.Warning, "office suite coexistence", fromBackground: true);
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
                    // DesktopCTLは画面を持たないため、見えない本体を一時的に前面扱いにする。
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
            ShowInFront($"復元中にエラーが発生しました：\n{ex.Message}",
                MessageBoxButtons.OK, MessageBoxIcon.Error, "execution error", fromBackground: true);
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
            ShowInFront(
                BuildExecutionResultMessage(executionResult, AppNames.ForMessages(profile)),
                MessageBoxButtons.OK, MessageBoxIcon.Warning, "execution result notices", fromBackground: true);
        }
    }

    // 実行結果の知らせ文（StartFormのイレギュラー対応オン時と同じ並び）。
    private static string BuildExecutionResultMessage(ProfileExecutionResult executionResult, Func<string, string> nameOf)
    {
        static string ShortenTarget(string target)
        {
            const int maxLength = 180;
            return target.Length <= maxLength ? target : target[..maxLength] + "…";
        }

        string nl = Environment.NewLine;
        var failureDetails = string.Join(nl + nl,
            executionResult.TargetFailures.Select(failure =>
                $"・{nameOf(failure.ApplicationName)}{nl}  {ShortenTarget(failure.Target)}{nl}  {failure.Reason}"));
        var userActionDetails = string.Join(nl + nl,
            executionResult.Notices.Where(notice => notice.RequiresUserAction).Select(notice =>
                $"・{(notice.RecordedZOrder.HasValue ? $"Z順{notice.RecordedZOrder} " : "")}{nameOf(notice.ApplicationName)}{nl}" +
                $"  {ShortenTarget(notice.Target)}{nl}  {notice.Reason}"));
        var noticeDetails = string.Join(nl + nl,
            executionResult.Notices.Where(notice => !notice.RequiresUserAction && !notice.IsInformation).Select(notice =>
                $"・{nameOf(notice.ApplicationName)}{nl}  {ShortenTarget(notice.Target)}{nl}  {notice.Reason}"));
        var informationDetails = string.Join(nl + nl,
            executionResult.Notices.Where(notice => !notice.RequiresUserAction && notice.IsInformation).Select(notice =>
                $"・{nameOf(notice.ApplicationName)}{nl}  {ShortenTarget(notice.Target)}{nl}  {notice.Reason}"));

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
        // PC起動時の起動では自分自身が見えない窓。画面を開いた起動では、画面とは別の見えない窓を使う。
        Form target = _startupMode ? this : _anchor;
        if (target.IsDisposed || target.Disposing)
            return false;

        if (target.WindowState == FormWindowState.Minimized)
            target.WindowState = FormWindowState.Normal;
        // 最小化を解くとWindowsが既定の位置へ戻すことがあるため、画面外へ置き直す。
        target.Location = new Point(-32000, -32000);
        target.Show();
        bool foreground = WindowHelper.TryActivateWindowForInput(target.Handle);
        ExecutionLogger.Info($"Foreground forced for {context} result={foreground} handle=0x{target.Handle.ToInt64():X}");
        return foreground;
    }

    /// <summary>
    /// 作業のあとの知らせ。手前に出すところは MessageBox（FrontNotice.cs）が行う。
    /// fromBackground＝画面を出さずに動く処理（再現など）からの知らせ。見えない窓を持ち主にする。
    /// </summary>
    private DialogResult ShowInFront(string text, MessageBoxButtons buttons, MessageBoxIcon icon, string context, bool fromBackground = false)
    {
        ExecutionLogger.Info($"Notice: {context}");
        if (fromBackground) ActivateSelfForUserAction(context);
        return MessageBox.Show(fromBackground && !_startupMode ? _anchor : this, text, Program.DisplayName, buttons, icon);
    }

    private void ReturnSelfToBackground()
    {
        Form target = _startupMode ? this : _anchor;
        if (target.IsDisposed || target.Disposing)
            return;
        target.WindowState = FormWindowState.Minimized;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !ConfirmLosingNotes())
        {
            e.Cancel = true;
            return;
        }
        // 記録・復元の途中で画面を閉じると、進行中の処理が途中で切れるため止める。
        if (_isBusy && !_startupMode && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            MessageBox.Show(this, "処理の実行中です。終わってから閉じてください。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // OS標準の終了・タスクマネージャー・インストーラーからの終了要求など。
        // 記録はしない（クラス冒頭の説明参照）。経路の判別のためCloseReasonだけを残す。
        ExecutionLogger.Info($"OnFormClosing発生: CloseReason={e.CloseReason}");


        _sessionHelper?.Dispose();
        _sessionHelper = null;
        if (!_anchor.IsDisposed)
            _anchor.Close();
        base.OnFormClosing(e);
    }

    /// <summary>
    /// 前面化の制約上「自分が前面にいる」必要がある操作（知らせの前面表示、最後の重なり順の確定、
    /// 管理者の許可の画面）にだけ使う見えない窓。画面外の1ピクセルに置き、利用者からは見えない。
    /// </summary>
    private sealed class AnchorForm : Form
    {
        public AnchorForm()
        {
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-32000, -32000);
            Size = new Size(1, 1);
            ShowInTaskbar = false;
            FormBorderStyle = FormBorderStyle.None;
            Opacity = 0;
            // 題名を空にしておく。2つ目の起動が「開いている画面」を探すとき、題名で本体の画面と見分ける。
            Text = string.Empty;
        }
    }
}
