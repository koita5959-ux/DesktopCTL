using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 固定で Windows 側へ書いた設定の、あるべき値と今の値を並べて残す（2026-12-25利用者合意。docs/助言_あとから追える記録にする_v1.md 3章）。
/// 読むだけで、違っていても書きなおさない（原因が分かる前に直すと、手がかりが消えるため）。
/// ・アプリのログ：決まった時点で「照合:」の行を書く。一致も必ず書く（書かないと「合っていた」と「見ていない」を分けられない）
/// ・システムログ記録：記録役が見張り、変わった時刻に「設定」の行を書く
/// 読めないものは「読めない」と理由を書き、一致に数えない。自動サインインのパスワードの中身は、読んでも残さない。
/// </summary>
internal static class SettingsCheck
{
    private const string None = "(なし)";
    private const string RulePrefix = "DesktopCTL:";

    /// <summary>
    /// Expected＝あるべき値。Leftover＝解除のあとに残っていてはいけない、固定のときの値。
    /// どちらもなければ、比べずに今の値だけを残す（Note はその理由）。
    /// </summary>
    private sealed record Item(string Name, Func<string> Read, string? Expected = null, string? Leftover = null, string? Note = null);

    /// <summary>今の値が読めない理由（異常ではないもの）。</summary>
    private sealed class NotReadableException(string reason) : Exception(reason);

    /// <summary>あるべき値と今の値を、1項目1行でアプリのログへ書く。例外は投げない。</summary>
    public static void Log(string when, AdminPolicy? policy)
    {
        try
        {
            foreach (var button in TaskbarLayoutFixer.OwnButtons)
                LogOwnIcon(when, policy, button);
            if (policy == null)
            {
                ExecutionLogger.Info($"照合: 時点={when} 管理者の設定がないため比べない");
                return;
            }
            int same = 0, different = 0, unreadable = 0;
            foreach (var item in Items(policy, watching: false))
            {
                string head = $"照合: 時点={when} 項目={item.Name}";
                string now;
                try { now = item.Read(); }
                catch (Exception ex)
                {
                    unreadable++;
                    ExecutionLogger.Info($"{head} 読めない（{ex.Message}）");
                    continue;
                }
                bool? ok = item.Expected != null ? Same(now, item.Expected)
                    : item.Leftover != null ? !Same(now, item.Leftover)
                    : null;
                if (ok == null)
                {
                    ExecutionLogger.Info($"{head} 今={now} 比べない（{item.Note}）");
                    continue;
                }
                string text = $"{head} 期待={item.Expected ?? $"固定の値（{item.Leftover}）が残っていない"} 今={now} ";
                if (ok.Value)
                {
                    same++;
                    ExecutionLogger.Info(text + "一致");
                }
                else
                {
                    different++;
                    ExecutionLogger.Warn(text + "違う");
                }
            }
            ExecutionLogger.Info($"照合: 時点={when} まとめ 固定={policy.StartupFixed} アカウント={policy.ManagedAccount ?? None} 一致={same} 違う={different} 読めない={unreadable}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"照合: 時点={when} 比べられなかった", ex);
        }
    }

    /// <summary>
    /// タスクバーに残る「元の画面に戻す」「すべて閉じる」の絵があるか。割れるのは管理者の設定が消えたあと（新規インストール）なので、
    /// 設定がないときも、インストーラーで選んだアカウントについて見る。
    /// </summary>
    private static void LogOwnIcon(string when, AdminPolicy? policy, TaskbarLayoutFixer.OwnButton button)
    {
        string head = $"照合: 時点={when} 項目=「{button.Name}」の絵";
        try
        {
            string account = policy?.ManagedAccount is { Length: > 0 } managed ? managed
                : DesignatedAccount.Read() ?? AccountRole.CurrentAccountName;
            // 管理者のアカウントから権限なしで見たときも、ここは null になる。「ピン留めがない」と取り違えない。
            string profilePath = TaskbarLayoutFixer.ReadProfilePath(TaskbarLayoutFixer.ResolveSid(account))
                ?? throw new NotReadableException($"{account} のプロファイルがないか、見る権限がない");
            var icon = TaskbarLayoutFixer.ReadPinnedIcon(profilePath, button);
            if (icon == null)
                ExecutionLogger.Info($"{head} 比べない（ピン留めがない） アカウント={account}");
            else if (icon.Value.Exists)
                ExecutionLogger.Info($"{head} 期待=ある 今=ある 一致 path={icon.Value.Icon}");
            else
                ExecutionLogger.Warn($"{head} 期待=ある 今=ない 違う（白い書類の絵になる） path={icon.Value.Icon}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Info($"{head} 読めない（{ex.Message}）");
        }
    }

    /// <summary>今の値だけを読む（記録役の見張り用）。読めないものは、その理由を値の代わりに入れる。</summary>
    public static Dictionary<string, string> ReadNow(AdminPolicy? policy)
    {
        var result = new Dictionary<string, string>();
        foreach (var item in Items(policy ?? new AdminPolicy(), watching: true))
        {
            try { result[item.Name] = item.Read(); }
            catch (Exception ex) { result[item.Name] = $"読めない（{ex.Message}）"; }
        }
        return result;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<Item> Items(AdminPolicy policy, bool watching)
    {
        bool isFixed = policy.StartupFixed;
        string account = string.IsNullOrWhiteSpace(policy.ManagedAccount) ? AccountRole.CurrentAccountName : policy.ManagedAccount;

        // 固定中は「この値のはず」、解除のあとは「この値が残っていないはず」。
        Item Fixed(string name, string value, Func<string> read) =>
            isFixed ? new Item(name, read, Expected: value) : new Item(name, read, Leftover: value);
        // 解除しても戻さない決まりのもの。
        Item FixedOnly(string name, string value, Func<string> read) =>
            isFixed ? new Item(name, read, Expected: value) : new Item(name, read, Note: "解除では触れない");

        // ----- PC全体 -----
        const string winlogon = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
        yield return Fixed("自動サインイン", $"1/{account}/{Environment.MachineName}", () =>
            $"{Machine(winlogon, "AutoAdminLogon")}/{Machine(winlogon, "DefaultUserName")}/{Machine(winlogon, "DefaultDomainName")}");
        yield return new Item("自動サインインのパスワード欄", () => Machine(winlogon, "DefaultPassword") == None ? "ない" : "ある",
            Expected: isFixed ? "ある" : null, Note: "解除で消すが、そのあと利用者が設定しなおすことがある");
        yield return FixedOnly("高速スタートアップ", "0", () =>
            Machine(@"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled"));
        yield return Fixed("ユーザーの切り替えを隠す", "1", () =>
            Machine(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "HideFastUserSwitching"));
        if (!watching)
        {
            const string thisWindows = "このWindows/0秒";
            yield return isFixed
                ? new Item("起動するOSと待ち時間", ReadBoot, Expected: thisWindows)
                : new Item("起動するOSと待ち時間", ReadBoot, Note: "解除では固定する前の値に戻す");
        }
        yield return new Item("自動起動のショートカット", () => StartupRegistration.IsCommonRegistered ? "ある" : "ない",
            Expected: isFixed ? "ある" : "ない");

        // ----- 起動アカウント -----
        const string explorer = @"Software\Policies\Microsoft\Windows\Explorer";
        const string policies = @"Software\Microsoft\Windows\CurrentVersion\Policies\";
        const string current = @"Software\Microsoft\Windows\CurrentVersion\";
        // アカウントの識別子は、何度も引かないよう1回だけ求める。
        var sid = new Lazy<string>(() => policy.TaskbarLayout?.UserSid is { Length: > 0 } known ? known
            : new NTAccount(Environment.MachineName, account).Translate(typeof(SecurityIdentifier)).Value);
        string User(string subKey, string name)
        {
            using var root = OpenUser(sid.Value);
            using var key = root.OpenSubKey(subKey);
            return Text(key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
        }
        yield return Fixed("タスクバーの並びの指定", TaskbarLayoutFixer.LayoutPath, () => User(explorer, "StartLayoutFile"));
        yield return Fixed("タスクバーの並びの固定", "1", () => User(explorer, "LockedStartLayout"));
        yield return FixedOnly("タスクバーの並びのファイル", "ある", () => File.Exists(TaskbarLayoutFixer.LayoutPath) ? "ある" : "ない");
        yield return FixedOnly("検索ボックス", "0", () => User(current + "Search", "SearchboxTaskbarMode"));
        yield return FixedOnly("タスクビューのボタン", "0", () => User(current + @"Explorer\Advanced", "ShowTaskViewButton"));
        yield return Fixed("サインアウトを隠す", "1", () => User(policies + "Explorer", "NoLogoff"));
        yield return Fixed("ロックを隠す", "1", () => User(policies + "System", "DisableLockWorkstation"));
        yield return Fixed("パスワードの変更を隠す", "1", () => User(policies + "System", "DisableChangePassword"));
        yield return new Item("タスクバーのピン留め", () => ReadPins(sid.Value),
            Note: $"次のサインインで作り直すため、固定の直後は違っていてよい。指定した数={policy.TaskbarLayout?.Pins.Count ?? 0}");

        // ----- 仕事の範囲 -----（1秒おきの見張りでは見ない。休んでいるドライブを起こし続けるため）
        if (!watching)
            yield return new Item("フォルダーの守り", () =>
            {
                var (marks, written) = WorkRangeFixer.Count();
                return marks == 0 ? "ない" : marks == written ? "そろっている" : $"{marks}か所のうち{written}か所";
            }, Expected: policy.IsRangeActive && policy.HasPlaceRows ? "そろっている" : "ない");
        yield return new Item("サイト・ダウンロード・USBの制限", () => UserRangeFixer.State(sid.Value),
            Expected: policy.IsRangeActive && UserRangeFixer.Wanted(policy).Count > 0 ? "そろっている" : "ない");

        yield return new Item("「使わない」アプリの自動の動き", () => BackgroundAppFixer.State(sid.Value),
            Expected: BackgroundAppFixer.Wanted(policy).Count > 0 ? null : "ない", Note: "はじめから「なし」のものには印がない");

        yield return new Item("エクスプローラーの一覧の共有", () => ExplorerEntryFixer.State(sid.Value),
            Expected: ExplorerEntryFixer.Wanted(policy) != null ? "ある" : null, Note: "固定の前の準備で出していることがある");

        // ----- Windows の制限（AppLocker） -----
        var restriction = policy.Restriction;
        foreach (var (type, label) in new[] { ("Exe", "実行ファイル"), ("Appx", "ストアアプリ"), ("Msi", "インストーラー") })
        {
            string? mode = restriction?.Collections
                .FirstOrDefault(c => c.Key.Equals(type, StringComparison.OrdinalIgnoreCase)).Value;
            yield return new Item($"制限のモード（{label}）", () => Machine(RestrictionKey + type, "EnforcementMode") switch
            {
                "1" => "Enabled",
                "0" => "AuditOnly",
                None => "NotConfigured",
                var other => other
            }, Expected: string.IsNullOrEmpty(mode) ? null : mode, Note: "書いたときの記録がない");
        }
        int rules = (restriction?.Rules.Count ?? 0) + (restriction?.AdminRuleIds.Count ?? 0);
        yield return new Item("制限のルール", ReadRules, Expected: $"{rules}本");
        bool restricted = isFixed && restriction?.Status == AppLockerRestriction.StatusApplied;
        yield return new Item("制限のサービスの起動方法", () => Machine(@"SYSTEM\CurrentControlSet\Services\AppIDSvc", "Start") switch
        {
            "2" => "自動",
            "3" => "手動",
            "4" => "無効",
            var other => other
        }, Expected: restricted ? "自動" : null, Note: "解除では触れない");
        yield return new Item("制限のサービスの状態", () => ServiceState("AppIDSvc"),
            Expected: restricted ? "動作中" : null, Note: "解除では触れない");
    }

    // ===== 読む =====

    private const string RestrictionKey = @"SOFTWARE\Policies\Microsoft\Windows\SrpV2\";

    private static string Text(object? value) => value switch
    {
        null => None,
        byte[] bytes => $"{bytes.Length}バイト",
        _ => value.ToString() ?? None
    };

    private static string Machine(string subKey, string name)
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = root.OpenSubKey(subKey);
        return Text(key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames));
    }

    private static RegistryKey OpenUser(string sid) =>
        Registry.Users.OpenSubKey(sid) ?? throw new NotReadableException("起動アカウントがサインインしていない");

    /// <summary>DesktopCTL が書いたルールの本数（名前の先頭の目印で見分ける）。</summary>
    private static string ReadRules()
    {
        int count = 0;
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        foreach (var type in new[] { "Exe", "Appx", "Msi" })
        {
            using var collection = root.OpenSubKey(RestrictionKey + type);
            if (collection == null) continue;
            foreach (var id in collection.GetSubKeyNames())
            {
                using var rule = collection.OpenSubKey(id);
                if (rule?.GetValue("Value") is string xml && xml.Contains($"\"{RulePrefix}", StringComparison.Ordinal))
                    count++;
            }
        }
        return $"{count}本";
    }

    private static string ReadPins(string sid)
    {
        using var root = OpenUser(sid);
        using var taskband = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband");
        // 中身は読める形ではないため、変わったことが分かる短い印にする。
        string favorites = taskband?.GetValue("Favorites") is byte[] bytes
            ? $"{bytes.Length}バイト#{Convert.ToHexString(SHA256.HashData(bytes))[..8]}" : None;

        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var profile = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
        string links = "読めない";
        if (profile?.GetValue("ProfileImagePath") is string path)
        {
            string pinned = Path.Combine(path, @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            try
            {
                var names = Directory.EnumerateFiles(pinned, "*.lnk").Select(Path.GetFileNameWithoutExtension).Order().ToList();
                links = $"{names.Count}個[{string.Join(", ", names)}]";
            }
            catch (DirectoryNotFoundException) { links = "フォルダーなし"; }
            catch (UnauthorizedAccessException) { }
        }
        return $"記録={favorites} ショートカット={links}";
    }

    private static string ReadBoot()
    {
        if (!AccountRole.IsElevated())
            throw new NotReadableException("管理者の権限が要る");
        string manager = BootSignInFixer.RunBcdedit("/enum {bootmgr} /v");
        string? selected = BootSignInFixer.ReadValue(manager, "default");
        string? running = BootSignInFixer.ReadValue(BootSignInFixer.RunBcdedit("/enum {current} /v"), "identifier");
        string name = selected != null && selected.Equals(running, StringComparison.OrdinalIgnoreCase) ? "このWindows" : selected ?? None;
        return $"{name}/{BootSignInFixer.ReadValue(manager, "timeout") ?? "?"}秒";
    }

    private static string ServiceState(string name)
    {
        IntPtr manager = OpenSCManager(null, null, 0x0001 /* SC_MANAGER_CONNECT */);
        if (manager == IntPtr.Zero)
            throw new NotReadableException($"エラー {Marshal.GetLastWin32Error()}");
        try
        {
            IntPtr service = OpenService(manager, name, 0x0004 /* SERVICE_QUERY_STATUS */);
            if (service == IntPtr.Zero)
                throw new NotReadableException($"エラー {Marshal.GetLastWin32Error()}");
            try
            {
                if (!QueryServiceStatus(service, out var status))
                    throw new NotReadableException($"エラー {Marshal.GetLastWin32Error()}");
                return status.CurrentState switch
                {
                    1 => "停止",
                    2 => "開始の途中",
                    3 => "停止の途中",
                    4 => "動作中",
                    var other => $"状態{other}"
                };
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
