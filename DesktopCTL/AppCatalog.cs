using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 許可範囲のアプリの分け方（2026-12-21利用者合意。v1.24）。許可範囲の画面・制限の書き込み・設定状況が同じ判断を使う。
/// ・業務アプリ：管理者が選ぶ。選んだアプリの補助部品（同じインストール先のプログラム）も一緒に通す
/// ・基本の道具：キー操作やファイルを開いたときに一時的に使うもの。最初から許可し、管理者が外せる
/// ・止めるもの：制限を外したり外部とつないだりできるもの。最初は許可しない（記録した画面にあっても）
/// </summary>
internal static class AppCatalog
{
    public const string CategoryBasic = "基本の道具（最初から許可）";
    public const string CategoryBrowser = "業務アプリ：ブラウザー";
    public const string CategoryOffice = "業務アプリ：Microsoft Office";
    public const string CategoryAdobe = "業務アプリ：Adobe";
    public const string CategoryOther = "業務アプリ：その他";
    public const string CategorySystem = "Windowsの機能";
    public const string CategoryRestricted = "止めるもの（最初は許可しない）";

    public static readonly string[] CategoryOrder =
    {
        CategoryBasic, CategoryBrowser, CategoryOffice, CategoryAdobe, CategoryOther, CategorySystem, CategoryRestricted
    };

    private static readonly HashSet<string> BrowserExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe", "iexplore.exe"
    };

    /// <summary>Windows にブラウザーとして登録されている実行ファイル（Floorp・Waterfox など、上の名前にないもの。2026-12-29利用者合意）。</summary>
    private static readonly Lazy<HashSet<string>> RegisteredBrowsers = new(() =>
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryHive.CurrentUser })
            try
            {
                using var root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive, Microsoft.Win32.RegistryView.Registry64);
                using var clients = root.OpenSubKey(@"SOFTWARE\Clients\StartMenuInternet");
                foreach (var name in clients?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    using var open = clients!.OpenSubKey(name + @"\shell\open\command");
                    if (open?.GetValue(null) is not string command) continue;
                    command = Environment.ExpandEnvironmentVariables(command).Trim();
                    int end = command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
                    if (end > 0) found.Add(command[..(end + 4)].TrimStart('"'));
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Info($"AppCatalog: 登録されたブラウザーを読めない hive={hive} error={ex.Message}");
            }
        ExecutionLogger.Info($"AppCatalog: 登録されたブラウザー [{string.Join(", ", found)}]");
        return found;
    });

    /// <summary>登録されたブラウザーか、同じフォルダーにあるプライベートブラウジングの入口か（Firefox・Floorp など）。</summary>
    private static bool IsRegisteredBrowser(string path) =>
        RegisteredBrowsers.Value.Contains(path) ||
        Path.GetFileName(path).Equals("private_browsing.exe", StringComparison.OrdinalIgnoreCase) &&
        RegisteredBrowsers.Value.Any(b => string.Equals(Path.GetDirectoryName(b), Path.GetDirectoryName(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>基本の道具のうちストアアプリ（パッケージファミリー名と呼び名）。</summary>
    private static readonly (string Family, string Name)[] BasicStoreApps =
    {
        ("Microsoft.ScreenSketch_8wekyb3d8bbwe", "Snipping Tool"),
        ("Microsoft.WindowsNotepad_8wekyb3d8bbwe", "メモ帳"),
        ("Microsoft.WindowsCalculator_8wekyb3d8bbwe", "電卓"),
        ("Microsoft.Windows.Photos_8wekyb3d8bbwe", "フォト")
    };

    public static IEnumerable<string> BasicStoreFamilies => BasicStoreApps.Select(b => b.Family);

    /// <summary>基本の道具のうち、文字入力の部品（Program Files からの相対パス）。Windows の IME は Windows の中なので要らない。</summary>
    private const string GoogleInputPath = @"Google\Google Japanese Input\GoogleIMEJaBroker.exe";

    private static readonly HashSet<string> RestrictedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd.exe", "powershell.exe", "powershell_ise.exe", "pwsh.exe", "regedit.exe", "regedt32.exe", "mmc.exe",
        "Taskmgr.exe", "control.exe", "SystemSettings.exe", "wscript.exe", "cscript.exe", "mshta.exe",
        "git-bash.exe", "git-cmd.exe"
    };

    private static readonly HashSet<string> RestrictedFamilies = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows.immersivecontrolpanel_cw5n1h2txyewy", "Microsoft.WindowsStore_8wekyb3d8bbwe",
        "Microsoft.WindowsTerminal_8wekyb3d8bbwe", "Microsoft.PowerShell_8wekyb3d8bbwe",
        "Microsoft.CommandPalette_8wekyb3d8bbwe", "Microsoft.DesktopAppInstaller_8wekyb3d8bbwe",
        "Microsoft.SecHealthUI_8wekyb3d8bbwe", "MicrosoftCorporationII.QuickAssist_8wekyb3d8bbwe"
    };

    /// <summary>リモート デスクトップ接続（許可がなくても動く。入っていない Windows もある）。</summary>
    public static readonly string RemoteDesktop = Path.Combine(Environment.SystemDirectory, "mstsc.exe");

    /// <summary>Windows の画面や文字入力を動かしているため、「使えない」にできるものとして出さないもの。</summary>
    private static readonly HashSet<string> NeverDeny = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "ctfmon.exe", "TextInputHost.exe", "TabTip.exe", "osk.exe", "rundll32.exe", "dllhost.exe", "conhost.exe",
        "svchost.exe", "sihost.exe", "taskhostw.exe", "RuntimeBroker.exe", "userinit.exe", "winlogon.exe", "LogonUI.exe", "consent.exe",
        "dwm.exe", "fontdrvhost.exe", "schtasks.exe", "msiexec.exe", "smartscreen.exe", "splwow64.exe"
    };

    /// <summary>
    /// 許可がなくても動く Windows の中のプログラムのうち、「仕事の範囲」で「使えない」にできるもの。
    /// ストアアプリの形の Windows の部品は出さない（止める単位がパッケージごとで、スタートメニューや文字入力まで止まるため）。
    /// </summary>
    public static bool CanDeny(string key)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return IsUnder(key, windows) && !IsUnder(key, Path.Combine(windows, "Installer")) &&
               !IsRestrictedTool(key) && !NeverDeny.Contains(Path.GetFileName(key));
    }

    /// <summary>「使えない」にしたものか。同じ名前なら、Windows の中の別の置き場所（SysWOW64 など）のものも止まる。</summary>
    public static bool IsDenied(string path, IReadOnlyCollection<string>? denied) =>
        denied is { Count: > 0 } && CanDeny(path) &&
        denied.Any(d => CanDeny(d) && Path.GetFileName(d).Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase));

    /// <summary>ストアアプリの識別名（パッケージファミリー名!アプリID）なら、パッケージファミリー名を返す。</summary>
    public static string? FamilyOf(string? key)
    {
        if (string.IsNullOrEmpty(key) || key.Contains('\\'))
            return null;
        int cut = key.IndexOf('!');
        return cut > 0 ? key[..cut] : null;
    }

    /// <summary>このPCにある基本の道具。「すべてのアプリ」に並ばないもの（フォトなど）も返す。</summary>
    public static IEnumerable<(string Key, string Name)> InstalledBasicTools()
    {
        var packages = InstalledPackages();
        foreach (var (family, name) in BasicStoreApps)
        {
            int cut = family.LastIndexOf('_');
            string head = family[..(cut + 1)], tail = "_" + family[(cut + 1)..];
            if (packages.Any(p => p.StartsWith(head, StringComparison.OrdinalIgnoreCase) &&
                                  p.EndsWith(tail, StringComparison.OrdinalIgnoreCase)))
                yield return (family + "!App", name);
        }
        foreach (var root in ProgramFolders())
        {
            string path = Path.Combine(root, GoogleInputPath);
            if (File.Exists(path))
                yield return (path, "Google 日本語入力（文字入力の部品）");
        }
    }

    /// <summary>入っているストアアプリの、パッケージの名前（止まった記録に残る形）から、パッケージファミリー名を探す。</summary>
    public static string? InstalledFamily(string package) =>
        InstalledPackages().Where(p => p.StartsWith(package + "_", StringComparison.OrdinalIgnoreCase))
            .Select(p => p[..package.Length] + "_" + p[(p.LastIndexOf('_') + 1)..]).FirstOrDefault();

    /// <summary>このアカウントに入っているストアアプリ（パッケージの完全な名前）。</summary>
    internal static List<string> InstalledPackages()
    {
        var packages = new List<string>();
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (root != null) packages.AddRange(root.GetSubKeyNames());
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppCatalog: ストアアプリの登録を読めなかった", ex);
        }
        // プロファイルを作りなおしたアカウントでは、上の一覧にフォトなどが載らないことがある（2026-12-24 標準_A）。
        // Windows がPC側に持つ、サインイン中のアカウントの登録も合わせて見る。
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var store = machine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\" + identity.User?.Value);
            if (store != null) packages.AddRange(store.GetSubKeyNames());
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppCatalog: PC側のストアアプリの登録を読めなかった", ex);
        }
        return packages;
    }

    public static bool IsBasicTool(string key) =>
        FamilyOf(key) is { } family
            ? BasicStoreApps.Any(b => b.Family.Equals(family, StringComparison.OrdinalIgnoreCase))
            : key.EndsWith("\\" + GoogleInputPath, StringComparison.OrdinalIgnoreCase);

    public static bool IsRestrictedTool(string key) =>
        FamilyOf(key) is { } family
            ? RestrictedFamilies.Contains(family)
            : RestrictedExecutables.Contains(Path.GetFileName(key));

    private static readonly string[] InstallPackages = { "Microsoft.WindowsStore", "Microsoft.DesktopAppInstaller" };
    private static readonly System.Text.RegularExpressions.Regex InstallNames = new(
        "setup|install|updat|upgrade|^AdobeARM|^jusched|^jucheck|^squirrel|^unins\\d*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public const string InstallReason = "アプリを入れる・更新するためのもので、管理者が行います";

    /// <summary>入れるだけのためのもの（ストア・アプリ インストーラー・.msi など）か。だれの許可があっても、固定中は使わせない（2027-01-02利用者合意）。</summary>
    public static bool IsInstallTool(string target) => target.Contains('\\')
        ? Path.GetExtension(target).ToLowerInvariant() is ".msi" or ".msp" or ".mst"
        : InstallPackages.Contains(target.Split('_', '!')[0], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 入れる・更新するためのものに見えるか。名前で見るだけなので、お知らせから「使う」を選ばせないことにだけ使い、止めるかどうかは決めない
    /// （更新係を通って始まるアプリがあるため。要るものは、管理者が「アプリの許可」で選べる）。
    /// </summary>
    public static bool LooksLikeInstall(string target) => IsInstallTool(target) ||
        target.Contains('\\') && (InstallNames.IsMatch(Path.GetFileNameWithoutExtension(target)) || Path.GetExtension(target).Equals(".tmp", StringComparison.OrdinalIgnoreCase));

    /// <summary>画面に出す名前。</summary>
    public static string NameOf(string key, IEnumerable<AdminPolicy.AllowedApp> apps) => AppNames.Of(key, apps: apps);

    public static string CategoryOf(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return CategoryOther;
        if (IsBasicTool(key)) return CategoryBasic;
        if (IsRestrictedTool(key)) return CategoryRestricted;
        if (FamilyOf(key) is { } family)
        {
            // Microsoft のパッケージは Windows の機能・標準アプリとして見せる。
            return family.EndsWith("_8wekyb3d8bbwe", StringComparison.OrdinalIgnoreCase) || IsWindowsFamily(family)
                ? CategorySystem
                : CategoryOther;
        }
        string expanded = Environment.ExpandEnvironmentVariables(key);
        if (IsUnder(expanded, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return CategorySystem;
        if (BrowserExecutables.Contains(Path.GetFileName(expanded)) || IsRegisteredBrowser(expanded)) return CategoryBrowser;
        if (expanded.Contains(@"\Microsoft Office\", StringComparison.OrdinalIgnoreCase)) return CategoryOffice;
        if (expanded.Contains(@"\Adobe\", StringComparison.OrdinalIgnoreCase)) return CategoryAdobe;
        return CategoryOther;
    }

    /// <summary>発行元が Microsoft Windows のパッケージ（制限では「Windows の部品」としてまとめて通す）。</summary>
    public static bool IsWindowsFamily(string family) =>
        family.EndsWith("_cw5n1h2txyewy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 許可したアプリのフォルダー（補助部品も含めてまとめて通す）。置き場所は問わない（2026-12-22利用者合意：
    /// Program Files かどうかで分けない）。アプリのフォルダーと言えない場所（Windows の中・ユーザーのフォルダー・
    /// ドライブや共有の直下・Program Files や Common Files そのもの）は null。
    /// Office は部品がほかのフォルダーにもあるため、root 以下をまとめて扱う。
    /// </summary>
    public static string? CompanionFolder(string fullPath)
    {
        if (IsUnder(fullPath, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
            AppLockerRestriction.UserLocationReason(fullPath) != null)
            return null;
        foreach (var root in ProgramFolders())
        {
            if (IsUnder(fullPath, Path.Combine(root, "WindowsApps")))
                return null;
            string office = Path.Combine(root, "Microsoft Office", "root");
            if (IsUnder(fullPath, office))
                return office;
        }
        string? folder = Path.GetDirectoryName(fullPath);
        if (folder == null || Path.GetDirectoryName(folder) == null)
            return null;
        foreach (var root in ProgramFolders())
            if (folder.Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) ||
                folder.Equals(Path.Combine(root, "Common Files"), StringComparison.OrdinalIgnoreCase))
                return null;
        return folder;
    }

    /// <summary>
    /// 補助部品のフォルダーの中にあっても通さないもの＝一覧にあって許可していないアプリ。
    /// 許可したアプリの構成に加えたものは止めない（2026-12-23 標準_A 実機、v1.24.06。EmEditor に加えた
    /// 常駐の部品が、一覧にも別のアプリとしてあるため止まっていた）。
    /// </summary>
    public static List<string> CompanionExceptions(string folder, IEnumerable<AdminPolicy.AllowedApp> apps)
    {
        var all = apps.ToList();
        return all.Where(a => !a.Allowed && IsUnder(a.Key, folder) && !IsPartOfAllowed(a.Key, all) &&
                              !IsComponentOfAllowed(a.Key, all))
            .Select(a => a.Key)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 許可したアプリと同じフォルダーの同じ名前の実行ファイルか（LibreOffice は動いているのが soffice.bin、
    /// 起動するのが soffice.exe で、片方だけ許可しても起動できないため、同じアプリとして扱う）。
    /// </summary>
    public static bool IsPartOfAllowed(string key, IEnumerable<AdminPolicy.AllowedApp> apps) =>
        apps.Any(a => a.Allowed && IsSameProgram(a.Key, key));

    /// <summary>
    /// 許可の一覧に1つのアプリとして載っていて、許可していないものか（2026-12-29利用者合意）。同じフォルダーに許可したアプリが
    /// あっても、その部品とは見なさない（実機：PowerPoint が止まった理由を「Access が使おうとした」と出した）。
    /// </summary>
    public static bool IsListedNotAllowed(string path, IReadOnlyCollection<AdminPolicy.AllowedApp> apps) =>
        !IsPartOfAllowed(path, apps) && apps.Any(a => !a.Allowed && IsSameProgram(a.Key, path));

    private static bool IsComponentOfAllowed(string key, IEnumerable<AdminPolicy.AllowedApp> apps) =>
        apps.Any(a => a.Allowed && a.Components.Any(c =>
            c.Kind == AppComposition.KindFile && AppComposition.SamePath(c.Path, key)));

    public static bool IsSameProgram(string a, string b) =>
        a.Contains('\\') && b.Contains('\\') &&
        string.Equals(Path.ChangeExtension(a, null), Path.ChangeExtension(b, null), StringComparison.OrdinalIgnoreCase);

    public static bool IsUnder(string path, string? folder) =>
        !string.IsNullOrEmpty(folder) &&
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> ProgramFolders() => new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        }
        .Where(p => !string.IsNullOrEmpty(p))
        .Distinct(StringComparer.OrdinalIgnoreCase);

    // ===== いまの設定で使えるか（設定状況の画面用） =====

    /// <summary>一覧の1つが、固定中に使えるかと、その理由。</summary>
    public static (bool Usable, string Note) Judge(AdminPolicy policy, AdminPolicy.AllowedApp app)
    {
        if (IsDenied(app.Key, policy.Range.DeniedApps))
            return (false, "「仕事の範囲」で「使えない」にした");
        if (app.Allowed)
        {
            string? reason = policy.Restriction?.Skipped
                                 .FirstOrDefault(s => s.Key.Equals(app.Key, StringComparison.OrdinalIgnoreCase))?.Reason
                             ?? AppLockerRestriction.CannotAllowReason(app.Key);
            return reason == null ? (true, "許可") : (false, "許可したが使えない：" + reason);
        }
        if (FamilyOf(app.Key) is { } family)
        {
            if (IsWindowsFamily(family) && !IsRestrictedTool(app.Key))
                return (true, "Windowsの部品（許可がなくても動く）");
            if (policy.Apps.Any(a => a.Allowed && family.Equals(FamilyOf(a.Key), StringComparison.OrdinalIgnoreCase)))
                return (true, "許可したアプリの一部");
            return (false, "許可していない");
        }
        if (WindowsPasses(policy, app.Key))
            return (true, "Windowsの中（許可がなくても動く）");
        if (IsPartOfAllowed(app.Key, policy.Apps))
            return (true, "許可したアプリの一部");
        return (false, "許可していない");
    }

    /// <summary>止まった記録にある実行ファイルが、いまの設定なら使えるか。</summary>
    public static bool IsPathUsable(AdminPolicy policy, string path)
    {
        var app = policy.Apps.FirstOrDefault(a => a.Key.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (app != null)
            return Judge(policy, app).Usable;
        return PermissionJudge.Passes(path, policy.Apps, policy);
    }

    /// <summary>止まった記録にあるストアアプリ（パッケージ名）が、いまの設定なら使えるか。</summary>
    public static bool IsPackageUsable(AdminPolicy policy, string package) =>
        policy.Apps.Any(a => FamilyOf(a.Key)?.StartsWith(package + "_", StringComparison.OrdinalIgnoreCase) == true &&
                             Judge(policy, a).Usable);

    private static bool WindowsPasses(AdminPolicy policy, string path) =>
        IsUnder(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) &&
        !WindowsExceptions.Stops(path, policy.Restriction?.WindowsExceptions);
}
