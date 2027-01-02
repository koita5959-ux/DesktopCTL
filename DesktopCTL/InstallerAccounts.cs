using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// インストーラーの「はじめに設定するアカウント」の指定（2026-12-18利用者合意）。
/// ・--list-accounts &lt;結果ファイル&gt;：候補（有効な利用者のアカウント。管理者・実行している本人は除く）を
///   1アカウント3行「名前」「プロファイルあり(1/0)」「サインイン中(1/0)」で書く。
/// ・--profile-info &lt;結果ファイル&gt; &lt;アカウント&gt;：プロファイルの場所と大きさ（MB）を書く（削除の確認に使う）。
/// ・--delete-profile &lt;結果ファイル&gt; &lt;アカウント&gt;：Windows の正式な仕組み（DeleteProfile。システムのプロパティの
///   「ユーザー プロファイル」の削除と同じ）でプロファイルを消し、標準アプリ用のデータの残りも片付けて（AppDataLeftovers）、次のサインインで新しいアカウントと同じ状態にする。
///   管理者のアカウント・実行している本人・サインイン中のアカウントは消さない（何も変えずに止める）。
/// 結果ファイルは UTF-8（BOM付き）。
/// </summary>
internal static class InstallerAccounts
{
    public const string ListArgument = "--list-accounts";
    public const string InfoArgument = "--profile-info";
    public const string DeleteArgument = "--delete-profile";

    public static int RunList(string[] args)
    {
        string resultFile = Arg(args, 2) ?? Path.Combine(Path.GetTempPath(), "DesktopCTL_accounts.txt");
        var lines = new List<string>();
        try
        {
            var signedIn = InstallerCleanup.SignedInUserNamesForInstaller();
            foreach (var (name, isAdmin) in AccountRole.ListSignInAccounts())
            {
                if (isAdmin || string.Equals(name, Environment.UserName, StringComparison.OrdinalIgnoreCase))
                    continue;
                string? sid = TrySid(name);
                bool hasProfile = sid != null && TaskbarLayoutFixer.ReadProfilePath(sid) != null;
                bool isSignedIn = signedIn.Contains(name, StringComparer.OrdinalIgnoreCase);
                // 1アカウント3行（名前／プロファイルあり 1・0／サインイン中 1・0）。区切り文字で分けると、
                // インストーラーが日本語の名前で区切りの位置を数え違えた（2026-12-18 v1.18 で確認）。
                lines.Add(name);
                lines.Add(hasProfile ? "1" : "0");
                lines.Add(isSignedIn ? "1" : "0");
            }
            ExecutionLogger.Info($"InstallerAccounts: 候補 [{string.Join(" / ", lines)}]");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("InstallerAccounts: 候補を読めない", ex);
            Write(resultFile, new List<string>());
            return 1;
        }
        Write(resultFile, lines);
        return 0;
    }

    public static int RunInfo(string[] args)
    {
        string resultFile = Arg(args, 2) ?? Path.Combine(Path.GetTempPath(), "DesktopCTL_profile.txt");
        string? name = Arg(args, 3);
        var lines = new List<string>();
        string? sid = name == null ? null : TrySid(name);
        if (sid == null)
        {
            // 実在しない名前（インストーラーが保存する前の確かめ）
            lines.Add($"{name ?? "（空）"} というアカウントは見つかりません。");
            Write(resultFile, lines);
            return 2;
        }
        string? path = TaskbarLayoutFixer.ReadProfilePath(sid);
        if (path == null)
        {
            lines.Add("（プロファイルはありません）");
            lines.Add("0");
        }
        else
        {
            lines.Add(path);
            lines.Add(((SizeOf(path) + 512 * 1024) / (1024 * 1024)).ToString());
        }
        Write(resultFile, lines);
        return 0;
    }

    public static int RunDelete(string[] args)
    {
        string resultFile = Arg(args, 2) ?? Path.Combine(Path.GetTempPath(), "DesktopCTL_profile.txt");
        string? name = Arg(args, 3);
        ExecutionLogger.Attach(Path.Combine(Path.GetTempPath(), "DesktopCTL_installer.log"));
        ExecutionLogger.Info($"=== インストーラーのプロファイル削除 account={name} ===");
        var lines = new List<string>();
        int code;
        // 4つ目に "signout" があれば、サインインしたままのときにサインアウトさせてから消す
        // （管理者のアカウントのアプリから、利用者が確認したうえで呼ぶ。許可の画面を1回にするため）。"clear-note" があれば、メモも消す。
        bool allowSignOut = args.Skip(4).Contains("signout", StringComparer.OrdinalIgnoreCase);
        try
        {
            // 固定したまま消すと、制限だけが残る。画面でも押せないが、ここでも必ず止める。
            if (AdminPolicy.LoadActive() is { } active && (active.StartupFixed || active.RangeTrial) &&
                string.Equals(active.ManagedAccount, name, StringComparison.OrdinalIgnoreCase))
            {
                lines.Add($"{name} は固定中か、範囲の試しが残っているため、何も変えずに止めました。先に固定を解除してください。");
                code = InstallerCleanup.ExitPartial;
            }
            else
                code = Delete(name, allowSignOut, lines);
            // Windows の側が新しくなったら、DesktopCTL の側もはじめからにする。インストーラーから呼ばれたときは、もう消してあるので何もない。
            if (code == 0 && File.Exists(AdminPolicy.PolicyPath) | Directory.Exists(AppPaths.DataDirectory))
                try
                {
                    bool clearNote = args.Skip(4).Contains(AccountReset.ClearNoteArgument);
                    string kept = AccountReset.Run(name!, clearNote);
                    lines.Add($"\nDesktopCTL の画面の記録・起動テスト・アプリの許可・仕事の範囲なども、はじめからにしました。メモは{(clearNote ? "消しました" : "残しています")}。");
                    lines.Add($"前の分は、調べるとき用に {kept} に置いてあります。");
                }
                catch (Exception ex)
                {
                    ExecutionLogger.Error("InstallerAccounts: DesktopCTL の側をはじめからにできない", ex);
                    lines.Add($"\n× DesktopCTL の前の記録と許可を、片付けきれませんでした（{ex.Message}）。\n固定する前に、もう一度「プロファイルを初期化する」を押してください。");
                    code = InstallerCleanup.ExitPartial;
                }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("InstallerAccounts: プロファイルの削除に失敗", ex);
            lines.Add("プロファイルの削除の途中で問題が起きました：" + ex.Message);
            code = InstallerCleanup.ExitPartial;
        }
        ExecutionLogger.Info($"InstallerAccounts: 削除の結果 exit={code} [{string.Join(" / ", lines)}]");
        Write(resultFile, lines);
        AdminPolicy.WriteReleaseEvent(code == 0 ? 0 : 1, string.Join("\n", lines), "DesktopCTL プロファイルの削除（インストーラー）");
        return code;
    }

    private static int Delete(string? name, bool allowSignOut, List<string> lines)
    {
        int check = InstallerCleanup.CheckAdminLogon(lines);
        if (check != 0)
            return check;
        if (string.IsNullOrWhiteSpace(name))
        {
            lines.Add("アカウントが指定されていないため、何も変えずに止めました。");
            return InstallerCleanup.ExitPartial;
        }
        if (string.Equals(name, Environment.UserName, StringComparison.OrdinalIgnoreCase) || AccountRole.IsAdministratorMember(name))
        {
            lines.Add($"{name} は管理者のアカウント（または実行している本人）のため、プロファイルを削除しません（何も変えずに止めました）。");
            return InstallerCleanup.ExitPartial;
        }
        string? sid = TrySid(name);
        if (sid == null)
        {
            lines.Add($"{name} というアカウントが見つからないため、何も変えずに止めました。");
            return InstallerCleanup.ExitPartial;
        }
        if (InstallerCleanup.SignedInUserNamesForInstaller().Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            if (!allowSignOut)
            {
                lines.Add($"{name} がサインインしたままです。");
                return InstallerCleanup.ExitSignedIn;
            }
            int signOut = InstallerCleanup.SignOut(new List<string>(), name, lines);
            if (signOut != 0)
                return signOut;
        }
        string? path = TaskbarLayoutFixer.ReadProfilePath(sid);
        if (path == null && !ProfileListed(sid))
        {
            // プロファイルがなくても、前の削除で残った標準アプリ用のデータがあれば片付ける。
            var leftovers = AppDataLeftovers.Clean(AppDataLeftovers.DefaultRoot, sid);
            if (leftovers.Count > 0)
            {
                lines.Add($"{name} にはプロファイルがありませんが、{string.Join("、", leftovers)}。");
                return InstallerCleanup.ExitPartial;
            }
            lines.Add($"{name} にはプロファイルがありません（まだ一度もサインインしていません）。次のサインインで新しいアカウントと同じ状態から始まります。");
            return 0;
        }

        ExecutionLogger.Info($"InstallerAccounts: 削除する account={name} sid={sid} path={path}");
        if (!DeleteProfile(sid, null, null))
        {
            int error = Marshal.GetLastWin32Error();
            lines.Add($"{name} のプロファイルを削除できませんでした（Windows のエラー {error}）。");
            return InstallerCleanup.ExitPartial;
        }
        // 読み戻し：登録とフォルダーが消えたか
        var problems = new List<string>();
        if (ProfileListed(sid))
            problems.Add("Windows の登録が残っています");
        if (path != null && Directory.Exists(path))
            problems.Add($"フォルダーが残っています（{path}）");
        // Windows の削除では残る標準アプリ用のデータは、プロファイルが消えたことを確かめてから片付ける。
        if (problems.Count == 0)
            problems.AddRange(AppDataLeftovers.Clean(AppDataLeftovers.DefaultRoot, sid));
        if (problems.Count > 0)
        {
            lines.Add($"{name} のプロファイルを削除しましたが、{string.Join("、", problems)}。");
            return InstallerCleanup.ExitPartial;
        }
        lines.Add($"{name} のプロファイルを削除しました。次のサインインで、新しいアカウントと同じ状態から始まります。");
        return 0;
    }

    private static bool ProfileListed(string sid)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid);
        return key != null;
    }

    private static long SizeOf(string path)
    {
        long total = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(path));
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            try
            {
                foreach (var file in dir.EnumerateFiles())
                {
                    try { total += file.Length; } catch { }
                }
                foreach (var sub in dir.EnumerateDirectories())
                {
                    // つなぎ先（ジャンクション）はたどらない
                    if ((sub.Attributes & FileAttributes.ReparsePoint) == 0)
                        pending.Push(sub);
                }
            }
            catch
            {
                // 読めないフォルダーは数えない
            }
        }
        return total;
    }

    private static string? TrySid(string name)
    {
        try
        {
            return new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier)).Value;
        }
        catch
        {
            return null;
        }
    }

    private static string? Arg(string[] args, int index) =>
        args.Length > index && !string.IsNullOrWhiteSpace(args[index]) ? args[index].Trim('"') : null;

    private static void Write(string path, List<string> lines)
    {
        try
        {
            File.WriteAllLines(path, lines, new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"InstallerAccounts: 結果ファイルを書けない path={path} error={ex.Message}");
        }
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteProfile(string sidString, string? profilePath, string? computerName);
}
