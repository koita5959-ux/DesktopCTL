using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// アプリと Windows の機能の、見せる名前を決めるただ1つの所（2026-12-29利用者合意。docs/アプリの名前の決まり_v1.md）。
/// ・名前はこちらで作らない。Windows の「すべてのアプリ」に出る名前と、開発元が付けた名前を、そのまま使う（年代や Pro も削らない）
/// ・同じアプリかどうかは、ここの名前では決めない。場所と識別名で決める。名前は、更新・Windows の世代・表示の言語で変わるため
/// ・ログには、見せる名前だけでなく、プログラム名か場所を必ず残す
/// </summary>
internal static class AppNames
{
    private const string UnknownHead = "名前の分からないもの";

    /// <summary>
    /// 見せる名前。target は、実行ファイルの場所（%LOCALAPPDATA% などの形も）・ストアアプリの識別名・止まった記録に残るパッケージの名前。
    /// saved は、許可や記録に残っている名前。スタートメニューはアカウントごとに違うため、このアカウントで分からないときに使う。
    /// </summary>
    public static string Of(string? target, string? saved = null, IEnumerable<AdminPolicy.AllowedApp>? apps = null)
    {
        if (string.IsNullOrWhiteSpace(target))
            return string.IsNullOrWhiteSpace(saved) ? "アプリ" : saved;
        var catalog = Current();
        saved ??= apps?.FirstOrDefault(a => IsTarget(a.Key, target))?.SavedName;
        string file = target.Contains('\\') ? Path.GetFileName(target) : target;
        string? usable = IsRealName(saved, target) ? saved!.Trim() : null;
        if (catalog.NameOf(target) is { } name)
            // 同じ名前の別のアプリと見分けるために、うしろへ添えて保存したものは、そのまま使う。
            return usable != null && usable.StartsWith(name + "（", StringComparison.Ordinal) ? usable : name;
        if (usable != null) return usable;
        if (target.Contains('\\') && apps != null)
        {
            var owners = apps.Where(a => a.Allowed && AppComposition.Covers(a, target)).ToList();
            if (owners.FirstOrDefault(a => AppCatalog.IsSameProgram(a.Key, target)) is { } same) return same.Name;
            // どのアプリの部品か1つに決められないとき（Office など）は、決めつけない。
            if (owners.Count == 1) return $"{owners[0].Name} の部品（{file}）";
        }
        return catalog.FromMaker(target) ?? $"{UnknownHead}（{file}）";
    }

    /// <summary>記録した画面の、見せる名前。記録の名前（多くはプログラム名）は書きかえず、見せるときに引きなおす。</summary>
    public static string Of(ProfileEntry entry)
    {
        string recorded = !string.IsNullOrWhiteSpace(entry.ApplicationName) ? entry.ApplicationName : entry.ProcessName;
        string key = AppPermissionPanel.KeyOf(entry);
        if (key.Length == 0) return recorded.Length > 0 ? recorded : "記録した画面";
        // 記録の名前がプログラム名と違うのは、StartForm と同じ見分けで名前が付いたもの（Chromium など）。
        return Of(key, recorded.Equals(entry.ProcessName, StringComparison.OrdinalIgnoreCase) ? null : recorded);
    }

    /// <summary>今開いている窓の、見せる名前。</summary>
    public static string OfWindow(IntPtr window, int processId, string processName, string title) =>
        Of(TrialForm.KeyOf(window, (uint)processId, title) ?? AppObserver.PathOf(processId), processName);

    /// <summary>再現の知らせに入っている名前（記録の名前）を、見せる名前へ直す。</summary>
    public static Func<string, string> ForMessages(Profile profile)
    {
        var names = profile.Entries.GroupBy(WindowClassifier.GetDisplayApplicationName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(Of).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);
        // 同じプログラム名の別のアプリが混ざっているときは、どちらか決められないため、元の名前のままにする。
        return name => names.TryGetValue(name, out var found) && found.Count == 1 ? found[0] : name;
    }

    /// <summary>Windows の「すべてのアプリ」に今出ている名前。なければ null（名前が変わったことを残すために使う）。</summary>
    public static string? FromWindows(string target) => Current().Listed(target);

    /// <summary>管理者の詳しい内容と報告に添える、プログラム名と版。アプリでなければ空。</summary>
    public static string ProgramOf(string target)
    {
        if (!target.Contains('\\')) return target.Contains('!') ? "識別名 " + target.Split('_')[0] : string.Empty;
        if (target.Contains(';') || !Path.GetExtension(target).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return string.Empty;
        string file = Environment.ExpandEnvironmentVariables(target), version = string.Empty;
        try { if (File.Exists(file)) version = FileVersionInfo.GetVersionInfo(file).FileVersion?.Trim() ?? string.Empty; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return Path.GetFileName(target) + (version.Length > 0 ? $"、版 {version}" : string.Empty);
    }

    /// <summary>許可の鍵が、その相手のことか（止まった記録には、パッケージの名前だけが残る）。</summary>
    private static bool IsTarget(string key, string target) =>
        key.Equals(target, StringComparison.OrdinalIgnoreCase) ||
        (!target.Contains('\\') && !target.Contains('!') && key.StartsWith(target + "_", StringComparison.OrdinalIgnoreCase));

    /// <summary>プログラム名をそのまま入れただけの名前（EXCEL など）や、分からなかったときの名前は、名前として数えない。</summary>
    private static bool IsRealName(string? name, string target) =>
        !string.IsNullOrWhiteSpace(name) && !name.StartsWith(UnknownHead, StringComparison.Ordinal) &&
        !name.Trim().Equals(Path.GetFileName(target), StringComparison.OrdinalIgnoreCase) &&
        !name.Trim().Equals(Path.GetFileNameWithoutExtension(target), StringComparison.OrdinalIgnoreCase) &&
        !name.Trim().Equals(target.Split('_')[0], StringComparison.OrdinalIgnoreCase);

    // ===== このPCにある名前 =====

    private static readonly object Gate = new();
    private static Catalog? _catalog;

    /// <summary>読むのは初めて使うときだけ（約0.2秒）。長く動く見守り役のために、30分たったら読みなおす。</summary>
    private static Catalog Current()
    {
        lock (Gate)
        {
            if (_catalog is { } now && DateTime.Now - now.ReadAt < TimeSpan.FromMinutes(now.IsEmpty ? 1 : 30)) return now;
            return _catalog = Catalog.Read();
        }
    }

    private sealed class Catalog
    {
        public DateTime ReadAt { get; } = DateTime.Now;
        public bool IsEmpty => _programs.Count + _store.Count == 0;

        private readonly Dictionary<string, string> _programs = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>指示を付けて動かすもの。同じプログラムに別の名前が付くことがあるため、ほかで分からないときだけ使う。</summary>
        private readonly Dictionary<string, string> _withArguments = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _store = new(StringComparer.OrdinalIgnoreCase);
        private readonly Lazy<Dictionary<string, string>> _registered = new(() =>
            InstalledApps.Registered().ToDictionary(r => r.Exe, r => r.Name, StringComparer.OrdinalIgnoreCase));
        private readonly ConcurrentDictionary<string, string?> _makers = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string?> _packages = new(StringComparer.OrdinalIgnoreCase);

        public static Catalog Read()
        {
            var catalog = new Catalog();
            var clock = Stopwatch.StartNew();
            var items = new List<(string Name, string Path, string Target, string Arguments)>();
            string? problem = null;
            var reader = new Thread(() =>
            {
                try
                {
                    dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!)!;
                    dynamic? folder = shell.NameSpace("shell:AppsFolder");
                    if (folder == null) throw new InvalidOperationException("「すべてのアプリ」を開けない");
                    foreach (dynamic item in folder.Items())
                    {
                        try
                        {
                            var read = ((string)item.Name, (string)item.Path, item.ExtendedProperty("System.Link.TargetParsingPath") as string ?? string.Empty,
                                item.ExtendedProperty("System.Link.Arguments") as string ?? string.Empty);
                            lock (items) items.Add(read);
                        }
                        catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException) { }
                    }
                }
                catch (Exception ex) { problem = ex.Message; }
            }) { IsBackground = true };
            reader.SetApartmentState(ApartmentState.STA);
            reader.Start();
            if (!reader.Join(10000)) problem = "10秒で読み終わらなかった";
            List<(string Name, string Path, string Target, string Arguments)> all;
            lock (items) all = items.ToList();
            foreach (var (name, path, target, arguments) in all)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (path.Contains('!') && !path.Contains('\\'))
                {
                    catalog._store.TryAdd(path, name);
                    continue;
                }
                string? program = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? target : InstalledApps.ResolveAppsFolderPath(path);
                if (program == null) continue;
                // ブラウザーの「どこから開いたか」の印は、指示として数えない。
                bool plain = arguments.Length == 0 || arguments.StartsWith("--source-shortcut-location=", StringComparison.OrdinalIgnoreCase) && !arguments.Contains(' ');
                (plain ? catalog._programs : catalog._withArguments).TryAdd(program, name);
            }
            // FileMaker のように、相手がアイコン用のファイルになっているものは、ResolveAppsFolderPath の側で本体が分かる。
            foreach (var (name, path, _, _) in all)
                if (InstalledApps.ResolveAppsFolderPath(path) is { } real) catalog._programs.TryAdd(real, name);
            foreach (var same in catalog._programs.GroupBy(p => p.Value, StringComparer.CurrentCultureIgnoreCase).Where(g => g.Count() > 1).ToList())
                foreach (var (program, name) in same)
                    catalog._programs[program] = $"{name}（{Path.GetFileName(program)}）";
            if (problem != null)
                ExecutionLogger.Irregular("アプリの名前 「すべてのアプリ」の一覧を読めなかった", "読める", problem, "保存してある名前と、プログラムの説明で見せる");
            ExecutionLogger.Info($"AppNames: 名前を読んだ プログラム={catalog._programs.Count} ストアアプリ={catalog._store.Count} ms={clock.ElapsedMilliseconds}");
            return catalog;
        }

        /// <summary>Windows が付けている名前。分からなければ null。</summary>
        public string? NameOf(string target)
        {
            if (Listed(target) is { } listed) return listed;
            if (!target.Contains('\\')) return Package(target.Split('!')[0].Split('_')[0]);
            string path = Environment.ExpandEnvironmentVariables(target);
            if (PackageInPath(path) is { } package) return Package(package);
            string file = Path.GetFileName(path);
            if (AppCatalog.IsUnder(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) && WindowsPrograms.TryGetValue(file, out var name)) return name;
            return file.StartsWith("GoogleIMEJa", StringComparison.OrdinalIgnoreCase) ? "Google 日本語入力" : null;
        }

        /// <summary>「すべてのアプリ」に出ている名前だけ。</summary>
        public string? Listed(string target)
        {
            if (target.Contains('\\'))
            {
                string path = Environment.ExpandEnvironmentVariables(target);
                if (_programs.TryGetValue(path, out var name)) return name;
                // soffice.bin のように、名前の終わりだけが違う同じプログラム。
                return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? null : _programs.FirstOrDefault(p => AppCatalog.IsSameProgram(p.Key, path)).Value;
            }
            if (_store.TryGetValue(target, out var exact)) return exact;
            string package = target.Split('!')[0].Split('_')[0];
            // 1つのパッケージに複数のアプリが入っているときは、どれか決められない。
            var found = _store.Where(s => s.Key.StartsWith(package + "_", StringComparison.OrdinalIgnoreCase)).Select(s => s.Value).Distinct().Take(2).ToList();
            return found.Count == 1 ? found[0] : null;
        }

        /// <summary>開発元が付けた名前（インストールの登録、プログラムの説明）。</summary>
        public string? FromMaker(string target)
        {
            if (!target.Contains('\\')) return null;
            string path = Environment.ExpandEnvironmentVariables(target);
            return _makers.GetOrAdd(path, p =>
            {
                string file = Path.GetFileName(p);
                if (_registered.Value.TryGetValue(p, out var name))
                    // 同じ名前の別のアプリが「すべてのアプリ」にあれば、見分けられるようにする（Copilot など）。
                    return _programs.Values.Concat(_store.Values).Contains(name, StringComparer.CurrentCultureIgnoreCase) ? $"{name}（{file}）" : name;
                if (_withArguments.TryGetValue(p, out var listed)) return listed;
                try
                {
                    string text = File.Exists(p) ? FileVersionInfo.GetVersionInfo(p).FileDescription?.Trim() ?? string.Empty : string.Empty;
                    return text.Length > 0 && !text.Equals(file, StringComparison.OrdinalIgnoreCase) ? text : null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            });
        }

        private string? Package(string package) =>
            package.Equals("Microsoft.ScreenSketch", StringComparison.OrdinalIgnoreCase) ? (Environment.OSVersion.Version.Build >= 22000 ? "Snipping Tool" : "切り取り & スケッチ")
            : WindowsPackages.TryGetValue(package, out var name) ? name
            : _packages.GetOrAdd(package, RegisteredPackage);

        /// <summary>C:\Program Files\WindowsApps の中のプログラムなら、パッケージの名前。</summary>
        private static string? PackageInPath(string path)
        {
            const string mark = @"\WindowsApps\";
            int at = path.IndexOf(mark, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return null;
            string folder = path[(at + mark.Length)..].Split('\\')[0];
            return folder.Contains('_') ? folder.Split('_')[0] : null;
        }

        /// <summary>ストアアプリの登録にある名前。</summary>
        private static string? RegisteredPackage(string package)
        {
            try
            {
                using var root = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
                string? full = root?.GetSubKeyNames().FirstOrDefault(n => n.StartsWith(package + "_", StringComparison.OrdinalIgnoreCase));
                if (full == null) return null;
                using var key = root!.OpenSubKey(full);
                string text = (key?.GetValue("DisplayName") as string ?? string.Empty).Trim();
                if (text.StartsWith('@'))
                {
                    var buffer = new StringBuilder(512);
                    text = SHLoadIndirectString(text, buffer, buffer.Capacity, IntPtr.Zero) == 0 ? buffer.ToString().Trim() : string.Empty;
                }
                return text.Length == 0 || text.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) ? null : text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
        }
    }

    // ===== 「すべてのアプリ」に出ないことがある、Windows のものだけの小さな表。Windows の画面で使われている呼び方にする =====

    private static readonly Dictionary<string, string> WindowsPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["explorer.exe"] = "エクスプローラー", ["SystemSettings.exe"] = "設定", ["control.exe"] = "コントロール パネル", ["cmd.exe"] = "コマンド プロンプト",
        ["powershell.exe"] = "Windows PowerShell", ["powershell_ise.exe"] = "Windows PowerShell ISE", ["Taskmgr.exe"] = "タスク マネージャー",
        ["regedit.exe"] = "レジストリ エディター", ["mmc.exe"] = "Microsoft 管理コンソール", ["mstsc.exe"] = "リモート デスクトップ接続",
        ["notepad.exe"] = "メモ帳", ["mspaint.exe"] = "ペイント", ["calc.exe"] = "電卓", ["SnippingTool.exe"] = "Snipping Tool"
    };

    private static readonly Dictionary<string, string> WindowsPackages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft.Windows.Photos"] = "フォト", ["Microsoft.WindowsNotepad"] = "メモ帳", ["Microsoft.WindowsCalculator"] = "電卓", ["Microsoft.Paint"] = "ペイント",
        ["Microsoft.WindowsStore"] = "Microsoft Store", ["Microsoft.StorePurchaseApp"] = "Microsoft Store の部品（StorePurchaseApp）",
        ["Microsoft.WidgetsPlatformRuntime"] = "ウィジェットの部品（WidgetsPlatformRuntime）", ["Microsoft.YourPhone"] = "スマートフォン連携",
        ["Microsoft.WindowsTerminal"] = "ターミナル", ["windows.immersivecontrolpanel"] = "設定",
        ["Microsoft.XboxGamingOverlay"] = "Game Bar", ["Clipchamp.Clipchamp"] = "Microsoft Clipchamp"
    };

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int SHLoadIndirectString(string source, StringBuilder buffer, int size, IntPtr reserved);
}
