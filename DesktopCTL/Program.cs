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

    [STAThread]
    static void Main()
    {
        var args = Environment.GetCommandLineArgs();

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

        AppPaths.Initialize();
        ExecutionLogger.Info($"=== Main開始: args=[{string.Join(", ", args)}] ===");
        foreach (var warning in AppPaths.MigrationWarnings)
            ExecutionLogger.Warn(warning);

        // 未捕捉例外はここで確実にログへ落とす。
        // 個別のtry-catchでログしている箇所の外側（イベントハンドラ内等）で例外が起きると、
        // 従来は何の痕跡も残らずアプリが落ちるだけだったため、原因調査のために必須。
        Application.ThreadException += (sender, e) =>
            ExecutionLogger.Error("UIスレッド未捕捉例外", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (sender, e) =>
            ExecutionLogger.Error($"非UIスレッド未捕捉例外(IsTerminating={e.IsTerminating})", e.ExceptionObject as Exception);

        using var mutex = new Mutex(true, "DesktopCTL_SingleInstance", out bool isNew);
        if (!isNew)
        {
            ExecutionLogger.Info("Main: 多重起動検知（既に起動済み） → 開いている画面を前に出して終了");
            ApplicationConfiguration.Initialize();
            ShowExistingInstance();
            return;
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        ApplicationConfiguration.Initialize();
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

        MessageBox.Show(
            "画面の再現を実行中です。\n終わってから、もう一度開いてください。",
            DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
