using System.Text.RegularExpressions;

namespace DesktopCTL;

/// <summary>
/// 起動のときの指示（コマンドライン）から、パスワードにあたる部分を伏せる。記録に残す前に必ず通す。
/// 迷うものは伏せる側に倒す（記録は持ち帰って読むものなので、漏れるより読めないほうがよい）。
/// </summary>
internal static class CommandLineMask
{
    private const int MaxLength = 1000;
    private const string Hidden = "***";
    private const string Value = "(?:\"[^\"]*\"?|'[^']*'?|[^\\s\"']+)";
    private const string Words = "[\\w-]*(?:password|passwd|passphrase|pwd|secret|token|api[-_]?key|access[-_]?key|private[-_]?key|credential)[\\w-]*|pass|auth";

    // サインインの受け渡しで、住所の後ろに付くもの（2026-12-28 標準_A 実機。Outlook・Thunderbird の認証で残っていた）。
    private const string SignIn = "authResult|code|state|nonce|session_state|code_challenge|login_hint|assertion|SAMLRequest|SAMLResponse|RelayState|client_info|ticket|sid|sig|signature|otp";
    private static readonly Regex SignInValue = New("((?:[?&#]|%(?:25)*(?:3F|26|23))(?:" + SignIn + ")(?:=|%(?:25)*3D))(?:(?!%(?:25)*26)[^&\\s\"'])+");
    private static readonly Regex SignedText = New("\\beyJ[\\w-]{8,}(?:\\.[\\w-]*)*");

    // プライベートの窓。題名に印が出ないブラウザー（Chrome のシークレットなど）は、ここでは見分けられない。
    private static readonly Regex PrivateWindow = New("\\[InPrivate\\]|プライベート ?(?:ブラウジング|ウィンドウ)|Private Browsing|[(（](?:シークレット|Incognito|Private|プライベート)[)）]");

    private static readonly (Regex Pattern, string With)[] Rules =
    {
        (SignInValue, "$1" + Hidden),
        (SignedText, Hidden),
        // //名前:パスワード@相手
        (New("(://[^/\\s:@\"]*:)[^/\\s@\"]+(@)"), "$1" + Hidden + "$2"),
        // Authorization: Bearer ...
        (New("\\b(bearer|basic)(\\s+)[\\w.~+/=-]{6,}"), "$1$2" + Hidden),
        // PowerShell に渡す、読めない形の指示。長さだけでは中身が分からないため、中身ごと伏せる。
        (New("((?:^|\\s)[-/]e(?:c|nc|ncodedcommand|ncoded)?\\s+)[A-Za-z0-9+/=]{16,}"), "$1" + Hidden),
        (New("(ConvertTo-SecureString\\s+(?:-String\\s+)?)" + Value), "$1" + Hidden),
        // --password 値、/pass:値、-token=値
        (New("((?:^|[\\s\"'])(?:--?|/)(?:" + Words + ")(?:\\s*[:=]\\s*|\\s+))(?![-/])" + Value), "$1" + Hidden),
        // password=値（指示の中の一部や、住所の後ろの ?token=値 も）
        (New("((?:^|[\\s;,&?{\"'])(?:" + Words + ")\"?\\s*[:=]\\s*)" + Value), "$1" + Hidden),
    };

    // 1文字の指定がパスワードになるもの。ほかのプログラムでは、違う意味で使われる（印刷の /p など）。
    private static readonly Regex ShortTools = New("(?:^|[\\\\/\"\\s])(?:psexec(?:64)?|paexec|mysql(?:dump|admin)?|7z[agr]?|rar|unrar|winrar|plink|pscp|psftp|sshpass)(?:\\.exe)?(?=[\"\\s]|$)");
    private static readonly Regex ShortOption = New("(\\s[-/]h?p[:=]?\\s*)" + Value);
    private static readonly Regex Curl = New("(\\s(?:-u|--user|-U|--proxy-user)[\\s=]*[\"']?[^\\s:\"']+:)[^\\s\"']+");
    private static readonly Regex CurlName = New("(?:^|[\\\\/\"\\s])curl(?:\\.exe)?(?=[\"\\s]|$)");
    private static readonly Regex NetUse = New("(\\bnet1?(?:\\.exe)?\"?\\s+use\\b)(.*)$");
    private static readonly Regex NetUser = New("(\\bnet1?(?:\\.exe)?\"?\\s+user\\s+" + Value + "\\s+)(?!/)" + Value);

    public static string Hide(string line)
    {
        try
        {
            line = line.Replace('\r', ' ').Replace('\n', ' ').Trim();
            // 長いものは、伏せてから切る（途中で切ると、形が崩れて伏せそこなう）。極端に長いものだけ先に短くする。
            if (line.Length > 32000) line = line[..32000];
            foreach (var (pattern, with) in Rules)
                line = pattern.Replace(line, with);
            if (ShortTools.IsMatch(line)) line = ShortOption.Replace(line, "$1" + Hidden);
            if (CurlName.IsMatch(line)) line = Curl.Replace(line, "$1" + Hidden);
            line = NetUse.Replace(line, m => m.Groups[1].Value + HidePositional(m.Groups[2].Value));
            line = NetUser.Replace(line, "$1" + Hidden);
            return line.Length <= MaxLength ? line : line[..MaxLength] + $"…（全{line.Length}文字）";
        }
        catch (RegexMatchTimeoutException)
        {
            return $"（伏せる処理が終わらないため、残さない。{line.Length}文字）";
        }
    }

    /// <summary>窓の題名を、記録に残せる形にする。サインインの文字列は伏せ、プライベートの窓は題名を残さない。</summary>
    public static string HideTitle(string title)
    {
        try
        {
            if (PrivateWindow.IsMatch(title)) return "（プライベートの窓。題名は残さない）";
            if (title.Contains('=') || title.Contains("%3D", StringComparison.OrdinalIgnoreCase)) title = SignInValue.Replace(title, "$1" + Hidden);
            return title.Contains("eyJ", StringComparison.Ordinal) ? SignedText.Replace(title, Hidden) : title;
        }
        catch (RegexMatchTimeoutException)
        {
            return $"（伏せる処理が終わらないため、残さない。{title.Length}文字）";
        }
    }

    // net use Z: \\相手\場所 パスワード /user:名前。文字・相手・/ で始まる指定のほかは、パスワードとみなす。
    private static string HidePositional(string rest) =>
        Regex.Replace(rest, "(?<=\\s)" + Value, m =>
        {
            string v = m.Value.Trim('"');
            return v.StartsWith('/') || v.StartsWith("\\\\") || v == "*" || Regex.IsMatch(v, "^([A-Za-z]|LPT\\d):?$|^LPT\\d:$") ? m.Value : Hidden;
        }, RegexOptions.None, TimeSpan.FromMilliseconds(200));

    private static Regex New(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
}
