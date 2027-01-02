using System.Security.Principal;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 設定の変更履歴（2026-12-29利用者合意）。アプリの許可・仕事の範囲・起動の固定・画面の記録などが、いつ・だれの分として・
/// 何から何へ変わったかを、admin\changes.jsonl に1件1行で残す。admin は管理者だけが書けるため、利用者のアカウントからは書きかえられない。
/// 書くのは、設定を保存する所（AdminPolicy.Save）の1か所と、画面の記録のあと。システムログ記録とは別で、長く残す（新しい2000件）。
/// </summary>
internal static class ChangeLog
{
    public const string KindApp = "アプリの許可", KindRange = "仕事の範囲", KindFix = "起動の固定", KindAccount = "起動アカウント",
        KindDecision = "お知らせの扱い", KindRecord = "画面の記録", KindStartup = "スタートアップ";
    private const int MaxEntries = 2000;

    public sealed class Entry
    {
        /// <summary>同じ保存で変わったものは、同じ日時になる。</summary>
        public DateTime At { get; set; }
        /// <summary>だれの設定か（操作した管理者ではなく、使う人）。</summary>
        public string Account { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Before { get; set; } = string.Empty;
        public string After { get; set; } = string.Empty;
        /// <summary>照合に使う相手（場所か識別名）。名前は変わることがあるため。</summary>
        public string Target { get; set; } = string.Empty;
        public string Detail { get; set; } = string.Empty;
        /// <summary>管理者の権限で書いたアカウント。</summary>
        public string By { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Os { get; set; } = string.Empty;
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string FilePath => Path.Combine(AdminPolicy.Directory, "changes.jsonl");

    /// <summary>書き足す（管理者の権限が要る）。履歴のために設定の保存を止めないよう、失敗してもログに残すだけにする。</summary>
    public static void Add(IReadOnlyCollection<Entry> entries)
    {
        if (entries.Count == 0) return;
        try
        {
            string by = WindowsIdentity.GetCurrent().Name;
            foreach (var e in entries)
            {
                (e.By, e.Version, e.Os) = (by, Program.DisplayName, Environment.OSVersion.Version.ToString());
                ExecutionLogger.Info($"ChangeLog: {e.Kind} {e.Name} {e.Before} → {e.After} account={e.Account} target={e.Target}");
            }
            File.AppendAllLines(FilePath, entries.Select(e => JsonSerializer.Serialize(e, JsonOptions)), new UTF8Encoding(false));
            var lines = File.ReadAllLines(FilePath);
            if (lines.Length <= MaxEntries) return;
            string temp = FilePath + ".tmp";
            File.WriteAllLines(temp, lines[^MaxEntries..], new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("ChangeLog: 書けなかった", ex);
        }
    }

    /// <summary>新しい順。同じ保存の中は、書いた順。読めない行と、プロファイルを初期化する前の分は飛ばす。</summary>
    public static List<Entry> Read()
    {
        var result = new List<Entry>();
        try
        {
            if (!File.Exists(FilePath)) return result;
            var usable = AccountReset.Filter();
            foreach (var line in File.ReadAllLines(FilePath).Where(l => l.Length > 0))
                try { if (JsonSerializer.Deserialize<Entry>(line, JsonOptions) is { } e && usable(e.Account, e.At)) result.Add(e); }
                catch (JsonException) { }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("ChangeLog: 読めなかった", ex);
        }
        return result.OrderByDescending(e => e.At).ToList();
    }

    public static string EntriesToJson(IEnumerable<Entry> entries) => JsonSerializer.Serialize(entries, JsonOptions);
    public static List<Entry> EntriesFromJson(string json) => JsonSerializer.Deserialize<List<Entry>>(json, JsonOptions) ?? new();

    // ===== 前と後を比べる =====

    /// <summary>保存の前と後で変わったもの。before は同じ人の前の分、lastAccount は直前に保存していた人。</summary>
    public static List<Entry> Compare(AdminPolicy? before, AdminPolicy after, DateTime at, string? lastAccount)
    {
        var result = new List<Entry>();
        void Changed(string kind, string name, string from, string to, string target = "", string detail = "")
        {
            if (from != to || detail.Length > 0)
                result.Add(new Entry { At = at, Account = after.ManagedAccount ?? string.Empty, Kind = kind, Name = name, Before = from, After = to, Target = target, Detail = detail });
        }
        before ??= new AdminPolicy();

        Changed(KindAccount, "起動アカウント", lastAccount ?? "未指定", after.ManagedAccount ?? "未指定");
        CompareApps(before, after, Changed);
        CompareRange(before.Range, after.Range, Changed);
        CompareDecisions(before, after, Changed);
        static string Startup(StartupChoice? s) => s == null ? "まだなし" : $"{s.SavedAt:yyyy/MM/dd HH:mm}　起動項目 {s.Known.Count} 件";
        Changed(KindStartup, after.Startup?.ByHand == true ? "スタートアップの決定" : "スタートアップの控え", Startup(before.Startup), Startup(after.Startup));
        Changed(KindFix, "起動の固定", before.StartupFixed ? "固定中" : "解除中", after.StartupFixed ? "固定中" : "解除中");
        return result;
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    private delegate void Changed(string kind, string name, string from, string to, string target = "", string detail = "");

    private static void CompareApps(AdminPolicy before, AdminPolicy after, Changed changed)
    {
        var allowed = after.Apps.Where(a => a.Allowed).ToList();
        // 初めての保存は、1つずつ比べても意味がないため、使えるものをまとめて残す。
        if (before.Apps.Count == 0)
        {
            if (after.Apps.Count > 0)
                changed(KindApp, "使えるアプリの一覧", "まだなし", $"{allowed.Count} 件",
                    detail: string.Join("、", allowed.Select(a => a.Name)));
            return;
        }
        var old = new Dictionary<string, AdminPolicy.AllowedApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in before.Apps) old[a.Key] = a;
        var now = new Dictionary<string, AdminPolicy.AllowedApp>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in after.Apps) now[a.Key] = a;
        static string Word(bool usable) => usable ? "使える" : "使えない";
        foreach (var a in now.Values)
        {
            bool was = old.TryGetValue(a.Key, out var o) && o.Allowed;
            changed(KindApp, a.Name, Word(was), Word(a.Allowed), a.Key);
            if (!was || !a.Allowed) continue;
            // 一緒に通すもの（アプリの部品）。
            var oldParts = o!.Components.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var parts = a.Components.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = parts.Except(oldParts, StringComparer.OrdinalIgnoreCase).ToList();
            var removed = oldParts.Except(parts, StringComparer.OrdinalIgnoreCase).ToList();
            if (added.Count > 0) changed(KindApp, a.Name + " の部品", "使えない", "使える", string.Join("; ", added), $"{added.Count} 個");
            if (removed.Count > 0) changed(KindApp, a.Name + " の部品", "使える", "使えない", string.Join("; ", removed), $"{removed.Count} 個");
        }
        foreach (var o in old.Values.Where(o => o.Allowed && !now.ContainsKey(o.Key)))
            changed(KindApp, o.Name, Word(true), "使えない（一覧からなくなった）", o.Key);
    }

    internal static string StrengthWord(RangeBuilder.Strength s) => s switch
    {
        RangeBuilder.Strength.Weak => "弱い", RangeBuilder.Strength.Medium => "中", RangeBuilder.Strength.Strong => "強い", _ => "なし"
    };

    private static void CompareRange(WorkRange before, WorkRange after, Changed changed)
    {
        static string Can(bool can) => can ? "使える" : "使えない";
        changed(KindRange, "「ほか」の場所の守り", StrengthWord(before.Strength), StrengthWord(after.Strength));
        foreach (var path in before.Places.Concat(after.Places).Select(p => p.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            changed(KindRange, path, Place(before, path), Place(after, path), path);
        foreach (var site in after.AddedSites.Except(before.AddedSites, StringComparer.OrdinalIgnoreCase))
            changed(KindRange, "サイト " + site, "足していない", "見られる", site);
        foreach (var site in before.AddedSites.Except(after.AddedSites, StringComparer.OrdinalIgnoreCase))
            changed(KindRange, "サイト " + site, "見られる", "外した", site);
        changed(KindRange, "記録にないサイト", before.CanSeeOtherSites ? "見られる" : "見られない", after.CanSeeOtherSites ? "見られる" : "見られない");
        changed(KindRange, "ダウンロード", Can(before.CanDownload), Can(after.CanDownload));
        changed(KindRange, "USBメモリー", Can(before.CanUseUsb), Can(after.CanUseUsb));
        foreach (var key in after.DeniedApps.Except(before.DeniedApps, StringComparer.OrdinalIgnoreCase))
            changed(KindRange, AppCatalog.NameOf(key, Array.Empty<AdminPolicy.AllowedApp>()), "使える", "使えない", key);
        foreach (var key in before.DeniedApps.Except(after.DeniedApps, StringComparer.OrdinalIgnoreCase))
            changed(KindRange, AppCatalog.NameOf(key, Array.Empty<AdminPolicy.AllowedApp>()), "使えない", "使える", key);
        foreach (var drive in after.OpenWindowsDrives.Except(before.OpenWindowsDrives, StringComparer.OrdinalIgnoreCase))
            changed(KindRange, $"別の Windows のドライブ {drive}", "入口を閉じる", "開けておく", drive);
        foreach (var drive in before.OpenWindowsDrives.Except(after.OpenWindowsDrives, StringComparer.OrdinalIgnoreCase))
            changed(KindRange, $"別の Windows のドライブ {drive}", "開けておく", "入口を閉じる", drive);

        static string Place(WorkRange range, string path) =>
            range.Places.LastOrDefault(p => Same(p.Path, path)) is { } p ? WorkRangePlan.Word(p.Level) : "決めていない";
    }

    private static void CompareDecisions(AdminPolicy before, AdminPolicy after, Changed changed)
    {
        static string Word(Decision? d) => d == null ? "決めていない" : d.Answer == Decision.Keep ? "使えるまま" : "使わない";
        List<Decision> Of(AdminPolicy p) => p.Decisions.Where(d => Same(d.Account, after.ManagedAccount ?? "")).ToList();
        var old = Of(before);
        var now = Of(after);
        foreach (var target in old.Concat(now).Select(d => d.Target).Distinct(StringComparer.OrdinalIgnoreCase))
            changed(KindDecision, HandledList.Label(after, target),
                Word(old.LastOrDefault(d => Same(d.Target, target))), Word(now.LastOrDefault(d => Same(d.Target, target))), target);
    }

    /// <summary>画面を記録しなおしたときの、開いていた画面の違い。</summary>
    public static Entry CompareRecords(Profile? before, Profile after, string account)
    {
        // 同じ画面かは、アプリの場所・識別名と題名で決める（名前は変わることがあるため）。
        static string IdOf(ProfileEntry e) => $"{AppPermissionPanel.KeyOf(e)}|{e.CapturedWindowTitle}";
        static string NameOf(ProfileEntry e) => $"{AppNames.Of(e)}「{e.CapturedWindowTitle}」";
        static List<string> Only(List<ProfileEntry> some, List<ProfileEntry> others) =>
            some.ExceptBy(others.Select(IdOf), IdOf, StringComparer.OrdinalIgnoreCase).Select(NameOf).ToList();
        var old = before?.Entries ?? new List<ProfileEntry>();
        var now = after.Entries;
        var parts = new List<string>();
        if (Only(now, old) is { Count: > 0 } added) parts.Add("増えた：" + string.Join("、", added));
        if (Only(old, now) is { Count: > 0 } gone) parts.Add("なくなった：" + string.Join("、", gone));
        return new Entry
        {
            At = after.UpdatedAt, Account = account, Kind = KindRecord, Name = "画面の記録",
            Before = before == null ? "まだなし" : $"{old.Count} 件", After = $"{now.Count} 件",
            Detail = parts.Count > 0 ? string.Join("\n", parts) : "開いていた画面は同じ"
        };
    }
}
