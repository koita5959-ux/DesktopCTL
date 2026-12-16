using System.Runtime.InteropServices;
using System.Security.Principal;

namespace DesktopCTL;

/// <summary>
/// サインインしているアカウントの種類。画面の出し分けに使う（2026-12-16利用者合意）。
/// ・管理者のアカウント：全機能
/// ・利用者のアカウント：「現在の起動設定」の閲覧だけ。「管理者指定起動」で管理者のパスワードが
///   通れば、同じ画面のまま全機能を使える
/// 管理者のアカウントでも、ふだんはUACにより権限を絞った状態で動くため、昇格しているかではなく
/// 「管理者のグループに属するアカウントか」で判定する。
/// </summary>
internal static class AccountRole
{
    private const int TokenElevationType = 18;
    private const int TokenElevationTypeLimited = 3;

    /// <summary>管理者のグループに属するアカウントか（昇格していなくてもtrue）。</summary>
    public static bool IsAdministratorAccount()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            return true;

        // 管理者のアカウントがUACで権限を絞って動いている状態。
        return GetTokenInformation(identity.Token, TokenElevationType, out int elevationType, sizeof(int), out _)
               && elevationType == TokenElevationTypeLimited;
    }

    /// <summary>今のプロセスが管理者の権限で動いているか（保存先の権限の扱いに使う）。</summary>
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    /// <summary>サインインしているアカウント名（PC名なし）。</summary>
    public static string CurrentAccountName => Environment.UserName;

    /// <summary>
    /// サインイン画面に出るアカウント（起動アカウントの候補）。Windowsと同じ条件で絞る：
    /// 無効でない、管理者（Administrators）か利用者（Users）のグループに属する、
    /// サインイン画面から隠す設定（Winlogon\SpecialAccounts\UserList の値0）がない。
    /// </summary>
    public static List<(string Name, bool IsAdmin)> ListSignInAccounts()
    {
        var result = new List<(string Name, bool IsAdmin)>();
        try
        {
            var admins = GroupMembers("S-1-5-32-544");
            var users = GroupMembers("S-1-5-32-545");
            var hidden = HiddenAccounts();

            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT Name, Disabled FROM Win32_UserAccount WHERE LocalAccount = True");
            foreach (System.Management.ManagementObject account in searcher.Get())
            {
                using (account)
                {
                    if (account["Disabled"] is bool disabled && disabled)
                        continue;
                    if (account["Name"] is not string name || string.IsNullOrWhiteSpace(name))
                        continue;
                    bool isAdmin = admins.Contains(name);
                    if (!isAdmin && !users.Contains(name))
                        continue;
                    if (hidden.Contains(name))
                        continue;
                    result.Add((name, isAdmin));
                }
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AccountRole: サインイン画面のアカウントを読めなかった", ex);
        }
        return result.OrderBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>指定したアカウントが管理者のグループに属するか（制限を管理者へ向けないための確認）。</summary>
    public static bool IsAdministratorMember(string name) =>
        GroupMembers("S-1-5-32-544").Contains(name);

    /// <summary>
    /// 指定したアカウントのほかの、有効な標準ユーザー（Users に属し、管理者ではない）。
    /// サインイン画面から隠されたアカウントも含む（AppLocker の制限はそれらにも及ぶため）。
    /// </summary>
    public static List<string> ListOtherStandardAccounts(string except)
    {
        var result = new List<string>();
        try
        {
            var admins = GroupMembers("S-1-5-32-544");
            var users = GroupMembers("S-1-5-32-545");
            using var searcher = new System.Management.ManagementObjectSearcher(
                "SELECT Name, Disabled FROM Win32_UserAccount WHERE LocalAccount = True");
            foreach (System.Management.ManagementObject account in searcher.Get())
            {
                using (account)
                {
                    if (account["Disabled"] is bool disabled && disabled)
                        continue;
                    if (account["Name"] is not string name || string.IsNullOrWhiteSpace(name))
                        continue;
                    if (users.Contains(name) && !admins.Contains(name) &&
                        !string.Equals(name, except, StringComparison.OrdinalIgnoreCase))
                        result.Add(name);
                }
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AccountRole: 標準ユーザーの一覧を読めなかった", ex);
        }
        return result;
    }

    /// <summary>ローカルグループ（SIDで指定）に直接属するローカルアカウントの名前。</summary>
    private static HashSet<string> GroupMembers(string groupSid)
    {
        var members = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var groupSearcher = new System.Management.ManagementObjectSearcher(
            $"SELECT Name, Domain FROM Win32_Group WHERE LocalAccount = True AND SID = '{groupSid}'");
        foreach (System.Management.ManagementObject group in groupSearcher.Get())
        {
            using (group)
            {
                string query =
                    $"ASSOCIATORS OF {{Win32_Group.Domain='{group["Domain"]}',Name='{group["Name"]}'}} " +
                    "WHERE AssocClass = Win32_GroupUser Role = GroupComponent ResultClass = Win32_UserAccount";
                using var memberSearcher = new System.Management.ManagementObjectSearcher(query);
                foreach (System.Management.ManagementObject member in memberSearcher.Get())
                {
                    using (member)
                    {
                        if (member["Name"] is string name)
                            members.Add(name);
                    }
                }
            }
        }
        return members;
    }

    /// <summary>サインイン画面から隠す設定のアカウント。</summary>
    private static HashSet<string> HiddenAccounts()
    {
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon\SpecialAccounts\UserList");
        if (key == null)
            return hidden;
        foreach (var name in key.GetValueNames())
        {
            if (key.GetValue(name) is int value && value == 0)
                hidden.Add(name);
        }
        return hidden;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(
        IntPtr tokenHandle, int tokenInformationClass, out int tokenInformation,
        int tokenInformationLength, out int returnLength);
}
