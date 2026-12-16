using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 起動の固定で、PCの電源を入れたら起動アカウントのデスクトップまで進める（2026-12-16利用者合意）。
/// 管理者の設定の保存（AdminPolicy.Save。管理者の権限で動く）のたびに、あるべき状態へ揃える。
/// ・固定中：起動アカウントのパスワードを空にし、Windows の自動サインインをそのアカウントにする。
///   起動するOSをこのWindowsに決め、ブート選択画面の待ち時間をなくす（Windows のブートマネージャー）。
/// ・解除：自動サインインと起動するOS・待ち時間を、固定する前の値へ戻す。パスワードは空のまま（戻せない）。
/// 固定する前の値は policy.json（BootSignIn）に残す。元の自動サインインのパスワード（DefaultPassword）は
/// 利用者も読める policy.json に書かないため保存せず、解除では消すだけにする。
/// </summary>
internal static class BootSignInFixer
{
    private const string WinlogonKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
    private const int DefaultBootTimeout = 30;

    /// <summary>
    /// policy の内容に合わせて揃え、結果（policy.json に残すもの）を返す。例外は投げない。
    /// previous は保存前の policy.json にあった結果（固定する前の値を引き継ぐために使う）。
    /// </summary>
    public static AdminPolicy.BootSignInState Reconcile(AdminPolicy policy, AdminPolicy.BootSignInState? previous)
    {
        var state = previous ?? new AdminPolicy.BootSignInState();
        state.Messages.Clear();
        string? account = policy.ManagedAccount;
        bool apply = policy.StartupFixed && !string.IsNullOrWhiteSpace(account);

        try { ReconcileSignIn(state, apply, account, policy.PasswordClearApprovedFor); }
        catch (Exception ex)
        {
            ExecutionLogger.Error("BootSignIn: 自動サインインの設定に失敗", ex);
            state.Messages.Add("自動サインイン：設定できませんでした（" + ex.Message + "）");
        }

        try { ReconcileBoot(state, apply); }
        catch (Exception ex)
        {
            ExecutionLogger.Error("BootSignIn: 起動するOSの設定に失敗", ex);
            state.Messages.Add("起動するOS：設定できませんでした（" + ex.Message + "）");
        }
        return state;
    }

    /// <summary>画面に出す一言。</summary>
    public static string Describe(AdminPolicy? policy)
    {
        var s = policy?.BootSignIn;
        return s == null || s.Messages.Count == 0 ? string.Empty : string.Join("\n", s.Messages);
    }

    // ===== 自動サインイン =====

    private static void ReconcileSignIn(AdminPolicy.BootSignInState state, bool apply, string? account, string? approved)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(WinlogonKey, writable: true)
            ?? throw new InvalidOperationException("Windows のサインインの設定を開けません。");

        if (!apply)
        {
            if (!state.SignInApplied)
                return;
            key.SetValue("AutoAdminLogon", state.OriginalAutoAdminLogon ?? "0", RegistryValueKind.String);
            RestoreOrDelete(key, "DefaultUserName", state.OriginalDefaultUserName);
            RestoreOrDelete(key, "DefaultDomainName", state.OriginalDefaultDomainName);
            key.DeleteValue("DefaultPassword", throwOnMissingValue: false);
            state.SignInApplied = false;
            state.SignInAccount = null;
            ExecutionLogger.Info(
                $"BootSignIn: 自動サインインを戻した AutoAdminLogon={state.OriginalAutoAdminLogon ?? "0"} " +
                $"DefaultUserName={state.OriginalDefaultUserName ?? "(なし)"}");
            state.Messages.Add("自動サインイン：固定する前の設定に戻しました（パスワードは空のままです）。");
            return;
        }

        if (!state.SignInApplied)
        {
            state.OriginalAutoAdminLogon = key.GetValue("AutoAdminLogon") as string;
            state.OriginalDefaultUserName = key.GetValue("DefaultUserName") as string;
            state.OriginalDefaultDomainName = key.GetValue("DefaultDomainName") as string;
            ExecutionLogger.Info(
                $"BootSignIn: 固定する前の自動サインイン AutoAdminLogon={state.OriginalAutoAdminLogon ?? "(なし)"} " +
                $"DefaultUserName={state.OriginalDefaultUserName ?? "(なし)"} " +
                $"DefaultDomainName={state.OriginalDefaultDomainName ?? "(なし)"}");
        }

        // パスワードを空にする（画面側で、パスワードがあるときは確認を取ってから保存している）。
        if (HasPassword(account!))
        {
            if (!string.Equals(approved, account, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{account} にはパスワードがあります。「起動の固定」で解除してから固定し直してください。");
            ClearPassword(account!);
            if (HasPassword(account!))
                throw new InvalidOperationException($"{account} のパスワードを空にできませんでした（Microsoft アカウントの可能性があります）。");
            ExecutionLogger.Info($"BootSignIn: パスワードを空にした account={account}");
        }

        key.SetValue("AutoAdminLogon", "1", RegistryValueKind.String);
        key.SetValue("DefaultUserName", account!, RegistryValueKind.String);
        key.SetValue("DefaultDomainName", Environment.MachineName, RegistryValueKind.String);
        key.SetValue("DefaultPassword", string.Empty, RegistryValueKind.String);
        key.DeleteValue("AutoLogonCount", throwOnMissingValue: false);
        state.SignInApplied = true;
        state.SignInAccount = account;
        ExecutionLogger.Info($"BootSignIn: 自動サインインを設定 account={account} domain={Environment.MachineName}");
        state.Messages.Add($"自動サインイン：PCを起動すると {account} で自動的にサインインします。");
    }

    private static void RestoreOrDelete(RegistryKey key, string name, string? original)
    {
        if (original == null)
            key.DeleteValue(name, throwOnMissingValue: false);
        else
            key.SetValue(name, original, RegistryValueKind.String);
    }

    /// <summary>
    /// パスワードがあるか。空のパスワードで確かめ、「名前かパスワードが違う」ときだけ、あると判断する
    /// （空なら成功、または「空のパスワードは画面からのサインインだけ」の制限で別の理由になる）。
    /// 管理者の権限は要らない。
    /// </summary>
    public static bool HasPassword(string account)
    {
        const int Logon32LogonInteractive = 2;
        const int Logon32ProviderDefault = 0;
        const int ErrorLogonFailure = 1326;
        if (LogonUser(account, ".", string.Empty, Logon32LogonInteractive, Logon32ProviderDefault, out var token))
        {
            CloseHandle(token);
            return false;
        }
        int error = Marshal.GetLastWin32Error();
        ExecutionLogger.Info($"BootSignIn: パスワードの確認 account={account} error={error}");
        return error == ErrorLogonFailure;
    }

    private static void ClearPassword(string account)
    {
        var info = new UserInfo1003 { Password = string.Empty };
        int result = NetUserSetInfo(null, account, 1003, ref info, out _);
        if (result != 0)
            throw new InvalidOperationException(result == 2245
                ? "Windows のパスワードの規則（最低の長さ）のため、パスワードを空にできません。"
                : $"パスワードを空にできませんでした（エラー {result}）。");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1003
    {
        public string Password;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetUserSetInfo(string? serverName, string userName, int level, ref UserInfo1003 buf, out int parmErr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUser(string user, string domain, string password, int logonType, int provider, out IntPtr token);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    // ===== 起動するOS（Windows のブートマネージャー） =====

    private static void ReconcileBoot(AdminPolicy.BootSignInState state, bool apply)
    {
        if (!apply)
        {
            if (!state.BootApplied)
                return;
            if (!string.IsNullOrEmpty(state.OriginalBootDefault))
                RunBcdedit($"/default {state.OriginalBootDefault}");
            RunBcdedit($"/timeout {state.OriginalBootTimeout ?? DefaultBootTimeout}");
            state.BootApplied = false;
            ExecutionLogger.Info(
                $"BootSignIn: 起動するOSを戻した default={state.OriginalBootDefault} timeout={state.OriginalBootTimeout}");
            state.Messages.Add("起動するOS：固定する前の設定に戻しました。");
            return;
        }

        var bootmgr = RunBcdedit("/enum {bootmgr} /v");
        int osCount = CountDisplayOrder(bootmgr);
        if (!state.BootApplied)
        {
            state.OriginalBootDefault = ReadValue(bootmgr, "default");
            state.OriginalBootTimeout = int.TryParse(ReadValue(bootmgr, "timeout"), out var t) ? t : null;
            ExecutionLogger.Info(
                $"BootSignIn: 固定する前の起動設定 default={state.OriginalBootDefault} " +
                $"timeout={state.OriginalBootTimeout} displayOrder={osCount}");
        }

        string? current = ReadValue(RunBcdedit("/enum {current} /v"), "identifier");
        RunBcdedit("/default {current}");
        RunBcdedit("/timeout 0");
        state.BootApplied = true;
        ExecutionLogger.Info($"BootSignIn: 起動するOSを固定 current={current} timeout=0 displayOrder={osCount}");
        state.Messages.Add("起動するOS：このWindowsを選択画面なしで起動します。");
        if (osCount <= 1)
            state.Messages.Add("※Windows の選択画面に載っているOSは1つだけです。ブート選択画面がWindows以外のもの（Linux の起動選択など）なら、そちらで起動するOSを決めてください。");
    }

    /// <summary>bcdedit の項目名（identifier・default など）は日本語版でも英語のまま出る。</summary>
    private static string? ReadValue(string output, string name)
    {
        foreach (var line in output.Split('\n'))
        {
            var t = line.TrimEnd('\r');
            if (t.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase))
                return t.Substring(name.Length).Trim();
        }
        return null;
    }

    private static int CountDisplayOrder(string output)
    {
        int count = 0;
        bool inList = false;
        foreach (var line in output.Split('\n'))
        {
            var t = line.TrimEnd('\r');
            if (t.StartsWith("displayorder ", StringComparison.OrdinalIgnoreCase))
            {
                inList = true;
                count++;
            }
            else if (inList && t.StartsWith(" ") && t.Trim().StartsWith("{"))
                count++;
            else
                inList = false;
        }
        return count;
    }

    private static string RunBcdedit(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "bcdedit.exe"),
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            // 読むのは英字の項目名と {…} の識別子だけなので、文字コードの変換は要らない。
            StandardOutputEncoding = Encoding.Latin1,
            StandardErrorEncoding = Encoding.Latin1
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("bcdedit を起動できません。");
        string output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit(30000);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Windows の起動設定を変更できませんでした（bcdedit {arguments}、終了コード {process.ExitCode}）。");
        return output;
    }
}
