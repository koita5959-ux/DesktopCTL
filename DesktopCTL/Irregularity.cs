namespace DesktopCTL;

/// <summary>見立て。並べる順でもある。</summary>
internal enum Finding
{
    /// <summary>改善が必要そう。</summary>
    Need,
    /// <summary>必要か、確かめてほしい。</summary>
    Check,
    /// <summary>決めたとおりに止まっている。</summary>
    AsDecided,
    /// <summary>裏で動こうとしただけ。</summary>
    Quiet
}

/// <summary>
/// イレギュラーの見立て（2026-12-30利用者合意）。システムログの流れ（何を開いたか・何が呼んだか・止まったか・窓がどう動いたか）から決め、
/// 理由の文を必ず付ける。決めるのは管理者で、ここから許可を変えることはない。
/// ・人が開いたものか、許可したアプリが裏で使おうとしたものか、どちらでもないものか、で分ける（時刻の近さでは決めない）
/// ・許可の設定だけでは決めない。止まったあと、同じものを開きなおしているかを一番の手がかりにする
/// </summary>
internal static class Irregularity
{
    // 流れの中で、そのものがだれのために動こうとしたか（NoticeLog.Entry.Source）。
    /// <summary>人が開いたファイル・アプリが、そのために使おうとした。</summary>
    public const string ByPerson = "person";
    /// <summary>動いているアプリが、裏で使おうとした。</summary>
    public const string ByApp = "app";
    /// <summary>Windows か、サインインのときの自動の起動。</summary>
    public const string ByWindows = "windows";

    /// <summary>開きなおしと見る間隔。</summary>
    private static readonly TimeSpan RetryWithin = TimeSpan.FromMinutes(5);

    // 開かれたファイルに代わって動くだけで、それ自体は「使っているアプリ」ではないもの。
    private static readonly HashSet<string> Hosts = new(StringComparer.OrdinalIgnoreCase)
        { "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe", "conhost.exe", "openconsole.exe", "windowsterminal.exe" };
    private static readonly HashSet<string> SystemParts = new(StringComparer.OrdinalIgnoreCase)
        { "svchost.exe", "services.exe", "wininit.exe", "winlogon.exe", "userinit.exe", "sihost.exe", "taskhostw.exe", "runtimebroker.exe", "dllhost.exe", "smss.exe", "csrss.exe" };

    /// <summary>止まった1行を、だれのために動こうとしたものかに分ける。Caller は、使おうとしたアプリの場所。auto は、サインインのときの自動の起動か。</summary>
    public static (string Source, string Caller) SourceOf(FlowLine stop, bool auto)
    {
        var callers = stop.Chain.Skip(1).Where(c => !IsOurs(c)).ToList();
        // 開いたものに一番近いアプリを選ぶ。その先の部品ではなく、管理者が知っている名前で伝えるため。
        string? app = callers.LastOrDefault(c => !Hosts.Contains(Path.GetFileName(c)) && !SystemParts.Contains(Path.GetFileName(c)));
        bool ours = stop.Chain.Skip(1).Any(IsOurs);
        if (app != null && !stop.Chain.Any(c => SystemParts.Contains(Path.GetFileName(c)))) return (ByApp, app);
        return stop.Rooted && !auto && !ours ? (ByPerson, "") : (ByWindows, "");
    }

    private static bool IsOurs(string path) => Path.GetFileName(path).Equals("DesktopCTL.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>同じ相手のお知らせをまとめて見立てる。Why は、管理者に見せる理由（1文から2文）。</summary>
    public static (Finding Finding, string Why) Judge(IReadOnlyCollection<NoticeLog.Entry> entries, StopReason reason)
    {
        // 流れの記録がない分（前の版のもの、記録役が動いていないPC）は、窓が出た＝人が開いたと見る。
        var person = entries.Where(e => !e.Auto && e.Source is ByPerson or "").OrderBy(e => e.At).ToList();
        if (reason.Kind == StopKind.Install)
            return person.Count > 0 ? (Finding.Check, "人が、アプリを入れる・更新しようとして止まりました。仕事に要るものなら、管理者が固定を解除して行ってください。")
                : (Finding.AsDecided, "アプリの更新が裏で動こうとしました。更新は管理者が行う決まりのとおり、止まっています。");
        if (person.Count > 0)
        {
            var retried = person.GroupBy(e => e.Opened.Length > 0 ? e.Opened : e.Target, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Name: Shown(g.First(), reason), Times: Tries(g))).OrderByDescending(g => g.Times).First();
            if (retried.Times > 1)
                return (Finding.Need, $"{retried.Name}が止まり、5分以内に開きなおしています（続けて{retried.Times}回開いた）。困っている可能性が高いです。");
            if (reason.Kind == StopKind.AllowedButStopped)
                return (Finding.Need, "許可してあるのに、開いたときに止まりました。");
            if (person.FirstOrDefault(e => e.Vanished) is { } gone)
                return (Finding.Need, $"{Shown(gone, reason)}を開いたあと、画面が出ないまま終わりました。");
            if (reason.Kind == StopKind.Denied)
                return (Finding.AsDecided, "「使えない」に決めたとおり、止まっています。");
            var openings = person.Select(e => e.Opened).Where(o => o.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (openings.Count > 1)
                return (Finding.Need, $"{string.Join("、", openings.Take(3).Select(Quote))}のどれを開いても、ここで止まっています。");
            return (Finding.Check, openings.Count == 1 ? $"{Quote(openings[0])}を開いたときに止まりました。仕事で使うものかを確かめてください。"
                : "人が開こうとして止まりました。仕事で使うものかを確かめてください。");
        }
        var apps = entries.Where(e => !e.Auto && e.Source == ByApp).Select(e => e.Caller).Where(c => c.Length > 0).Distinct().ToList();
        if (apps.Count > 0)
            return reason.Kind == StopKind.Denied ? (Finding.AsDecided, $"{string.Join("、", apps.Take(3))} が裏で使おうとしましたが、「使えない」に決めたとおり止まっています。")
                : (Finding.Check, $"{string.Join("、", apps.Take(3))} が裏で使おうとして止まりました。{(apps.Count == 1 ? "このアプリ" : "これらのアプリ")}の動きに困ったことがなければ、このままで構いません。");
        return (Finding.Quiet, "人が開いたものではなく、裏で自動で動こうとしただけです。");
    }

    /// <summary>5分以内に続けて開いた回数のうち、一番多いもの。同じ1回の中で何度止まっても、1回と数える。</summary>
    private static int Tries(IEnumerable<NoticeLog.Entry> entries)
    {
        int best = 0, run = 0;
        DateTime last = DateTime.MinValue;
        foreach (var at in entries.Select(e => e.OpenedAt ?? e.At).Distinct().OrderBy(t => t))
        {
            run = at - last <= RetryWithin ? run + 1 : 1;
            last = at;
            best = Math.Max(best, run);
        }
        return best;
    }

    private static string Shown(NoticeLog.Entry e, StopReason reason) => e.Opened.Length > 0 ? Quote(e.Opened) : $"「{reason.Name}」";
    public static string Quote(string path) =>
        $"「{(path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? AppNames.Of(path) : Path.GetFileName(path))}」";

    public static string Word(Finding finding) => finding switch
    {
        Finding.Need => "改善が必要そう", Finding.Check => "確かめてほしい", Finding.AsDecided => "決めたとおり", _ => "気にしなくてよい"
    };
}
