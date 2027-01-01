namespace DesktopCTL;

static class Program
{
    // メッセージや確認画面のタイトルに使うアプリ名（StartForm由来の部品が参照する）。
    // 実機で動いている版を画面から判別できるよう、バージョン番号（csprojのVersion）を付ける。
    internal static readonly string DisplayName = BuildDisplayName();

    private static string BuildDisplayName()
    {
        var version = typeof(Program).Assembly.GetName().Version;
        return version == null ? "DesktopCTL" : $"DesktopCTL v{version.Major}.{version.Minor:D2}.{version.Build:D2}";
    }

    private const string WindowInstanceName = "DesktopCTL_SingleInstance";
    // 画面の再現（PC起動時・「元の画面に戻す」）と「すべて閉じる」を実行している間だけある名前（同時には動かさない）。
    private const string RestoreInstanceName = "DesktopCTL_Restore";
    // 開いている画面が、記録・固定・解除・再起動の処理をしている間だけある名前。
    internal const string BusyName = "DesktopCTL_Busy";

    /// <summary>画面の再現か「すべて閉じる」を実行中か（どの入口からでも）。</summary>
    internal static bool IsRestoreRunning()
    {
        if (!Mutex.TryOpenExisting(RestoreInstanceName, out var running))
            return false;
        running.Dispose();
        return true;
    }

    internal static void ShowRestoreRunning(IWin32Window? owner = null) =>
        MessageBox.Show(owner, "画面の再現か「すべて閉じる」を実行中です。\n終わってから、もう一度押してください。",
            DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);

    /// <summary>
    /// タスクバーの「元の画面に戻す」と「すべて閉じる」。画面を開いているか、固定しているかに関係なく単独で動く
    /// （2026-12-22利用者指示。以前は、画面を開いていると再現せずにその画面を前に出すだけだった）。
    /// 止めるのは、どちらかがすでに動いている途中と、開いている画面が処理をしている途中だけ。
    /// </summary>
    private static void RunFromTaskbar()
    {
        ApplicationConfiguration.Initialize();
        using var restoring = new Mutex(true, RestoreInstanceName, out bool isNew);
        if (!isNew)
        {
            ExecutionLogger.Info("Main: 画面の再現か「すべて閉じる」を実行中 → 知らせて終了");
            ShowRestoreRunning();
            return;
        }
        if (EventWaitHandle.TryOpenExisting(BusyName, out var busy))
        {
            busy.Dispose();
            ExecutionLogger.Info("Main: 開いている画面が処理中 → 知らせて終了");
            MessageBox.Show("DesktopCTL の処理（記録・固定・解除・再起動）を実行中です。\n終わってから、もう一度押してください。",
                DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.Run(new MainForm());
        ExecutionLogger.Info("=== Main終了 ===");
    }

    [STAThread]
    static void Main()
    {
        var args = Environment.GetCommandLineArgs();

        // C:\Program Files に置いた、管理者の権限の記録役（AdminRecorder 参照）。ここからは記録と登録だけを行い、画面は開かない。
        if (AdminRecorder.IsInstalledCopy)
        {
            if (args.Length >= 3 && args[1] == AdminRecorder.Argument)
                Environment.ExitCode = AdminRecorder.Run(args);
            else if (args.Length >= 3 && args[1] == FlowRecorder.Argument)
                Environment.ExitCode = FlowRecorder.Run(args);
            else if (args.Length >= 3 && args[1] == AdminRecorder.InstallArgument)
                Environment.ExitCode = AdminRecorder.RunInstall(args);
            return;
        }

        // ブラウザー等の読み取り役として自分自身を子プロセスで起動したときの入口
        // （StartFormと同じ仕組み）。親と同じログへ書き込み、通常の起動処理・多重起動
        // 判定は行わない。多重起動判定より前に置かないと、常駐中の親に弾かれる。
        if (args.Length >= 2 && args[1] == TabProbeWorker.Argument)
        {
            string? parentLogPath = Environment.GetEnvironmentVariable("STARTFORM_PROBE_LOG_PATH");
            if (!string.IsNullOrEmpty(parentLogPath))
                ExecutionLogger.Attach(parentLogPath);
            TabProbeWorker.Run(args);
            return;
        }

        // 管理者の許可を得て昇格起動された補助役の入口（AdminHelper参照）。親が渡したログへ
        // 書き込み、通常の起動処理・多重起動判定は行わない。座標を本体と同じ扱いにするため、
        // 画面の拡大率の設定だけは本体と同じものを使う。
        if (args.Length >= 2 && args[1] == AdminHelper.Argument)
        {
            ApplicationConfiguration.Initialize();
            AdminHelper.RunHelper(args);
            return;
        }

        // インストーラーがアンインストール・「初期状態に戻す」の前に呼ぶ入口。起動の固定で Windows 側へ
        // 書いたものを戻して終わる。画面は出さず、多重起動判定もしない。インストーラーの一時フォルダーから
        // 動くことがあるため、保存データのフォルダーを作る処理（AppPaths.Initialize）も行わない。
        if (args.Length >= 2 && args[1] == AdminPolicy.ReleaseArgument)
        {
            Environment.ExitCode = AdminPolicy.ReleaseForRemoval(args.Length >= 3 ? args[2] : null);
            return;
        }

        // インストーラーの確認と初期化（InstallerCleanup 参照）。上と同じく画面を出さず、保存データのフォルダーも作らない。
        if (args.Length >= 2 && args[1] == InstallerCleanup.CheckArgument)
        {
            Environment.ExitCode = InstallerCleanup.RunCheck(args);
            return;
        }
        if (args.Length >= 2 && args[1] == InstallerCleanup.CleanupArgument)
        {
            Environment.ExitCode = InstallerCleanup.RunCleanup(args);
            return;
        }
        if (args.Length >= 2 && args[1] == InstallerCleanup.SignOutArgument)
        {
            Environment.ExitCode = InstallerCleanup.RunSignOut(args);
            return;
        }
        if (args.Length >= 2 && args[1] == InstallerAccounts.ListArgument)
        {
            Environment.ExitCode = InstallerAccounts.RunList(args);
            return;
        }
        if (args.Length >= 2 && args[1] == InstallerAccounts.InfoArgument)
        {
            Environment.ExitCode = InstallerAccounts.RunInfo(args);
            return;
        }
        if (args.Length >= 2 && args[1] == InstallerAccounts.DeleteArgument)
        {
            Environment.ExitCode = InstallerAccounts.RunDelete(args);
            return;
        }
        // 管理者のアカウントの画面から、共有用のアカウントの名前とパスワードを変える（SharedFolderFixer 参照）。
        if (args.Length >= 2 && args[1] == SharedFolderFixer.ChangeArgument)
        {
            Environment.ExitCode = SharedFolderFixer.RunChange(args);
            return;
        }

        // インストーラーが、メモの置き場所を用意する（AccountNote 参照）。
        if (args.Length >= 2 && args[1] == AccountNote.PrepareArgument)
        {
            Environment.ExitCode = AccountNote.RunPrepare();
            return;
        }

        // システムログ記録の記録役（SystemLog 参照）。画面は出さず、多重起動判定もしない。
        if (args.Length >= 2 && args[1] == SystemLog.Argument)
        {
            SystemLogRecorder.Run();
            return;
        }

        // 見守り役（Watcher 参照）。固定中だけ裏で動き、アプリが止まったことを知らせる。多重起動判定は自分の印で行う。
        if (args.Length >= 2 && args[1] == Watcher.Argument)
        {
            Watcher.Run();
            return;
        }

        // 「スタートアップ」の控え（StartupCheck 参照）。「確かめなおす（再起動）」のあとのサインインで、1回だけ動く。
        if (args.Length >= 2 && args[1] == StartupCheck.Argument)
        {
            StartupCheck.Run();
            return;
        }

        AppPaths.Initialize();
        ExecutionLogger.Info($"=== Main開始: args=[{string.Join(", ", args)}] version={typeof(Program).Assembly.GetName().Version} ===");
        ExecutionLogger.Detail(() => $"環境 account={AccountRole.CurrentAccountName} elevated={AccountRole.IsElevated()} os={Environment.OSVersion.Version} " +
                                     $"PCの起動={DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64):yyyy-MM-dd HH:mm:ss} exe={Environment.ProcessPath}");
        foreach (var warning in AppPaths.MigrationWarnings)
            ExecutionLogger.Warn(warning);
        // 以前の版の記録を、持ち主のアカウントの場所へ移す。
        AccountStore.TakeOver();

        // 未捕捉例外はここで確実にログへ落とす。
        // 個別のtry-catchでログしている箇所の外側（イベントハンドラ内等）で例外が起きると、
        // 従来は何の痕跡も残らずアプリが落ちるだけだったため、原因調査のために必須。
        Application.ThreadException += (sender, e) =>
            ExecutionLogger.Error("UIスレッド未捕捉例外", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            ExecutionLogger.Error($"非UIスレッド未捕捉例外(IsTerminating={e.IsTerminating})", e.ExceptionObject as Exception);

        // 記録中なら、記録役が動いていることを確かめる（PC起動時の再現を、できるだけ始めから残すため）。
        SystemLog.EnsureRunning();
        // 固定中のアカウントなら、見守り役も動かす（PC起動時と、落ちていたとき）。
        Watcher.EnsureRunning();

        bool startup = args.Any(a => a.Equals(StartupRegistration.StartupArgument, StringComparison.OrdinalIgnoreCase));
        if (!startup && args.Any(a => a.Equals(StartupRegistration.RestoreArgument, StringComparison.OrdinalIgnoreCase) ||
                                      a.Equals(StartupRegistration.CloseAllArgument, StringComparison.OrdinalIgnoreCase)))
        {
            RunFromTaskbar();
            return;
        }

        using var mutex = new Mutex(true, WindowInstanceName, out bool isNew);
        if (!isNew)
        {
            ExecutionLogger.Info("Main: 多重起動検知（既に起動済み） → 開いている画面を前に出して終了");
            ApplicationConfiguration.Initialize();
            ShowExistingInstance();
            return;
        }

        // PC起動時の再現は、再現中の印も持つ。ふつうに画面を開くときは、再現の途中なら開かない
        // （途中の画面を記録したり、閉じたりしないように）。
        using var restoring = startup ? new Mutex(true, RestoreInstanceName, out isNew) : null;
        if (startup ? !isNew : IsRestoreRunning())
        {
            ExecutionLogger.Info($"Main: 画面の再現を実行中 → 終了 startup={startup}");
            ApplicationConfiguration.Initialize();
            if (!startup)
                ShowRestoreRunning();
            return;
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        ApplicationConfiguration.Initialize();
        // 解除のあとは自動起動がなく、PC起動時の再現を通らないため、画面を開いたときにも設定を比べて残す。
        if (!startup)
            Task.Run(() => SettingsCheck.Log("DesktopCTL を開いたとき", AdminPolicy.LoadActive()));
        Application.Run(new MainForm());

        ExecutionLogger.Info("=== Main終了 ===");
    }

    /// <summary>
    /// すでに起動している画面を前に出す。PC起動時の再現中（画面を出さない起動）なら、その旨を知らせる。
    /// </summary>
    private static void ShowExistingInstance()
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        foreach (var process in System.Diagnostics.Process.GetProcessesByName(current.ProcessName))
        {
            using (process)
            {
                if (process.Id == current.Id || process.SessionId != current.SessionId)
                    continue;
                // 題名のある見える窓が本体の画面（前面化用の見えない窓は題名が空）。
                IntPtr hWnd = IntPtr.Zero;
                uint targetId = (uint)process.Id;
                NativeMethods.EnumWindows((candidate, _) =>
                {
                    NativeMethods.GetWindowThreadProcessId(candidate, out uint pid);
                    if (pid == targetId && NativeMethods.IsWindowVisible(candidate) &&
                        NativeMethods.GetWindowTextLength(candidate) > 0)
                    {
                        // 見守り役の知らせも同じ名前のプログラムの窓なので、本体の画面と取り違えない。
                        var title = new System.Text.StringBuilder(256);
                        NativeMethods.GetWindowText(candidate, title, title.Capacity);
                        if (title.ToString() == NoticeForm.Caption)
                            return true;
                        hWnd = candidate;
                        return false;
                    }
                    return true;
                }, IntPtr.Zero);
                if (hWnd == IntPtr.Zero)
                    continue;
                if (NativeMethods.IsIconic(hWnd))
                    NativeMethods.ShowWindow(hWnd, NativeMethods.SW_RESTORE);
                WindowHelper.TryActivateWindowForInput(hWnd);
                ExecutionLogger.Info($"Main: 起動済みの画面を前に出した pid={process.Id} hwnd=0x{hWnd.ToInt64():X}");
                return;
            }
        }

        ShowRestoreRunning();
    }
}
