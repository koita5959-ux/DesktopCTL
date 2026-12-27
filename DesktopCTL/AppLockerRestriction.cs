using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 許可範囲を Windows の実行判定（AppLocker）へつなぐ（docs/許可範囲リスト仕様_v0.1.md 6章・6-2・7章）。
/// 管理者の設定の保存（AdminPolicy.Save。管理者の権限で動く）のたびに、あるべき状態へ揃える。
/// ・起動の固定中で起動アカウントが標準ユーザー：記録だけ（監査）のモードでルールを書く
/// ・それ以外（固定の解除など）：DesktopCTL が書いたルールだけを取り除く
/// 書いたルールの識別子は policy.json（Restriction）とログに残す。「実際に止める」（強制）は
/// 管理者が「起動の固定」の画面で選んだときだけ（docs/指示_仮の制限で実際に止める_v1.md）。
/// ・仮の②：起動アカウントに Windows の中（%WINDIR%）と Windows の部品のストアアプリを通す。
///   例外として、制限を外せる道具・設定・台本を動かすもの・利用者が書ける Windows の中の場所を止める
/// ・起動アカウント以外の標準ユーザーには全許可を書く（止めるモードで画面が真っ暗にならないように）
/// 実際の書き込みは同梱の AppLockerRestriction.ps1（Windows 標準の AppLocker のコマンド）で行う。
/// </summary>
internal static class AppLockerRestriction
{
    public const string ModeAudit = "audit";
    public const string ModeEnforce = "enforce";

    public const string StatusApplied = "applied";
    public const string StatusRemoved = "removed";
    public const string StatusNotApplied = "notApplied";
    public const string StatusFailed = "failed";

    private static readonly JsonSerializerOptions ScriptJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// policy の内容に合わせて AppLocker を揃え、結果（policy.json に残すもの）を返す。例外は投げない。
    /// previous は保存前の policy.json にあった結果（前回の識別子を消すために使う）。
    /// </summary>
    public static AdminPolicy.RestrictionState? Reconcile(AdminPolicy policy, AdminPolicy.RestrictionState? previous)
    {
        bool hadOurs = previous != null &&
                       (previous.Rules.Count > 0 || previous.AdminRuleIds.Count > 0 ||
                        !string.IsNullOrEmpty(previous.AppIdServiceOriginalStart));

        string? account = policy.ManagedAccount;
        string mode = policy.RestrictionEnforced ? ModeEnforce : ModeAudit;
        string? notApplyReason = null;
        if (!policy.StartupFixed)
            notApplyReason = "起動の固定をしていないため、制限は書いていません（固定したときに効きます）。";
        else if (string.IsNullOrWhiteSpace(account))
            notApplyReason = "起動アカウントが未指定のため、制限は書いていません。";
        else if (AccountRole.IsAdministratorMember(account))
            notApplyReason = $"起動アカウント {account} は管理者のため、制限は書いていません（標準ユーザーだけが対象です）。";

        if (notApplyReason != null && !hadOurs)
        {
            ExecutionLogger.Info($"AppLocker: 書き込みなし（DesktopCTL のルールもなし） reason={notApplyReason}");
            return new AdminPolicy.RestrictionState
            {
                Mode = mode,
                Status = StatusNotApplied,
                Message = notApplyReason,
                WrittenAt = DateTime.Now
            };
        }

        var result = new AdminPolicy.RestrictionState { Mode = mode, WrittenAt = DateTime.Now };
        try
        {
            string action = notApplyReason == null ? "apply" : "remove";
            string? userSid = null;
            var rows = new List<object>();
            var denyRows = new List<object>();
            var windowsExceptions = new List<string>();
            var otherAccounts = new List<object>();
            if (action == "apply")
            {
                userSid = new NTAccount(Environment.MachineName, account!)
                    .Translate(typeof(SecurityIdentifier)).Value;
                rows.Add(SelfRow());
                rows.AddRange(policy.Apps.Where(a => a.Allowed).Select(a => BuildRow(a, policy.Apps)));
                rows.AddRange(policy.Apps.Where(a => a.Allowed).SelectMany(a => ComponentRows(a, policy)));
                if (policy.InvestigationMode && GitRow() is { } git)
                    rows.Add(git);
                denyRows.AddRange(policy.Range.DeniedApps.Where(AppCatalog.CanDeny).Select(k => DenyRow(k, policy.Apps)));
                ExecutionLogger.Info($"AppLocker: 調査用の許可={(policy.InvestigationMode ? "オン" : "オフ")}");
                windowsExceptions = WindowsExceptions.Build(userSid, policy.InvestigationMode);
                foreach (var name in AccountRole.ListOtherStandardAccounts(account!))
                {
                    try
                    {
                        string sid = new NTAccount(Environment.MachineName, name).Translate(typeof(SecurityIdentifier)).Value;
                        otherAccounts.Add(new { name, sid });
                        result.OtherAccounts.Add($"{name}={sid}");
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add($"標準ユーザー {name} の識別子を読めないため、全許可を書けませんでした（{ex.Message}）。");
                    }
                }
                result.WindowsExceptions = windowsExceptions;
            }

            var input = new
            {
                action,
                mode,
                userSid,
                windowsExceptions,
                otherAccounts,
                previousIds = previous == null
                    ? new List<string>()
                    : previous.AdminRuleIds.Concat(previous.Rules.Select(r => r.RuleId)).ToList(),
                rows,
                denyRows,
                appIdServiceOriginalStart = previous?.AppIdServiceOriginalStart,
                restoreService = policy.RestoreOriginals,
                // 解除は、Windows が実際に反映するまで待つ。固定はエクスプローラーを止めた画面で待たせるため短くする。
                reflectTimeoutSec = action == "remove" ? 150 : 20,
                workDir = WorkDirectory
            };

            var output = RunScript(JsonSerializer.Serialize(input, ScriptJsonOptions));
            result.UserSid = userSid;
            result.Rules = output.Rules;
            result.AdminRuleIds = output.AdminRuleIds;
            result.Skipped = output.Skipped;
            result.Warnings.AddRange(output.Warnings);
            result.Collections = output.Collections;
            result.Verified = output.Verified;
            result.Reflected = output.Reflected;
            result.AppIdServiceOriginalStart = output.AppIdServiceOriginalStart;
            result.AppIdServiceStartNow = output.AppIdServiceStartNow;

            if (output.Status != "ok")
            {
                result.Status = StatusFailed;
                result.Message = "AppLocker への書き込みに失敗しました: " + output.Message;
                // 失敗時は書けたかどうか分からないため、前回の識別子を残して次回の取り除きに使う
                if (previous != null)
                {
                    result.Rules = previous.Rules;
                    result.AdminRuleIds = previous.AdminRuleIds;
                    result.AppIdServiceOriginalStart = previous.AppIdServiceOriginalStart;
                }
            }
            else if (action == "apply")
            {
                result.Status = StatusApplied;
                result.Message = (mode == ModeEnforce
                        ? "制限中：記録したアプリと Windows の中だけを通し、それ以外は止めます"
                        : "記録だけ：止めることはしません（止めるはずのものを Windows が記録します）") +
                    $"（アプリのルール {result.Rules.Count} 本、許可できなかったもの {result.Skipped.Count} 件、" +
                    $"Windows の中で止める場所 {windowsExceptions.Count} 件）。";
                if (result.OtherAccounts.Count > 0)
                    result.Message += $"\nほかの標準ユーザー（{string.Join("、", result.OtherAccounts.Select(a => a[..a.IndexOf('=')]))}）には、すべて通すルールを書きました。";
                if (mode == ModeEnforce)
                    result.Message += "\nこのあと新しく作った標準ユーザーは、保存しなおすまで何も起動できません。";
            }
            else
            {
                result.Status = StatusRemoved;
                result.Message = notApplyReason + " DesktopCTL が書いたルールを取り除きました（" +
                                 $"{output.RemovedIds.Count} 本）。";
            }
            if (output.Reflected == false)
                result.Warnings.Add(action == "apply"
                    ? "Windows がまだ制限を反映していません。PCの起動から2〜3分たつと効きます。"
                    : "Windows がまだ制限の解除を反映していません。PCを再起動し、2〜3分待ってから使ってください。");
            Log(action, result, output.RemovedIds);
            ExecutionLogger.Info($"AppLocker: Windows の反映 reflected={output.Reflected?.ToString() ?? "(待たない)"} ms={output.ReflectMs}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppLocker: 書き込みの準備・実行に失敗", ex);
            result.Status = StatusFailed;
            result.Message = "AppLocker への書き込みに失敗しました: " + ex.Message;
            if (previous != null)
            {
                result.Rules = previous.Rules;
                result.AdminRuleIds = previous.AdminRuleIds;
                result.AppIdServiceOriginalStart = previous.AppIdServiceOriginalStart;
            }
        }
        return result;
    }

    /// <summary>今のモードの一言（「制限中」「記録だけ」「制限なし」）。管理者の画面と利用者の「記録の状況」に出す。</summary>
    public static string ModeLabel(AdminPolicy? policy)
    {
        var r = policy?.Restriction;
        if (r == null || r.Status != StatusApplied)
            return "制限なし";
        return r.Mode != ModeEnforce ? "記録だけ"
            : policy!.InvestigationMode ? "制限中（調査用の許可がオンのため、緩めています）" : "制限中";
    }

    /// <summary>解除のあと、Windows の制限が外れたことまで確かめられたか（固定したことがなければ true）。</summary>
    public static bool IsReleased(AdminPolicy? policy)
    {
        var r = policy?.Restriction;
        return r == null || r.Status == StatusNotApplied ||
               (r.Status == StatusRemoved && r.Verified && r.Reflected != false);
    }

    /// <summary>画面に出す一言。</summary>
    public static string Describe(AdminPolicy? policy)
    {
        var r = policy?.Restriction;
        if (r == null)
            return string.Empty;
        var sb = new StringBuilder("Windows の制限：").Append(r.Message);
        if (r.Status == StatusApplied && !r.Verified)
            sb.Append("\n※読み戻しで一致しない点がありました。ログを確認してください。");
        foreach (var w in r.Warnings)
            sb.Append("\n・").Append(w);
        if (r.Status == StatusApplied)
            foreach (var s in r.Skipped)
                sb.Append($"\n・使えません：{s.Name}（{s.Reason}）");
        return sb.ToString();
    }

    /// <summary>
    /// 制限の結果に、利用者へ知らせることがないか。固定していないために書いていないとき、または固定中に問題なく反映できたとき。
    /// </summary>
    public static bool IsOrdinary(AdminPolicy? policy) =>
        policy?.Restriction is { Warnings.Count: 0 } r &&
        (policy.StartupFixed
            ? r.Status == StatusApplied && r.Verified && r.Skipped.Count == 0
            : r.Status is StatusNotApplied or StatusRemoved);

    private static string WorkDirectory => Path.Combine(AdminPolicy.Directory, "work");

    /// <summary>DesktopCTL 本体（🔒常に使える）。署名がなければ、このファイルだけを許可する。</summary>
    private static object SelfRow()
    {
        string path = Environment.ProcessPath ?? Application.ExecutablePath;
        return new { key = path, name = "DesktopCTL 本体", kind = "file", path, pfn = (string?)null, unsignedRule = "file" };
    }

    /// <summary>調査用の許可で通す Git（コマンドの部品が多いため、インストール先をまとめて通す）。なければ null。</summary>
    private static object? GitRow()
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git");
        string path = Path.Combine(folder, "cmd", "git.exe");
        return !File.Exists(path) ? null : new
        {
            key = path, name = "Git（調査用の許可）", kind = "file", path, pfn = (string?)null, unsignedRule = "file",
            companionFolder = folder, companionExceptions = new List<string>()
        };
    }

    /// <summary>
    /// 許可範囲で許可しても、固定中は使えない理由。使えるなら null。保存の時点で管理者に知らせるためのもので、
    /// 実際のルールは固定のときに台本が決める。
    /// </summary>
    public static string? CannotAllowReason(string key)
    {
        if (!key.Contains('\\'))
            return null;
        // 置き場所と署名では分けない（2026-12-22利用者合意）。使えないのはユーザーのフォルダーにあるものだけ。
        return UserLocationReason(key);
    }

    /// <summary>一覧の1行を、ルールの作り方へ置き換える（5章。場所で決める）。</summary>
    private static object BuildRow(AdminPolicy.AllowedApp app, List<AdminPolicy.AllowedApp> apps)
    {
        string key = app.Key;
        // ストアアプリ（AppUserModelId = パッケージファミリー名!アプリID）
        if (!key.Contains('\\') && key.Contains('!'))
            return new { key, name = app.Name, kind = "appx", path = (string?)null, pfn = key[..key.IndexOf('!')], unsignedRule = (string?)null };

        if (UserLocationReason(key) is { } reason)
            return new { key, name = app.Name, kind = "skip", path = (string?)null, pfn = (string?)null, unsignedRule = reason };

        string full;
        try { full = Path.GetFullPath(key); }
        catch { return new { key, name = app.Name, kind = "skip", path = (string?)null, pfn = (string?)null, unsignedRule = "実行ファイルの場所を読めない" }; }

        // 署名がないときは、そのファイルを場所で通す（フォルダーは下の補助部品のルールで通す）。
        string unsignedRule = "file";

        // 補助部品：同じインストール先のプログラムも通す。一覧にあって許可していないアプリは例外で止める
        // （2026-12-21利用者合意。許可したアプリの部品が止まっていたため）。
        // 置き場所を問わず、許可したアプリのフォルダーごと通す（2026-12-22利用者合意）。
        // 利用者が書き換えられるフォルダーでの置き換えの危険は、フォルダーの制限の段階で扱う。
        string? companionFolder = AppCatalog.CompanionFolder(full);
        return new
        {
            key, name = app.Name, kind = "file", path = full, pfn = (string?)null, unsignedRule, companionFolder,
            companionExceptions = companionFolder == null ? new List<string>() : AppCatalog.CompanionExceptions(companionFolder, apps)
        };
    }

    /// <summary>「仕事の範囲」で「使えない」にした、許可がなくても動くアプリを止める行。相手は起動アカウントだけ。</summary>
    private static object DenyRow(string key, List<AdminPolicy.AllowedApp> apps)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system = Path.Combine(windows, "System32"), other = Path.Combine(windows, "SysWOW64");
        var paths = new List<string> { key };
        if (AppCatalog.IsUnder(key, system)) paths.Add(other + key[system.Length..]);
        else if (AppCatalog.IsUnder(key, other)) paths.Add(system + key[other.Length..]);
        return new
        {
            key, name = "範囲 " + AppCatalog.NameOf(key, apps), path = key,
            rulePaths = paths.Select(p => WindowsExceptions.ToRulePath(windows, p)).ToList()
        };
    }

    /// <summary>
    /// アプリの構成を通す行（2026-12-22利用者合意。案）。入口のフォルダーの中のものはそちらで通るため作らない。
    /// 制限を外せる道具・ユーザーの場所・Windows の中で止めている場所は、構成にあっても通さない。
    /// </summary>
    private static IEnumerable<object> ComponentRows(AdminPolicy.AllowedApp app, AdminPolicy policy)
    {
        string? entryFolder = AppComposition.SafeFolder(app.Key);
        foreach (var c in app.Components)
        {
            if (entryFolder != null && (AppCatalog.IsUnder(c.Path, entryFolder) || AppComposition.SamePath(c.Path, entryFolder)))
                continue;
            if (AppComposition.RefuseReason(c.Path, policy) is { } reason)
            {
                yield return new { key = c.Path, name = $"{app.Name} の構成", kind = "skip", path = (string?)null, pfn = (string?)null, unsignedRule = reason };
                continue;
            }
            if (c.Kind == AppComposition.KindFolder)
            {
                if (!AppComposition.IsAppFolder(c.Path))
                {
                    yield return new { key = c.Path, name = $"{app.Name} の構成", kind = "skip", path = (string?)null, pfn = (string?)null, unsignedRule = "アプリのフォルダーと言えない場所のため、フォルダーごとは通さない" };
                    continue;
                }
                yield return new
                {
                    key = c.Path, name = $"{app.Name} の構成", kind = "folder", path = c.Path, pfn = (string?)null, unsignedRule = "folder",
                    companionFolder = (string?)null,
                    companionExceptions = AppCatalog.CompanionExceptions(c.Path, policy.Apps)
                };
            }
            else
            {
                yield return new
                {
                    key = c.Path, name = $"{app.Name} の構成", kind = "file", path = c.Path, pfn = (string?)null, unsignedRule = "file",
                    companionFolder = (string?)null, companionExceptions = new List<string>()
                };
            }
        }
    }

    /// <summary>利用者の場所（ユーザーのフォルダー）にあって許可できないときの理由。許可できる場所なら null。</summary>
    public static string? UserLocationReason(string key)
    {
        string usersRoot = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? @"C:\Users";
        return key.StartsWith('%') || IsUnder(key, usersRoot)
            ? "利用者の場所にあるアプリは許可できない（PC全体へのインストールが必要です）"
            : null;
    }

    private static bool IsUnder(string path, string? folder) =>
        !string.IsNullOrEmpty(folder) &&
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// インストーラーの初期化（InstallerCleanup）用。記録を使わず、名前の先頭が「DesktopCTL:」のルールだけを取り除く。
    /// DesktopCTL 以外のルールがなければ、モードを「設定なし」に、Application Identity が自動起動なら Windows 標準（手動）に戻す。
    /// 戻り値：成功したか、結果の一文、取り除いた本数、ルールは外れたがほかに戻せなかったことがあるか。例外は投げない。
    /// </summary>
    public static (bool Ok, string Message, int Removed, bool HasLeftover) RemoveAllOursForCleanup()
    {
        try
        {
            var input = new
            {
                action = "remove",
                mode = ModeAudit,
                userSid = (string?)null,
                windowsExceptions = new List<string>(),
                otherAccounts = new List<object>(),
                previousIds = new List<string>(),
                rows = new List<object>(),
                denyRows = new List<object>(),
                appIdServiceOriginalStart = (string?)null,
                resetService = true,
                workDir = WorkDirectory
            };
            var output = RunScript(JsonSerializer.Serialize(input, ScriptJsonOptions));
            ExecutionLogger.Info(
                $"AppLocker: 初期化 status={output.Status} removed={output.RemovedIds.Count} verified={output.Verified} " +
                $"collections={string.Join(",", output.Collections.Select(c => c.Key + ":" + c.Value))} appIdSvc={output.AppIdServiceStartNow} " +
                $"warnings=[{string.Join(" / ", output.Warnings)}]");
            if (output.Status != "ok")
                return (false, "書き込みに失敗しました：" + output.Message, output.RemovedIds.Count, false);
            string message = $"DesktopCTL が書いたルールを {output.RemovedIds.Count} 本取り除きました。";
            if (output.Warnings.Count > 0)
                message += " " + string.Join(" ", output.Warnings);
            return (output.Verified, output.Verified ? message : message + "（読み戻しで残りがありました）", output.RemovedIds.Count, output.Warnings.Count > 0);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AppLocker: 初期化に失敗", ex);
            return (false, "取り除けませんでした：" + ex.Message, 0, false);
        }
    }

    private sealed class ScriptOutput
    {
        public string Status { get; set; } = string.Empty;
        public string Message { get; set; } = string.Empty;
        public List<AdminPolicy.RuleRecord> Rules { get; set; } = new();
        public List<string> AdminRuleIds { get; set; } = new();
        public List<string> RemovedIds { get; set; } = new();
        public List<AdminPolicy.SkippedApp> Skipped { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        public Dictionary<string, string> Collections { get; set; } = new();
        public string? AppIdServiceOriginalStart { get; set; }
        public string? AppIdServiceStartNow { get; set; }
        public bool Verified { get; set; }
        /// <summary>Windows が実際に反映したか（待たなかったときは null）。</summary>
        public bool? Reflected { get; set; }
        public int ReflectMs { get; set; }
    }

    private static ScriptOutput RunScript(string inputJson)
    {
        // 管理者だけが書ける admin\work に置いて実行する（利用者が書ける場所の台本を管理者の権限で動かさない）
        System.IO.Directory.CreateDirectory(WorkDirectory);
        string scriptPath = Path.Combine(WorkDirectory, "AppLockerRestriction.ps1");
        string inputPath = Path.Combine(WorkDirectory, "applocker-input.json");
        string outputPath = Path.Combine(WorkDirectory, "applocker-output.json");

        using (var stream = typeof(AppLockerRestriction).Assembly.GetManifestResourceStream("DesktopCTL.AppLockerRestriction.ps1")
                            ?? throw new InvalidOperationException("同梱の AppLockerRestriction.ps1 が見つからない"))
        using (var reader = new StreamReader(stream, Encoding.UTF8))
        {
            // Windows PowerShell 5.1 は印のない UTF-8 を日本語として読めないため、印（BOM）つきで置く
            File.WriteAllText(scriptPath, reader.ReadToEnd(), new UTF8Encoding(true));
        }
        File.WriteAllText(inputPath, inputJson, new UTF8Encoding(false));
        if (File.Exists(outputPath))
            File.Delete(outputPath);

        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{scriptPath}\" -InputPath \"{inputPath}\" -OutputPath \"{outputPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = WorkDirectory
        };
        ExecutionLogger.Info("AppLocker: 書き込みの台本を実行");
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell を起動できない");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(300000))
        {
            try { process.Kill(); } catch { }
            throw new TimeoutException("AppLocker の書き込みが5分以内に終わらなかった");
        }
        if (!string.IsNullOrWhiteSpace(stderr.Result))
            ExecutionLogger.Warn($"AppLocker: 台本のエラー出力 {stderr.Result.Trim()}");
        if (!File.Exists(outputPath))
            throw new InvalidOperationException($"台本の結果がない exit={process.ExitCode} {stdout.Result.Trim()}");

        return JsonSerializer.Deserialize<ScriptOutput>(File.ReadAllText(outputPath, Encoding.UTF8), ScriptJsonOptions)
               ?? throw new InvalidOperationException("台本の結果を読めない");
    }

    private static void Log(string action, AdminPolicy.RestrictionState r, List<string> removedIds)
    {
        ExecutionLogger.Info(
            $"AppLocker: action={action} status={r.Status} mode={r.Mode} userSid={r.UserSid ?? "-"} verified={r.Verified} " +
            $"others=[{string.Join(", ", r.OtherAccounts)}] windowsExceptions={r.WindowsExceptions.Count} " +
            $"rules={r.Rules.Count} adminRules={r.AdminRuleIds.Count} skipped={r.Skipped.Count} removed={removedIds.Count} " +
            $"collections={string.Join(",", r.Collections.Select(c => c.Key + ":" + c.Value))} " +
            $"appIdSvc={r.AppIdServiceStartNow ?? "-"} original={r.AppIdServiceOriginalStart ?? "-"}");
        foreach (var id in r.AdminRuleIds)
            ExecutionLogger.Info($"AppLocker: 管理者の全許可 ruleId={id}");
        foreach (var rule in r.Rules)
            ExecutionLogger.Info(
                $"AppLocker: ルール ruleId={rule.RuleId} app=\"{rule.AppName}\" key=\"{rule.AppKey}\" " +
                $"collection={rule.Collection} kind={rule.Kind} condition=\"{rule.Condition}\"");
        foreach (var e in r.WindowsExceptions)
            ExecutionLogger.Info($"AppLocker: Windows の中で止める path={e}");
        foreach (var s in r.Skipped)
            ExecutionLogger.Info($"AppLocker: 許可できない app=\"{s.Name}\" key=\"{s.Key}\" reason={s.Reason}");
        foreach (var id in removedIds)
            ExecutionLogger.Info($"AppLocker: 取り除いたルール ruleId={id}");
        foreach (var w in r.Warnings)
            ExecutionLogger.Warn($"AppLocker: {w}");
        if (r.Status == StatusFailed)
            ExecutionLogger.Warn($"AppLocker: {r.Message}");
    }
}
