using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// サインインのときに自動で動くように登録されたもの（2027-01-01利用者合意）。全員向けと、そのアカウントだけの2種類がある。
/// 固定すると、許可していないものは止まる。会社やメーカーの台本（つなぐ先の用意など）も止まるため、固定してから「使いますか」と
/// 聞くのではなく、固定する前に見せる。固定中は、人が開いたものと取り違えないための見分けに使う。
/// 読むだけで、登録は変えない。指示の全文は、パスワードが入ることがあるため、記録にも画面にも出さない。
/// Read は「スタートアップ」フォルダーと Run の登録だけ。ReadAll は、タスク スケジューラの分（Windows 自身のものを除く）も含む（2027-01-02）。
/// </summary>
internal static class SignInItems
{
    /// <summary>Program＝動くプログラム（台本なら、それを動かす道具）。File＝開く台本・ファイル（なければ空）。</summary>
    /// <remarks>Task＝タスク スケジューラに登録されたもの。</remarks>
    public sealed record Item(string Name, string Program, string File, bool Everyone, bool Task = false)
    {
        /// <summary>画面に出す名前。台本は、道具の名前ではなく台本の名前にする。</summary>
        public string Label => File.Length > 0 ? Path.GetFileName(File) : Name;
        /// <summary>PCの設定を変えられる道具（PowerShell など）で動く台本か。</summary>
        public bool IsScript => AppCatalog.IsRestrictedTool(Program);
        public string Owner => Everyone ? "全員" : "このアカウントだけ";
    }

    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    /// <summary>今のアカウントでサインインしたときに動くもの。「オフ」にしてあるものと、DesktopCTL 自身は除く。読めない所は飛ばす。</summary>
    public static List<Item> Read()
    {
        var items = new List<Item>();
        void Try(string what, Action action)
        {
            try { action(); }
            catch (Exception ex) { ExecutionLogger.Info($"SignInItems: 読めない {what} error={ex.Message}"); }
        }
        Try("Run（このアカウント）", () => AddRun(items, RegistryHive.CurrentUser, RegistryView.Registry64, "Run", false));
        Try("Run（全員）", () => AddRun(items, RegistryHive.LocalMachine, RegistryView.Registry64, "Run", true));
        Try("Run（全員・32ビット）", () => AddRun(items, RegistryHive.LocalMachine, RegistryView.Registry32, "Run32", true));
        Try("スタートアップ（このアカウント）", () => AddFolder(items, Environment.SpecialFolder.Startup, RegistryHive.CurrentUser, false));
        Try("スタートアップ（全員）", () => AddFolder(items, Environment.SpecialFolder.CommonStartup, RegistryHive.LocalMachine, true));
        string self = Environment.ProcessPath ?? Application.ExecutablePath;
        return items.Where(i => !AppComposition.SamePath(i.Program, self) && !Path.GetFileName(i.Program).Equals("DesktopCTL.exe", StringComparison.OrdinalIgnoreCase)).Distinct().ToList();
    }

    private static (DateTime At, List<Item> Items) _all;

    /// <summary>タスク スケジューラの分も含めたもの。続けて読むときは、10秒の間は前の結果を使う。</summary>
    public static List<Item> ReadAll()
    {
        if (DateTime.Now - _all.At < TimeSpan.FromSeconds(10)) return _all.Items;
        var items = Read();
        try { items.AddRange(Tasks()); }
        catch (Exception ex) { ExecutionLogger.Info($"SignInItems: 読めない タスク スケジューラ error={ex.Message}"); }
        _all = (DateTime.Now, items.Distinct().ToList());
        return _all.Items;
    }

    /// <summary>このアカウントで動くように登録された、タスク スケジューラの分。SYSTEM などで動くものは、固定しても止まらないため除く。</summary>
    private static List<Item> Tasks()
    {
        using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        string sid = identity.User!.Value, name = identity.Name;
        var items = new List<Item>();
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", throwOnError: true)!)!;
        service.Connect();
        void Folder(dynamic folder)
        {
            if (((string)folder.Path).StartsWith(@"\Microsoft\Windows", StringComparison.OrdinalIgnoreCase)) return;
            foreach (dynamic task in folder.GetTasks(1))
            {
                try
                {
                    if (!(bool)task.Enabled) continue;
                    dynamic definition = task.Definition;
                    string user = (string?)definition.Principal.UserId ?? string.Empty, group = (string?)definition.Principal.GroupId ?? string.Empty;
                    bool own = user.Equals(sid, StringComparison.OrdinalIgnoreCase) || user.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                               user.Equals(name.Split('\\')[^1], StringComparison.OrdinalIgnoreCase);
                    if (!own && !IsEveryday(group)) continue;
                    foreach (dynamic action in definition.Actions)
                        if ((int)action.Type == 0 && Parse((string)task.Name, $"\"{((string)action.Path).Trim('"')}\" {(string?)action.Arguments}", !own) is { } item &&
                            !Path.GetFileName(item.Program).StartsWith("DesktopCTL", StringComparison.OrdinalIgnoreCase))
                            items.Add(item with { Task = true });
                }
                catch (Exception ex) { ExecutionLogger.Detail(() => $"SignInItems: 読めないタスクを飛ばす error={ex.Message}"); }
            }
            foreach (dynamic child in folder.GetFolders(0)) Folder(child);
        }
        Folder(service.GetFolder("\\"));
        return items;
    }

    /// <summary>ふつうの利用者が入っているグループか（Users・INTERACTIVE・Authenticated Users・Everyone）。</summary>
    private static bool IsEveryday(string group)
    {
        if (group.Length == 0) return false;
        string id = group;
        if (!id.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
            try { id = new System.Security.Principal.NTAccount(group).Translate(typeof(System.Security.Principal.SecurityIdentifier)).Value; }
            catch (System.Security.Principal.IdentityNotMappedException) { return false; }
        return id is "S-1-5-32-545" or "S-1-5-4" or "S-1-5-11" or "S-1-1-0";
    }

    private static void AddRun(List<Item> items, RegistryHive hive, RegistryView view, string approved, bool everyone)
    {
        using var root = RegistryKey.OpenBaseKey(hive, view);
        using var key = root.OpenSubKey(Run);
        foreach (var name in key?.GetValueNames() ?? Array.Empty<string>())
            if (key!.GetValue(name) is string command && !IsOff(hive, approved, name) && Parse(name, command, everyone) is { } item)
                items.Add(item);
    }

    private static void AddFolder(List<Item> items, Environment.SpecialFolder special, RegistryHive hive, bool everyone)
    {
        string folder = Environment.GetFolderPath(special);
        if (folder.Length == 0 || !Directory.Exists(folder)) return;
        foreach (var path in Directory.GetFiles(folder))
        {
            string name = Path.GetFileName(path);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || IsOff(hive, "StartupFolder", name)) continue;
            string command = $"\"{path}\"";
            if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                if (ReadShortcut(path) is not { } link) continue;
                command = $"\"{link.Target}\" {link.Arguments}";
            }
            if (Parse(Path.GetFileNameWithoutExtension(name), command, everyone) is { } item) items.Add(item);
        }
    }

    /// <summary>Windows の「スタートアップ アプリ」でオフにしてあるか。</summary>
    private static bool IsOff(RegistryHive hive, string kind, string name)
    {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(Approved + kind);
        return key?.GetValue(name) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;
    }

    private static (string Target, string Arguments)? ReadShortcut(string path)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) return null;
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic link = shell.CreateShortcut(path);
        string target = link.TargetPath ?? string.Empty, arguments = link.Arguments ?? string.Empty;
        return target.Length == 0 ? null : (target, arguments);
    }

    /// <summary>登録された指示を、動くプログラムと開くファイルに分ける。</summary>
    internal static Item? Parse(string name, string command, bool everyone)
    {
        string text = Environment.ExpandEnvironmentVariables(command).Trim();
        if (text.Length == 0) return null;
        string program, rest;
        if (text[0] == '"')
        {
            int end = text.IndexOf('"', 1);
            if (end < 0) end = text.Length;
            (program, rest) = (text[1..end], end + 1 < text.Length ? text[(end + 1)..] : string.Empty);
        }
        else
        {
            // 引用符のない、空白入りの場所もある。実際にある所までを、プログラムと見る。
            int end = text.IndexOf(' ');
            for (int at = end; at > 0; at = text.IndexOf(' ', at + 1))
                if (File.Exists(text[..at])) { end = at; break; }
            if (File.Exists(text)) end = -1;
            (program, rest) = end < 0 ? (text, string.Empty) : (text[..end], text[end..]);
        }
        if (program.Length == 0) return null;
        if (!program.Contains('\\'))
        {
            string file = program.Contains('.') ? program : program + ".exe", system = Environment.SystemDirectory;
            program = new[] { Path.Combine(system, file), Path.Combine(system, "WindowsPowerShell", "v1.0", file) }.FirstOrDefault(File.Exists) ?? file;
        }
        string opened = FlowTree.OpenedFile($"\"{program}\" {rest.Trim()}");
        // 台本そのものの登録は、Windows が道具に渡して動かす。
        string? host = Path.GetExtension(program).ToLowerInvariant() switch
        {
            ".cmd" or ".bat" => "cmd.exe", ".vbs" or ".vbe" or ".js" or ".jse" or ".wsf" => "wscript.exe", _ => null
        };
        return host != null ? new Item(name, Path.Combine(Environment.SystemDirectory, host), program, everyone) : new Item(name, program, opened, everyone);
    }

    /// <summary>止まったものが、登録されたものか。台本は台本どうし、そのほかはプログラムどうしを比べる。</summary>
    internal static Item? Match(IEnumerable<Item> items, FlowLine line) => !line.Rooted || line.Chain.Count == 0 ? null
        : items.FirstOrDefault(i => i.File.Length > 0 ? AppComposition.SamePath(i.File, line.Opened)
            : line.Opened.Length == 0 && AppComposition.SamePath(i.Program, line.Chain[^1]));

    /// <summary>固定したときに止まるもの。</summary>
    internal static List<Item> Stopped(IEnumerable<Item> items, AdminPolicy? policy) =>
        items.Where(i => !AppCatalog.IsPathUsable(policy ?? new AdminPolicy(), i.Program)).ToList();

    /// <summary>記録した画面のうち、ほかの機器（NAS など）にあるファイルやフォルダー。相手の機器へは問い合わせない。</summary>
    internal static List<string> NetworkFiles(Profile? record, IEnumerable<Item>? scripts = null)
    {
        var all = scripts?.ToList() ?? new();
        return (record?.Entries ?? new List<ProfileEntry>()).Select(e => e.FilePath ?? string.Empty)
            .Where(f => IsNetwork(f) || IsConnectedBy(f, all)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>今は見えないドライブでも、台本がつなぐものか（つなぐ台本が止まったあとに、心配がなくなったように見せないため）。</summary>
    private static bool IsConnectedBy(string path, List<Item> scripts) =>
        scripts.Count > 0 && path.Length >= 3 && path[1] == ':' && path[2] == '\\' && !Directory.Exists(path[..3]) &&
        scripts.Any(s => DrivesOf(s, new[] { path[..2].ToUpperInvariant() }).Count > 0);

    private static readonly string[] ScriptKinds = { ".ps1", ".cmd", ".bat", ".vbs", ".js", ".wsf" };

    /// <summary>台本の中を見て、letters のうち、つなぐドライブを選ぶ。中身は、どこにも残さない。ほかの機器にある台本は、待たされるため読まない。</summary>
    internal static List<string> DrivesOf(Item item, IEnumerable<string> letters)
    {
        try
        {
            return item.File.Length == 0 || !ScriptKinds.Contains(Path.GetExtension(item.File).ToLowerInvariant()) || IsNetwork(item.File) ||
                   new FileInfo(item.File) is not { Exists: true, Length: < 1_000_000 } ? new()
                : StartupPlan.DrivesIn(File.ReadAllText(item.File), letters);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(); }
    }

    internal static bool IsNetwork(string path)
    {
        if (PcLayout.NetworkPath(path).StartsWith(@"\\", StringComparison.Ordinal)) return true;
        if (path.Length < 3 || path[1] != ':' || path[2] != '\\') return false;
        try { return new DriveInfo(path[..3]).DriveType == DriveType.Network; }
        catch (Exception ex) when (ex is IOException or ArgumentException) { return false; }
    }

    /// <summary>台本が止まると開けなくなるかもしれない、記録した画面。なければ null。</summary>
    internal static string? Risk(IEnumerable<Item> stopped, Profile? record)
    {
        var found = stopped.Where(i => i.IsScript).ToList();
        var scripts = found.Select(i => i.Label).Distinct().ToList();
        var files = NetworkFiles(record, found);
        return scripts.Count == 0 || files.Count == 0 ? null
            : $"記録した画面が、ほかの機器（NAS など）の {string.Join("、", files.Take(3).Select(f => $"「{Path.GetFileName(f.TrimEnd('\\'))}」"))}{(files.Count > 3 ? " など" : "")} を使っています。" +
              $"固定すると、サインインのときに動く {string.Join("、", scripts)} が止まります。これでつないでいる場合は、固定したあとに開けなくなります。";
    }

    /// <summary>ほかの機器のファイルを開けなかったときの手がかり。スタートアップで止めている台本があれば、その名前を出す。</summary>
    internal static string HintFor(string path, AdminPolicy policy)
    {
        if (path.Length < 3 || path[1] != ':' && !path.StartsWith(@"\\", StringComparison.Ordinal)) return string.Empty;
        var scripts = Stopped(Read(), policy).Where(i => i.IsScript).ToList();
        return scripts.Count > 0 && (IsNetwork(path) || path[1] == ':' && !Directory.Exists(path[..3]))
            ? $"\n「スタートアップ」で止めているもの：{string.Join("、", scripts.Select(s => s.Label).Distinct())}。これで用意していた場所かもしれません。" : string.Empty;
    }

    /// <summary>「固定する前の確認」の下に出す説明。止まるものがなければ空。</summary>
    internal static string Describe(List<Item> stopped) => stopped.Count == 0 ? string.Empty
        : "サインインのときに自動で動くもののうち、固定すると止まるもの\n" + string.Join("\n", stopped.Select(i => $"・{i.Label}（{i.Owner}）")) +
          "\n止めたままで固定します。分からないものは、このまま固定してかまいません。";

    /// <summary>いつ・何が登録されていたかを残す。指示の中身は残さない。</summary>
    public static void Log(string when, List<Item> items, AdminPolicy? policy, Profile? record)
    {
        var stopped = Stopped(items, policy);
        ExecutionLogger.Info($"SignInItems: 時点={when} サインインのとき自動で動くもの={items.Count} 固定で止まる={stopped.Count} ほかの機器のファイル={NetworkFiles(record).Count}");
        foreach (var i in items)
            ExecutionLogger.Info($"SignInItems: {i.Label} だれの分={i.Owner} プログラム={i.Program} 開くもの={i.File} 固定したとき={(stopped.Contains(i) ? "止まる" : "動く")}");
    }
}
