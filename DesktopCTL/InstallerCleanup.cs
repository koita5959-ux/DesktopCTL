using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// インストーラーの確認と初期化（2026-12-17利用者合意。「プラス発想より安全」）。
/// ・確認（--installer-check）：管理者のアカウントでサインインして実行しているか。初期化するときは、
///   DesktopCTL の跡があるアカウントがサインインしたままでないか。どちらも満たさなければ何も変えずに止める。
/// ・初期化（--cleanup）：記録（policy.json）の値は使わず、DesktopCTL が書いたと分かる使えなくする設定だけを
///   外す（タスクバー等を元の並びへ戻す復元的な処理はしない。2026-12-18利用者合意）。利用者が自分で設定したものには触れない。
///   順番は「Windows の制限 → サインインと起動の設定 → アカウントごとの設定」（途中で止まっても使えない状態を残さない）。
///   各手順は独立させ、書いた後に読み戻して、項目ごとの結果を結果ファイル（インストーラーが表示する）とログに残す。
///   パスワードには触れない。高速スタートアップにも触れない（オフのままで差し支えない）。
/// 結果ファイルは UTF-8（BOM付き）。インストーラー（Inno Setup）が読み込んで表示する。
/// </summary>
internal static class InstallerCleanup
{
    public const string CheckArgument = "--installer-check";
    public const string CleanupArgument = "--cleanup";
    public const string SignOutArgument = "--signout";
    private const int SignOutWaitSeconds = 90;

    public const int ExitOk = 0;
    public const int ExitPartial = 1;
    public const int ExitNotElevated = 2;
    public const int ExitSignedIn = 3;
    public const int ExitNotAdminLogon = 4;

    private const string WinlogonKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
    private const string SystemPolicyKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string ProfileListKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";
    private const string StartupShortcutName = "DesktopCTL.lnk";
    private const int StandardBootTimeout = 30;

    // アカウントごとに DesktopCTL が書き換えるもの（固定で書き、初期化で Windows 標準＝値なしへ戻す）
    private const string LayoutPolicySubKey = @"Software\Policies\Microsoft\Windows\Explorer";
    private const string SearchSubKey = @"Software\Microsoft\Windows\CurrentVersion\Search";
    private const string AdvancedSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string UserExplorerPolicySubKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string UserSystemPolicySubKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";

    private sealed class Account
    {
        public string Sid { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? ProfilePath { get; init; }
        public List<string> Reasons { get; } = new();
    }

    // ===== 入口 =====

    /// <summary>引数：--installer-check &lt;結果ファイル&gt; &lt;logon|cleanup&gt; &lt;インストール先（| 区切り）&gt;</summary>
    public static int RunCheck(string[] args)
    {
        string resultFile = Arg(args, 2) ?? DefaultResultFile;
        string mode = Arg(args, 3) ?? "logon";
        var dirs = SplitDirs(Arg(args, 4));
        AttachLog(dirs);
        ExecutionLogger.Info($"=== インストーラーの確認 mode={mode} dirs=[{string.Join(" | ", dirs)}] exe={Environment.ProcessPath} ===");
        var lines = new List<string>();
        int code;
        try
        {
            code = Check(mode == "cleanup", dirs, lines);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("InstallerCleanup: 確認に失敗", ex);
            lines.Add("確認の途中で問題が起きたため、止めました：" + ex.Message);
            code = ExitPartial;
        }
        ExecutionLogger.Info($"InstallerCleanup: 確認の結果 exit={code} [{string.Join(" / ", lines)}]");
        WriteResult(resultFile, lines);
        return code;
    }

    /// <summary>引数：--cleanup &lt;結果ファイル&gt; &lt;インストール先（| 区切り）&gt;</summary>
    public static int RunCleanup(string[] args)
    {
        string resultFile = Arg(args, 2) ?? DefaultResultFile;
        var dirs = SplitDirs(Arg(args, 3));
        AttachLog(dirs);
        ExecutionLogger.Info($"=== インストーラーの初期化 dirs=[{string.Join(" | ", dirs)}] exe={Environment.ProcessPath} ===");
        var lines = new List<string>();
        int code;
        try
        {
            code = Check(true, dirs, lines);
            if (code == ExitOk)
                code = Cleanup(dirs, lines);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("InstallerCleanup: 初期化に失敗", ex);
            lines.Add("初期化の途中で問題が起きました：" + ex.Message);
            code = ExitPartial;
        }
        ExecutionLogger.Info($"InstallerCleanup: 初期化の結果 exit={code}");
        foreach (var line in lines)
            ExecutionLogger.Info("InstallerCleanup: " + line);
        WriteResult(resultFile, lines);
        AdminPolicy.WriteReleaseEvent(code == ExitOk ? 0 : 1, string.Join("\n", lines), "DesktopCTL 初期化（インストーラー）");
        return code;
    }

    /// <summary>
    /// 引数：--signout &lt;結果ファイル&gt; &lt;インストール先（| 区切り）&gt;
    /// 利用者がインストーラーで OK したときだけ呼ばれる（2026-12-17利用者合意）。DesktopCTL が設定したアカウントのうち、
    /// サインインしたままのものだけをサインアウトさせ、サインインの終了と設定（レジストリ）の書き戻しが終わるまで待つ。
    /// 待ちきれなければ、初期化へ進まないよう止める。
    /// </summary>
    public static int RunSignOut(string[] args)
    {
        string resultFile = Arg(args, 2) ?? DefaultResultFile;
        var dirs = SplitDirs(Arg(args, 3));
        string? account = Arg(args, 4);
        AttachLog(dirs);
        ExecutionLogger.Info($"=== インストーラーのサインアウト dirs=[{string.Join(" | ", dirs)}] account={account ?? "(跡のあるアカウント)"} exe={Environment.ProcessPath} ===");
        var lines = new List<string>();
        int code;
        try
        {
            code = SignOut(dirs, account, lines);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("InstallerCleanup: サインアウトに失敗", ex);
            lines.Add("サインアウトの途中で問題が起きたため、止めました：" + ex.Message);
            code = ExitSignedIn;
        }
        ExecutionLogger.Info($"InstallerCleanup: サインアウトの結果 exit={code} [{string.Join(" / ", lines)}]");
        WriteResult(resultFile, lines);
        return code;
    }

    internal static int SignOut(List<string> dirs, string? accountName, List<string> lines)
    {
        var checkLines = new List<string>();
        var targets = new List<Account>();
        int code;
        if (accountName != null)
        {
            // プロファイルを削除する、指定したアカウント（管理者・実行している本人は対象にしない）
            code = Check(false, dirs, checkLines);
            if (code != ExitOk)
            {
                lines.AddRange(checkLines);
                return code;
            }
            if (string.Equals(accountName, Environment.UserName, StringComparison.OrdinalIgnoreCase) || AccountRole.IsAdministratorMember(accountName))
            {
                lines.Add($"{accountName} は管理者のアカウントのため、サインアウトさせません（何も変えずに止めました）。");
                return ExitSignedIn;
            }
            var target = TryAccount(accountName);
            if (target == null || !SignedInUserNames().Contains(accountName, StringComparer.OrdinalIgnoreCase))
            {
                lines.Add($"{accountName} はサインインしていません。");
                return ExitOk;
            }
            targets.Add(target);
        }
        else
        {
            code = Check(true, dirs, checkLines, targets);
            if (code != ExitSignedIn)
            {
                lines.AddRange(checkLines);
                return code; // 権限・サインインの確認で止まった、またはサインアウトの必要がない
            }
        }

        foreach (var account in targets)
        {
            foreach (int sessionId in SessionIdsOf(account.Name))
            {
                bool ok = WTSLogoffSession(IntPtr.Zero, sessionId, true);
                ExecutionLogger.Info($"InstallerCleanup: サインアウト account={account.Name} session={sessionId} ok={ok} error={(ok ? 0 : Marshal.GetLastWin32Error())}");
            }
        }

        // サインインが終わり、そのアカウントの設定が書き戻されて閉じられるまで待つ（開いたままでは正しく初期化できない）。
        var deadline = DateTime.UtcNow.AddSeconds(SignOutWaitSeconds);
        List<string> remaining;
        while (true)
        {
            var signedIn = SignedInUserNames();
            remaining = targets
                .Where(a => signedIn.Contains(a.Name, StringComparer.OrdinalIgnoreCase) || HiveLoaded(a.Sid))
                .Select(a => a.Name)
                .ToList();
            if (remaining.Count == 0 || DateTime.UtcNow >= deadline)
                break;
            Thread.Sleep(1000);
        }
        if (remaining.Count > 0)
        {
            lines.Add($"{string.Join("、", remaining)} のサインアウトが {SignOutWaitSeconds} 秒以内に終わらなかったため、何も変えずに止めました。");
            return ExitSignedIn;
        }
        lines.Add($"{string.Join("、", targets.Select(a => a.Name))} をサインアウトしました。");
        return ExitOk;
    }

    /// <summary>InstallerAccounts 用：サインインしているアカウントの名前。</summary>
    internal static List<string> SignedInUserNamesForInstaller() => SignedInUserNames();

    /// <summary>InstallerAccounts 用：管理者の権限で、管理者のアカウントでサインインして実行しているか（止めるときだけ理由を lines に足す）。</summary>
    internal static int CheckAdminLogon(List<string> lines)
    {
        var checkLines = new List<string>();
        int code = Check(false, new List<string>(), checkLines);
        if (code != ExitOk)
            lines.AddRange(checkLines);
        return code;
    }

    private static bool HiveLoaded(string sid)
    {
        using var key = Registry.Users.OpenSubKey(sid);
        return key != null;
    }

    // ===== 確認 =====

    private static int Check(bool forCleanup, List<string> dirs, List<string> lines) =>
        Check(forCleanup, dirs, lines, new List<Account>());

    private static int Check(bool forCleanup, List<string> dirs, List<string> lines, List<Account> blockingAccounts)
    {
        if (!AccountRole.IsElevated())
        {
            lines.Add("管理者の権限で動いていないため、止めました。");
            return ExitNotElevated;
        }

        // 管理者のアカウントでサインインして実行しているか（利用者のアカウントから管理者の許可で起動したものは止める）。
        string me = Environment.UserName;
        string? sessionUser = SessionUserName(Process.GetCurrentProcess().SessionId);
        ExecutionLogger.Info($"InstallerCleanup: 実行しているアカウント process={me} session={sessionUser ?? "(不明)"}");
        if (sessionUser == null || !string.Equals(sessionUser, me, StringComparison.OrdinalIgnoreCase))
        {
            lines.Add($"いまこの画面にサインインしているのは {sessionUser ?? "（不明）"} です。");
            lines.Add("DesktopCTL のインストール・アンインストールは、管理者のアカウントでサインインしてから実行してください" +
                      "（利用者のアカウントから管理者の許可を得て実行すると、そのアカウントの設定を正しく初期化できないため、何も変えずに止めました）。");
            lines.Add("起動の固定をしているときは、先に DesktopCTL の「管理者指定起動」から固定を解除してください。");
            return ExitNotAdminLogon;
        }
        if (!forCleanup)
        {
            lines.Add("管理者のアカウントで実行しています。");
            return ExitOk;
        }

        // DesktopCTL の跡があるアカウントがサインインしたままなら止める（エクスプローラーが設定を書き戻すため。強制はしない）。
        var signedIn = SignedInUserNames();
        ExecutionLogger.Info($"InstallerCleanup: サインイン中のアカウント [{string.Join(", ", signedIn)}]");
        var hints = HintAccounts(dirs);
        var blocking = new List<string>();
        foreach (var name in signedIn)
        {
            if (string.Equals(name, me, StringComparison.OrdinalIgnoreCase))
                continue;
            var account = TryAccount(name);
            if (account == null)
                continue;
            AddFileReasons(account, hints);
            using (var root = Registry.Users.OpenSubKey(account.Sid))
            {
                if (root != null)
                    AddHiveReasons(account, root);
            }
            if (account.Reasons.Count > 0)
            {
                blocking.Add(account.Name);
                blockingAccounts.Add(account);
                ExecutionLogger.Info($"InstallerCleanup: サインインしたままの対象 account={account.Name} reasons=[{string.Join(", ", account.Reasons)}]");
            }
        }
        if (blocking.Count > 0)
        {
            // 次にどうするか（サインアウトさせるか、終了するか）はインストーラーが尋ねる。
            lines.Add($"DesktopCTL が設定したアカウント（{string.Join("、", blocking)}）がサインインしたままです。");
            return ExitSignedIn;
        }
        return ExitOk;
    }

    // ===== 初期化 =====

    private static int Cleanup(List<string> dirs, List<string> lines)
    {
        bool allOk = true;
        // 作業用の場所は、管理者だけが書ける一時フォルダーにする（インストール先は後で消えるため）。
        AdminPolicy.UseDirectory(Path.Combine(Path.GetTempPath(), "DesktopCTL_cleanup", "admin"));

        // 1. 対象のアカウントを見分ける（サインイン中のアカウントは確認で対象でないと分かっているため除く）
        var signedIn = SignedInUserNames();
        var hints = HintAccounts(dirs);
        var accounts = new List<Account>();
        foreach (var account in ListProfiles())
        {
            if (signedIn.Any(n => string.Equals(n, account.Name, StringComparison.OrdinalIgnoreCase)))
                continue;
            try
            {
                AddFileReasons(account, hints);
                TaskbarLayoutFixer.WithUserHive(account.Sid, account.ProfilePath, root => AddHiveReasons(account, root));
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"InstallerCleanup: 跡を確かめられない account={account.Name} error={ex.Message}");
                if (account.Reasons.Count > 0)
                    account.Reasons.Add("（設定を読めない）");
            }
            if (account.Reasons.Count > 0)
                accounts.Add(account);
            ExecutionLogger.Info($"InstallerCleanup: アカウント {account.Name} reasons=[{string.Join(", ", account.Reasons)}]");
        }
        lines.Add(accounts.Count == 0
            ? "対象のアカウント：DesktopCTL が設定したアカウントは見つかりませんでした。"
            : $"対象のアカウント：{string.Join("、", accounts.Select(a => a.Name))}");

        // 2. Windows の制限（DesktopCTL が書いたルールだけ）
        var (appLockerOk, appLockerMessage, removedRules, appLockerLeftover) = AppLockerRestriction.RemoveAllOursForCleanup();
        // △＝制限は外れたが、ほかに戻せなかったことがある（例：サービスの起動方法）。○ と書かない（2026-12-24）。
        lines.Add((!appLockerOk ? "× " : appLockerLeftover ? "△ " : "○ ") + "Windows の制限：" + appLockerMessage);
        allOk &= appLockerOk;

        // 2-2. フォルダーの守り（仕事の範囲。印をたどって、DesktopCTL が書いた行だけ）
        allOk &= Step(lines, "フォルダーの守り", () =>
        {
            var (ok, message) = WorkRangeFixer.RemoveAll();
            return ok ? message : throw new InvalidOperationException(message);
        });

        // 2-2b. サイト・ダウンロード・USBメモリーの制限（仕事の範囲。印をたどって、今も書いた値のままのものだけ）
        allOk &= Step(lines, "サイト・ダウンロード・USBメモリーの制限", () =>
        {
            var (ok, message) = UserRangeFixer.RemoveAll();
            return ok ? message : throw new InvalidOperationException(message);
        });

        // 2-2c. 「使わない」と決めたストアアプリの、裏で動く設定（印をたどって、書く前の値へ）
        allOk &= Step(lines, "「使わない」アプリが自動で動く設定", () =>
        {
            var (ok, message) = BackgroundAppFixer.RemoveAll();
            return ok ? message : throw new InvalidOperationException(message);
        });

        // 2-2d. エクスプローラーの左の一覧の「共有」（印をたどって消す。共有フォルダーは残す）
        allOk &= Step(lines, "エクスプローラーの一覧の「共有」", () =>
        {
            var (ok, message) = ExplorerEntryFixer.RemoveAll();
            return ok ? message : throw new InvalidOperationException(message);
        });

        // 2-3. システムログ記録の、管理者の権限で動く記録役（C:\Program Files に置いたもの）
        allOk &= Step(lines, "管理者の権限の記録役", AdminRecorder.Remove);

        // 3. 全アカウント共通の自動起動（DesktopCTL のショートカットだけ）
        bool startupWasOurs = false;
        allOk &= Step(lines, "PC起動時の自動起動", () =>
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), StartupShortcutName);
            if (!File.Exists(path))
                return "登録はありません。";
            if (!PointsToDesktopCtl(path))
                return "DesktopCTL のものではないため、触れていません。";
            startupWasOurs = true;
            File.Delete(path);
            if (File.Exists(path))
                throw new InvalidOperationException("消したあとも残っています。");
            return "DesktopCTL の登録を消しました。";
        });

        bool pcHasTraces = accounts.Count > 0 || removedRules > 0 || startupWasOurs ||
                           DesktopCtlMarks.HasMachine(DesktopCtlMarks.BootFixed) ||
                           DesktopCtlMarks.HasMachine(DesktopCtlMarks.UserSwitchHidden) ||
                           dirs.Any(d => File.Exists(Path.Combine(d, "admin", "policy.json")));
        ExecutionLogger.Info($"InstallerCleanup: PCに DesktopCTL の跡 {pcHasTraces}");

        // 4. 自動サインイン（対象のアカウントを指しているときだけオフにする。パスワードには触れない）
        allOk &= Step(lines, "自動サインイン", () =>
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(WinlogonKey, writable: true)
                ?? throw new InvalidOperationException("Windows のサインインの設定を開けません。");
            string? auto = key.GetValue("AutoAdminLogon") as string;
            string? user = key.GetValue("DefaultUserName") as string;
            if (auto != "1")
                return "自動サインインはしていません。";
            if (user == null || !accounts.Any(a => string.Equals(a.Name, user, StringComparison.OrdinalIgnoreCase)))
                return $"{user ?? "（不明）"} への自動サインインは DesktopCTL の設定ではないため、触れていません。";
            key.SetValue("AutoAdminLogon", "0", RegistryValueKind.String);
            key.DeleteValue("DefaultPassword", throwOnMissingValue: false);
            if (key.GetValue("AutoAdminLogon") as string != "0" || key.GetValue("DefaultPassword") != null)
                throw new InvalidOperationException("読み戻しで、まだ自動サインインの設定が残っています。");
            return $"{user} への自動サインインをオフにしました（パスワードは空のままです）。";
        });

        // 5. 起動するOS（固定の形＝待ち時間0のとき、または印があるときだけ、Windows 標準の30秒へ）
        allOk &= Step(lines, "起動するOS", () =>
        {
            bool marked = DesktopCtlMarks.HasMachine(DesktopCtlMarks.BootFixed);
            string bootmgr = BootSignInFixer.RunBcdedit("/enum {bootmgr} /v");
            int? timeout = int.TryParse(BootSignInFixer.ReadValue(bootmgr, "timeout"), out var t) ? t : null;
            ExecutionLogger.Info($"InstallerCleanup: 起動の設定 timeout={timeout} default={BootSignInFixer.ReadValue(bootmgr, "default")} marked={marked}");
            if (!marked && !(pcHasTraces && timeout == 0))
                return $"DesktopCTL が固定した形ではないため、触れていません（選択画面の待ち時間 {timeout?.ToString() ?? "不明"} 秒）。";
            if (timeout != StandardBootTimeout)
                BootSignInFixer.RunBcdedit($"/timeout {StandardBootTimeout}");
            string check = BootSignInFixer.RunBcdedit("/enum {bootmgr} /v");
            if (BootSignInFixer.ReadValue(check, "timeout") != StandardBootTimeout.ToString())
                throw new InvalidOperationException("読み戻しで、待ち時間が30秒になっていません。");
            DesktopCtlMarks.SetMachine(DesktopCtlMarks.BootFixed, false);
            return $"選択画面の待ち時間を Windows 標準の {StandardBootTimeout} 秒にしました（起動するOSはこのWindowsのままです）。";
        });

        // 6. ユーザーの切り替えの表示（DesktopCTL が隠した印があるときだけ）
        allOk &= Step(lines, "ユーザーの切り替え", () =>
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(SystemPolicyKey, writable: true);
            object? value = key?.GetValue("HideFastUserSwitching");
            if (!DesktopCtlMarks.HasMachine(DesktopCtlMarks.UserSwitchHidden))
                return value is int v && v == 1
                    ? "隠す設定がありますが、DesktopCTL が書いた印がないため、触れていません。"
                    : "隠す設定はありません。";
            key?.DeleteValue("HideFastUserSwitching", throwOnMissingValue: false);
            if (key?.GetValue("HideFastUserSwitching") != null)
                throw new InvalidOperationException("読み戻しで、隠す設定が残っています。");
            DesktopCtlMarks.SetMachine(DesktopCtlMarks.UserSwitchHidden, false);
            return "隠す設定を消し、Windows 標準（表示する）に戻しました。";
        });

        lines.Add("－ 高速スタートアップ：触れていません（オフのままで差し支えありません）。");

        // 7. アカウントごとの設定（使えなくする設定・並びの指定・サインアウト等の表示）。
        //    タスクバーやスタートメニューを元の並びへ戻すことはしない（2026-12-18利用者合意。復元的な処理は一掃し、
        //    元の状態で使うときはプロファイルの初期化を案内する）。
        foreach (var account in accounts)
            allOk &= Step(lines, $"{account.Name} の設定", () => CleanAccount(account));
        if (accounts.Count > 0)
            lines.Add("－ タスクバーとスタートメニュー：元の並びには戻していません。元の状態で使うときは、プロファイルの初期化をおすすめします（管理者のアカウントで、DesktopCTL の「利用アカウント」の画面か、このインストーラーの「はじめに設定するアカウント」から行えます）。");

        return allOk ? ExitOk : ExitPartial;
    }

    /// <summary>
    /// アカウントの、DesktopCTL が書いた使えなくする設定と並びの指定だけを、新しいアカウントのひな形と同じ「値なし」へ戻す。
    /// タスクバーのピン留めには触れない（固定で並べたものが残る。元に戻すのはプロファイルの初期化）。
    /// </summary>
    private static string CleanAccount(Account account)
    {
        var done = new List<string>();
        var problems = new List<string>();
        TaskbarLayoutFixer.WithUserHive(account.Sid, account.ProfilePath, root =>
        {
            // タスクバーの並びの指定と固定（DesktopCTL のファイルを指しているときだけ）
            using (var key = root.OpenSubKey(LayoutPolicySubKey, writable: true))
            {
                string? layout = key?.GetValue("StartLayoutFile", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (layout != null && layout.Contains("DesktopCTL", StringComparison.OrdinalIgnoreCase))
                {
                    key!.DeleteValue("StartLayoutFile", throwOnMissingValue: false);
                    key.DeleteValue("LockedStartLayout", throwOnMissingValue: false);
                    done.Add("並びの指定と固定");
                }
                else if (layout != null)
                {
                    ExecutionLogger.Info($"InstallerCleanup: {account.Name} の並びの指定は DesktopCTL のものではない file={layout}");
                }
            }
            DeleteValues(root, SearchSubKey, "SearchboxTaskbarMode");
            DeleteValues(root, AdvancedSubKey, "ShowTaskViewButton");
            DeleteValues(root, UserExplorerPolicySubKey, "NoLogoff");
            DeleteValues(root, UserSystemPolicySubKey, "DisableLockWorkstation", "DisableChangePassword");
            DeleteValues(root, SystemLog.RunSubKey, SystemLog.RunValueName);
            done.Add("検索ボックス・タスクビュー・サインアウト等の表示");

            root.DeleteSubKeyTree(DesktopCtlMarks.UserKey, throwOnMissingSubKey: false);

            // 読み戻し
            foreach (var (sub, name) in new[]
                     {
                         (SearchSubKey, "SearchboxTaskbarMode"), (AdvancedSubKey, "ShowTaskViewButton"),
                         (UserExplorerPolicySubKey, "NoLogoff"), (UserSystemPolicySubKey, "DisableLockWorkstation"),
                         (UserSystemPolicySubKey, "DisableChangePassword")
                     })
            {
                using var check = root.OpenSubKey(sub);
                if (check?.GetValue(name) != null)
                    problems.Add($"{name} が残っています");
            }
        });

        if (account.ProfilePath != null)
        {
            foreach (var button in TaskbarLayoutFixer.OwnButtons)
            {
                string link = TaskbarLayoutFixer.OwnShortcutPath(account.ProfilePath, button);
                if (!File.Exists(link) || !PointsToDesktopCtl(link))
                    continue;
                File.Delete(link);
                done.Add($"「{button.Name}」");
            }
        }

        if (problems.Count > 0)
            throw new InvalidOperationException(string.Join("、", problems));
        return $"{string.Join("・", done)}を外しました。";
    }

    private static void DeleteValues(RegistryKey root, string subKey, params string[] names)
    {
        using var key = root.OpenSubKey(subKey, writable: true);
        if (key == null)
            return;
        foreach (var name in names)
            key.DeleteValue(name, throwOnMissingValue: false);
    }

    // ===== 対象のアカウントを見分ける =====

    /// <summary>このPCのアカウント（ProfileList の S-1-5-21-…、プロファイルのフォルダーがあるもの）。</summary>
    private static List<Account> ListProfiles()
    {
        var result = new List<Account>();
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var list = baseKey.OpenSubKey(ProfileListKey);
        if (list == null)
            return result;
        foreach (var sid in list.GetSubKeyNames().Where(s => s.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !s.EndsWith(".bak", StringComparison.OrdinalIgnoreCase)))
        {
            string? profilePath = TaskbarLayoutFixer.ReadProfilePath(sid);
            if (profilePath == null)
                continue;
            string name;
            try
            {
                string full = new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;
                name = full.Contains('\\') ? full[(full.IndexOf('\\') + 1)..] : full;
            }
            catch
            {
                name = Path.GetFileName(profilePath);
            }
            if (string.Equals(name, Environment.UserName, StringComparison.OrdinalIgnoreCase))
                continue; // 実行している管理者自身は対象にしない
            result.Add(new Account { Sid = sid, Name = name, ProfilePath = profilePath });
        }
        return result;
    }

    private static Account? TryAccount(string name)
    {
        try
        {
            string sid = new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier)).Value;
            return new Account { Sid = sid, Name = name, ProfilePath = TaskbarLayoutFixer.ReadProfilePath(sid) };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>管理者の設定ファイルに利用アカウントとして書かれた名前（対象の候補としてだけ使い、値の復元には使わない）。</summary>
    private static List<string> HintAccounts(List<string> dirs)
    {
        var names = new List<string>();
        foreach (var dir in dirs)
        {
            try
            {
                // 預けてあるほかのアカウントの分（以前に固定していた人も、初期化の候補にする）。
                names.AddRange(AdminPolicy.ParkedAccounts(Path.Combine(dir, "admin")));
                string path = Path.Combine(dir, "admin", "policy.json");
                if (!File.Exists(path))
                    continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("managedAccount", out var value) && value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                    names.Add(value.GetString()!);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"InstallerCleanup: 管理者の設定を読めない dir={dir} error={ex.Message}");
            }
        }
        return names;
    }

    private static void AddFileReasons(Account account, List<string> hints)
    {
        if (hints.Any(h => string.Equals(h, account.Name, StringComparison.OrdinalIgnoreCase)))
            account.Reasons.Add("管理者の設定に利用アカウントとして記録");
        if (account.ProfilePath != null)
        {
            foreach (var button in TaskbarLayoutFixer.OwnButtons)
            {
                string link = TaskbarLayoutFixer.OwnShortcutPath(account.ProfilePath, button);
                if (File.Exists(link) && PointsToDesktopCtl(link))
                    account.Reasons.Add($"「{button.Name}」のショートカット");
            }
        }
    }

    private static void AddHiveReasons(Account account, RegistryKey root)
    {
        if (DesktopCtlMarks.HasAccount(root))
            account.Reasons.Add("DesktopCTL の印");
        using var key = root.OpenSubKey(LayoutPolicySubKey);
        if (key?.GetValue("StartLayoutFile", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string layout &&
            layout.Contains("DesktopCTL", StringComparison.OrdinalIgnoreCase))
            account.Reasons.Add("DesktopCTL の並びの指定");
        using var run = root.OpenSubKey(SystemLog.RunSubKey);
        if (run?.GetValue(SystemLog.RunValueName) != null)
            account.Reasons.Add("システムログ記録の自動起動");
    }

    /// <summary>ショートカットが DesktopCTL.exe を指しているか（中身に名前があるかで見る。読むだけ）。</summary>
    private static bool PointsToDesktopCtl(string linkPath)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(linkPath);
            const string exe = "DesktopCTL.exe";
            return IndexOf(bytes, Encoding.Unicode.GetBytes(exe)) >= 0 || IndexOf(bytes, Encoding.ASCII.GetBytes(exe)) >= 0;
        }
        catch
        {
            return false;
        }
    }

    private static int IndexOf(byte[] data, byte[] pattern)
    {
        for (int i = 0; i <= data.Length - pattern.Length; i++)
        {
            int j = 0;
            while (j < pattern.Length && char.ToLowerInvariant((char)data[i + j]) == char.ToLowerInvariant((char)pattern[j]))
                j++;
            if (j == pattern.Length)
                return i;
        }
        return -1;
    }

    // ===== 共通 =====

    /// <summary>1つの手順を行い、「○／×＋名前：結果」を残す。失敗しても次の手順へ進む。</summary>
    private static bool Step(List<string> lines, string label, Func<string> action)
    {
        try
        {
            lines.Add($"○ {label}：{action()}");
            return true;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"InstallerCleanup: {label} に失敗", ex);
            lines.Add($"× {label}：戻せませんでした（{ex.Message}）");
            return false;
        }
    }

    private static string DefaultResultFile => Path.Combine(Path.GetTempPath(), "DesktopCTL_installer_result.txt");

    private static string? Arg(string[] args, int index) =>
        args.Length > index && !string.IsNullOrWhiteSpace(args[index]) ? args[index].Trim('"') : null;

    private static List<string> SplitDirs(string? value) =>
        (value ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => Path.TrimEndingDirectorySeparator(d.Trim('"')))
            .Where(d => d.Length > 0)
            .ToList();

    internal static void AttachLog(List<string> dirs)
    {
        // ログは対象のインストール先へ続けて書く。なければ一時フォルダーへ。
        foreach (var dir in dirs)
        {
            string logDir = Path.Combine(dir, "data", "logs");
            if (System.IO.Directory.Exists(logDir))
            {
                ExecutionLogger.Attach(Path.Combine(logDir, "current.log"));
                return;
            }
        }
        ExecutionLogger.Attach(Path.Combine(Path.GetTempPath(), "DesktopCTL_installer.log"));
    }

    private static void WriteResult(string path, List<string> lines)
    {
        try
        {
            File.WriteAllLines(path, lines, new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"InstallerCleanup: 結果ファイルを書けない path={path} error={ex.Message}");
        }
    }

    // ===== サインインしているアカウント（Windows のセッション） =====

    private static List<string> SignedInUserNames()
    {
        var names = new List<string>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out IntPtr buffer, out int count))
            throw new InvalidOperationException("サインインしているアカウントを確かめられません。");
        try
        {
            int size = Marshal.SizeOf<WtsSessionInfo>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WtsSessionInfo>(buffer + i * size);
                string? name = SessionUserName(info.SessionId);
                if (!string.IsNullOrEmpty(name) && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    names.Add(name);
            }
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
        return names;
    }

    private static List<int> SessionIdsOf(string userName)
    {
        var ids = new List<int>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out IntPtr buffer, out int count))
            throw new InvalidOperationException("サインインしているアカウントを確かめられません。");
        try
        {
            int size = Marshal.SizeOf<WtsSessionInfo>();
            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WtsSessionInfo>(buffer + i * size);
                if (string.Equals(SessionUserName(info.SessionId), userName, StringComparison.OrdinalIgnoreCase))
                    ids.Add(info.SessionId);
            }
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
        return ids;
    }

    private static string? SessionUserName(int sessionId)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, 5 /* WTSUserName */, out IntPtr buffer, out _))
            return null;
        try
        {
            string? name = Marshal.PtrToStringUni(buffer);
            return string.IsNullOrEmpty(name) ? null : name;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsSessionInfo
    {
        public int SessionId;
        public IntPtr WinStationName;
        public int State;
    }

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    private static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessionInfo, out int count);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSLogoffSession(IntPtr server, int sessionId, bool wait);
}
