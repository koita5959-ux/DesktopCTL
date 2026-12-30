using System.Text.Json;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 「使わない」と決めたストアアプリの、Windows の設定「バックグラウンド アプリのアクセス許可」を「なし」にする（2026-12-30利用者合意）。
/// 止めるだけでは、サインインのたびに Windows が動かそうとして「ブロックされています」の窓を出すため（Game Bar で確認）。
/// ・固定中の、起動アカウントの分だけに書く。決めなおし・固定の解除・初期化で、書く前の値へ戻す
/// ・はじめから「なし」のものには触れない（印も残さない）。書いたあとで人が変えたものは、戻さない
/// ・印（書く前の値）は HKLM に置く。起動アカウントのレジストリに置くと、利用者が自分で消せて、戻せなくなるため
/// 管理者の権限で動く保存（AdminPolicy.Save）から呼ぶ。例外は投げず、結果に残す。
/// </summary>
internal static class BackgroundAppFixer
{
    public const string MarksKey = DesktopCtlMarks.MachineKey + @"\BackgroundApps";
    internal const string AppsKey = @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications";
    private const string InstalledKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications";

    /// <summary>Windows の「設定」で「なし」を選んだときに書かれる値（2026-12-30 実機の Game Bar で読んだもの）。</summary>
    private static readonly (string Name, int Value)[] Off =
    {
        ("Disabled", 1), ("DisabledByUser", 1), ("SleepDisabled", 1), ("IgnoreBatterySaver", 0), ("SleepIgnoreBatterySaver", 0)
    };

    /// <summary>書いたもの1つ。Before は書く前の値（なかったものは null）。</summary>
    internal sealed record Mark(string Family, Dictionary<string, int?> Before);

    // 試しでは別の場所へ向ける。
    internal static Func<bool, RegistryKey?> OpenMarks = writable =>
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return writable ? root.CreateSubKey(MarksKey, writable: true) : root.OpenSubKey(MarksKey);
    };
    internal static Action<string, string?, Action<RegistryKey>> WithHive = TaskbarLayoutFixer.WithUserHive;

    /// <summary>この設定で止められる形か（ストアアプリだけ）。</summary>
    public static bool Covers(string target) => target.Length > 0 && StopReason.IsPackage(target);

    /// <summary>今の決まりで「なし」にしておくストアアプリの名前。</summary>
    internal static List<string> Wanted(AdminPolicy policy) =>
        !policy.StartupFixed || string.IsNullOrWhiteSpace(policy.ManagedAccount) ? new()
            : policy.Decisions.Select(d => d.Target).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(t => Covers(t) && policy.HasDecision(t, Decision.Leave) && StopReason.Of(policy, t).Kind != StopKind.AllowedButStopped).ToList();

    private static Dictionary<string, List<Mark>> ReadMarks()
    {
        var result = new Dictionary<string, List<Mark>>(StringComparer.OrdinalIgnoreCase);
        using var key = OpenMarks(false);
        foreach (var sid in key?.GetValueNames() ?? Array.Empty<string>())
            if (key!.GetValue(sid) is string json && JsonSerializer.Deserialize<List<Mark>>(json) is { } marks)
                result[sid] = marks;
        return result;
    }

    private static void WriteMarks(string sid, List<Mark> marks)
    {
        using var key = OpenMarks(true) ?? throw new InvalidOperationException("印を書けません。");
        if (marks.Count == 0) key.DeleteValue(sid, throwOnMissingValue: false);
        else key.SetValue(sid, JsonSerializer.Serialize(marks), RegistryValueKind.String);
    }

    /// <summary>保存のたびに、今の決まりへ揃える。うまくいかなかったことだけを、文で返す。</summary>
    public static List<string> Reconcile(AdminPolicy policy)
    {
        var messages = new List<string>();
        try
        {
            var wanted = Wanted(policy);
            string? sid = wanted.Count > 0 ? TaskbarLayoutFixer.ResolveSid(policy.ManagedAccount!) : null;
            foreach (var other in ReadMarks().Keys.Where(s => !s.Equals(sid, StringComparison.OrdinalIgnoreCase)).ToList())
                Apply(other, new(), messages);
            if (sid != null)
                Apply(sid, wanted, messages);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("BackgroundApp: 揃えられなかった", ex);
            messages.Add("× 「使わない」アプリが自動で動く設定を揃えられませんでした：" + ex.Message);
        }
        foreach (var message in messages)
            ExecutionLogger.Warn("BackgroundApp: " + message);
        return messages;
    }

    /// <summary>初期化・アンインストール用。印をたどって、すべて書く前の値へ戻す。</summary>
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
                ExecutionLogger.Error($"BackgroundApp: 戻せなかった sid={sid}", ex);
                messages.Add("戻せませんでした：" + ex.Message);
            }
        }
        return (ReadMarks().Count == 0, messages.Count > 0 ? string.Join(" ", messages.Distinct()) : "元へ戻しました。");
    }

    internal static void Apply(string sid, List<string> wanted, List<string> messages)
    {
        var marked = ReadMarks().GetValueOrDefault(sid) ?? new();
        if (marked.Count == 0 && wanted.Count == 0)
            return;
        string? profile = TaskbarLayoutFixer.ReadProfilePath(sid);
        if (profile == null)
        {
            using var loaded = Registry.Users.OpenSubKey(sid);
            if (loaded == null)
            {
                // アカウントやプロファイルごと、なくなっている。
                if (wanted.Count > 0) throw new InvalidOperationException("起動アカウントのフォルダーが見つかりません。");
                ExecutionLogger.Info($"BackgroundApp: アカウントがないため、印だけ消す sid={sid}");
                WriteMarks(sid, new());
                return;
            }
        }
        WithHive(sid, profile, root =>
        {
            var families = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in wanted)
            {
                var found = FamiliesOf(root, name);
                if (found.Count == 0)
                    messages.Add($"× {AppNames.Of(name)}：Windows の設定が見つからず、自動で動くのを止められませんでした。");
                families.UnionWith(found);
            }

            // 1. もう要らないものを、書く前の値へ戻す。戻したものから印を消す。
            foreach (var mark in marked.Where(m => !families.Contains(m.Family)).ToList())
            {
                using (var key = root.OpenSubKey(AppsKey + "\\" + mark.Family, writable: true))
                {
                    if (key != null && IsOff(key))
                    {
                        foreach (var (name, before) in mark.Before)
                        {
                            if (before is { } value) key.SetValue(name, value, RegistryValueKind.DWord);
                            else key.DeleteValue(name, throwOnMissingValue: false);
                        }
                        ExecutionLogger.Info($"BackgroundApp: 元へ戻した {mark.Family} sid={sid}");
                    }
                    else ExecutionLogger.Info($"BackgroundApp: 書いたあとで変わっているため、触れない {mark.Family} sid={sid}");
                }
                marked.Remove(mark);
                WriteMarks(sid, marked);
            }

            // 2. 「なし」にする。印（書く前の値）を先に残す。
            foreach (var family in families)
            {
                using var key = root.CreateSubKey(AppsKey + "\\" + family, writable: true) ?? throw new InvalidOperationException($"{family} の設定を開けません。");
                if (IsOff(key))
                {
                    ExecutionLogger.Info($"BackgroundApp: もう「なし」 {family} 印={marked.Any(m => Same(m, family))} sid={sid}");
                    continue;
                }
                if (!marked.Any(m => Same(m, family)))
                {
                    marked.Add(new Mark(family, Off.ToDictionary(v => v.Name, v => key.GetValue(v.Name) as int?)));
                    WriteMarks(sid, marked);
                }
                foreach (var (name, value) in Off)
                    key.SetValue(name, value, RegistryValueKind.DWord);
                ExecutionLogger.Info($"BackgroundApp: 「なし」にした {family} 読み戻し={IsOff(key)} sid={sid}");
            }
        });
    }

    private static bool Same(Mark mark, string family) => mark.Family.Equals(family, StringComparison.OrdinalIgnoreCase);

    private static bool IsOff(RegistryKey key) => key.GetValue("Disabled") is 1 && key.GetValue("DisabledByUser") is 1;

    /// <summary>
    /// 止まった記録の名前（例 MICROSOFT.XBOXGAMINGOVERLAY）から、設定の鍵の名前（名前_発行元の符号）を探す。
    /// アカウントの設定にまだなければ、PCに入っているアプリの一覧（名前_版_種類__発行元の符号）から作る。
    /// </summary>
    internal static List<string> FamiliesOf(RegistryKey root, string name)
    {
        static bool Is(string full, string name) => full.StartsWith(name + "_", StringComparison.OrdinalIgnoreCase);
        using (var apps = root.OpenSubKey(AppsKey))
        {
            var found = (apps?.GetSubKeyNames() ?? Array.Empty<string>()).Where(k => Is(k, name)).ToList();
            if (found.Count > 0) return found;
        }
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var installed = machine.OpenSubKey(InstalledKey);
        return (installed?.GetSubKeyNames() ?? Array.Empty<string>()).Where(k => Is(k, name))
            .Select(k => k[..name.Length] + k[k.LastIndexOf('_')..]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>設定の照合用。印のうち、今も「なし」のもの。</summary>
    public static string State(string sid)
    {
        var marked = ReadMarks().GetValueOrDefault(sid) ?? new();
        if (marked.Count == 0) return "ない";
        using var root = Registry.Users.OpenSubKey(sid) ?? throw new InvalidOperationException("起動アカウントがサインインしていない");
        int there = marked.Count(m =>
        {
            using var key = root.OpenSubKey(AppsKey + "\\" + m.Family);
            return key != null && IsOff(key);
        });
        return there == marked.Count ? "そろっている" : $"{marked.Count}個のうち{there}個";
    }
}
