using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 動きの控え（2026-12-29利用者合意）。設定する管理者を手助けするための、アプリの機能としてのシステムログ。
/// 起動のときの再現の結果・アプリと Windows の版の変化・落ちたアプリと応答しなくなったアプリだけを、data\support_{アカウント}.jsonl に
/// 1件1行で残す（1人につき新しい500件）。いつも裏で書き、画面には出さない。結果だけを「設定状況」の「変わったこと・直したこと」に並べる。
/// ・固定中の、固定したアカウントの間に書く（書くのは、起動のときの再現と見守り役）
/// ・公開する版でも残すため、窓の題名・開いていたファイル・Web ページは書かない
/// ・開発側が原因を追うための詳しい記録（SystemLog）とは別のもので、あちらには頼らない
/// </summary>
internal static class SupportLog
{
    public const string KindStart = "起動", KindUpdate = "版の変化", KindName = "名前の変化", KindCrash = "落ちた", KindHang = "応答しなくなった";
    private const int MaxEntries = 500;

    public sealed class Entry
    {
        public DateTime At { get; set; }
        public string Kind { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        /// <summary>アプリの場所か識別名。</summary>
        public string Target { get; set; } = string.Empty;
        public string Before { get; set; } = string.Empty;
        public string After { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        /// <summary>起動のときに、開くはずだった画面の数と、開かなかったアプリ。</summary>
        public int Screens { get; set; }
        public List<string> Unopened { get; set; } = new();
        /// <summary>再現が最後まで終わったか（KindStart だけ）。</summary>
        public bool Finished { get; set; }
        public string Pc { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Os { get; set; } = string.Empty;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string PathOf(string account, string tail) =>
        Path.Combine(AppPaths.DataDirectory, $"support_{string.Concat(account.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c))}{tail}");
    private static string FilePathOf(string account) => PathOf(account, ".jsonl");
    private static string VersionsPathOf(string account) => PathOf(account, "_versions.json");
    public static string[] FilesOf(string account) => new[] { FilePathOf(account), VersionsPathOf(account) };

    /// <summary>今のアカウントの控えに書き足す。失敗してもログに残すだけにする。</summary>
    public static void Add(Entry entry)
    {
        (entry.Pc, entry.Version, entry.Os) = (Environment.MachineName, Program.DisplayName, SystemFacts.WindowsVersion());
        try
        {
            string path = FilePathOf(AccountRole.CurrentAccountName);
            Locked(() => File.AppendAllText(path, JsonSerializer.Serialize(entry, JsonOptions) + Environment.NewLine, new UTF8Encoding(false)));
            ExecutionLogger.Info($"SupportLog: {entry.Kind} {entry.Name} target={entry.Target} {entry.Before}→{entry.After} {entry.Detail.Replace("\n", " ")} 開かなかった=[{string.Join(", ", entry.Unopened)}]");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SupportLog: 書けなかった", ex);
        }
    }

    /// <summary>新しい順。読めない行は飛ばす。</summary>
    public static List<Entry> Read(string account)
    {
        var result = new List<Entry>();
        try
        {
            string path = FilePathOf(account);
            if (!File.Exists(path)) return result;
            string[] lines = Array.Empty<string>();
            Locked(() => lines = File.ReadAllLines(path));
            foreach (var line in lines.Where(l => l.Length > 0))
                try { if (JsonSerializer.Deserialize<Entry>(line, JsonOptions) is { } e) result.Add(e); }
                catch (JsonException) { }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SupportLog: 読めなかった", ex);
        }
        return result.OrderByDescending(e => e.At).ToList();
    }

    /// <summary>今のアカウントの、古い分を消す（見守り役が始まったとき）。</summary>
    public static void Trim()
    {
        try
        {
            string path = FilePathOf(AccountRole.CurrentAccountName);
            if (!File.Exists(path)) return;
            Locked(() =>
            {
                var lines = File.ReadAllLines(path);
                if (lines.Length <= MaxEntries) return;
                File.WriteAllLines(path + ".tmp", lines[^MaxEntries..], new UTF8Encoding(false));
                File.Move(path + ".tmp", path, overwrite: true);
            });
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SupportLog: 古い分を消せなかった", ex);
        }
    }

    // ===== 版と名前の変化 =====

    /// <summary>版の控えの中で、名前のほうに付ける印。</summary>
    private const string NameHead = "名前|";

    /// <summary>許可したアプリ・Windows・DesktopCTL の版を、前に見たときと比べ、変わったものだけを残す。</summary>
    public static void NoteVersions(AdminPolicy policy)
    {
        string path = VersionsPathOf(AccountRole.CurrentAccountName);
        Dictionary<string, string>? before = null;
        try { if (File.Exists(path)) before = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)); }
        catch (Exception ex) when (ex is JsonException or IOException) { ExecutionLogger.Warn("SupportLog: 前の版の控えを読めない → 今の版から始める " + ex.Message); }

        var (changed, now) = CompareVersions(before, CurrentVersions(policy));
        foreach (var e in changed) Add(e);
        if (before != null && changed.Count == 0 && now.Count == before.Count) return;
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(now, JsonOptions), new UTF8Encoding(false));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static List<(string Key, string Name, string Version)> CurrentVersions(AdminPolicy policy)
    {
        var result = new List<(string, string, string)> { ("Windows", "Windows", SystemFacts.WindowsVersion()), ("DesktopCTL", "DesktopCTL", Program.DisplayName) };
        var packages = AppCatalog.InstalledPackages();
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + "\\";
        foreach (var app in policy.Apps.Where(a => a.Allowed))
        {
            string? version = AppCatalog.FamilyOf(app.Key) is { } family ? PackageVersion(packages, family) : null;
            if (version == null && app.Key.Contains('\\'))
            {
                string file = Environment.ExpandEnvironmentVariables(app.Key);
                // Windows の中のプログラムは、Windows の版で分かる。
                if (file.StartsWith(windows, StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) continue;
                var info = FileVersionInfo.GetVersionInfo(file);
                version = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
            }
            if (version is not (null or "0.0.0.0")) result.Add((app.Key, app.Name, version));
            // 同じアプリの名前が変わったこと。Windows の「すべてのアプリ」に出ている名前だけを比べる（読めない日に、変わったと誤らないため）。
            if (AppNames.FromWindows(app.Key) is { } name) result.Add((NameHead + app.Key, name, name));
        }
        return result;
    }

    /// <summary>ストアアプリの版。パッケージの名前は「名前_版_種類_言語_発行元」。古い版が残っていることがあるため、一番新しいもの。</summary>
    internal static string? PackageVersion(IEnumerable<string> packages, string family)
    {
        int cut = family.LastIndexOf('_');
        if (cut <= 0) return null;
        return packages.Select(p => p.Split('_'))
            .Where(p => p.Length >= 5 && p[0].Equals(family[..cut], StringComparison.OrdinalIgnoreCase) && p[^1].Equals(family[(cut + 1)..], StringComparison.OrdinalIgnoreCase))
            .Select(p => Version.TryParse(p[1], out var v) ? v : null).Max()?.ToString();
    }

    /// <summary>初めて見たものは、変化として残さない。今は見えないもの（つながっていないドライブなど）は、前の版をおぼえておく。</summary>
    internal static (List<Entry> Changed, Dictionary<string, string> Now) CompareVersions(
        Dictionary<string, string>? before, List<(string Key, string Name, string Version)> current)
    {
        var now = new Dictionary<string, string>(before ?? new(), StringComparer.OrdinalIgnoreCase);
        var changed = new List<Entry>();
        foreach (var (key, name, version) in current)
        {
            bool isName = key.StartsWith(NameHead, StringComparison.Ordinal);
            if (now.TryGetValue(key, out var old) && old != version)
                changed.Add(new Entry { At = DateTime.Now, Kind = isName ? KindName : KindUpdate, Name = name, Target = isName ? key[NameHead.Length..] : key, Before = old, After = version });
            now[key] = version;
        }
        return (changed, now);
    }

    // ===== 落ちた・応答しなくなった =====

    /// <summary>
    /// Windows の記録（Application Error 1000・Application Hang 1002）から作る。文章は Windows の版や言語で変わるため、番号と値の並びで読む。
    /// 並びが想定と違っても捨てず、読めた値をそのまま残す。ほかの人の分なら null。
    /// </summary>
    internal static Entry? FromProblem(int id, DateTime? at, string? sid, string mySid, IReadOnlyList<string> values)
    {
        bool hang = id == 1002;
        // 応答しなくなったほうは、いつも Windows 自身の名で残り、人では分けられない。落ちたほうは、落ちたアプリを使っていた人の名で残る（名がない版もある）。
        if (sid != null && sid != mySid && (!hang || sid.StartsWith("S-1-5-21-", StringComparison.Ordinal))) return null;
        string Value(int i) => i < values.Count ? values[i].Trim() : string.Empty;
        string target = Value(hang ? 5 : 10);
        bool known = target.Contains('\\');
        return new Entry
        {
            At = at ?? DateTime.Now, Kind = hang ? KindHang : KindCrash,
            Name = Value(0).Length > 0 ? Path.GetFileNameWithoutExtension(Value(0)) : "名前の分からないアプリ",
            Target = known ? target : string.Empty,
            Detail = !known ? "Windows の記録の値：" + SystemFacts.OneLine(string.Join(", ", values), 300)
                : $"アプリの版 {Value(1)}" + (hang ? "" : $"、落ちた部品 {Value(3)}、番号 {Value(6)}")
        };
    }

    /// <summary>見守り役と、起動時の再現が同時に書いても混ざらないようにする。</summary>
    private static void Locked(Action action)
    {
        using var mutex = new Mutex(false, "DesktopCTL_SupportLog");
        bool owned = false;
        try
        {
            try { owned = mutex.WaitOne(2000); }
            catch (AbandonedMutexException) { owned = true; }
            action();
        }
        finally { if (owned) mutex.ReleaseMutex(); }
    }
}
