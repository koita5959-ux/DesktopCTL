namespace DesktopCTL;

/// <summary>止まった理由の種類。</summary>
internal enum StopKind
{
    /// <summary>「アプリの許可」に入っていない。</summary>
    NotAllowed,
    /// <summary>許可に入っていないが、許可したアプリの一部と分かる。</summary>
    PartOfAllowed,
    /// <summary>「仕事の範囲」で「使えない」に決めた。</summary>
    Denied,
    /// <summary>PCの設定や制限を変えられる道具。</summary>
    Tool,
    /// <summary>アプリを入れる・更新するためのもの。管理者が行う。</summary>
    Install,
    /// <summary>許可に入れられない場所にある。</summary>
    Place,
    /// <summary>許可してあるのに止まった。</summary>
    AllowedButStopped,
    /// <summary>どのアプリか分からない。</summary>
    Unknown
}

/// <summary>
/// 「なぜ止まるか」の1か所（docs/企画_試して直す/設計企画書.md 6-1）。お知らせの窓・「試して直す」の一覧と質問が、同じものを使う。
/// 判定そのものは AppCatalog・AppLockerRestriction に任せ、ここは種類と文だけを持つ。
/// </summary>
internal sealed record StopReason(StopKind Kind, string Name, string? Owner = null, string? PlaceNote = null)
{
    /// <summary>止まった記録の相手が、ストアアプリ（パッケージの名前だけ）か。</summary>
    public static bool IsPackage(string target) => !target.Contains('\\');

    public static StopReason Of(AdminPolicy policy, string? target) => Of(policy, target, target != null && IsPackage(target));

    public static StopReason Of(AdminPolicy policy, string? target, bool isPackage)
    {
        if (string.IsNullOrEmpty(target))
            return new(StopKind.Unknown, "アプリ");
        string name = BlockedAppLog.NameOf(target, isPackage, policy);
        if (!isPackage && AppCatalog.IsDenied(target, policy.Range.DeniedApps))
            return new(StopKind.Denied, name);
        bool restricted = isPackage
            ? new[] { "_8wekyb3d8bbwe!App", "_cw5n1h2txyewy!App" }.Any(tail => AppCatalog.IsRestrictedTool(target + tail))
            : AppCatalog.IsRestrictedTool(target);
        // 制限を変えられる道具でも、管理者が許可したものは「止めてある」と言わない。
        if (isPackage ? AppCatalog.IsPackageUsable(policy, target) : AppCatalog.IsPathUsable(policy, target))
            return new(StopKind.AllowedButStopped, name);
        if (AppCatalog.LooksLikeInstall(target))
            return new(StopKind.Install, name);
        if (restricted)
            return new(StopKind.Tool, name);
        if (!isPackage && AppLockerRestriction.UserLocationReason(target) is { } place)
            return new(StopKind.Place, name, PlaceNote: place);
        if (!isPackage && !AppCatalog.IsListedNotAllowed(target, policy.Apps) && policy.Apps.FirstOrDefault(a => a.Allowed && AppComposition.Covers(a, target)) is { } owner)
            return new(StopKind.PartOfAllowed, name, owner.Name);
        return new(StopKind.NotAllowed, name);
    }

    /// <summary>
    /// 選ぶだけで「使える」にできるか。PCの設定を変えられる道具（PowerShell など）は、お知らせから許可させない（2027-01-01利用者合意）。
    /// 台本が動こうとしただけで「使う」を選ばせ、意味の分からない許可を重ねさせていたため。要るときは、管理者が「アプリの許可」で選ぶ。
    /// </summary>
    public bool CanUse => Kind is StopKind.NotAllowed or StopKind.PartOfAllowed or StopKind.Denied;

    /// <summary>お知らせの窓に出す理由。</summary>
    public string Reason => Kind switch
    {
        StopKind.Unknown => "どのアプリが止まったかは、Windows の記録から見分けられませんでした。",
        StopKind.Denied => "「仕事の範囲」で「使えない」に決めてあります。",
        StopKind.Tool => "PCの設定や制限を変えられる道具のため、止めてあります。",
        StopKind.Install => "アプリを入れる・更新するためのものです。インストールと更新は管理者が行うため、止めてあります。このまま仕事を続けてください。",
        StopKind.AllowedButStopped => "許可してありますが、Windows が止めました。",
        StopKind.Place => "「アプリの許可」に入れられない場所にあるアプリです。",
        StopKind.PartOfAllowed => $"{Owner} は使えます。{Owner} が使おうとしたものが「アプリの許可」に入っていないため、Windows が止めました。",
        _ => "「アプリの許可」に入っていないため、Windows が止めました。"
    };

    /// <summary>お知らせの窓の「管理者の方へ」。</summary>
    public string Fix => CanUse
        ? "「管理者指定起動」を押すと、この内容から直せます。"
        : "「管理者指定起動」を押すと、どうすればよいかを見られます。";

    /// <summary>一覧の「分かっていること」。</summary>
    public string Short => Kind switch
    {
        StopKind.Unknown => "どのアプリかは、見分けられませんでした",
        StopKind.Denied => "「使えない」に決めてあります",
        StopKind.Tool => "PCの設定を変えられる道具のため、止めています",
        StopKind.Install => "入れる・更新するためのものは、管理者が行います",
        StopKind.AllowedButStopped => "許可してありますが、止まりました",
        StopKind.Place => "許可に入れられない場所にあります",
        StopKind.PartOfAllowed => $"{Owner} の一部のようです",
        _ => "「アプリの許可」に入っていません"
    };
}
