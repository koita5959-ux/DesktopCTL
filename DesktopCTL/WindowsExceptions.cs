using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DesktopCTL;

/// <summary>
/// 仮の②（Windows の中を通すルール）の例外＝止めるもの（docs/指示_仮の制限で実際に止める_v1.md 2-1）。
/// ・制限を外せる道具・設定・台本を動かすもの（決まった一覧。SysWOW64 にもあれば両方）
/// ・利用者が書ける Windows の中の場所（このPCのアクセス権を読んで決める。書ける場所を通すと、
///   利用者が置いたプログラムが動いてしまうため）
/// 返すのは AppLocker の書き方（%WINDIR%\…）。管理者の権限で呼ぶ（読めないフォルダーを減らすため）。
/// </summary>
internal static class WindowsExceptions
{
    /// <summary>%WINDIR% からの相対パス。System32 のものは SysWOW64 にあれば、そちらも止める。</summary>
    private static readonly string[] Tools =
    {
        @"System32\cmd.exe",
        @"System32\WindowsPowerShell\v1.0\powershell.exe",
        @"System32\WindowsPowerShell\v1.0\powershell_ise.exe",
        @"regedit.exe",
        @"System32\regedt32.exe",
        @"System32\mmc.exe",
        @"System32\Taskmgr.exe",
        @"System32\control.exe",
        @"ImmersiveControlPanel\SystemSettings.exe",
        @"System32\wscript.exe",
        @"System32\cscript.exe",
        @"System32\mshta.exe",
    };

    /// <summary>調査用の許可のときだけ通すもの（コマンドの画面）。</summary>
    private static readonly string[] InvestigationTools =
    {
        @"System32\cmd.exe",
        @"System32\WindowsPowerShell\v1.0\powershell.exe",
    };

    /// <summary>指示書に挙がった、利用者が書ける場所の例。あれば、アクセス権の結果に関係なく止める。</summary>
    private static readonly string[] KnownWritable =
    {
        @"Temp", @"Tasks", @"tracing", @"System32\Tasks", @"System32\spool\drivers\color",
        @"Registration\CRMLog", @"System32\Microsoft\Crypto\RSA\MachineKeys", @"SysWOW64\Tasks",
    };

    // 書けると判断する権利：ファイルの作成・フォルダーの作成（作ったフォルダーは自分のものになる）・権限や所有者の変更。
    private const int WriteRights =
        (int)(FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories |
              FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) |
        0x40000000 /* GENERIC_WRITE */ | 0x10000000 /* GENERIC_ALL */;

    public static List<string> Build(string userSid, bool investigation = false)
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var result = new List<string>();

        foreach (var tool in Tools)
        {
            if (investigation && InvestigationTools.Contains(tool))
                continue;
            result.Add(ToRulePath(windir, Path.Combine(windir, tool)));
            if (tool.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
            {
                string wow = Path.Combine(windir, "SysWOW64", tool.Substring(@"System32\".Length));
                if (File.Exists(wow))
                    result.Add(ToRulePath(windir, wow));
            }
            else if (tool.Equals("regedit.exe", StringComparison.OrdinalIgnoreCase))
            {
                string wow = Path.Combine(windir, "SysWOW64", tool);
                if (File.Exists(wow))
                    result.Add(ToRulePath(windir, wow));
            }
        }

        var writable = ScanWritable(windir, userSid);
        foreach (var known in KnownWritable)
        {
            string dir = Path.Combine(windir, known);
            if (System.IO.Directory.Exists(dir) && !writable.Any(w => IsSameOrUnder(dir, w)))
                writable.Add(dir);
        }
        foreach (var dir in writable.OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
            result.Add(ToRulePath(windir, dir) + @"\*");
        return result;
    }

    /// <summary>
    /// %WINDIR% の下で、利用者（Everyone・Users・Authenticated Users・INTERACTIVE・起動アカウント）が
    /// ファイルやフォルダーを作れるフォルダーを探す。見つけたフォルダーの下はまとめて止めるので、それ以上は潜らない。
    /// </summary>
    private static List<string> ScanWritable(string windir, string userSid)
    {
        var principals = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "S-1-1-0", "S-1-5-11", "S-1-5-32-545", "S-1-5-4", userSid
        };
        var found = new List<string>();
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(windir));
        var sw = Stopwatch.StartNew();
        int scanned = 0, unreadable = 0;
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            scanned++;
            if (scanned > 1 && IsWritable(dir, principals, ref unreadable))
            {
                found.Add(dir.FullName);
                continue;
            }
            try
            {
                foreach (var child in dir.EnumerateDirectories())
                {
                    if ((child.Attributes & FileAttributes.ReparsePoint) == 0)
                        stack.Push(child);
                }
            }
            catch
            {
                unreadable++;
            }
        }
        ExecutionLogger.Info(
            $"WindowsExceptions: 利用者が書ける場所を調べた folders={scanned} writable={found.Count} " +
            $"unreadable={unreadable} sec={sw.Elapsed.TotalSeconds:F1}");
        return found;
    }

    private static bool IsWritable(DirectoryInfo dir, HashSet<string> principals, ref int unreadable)
    {
        try
        {
            var rules = dir.GetAccessControl(AccessControlSections.Access)
                .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
            foreach (FileSystemAccessRule rule in rules)
            {
                if (rule.AccessControlType != AccessControlType.Allow)
                    continue;
                // 下のものにだけ効く権利は、このフォルダー自体には効かない。
                if ((rule.PropagationFlags & PropagationFlags.InheritOnly) != 0)
                    continue;
                if (!principals.Contains(rule.IdentityReference.Value))
                    continue;
                if (((int)rule.FileSystemRights & WriteRights) != 0)
                    return true;
            }
            return false;
        }
        catch
        {
            unreadable++;
            return false;
        }
    }

    /// <summary>
    /// Windows の中のその実行ファイルを止めるか（設定状況の画面用）。固定中は実際に書いた例外の一覧で、
    /// 一覧がなければ（解除中）決まった道具の一覧で判断する。
    /// </summary>
    public static bool Stops(string path, IReadOnlyCollection<string>? written)
    {
        string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!IsSameOrUnder(path, windir))
            return false;
        string rulePath = ToRulePath(windir, path);
        if (written != null && written.Count > 0)
            return written.Any(e => e.EndsWith(@"\*", StringComparison.Ordinal)
                ? rulePath.StartsWith(e[..^1], StringComparison.OrdinalIgnoreCase)
                : rulePath.Equals(e, StringComparison.OrdinalIgnoreCase));
        string normalized = rulePath.Replace(@"%WINDIR%\SysWOW64\", @"%WINDIR%\System32\", StringComparison.OrdinalIgnoreCase);
        return Tools.Any(t => normalized.Equals(@"%WINDIR%\" + t, StringComparison.OrdinalIgnoreCase)) ||
               KnownWritable.Any(k => normalized.StartsWith(@"%WINDIR%\" + k + @"\", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>そのフォルダーに利用者がファイルを置けるか（補助部品をまとめて通してよいかの確認用）。読めなければ置けるとみなす。</summary>
    public static bool IsUserWritable(string dir, string userSid)
    {
        int unreadable = 0;
        var principals = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "S-1-1-0", "S-1-5-11", "S-1-5-32-545", "S-1-5-4", userSid
        };
        return IsWritable(new DirectoryInfo(dir), principals, ref unreadable) || unreadable > 0;
    }

    private static bool IsSameOrUnder(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    internal static string ToRulePath(string windir, string fullPath) =>
        "%WINDIR%" + fullPath.Substring(windir.TrimEnd('\\').Length);
}
