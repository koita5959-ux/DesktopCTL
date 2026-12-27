using System.Diagnostics;
using System.Security.AccessControl;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 「仕事の範囲」のフォルダーの守りを、Windows のアクセス権へ書く・外す（docs/企画_仕事の範囲/設計企画書.md 5-1）。
/// ・相手は起動アカウントだけ。固定で書き、解除・初期化・アンインストールで外す
/// ・書く前に印（HKLM の Marks\Places）を残し、外すときは印をたどって、自分が書いた行だけを外す
///   （アクセス権を丸ごと戻すと、固定中にほかの人が変えた分まで消えるため）
/// ・フォルダーの名前が変わっていても外せるよう、印にはドライブとフォルダーの番号も残す
/// 管理者の権限で動く保存（AdminPolicy.Save）から呼ぶ。例外は投げず、結果に残す。
/// </summary>
internal static class WorkRangeFixer
{
    public const string PlacesKey = DesktopCtlMarks.MachineKey + @"\Places";
    private static readonly TimeSpan ScanLimit = TimeSpan.FromSeconds(30);

    private const string RoleReadOnly = "見るだけ";
    private const string RoleForbid = "開けない";
    private const string RoleAllow = "使える";
    private const string RoleAllowReadOnly = "開けない所の中の見るだけ";
    private const string RoleEntrance = "入口だけ閉じる";

    /// <summary>印。書いた行そのものと、書く前のアクセス権（あとから追うため）を持つ。</summary>
    internal sealed class Mark
    {
        public string Role { get; set; } = string.Empty;
        public string Sid { get; set; } = string.Empty;
        /// <summary>例外で許した範囲（もともとできたこと）。</summary>
        public int Rights { get; set; }
        public string Volume { get; set; } = string.Empty;
        public long Id { get; set; }
        public string Before { get; set; } = string.Empty;
        public DateTime WrittenAt { get; set; }

        public List<FolderAcl.Line> Lines() => LinesOf(Role, Sid, Rights);
    }

    private static List<FolderAcl.Line> LinesOf(string role, string sid, int rights)
    {
        var deny = new FolderAcl.Line(true, sid, role == RoleForbid ? FolderAcl.ForbidDeny : FolderAcl.ReadOnlyDeny, true);
        var allow = new FolderAcl.Line(false, sid, rights, true);
        var ownerReads = new FolderAcl.Line(false, FolderAcl.OwnerRightsSid, FolderAcl.ReadPermissions, true);
        // 例外の中では、持ち主のふつうの権利を戻す。ないと「別名で書いて元と置きかえる」保存が拒まれる（12-27 段階0で確認）。
        var ownerUsual = ownerReads with { Mask = FolderAcl.ReadPermissions | FolderAcl.ChangePermissions };
        var lines = role switch
        {
            RoleEntrance => new List<FolderAcl.Line> { new(true, sid, FolderAcl.ListOnly, false) },
            RoleAllow => new List<FolderAcl.Line> { allow, ownerUsual },
            RoleAllowReadOnly => new List<FolderAcl.Line> { deny, allow, ownerReads },
            _ => new List<FolderAcl.Line> { deny, ownerReads }
        };
        lines.RemoveAll(l => l.Mask == 0);
        return lines;
    }

    // 試しでは別の場所へ向ける。
    internal static Func<bool, RegistryKey?> OpenPlaces = writable =>
    {
        using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        return writable ? root.CreateSubKey(PlacesKey, writable: true) : root.OpenSubKey(PlacesKey);
    };

    internal static Dictionary<string, Mark> ReadMarks()
    {
        var result = new Dictionary<string, Mark>(StringComparer.OrdinalIgnoreCase);
        using var key = OpenPlaces(false);
        foreach (var name in key?.GetValueNames() ?? Array.Empty<string>())
        {
            if (key!.GetValue(name) is string json && JsonSerializer.Deserialize<Mark>(json) is { } mark)
                result[name] = mark;
        }
        return result;
    }

    private static void WriteMark(string path, Mark mark)
    {
        using var key = OpenPlaces(true) ?? throw new InvalidOperationException("印を書けません。");
        key.SetValue(path, JsonSerializer.Serialize(mark), RegistryValueKind.String);
    }

    private static void DeleteMark(string path)
    {
        using var key = OpenPlaces(true);
        key?.DeleteValue(path, throwOnMissingValue: false);
    }

    /// <summary>保存のたびに、書いてあるものを今の決まりへ揃える。結果の文を返す。</summary>
    public static List<string> Reconcile(AdminPolicy policy)
    {
        var messages = new List<string>();
        try
        {
            string? sid = null;
            var wanted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (policy.StartupFixed && !string.IsNullOrWhiteSpace(policy.ManagedAccount) &&
                (policy.RangeRows.Count > 0 || policy.RangeEntrances.Count > 0))
            {
                sid = TaskbarLayoutFixer.ResolveSid(policy.ManagedAccount);
                wanted = Wanted(policy, PcLayout.Read(TaskbarLayoutFixer.ReadProfilePath(sid)), messages);
            }
            Apply(wanted, sid, messages);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("WorkRange: 揃えられなかった", ex);
            messages.Add("フォルダーの守りを揃えられませんでした：" + ex.Message);
        }
        foreach (var message in messages)
            ExecutionLogger.Info("WorkRange: " + message);
        return messages;
    }

    /// <summary>初期化・アンインストール用。印をたどって、すべて外す。</summary>
    public static (bool Ok, string Message) RemoveAll()
    {
        int before = ReadMarks().Count;
        if (before == 0)
            return (true, "書いたものはありません。");
        var messages = new List<string>();
        Apply(new Dictionary<string, string>(), null, messages);
        int left = ReadMarks().Count;
        return (left == 0, string.Join(" ", messages));
    }

    /// <summary>行から、フォルダーごとの役割を決める。書いてはいけない場所は、ここでもう一度はじく。</summary>
    internal static Dictionary<string, string> Wanted(AdminPolicy policy, PcLayout layout, List<string> messages)
    {
        var roles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rows = policy.RangeRows.Where(r => r.Kind == AdminPolicy.Prohibition.KindPlace).ToList();
        foreach (var path in rows.SelectMany(r => r.Except))
            roles[path] = RoleAllow;
        foreach (var row in rows)
        {
            bool inside = roles.ContainsKey(row.Target);
            roles[row.Target] = row.Level == ProhibitionJudge.Level.Forbid ? RoleForbid
                : inside ? RoleAllowReadOnly : RoleReadOnly;
            // ごみ箱がドライブの守りを受け継ぐと、使える場所でも削除できなくなる。
            string bin = Path.Combine(row.Target, "$RECYCLE.BIN");
            if (row.Target.Length == 3 && row.Except.Count > 0 && Directory.Exists(bin) &&
                (FolderAcl.Read(bin).ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
                roles[bin] = RoleAllow;
        }
        foreach (var path in roles.Keys.ToList())
        {
            string? reason = path.EndsWith(@":\$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ? null : layout.RefuseReason(path);
            if (reason == null && !Directory.Exists(path))
                reason = "見つかりません";
            if (reason == null && FolderAcl.FinalPath(path) is { } real && !PcLayout.Same(real, path))
                reason = $"別の場所（{real}）へのつなぎです";
            if (reason == null)
                continue;
            roles.Remove(path);
            messages.Add($"× {path} には書いていません：{reason}");
        }
        foreach (var root in policy.RangeEntrances.Where(r => layout.OtherWindows.Contains(r, StringComparer.OrdinalIgnoreCase)))
            roles[root] = RoleEntrance;
        return roles;
    }

    internal static void Apply(Dictionary<string, string> wanted, string? sid, List<string> messages)
    {
        var watch = Stopwatch.StartNew();
        var marks = ReadMarks();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int removed = 0, written = 0, failed = 0;

        // 1. いらないもの・変わったものを外す
        foreach (var (path, mark) in marks)
        {
            var (connected, now) = Locate(path, mark);
            if (wanted.TryGetValue(path, out var role) && role == mark.Role && sid == mark.Sid && now != null &&
                PcLayout.Same(now, path) && FolderAcl.HasAll(path, mark.Lines()))
            {
                keep.Add(path);
                continue;
            }
            if (!connected)
            {
                // 印を消すと、二度と外せなくなる。
                failed++;
                messages.Add($"× {path} のドライブがつながっていないため、守り（{mark.Role}）を外せません。つないでから、もう一度解除してください。");
                continue;
            }
            try
            {
                if (now != null)
                {
                    int missing = FolderAcl.Change(now, mark.Lines(), Array.Empty<FolderAcl.Line>(), propagate: mark.Role != RoleEntrance);
                    if (mark.Lines().Any(l => FolderAcl.HasAll(now, new[] { l })))
                        ExecutionLogger.Warn($"WorkRange: 同じ形の行がまだある（もとからあった行の可能性） path={now} before={mark.Before}");
                    ExecutionLogger.Info($"WorkRange: 外した path={now} role={mark.Role} missing={missing} ms={watch.ElapsedMilliseconds}" +
                                         (PcLayout.Same(now, path) ? "" : $" 名前が変わっていた（もと {path}）"));
                }
                else
                {
                    ExecutionLogger.Info($"WorkRange: フォルダーがなくなっていたため、印だけ消す path={path}");
                }
                DeleteMark(path);
                removed++;
            }
            catch (Exception ex)
            {
                failed++;
                ExecutionLogger.Error($"WorkRange: 外せなかった path={now} role={mark.Role}", ex);
                messages.Add($"× {path} の守り（{mark.Role}）を外せませんでした：{ex.Message}");
            }
        }

        // 2. 足りないものを書く。使える場所を先に書き、使えない間を作らない
        if (sid != null)
        {
            var add = wanted.Where(w => !keep.Contains(w.Key)).ToList();
            var rights = add.Where(w => w.Value is RoleAllow or RoleAllowReadOnly)
                .ToDictionary(w => w.Key, w => FolderAcl.OriginalRights(w.Key, sid), StringComparer.OrdinalIgnoreCase);
            foreach (var (path, role) in add.OrderBy(w => w.Value is RoleAllow or RoleAllowReadOnly ? 0 : 1).ThenByDescending(w => w.Key.Length))
            {
                try
                {
                    int can = 0;
                    if (rights.TryGetValue(path, out var found))
                    {
                        can = found ?? 0;
                        if (can == 0)
                        {
                            messages.Add($"※ {path} は、もともと開けない場所です。");
                            continue;
                        }
                        if ((can & FolderAcl.WriteFiles) == 0 && role == RoleAllow)
                            messages.Add($"※ {path} は、もともと書き込めない場所です（見ることはできます）。");
                    }
                    var (volume, id) = FolderAcl.Identify(path);
                    var mark = new Mark
                    {
                        Role = role, Sid = sid, Rights = can, Volume = volume, Id = id, WrittenAt = DateTime.Now,
                        Before = FolderAcl.Read(path).GetSddlForm(AccessControlSections.Access)
                    };
                    WriteMark(path, mark);
                    var step = Stopwatch.StartNew();
                    FolderAcl.Change(path, Array.Empty<FolderAcl.Line>(), mark.Lines(), propagate: role != RoleEntrance);
                    if (!FolderAcl.HasAll(path, mark.Lines()))
                        throw new InvalidOperationException("読み戻しで、書いた行がそろっていません。");
                    written++;
                    ExecutionLogger.Info($"WorkRange: 書いた path={path} role={role} rights=0x{can:X} ms={step.ElapsedMilliseconds}");
                }
                catch (Exception ex)
                {
                    failed++;
                    ExecutionLogger.Error($"WorkRange: 書けなかった path={path} role={role}", ex);
                    messages.Add($"× {path} の守り（{role}）を書けませんでした：{ex.Message}");
                }
            }
        }

        ExecutionLogger.Info($"WorkRange: 揃えた 書いた={written} そのまま={keep.Count} 外した={removed} 失敗={failed} sec={watch.Elapsed.TotalSeconds:F1}");
        if (sid != null && wanted.Count > 0)
        {
            int guarded = wanted.Count(w => w.Value != RoleAllow);
            messages.Insert(0, failed == 0 ? $"フォルダーの守りを効かせました（{guarded} か所）。" : "フォルダーの守りに、効かせられない所があります。");
            if (written > 0)
                Scan(wanted, sid, messages);
        }
        else if (removed > 0 || failed > 0)
        {
            messages.Insert(0, failed == 0 ? $"フォルダーの守りを外しました（{removed} か所）。" : "フォルダーの守りを外しきれていません。");
        }
    }

    /// <summary>印のフォルダーの今の場所。名前が変わっていれば番号で探す。</summary>
    private static (bool Connected, string? Path) Locate(string path, Mark mark)
    {
        try
        {
            if (Directory.Exists(path) && FolderAcl.Identify(path) == (mark.Volume, mark.Id))
                return (true, path);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Info($"WorkRange: 印の場所を確かめられない path={path} error={ex.Message}");
        }
        return FolderAcl.Find(mark.Volume, mark.Id);
    }

    /// <summary>守りが届いていないもの（受け継ぎを切ってあるフォルダーなど）を数える。直すことはしない。</summary>
    private static void Scan(Dictionary<string, string> wanted, string sid, List<string> messages)
    {
        var watch = Stopwatch.StartNew();
        int seen = 0, unreadable = 0, missed = 0;
        string? example = null;
        bool finished = true;
        foreach (var (top, role) in wanted.Where(w => w.Value is not (RoleAllow or RoleEntrance)))
        {
            var deny = LinesOf(role, sid, 0).First(l => l.Deny);
            var stack = new Stack<DirectoryInfo>();
            stack.Push(new DirectoryInfo(top));
            while (stack.Count > 0 && finished)
            {
                IEnumerable<FileSystemInfo> children;
                try { children = stack.Pop().EnumerateFileSystemInfos().ToList(); }
                catch { unreadable++; continue; }
                foreach (var item in children)
                {
                    if (watch.Elapsed > ScanLimit) { finished = false; break; }
                    if (wanted.ContainsKey(item.FullName) || (item.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        (item.Attributes & (FileAttributes.System | FileAttributes.Hidden)) == (FileAttributes.System | FileAttributes.Hidden))
                        continue;
                    seen++;
                    bool reached;
                    try { reached = FolderAcl.Read(item.FullName).DiscretionaryAcl?.Cast<GenericAce>().Any(a => deny.Matches(a, inherited: true)) == true; }
                    catch { unreadable++; continue; }
                    if (!reached)
                    {
                        missed++;
                        example ??= item.FullName;
                        continue;
                    }
                    if (item is DirectoryInfo dir)
                        stack.Push(dir);
                }
            }
        }
        ExecutionLogger.Info($"WorkRange: 届いたかを調べた 見た数={seen} 届いていない={missed} 読めない={unreadable} 最後まで={finished} sec={watch.Elapsed.TotalSeconds:F1} 例={example}");
        if (missed > 0)
            messages.Add($"※ 守りが効いていないものが {missed} 件あります。例：{example}" + (finished ? "" : "（途中まで調べました）"));
    }

    /// <summary>設定の照合用。印の数と、行がそろっている数。</summary>
    public static (int Marks, int Written) Count()
    {
        var marks = ReadMarks();
        return (marks.Count, marks.Count(m => Directory.Exists(m.Key) && FolderAcl.HasAll(m.Key, m.Value.Lines())));
    }

    public static string Describe(AdminPolicy? policy) =>
        policy?.RangeMessages.Count > 0 ? "仕事の範囲：\n" + string.Join("\n", policy.RangeMessages) : string.Empty;
}
