using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// アプリの構成（2026-12-22利用者合意。案）。アプリ＝入口の実行ファイル＋そこから動く関連のもの。
/// カテゴリーは見せ方にとどめ、許可はアプリ一つひとつの構成で決める。構成の集め方は2つ。
/// ・置かれ方から（Scan）：入口のフォルダー（AppCatalog.CompanionFolder）と、アンインストールの情報が指す
///   インストール先。入口のフォルダーは許可のルールで別に通すため、構成には持たない
/// ・動かして（AppTrialForm）：確かめている間に、入口から起動されたもの・止められたもの
/// アプリごとに集めなおせる（再スキャン）。動かして加えたものは、集めなおしても残す。
/// </summary>
internal static class AppComposition
{
    public const string SourceInstall = "install";
    public const string SourceObserved = "observed";
    public const string SourceBlocked = "blocked";
    public const string KindFile = "file";
    public const string KindFolder = "folder";

    /// <summary>置かれ方から構成を集めなおす。動かして加えたもの（observed・blocked）は残す。</summary>
    public static void Rescan(AdminPolicy.AllowedApp app)
    {
        var kept = app.Components.Where(c => c.Source != SourceInstall).ToList();
        var found = Scan(app.Key);
        foreach (var c in found)
            if (!kept.Any(k => SamePath(k.Path, c.Path)))
                kept.Add(c);
        app.Components = kept;
        app.ScannedAt = DateTime.Now;
        ExecutionLogger.Info($"AppComposition: 集めなおし app={app.Name} key={app.Key} install={found.Count} total={kept.Count} " +
                             $"[{string.Join(", ", kept.Select(c => c.Kind + ":" + c.Path))}]");
    }

    /// <summary>置かれ方から集める。ストアアプリ・Windows の中・ユーザーのフォルダーは対象外（別の決まりで扱う）。</summary>
    public static List<AdminPolicy.AppComponent> Scan(string key)
    {
        var result = new List<AdminPolicy.AppComponent>();
        if (!key.Contains('\\') || key.StartsWith('%'))
            return result;
        string full;
        try { full = Path.GetFullPath(key); }
        catch { return result; }
        string? entryFolder = AppCatalog.CompanionFolder(full);
        if (entryFolder == null)
            return result;

        foreach (var location in InstallLocations(full, entryFolder))
        {
            // 入口のフォルダーと同じか、その中なら要らない（ルールで通る）。広すぎる場所は加えない。
            if (SamePath(location, entryFolder) || AppCatalog.IsUnder(location, entryFolder))
                continue;
            if (!IsAppFolder(location))
                continue;
            result.Add(new AdminPolicy.AppComponent
            {
                Path = location.TrimEnd('\\'),
                Kind = KindFolder,
                Source = SourceInstall,
                AddedAt = DateTime.Now
            });
        }
        return result;
    }

    /// <summary>
    /// アンインストールの情報のうち、入口の実行ファイルかそのフォルダーを指すものの、インストール先。
    /// 入口のフォルダーの1つ上（例：H:\VSCodium\bin の上）がインストール先として登録されていれば、それを返す。
    /// </summary>
    private static IEnumerable<string> InstallLocations(string entryPath, string entryFolder)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                     (RegistryHive.CurrentUser, RegistryView.Default)
                 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall == null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var entry = uninstall.OpenSubKey(name);
                    if (entry == null) continue;
                    string? location = Clean(entry.GetValue("InstallLocation") as string);
                    string? icon = ExePart(entry.GetValue("DisplayIcon") as string);
                    bool points = (location != null && (AppCatalog.IsUnder(entryPath, location) || SamePath(location, entryFolder))) ||
                                  (icon != null && (SamePath(icon, entryPath) || AppCatalog.IsUnder(icon, entryFolder)));
                    if (!points) continue;
                    if (location != null) found.Add(location);
                    if (icon != null && Path.GetDirectoryName(icon) is { } iconFolder) found.Add(iconFolder);
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"AppComposition: アンインストールの情報を読めなかった hive={hive} view={view}", ex);
            }
        }
        return found;
    }

    /// <summary>そのフォルダーをアプリのフォルダーとして通してよいか（ドライブ直下・Windows・ユーザーの場所などは不可）。</summary>
    public static bool IsAppFolder(string folder)
    {
        // CompanionFolder は「その中のファイルのフォルダー」を返すため、仮のファイル名で問い合わせる。
        string probe = Path.Combine(folder.TrimEnd('\\'), "_probe.exe");
        return AppCatalog.CompanionFolder(probe) is { } f && SamePath(f, folder);
    }

    /// <summary>そのパスが、アプリ（入口のフォルダーか構成）に含まれるか。</summary>
    public static bool Covers(AdminPolicy.AllowedApp app, string path)
    {
        if (app.Key.Contains('\\') && !app.Key.StartsWith('%'))
        {
            if (SamePath(app.Key, path) || AppCatalog.IsSameProgram(app.Key, path))
                return true;
            string? folder = SafeFolder(app.Key);
            if (folder != null && AppCatalog.IsUnder(path, folder))
                return true;
        }
        return app.Components.Any(c => c.Kind == KindFolder
            ? AppCatalog.IsUnder(path, c.Path)
            : SamePath(c.Path, path));
    }

    /// <summary>入口のフォルダー（許可のルールでまとめて通す場所）。</summary>
    public static string? SafeFolder(string key)
    {
        if (!key.Contains('\\') || key.StartsWith('%')) return null;
        try { return AppCatalog.CompanionFolder(Path.GetFullPath(key)); }
        catch { return null; }
    }

    /// <summary>構成に加えてはいけないもの（制限を外せる道具・ユーザーの場所・Windows の中で止めている場所）。</summary>
    public static string? RefuseReason(string path, AdminPolicy? policy)
    {
        if (AppCatalog.IsRestrictedTool(path))
            return "制限を外せる道具のため、アプリの一部としては許可しない";
        if (AppLockerRestriction.UserLocationReason(path) is { } reason)
            return reason;
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (AppCatalog.IsUnder(path, windows))
            return WindowsExceptions.Stops(path, policy?.Restriction?.WindowsExceptions)
                ? "Windows の中で止めている場所のため、アプリの一部としては許可しない"
                : null;
        return null;
    }

    /// <summary>画面に出す一言（例：「＋フォルダー1・ファイル2」）。</summary>
    public static string Describe(AdminPolicy.AllowedApp? app, string key)
    {
        if (AppLockerRestriction.CannotAllowReason(key) is { } reason)
            return "使えません：" + reason;
        string? folder = SafeFolder(key);
        string head = folder != null ? "フォルダーごと" : key.Contains('\\') ? "このファイルだけ" : "パッケージごと";
        if (app == null || app.Components.Count == 0)
            return head;
        int folders = app.Components.Count(c => c.Kind == KindFolder);
        int files = app.Components.Count - folders;
        var parts = new List<string>();
        if (folders > 0) parts.Add($"フォルダー{folders}");
        if (files > 0) parts.Add($"ファイル{files}");
        return head + "＋" + string.Join("・", parts);
    }

    public static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string v = value.Trim().Trim('"').TrimEnd('\\');
        return v.Length > 3 && Path.IsPathRooted(v) ? v : null;
    }

    /// <summary>DisplayIcon（"C:\x\app.exe",0 など）から実行ファイルの部分だけ。</summary>
    private static string? ExePart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string v = value.Trim();
        int comma = v.LastIndexOf(',');
        if (comma > 0 && !v[(comma + 1)..].Contains('\\')) v = v[..comma];
        v = v.Trim().Trim('"');
        return v.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Path.IsPathRooted(v) ? v : null;
    }
}
