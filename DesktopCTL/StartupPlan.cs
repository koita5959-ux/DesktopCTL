using System.Text.RegularExpressions;

namespace DesktopCTL;

/// <summary>
/// 「スタートアップ」で決めたこと（docs/企画_スタートアップ。2027-01-02利用者合意）。アカウントごとに、管理者の設定（AdminPolicy.Startup）に持つ。
/// 「続ける」の正は、アプリの許可（AdminPolicy.Apps）の1か所だけで、ここには持たない。アプリの許可をまだ一度も保存していない間だけ、
/// Pending に預け、最初の保存でアプリの許可へ渡す。
/// </summary>
internal sealed class StartupChoice
{
    public DateTime SavedAt { get; set; }
    /// <summary>管理者が画面で保存したか。false は、答えないまま固定したときに、そのときの登録を控えただけ。</summary>
    public bool ByHand { get; set; }
    /// <summary>再起動して確かめた日時。確かめていなければ null。</summary>
    public DateTime? CheckedAt { get; set; }
    /// <summary>控えたときに登録されていた起動項目（StartupPlan.IdOf）。ここにないものは「新しく増えた」。</summary>
    public List<string> Known { get; set; } = new();
    /// <summary>確かめたときに、登録のほかに自分で動いていたもの（StartupPlan.KeyOf）。</summary>
    public List<string> Seen { get; set; } = new();
    /// <summary>控えたときに許可してあったアプリ（StartupPlan.KeyOf）。あとから許可したものを「決めた」と見るため。以前の版の控えは null。</summary>
    public List<string>? Allowed { get; set; }
    /// <summary>アプリの許可を初めて保存するまで預かる、「続ける」にしたプログラム。</summary>
    public List<string> Pending { get; set; } = new();
}

/// <summary>スタートアップの決まり（画面・Windows に触れない判断だけ）。</summary>
internal static class StartupPlan
{
    private static readonly Regex VersionPart = new(@"\d+(\.\d+)+", RegexOptions.Compiled);

    /// <summary>
    /// 同じアプリかを見分ける鍵。更新で場所に入る版の番号が変わっても、同じものと見る（Google の更新係など）。
    /// ストアアプリは、場所でもパッケージの名前でも、同じ鍵にする。
    /// </summary>
    public static string KeyOf(string target)
    {
        string path = target.Trim().Trim('"');
        if (!path.Contains('\\')) return "STORE:" + path.Split('_', '!')[0].ToUpperInvariant();
        int store = path.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase);
        if (store >= 0 && path[(store + 13)..].Split('\\')[0].Split('_') is { Length: >= 3 } parts) return "STORE:" + parts[0].ToUpperInvariant();
        return VersionPart.Replace(Environment.ExpandEnvironmentVariables(path), "*").ToUpperInvariant();
    }

    /// <summary>そのプログラムだけを、止めたり続けたりできる許可の行。ほかの決まりで動くもの（Windows の中・許可したアプリの一部）は null。</summary>
    public static AdminPolicy.AllowedApp? OwnerOf(AdminPolicy policy, string program) =>
        policy.Apps.FirstOrDefault(a => a.Allowed && (AppComposition.SamePath(Environment.ExpandEnvironmentVariables(a.Key), program) || AppCatalog.IsSameProgram(a.Key, program) ||
            a.Key.Contains('!') && program.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) && KeyOf(a.Key) == KeyOf(program)));

    /// <summary>「続ける」を選べない理由。選べるなら null。</summary>
    public static string? WhyNotKeep(AdminPolicy policy, string program, IReadOnlyCollection<AdminPolicy.Prohibition> rows)
    {
        var reason = StopReason.Of(policy, program);
        if (reason.Kind == StopKind.AllowedButStopped) return null;
        if (reason.Kind == StopKind.Tool) return $"{reason.Name} で動く台本のため、今は「続ける」を選べません。";
        if (reason.Kind == StopKind.Install) return $"{reason.Name} は、更新のためのものです。更新は管理者が行うため、「続ける」を選べません。止めたままで構いません。";
        if (!reason.CanUse) return $"{reason.Name}：{reason.PlaceNote ?? reason.Short}。そのため「続ける」を選べません。";
        return ProhibitionJudge.ForPlace(program, rows) == ProhibitionJudge.Level.Forbid
            ? $"{reason.Name} は「仕事の範囲」で「開けない」にした場所にあるため、続けても動きません。先に「仕事の範囲」でその場所を変えてください。" : null;
    }

    /// <summary>登録された起動項目の見分け。名前・だれの分か・開くもので決める。</summary>
    public static string IdOf(SignInItems.Item item) =>
        $"{(item.Task ? "T" : "R")}|{(item.Everyone ? "ALL" : "OWN")}|{item.Name.ToUpperInvariant()}|{KeyOf(item.File.Length > 0 ? item.File : item.Program)}";

    /// <summary>控えたあとに増えた起動項目か。控えがなければ、比べるものがないため false。</summary>
    public static bool IsNew(StartupChoice? choice, SignInItems.Item item) => choice != null && !choice.Known.Contains(IdOf(item));

    /// <summary>
    /// 画面で「新しく増えた」と出すか。許可したアプリが自分で足す、決まった時刻の予定（ブラウザーや Office の更新など）と、ほかの画面で
    /// もう決めたものは数えない。found は、増えたことに気づいた日時（PcState.StartupFound）。
    /// </summary>
    public static bool IsNewHere(AdminPolicy? policy, SignInItems.Item item, IReadOnlyDictionary<string, DateTime> found) =>
        policy != null && IsNew(policy.Startup, item) && !(item.Task && !item.IsScript && AppCatalog.IsPathUsable(policy, item.Program)) &&
        !IsDecided(policy, item.Program, item.IsScript ? found.TryGetValue(IdOf(item), out var at) ? at : DateTime.MaxValue : null);

    /// <summary>
    /// 「試して直す」や「アプリの許可」で、もう決めたか。決めたことはここへ写さず、いつも設定から読む（直す前に戻せば、決めていない状態に戻る）。
    /// 台本は道具（PowerShell など）が同じでも別のもののため、since（気づいた日時）よりあとに決めたものだけを数える。
    /// </summary>
    public static bool IsDecided(AdminPolicy policy, string program, DateTime? since = null)
    {
        string key = KeyOf(program);
        return policy.LeftAt(t => KeyOf(t) == key) >= (since ?? DateTime.MinValue) ||
               policy.Startup?.Allowed is { } before && OwnerOf(policy, program) is { } owner && !before.Contains(KeyOf(owner.Key));
    }

    /// <summary>登録にないのに自分で動いたものが、確かめたときにはなかったものか。確かめていなければ false。</summary>
    public static bool IsNewOther(StartupChoice? choice, string target) => choice?.CheckedAt != null && !choice.Seen.Contains(KeyOf(target));

    /// <summary>
    /// 決まった間隔で始まっているか（自動で繰り返すもの）。人が続けて開きなおしたものと取り違えないよう、登録されたものは4回、
    /// そのほかは6回そろうまでは言わない。
    /// </summary>
    public static bool Repeats(IReadOnlyList<DateTime> starts, bool registered)
    {
        int need = registered ? 4 : 6;
        if (starts.Count < need) return false;
        var last = starts.OrderBy(t => t).TakeLast(need).ToList();
        var gaps = last.Zip(last.Skip(1), (a, b) => (b - a).TotalSeconds).ToList();
        double mean = gaps.Average();
        return mean >= 10 && gaps.All(g => Math.Abs(g - mean) <= mean * (registered ? 0.2 : 0.1));
    }

    private static readonly Regex Connects = new(@"\bnet(\.exe)?\s+use\b|New-SmbMapping|New-PSDrive|MapNetworkDrive", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>台本の文から、つなぐドライブを選ぶ。letters は、今つながっているネットワークのドライブ（"S:"）。</summary>
    public static List<string> DrivesIn(string text, IEnumerable<string> letters) =>
        !Connects.IsMatch(text) ? new()
            : letters.Where(l => Regex.IsMatch(text, $"(?<![A-Za-z]){Regex.Escape(l)}", RegexOptions.IgnoreCase)).ToList();

    public const string Unknown = "何をしているか分かりません";

    /// <summary>「していること」。言えるだけの手がかりがなければ、正直に「分かりません」と書く。</summary>
    public static string Doing(SignInItems.Item item, IReadOnlyCollection<string> drives, string company, string description, bool? window)
    {
        if (drives.Count > 0) return string.Join("・", drives) + " ドライブをつなぐ";
        string names = $"{item.Name} {Path.GetFileName(item.Program)}";
        if (item.File.Length == 0 && names.Contains("update", StringComparison.OrdinalIgnoreCase))
            return company.Length > 0 ? $"{company} のアプリを更新する" : "アプリを更新する";
        // 会社が付けた説明のうち、日本語で書かれたものだけを使う。英語の製品名を「していること」と見せない。
        if (item.File.Length == 0 && description.Any(c => c is >= '\u3040' and <= '\u30FF' or >= '\u4E00' and <= '\u9FFF')) return description;
        if (item.File.Length == 0 && !item.IsScript && AppCatalog.IsUnder(item.Program, Environment.GetFolderPath(Environment.SpecialFolder.Windows))) return "Windows の機能を動かす";
        return window == true ? "画面を開く" : Unknown;
    }

    /// <summary>固定したあとの起動が、控えたときと同じ結果になったか。控えで言えることがなければ null（動いたことだけでは、正常と言わない）。</summary>
    public static bool? SameResult(StartupCheck.Seen? before, bool runningNow, Func<string, bool> driveNow) =>
        before == null || !before.StillRunning && before.Drives.Count == 0 ? null
            : (!before.StillRunning || runningNow) && before.Drives.All(driveNow);
}
