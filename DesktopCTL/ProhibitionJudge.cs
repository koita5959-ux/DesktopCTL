namespace DesktopCTL;

/// <summary>
/// 「禁止の範囲」の決まりで、その場所・サイトがどう扱われるか（画面・Windows・ファイルに触れない）。
/// Windows に書いたもの（アクセス権・ブラウザーの設定）と同じ答えになることが唯一の基準。
/// </summary>
internal static class ProhibitionJudge
{
    /// <summary>扱い（強い順に大きい）。重なったら大きい方が勝つ。</summary>
    public enum Level { None, ReadOnly, Forbid }

    /// <summary>
    /// 場所。内側から外側へ見ていき、当たった禁止のうち一番強いものを採る。
    /// 例外に当たったら、それより外側の禁止は効かない。同じ場所に両方あれば禁止が勝つ。
    /// </summary>
    public static Level ForPlace(string path, IEnumerable<AdminPolicy.Prohibition> rows)
    {
        var hits = new List<(string At, Level Level)>();   // Level.None は例外
        foreach (var row in rows.Where(r => r.Kind == AdminPolicy.Prohibition.KindPlace))
        {
            if (SameOrUnder(path, row.Target)) hits.Add((Trim(row.Target), row.Level));
            foreach (var e in row.Except.Where(e => SameOrUnder(path, e))) hits.Add((Trim(e), Level.None));
        }
        var result = Level.None;
        foreach (var hit in hits.OrderByDescending(h => h.At.Length).ThenByDescending(h => h.Level))
        {
            if (hit.Level == Level.None) break;
            if (hit.Level > result) result = hit.Level;
        }
        return result;
    }

    /// <summary>サイト。名前が一番長く一致した決まりを採る（ブラウザーの判定と同じ）。同じ長さなら禁止が勝つ。</summary>
    public static Level ForSite(string url, IEnumerable<AdminPolicy.Prohibition> rows)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            return Level.None;
        var hits = new List<(string Host, Level Level)>();
        bool others = false;
        foreach (var row in rows)
        {
            if (row.Kind == AdminPolicy.Prohibition.KindSite && HostMatches(uri.IdnHost, row.Target))
                hits.Add((row.Target, Level.Forbid));
            if (row.Kind != AdminPolicy.Prohibition.KindOtherSites) continue;
            others = true;
            hits.AddRange(row.Except.Where(e => HostMatches(uri.IdnHost, e)).Select(e => (e, Level.None)));
        }
        return hits.Count > 0
            ? hits.OrderByDescending(h => h.Host.Length).ThenByDescending(h => h.Level).First().Level
            : others ? Level.Forbid : Level.None;
    }

    private static bool HostMatches(string host, string rule) =>
        host.Equals(rule, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + rule, StringComparison.OrdinalIgnoreCase);

    private static bool SameOrUnder(string path, string folder) =>
        Trim(path).Equals(Trim(folder), StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Trim(folder) + "\\", StringComparison.OrdinalIgnoreCase);

    private static string Trim(string p) => p.TrimEnd('\\');
}
