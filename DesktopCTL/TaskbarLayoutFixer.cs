using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Xml.Linq;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 段階A：タスクバーの作り直し（docs/設計書_全部OFFと記録からの作り直し_v1.md 3章。2026-12-16利用者合意）。
/// 管理者の設定の保存（AdminPolicy.Save。管理者の権限で動く）のたびに、あるべき状態へ揃える。
/// ・固定中：記録した画面のアプリと DesktopCTL・「元の画面に戻す」（--restore）・「すべて閉じる」（--close-all）だけを並べる
///   タスクバーの並びの指定（LayoutModification.xml、PinListPlacement="Replace"）を admin\taskbar に作り、
///   起動アカウントだけのポリシー（HKU\&lt;SID&gt;\Software\Policies\Microsoft\Windows\Explorer の
///   StartLayoutFile・LockedStartLayout）で当てる。起動アカウントがサインインしていなければ、
///   そのアカウントのレジストリ（NTUSER.DAT）を一時的に読み込んで書く。
/// ・解除：権限の解放だけを行う（タスクバーを変えられなくする指定と、サインアウト等を隠す設定を外す）。
///   タスクバーの見た目（並び・検索ボックス・タスクビュー・「元の画面に戻す」）には触れない（2026-12-22利用者決定）。
/// 固定する前の値は policy.json（TaskbarLayout）に残す。
/// </summary>
internal static class TaskbarLayoutFixer
{
    public const string RestoreShortcutName = "元の画面に戻す";
    public const string CloseAllShortcutName = "すべて閉じる";
    // 絵を変えたら名前も変える。同じ名前のままだと、Windows が覚えている前の絵が出ることがある
    // （v1.24 までは Restore.ico、v1.24.16 は CloseAll.ico）。
    // 絵のファイルは、インストーラーが本体の隣へも置く（setup.iss と名前を揃える）。
    internal sealed record OwnButton(string Name, string Argument, string AppUserModelId, string IconResource, string IconFileName);

    /// <summary>DesktopCTL の右に、この順で並べるもの。</summary>
    internal static readonly OwnButton[] OwnButtons =
    {
        new(RestoreShortcutName, StartupRegistration.RestoreArgument, "DesktopCTL.RestoreScreen", "restore.ico", "RestoreScreen.ico"),
        new(CloseAllShortcutName, StartupRegistration.CloseAllArgument, "DesktopCTL.CloseAll", "closeall.ico", "CloseAllScreen.ico")
    };

    private const string PolicySubKey = @"Software\Policies\Microsoft\Windows\Explorer";
    private const string SearchSubKey = @"Software\Microsoft\Windows\CurrentVersion\Search";
    private const string AdvancedSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private const string TaskbandSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband";
    private const string UserExplorerPolicySubKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string UserSystemPolicySubKey = @"Software\Microsoft\Windows\CurrentVersion\Policies\System";
    private const string ProfileListKey =@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    public static string Directory => Path.Combine(AdminPolicy.Directory, "taskbar");
    public static string LayoutPath => Path.Combine(Directory, "LayoutModification.xml");
    private static string PinsDirectory => Path.Combine(Directory, "pins");

    /// <summary>
    /// policy の内容に合わせて揃え、結果（policy.json に残すもの）を返す。例外は投げない。
    /// previous は保存前の policy.json にあった結果（固定する前の値と、書いた先のアカウントを引き継ぐ）。
    /// </summary>
    public static AdminPolicy.TaskbarLayoutState Reconcile(AdminPolicy policy, AdminPolicy.TaskbarLayoutState? previous)
    {
        var state = previous ?? new AdminPolicy.TaskbarLayoutState();
        state.Messages.Clear();
        string? account = policy.ManagedAccount;
        bool apply = policy.StartupFixed && !string.IsNullOrWhiteSpace(account);

        try
        {
            string? sid = apply ? ResolveSid(account!) : null;
            // 書いた先のアカウントが変わった・解除した → 前のアカウントの値を戻す。
            if (state.Applied && state.UserSid != null && (!apply || !string.Equals(state.UserSid, sid, StringComparison.OrdinalIgnoreCase)))
                Remove(state);

            // 固定していないときは、タスクバーにもその絵・ショートカットにも触れない。
            if (!apply)
                return state;

            var profile = RestoreStateStore.Load(AccountStore.ReadPath(account!, AccountStore.RecordFile), RestoreStateStore.SnapshotProfileName);
            if (profile == null || profile.Entries.Count == 0)
            {
                ExecutionLogger.Warn("TaskbarLayout: 記録がないためタスクバーは作り直さない");
                state.Messages.Add("タスクバー：記録がないため、作り直していません。");
                return state;
            }

            string? profilePath = ReadProfilePath(sid!);
            if (profilePath == null)
            {
                ExecutionLogger.Warn($"TaskbarLayout: 起動アカウントのフォルダーがない account={account} sid={sid}");
                state.Messages.Add($"タスクバー：{account} はまだ一度もサインインしていないため、設定できませんでした。");
                return state;
            }

            var pins = BuildLayout(profile, profilePath);
            Apply(state, sid!, account!, profilePath);
            state.Pins = pins;
            ExecutionLogger.Info(
                $"TaskbarLayout: 並びを当てた account={account} sid={sid} file={LayoutPath} " +
                $"pins=[{string.Join(", ", pins)}]");
            state.Messages.Add($"タスクバー：{account} のタスクバーを、記録したアプリと DesktopCTL・「{RestoreShortcutName}」・「{CloseAllShortcutName}」の {pins.Count} 個にし、検索ボックスとタスクビュー、サインアウト・ロック・パスワードの変更を隠します（起動アカウントの画面で保存したときはその場で、ほかは次のサインインから）。");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("TaskbarLayout: タスクバーの設定に失敗", ex);
            state.Messages.Add("タスクバー：設定できませんでした（" + ex.Message + "）");
        }
        return state;
    }

    /// <summary>画面に出す一言。</summary>
    public static string Describe(AdminPolicy? policy)
    {
        var s = policy?.TaskbarLayout;
        return s == null || s.Messages.Count == 0 ? string.Empty : string.Join("\n", s.Messages);
    }

    // ===== 並びの指定（XMLとショートカット） =====

    /// <summary>XMLとショートカットを作り直し、並べたもの（ログ・policy.json 用の「名前=中身」）を返す。</summary>
    private static List<string> BuildLayout(Profile profile, string profilePath)
    {
        DeleteFiles();
        System.IO.Directory.CreateDirectory(PinsDirectory);

        XNamespace ns = "http://schemas.microsoft.com/Start/2014/LayoutModification";
        XNamespace def = "http://schemas.microsoft.com/Start/2014/FullDefaultLayout";
        XNamespace start = "http://schemas.microsoft.com/Start/2014/StartLayout";
        XNamespace tb = "http://schemas.microsoft.com/Start/2014/TaskbarLayout";
        var pinList = new XElement(tb + "TaskbarPinList");
        var described = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string selfPath = Environment.ProcessPath ?? Application.ExecutablePath;
        var startMenu = new Lazy<Dictionary<string, string>>(() => IndexStartMenu(profilePath));

        // エクスプローラーは記録にあるかどうかにかかわらず、いつも先頭に並べる（2026-12-20利用者合意。
        // 記録にエクスプローラーの窓があっても並ばないことがあったため）。記録の中のエクスプローラーは下で重ねない。
        seen.Add("explorer");
        pinList.Add(new XElement(tb + "DesktopApp", new XAttribute("DesktopApplicationID", "Microsoft.Windows.Explorer")));
        described.Add("エクスプローラー=Microsoft.Windows.Explorer");

        // 記録の並び順（StartFormの記録の順）のまま、アプリごとに1つ。
        foreach (var entry in profile.Entries)
        {
            string name = !string.IsNullOrWhiteSpace(entry.ApplicationName) ? entry.ApplicationName : entry.ProcessName;
            // 新しいメモ帳も、ストアアプリとして並べる（実行ファイルを並べると古いメモ帳が開く）。
            if (LaunchKinds.IsWindowsApp(entry) || WindowsApplicationSupport.IsPackagedNotepad(entry))
            {
                if (!seen.Add("aumid:" + entry.AppUserModelId))
                    continue;
                pinList.Add(new XElement(tb + "UWA", new XAttribute("AppUserModelID", entry.AppUserModelId!)));
                described.Add($"{name}=ストアアプリ {entry.AppUserModelId}");
                continue;
            }

            string target = ExpandForAccount(entry.ProcessPath, profilePath);
            if (string.IsNullOrWhiteSpace(target))
                continue;
            if (string.Equals(Path.GetFileName(target), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (!seen.Add("explorer"))
                    continue;
                pinList.Add(new XElement(tb + "DesktopApp", new XAttribute("DesktopApplicationID", "Microsoft.Windows.Explorer")));
                described.Add($"エクスプローラー=Microsoft.Windows.Explorer");
                continue;
            }
            if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(selfPath), StringComparison.OrdinalIgnoreCase))
                continue;

            // アプリのスタートメニューにある正式なショートカットを使う。Windows はインストールされたアプリと
            // 結び付いたものだけを並べ、開いているウインドウとも1つのアイコンにまとめる（v1.05 実機：
            // 自前のショートカットは Edge・Chrome が二重になり、LibreOffice は並ばなかった）。
            string? link = null;
            string? matchedExe = null;
            foreach (var candidate in LaunchCandidates(entry, target))
            {
                if (startMenu.Value.TryGetValue(candidate, out var found))
                {
                    link = found;
                    matchedExe = candidate;
                    break;
                }
            }
            string key = matchedExe ?? target;
            if (!seen.Add("exe:" + key))
                continue;
            if (link == null)
            {
                // スタートメニューにない場合だけ、自前のショートカットにする（並ばない可能性がある）。
                if (!File.Exists(target))
                {
                    ExecutionLogger.Warn($"TaskbarLayout: 実行ファイルがないため並べない name={name} path={target}");
                    continue;
                }
                link = Path.Combine(PinsDirectory, SafeFileName(name) + ".lnk");
                if (File.Exists(link))
                    link = Path.Combine(PinsDirectory, SafeFileName(name) + "_" + seen.Count + ".lnk");
                CreateShortcut(link, target, null, name);
                ExecutionLogger.Warn($"TaskbarLayout: スタートメニューにないため自前のショートカット name={name} path={target}");
            }
            pinList.Add(new XElement(tb + "DesktopApp", new XAttribute("DesktopApplicationLinkPath", link)));
            described.Add($"{name}={link}");
        }

        // 画面を開く通常の DesktopCTL。利用者のアカウントから「管理者指定起動」で解除する入口
        // （2026-12-17利用者合意。v1.08 実機：「元の画面に戻す」だけでは画面を開けず解除できなかった）。
        // 絵は実行ファイルではなく、同梱の絵を admin\taskbar に置いて指す（実行ファイルを指すと黒い四角になった。v1.06 実機）。
        string? iconPath = WriteIcon();
        if (!startMenu.Value.TryGetValue(Path.GetFullPath(selfPath), out var selfLink))
        {
            selfLink = Path.Combine(PinsDirectory, "DesktopCTL.lnk");
            CreateShortcut(selfLink, selfPath, null, "DesktopCTL", iconPath);
            ExecutionLogger.Warn($"TaskbarLayout: スタートメニューに DesktopCTL がないため自前のショートカット path={selfPath}");
        }
        pinList.Add(new XElement(tb + "DesktopApp", new XAttribute("DesktopApplicationLinkPath", selfLink)));
        described.Add($"DesktopCTL={selfLink}");

        // 最後に「元の画面に戻す」「すべて閉じる」。起動アカウントのスタートメニューに置いて指す（ほかのアカウントには出ない）。
        // 通常の DesktopCTL と同じ実行ファイルを指すため、別のアプリの印（AppUserModelID）を付けて1つにまとめられないようにする。
        foreach (var button in OwnButtons)
        {
            string buttonLink = OwnShortcutPath(profilePath, button);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(buttonLink)!);
            // 絵は DesktopCTL 本体と見分けられるよう、別の絵にする。置けなければ本体と同じ絵。
            // admin は新規インストールで消えて、残ったピン留めの絵が割れるため、インストーラーが毎回置く本体の隣の絵を指す
            // （2026-12-26 標準_A 実機。プロファイルを初期化せずに入れなおしたとき）。
            string installedIcon = Path.Combine(Path.GetDirectoryName(selfPath)!, button.IconFileName);
            string? buttonIconPath = File.Exists(installedIcon)
                ? installedIcon
                : WriteIcon(button.IconResource, button.IconFileName) ?? iconPath;
            CreateShortcut(buttonLink, selfPath, button.Argument, button.Name, buttonIconPath);
            try { ShortcutAppId.Set(buttonLink, button.AppUserModelId); }
            catch (Exception ex) { ExecutionLogger.Warn($"TaskbarLayout: 「{button.Name}」に印を付けられない error={ex.Message}"); }
            pinList.Add(new XElement(tb + "DesktopApp", new XAttribute("DesktopApplicationLinkPath", buttonLink)));
            described.Add($"{button.Name}={buttonLink}（{selfPath} {button.Argument}）");
        }

        var doc = new XDocument(
            new XDeclaration("1.0", "utf-8", null),
            new XElement(ns + "LayoutModificationTemplate",
                new XAttribute(XNamespace.Xmlns + "defaultlayout", def),
                new XAttribute(XNamespace.Xmlns + "start", start),
                new XAttribute(XNamespace.Xmlns + "taskbar", tb),
                new XAttribute("Version", "1"),
                new XElement(ns + "CustomTaskbarLayoutCollection",
                    new XAttribute("PinListPlacement", "Replace"),
                    new XElement(def + "TaskbarLayout", pinList))));
        using (var writer = new StreamWriter(LayoutPath, false, new UTF8Encoding(false)))
            doc.Save(writer);
        return described;
    }

    /// <summary>起動アカウントのスタートメニューに置く「元の画面に戻す」「すべて閉じる」。</summary>
    internal static string OwnShortcutPath(string profilePath, OwnButton button) =>
        Path.Combine(UserProgramsDirectory(profilePath), button.Name + ".lnk");

    private static string UserProgramsDirectory(string profilePath) =>
        Path.Combine(profilePath, @"AppData\Roaming\Microsoft\Windows\Start Menu\Programs");

    /// <summary>
    /// 記録したアプリを、スタートメニューのショートカットが指す実行ファイルの候補にする。
    /// LibreOffice は中の部品（soffice.bin）が記録されるため、ウインドウの題名から Calc 等の入口へ置き換える。
    /// </summary>
    private static IEnumerable<string> LaunchCandidates(ProfileEntry entry, string target)
    {
        yield return target;
        if (!string.Equals(Path.GetFileName(target), "soffice.bin", StringComparison.OrdinalIgnoreCase))
            yield break;
        string dir = Path.GetDirectoryName(target)!;
        string title = entry.CapturedWindowTitle ?? string.Empty;
        foreach (var (module, exe) in new[]
                 {
                     ("Calc", "scalc.exe"), ("Writer", "swriter.exe"), ("Impress", "simpress.exe"),
                     ("Draw", "sdraw.exe"), ("Math", "smath.exe"), ("Base", "sbase.exe")
                 })
        {
            if (title.Contains("LibreOffice " + module, StringComparison.OrdinalIgnoreCase))
                yield return Path.Combine(dir, exe);
        }
        yield return Path.Combine(dir, "soffice.exe");
    }

    /// <summary>
    /// スタートメニュー（全アカウント共通と起動アカウントの分）のショートカットを、指す実行ファイルで引けるようにする。
    /// セーフモード用など引数で別の動きをするものは使わない。
    /// </summary>
    private static Dictionary<string, string> IndexStartMenu(string profilePath)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null)
            return index;
        dynamic shell = Activator.CreateInstance(shellType)!;
        foreach (var folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms),
                     UserProgramsDirectory(profilePath)
                 })
        {
            if (string.IsNullOrEmpty(folder) || !System.IO.Directory.Exists(folder))
                continue;
            IEnumerable<string> files;
            try { files = System.IO.Directory.EnumerateFiles(folder, "*.lnk", SearchOption.AllDirectories).ToList(); }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"TaskbarLayout: スタートメニューを読めない folder={folder} error={ex.Message}");
                continue;
            }
            foreach (var file in files)
            {
                if (OwnButtons.Any(b => string.Equals(Path.GetFileNameWithoutExtension(file), b.Name, StringComparison.OrdinalIgnoreCase)))
                    continue;
                try
                {
                    dynamic lnk = shell.CreateShortcut(file);
                    string targetPath = lnk.TargetPath;
                    string arguments = lnk.Arguments;
                    if (string.IsNullOrWhiteSpace(targetPath) || arguments.Contains("safe-mode", StringComparison.OrdinalIgnoreCase))
                        continue;
                    index.TryAdd(Path.GetFullPath(targetPath), file);
                }
                catch (Exception ex)
                {
                    // 読めないショートカットは使わない。
                    ExecutionLogger.Irregular($"TaskbarLayout ショートカットを読めない file={file}", "読める", ex.Message,
                        "使わずに飛ばす（タスクバーに出ないことがある）");
                }
            }
        }
        ExecutionLogger.Info($"TaskbarLayout: スタートメニューのショートカット {index.Count} 件を確認");
        return index;
    }

    /// <summary>
    /// 起動アカウントのタスクバーに残っている「元の画面に戻す」「すべて閉じる」の絵の状態。ピン留めがなければ null。
    /// 絵のファイルがないと、白い書類の絵になる。
    /// </summary>
    internal static (string Icon, bool Exists)? ReadPinnedIcon(string profilePath, OwnButton button)
    {
        string folder = Path.Combine(profilePath, @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        // File.Exists は読む権限がなくても「ない」と答えるため、一覧を読んで見分ける（権限がなければ例外）。
        string? link;
        try { link = System.IO.Directory.EnumerateFiles(folder, button.Name + ".lnk").FirstOrDefault(); }
        catch (DirectoryNotFoundException) { return null; }
        if (link == null)
            return null;
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("ショートカットを読む部品を使えない");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(link);
        string location = shortcut.IconLocation;
        int comma = location.LastIndexOf(',');
        string icon = Environment.ExpandEnvironmentVariables(comma >= 0 ? location[..comma] : location);
        if (icon.Length == 0)
            icon = shortcut.TargetPath;
        return (icon, File.Exists(icon));
    }

    private static void DeleteFiles()
    {
        if (!System.IO.Directory.Exists(Directory))
            return;

        // 絵（.ico）だけは残す。解除してもピン留めの「元の画面に戻す」は残って使えるため、
        // 絵まで消すと白い書類の絵になる（2026-12-20 標準_A 実機、v1.23）。
        foreach (var folder in System.IO.Directory.GetDirectories(Directory))
            System.IO.Directory.Delete(folder, recursive: true);
        int kept = 0;
        foreach (var file in System.IO.Directory.GetFiles(Directory))
        {
            if (string.Equals(Path.GetExtension(file), ".ico", StringComparison.OrdinalIgnoreCase))
                kept++;
            else
                File.Delete(file);
        }
        ExecutionLogger.Info($"TaskbarLayout: 並びの指定を消した dir={Directory} 残した絵={kept}");
    }

    /// <summary>同梱の絵を admin\taskbar に置く。置けなければnull（呼び出し側で代わりの絵を使う）。</summary>
    private static string? WriteIcon(string resourceName = "app.ico", string fileName = "DesktopCTL.ico")
    {
        try
        {
            string path = Path.Combine(Directory, fileName);
            using var stream = typeof(TaskbarLayoutFixer).Assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException("同梱の絵がない");
            using (var file = File.Create(path))
                stream.CopyTo(file);
            return path;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"TaskbarLayout: 絵を置けない name={fileName} error={ex.Message}");
            return null;
        }
    }

    private static void CreateShortcut(string path, string target, string? arguments, string description, string? iconPath = null)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("ショートカットを作る部品を使えません。");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(path);
        shortcut.TargetPath = target;
        if (arguments != null)
            shortcut.Arguments = arguments;
        shortcut.WorkingDirectory = Path.GetDirectoryName(target);
        shortcut.IconLocation = (iconPath ?? target) + ",0";
        shortcut.Description = description;
        shortcut.Save();
    }

    /// <summary>ショートカットにアプリの印（System.AppUserModel.ID）を書く。</summary>
    private static class ShortcutAppId
    {
        private static readonly Guid ShellLinkClsid = new("00021401-0000-0000-C000-000000000046");
        private static readonly PropertyKey AppUserModelIdKey = new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

        public static void Set(string linkPath, string appId)
        {
            object link = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellLinkClsid)!)!;
            try
            {
                var file = (IPersistFile)link;
                file.Load(linkPath, 2 /* STGM_READWRITE */);
                var store = (IPropertyStore)link;
                var value = new PropVariant { vt = 31 /* VT_LPWSTR */, pointer = Marshal.StringToCoTaskMemUni(appId) };
                try
                {
                    var key = AppUserModelIdKey;
                    Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value));
                    Marshal.ThrowExceptionForHR(store.Commit());
                }
                finally
                {
                    Marshal.FreeCoTaskMem(value.pointer);
                }
                file.Save(linkPath, true);
            }
            finally
            {
                Marshal.ReleaseComObject(link);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid fmtid;
            public uint pid;
            public PropertyKey(Guid f, uint p) { fmtid = f; pid = p; }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PropVariant
        {
            public ushort vt;
            public ushort r1, r2, r3;
            public IntPtr pointer;
            public IntPtr extra;
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }

        [ComImport, Guid("0000010b-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPersistFile
        {
            void GetClassID(out Guid classId);
            [PreserveSig] int IsDirty();
            void Load([MarshalAs(UnmanagedType.LPWStr)] string fileName, uint mode);
            void Save([MarshalAs(UnmanagedType.LPWStr)] string fileName, [MarshalAs(UnmanagedType.Bool)] bool remember);
            void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string fileName);
            void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string fileName);
        }
    }

    private static string SafeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 ? "app" : cleaned;
    }

    /// <summary>記録の %LOCALAPPDATA% 等を、管理者ではなく起動アカウントのフォルダーへ展開する。</summary>
    internal static string ExpandForAccount(string path, string profilePath)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        foreach (var (token, sub) in new[]
                 {
                     ("%LOCALAPPDATA%", @"AppData\Local"),
                     ("%APPDATA%", @"AppData\Roaming"),
                     ("%USERPROFILE%", "")
                 })
        {
            if (path.StartsWith(token, StringComparison.OrdinalIgnoreCase))
                return Path.Combine(profilePath, sub) + path.Substring(token.Length);
        }
        return Environment.ExpandEnvironmentVariables(path);
    }

    // ===== 起動アカウントのポリシー =====

    internal static string ResolveSid(string account) =>
        new NTAccount(Environment.MachineName, account).Translate(typeof(SecurityIdentifier)).Value;

    internal static string? ReadProfilePath(string sid)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(ProfileListKey + "\\" + sid);
        var raw = key?.GetValue("ProfileImagePath") as string;
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var path = Environment.ExpandEnvironmentVariables(raw);
        return File.Exists(Path.Combine(path, "NTUSER.DAT")) ? path : null;
    }

    private static void Apply(AdminPolicy.TaskbarLayoutState state, string sid, string account, string profilePath)
    {
        WithUserHive(sid, profilePath, root =>
        {
            // インストーラーの初期化で見分けるための印（解除では外さない）。
            DesktopCtlMarks.SetAccount(root);
            using var key = root.CreateSubKey(PolicySubKey, writable: true)
                ?? throw new InvalidOperationException("起動アカウントのポリシーを開けません。");
            if (!state.Applied)
            {
                state.OriginalStartLayoutFile = key.GetValue("StartLayoutFile", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                state.OriginalLockedStartLayout = key.GetValue("LockedStartLayout") as int?;
                ExecutionLogger.Info(
                    $"TaskbarLayout: 固定する前の値 StartLayoutFile={state.OriginalStartLayoutFile ?? "(なし)"} " +
                    $"LockedStartLayout={state.OriginalLockedStartLayout?.ToString() ?? "(なし)"}");
            }
            key.SetValue("StartLayoutFile", LayoutPath, RegistryValueKind.ExpandString);
            key.SetValue("LockedStartLayout", 1, RegistryValueKind.DWord);

            // 検索ボックスとタスクビューのボタンを隠す（スタートボタンは消せない）。
            using (var search = root.CreateSubKey(SearchSubKey, writable: true))
            using (var advanced = root.CreateSubKey(AdvancedSubKey, writable: true))
            {
                search?.SetValue("SearchboxTaskbarMode", 0, RegistryValueKind.DWord);
                advanced?.SetValue("ShowTaskViewButton", 0, RegistryValueKind.DWord);
            }

            // Ctrl+Alt+Del の画面とスタートメニューから「サインアウト」「ロック」「パスワードの変更」を隠す
            // （2026-12-17利用者合意。サインアウトやロックからほかのアカウントへ移れてしまうため。シャットダウン・再起動は残す）。
            using (var explorerPolicy = root.CreateSubKey(UserExplorerPolicySubKey, writable: true))
            using (var systemPolicy = root.CreateSubKey(UserSystemPolicySubKey, writable: true))
            {
                if (!state.Applied)
                {
                    state.OriginalNoLogoff = explorerPolicy?.GetValue("NoLogoff") as int?;
                    state.OriginalDisableLockWorkstation = systemPolicy?.GetValue("DisableLockWorkstation") as int?;
                    state.OriginalDisableChangePassword = systemPolicy?.GetValue("DisableChangePassword") as int?;
                    ExecutionLogger.Info(
                        $"TaskbarLayout: 固定する前の値 NoLogoff={state.OriginalNoLogoff?.ToString() ?? "(なし)"} " +
                        $"DisableLockWorkstation={state.OriginalDisableLockWorkstation?.ToString() ?? "(なし)"} " +
                        $"DisableChangePassword={state.OriginalDisableChangePassword?.ToString() ?? "(なし)"}");
                }
                explorerPolicy?.SetValue("NoLogoff", 1, RegistryValueKind.DWord);
                systemPolicy?.SetValue("DisableLockWorkstation", 1, RegistryValueKind.DWord);
                systemPolicy?.SetValue("DisableChangePassword", 1, RegistryValueKind.DWord);
                ExecutionLogger.Info("TaskbarLayout: サインアウト・ロック・パスワードの変更を隠した");
            }

            // 今のピン留め（利用者が並べたものとして残る Copilot 等）を消し、次のサインインで指定だけから作り直させる。
            ResetPins(root, profilePath);
        });
        state.Applied = true;
        state.UserSid = sid;
        state.Account = account;
    }

    private static void Remove(AdminPolicy.TaskbarLayoutState state)
    {
        string sid = state.UserSid!;
        string? profilePath = ReadProfilePath(sid);
        bool signedIn;
        using (var loaded = Registry.Users.OpenSubKey(sid))
            signedIn = loaded != null;
        if (profilePath == null && !signedIn)
        {
            ExecutionLogger.Warn($"TaskbarLayout: 戻す先のアカウントが見つからない sid={sid} → 記録だけ消す");
        }
        else
        {
            WithUserHive(sid, profilePath, root =>
            {
                using var key = root.OpenSubKey(PolicySubKey, writable: true);
                if (key == null)
                    return;
                if (state.OriginalStartLayoutFile == null)
                    key.DeleteValue("StartLayoutFile", throwOnMissingValue: false);
                else
                    key.SetValue("StartLayoutFile", state.OriginalStartLayoutFile, RegistryValueKind.ExpandString);
                if (state.OriginalLockedStartLayout == null)
                    key.DeleteValue("LockedStartLayout", throwOnMissingValue: false);
                else
                    key.SetValue("LockedStartLayout", state.OriginalLockedStartLayout.Value, RegistryValueKind.DWord);

                using (var explorerPolicy = root.OpenSubKey(UserExplorerPolicySubKey, writable: true))
                    RestoreDword(explorerPolicy, "NoLogoff", state.OriginalNoLogoff);
                using (var systemPolicy = root.OpenSubKey(UserSystemPolicySubKey, writable: true))
                {
                    RestoreDword(systemPolicy, "DisableLockWorkstation", state.OriginalDisableLockWorkstation);
                    RestoreDword(systemPolicy, "DisableChangePassword", state.OriginalDisableChangePassword);
                }
                ExecutionLogger.Info("TaskbarLayout: サインアウト・ロック・パスワードの変更を固定する前の設定に戻した");

                // ピン留め・検索ボックス・タスクビューには触れない（2026-12-22利用者決定）。固定したときのまま残る。
            });
            // 以前の版が作った、固定する前のピン留めの控えが残っていれば消す（もう使わない）。
            if (System.IO.Directory.Exists(BackupDirectory))
                System.IO.Directory.Delete(BackupDirectory, recursive: true);
            ExecutionLogger.Info(
                $"TaskbarLayout: 固定する前の値へ戻した account={state.Account} sid={sid} " +
                $"StartLayoutFile={state.OriginalStartLayoutFile ?? "(消した)"} " +
                $"LockedStartLayout={state.OriginalLockedStartLayout?.ToString() ?? "(消した)"}");
            state.Messages.Add($"タスクバー：{state.Account} のタスクバーを変えられるようにしました（見た目は固定したときのままです）。");
        }
        state.Applied = false;
        state.UserSid = null;
        state.Account = null;
        state.OriginalStartLayoutFile = null;
        state.OriginalLockedStartLayout = null;
        state.OriginalNoLogoff = null;
        state.OriginalDisableLockWorkstation = null;
        state.OriginalDisableChangePassword = null;
        state.Pins.Clear();
    }

    private static void RestoreDword(RegistryKey? key, string name, int? original)
    {
        if (key == null)
            return;
        if (original == null)
            key.DeleteValue(name, throwOnMissingValue: false);
        else
            key.SetValue(name, original.Value, RegistryValueKind.DWord);
    }

    /// <summary>
    /// タスクバーのピン留めの記録（Taskband）と、ピン留めのショートカットを消す。次のサインインで
    /// Windows が指定（固定中）または標準の並び（解除後）から作り直す。
    /// </summary>
    private static void ResetPins(RegistryKey root, string? profilePath)
    {
        using (var taskband = root.OpenSubKey(TaskbandSubKey, writable: true))
        {
            if (taskband != null)
            {
                foreach (var name in new[]
                         {
                             "Favorites", "FavoritesResolve", "FavoritesChanges", "FavoritesRemovedChanges",
                             "FavoritesVersion", "LayoutXMLLastModified"
                         })
                    taskband.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        int deleted = 0;
        if (profilePath != null)
        {
            string pinned = Path.Combine(profilePath, @"AppData\Roaming\Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
            if (System.IO.Directory.Exists(pinned))
            {
                foreach (var file in System.IO.Directory.EnumerateFiles(pinned, "*.lnk"))
                {
                    try { File.Delete(file); deleted++; }
                    catch (Exception ex) { ExecutionLogger.Warn($"TaskbarLayout: ピン留めを消せない file={file} error={ex.Message}"); }
                }
            }
        }
        ExecutionLogger.Info($"TaskbarLayout: 今のピン留めを消した（次のサインインで作り直す） shortcuts={deleted}");
    }

    // ===== 以前の版の、固定する前のピン留めの控え（admin\taskbar_original。もう使わず、解除で消す） =====

    private static string BackupDirectory => Path.Combine(AdminPolicy.Directory, "taskbar_original");

    /// <summary>
    /// 起動アカウントのレジストリ（HKU\&lt;SID&gt;）で action を行う。サインインしていなければ
    /// NTUSER.DAT を一時的に読み込み、終わったら外す。
    /// </summary>
    internal static void WithUserHive(string sid, string? profilePath, Action<RegistryKey> action)
    {
        using (var loaded = Registry.Users.OpenSubKey(sid, writable: true))
        {
            if (loaded != null)
            {
                action(loaded);
                return;
            }
        }

        if (profilePath == null)
            throw new InvalidOperationException("起動アカウントのフォルダーが見つかりません。");
        string tempName = "DesktopCTL_" + sid;
        string hiveFile = Path.Combine(profilePath, "NTUSER.DAT");
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeBackupPrivilege");
        int rc = RegLoadKey(HkeyUsers, tempName, hiveFile);
        if (rc != 0)
            throw new InvalidOperationException($"起動アカウントのレジストリを読み込めません（{rc}）。");
        ExecutionLogger.Info($"TaskbarLayout: サインインしていないためレジストリを一時的に読み込んだ file={hiveFile}");
        try
        {
            using var root = Registry.Users.OpenSubKey(tempName, writable: true)
                ?? throw new InvalidOperationException("読み込んだレジストリを開けません。");
            action(root);
        }
        finally
        {
            // 開いていた鍵が残っていると外せないため、先に後始末させる。
            GC.Collect();
            GC.WaitForPendingFinalizers();
            rc = RegUnLoadKey(HkeyUsers, tempName);
            if (rc != 0)
                ExecutionLogger.Warn($"TaskbarLayout: 読み込んだレジストリを外せなかった rc={rc} name={tempName}");
        }
    }

    // ===== Windows の呼び出し =====

    private static readonly IntPtr HkeyUsers = new(unchecked((int)0x80000003));

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegLoadKey(IntPtr hKey, string subKey, string file);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegUnLoadKey(IntPtr hKey, string subKey);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, int length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static void EnablePrivilege(string name)
    {
        const int TokenAdjustPrivileges = 0x20;
        const int TokenQuery = 0x8;
        const int SePrivilegeEnabled = 0x2;
        if (!OpenProcessToken(GetCurrentProcess(), TokenAdjustPrivileges | TokenQuery, out var token))
            throw new InvalidOperationException($"権限を確認できません（{Marshal.GetLastWin32Error()}）。");
        try
        {
            if (!LookupPrivilegeValue(null, name, out long luid))
                throw new InvalidOperationException($"権限 {name} を確認できません（{Marshal.GetLastWin32Error()}）。");
            var tp = new TokenPrivileges { Count = 1, Luid = luid, Attributes = SePrivilegeEnabled };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                throw new InvalidOperationException($"権限 {name} を有効にできません（{Marshal.GetLastWin32Error()}）。");
        }
        finally
        {
            CloseHandle(token);
        }
    }
}
