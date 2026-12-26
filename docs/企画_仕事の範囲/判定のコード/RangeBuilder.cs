namespace DesktopCTL;

/// <summary>
/// 「仕事の範囲」で選んだ強さと場所を、禁止と例外の行に直す（画面・Windows・ファイルに触れない）。
/// 記録から出した場所は毎回ここで計算しなおすので、保存しない。人が決めた場所だけを保存する。
/// </summary>
internal static class RangeBuilder
{
    public enum Strength { None, Weak, Medium, Strong }

    /// <param name="chosen">人が決めた場所と扱い（None＝使える）。</param>
    /// <param name="automatic">記録した画面の場所と、許可したアプリの場所。</param>
    /// <param name="elsewhere">「ほか」の場所：C 以外の内蔵ドライブ（別の Windows を除く）と、C の直下に作ったフォルダー。</param>
    /// <param name="desktop">デスクトップ。「中」から見るだけ。</param>
    /// <param name="documents">ドキュメント・ピクチャ。「強い」で見るだけ。</param>
    public static List<AdminPolicy.Prohibition> Places(Strength strength,
        IReadOnlyDictionary<string, ProhibitionJudge.Level> chosen,
        IEnumerable<string> automatic, IEnumerable<string> elsewhere, string desktop, IEnumerable<string> documents)
    {
        var human = chosen.Select(c => Row(c.Key, c.Value)).ToList();
        var humanBans = human.Where(r => r.Level != ProhibitionJudge.Level.None).ToList();
        var outside = new List<AdminPolicy.Prohibition>();
        if (strength != Strength.None)
            outside.AddRange(elsewhere.Select(d => Row(d,
                strength == Strength.Weak ? ProhibitionJudge.Level.ReadOnly : ProhibitionJudge.Level.Forbid)));
        if (strength >= Strength.Medium)
            outside.Add(Row(desktop, ProhibitionJudge.Level.ReadOnly));
        if (strength == Strength.Strong)
            outside.AddRange(documents.Select(f => Row(f, ProhibitionJudge.Level.ReadOnly)));

        // 人が決めた禁止は、記録より強い。その中にある記録の場所は、例外にしない。
        var auto = automatic.Where(a => !human.Any(h => Same(h.Target, a)) && !humanBans.Any(h => Contains(h.Target, a)))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(a => Row(a, ProhibitionJudge.Level.None)).ToList();

        // 場所そのものが、強さで決まる所と同じなら、場所の決まりだけを使う。
        outside.RemoveAll(o => human.Concat(auto).Any(p => Same(p.Target, o.Target)));

        foreach (var place in human.Concat(auto))
            foreach (var row in outside.Concat(humanBans))
                if (row.Level > place.Level && Contains(row.Target, place.Target))
                    row.Except.Add(place.Target);
        return outside.Concat(humanBans).ToList();
    }

    private static AdminPolicy.Prohibition Row(string path, ProhibitionJudge.Level level) =>
        new() { Kind = AdminPolicy.Prohibition.KindPlace, Target = path, Level = level };

    private static bool Same(string a, string b) =>
        a.TrimEnd('\\').Equals(b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static bool Contains(string folder, string path) =>
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) && !Same(folder, path);
}
