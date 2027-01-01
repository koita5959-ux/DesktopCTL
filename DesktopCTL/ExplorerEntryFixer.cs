using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// エクスプローラーの左の一覧（多くのアプリの保存の画面にも出る）に、「{アカウント名}_共有」を出す（2026-12-31利用者合意）。
/// 作業と保存は共有が先、次にデスクトップ、という誘導を、Windows の正式な仕組み（OneDrive などが自分の場所を出すときと同じもの）で行う。
/// 手でのピン留めと同じ専用のファイルへは書かない（あとから確実に外せないため）。
/// ・場所の中身（名前・行き先）は HKLM。利用者は変えられず、外すときも確実に消せる
/// ・起動アカウントのレジストリには「一覧に出す」と「デスクトップには絵を出さない」の印だけを書く
/// ・どちらも DesktopCTL だけの番号（Id）の中なので、前の値を控えずに、消せば元へ戻る
/// ・「管理者指定起動」をしたとき（固定の前の準備。2027-01-01利用者）と固定中に出し、固定の解除・初期化で消す。共有フォルダーと中身には触れない
/// 管理者の権限で動く保存（AdminPolicy.Save）から呼ぶ。例外は投げず、結果に残す。
/// </summary>
internal static class ExplorerEntryFixer
{
    public const string MarksKey = DesktopCtlMarks.MachineKey + @"\ExplorerEntry";
    internal const string Id = "{B6A0C9D2-5E37-4F1B-9C84-2D7E61A3F508}";
    internal const string ClassKey = @"SOFTWARE\Classes\CLSID\" + Id;
    private const string Explorer = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
    internal const string ListKey = Explorer + @"\Desktop\NameSpace\" + Id;
    internal static readonly string[] HideKeys = { Explorer + @"\HideDesktopIcons\NewStartPanel", Explorer + @"\HideDesktopIcons\ClassicStartMenu" };

    // 試しでは別の場所へ向ける。
    internal static Func<RegistryView, RegistryKey> OpenMachine = view => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
    internal static Action<string, string?, Action<RegistryKey>> WithHive = TaskbarLayoutFixer.WithUserHive;

    /// <summary>64ビットと32ビットのアプリで見る所が違うため、両方に書く。</summary>
    private static readonly RegistryView[] Views = { RegistryView.Registry64, RegistryView.Registry32 };

    /// <summary>固定中に、一覧に出しておく共有フォルダー。固定していないときは null。</summary>
    internal static AdminPolicy.SharedFolderEntry? Wanted(AdminPolicy policy) =>
        !policy.StartupFixed || string.IsNullOrWhiteSpace(policy.ManagedAccount) ? null
            : policy.SharedFolder?.Folders.FirstOrDefault(f => f.Ready && string.Equals(f.Account, policy.ManagedAccount, StringComparison.OrdinalIgnoreCase));

    private static List<string> ReadMarks()
    {
        using var machine = OpenMachine(RegistryView.Registry64);
        using var key = machine.OpenSubKey(MarksKey);
        return key?.GetValueNames().Where(n => n.Length > 0).ToList() ?? new();
    }

    private static void SetMark(string sid, bool on)
    {
        using var machine = OpenMachine(RegistryView.Registry64);
        using var key = machine.CreateSubKey(MarksKey, writable: true) ?? throw new InvalidOperationException("印を書けません。");
        if (on) key.SetValue(sid, 1, RegistryValueKind.DWord);
        else key.DeleteValue(sid, throwOnMissingValue: false);
    }

    /// <summary>
    /// 保存のたびに、今の決まりへ揃える。うまくいかなかったことだけを、文で返す。
    /// 固定する前の保存（releasing でも固定でもない）では、準備のために出したものを残す。
    /// </summary>
    public static List<string> Reconcile(AdminPolicy policy, bool releasing)
    {
        var messages = new List<string>();
        if (!policy.StartupFixed && !releasing) return messages;
        try
        {
            var wanted = Wanted(policy);
            string? sid = wanted != null ? TaskbarLayoutFixer.ResolveSid(policy.ManagedAccount!) : null;
            foreach (var other in ReadMarks().Where(s => !s.Equals(sid, StringComparison.OrdinalIgnoreCase)))
                Hide(other);
            if (wanted != null)
                Show(sid!, wanted.ShareName, wanted.Path);
            else
                RemoveClass();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("ExplorerEntry: 揃えられなかった", ex);
            messages.Add("× エクスプローラーの左の一覧の「共有」を揃えられませんでした（デスクトップの入口は使えます）：" + ex.Message);
        }
        return messages;
    }

    /// <summary>初期化・アンインストール用。印をたどって、すべて消す。</summary>
    public static (bool Ok, string Message) RemoveAll()
    {
        var marks = ReadMarks();
        var failed = new List<string>();
        foreach (var sid in marks)
        {
            try { Hide(sid); }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"ExplorerEntry: 消せなかった sid={sid}", ex);
                failed.Add("消せませんでした：" + ex.Message);
            }
        }
        // 中身を先に消しておけば、アカウントの側の印が残っていても一覧には出ない。
        bool had = RemoveClass();
        return (failed.Count == 0, failed.Count > 0 ? string.Join(" ", failed.Distinct())
            : marks.Count > 0 || had ? "一覧から消しました（共有フォルダーは残っています）。" : "書いたものはありません。");
    }

    /// <summary>このアカウントにだけ出す。中身（名前・行き先）はPCに1組のため、ほかのアカウントに出ていれば先に消す。</summary>
    internal static void ShowOnly(string sid, string name, string folder)
    {
        foreach (var other in ReadMarks().Where(s => !s.Equals(sid, StringComparison.OrdinalIgnoreCase)))
            Hide(other);
        Show(sid, name, folder);
    }

    internal static void Show(string sid, string name, string folder)
    {
        foreach (var view in Views)
        {
            using var machine = OpenMachine(view);
            using var root = machine.CreateSubKey(ClassKey, writable: true) ?? throw new InvalidOperationException("一覧に出す場所を書けません。");
            WriteClass(root, name, folder);
        }
        SetMark(sid, true);
        WithHive(sid, TaskbarLayoutFixer.ReadProfilePath(sid), user =>
        {
            // デスクトップに絵を出さない印を先に書く（デスクトップには、ショートカットの入口がもうあるため）。
            foreach (var path in HideKeys)
            {
                using var hide = user.CreateSubKey(path, writable: true);
                hide.SetValue(Id, 1, RegistryValueKind.DWord);
            }
            using var list = user.CreateSubKey(ListKey, writable: true);
            list.SetValue(null, name);
        });
        ExecutionLogger.Info($"ExplorerEntry: 一覧に出した name={name} folder={folder} sid={sid}");
    }

    /// <summary>Windows の決まった形（フォルダーを1つ指す場所）。</summary>
    internal static void WriteClass(RegistryKey root, string name, string folder)
    {
        void Sub(string path, Action<RegistryKey> write)
        {
            using var key = root.CreateSubKey(path, writable: true);
            write(key);
        }
        root.SetValue(null, name);
        root.SetValue("System.IsPinnedToNameSpaceTree", 1, RegistryValueKind.DWord);
        root.SetValue("SortOrderIndex", 0x42, RegistryValueKind.DWord);
        Sub("DefaultIcon", k => k.SetValue(null, @"%SystemRoot%\system32\imageres.dll,-3", RegistryValueKind.ExpandString));
        Sub("InProcServer32", k => k.SetValue(null, @"%SystemRoot%\system32\shell32.dll", RegistryValueKind.ExpandString));
        Sub("Instance", k => k.SetValue("CLSID", "{0E5AAE11-A475-4c5b-AB00-C66DE400274E}"));
        Sub(@"Instance\InitPropertyBag", k =>
        {
            k.SetValue("Attributes", 0x11, RegistryValueKind.DWord);
            k.SetValue("TargetFolderPath", folder, RegistryValueKind.String);
        });
        Sub("ShellFolder", k =>
        {
            k.SetValue("FolderValueFlags", 0x28, RegistryValueKind.DWord);
            k.SetValue("Attributes", unchecked((int)0xF080004D), RegistryValueKind.DWord);
        });
    }

    internal static void Hide(string sid)
    {
        string? profile = TaskbarLayoutFixer.ReadProfilePath(sid);
        bool gone;
        using (var loaded = Registry.Users.OpenSubKey(sid)) gone = profile == null && loaded == null;
        if (gone)
            ExecutionLogger.Info($"ExplorerEntry: アカウントがないため、印だけ消す sid={sid}");
        else
            WithHive(sid, profile, user =>
            {
                user.DeleteSubKeyTree(ListKey, throwOnMissingSubKey: false);
                foreach (var path in HideKeys)
                {
                    using var hide = user.OpenSubKey(path, writable: true);
                    hide?.DeleteValue(Id, throwOnMissingValue: false);
                }
            });
        SetMark(sid, false);
        ExecutionLogger.Info($"ExplorerEntry: 一覧から消した sid={sid}");
    }

    private static bool RemoveClass()
    {
        bool had = false;
        foreach (var view in Views)
        {
            using var machine = OpenMachine(view);
            using (var key = machine.OpenSubKey(ClassKey)) if (key == null) continue;
            machine.DeleteSubKeyTree(ClassKey, throwOnMissingSubKey: false);
            had = true;
        }
        return had;
    }

    /// <summary>設定の照合用。</summary>
    public static string State(string sid)
    {
        using var machine = OpenMachine(RegistryView.Registry64);
        using var root = machine.OpenSubKey(ClassKey);
        using var user = Registry.Users.OpenSubKey(sid) ?? throw new InvalidOperationException("起動アカウントがサインインしていない");
        using var list = user.OpenSubKey(ListKey);
        return (root != null, list != null) switch { (true, true) => "ある", (false, false) => "ない", _ => "片方だけある" };
    }
}
