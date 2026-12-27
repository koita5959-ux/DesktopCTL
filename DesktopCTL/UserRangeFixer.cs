using System.Text.Json;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 「仕事の範囲」のうち、サイト・ダウンロード・USBメモリーの止め方（docs/企画_仕事の範囲/設計企画書.md 5-2・5-3）。
/// 起動アカウントのレジストリへだけ書き、固定の解除・試しの終わり・初期化で外す。
/// ・書いたもの（場所・名前・値）を印に残し、外すときは、今も同じ値のものだけを消す
/// ・DesktopCTL の印のない値が同じ所にあれば、触れずに「ほかの管理の設定があります」と返す
/// ・印は HKLM に置く。起動アカウントのレジストリに置くと、利用者が自分で消せて、外せなくなるため
/// 管理者の権限で動く保存（AdminPolicy.Save）から呼ぶ。例外は投げず、結果に残す。
/// </summary>
internal static class UserRangeFixer
{
    public const string MarksKey = DesktopCtlMarks.MachineKey + @"\UserRange";
    private const string Usb = @"Software\Policies\Microsoft\Windows\RemovableStorageDevices\{53f5630d-b6bf-11d0-94f2-00a0c91efb8b}";
    private static readonly (string Name, string Key)[] Browsers =
    {
        ("Google Chrome", @"Software\Policies\Google\Chrome"), ("Microsoft Edge", @"Software\Policies\Microsoft\Edge")
    };

    /// <summary>書く値1つ。Group は、画面に出す名前（同じ組は、まとめて書くかまとめて見送る）。</summary>
    internal sealed record Entry(string Group, string Key, string Name, string Text, bool IsNumber)
    {
        /// <summary>この鍵の中は、丸ごと1つの設定（番号の付いた一覧）か。</summary>
        public bool IsList => !IsNumber;
        public object Value => IsNumber ? int.Parse(Text) : Text;
    }

    // 試しでは別の場所へ向ける。
    internal static Func<bool, RegistryKey?> OpenMarks = writable =>
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return writable ? root.CreateSubKey(MarksKey, writable: true) : root.OpenSubKey(MarksKey);
    };
    internal static Action<string, string?, Action<RegistryKey>> WithHive = TaskbarLayoutFixer.WithUserHive;
    internal static Func<RegistryKey> OpenMachine = () => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    internal static Dictionary<string, List<Entry>> ReadMarks()
    {
        var result = new Dictionary<string, List<Entry>>(StringComparer.OrdinalIgnoreCase);
        using var key = OpenMarks(false);
        foreach (var sid in key?.GetValueNames() ?? Array.Empty<string>())
            if (key!.GetValue(sid) is string json && JsonSerializer.Deserialize<List<Entry>>(json) is { } entries)
                result[sid] = entries;
        return result;
    }

    private static void WriteMarks(string sid, List<Entry> entries)
    {
        using var key = OpenMarks(true) ?? throw new InvalidOperationException("印を書けません。");
        if (entries.Count == 0) key.DeleteValue(sid, throwOnMissingValue: false);
        else key.SetValue(sid, JsonSerializer.Serialize(entries), RegistryValueKind.String);
    }

    /// <summary>決めた内容から、書く値を作る。</summary>
    internal static List<Entry> Wanted(AdminPolicy policy)
    {
        var result = new List<Entry>();
        var others = policy.RangeRows.FirstOrDefault(r => r.Kind == AdminPolicy.Prohibition.KindOtherSites);
        foreach (var (name, key) in Browsers)
        {
            if (others != null)
            {
                string group = $"{name} のサイト";
                // 「*」は、ブラウザーの中のページやPCの中の PDF まで止める版があるため使わない。
                result.Add(new(group, key + @"\URLBlocklist", "1", "http://*", false));
                result.Add(new(group, key + @"\URLBlocklist", "2", "https://*", false));
                result.AddRange(others.Except.Select((host, i) => new Entry(group, key + @"\URLAllowlist", $"{i + 1}", host, false)));
            }
            if (!policy.Range.CanDownload)
                result.Add(new($"{name} のダウンロード", key, "DownloadRestrictions", "3", true));
        }
        if (!policy.Range.CanUseUsb)
        {
            result.Add(new("USBメモリーなど", Usb, "Deny_Read", "1", true));
            result.Add(new("USBメモリーなど", Usb, "Deny_Write", "1", true));
        }
        return result;
    }

    /// <summary>保存のたびに、書いてあるものを今の決まりへ揃える。結果の文を返す。</summary>
    public static List<string> Reconcile(AdminPolicy policy)
    {
        var messages = new List<string>();
        try
        {
            var wanted = policy.IsRangeActive ? Wanted(policy) : new List<Entry>();
            string? sid = wanted.Count > 0 ? TaskbarLayoutFixer.ResolveSid(policy.ManagedAccount!) : null;
            foreach (var other in ReadMarks().Keys.Where(s => !s.Equals(sid, StringComparison.OrdinalIgnoreCase)).ToList())
                Apply(other, new(), messages);
            if (sid != null)
                Apply(sid, wanted, messages);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("UserRange: 揃えられなかった", ex);
            messages.Add("× サイト・ダウンロード・USBメモリーの制限を揃えられませんでした：" + ex.Message);
        }
        foreach (var message in messages)
            ExecutionLogger.Info("UserRange: " + message);
        return messages;
    }

    /// <summary>初期化・アンインストール用。印をたどって、すべて外す。</summary>
    public static (bool Ok, string Message) RemoveAll()
    {
        var marks = ReadMarks();
        if (marks.Count == 0)
            return (true, "書いたものはありません。");
        var messages = new List<string>();
        foreach (var sid in marks.Keys)
        {
            try { Apply(sid, new(), messages); }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"UserRange: 外せなかった sid={sid}", ex);
                messages.Add("外せませんでした：" + ex.Message);
            }
        }
        return (ReadMarks().Count == 0, messages.Count > 0 ? string.Join(" ", messages.Distinct()) : "外しました。");
    }

    internal static void Apply(string sid, List<Entry> wanted, List<string> messages)
    {
        var marked = ReadMarks().GetValueOrDefault(sid) ?? new();
        if (marked.Count == 0 && wanted.Count == 0)
        {
            WriteMarks(sid, new());
            return;
        }
        string? profile = TaskbarLayoutFixer.ReadProfilePath(sid);
        if (profile == null)
        {
            using var loaded = Registry.Users.OpenSubKey(sid);
            if (loaded == null)
            {
                // アカウントやプロファイルごと、なくなっている。
                if (wanted.Count > 0) throw new InvalidOperationException("起動アカウントのフォルダーが見つかりません。");
                ExecutionLogger.Info($"UserRange: アカウントがないため、印だけ消す sid={sid}");
                WriteMarks(sid, new());
                return;
            }
        }
        WithHive(sid, profile, root =>
        {
            // 1. 前に書いたものを外す（今も同じ値のものだけ）。一覧は番号がずれるため、毎回書きなおす。
            int removed = 0;
            foreach (var e in marked)
            {
                using (var key = root.OpenSubKey(e.Key, writable: true))
                {
                    if (key != null && IsOurs(key, e))
                    {
                        key.DeleteValue(e.Name, throwOnMissingValue: false);
                        removed++;
                    }
                }
                DeleteEmpty(root, e.Key);
            }

            // 2. ほかの管理の設定がない組だけを書く。印を先に残す。
            var writing = new List<Entry>();
            foreach (var group in wanted.GroupBy(e => e.Group))
            {
                if (FindForeign(root, group) is { } where)
                {
                    messages.Add($"× {group.Key}：ほかの管理の設定があるため、触れていません（{where}）。");
                    continue;
                }
                writing.AddRange(group);
            }
            WriteMarks(sid, writing.Concat(marked.Where(m => Exists(root, m) && !writing.Contains(m))).ToList());
            foreach (var e in writing)
            {
                using var key = root.CreateSubKey(e.Key, writable: true) ?? throw new InvalidOperationException($"{e.Group} の設定を開けません。");
                key.SetValue(e.Name, e.Value, e.IsNumber ? RegistryValueKind.DWord : RegistryValueKind.String);
            }

            // 3. 読み戻す。
            var missing = writing.Where(e => !Exists(root, e)).Select(e => e.Group).Distinct().ToList();
            WriteMarks(sid, writing.Concat(marked.Where(m => Exists(root, m) && !writing.Contains(m))).ToList());
            ExecutionLogger.Info($"UserRange: 揃えた sid={sid} 外した={removed} 書いた={writing.Count} [{string.Join(", ", writing.Select(e => $"{e.Key}\\{e.Name}={e.Text}"))}]");
            if (missing.Count > 0)
                messages.Add("× 読み戻しで、そろっていません：" + string.Join("、", missing));
            else if (writing.Count > 0)
                messages.Add("止めました：" + string.Join("、", writing.Select(e => e.Group).Distinct()) + "。" +
                    (writing.Any(e => e.Key != Usb) ? "\n※ 開いている Chrome・Edge には、次に開いたときから効きます。" : "") +
                    (writing.Any(e => e.Key == Usb) ? "\n※ USBメモリーなどは、PCを再起動してから効きます。" : ""));
            else if (removed > 0 && wanted.Count == 0)
                messages.Add("サイト・ダウンロード・USBメモリーの制限を外しました。");
        });
    }

    private static bool IsOurs(RegistryKey key, Entry e) => key.GetValue(e.Name) is { } now && now.ToString() == e.Text;

    private static bool Exists(RegistryKey root, Entry e)
    {
        using var key = root.OpenSubKey(e.Key);
        return key != null && IsOurs(key, e);
    }

    /// <summary>同じ所にある、DesktopCTL のものではない設定。PC全体の設定は、アカウントの設定より優先される。</summary>
    private static string? FindForeign(RegistryKey root, IEnumerable<Entry> group)
    {
        using var machine = OpenMachine();
        foreach (var (hive, where) in new[] { (root, "アカウントの設定"), (machine, "PC全体の設定") })
            foreach (var e in group)
            {
                using var key = hive.OpenSubKey(e.Key);
                if (key == null) continue;
                if (e.IsList ? key.ValueCount > 0 : key.GetValue(e.Name) != null)
                    return where;
            }
        return null;
    }

    /// <summary>空になった鍵を、Policies の手前まで片付ける。</summary>
    private static void DeleteEmpty(RegistryKey root, string path)
    {
        while (path.Contains(@"\Policies\") && !path.EndsWith(@"\Policies\Microsoft", StringComparison.OrdinalIgnoreCase) &&
               !path.EndsWith(@"\Policies\Microsoft\Windows", StringComparison.OrdinalIgnoreCase))
        {
            using (var key = root.OpenSubKey(path))
            {
                if (key != null && (key.ValueCount > 0 || key.SubKeyCount > 0))
                    return;
            }
            root.DeleteSubKey(path, throwOnMissingSubKey: false);
            path = path[..path.LastIndexOf('\\')];
        }
    }

    /// <summary>設定の照合用。印のうち、今も書いてあるもの。</summary>
    public static string State(string sid)
    {
        var marked = ReadMarks().GetValueOrDefault(sid) ?? new();
        if (marked.Count == 0) return "ない";
        using var root = Registry.Users.OpenSubKey(sid) ?? throw new InvalidOperationException("起動アカウントがサインインしていない");
        int there = marked.Count(e => Exists(root, e));
        return there == marked.Count ? "そろっている" : $"{marked.Count}個のうち{there}個";
    }
}
