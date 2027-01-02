using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DesktopCTL;

/// <summary>
/// 管理版の設定（docs/管理強化仕様 の policy.json にあたる）。管理者の画面が書き、
/// 利用者のアカウントは読むだけ。置き場所はアプリのフォルダー内の admin（関連ファイルをすべて
/// C:\MyApps のアプリのフォルダーで完結させる規則。2026-12-16）で、Administrators と SYSTEM
/// だけが書き込め、Users は読むだけにする。利用者も書き換えられる data の中には置かない
/// （data ごと名前を変えられると設定がないことにされるため）。昇格していない画面からは補助役（AdminHelper）が書く。
/// 持つもの（2026-12-16利用者合意。管理者のできること 2〜4）。
/// ・起動アカウント（記録した画面を再現するアカウント。サインイン画面に出るアカウントから選ぶ）
/// ・起動許可範囲（アプリ許可のチェックリスト。起動の固定中は、記録だけのモードで AppLocker へ書く。AppLockerRestriction）
/// ・起動の固定（固定中だけ、起動アカウントでの起動時に記録した画面を再現する。解除できる）
/// </summary>
internal sealed class AdminPolicy
{
    public int Version { get; set; } = 1;
    /// <summary>
    /// 人ごとの分（PersonalNames）が、だれのものか。読むときに付ける。ほかの人の分を、固定しているアカウントの設定として
    /// 保存しないための目印（Save で確かめる）。
    /// </summary>
    public string? SettingsOf { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public List<AllowedApp> Apps { get; set; } = new();
    /// <summary>許可範囲（Apps）を「許可範囲」の画面で保存した日時。これより新しい記録があれば、一覧を標準の状態で出す。</summary>
    public DateTime? AppsSavedAt { get; set; }
    /// <summary>起動アカウント名（PC名なし）。未指定はnull。</summary>
    public string? ManagedAccount { get; set; }
    /// <summary>起動の固定。trueの間だけ、全アカウント共通のスタートアップに登録する。</summary>
    public bool StartupFixed { get; set; }
    /// <summary>
    /// 実際に止めるか（docs/指示_仮の制限で実際に止める_v1.md 3章）。2026-12-17利用者合意で、
    /// 固定で true・解除で false にする（切り替えの画面はなくした）。固定中だけ効く。
    /// </summary>
    public bool RestrictionEnforced { get; set; }
    /// <summary>
    /// 固定を外すとき、固定する前の状態（自動サインインと、制限を働かせるサービスの起動方法）まで戻すか。
    /// 「解除する」では戻さず、かけたものを外すだけにする（2026-12-25利用者合意）。アンインストールの前と、
    /// 固定が安定せず取り消すときだけ true にする。その保存の間だけの指示で、ファイルには残さない。
    /// </summary>
    public bool RestoreOriginals { get; set; }
    /// <summary>許可範囲を Windows の実行判定（AppLocker）へ書いた結果。保存のたびに補助役が書く。</summary>
    public RestrictionState? Restriction { get; set; }
    /// <summary>起動の固定で変えた自動サインインと起動するOSの、固定する前の値と結果（BootSignInFixer）。</summary>
    public BootSignInState? BootSignIn { get; set; }
    /// <summary>起動の固定で当てたタスクバーの並びの、固定する前の値と結果（TaskbarLayoutFixer。段階A）。</summary>
    public TaskbarLayoutState? TaskbarLayout { get; set; }
    /// <summary>「起動の固定」の画面で、パスワードを空にすることを管理者が確かめたアカウント。これ以外は空にしない。</summary>
    public string? PasswordClearApprovedFor { get; set; }
    /// <summary>共有用のアカウントの名前とパスワード（未指定は PC／0000。管理者のアカウントの画面で変える）。</summary>
    public string? SharedAccountName { get; set; }
    public string? SharedAccountPassword { get; set; }
    /// <summary>利用者のアカウントの共有フォルダーと共有用のアカウントの結果（SharedFolderFixer）。</summary>
    public SharedFolderState? SharedFolder { get; set; }

    // ----- 仕事の範囲（docs/企画_仕事の範囲/設計企画書.md。2026-12-27利用者合意） -----
    /// <summary>人が決めた範囲。これが正。</summary>
    public WorkRange Range { get; set; } = new();
    /// <summary>「仕事の範囲」を保存した日時。一度も保存していなければ null で、何も書かない。</summary>
    public DateTime? RangeSavedAt { get; set; }
    /// <summary>Range と記録から計算した行（WorkRangePlan）。保存のたびに作りなおし、判定と書き込みが同じものを使う。</summary>
    public List<Prohibition> RangeRows { get; set; } = new();
    /// <summary>入口だけ閉じる、別の Windows のドライブ。</summary>
    public List<string> RangeEntrances { get; set; } = new();
    /// <summary>「仕事の範囲」を保存したときの、記録から入った場所とサイト。記録しなおしたときに、足した所・なくなった所を出す。</summary>
    public List<string> RangeAutoPlaces { get; set; } = new();
    /// <summary>「固定すると、こうなります」の文。場所は起動アカウントの画面でしか計算できないため、できたものを残す。</summary>
    public string RangeSentence { get; set; } = string.Empty;
    /// <summary>固定する前に、範囲だけを効かせて試している間 true（MainForm.RangeTest）。</summary>
    public bool RangeTrial { get; set; }
    /// <summary>今、範囲を効かせておくか。</summary>
    [JsonIgnore]
    public bool IsRangeActive => (StartupFixed || RangeTrial) && RangeSavedAt != null && !string.IsNullOrWhiteSpace(ManagedAccount);
    /// <summary>フォルダーに書くものがあるか。</summary>
    [JsonIgnore]
    public bool HasPlaceRows => RangeRows.Any(r => r.Kind == Prohibition.KindPlace) || RangeEntrances.Count > 0;
    /// <summary>「仕事の範囲」で、何か1つでも止めているか。</summary>
    [JsonIgnore]
    public bool HasRange => HasPlaceRows || !Range.CanSeeOtherSites || !Range.CanDownload || !Range.CanUseUsb || Range.DeniedApps.Count > 0;
    /// <summary>直近の保存での結果（画面に出す）。</summary>
    public List<string> RangeMessages { get; set; } = new();
    /// <summary>
    /// その保存の間だけの指示で、ファイルには残さない。RangeOnly＝範囲だけを揃え、ほかの設定には触れない。
    /// RangeLater＝範囲はこのあとの保存で効かせる（ファイルが多いと時間がかかるため、エクスプローラーを終わらせている間は書かない）。
    /// </summary>
    public bool RangeOnly { get; set; }
    public bool RangeLater { get; set; }

    // ----- 試して直す（docs/企画_試して直す/設計企画書.md 5章。2026-12-28利用者合意） -----
    /// <summary>止まったもの・使えたものに、管理者が決めた答え。「使う」「使えないようにする」は入れない（正は Apps と Range）。</summary>
    public List<Decision> Decisions { get; set; } = new();
    /// <summary>直す直前の設定。1回分だけ。ほかの画面から保存しなおしたら消す。</summary>
    public BeforeFix? Before { get; set; }
    /// <summary>あとから開けたものの控え（OpenedStep）。判定には使わない。ここにない許可は、はじめに決めたもの。</summary>
    public List<OpenedStep> Opened { get; set; } = new();
    /// <summary>「スタートアップ」で決めたこと（StartupPlan）。一度も決めていなければ null。</summary>
    public StartupChoice? Startup { get; set; }

    public bool HasDecision(string target, string answer) => Decisions.Any(d => d.Answer == answer && IsMine(d, target));

    public void Decide(string target, string answer)
    {
        Forget(target);
        Decisions.Add(new Decision { Account = ManagedAccount ?? string.Empty, Target = target, Answer = answer, At = DateTime.Now });
    }

    public void Forget(string target) => Decisions.RemoveAll(d => IsMine(d, target));

    /// <summary>「使わない」と決めた日時。target は、決めた相手の見分け。決めていなければ null。</summary>
    public DateTime? LeftAt(Func<string, bool> target) => Decisions.Where(d => d.Answer == Decision.Leave &&
        string.Equals(d.Account, ManagedAccount, StringComparison.OrdinalIgnoreCase) && target(d.Target)).Select(d => (DateTime?)d.At).Max();

    private bool IsMine(Decision d, string target) =>
        d.Target.Equals(target, StringComparison.OrdinalIgnoreCase) && string.Equals(d.Account, ManagedAccount, StringComparison.OrdinalIgnoreCase);

    /// <summary>1行のJSON（補助役へ渡す形）。</summary>
    public string ToSingleLineJson() =>
        JsonSerializer.Serialize(this, new JsonSerializerOptions(JsonOptions) { WriteIndented = false });

    public static AdminPolicy? FromJson(string json) =>
        JsonSerializer.Deserialize<AdminPolicy>(json, JsonOptions);

    public sealed class AllowedApp
    {
        /// <summary>照合の鍵。実行ファイルは利用者フォルダーを %LOCALAPPDATA% 等に置き換えたパス、パッケージアプリはAppUserModelId。</summary>
        public string Key { get; set; } = string.Empty;
        /// <summary>保存したときの名前。スタートメニューはアカウントごとに違うため、ほかのアカウントで見るときに使う。</summary>
        [System.Text.Json.Serialization.JsonPropertyName("name")]
        public string SavedName { get; set; } = string.Empty;
        /// <summary>見せる名前（AppNames）。同じアプリかどうかは、これではなく Key で決める。</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string Name { get => AppNames.Of(Key, SavedName); set => SavedName = value; }
        public bool Allowed { get; set; }
        /// <summary>remembered（記録した画面にある）／system（Windows標準）／startMenu（スタートメニューにある）</summary>
        public string Source { get; set; } = string.Empty;
        /// <summary>
        /// アプリの構成（2026-12-22利用者合意：アプリ＝入口の実行ファイル＋そこから動く関連のもの）。
        /// 入口のフォルダーは数えず、それ以外の場所にあるものだけを持つ。許可したとき、これも一緒に通す。
        /// </summary>
        public List<AppComponent> Components { get; set; } = new();
        /// <summary>構成を最後に集めた日時（置かれ方から集めた日時。動かして加えたものは各要素の日時）。</summary>
        public DateTime? ScannedAt { get; set; }
    }

    /// <summary>アプリの構成の1つ。Kind は file（その実行ファイル）／folder（フォルダーの中すべて）。</summary>
    public sealed class AppComponent
    {
        public string Path { get; set; } = string.Empty;
        public string Kind { get; set; } = "file";
        /// <summary>install（アンインストールの情報）／observed（動かして見つけた）／blocked（止められた記録から加えた）</summary>
        public string Source { get; set; } = string.Empty;
        public DateTime AddedAt { get; set; }
    }

    /// <summary>許可範囲を、起動して確かめた日時（2026-12-22利用者合意：保存の前に確かめる）。</summary>
    public DateTime? AppsTriedAt { get; set; }

    /// <summary>
    /// AppLocker へ書いた結果（docs/許可範囲リスト仕様_v0.1.md 6章の4）。1行ごとに作ったルールの識別子を持ち、
    /// 解除ではこの識別子のルールだけを取り除く。
    /// </summary>
    public sealed class RestrictionState
    {
        /// <summary>audit（記録だけ）／enforce（実際に止める）。</summary>
        public string Mode { get; set; } = "audit";
        /// <summary>全許可のルールを書いた、起動アカウント以外の標準ユーザー（「名前=SID」）。</summary>
        public List<string> OtherAccounts { get; set; } = new();
        /// <summary>Windows の中で止めた場所（制限を外せる道具・利用者が書ける場所）。</summary>
        public List<string> WindowsExceptions { get; set; } = new();
        /// <summary>applied／removed／notApplied／failed</summary>
        public string Status { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public DateTime? WrittenAt { get; set; }
        public string? UserSid { get; set; }
        /// <summary>書き込み後に読み戻し、識別子がそろっていたか。</summary>
        public bool Verified { get; set; }
        /// <summary>Windows が実際に反映したことまで確かめたか（待たなかったときは null）。</summary>
        public bool? Reflected { get; set; }
        public List<RuleRecord> Rules { get; set; } = new();
        /// <summary>管理者（Administrators）の全許可ルールの識別子。</summary>
        public List<string> AdminRuleIds { get; set; } = new();
        public List<SkippedApp> Skipped { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        /// <summary>種類（Exe／Appx）ごとのモード。</summary>
        public Dictionary<string, string> Collections { get; set; } = new();
        /// <summary>書く前の Application Identity サービスの起動方法。解除で戻す。</summary>
        public string? AppIdServiceOriginalStart { get; set; }
        public string? AppIdServiceStartNow { get; set; }
    }

    public sealed class BootSignInState
    {
        public bool SignInApplied { get; set; }
        public string? SignInAccount { get; set; }
        public string? OriginalAutoAdminLogon { get; set; }
        public string? OriginalDefaultUserName { get; set; }
        public string? OriginalDefaultDomainName { get; set; }
        public bool BootApplied { get; set; }
        /// <summary>固定する前の既定のOS（{…} の識別子）。</summary>
        public string? OriginalBootDefault { get; set; }
        public int? OriginalBootTimeout { get; set; }
        /// <summary>高速スタートアップを固定でオフにしたか。固定する前の値（HiberbootEnabled。なければnull＝解除で消す）。</summary>
        public bool FastStartupApplied { get; set; }
        public int? OriginalHiberbootEnabled { get; set; }
        /// <summary>ユーザーの切り替えを固定で隠したか。固定する前の値（HideFastUserSwitching。なければnull＝解除で消す）。</summary>
        public bool UserSwitchApplied { get; set; }
        public int? OriginalHideFastUserSwitching { get; set; }
        /// <summary>直近の保存での結果（画面に出す）。</summary>
        public List<string> Messages { get; set; } = new();
    }

    public sealed class TaskbarLayoutState
    {
        public bool Applied { get; set; }
        /// <summary>当てた先（起動アカウント）。</summary>
        public string? UserSid { get; set; }
        public string? Account { get; set; }
        /// <summary>固定する前のポリシーの値（なければnull＝解除で消す）。</summary>
        public string? OriginalStartLayoutFile { get; set; }
        public int? OriginalLockedStartLayout { get; set; }
        /// <summary>固定する前のサインアウト・ロック・パスワードの変更を隠す設定（なければnull＝解除で消す）。</summary>
        public int? OriginalNoLogoff { get; set; }
        public int? OriginalDisableLockWorkstation { get; set; }
        public int? OriginalDisableChangePassword { get; set; }
        /// <summary>並べたもの（「名前=中身」）。</summary>
        public List<string> Pins { get; set; } = new();
        /// <summary>直近の保存での結果（画面に出す）。</summary>
        public List<string> Messages { get; set; } = new();
    }

    public sealed class SharedFolderState
    {
        /// <summary>DesktopCTL が作った共有用のアカウントの名前と、当てたパスワード。</summary>
        public string? AccountName { get; set; }
        public string? Password { get; set; }
        public bool AccountCreated { get; set; }
        /// <summary>共有用のアカウントが使える状態か（サインインの拒否まで済んだ）。</summary>
        public bool AccountReady { get; set; }
        /// <summary>通信の許可（ファイルとプリンターの共有）を設定できたか。</summary>
        public bool FirewallApplied { get; set; }
        /// <summary>利用者のアカウントごとの共有フォルダー（複数の利用者に備える）。固定を解除しても残す。</summary>
        public List<SharedFolderEntry> Folders { get; set; } = new();
        public DateTime? WrittenAt { get; set; }
        /// <summary>直近の保存での結果（画面に出す）。</summary>
        public List<string> Messages { get; set; } = new();
    }

    public sealed class SharedFolderEntry
    {
        public string Account { get; set; } = string.Empty;
        public string ShareName { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public bool Ready { get; set; }
        public DateTime? CreatedAt { get; set; }
    }

    public sealed class RuleRecord
    {
        public string AppKey { get; set; } = string.Empty;
        public string AppName { get; set; } = string.Empty;
        public string RuleId { get; set; } = string.Empty;
        public string RuleName { get; set; } = string.Empty;
        public string Collection { get; set; } = string.Empty;
        /// <summary>publisher（発行元）／path（場所）</summary>
        public string Kind { get; set; } = string.Empty;
        public string Condition { get; set; } = string.Empty;
    }

    /// <summary>禁止の1行（判定は ProhibitionJudge、組み立ては RangeBuilder）。</summary>
    public sealed class Prohibition
    {
        public const string KindPlace = "place", KindSite = "site", KindOtherSites = "otherSites";
        public string Kind { get; set; } = string.Empty;
        /// <summary>フォルダーの場所／ホスト名。otherSites は空。</summary>
        public string Target { get; set; } = string.Empty;
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public ProhibitionJudge.Level Level { get; set; }
        /// <summary>例外で使える場所／見てよいサイト。</summary>
        public List<string> Except { get; set; } = new();
    }

    public sealed class SkippedApp
    {
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    // 解除（--release）でインストーラーが別の場所の実行ファイルから呼ぶときだけ、対象のインストール先を指す。
    private static string? _directoryOverride;

    public static string Directory => _directoryOverride ?? Path.Combine(AppPaths.ApplicationDirectory, "admin");

    /// <summary>インストーラーの初期化（InstallerCleanup）で、作業用の場所を管理者だけが書ける一時フォルダーへ向ける。</summary>
    internal static void UseDirectory(string directory) => _directoryOverride = directory;

    public static string PolicyPath => Path.Combine(Directory, "policy.json");

    /// <summary>
    /// アンインストール・「初期状態に戻す」の前に、インストーラーが付ける引数。
    /// 続けてインストール先のフォルダーを渡す（インストーラーは自分の持つ新しい実行ファイルから呼ぶため）。
    /// </summary>
    public const string ReleaseArgument = "--release";

    /// <summary>
    /// 起動の固定で Windows 側へ書いたもの（自動サインイン・起動するOS・タスクバー・AppLocker・
    /// 全アカウント共通の自動起動）を、固定する前の値へ戻す。admin フォルダーを消す前に呼ぶ
    /// （消すと固定する前の値がなくなり、戻せなくなるため）。中身は「解除する」での保存と同じ。
    /// 戻り値は終了コード：0＝戻した・戻すものなし、1＝失敗、2＝管理者の権限がない。
    /// </summary>
    public static int ReleaseForRemoval(string? installDirectory)
    {
        if (!string.IsNullOrWhiteSpace(installDirectory))
        {
            string dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory.Trim('"')));
            _directoryOverride = Path.Combine(dir, "admin");
            // ログは対象のインストール先へ続けて書く（「初期状態に戻す」ではログが残る）。
            string logDir = Path.Combine(dir, "data", "logs");
            if (System.IO.Directory.Exists(logDir))
                ExecutionLogger.Attach(Path.Combine(logDir, "current.log"));
        }
        ExecutionLogger.Info($"=== 解除（アンインストール・初期状態に戻す前） admin={Directory} exe={Environment.ProcessPath} ===");

        if (!AccountRole.IsElevated())
        {
            ExecutionLogger.Warn("Release: 管理者の権限で動いていないため何もしない");
            return 2;
        }

        var policy = LoadActive();
        if (policy == null)
        {
            ExecutionLogger.Info("Release: 管理者の設定なし → 自動起動の登録だけ消す");
            StartupRegistration.ApplyCommon(false);
            ExecutionLogger.Info("Release: フォルダーの守り " + WorkRangeFixer.RemoveAll().Message);
            ExecutionLogger.Info("Release: サイト・USB " + UserRangeFixer.RemoveAll().Message);
            ExecutionLogger.Info("Release: 「使わない」アプリの自動の動き " + BackgroundAppFixer.RemoveAll().Message);
            ExecutionLogger.Info("Release: エクスプローラーの一覧の共有 " + ExplorerEntryFixer.RemoveAll().Message);
            WriteReleaseEvent(0, "管理者の設定がないため、自動起動の登録だけを消しました。");
            return 0;
        }

        try
        {
            policy.StartupFixed = false;
            policy.PasswordClearApprovedFor = null;
            policy.RestoreOriginals = true;
            policy.Save();
            ExecutionLogger.Info(
                "Release: 完了 " +
                $"bootSignIn=[{string.Join(" / ", policy.BootSignIn?.Messages ?? new())}] " +
                $"taskbar=[{string.Join(" / ", policy.TaskbarLayout?.Messages ?? new())}] " +
                $"appLocker={policy.Restriction?.Status}:{policy.Restriction?.Message}");
            WriteReleaseEvent(0, string.Join("\n", new[]
            {
                string.Join("\n", policy.BootSignIn?.Messages ?? new()),
                string.Join("\n", policy.TaskbarLayout?.Messages ?? new()),
                "Windows の制限：" + (policy.Restriction?.Message ?? "なし")
            }.Where(s => !string.IsNullOrWhiteSpace(s))));
            return 0;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Release: 解除に失敗", ex);
            WriteReleaseEvent(1, "解除に失敗しました：" + ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// 解除の結果を Windows のイベントログ（アプリケーション、ソース DesktopCTL）に残す
    /// （docs/回答_段階Aの報告へ_v1.md 3章。アプリのフォルダーと一緒に消えないため）。
    /// Windows 標準の eventcreate を使う（本文を出す部品が Windows の中にあり、アンインストール後も読める）。
    /// 書くのは解除の結果と終了コードだけ。失敗しても解除は止めない。
    /// </summary>
    internal static void WriteReleaseEvent(int exitCode, string summary,
        string title = "DesktopCTL 解除（アンインストール・初期状態に戻す前）")
    {
        try
        {
            string text = $"{title} 終了コード={exitCode}\n{summary}";
            // eventcreate の本文は引数で渡すため、引用符を外し、長さを抑える。
            text = text.Replace("\"", "'");
            if (text.Length > 3000)
                text = text[..3000];
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "eventcreate.exe"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "/L", "APPLICATION", "/T", exitCode == 0 ? "INFORMATION" : "ERROR",
                                        "/SO", "DesktopCTL", "/ID", exitCode == 0 ? "100" : "101", "/D", text })
                psi.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(psi);
            if (process == null)
                return;
            process.StandardOutput.ReadToEnd();
            string err = process.StandardError.ReadToEnd();
            process.WaitForExit(15000);
            ExecutionLogger.Info($"Release: イベントログに残した exit={process.ExitCode} {err.Trim()}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"Release: イベントログに残せない error={ex.Message}");
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // ----- アカウントごとに分ける（2027-01-01利用者の依頼。日ごとに、使うアカウントを切り替えるため） -----
    // policy.json には、PC全体の分（固定・サインイン・タスクバー・共有・Windows の制限の結果）と、最後に保存した人
    // （ManagedAccount）の分が入る。Windows へ効かせるのは、いつもこの人の分。別の人が保存するときは、前の人の分を
    // accounts\{アカウント名}.json へ預けてから入れ替える。預けた分は、その人の画面と、管理者が状況を見るときに読む。

    /// <summary>人ごとの分。ここにない項目は、PC全体で1組。</summary>
    private static readonly System.Reflection.PropertyInfo[] Personal = new[]
    {
        nameof(Apps), nameof(AppsSavedAt), nameof(AppsTriedAt),
        nameof(Range), nameof(RangeSavedAt), nameof(RangeRows), nameof(RangeEntrances), nameof(RangeAutoPlaces), nameof(RangeSentence),
        nameof(Decisions), nameof(Before), nameof(Opened), nameof(Startup)
    }.Select(n => typeof(AdminPolicy).GetProperty(n)!).ToArray();

    /// <summary>人ごとの分を、from のものに置きかえる（null は、まだ何も決めていない状態）。</summary>
    private void TakePersonal(AdminPolicy? from, string? account)
    {
        from ??= new AdminPolicy();
        foreach (var p in Personal) p.SetValue(this, p.GetValue(from));
        SettingsOf = account;
    }

    private static bool SameAccount(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string ParkedPath(string account) => Path.Combine(Directory, AccountStore.FolderName, AccountStore.SafeName(account) + ".json");

    /// <summary>
    /// 読む。利用者のアカウントの画面では、そのアカウントの分。管理者のアカウントと、管理者の権限で動く処理では、
    /// 今 Windows へ効かせている分（LoadActive）。無い・読めないときは null。
    /// </summary>
    public static AdminPolicy? Load() => ReadsActive.Value ? LoadActive() : LoadFor(AccountRole.CurrentAccountName);

    private static readonly Lazy<bool> ReadsActive = new(AccountRole.IsAdministratorAccount);

    /// <summary>今 Windows へ効かせている設定（最後に保存した人の分）。固定・解除の土台と、Windows の設定との照合に使う。</summary>
    public static AdminPolicy? LoadActive()
    {
        var policy = ReadFile(PolicyPath);
        // 以前の版で「仕事の範囲」だけを先に保存したときは、名前が入っていない。保存できたのは、インストーラーで選んだアカウントだけ。
        if (policy != null) policy.SettingsOf = policy.ManagedAccount ?? DesignatedAccount.Read();
        return policy;
    }

    /// <summary>
    /// そのアカウントの分として読む。まだ何も決めていなければ、人ごとの分は空で返す（ほかの人の分は返さない）。
    /// ほかの人で固定している間は、ManagedAccount はその人のまま（画面が「このアカウントは対象外」と分かるように）。
    /// </summary>
    public static AdminPolicy? LoadFor(string account)
    {
        var policy = LoadActive();
        if (policy == null || SameAccount(policy.SettingsOf, account)) return policy;
        var own = ReadFile(ParkedPath(account));
        policy.TakePersonal(own, account);
        if (!policy.StartupFixed && !policy.RangeTrial)
            policy.ManagedAccount = own == null ? null : account;
        return policy;
    }

    /// <summary>預けてあるアカウントの名前。</summary>
    public static List<string> ParkedAccounts(string adminDirectory)
    {
        string dir = Path.Combine(adminDirectory, AccountStore.FolderName);
        return !System.IO.Directory.Exists(dir) ? new()
            : System.IO.Directory.GetFiles(dir, "*.json").Select(f => ReadFile(f)?.ManagedAccount).OfType<string>().ToList();
    }

    /// <summary>
    /// そのアカウントの記録・保存・固定を止める理由。してよければ null（2027-01-01利用者：固定できるのは1人だけ。だれかを固定している間は、
    /// ほかの人の固定も、許可の保存も断る。だれを固定するかは、そのアカウントで「固定する」を押して決める）。
    /// enforcing は、固定や範囲の試しのように、Windows へ制限を効かせるとき。前の人の制限が外れきっていなければ、それも断る。
    /// 画面で押す前と、管理者の権限で書く直前（Save）の両方で見る。
    /// </summary>
    public static string? WhyBlocked(string account, AdminPolicy? active, bool enforcing = false)
    {
        if (active == null || SameAccount(active.ManagedAccount ?? active.SettingsOf, account)) return null;
        string other = active.ManagedAccount ?? active.SettingsOf ?? "ほかのアカウント";
        return active.StartupFixed ? $"今は {other} で固定しています。\n固定できるアカウントは1つだけのため、{account} の記録・保存・固定はできません。\n\n先に {other} の固定を解除してください。"
            : active.RangeTrial ? $"{other} で「範囲を効かせて起動テスト」の範囲が残っています。\n\n先に {other} でサインインし、DesktopCTL を開いて外してください。"
            : enforcing && HasLeftover(active) ? $"{other} の制限が、まだ外れきっていません。\n\n「起動の固定」の「解除する」を押してから、もう一度行ってください。"
            : null;
    }

    /// <summary>固定も試しもしていないのに、Windows へ効かせた制限が残っているか。</summary>
    public static bool HasLeftover(AdminPolicy? active) =>
        active is { StartupFixed: false, RangeTrial: false } &&
        (!AppLockerRestriction.IsReleased(active) || WorkRangeFixer.ReadMarks().Count > 0);

    /// <summary>
    /// 保存を1つずつにする（ユーザーの切り替えで、2人の画面が同時に開いていることがあるため）。
    /// 確かめてから書き終わるまでの間に、ほかの保存が入らない。プログラムが途中で終わっても、印は残らない。
    /// </summary>
    private static FileStream TakeTurn()
    {
        string path = Path.Combine(Directory, "save.lock");
        for (int i = 0; ; i++)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i >= 40) throw new PolicyBlockedException("ほかの画面で設定を保存しています。終わってから、もう一度行ってください。");
                Thread.Sleep(250);
            }
        }
    }

    private static AdminPolicy? ReadFile(string path)
    {
        if (!File.Exists(path))
            return null;
        try
        {
            return JsonSerializer.Deserialize<AdminPolicy>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"AdminPolicy: 読み込みに失敗 path={path}", ex);
            return null;
        }
    }

    private static void WriteFile(string path, AdminPolicy policy)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(policy, JsonOptions));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>
    /// 保存する人が変わるとき、前の人の分を預ける。預けた分を読みなおして同じことを確かめ、違えば例外にして保存そのものを止める
    /// （前の人の設定を失わないため）。
    /// </summary>
    private static void Park(AdminPolicy active)
    {
        string account = active.SettingsOf!, path = ParkedPath(account);
        var parked = new AdminPolicy { ManagedAccount = account, UpdatedAt = active.UpdatedAt, UpdatedBy = active.UpdatedBy };
        parked.TakePersonal(active, account);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        WriteFile(path, parked);
        if (ReadFile(path)?.ToSingleLineJson() != parked.ToSingleLineJson())
            throw new IOException($"{account} の設定を預けられませんでした。");
        ExecutionLogger.Info($"AdminPolicy: 前の人の設定を預けた account={account} アプリ={parked.Apps.Count} path={path}");
    }

    /// <summary>
    /// 人ごとの分を、一度も保存していない状態に戻す（プロファイルの初期化。AccountReset）。前の分は keptPath へ写して、読み戻せてから消す。
    /// PC全体の分と、ほかの人の分は変えない。名前は残す（空にすると、インストーラーで選んだ別の人の分と取り違えるため）。
    /// </summary>
    internal static void ForgetPersonal(string account, string keptPath)
    {
        using var turn = TakeTurn();
        var active = LoadActive();
        if (active == null)
        {
            if (File.Exists(PolicyPath)) throw new IOException("管理者の設定を読めませんでした。");
            return;
        }
        bool inActive = SameAccount(active.SettingsOf, account);
        if (inActive && (active.StartupFixed || active.RangeTrial))
            throw new PolicyBlockedException($"{account} は固定中か、範囲の試しが残っています。");
        string parkedPath = ParkedPath(account);
        bool parked = File.Exists(parkedPath);
        if (!inActive && !parked) return;
        if (inActive)
        {
            var kept = new AdminPolicy { ManagedAccount = account, UpdatedAt = active.UpdatedAt, UpdatedBy = active.UpdatedBy };
            kept.TakePersonal(active, account);
            WriteFile(keptPath, kept);
            if (ReadFile(keptPath)?.ToSingleLineJson() != kept.ToSingleLineJson()) throw new IOException("前の設定を控えられませんでした。");
            active.TakePersonal(null, account);
            active.ManagedAccount = account;
            active.UpdatedAt = DateTime.Now;
            active.UpdatedBy = WindowsIdentity.GetCurrent().Name;
            WriteFile(PolicyPath, active);
        }
        // 読めない形でも、前の許可として使われないように、必ずよける。
        if (parked) File.Move(parkedPath, inActive ? keptPath + ".parked" : keptPath);
        if (LoadFor(account) is { } now && (now.Apps.Count > 0 || now.AppsSavedAt != null || now.RangeSavedAt != null || now.Decisions.Count > 0 || now.Startup != null))
            throw new IOException("前の設定が残っています。");
        ExecutionLogger.Info($"AdminPolicy: 人ごとの分をはじめからにした account={account} policy.json={inActive} 預けた分={parked}");
    }

    /// <summary>
    /// 書く（管理者の権限が必要）。フォルダーの権限は毎回あるべき形に整え、起動の固定に合わせて
    /// 全アカウント共通のスタートアップへの登録も揃える。
    /// </summary>
    public void Save()
    {
        EnsureProtectedDirectory();
        using var turn = TakeTurn();
        // 前回の識別子や、固定する前の値は、受け取った内容ではなく保存済みのファイルから取る。
        var saved = LoadActive();
        ManagedAccount ??= SettingsOf;
        bool enforcing = StartupFixed || RangeTrial;
        // ほかの人を固定している間は、ここで必ず止める。画面が古いまま押されても、固定の相手が入れ替わらない。
        string? blocked = ManagedAccount == null ? null : WhyBlocked(ManagedAccount, saved, enforcing);
        if (blocked == null && enforcing && SettingsOf != null && !SameAccount(SettingsOf, ManagedAccount))
            blocked = WhyBlocked(SettingsOf, saved, enforcing) ?? "設定の持ち主と、固定するアカウントが違います。画面を開きなおしてください。";
        if (blocked != null)
        {
            ExecutionLogger.Warn($"AdminPolicy: 保存を断った account={ManagedAccount} of={SettingsOf} 固定中={saved?.ManagedAccount} fixed={StartupFixed} trial={RangeTrial}");
            throw new PolicyBlockedException(blocked);
        }
        if (SettingsOf != null && !SameAccount(SettingsOf, ManagedAccount))
        {
            // ほかの人の画面から、固定の解除などをしたとき。人ごとの分は、固定しているアカウントの今の分のままにする。
            ExecutionLogger.Warn($"AdminPolicy: {SettingsOf} の分を {ManagedAccount} の設定にしない");
            TakePersonal(LoadFor(ManagedAccount!), ManagedAccount);
        }
        SettingsOf = ManagedAccount;
        // 変更履歴は、同じ人の前の分と比べる。
        var mine = ManagedAccount == null ? saved : LoadFor(ManagedAccount);
        if (saved?.SettingsOf is { Length: > 0 } last && !SameAccount(last, ManagedAccount))
        {
            // 以前の形の画面の記録は、持ち主が分かるうちに、その人の分にしておく。
            if (!AccountStore.TakeOver()) throw new IOException($"{last} の前の画面の記録を、その人の分として残せませんでした。");
            Park(saved);
        }
        else if (saved == null && File.Exists(PolicyPath))
            File.Copy(PolicyPath, $"{PolicyPath}.unreadable_{DateTime.Now:yyyyMMdd_HHmmss}");
        OpenedSteps.Reconcile(this);
        // 試しは、範囲だけの保存（試しの始めと終わり）でしか続けない。固定・解除では必ず終わる。
        if (!RangeOnly || StartupFixed)
            RangeTrial = false;
        if (RangeOnly && saved != null && saved.StartupFixed == StartupFixed)
        {
            // アプリの扱いが変わったときだけ、制限を書きなおす（タスクバーやサインインには触れない）。
            Restriction = StartupFixed && AppContent(this) != AppContent(saved)
                ? AppLockerRestriction.Reconcile(this, saved.Restriction)
                : saved.Restriction;
            BootSignIn = saved.BootSignIn;
            TaskbarLayout = saved.TaskbarLayout;
            SharedFolder = saved.SharedFolder;
        }
        else
        {
            ReconcileWindows(saved);
        }
        // フォルダーの守りは、共有フォルダーができたあとに揃える。
        RangeMessages = RangeLater && StartupFixed
            ? new List<string> { "仕事の範囲は、まだ効かせていません。" }
            : WorkRangeFixer.Reconcile(this).Concat(UserRangeFixer.Reconcile(this)).ToList();
        // 「使わない」と決めたストアアプリが、裏で自動で動かないようにする（固定中だけ。ほかでは元へ戻す）。
        RangeMessages.AddRange(BackgroundAppFixer.Reconcile(this));
        // エクスプローラーの左の一覧に、共有フォルダーを出す（解除では消す。共有フォルダーができたあとに揃える）。
        RangeMessages.AddRange(ExplorerEntryFixer.Reconcile(this, releasing: RestoreOriginals || saved?.StartupFixed == true && !StartupFixed));
        RangeOnly = false;
        RangeLater = false;
        RestoreOriginals = false;
        UpdatedAt = DateTime.Now;
        UpdatedBy = WindowsIdentity.GetCurrent().Name;
        WriteFile(PolicyPath, this);
        // 預けていた自分の分は、policy.json に入ったので消す（古い分を残さない）。
        if (ManagedAccount != null && ReadFile(ParkedPath(ManagedAccount)) != null)
            File.Delete(ParkedPath(ManagedAccount));
        ChangeLog.Add(ChangeLog.Compare(mine, this, UpdatedAt.Value, saved?.ManagedAccount));
        StartupRegistration.ApplyCommon(StartupFixed);
        // 閲覧用のフォルダーへ、保存した設定と画面の記録の写しを置く。
        SharedFolderFixer.WriteCopies(this, PolicyPath);
        SettingsCheck.Log("保存の直後", this);
    }

    /// <summary>制限の書き込みに関わる、アプリの扱い。</summary>
    private static string AppContent(AdminPolicy policy) => JsonSerializer.Serialize(new { policy.Apps, policy.Range.DeniedApps }, JsonOptions);

    /// <summary>範囲のほかの、Windows 側の設定を揃える。</summary>
    private void ReconcileWindows(AdminPolicy? saved)
    {
        Restriction = AppLockerRestriction.Reconcile(this, saved?.Restriction);
        // 自動サインインと起動するOSを揃える。固定する前の値は保存済みのファイルから引き継ぐ。
        BootSignIn = BootSignInFixer.Reconcile(this, saved?.BootSignIn);
        // タスクバーの並びを記録から作り直す（段階A）。admin の権限を整えた後に admin\taskbar へ書く。
        TaskbarLayout = TaskbarLayoutFixer.Reconcile(this, saved?.TaskbarLayout);
        // 利用者のアカウントの共有フォルダーと共有用のアカウントをそろえる。結果は保存済みのファイルから引き継ぐ。
        SharedFolder = SharedFolderFixer.Reconcile(this, saved?.SharedFolder);
    }

    internal static void EnsureProtectedDirectory()
    {
        var info = System.IO.Directory.CreateDirectory(Directory);
        var security = new DirectorySecurity();
        // 親（アプリのフォルダー）の権限を引き継がず、ここで決めた3つだけにする。
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }
}

/// <summary>ほかのアカウントを固定しているなどの理由で、保存を断ったとき。Message はそのまま画面に出す。</summary>
internal sealed class PolicyBlockedException(string message) : Exception(message);

/// <summary>「試して直す」で管理者が決めた答え。</summary>
internal sealed class Decision
{
    public const string Leave = "leave", Keep = "keep";
    /// <summary>どのアカウントの分か（同じアプリでも、人によって要る・要らないが違うため）。</summary>
    public string Account { get; set; } = string.Empty;
    /// <summary>お知らせの Target と同じ形。</summary>
    public string Target { get; set; } = string.Empty;
    /// <summary>leave＝使わない・このまま、keep＝使えるまま。</summary>
    public string Answer { get; set; } = string.Empty;
    public DateTime At { get; set; }
}

/// <summary>「直す前に戻す」ための、直す直前の設定。</summary>
internal sealed class BeforeFix
{
    public DateTime At { get; set; }
    public List<AdminPolicy.AllowedApp> Apps { get; set; } = new();
    public WorkRange Range { get; set; } = new();
    public DateTime? AppsSavedAt { get; set; }
    public DateTime? RangeSavedAt { get; set; }
    public List<string> RangeAutoPlaces { get; set; } = new();
    public List<Decision> Decisions { get; set; } = new();

    public static BeforeFix Of(AdminPolicy p, DateTime at) => new()
    {
        At = at, Apps = p.Apps, Range = p.Range.Copy(), AppsSavedAt = p.AppsSavedAt, RangeSavedAt = p.RangeSavedAt,
        RangeAutoPlaces = p.RangeAutoPlaces.ToList(), Decisions = p.Decisions.ToList()
    };

    /// <summary>直す前へ戻した設定（場所の行は、保存のときに計算しなおされる）。</summary>
    public AdminPolicy Restore(AdminPolicy now)
    {
        var policy = AdminPolicy.FromJson(now.ToSingleLineJson())!;
        policy.Apps = Apps;
        policy.Range = Range.Copy();
        policy.AppsSavedAt = AppsSavedAt;
        policy.RangeSavedAt = RangeSavedAt;
        policy.RangeAutoPlaces = RangeAutoPlaces.ToList();
        policy.Decisions = Decisions.ToList();
        policy.Before = null;
        if (RangeSavedAt == null)
        {
            // 一度も保存していない状態へ戻すと、行は計算しなおされないため、ここで空にする。
            policy.RangeRows = new();
            policy.RangeEntrances = new();
            policy.RangeSentence = string.Empty;
        }
        return policy;
    }
}
