using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 利用者のアカウントの共有フォルダー（2026-12-20利用者合意）。
/// ・固定したとき、C ドライブ直下に「{利用者のアカウント名}_共有」を作り、同じ名前で共有する。
///   上のフォルダーは全員が読み書きでき（権限は「変更」。フルコントロールにすると閲覧用のフォルダーごと消せてしまうため）、
///   中の「設定（閲覧用）」は管理者だけが書け、ほかは見るだけにする。持ち主は管理者（Administrators）。
/// ・外からは共有用のアカウント（既定は PC／0000。管理者のアカウントの画面で変えられる）でつなぐ。
///   このアカウントはこのパソコンへはサインインできない（サインイン画面に出さず、直接・リモートのサインインを拒否）。
/// ・通信の許可は「ファイルとプリンターの共有」をプライベートのネットワークで有効にし、相手を同じネットワークの範囲に絞る。
/// ・スリープとネットワークの種類はパソコン全体の設定なので変えず、確かめて知らせるだけにする。
/// ・管理者の設定の保存のたびに、閲覧用のフォルダーへ管理者の設定と画面の記録の写しを置く。
/// ・固定を解除しても、データが入っているので共有・フォルダー・共有用のアカウントは残す。
/// 管理者の権限で動く保存（AdminPolicy.Save）から呼ぶ。例外は投げない。
/// </summary>
internal static class SharedFolderFixer
{
    public const string DefaultAccountName = "PC";
    public const string DefaultPassword = "0000";
    public const string ViewFolderName = "設定（閲覧用）";
    private const string KeptAfterRelease = "固定を解除しても、共有フォルダーはデータが入っているため残しています。";
    public const string ChangeArgument = "--shared-account";

    /// <summary>DesktopCTL が作った共有用のアカウントの目印（アカウントの説明に書く）。</summary>
    private const string AccountMark = "DesktopCTL の共有用（このパソコンへはサインインできません）";

    private const string HiddenAccountsKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList";

    public static string ShareName(string account) => account + "_共有";

    public static string FolderPath(string account) =>
        Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", ShareName(account));

    public static string AccountNameOf(AdminPolicy? policy) =>
        string.IsNullOrWhiteSpace(policy?.SharedAccountName) ? DefaultAccountName : policy!.SharedAccountName!.Trim();

    public static string PasswordOf(AdminPolicy? policy) =>
        string.IsNullOrEmpty(policy?.SharedAccountPassword) ? DefaultPassword : policy!.SharedAccountPassword!;

    /// <summary>policy の内容に合わせて共有をそろえ、結果（policy.json に残すもの）を返す。</summary>
    public static AdminPolicy.SharedFolderState Reconcile(AdminPolicy policy, AdminPolicy.SharedFolderState? previous)
    {
        var state = previous ?? new AdminPolicy.SharedFolderState();
        state.Messages = new List<string>();
        try
        {
            string? account = policy.ManagedAccount;
            bool needed = policy.StartupFixed && !string.IsNullOrWhiteSpace(account) &&
                          !AccountRole.IsAdministratorMember(account!);
            string name = AccountNameOf(policy);
            string password = PasswordOf(policy);

            // 共有用のアカウントは、共有が要るとき、または作ったものの名前・パスワードを変えるときにそろえる。
            bool accountChanged = state.AccountCreated &&
                                  (!string.Equals(state.AccountName, name, StringComparison.OrdinalIgnoreCase) ||
                                   state.Password != password);
            if (needed || accountChanged)
                EnsureShareAccount(policy, name, password, state);
            else if (!state.AccountCreated)
                state.Messages.Add("共有用のアカウントは、固定したときに作ります。");

            if (needed && state.AccountReady)
            {
                var entry = state.Folders.FirstOrDefault(f => string.Equals(f.Account, account, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                {
                    entry = new AdminPolicy.SharedFolderEntry { Account = account!, CreatedAt = DateTime.Now };
                    state.Folders.Add(entry);
                }
                entry.Path = FolderPath(account!);
                entry.ShareName = ShareName(account!);
                entry.Ready = EnsureFolder(entry.Path, state) && EnsureShare(entry.ShareName, entry.Path, state);
                if (entry.Ready)
                {
                    state.Messages.Add($"共有フォルダー：{entry.Path}（外からは \\\\{Environment.MachineName}\\{entry.ShareName}）");
                    EnsureDesktopShortcut(account!, entry.Path, entry.ShareName, state);
                }
                EnsureFirewallAndCheck(state);
            }
            else if (!needed && state.Folders.Count > 0)
            {
                state.Messages.Add(KeptAfterRelease);
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SharedFolder: 共有をそろえる途中で失敗", ex);
            state.Messages.Add("共有をそろえる途中で問題が起きました：" + ex.Message);
        }
        state.WrittenAt = DateTime.Now;
        ExecutionLogger.Info($"SharedFolder: 結果 account={state.AccountName} ready={state.AccountReady} " +
                             $"folders=[{string.Join(", ", state.Folders.Select(f => $"{f.Account}:{f.Ready}"))}] " +
                             $"messages=[{string.Join(" / ", state.Messages)}]");
        return state;
    }

    /// <summary>
    /// 固定する前に、共有フォルダー・デスクトップの入口・エクスプローラーの左の一覧を用意する（2027-01-01利用者。画面の記録に、共有に
    /// 入れたファイルや共有の窓を含められるようにするため）。「管理者指定起動」のあとに、管理者の権限で呼ぶ。何度呼んでもよい。
    /// ほかのパソコンからつなぐための共有と、共有用のアカウントは、ここでは作らない（固定したときに作る。準備の途中で外から見えないように）。
    /// 戻り値は、用意できなかった理由。用意できたか、用意しなくてよいときは null。
    /// </summary>
    public static string? Prepare(string account)
    {
        var active = AdminPolicy.LoadActive();
        if (active?.StartupFixed == true || AdminPolicy.WhyBlocked(account, active) != null || AccountRole.IsAdministratorMember(account))
        {
            ExecutionLogger.Info($"SharedFolder: 固定の前の用意はしない account={account} 固定中={active?.StartupFixed}");
            return null;
        }
        string path = FolderPath(account), name = ShareName(account);
        var state = new AdminPolicy.SharedFolderState { Messages = new List<string>() };
        // すでにそろっていれば、権限も入口も触らない（利用者が入口を消していることもある）。
        if (!Directory.Exists(Path.Combine(path, ViewFolderName)))
        {
            if (!EnsureFolder(path, state)) return string.Join("\n", state.Messages);
            EnsureDesktopShortcut(account, path, name, state);
        }
        ExplorerEntryFixer.ShowOnly(TaskbarLayoutFixer.ResolveSid(account), name, path);
        ExecutionLogger.Info($"SharedFolder: 固定の前に用意した account={account} path={path} [{string.Join(" / ", state.Messages)}]");
        return null;
    }

    /// <summary>
    /// 管理者の設定（保存後の policy.json）と画面の記録の写しを、起動アカウントの閲覧用のフォルダーへ置く。
    /// 保存（AdminPolicy.Save）の最後に呼ぶ。失敗しても保存は止めない。
    /// </summary>
    public static void WriteCopies(AdminPolicy policy, string policyPath)
    {
        try
        {
            var entry = policy.SharedFolder?.Folders.FirstOrDefault(f =>
                f.Ready && string.Equals(f.Account, policy.ManagedAccount, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
                return;
            string viewDir = Path.Combine(entry.Path, ViewFolderName);
            if (!Directory.Exists(viewDir))
                return;
            // 写しはだれでも読めるため、共有用のパスワードは入れない（2026-12-26利用者合意）。
            File.WriteAllText(Path.Combine(viewDir, "管理者の設定.json"), WithoutPasswords(File.ReadAllText(policyPath)));
            // 画面の記録はアプリのフォルダーの data にある（admin と同じ親。インストーラーの一時フォルダーから動くときも同じ）。
            string appDir = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AdminPolicy.Directory)) ?? AppPaths.ApplicationDirectory;
            string snapshot = AccountStore.ReadPath(policy.ManagedAccount!, AccountStore.RecordFile, Path.Combine(appDir, "data"));
            if (File.Exists(snapshot))
                File.Copy(snapshot, Path.Combine(viewDir, "画面の記録.json"), overwrite: true);
            ExecutionLogger.Info($"SharedFolder: 閲覧用の写しを置いた dir={viewDir} snapshot={File.Exists(snapshot)}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"SharedFolder: 閲覧用の写しを置けない error={ex.Message}");
        }
    }

    /// <summary>プロファイルを初期化したとき、前の設定の写しを消す。次に保存したときに作りなおす。</summary>
    public static void RemoveCopies(string account)
    {
        foreach (string name in new[] { "管理者の設定.json", "画面の記録.json" })
            try
            {
                string path = Path.Combine(FolderPath(account), ViewFolderName, name);
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex) { ExecutionLogger.Warn($"SharedFolder: 閲覧用の写しを消せない name={name} error={ex.Message}"); }
    }

    /// <summary>管理者の設定の写しから、共有用のパスワードを除く。</summary>
    internal static string WithoutPasswords(string policyJson)
    {
        var root = JsonNode.Parse(policyJson)?.AsObject() ?? throw new InvalidOperationException("管理者の設定の形が違う");
        RemovePassword(root, nameof(AdminPolicy.SharedAccountPassword));
        foreach (var pair in root)
            if (pair.Key.Equals(nameof(AdminPolicy.SharedFolder), StringComparison.OrdinalIgnoreCase) && pair.Value is JsonObject shared)
                RemovePassword(shared, nameof(AdminPolicy.SharedFolderState.Password));
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        static void RemovePassword(JsonObject target, string name)
        {
            foreach (string key in target.Select(p => p.Key).Where(k => k.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList())
                target.Remove(key);
        }
    }

    /// <summary>作ってある共有フォルダー（アカウントごと）。</summary>
    public static List<AdminPolicy.SharedFolderEntry> ReadyFolders(AdminPolicy? policy) =>
        policy?.SharedFolder?.Folders.Where(f => f.Ready).ToList() ?? new();

    /// <summary>画面に出す説明（固定の結果・管理者のアカウントの画面）。見出しが別にある画面では heading を false にする。
    /// account を渡すと、そのアカウントの分だけを出す（ほかのアカウントのフォルダーや結果は出さない）。</summary>
    public static string Describe(AdminPolicy? policy, bool heading = true, string? account = null)
    {
        bool IsViewed(string? name) => account == null || string.Equals(name, account, StringComparison.OrdinalIgnoreCase);

        // 解除したあとは、残していることだけでなく、使えることとつなぐ先も出す（2026-12-26 利用者の指摘）。
        string Show(string message)
        {
            var folder = policy!.SharedFolder!.Folders.FirstOrDefault(f => f.Ready && IsViewed(f.Account));
            return message == KeptAfterRelease && policy.SharedFolder.AccountReady && folder != null
                ? $"固定を解除したあとも、共有は使えます（外からは \\\\{Environment.MachineName}\\{folder.ShareName}）。中のデータを守るため残しています。"
                : message;
        }

        var state = policy?.SharedFolder;
        var lines = new List<string>();
        if (heading)
            lines.Add("共有：");
        if (state == null)
        {
            lines.Add("・ほかのパソコンからは、まだつなげません（固定したときに使えるようになります）。");
        }
        else
        {
            lines.Add(state.AccountReady
                ? $"・共有用のアカウント{(account == null ? string.Empty : "（このパソコンで共通）")}：{state.AccountName}　パスワード：{state.Password}"
                : $"・共有用のアカウント：{AccountNameOf(policy)}（まだ使える状態ではありません）");
            // 結果の文は、最後に固定・解除したアカウントの分。
            if (IsViewed(policy!.ManagedAccount))
                lines.AddRange(state.Messages.Select(m => "・" + Show(m)));
        }
        return string.Join("\n", lines);
    }

    // ===== 共有用のアカウント =====

    private static void EnsureShareAccount(AdminPolicy policy, string name, string password, AdminPolicy.SharedFolderState state)
    {
        state.AccountReady = false;
        string? problem = CheckAccountName(name, policy);
        if (problem != null)
        {
            state.Messages.Add(problem);
            return;
        }

        string? oldName = state.AccountCreated && !string.Equals(state.AccountName, name, StringComparison.OrdinalIgnoreCase)
            ? state.AccountName
            : null;
        bool setPassword = !state.AccountCreated || state.Password != password ||
                           !string.Equals(state.AccountName, name, StringComparison.OrdinalIgnoreCase);
        var result = RunPowerShell(AccountScript, new Dictionary<string, string>
        {
            ["DCTL_NAME"] = name,
            ["DCTL_OLD"] = oldName ?? string.Empty,
            ["DCTL_MARK"] = AccountMark,
            ["DCTL_PW"] = password,
            ["DCTL_SETPW"] = setPassword ? "1" : "0"
        });
        if (result.Values.ContainsKey("NOTOURS"))
        {
            state.Messages.Add($"「{name}」という名前のアカウントがすでにあり、DesktopCTL が作ったものではないため、共有用には使いません。" +
                               "管理者のアカウントの画面で、共有用のアカウントの名前を変えてください。");
            return;
        }
        if (!result.Values.ContainsKey("OK"))
        {
            state.Messages.Add("共有用のアカウントを用意できませんでした：" +
                               (result.Values.TryGetValue("ERR", out var err) ? err : result.Error));
            return;
        }
        if (AccountRole.IsAdministratorMember(name))
        {
            state.Messages.Add($"共有用のアカウント {name} が管理者のグループに入っているため、使いません（管理者のグループから外してください）。");
            return;
        }

        if (oldName != null && result.Values.ContainsKey("RENAMED"))
            SetHidden(oldName, false);
        SetHidden(name, true);
        string? denyProblem = DenySignIn(name);
        if (denyProblem != null)
        {
            // サインインを止められないまま使うと、誰でもこのアカウントでサインインできてしまうため使わない。
            state.Messages.Add("共有用のアカウントのサインインを止められなかったため、使いません：" + denyProblem);
            return;
        }

        state.AccountCreated = true;
        state.AccountName = name;
        state.Password = password;
        state.AccountReady = true;
        if (result.Values.ContainsKey("CREATED"))
            state.Messages.Add($"共有用のアカウント {name} を作りました（このパソコンへはサインインできません）。");
        else if (result.Values.ContainsKey("RENAMED"))
            state.Messages.Add($"共有用のアカウントの名前を {oldName} から {name} に変えました。つなぐ側のパソコンで、入れ直してもらってください。");
        else if (result.Values.ContainsKey("PASSWORD"))
            state.Messages.Add("共有用のアカウントのパスワードを変えました。つなぐ側のパソコンで、入れ直してもらってください。");
    }

    // ===== デスクトップのショートカット =====

    /// <summary>
    /// 利用者のアカウントのデスクトップに、共有フォルダーへのショートカットを置く（2026-12-20利用者合意）。
    /// デスクトップに共有フォルダーを指すショートカットが1つでもあれば（名前を変えられていても）作らない。
    /// 解除・アンインストールでは消さない（共有フォルダーと同じく残す）。失敗しても固定は止めない。
    /// </summary>
    private static void EnsureDesktopShortcut(string account, string folderPath, string shareName, AdminPolicy.SharedFolderState state)
    {
        try
        {
            string sid = TaskbarLayoutFixer.ResolveSid(account);
            string? profilePath = TaskbarLayoutFixer.ReadProfilePath(sid);
            if (profilePath == null)
            {
                ExecutionLogger.Warn($"SharedFolder: 利用者のフォルダーがないためショートカットを置かない account={account}");
                state.Messages.Add("デスクトップのショートカット：利用者のアカウントがまだ一度もサインインしていないため、置いていません。");
                return;
            }
            string desktop = DesktopPath(sid, profilePath);
            if (!Directory.Exists(desktop))
                Directory.CreateDirectory(desktop);

            string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
            foreach (var link in Directory.EnumerateFiles(desktop, "*.lnk"))
            {
                string? linked = ReadShortcutTarget(link);
                if (linked != null &&
                    string.Equals(Path.TrimEndingDirectorySeparator(linked), target, StringComparison.OrdinalIgnoreCase))
                {
                    ExecutionLogger.Info($"SharedFolder: デスクトップにショートカットがあるため作らない link={link}");
                    return;
                }
            }

            string path = Path.Combine(desktop, shareName + ".lnk");
            for (int i = 2; File.Exists(path); i++)
                path = Path.Combine(desktop, $"{shareName} ({i}).lnk");
            // 絵は指定しない（フォルダーを指すショートカットは、Windows が通常のフォルダーの絵で出す）。
            var shellType = Type.GetTypeFromProgID("WScript.Shell")
                ?? throw new InvalidOperationException("ショートカットを作る部品を使えません。");
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(path);
            shortcut.TargetPath = folderPath;
            shortcut.Description = shareName;
            shortcut.Save();
            ExecutionLogger.Info($"SharedFolder: デスクトップにショートカットを置いた link={path}");
            state.Messages.Add($"デスクトップに「{Path.GetFileNameWithoutExtension(path)}」のショートカットを置きました。");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"SharedFolder: デスクトップのショートカットを置けない account={account} error={ex.Message}");
            state.Messages.Add("デスクトップのショートカットを置けませんでした：" + ex.Message);
        }
    }

    /// <summary>利用者のアカウントのデスクトップの場所（OneDrive などへ移されていればその場所）。</summary>
    private static string DesktopPath(string sid, string profilePath)
    {
        string fallback = Path.Combine(profilePath, "Desktop");
        string? raw = null;
        try
        {
            TaskbarLayoutFixer.WithUserHive(sid, profilePath, root =>
            {
                using var key = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
                raw = key?.GetValue("Desktop", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            });
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"SharedFolder: デスクトップの場所を読めない error={ex.Message}");
        }
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        // 「%USERPROFILE%」などは管理者の値ではなく、利用者のフォルダーで置き換える。
        string path = TaskbarLayoutFixer.ExpandForAccount(raw!, profilePath);
        path = Environment.ExpandEnvironmentVariables(path);
        return Path.IsPathRooted(path) && !path.Contains('%') ? path : fallback;
    }

    private static string? ReadShortcutTarget(string linkPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                return null;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(linkPath);
            string? target = shortcut.TargetPath as string;
            return string.IsNullOrWhiteSpace(target) ? null : Path.GetFullPath(target);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>名前として使えないときは理由を返す。</summary>
    internal static string? CheckAccountName(string name, AdminPolicy? policy)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "共有用のアカウントの名前が空です。";
        // 文字数は文字で数える（Windows のアカウント名は20文字まで）。
        if (name.EnumerateRunes().Count() > 20)
            return "共有用のアカウントの名前は20文字までです。";
        if (Regex.IsMatch(name, @"[""/\\\[\]:;|=,+*?<>@]", RegexOptions.None) || name.Trim('.', ' ').Length == 0)
            return "共有用のアカウントの名前に使えない文字が入っています（\" / \\ [ ] : ; | = , + * ? < > @ は使えません）。";
        if (string.Equals(name, Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            return $"共有用のアカウントの名前が、このパソコンの名前（{Environment.MachineName}）と同じです。つながらない原因になるため、別の名前にしてください。";
        if (string.Equals(name, policy?.ManagedAccount, StringComparison.OrdinalIgnoreCase) ||
            (!string.Equals(name, AccountNameOf(policy), StringComparison.OrdinalIgnoreCase) &&
             AccountRole.ListSignInAccounts().Any(a => string.Equals(name, a.Name, StringComparison.OrdinalIgnoreCase))))
            return $"共有用のアカウントの名前が、利用者のアカウント（{name}）と同じです。別の名前にしてください。";
        if (AccountRole.IsAdministratorMember(name))
            return $"{name} は管理者のアカウントのため、共有用には使えません。別の名前にしてください。";
        return null;
    }

    private const string AccountScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        $name = $env:DCTL_NAME; $old = $env:DCTL_OLD; $mark = $env:DCTL_MARK
        try {
            $u = Get-LocalUser -Name $name -ErrorAction SilentlyContinue
            if (-not $u -and $old) {
                $o = Get-LocalUser -Name $old -ErrorAction SilentlyContinue
                if ($o -and $o.Description -eq $mark) {
                    Rename-LocalUser -Name $old -NewName $name
                    $u = Get-LocalUser -Name $name
                    'RENAMED=1'
                }
            }
            if ($u) {
                if ($u.Description -ne $mark) { 'NOTOURS=1'; exit 0 }
                if (-not $u.Enabled) { Enable-LocalUser -Name $name; 'ENABLED=1' }
            } else {
                $pw = ConvertTo-SecureString $env:DCTL_PW -AsPlainText -Force
                New-LocalUser -Name $name -Password $pw -Description $mark -PasswordNeverExpires -UserMayNotChangePassword -AccountNeverExpires | Out-Null
                'CREATED=1'
            }
            if ($env:DCTL_SETPW -eq '1') {
                $pw = ConvertTo-SecureString $env:DCTL_PW -AsPlainText -Force
                Set-LocalUser -Name $name -Password $pw -PasswordNeverExpires $true
                'PASSWORD=1'
            }
            try { Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $name; 'USERS=1' }
            catch [Microsoft.PowerShell.Commands.MemberExistsException] { }
            'OK=1'
        } catch {
            'ERR=' + $_.Exception.Message
            exit 1
        }
        """;

    /// <summary>サインイン画面に出さない（値0）。戻すときは値を消す。</summary>
    private static void SetHidden(string name, bool hidden)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            if (hidden)
            {
                using var key = baseKey.CreateSubKey(HiddenAccountsKey);
                key.SetValue(name, 0, RegistryValueKind.DWord);
            }
            else
            {
                using var key = baseKey.OpenSubKey(HiddenAccountsKey, writable: true);
                key?.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"SharedFolder: サインイン画面の表示を変えられない account={name} hidden={hidden} error={ex.Message}");
        }
    }

    /// <summary>このパソコンへの直接・リモートのサインインを拒否する（ネットワーク越しの接続だけに使う）。失敗なら理由を返す。</summary>
    private static string? DenySignIn(string name)
    {
        try
        {
            var sid = (SecurityIdentifier)new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier));
            byte[] sidBytes = new byte[sid.BinaryLength];
            sid.GetBinaryForm(sidBytes, 0);

            var attributes = new LsaObjectAttributes { Length = Marshal.SizeOf<LsaObjectAttributes>() };
            uint status = LsaOpenPolicy(IntPtr.Zero, ref attributes, PolicyCreateAccount | PolicyLookupNames, out IntPtr handle);
            if (status != 0)
                return $"Windows の設定を開けない（{LsaNtStatusToWinError(status)}）";
            try
            {
                foreach (string right in new[] { "SeDenyInteractiveLogonRight", "SeDenyRemoteInteractiveLogonRight" })
                {
                    IntPtr buffer = Marshal.StringToHGlobalUni(right);
                    try
                    {
                        var rights = new[]
                        {
                            new LsaUnicodeString
                            {
                                Length = (ushort)(right.Length * 2),
                                MaximumLength = (ushort)(right.Length * 2 + 2),
                                Buffer = buffer
                            }
                        };
                        status = LsaAddAccountRights(handle, sidBytes, rights, 1);
                        if (status != 0)
                            return $"{right} を書けない（{LsaNtStatusToWinError(status)}）";
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
            }
            finally
            {
                LsaClose(handle);
            }
            ExecutionLogger.Info($"SharedFolder: サインインを拒否 account={name} sid={sid.Value}");
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    // ===== フォルダーと共有 =====

    private static bool EnsureFolder(string path, AdminPolicy.SharedFolderState state)
    {
        try
        {
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

            // 上のフォルダー：持ち主は管理者。全員（Users。共有用のアカウントも含む）が読み書きできる「変更」。
            var top = Directory.CreateDirectory(path);
            var topSecurity = new DirectorySecurity();
            topSecurity.SetOwner(admins);
            topSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            topSecurity.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            topSecurity.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            topSecurity.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Modify, inherit, PropagationFlags.None, AccessControlType.Allow));
            top.SetAccessControl(topSecurity);

            // 閲覧用のフォルダー：上の権限を受け継がず、管理者だけが書け、ほかは見るだけ。
            var view = Directory.CreateDirectory(Path.Combine(path, ViewFolderName));
            var viewSecurity = new DirectorySecurity();
            viewSecurity.SetOwner(admins);
            viewSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            viewSecurity.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            viewSecurity.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            viewSecurity.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            view.SetAccessControl(viewSecurity);
            ExecutionLogger.Info($"SharedFolder: フォルダーの権限をそろえた path={path}");
            return true;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"SharedFolder: フォルダーを用意できない path={path}", ex);
            state.Messages.Add($"共有フォルダー {path} を用意できませんでした：{ex.Message}");
            return false;
        }
    }

    private static bool EnsureShare(string shareName, string path, AdminPolicy.SharedFolderState state)
    {
        var result = RunPowerShell(ShareScript, new Dictionary<string, string>
        {
            ["DCTL_SHARE"] = shareName,
            ["DCTL_PATH"] = path
        });
        if (result.Values.TryGetValue("OTHERPATH", out var other))
        {
            state.Messages.Add($"「{shareName}」という共有が別の場所（{other}）にすでにあるため、共有できませんでした。");
            return false;
        }
        if (!result.Values.ContainsKey("OK"))
        {
            state.Messages.Add($"「{shareName}」を共有できませんでした：" +
                               (result.Values.TryGetValue("ERR", out var err) ? err : result.Error));
            return false;
        }
        return true;
    }

    // 共有の権限は全員に許し、実際の読み書きはフォルダーの権限で決める（厳しいほうが効く）。
    // Everyone の名前は Windows の言語で変わりうるため、SID から引く。
    private const string ShareScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        try {
            $s = Get-SmbShare -Name $env:DCTL_SHARE -ErrorAction SilentlyContinue
            if ($s) {
                if ($s.Path.TrimEnd('\') -ne $env:DCTL_PATH.TrimEnd('\')) { 'OTHERPATH=' + $s.Path; exit 0 }
                'EXISTS=1'
            } else {
                $everyone = (New-Object System.Security.Principal.SecurityIdentifier 'S-1-1-0').Translate([System.Security.Principal.NTAccount]).Value
                New-SmbShare -Name $env:DCTL_SHARE -Path $env:DCTL_PATH -FullAccess $everyone -Description 'DesktopCTL' | Out-Null
                'CREATED=1'
            }
            'OK=1'
        } catch {
            'ERR=' + $_.Exception.Message
            exit 1
        }
        """;

    /// <summary>
    /// 通信の許可（ファイルとプリンターの共有。プライベートを含むものだけ）を有効にして相手を同じネットワークの範囲に絞り、
    /// ネットワークの種類とスリープを確かめる。スリープとネットワークの種類は変えずに知らせるだけ。
    /// </summary>
    private static void EnsureFirewallAndCheck(AdminPolicy.SharedFolderState state)
    {
        var result = RunPowerShell(FirewallScript, new Dictionary<string, string>());
        if (result.Values.ContainsKey("FWERR"))
            state.Messages.Add("通信の許可（ファイルとプリンターの共有）を設定できませんでした：" + result.Values["FWERR"]);
        else
            state.FirewallApplied = true;

        if (result.Values.TryGetValue("NET", out var nets))
        {
            var publicNets = nets.Split('\u001f', StringSplitOptions.RemoveEmptyEntries)
                                 .Where(n => n.StartsWith("Public|", StringComparison.OrdinalIgnoreCase))
                                 .Select(n => n[7..])
                                 .ToList();
            if (publicNets.Count > 0)
                state.Messages.Add($"ネットワーク（{string.Join("、", publicNets)}）の種類が「パブリック」のため、外からつながりません。" +
                                   "Windows の設定で「プライベート」に変えてください。");
        }
        if (result.Values.TryGetValue("SLEEPAC", out var sleep) && int.TryParse(sleep, out int seconds) && seconds > 0)
            state.Messages.Add($"電源につないだときに {seconds / 60} 分でスリープする設定です。スリープ中は外からつながらないため、" +
                               "共有に使うときは「なし」にしてください。");
    }

    // 「ファイルとプリンターの共有」の受信の規則（グループは言語によらない名前で指定する）。
    // 複数の値は区切り文字（\x1f）でつなぎ、1行で返す。
    private const string FirewallScript = """
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        try {
            $rules = @(Get-NetFirewallRule -Group '@FirewallAPI.dll,-28502' -Direction Inbound -ErrorAction Stop |
                Where-Object { ([int]$_.Profile -eq 0) -or (([int]$_.Profile -band 2) -ne 0) })
            foreach ($r in $rules) {
                if ("$($r.Enabled)" -ne 'True') { Enable-NetFirewallRule -Name $r.Name -ErrorAction Stop }
                $af = $r | Get-NetFirewallAddressFilter
                if ((@($af.RemoteAddress) -join ',') -ne 'LocalSubnet') { Set-NetFirewallRule -Name $r.Name -RemoteAddress LocalSubnet -ErrorAction Stop }
            }
            'FWCOUNT=' + $rules.Count
        } catch {
            'FWERR=' + $_.Exception.Message
        }
        try {
            $nets = @(Get-NetConnectionProfile -ErrorAction Stop | ForEach-Object { "$($_.NetworkCategory)|$($_.Name)" })
            'NET=' + ($nets -join [char]0x1f)
        } catch { }
        try {
            $o = (powercfg /q SCHEME_CURRENT SUB_SLEEP STANDBYIDLE) -join "`n"
            $h = [regex]::Matches($o, '0x[0-9a-fA-F]+')
            if ($h.Count -ge 2) { 'SLEEPAC=' + [Convert]::ToInt32($h[$h.Count - 2].Value, 16) }
        } catch { }
        """;

    // ===== 管理者のアカウントの画面から：共有用のアカウントを変える =====

    /// <summary>
    /// 入口。args: [exe, --shared-account, 結果ファイル, 名前, パスワード]。管理者の権限で呼ばれる。
    /// 管理者の設定に名前とパスワードを書き、保存（共有のそろえ直しを含む）する。終了コード：0＝変えた、1＝変えられない。
    /// </summary>
    public static int RunChange(string[] args)
    {
        string resultFile = args.Length > 2 ? args[2].Trim('"') : Path.Combine(Path.GetTempPath(), "DesktopCTL_shared.txt");
        string name = args.Length > 3 ? args[3].Trim('"').Trim() : string.Empty;
        string password = args.Length > 4 ? args[4].Trim('"') : string.Empty;
        string logDir = Path.Combine(AppPaths.ApplicationDirectory, "data", "logs");
        ExecutionLogger.Attach(Directory.Exists(logDir)
            ? Path.Combine(logDir, "current.log")
            : Path.Combine(Path.GetTempPath(), "DesktopCTL_installer.log"));
        ExecutionLogger.Info($"=== 共有用のアカウントの変更 name={name} ===");

        var lines = new List<string>();
        int code = 1;
        try
        {
            var policy = AdminPolicy.Load();
            string? problem = !AccountRole.IsElevated()
                ? "管理者の権限で動いていないため、何も変えていません。"
                : policy == null
                    ? "まだ管理者の設定がありません。利用者のアカウントで一度固定してから変えてください。"
                    : string.IsNullOrEmpty(password)
                        ? "パスワードが空です。"
                        : CheckAccountName(name, policy);
            if (problem != null)
            {
                lines.Add(problem);
            }
            else
            {
                policy!.SharedAccountName = name;
                policy.SharedAccountPassword = password;
                policy.Save();
                var saved = AdminPolicy.Load();
                lines.Add(Describe(saved));
                code = saved?.SharedFolder?.AccountReady == true ||
                       saved?.SharedFolder?.AccountCreated != true ? 0 : 1;
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SharedFolder: 共有用のアカウントを変えられない", ex);
            lines.Add("共有用の名前とパスワードを変える途中で問題が起きました：" + ex.Message);
        }
        try { File.WriteAllLines(resultFile, lines, new UTF8Encoding(true)); }
        catch (Exception ex) { ExecutionLogger.Warn($"SharedFolder: 結果ファイルを書けない error={ex.Message}"); }
        ExecutionLogger.Info($"SharedFolder: 変更の結果 exit={code} [{string.Join(" / ", lines).Replace("\n", " / ")}]");
        return code;
    }

    // ===== PowerShell =====

    private sealed record ScriptResult(Dictionary<string, string> Values, string Error);

    /// <summary>
    /// 台本を Windows PowerShell で動かし、「名前=値」の行を受け取る。台本は -EncodedCommand で渡し、
    /// 名前やパスワードは環境変数で渡す（引数に出さず、日本語も崩さないため）。
    /// </summary>
    private static ScriptResult RunPowerShell(string script, Dictionary<string, string> environment)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                                        "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
                psi.ArgumentList.Add(arg);
            foreach (var pair in environment)
                psi.Environment[pair.Key] = pair.Value;

            using var process = Process.Start(psi);
            if (process == null)
                return new ScriptResult(values, "PowerShell を起動できない");
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(120000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new ScriptResult(values, "時間内に終わらなかった");
            }
            string stdout = stdoutTask.GetAwaiter().GetResult();
            string stderr = stderrTask.GetAwaiter().GetResult();
            foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = line.IndexOf('=');
                if (eq > 0)
                    values[line[..eq]] = line[(eq + 1)..];
            }
            ExecutionLogger.Info($"SharedFolder: PowerShell exit={process.ExitCode} out=[{stdout.Trim().Replace("\n", " / ").Replace('\u001f', ',')}]" +
                                 (string.IsNullOrWhiteSpace(stderr) ? string.Empty : $" err=[{stderr.Trim().Replace("\n", " / ")}]"));
            return new ScriptResult(values, string.IsNullOrWhiteSpace(stderr) ? $"終了コード {process.ExitCode}" : stderr.Trim());
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"SharedFolder: PowerShell を動かせない error={ex.Message}");
            return new ScriptResult(values, ex.Message);
        }
    }

    // ===== Windows の権利の設定（LSA） =====

    private const uint PolicyCreateAccount = 0x00000010;
    private const uint PolicyLookupNames = 0x00000800;

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [DllImport("advapi32.dll")]
    private static extern uint LsaOpenPolicy(IntPtr systemName, ref LsaObjectAttributes objectAttributes, uint desiredAccess, out IntPtr policyHandle);

    [DllImport("advapi32.dll")]
    private static extern uint LsaAddAccountRights(IntPtr policyHandle, byte[] accountSid, LsaUnicodeString[] userRights, uint countOfRights);

    [DllImport("advapi32.dll")]
    private static extern uint LsaClose(IntPtr policyHandle);

    [DllImport("advapi32.dll")]
    private static extern int LsaNtStatusToWinError(uint status);
}
