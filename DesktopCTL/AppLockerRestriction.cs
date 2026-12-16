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
/// 書いたルールの識別子は policy.json（Restriction）とログに残す。制限中（強制）への切り替えは
/// 管理者の明示の操作で行う約束で、この版ではまだ用意しない（記録だけで実機の様子を見る段階）。
/// 実際の書き込みは同梱の AppLockerRestriction.ps1（Windows 標準の AppLocker のコマンド）で行う。
/// </summary>
internal static class AppLockerRestriction
{
    public const string ModeAudit = "audit";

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
                Mode = ModeAudit,
                Status = StatusNotApplied,
                Message = notApplyReason,
                WrittenAt = DateTime.Now
            };
        }

        var result = new AdminPolicy.RestrictionState { Mode = ModeAudit, WrittenAt = DateTime.Now };
        try
        {
            string action = notApplyReason == null ? "apply" : "remove";
            string? userSid = null;
            var rows = new List<object>();
            if (action == "apply")
            {
                userSid = new NTAccount(Environment.MachineName, account!)
                    .Translate(typeof(SecurityIdentifier)).Value;
                rows.Add(SelfRow());
                rows.AddRange(policy.Apps.Where(a => a.Allowed).Select(BuildRow));
            }

            var input = new
            {
                action,
                userSid,
                previousIds = previous == null
                    ? new List<string>()
                    : previous.AdminRuleIds.Concat(previous.Rules.Select(r => r.RuleId)).ToList(),
                rows,
                appIdServiceOriginalStart = previous?.AppIdServiceOriginalStart,
                workDir = WorkDirectory
            };

            var output = RunScript(JsonSerializer.Serialize(input, ScriptJsonOptions));
            result.UserSid = userSid;
            result.Rules = output.Rules;
            result.AdminRuleIds = output.AdminRuleIds;
            result.Skipped = output.Skipped;
            result.Warnings = output.Warnings;
            result.Collections = output.Collections;
            result.Verified = output.Verified;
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
                result.Message = $"記録だけのモードで書き込みました（アプリのルール {result.Rules.Count} 本、許可できなかったもの {result.Skipped.Count} 件）。止めることはしません。";
                var others = AccountRole.ListOtherStandardAccounts(account!);
                if (others.Count > 0)
                {
                    result.Warnings.Add(
                        $"起動アカウントのほかに標準ユーザー（{string.Join("、", others)}）がいます。記録だけのモードでは影響しませんが、" +
                        "制限中に切り替えると、これらのアカウントでは何も起動できなくなります。");
                }
            }
            else
            {
                result.Status = StatusRemoved;
                result.Message = notApplyReason + " DesktopCTL が書いたルールを取り除きました（" +
                                 $"{output.RemovedIds.Count} 本）。";
            }
            Log(action, result, output.RemovedIds);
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
        return sb.ToString();
    }

    private static string WorkDirectory => Path.Combine(AdminPolicy.Directory, "work");

    /// <summary>DesktopCTL 本体（🔒常に使える）。署名がなければ、このファイルだけを許可する。</summary>
    private static object SelfRow()
    {
        string path = Environment.ProcessPath ?? Application.ExecutablePath;
        return new { key = path, name = "DesktopCTL 本体", kind = "file", path, pfn = (string?)null, unsignedRule = "file" };
    }

    /// <summary>一覧の1行を、ルールの作り方へ置き換える（5章。場所で決める）。</summary>
    private static object BuildRow(AdminPolicy.AllowedApp app)
    {
        string key = app.Key;
        // ストアアプリ（AppUserModelId = パッケージファミリー名!アプリID）
        if (!key.Contains('\\') && key.Contains('!'))
            return new { key, name = app.Name, kind = "appx", path = (string?)null, pfn = key[..key.IndexOf('!')], unsignedRule = (string?)null };

        string reason = "利用者の場所にあるアプリは許可できない（PC全体へのインストールが必要です）";
        if (key.StartsWith('%'))
            return new { key, name = app.Name, kind = "skip", path = (string?)null, pfn = (string?)null, unsignedRule = reason };

        string full;
        try { full = Path.GetFullPath(key); }
        catch { return new { key, name = app.Name, kind = "skip", path = (string?)null, pfn = (string?)null, unsignedRule = "実行ファイルの場所を読めない" }; }

        string usersRoot = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) ?? @"C:\Users";
        if (IsUnder(full, usersRoot))
            return new { key, name = app.Name, kind = "skip", path = (string?)null, pfn = (string?)null, unsignedRule = reason };

        // 署名がないときの扱い。ProgramData などの利用者が書ける場所は場所では許可しない（仕様への補足）
        string unsignedRule = "none";
        if (IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
            IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)))
            unsignedRule = "folder";
        else if (IsUnder(full, Environment.GetFolderPath(Environment.SpecialFolder.Windows)))
            unsignedRule = "file";
        return new { key, name = app.Name, kind = "file", path = full, pfn = (string?)null, unsignedRule };
    }

    private static bool IsUnder(string path, string? folder) =>
        !string.IsNullOrEmpty(folder) &&
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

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
        if (!process.WaitForExit(180000))
        {
            try { process.Kill(); } catch { }
            throw new TimeoutException("AppLocker の書き込みが3分以内に終わらなかった");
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
            $"rules={r.Rules.Count} adminRules={r.AdminRuleIds.Count} skipped={r.Skipped.Count} removed={removedIds.Count} " +
            $"collections={string.Join(",", r.Collections.Select(c => c.Key + ":" + c.Value))} " +
            $"appIdSvc={r.AppIdServiceStartNow ?? "-"} original={r.AppIdServiceOriginalStart ?? "-"}");
        foreach (var id in r.AdminRuleIds)
            ExecutionLogger.Info($"AppLocker: 管理者の全許可 ruleId={id}");
        foreach (var rule in r.Rules)
            ExecutionLogger.Info(
                $"AppLocker: ルール ruleId={rule.RuleId} app=\"{rule.AppName}\" key=\"{rule.AppKey}\" " +
                $"collection={rule.Collection} kind={rule.Kind} condition=\"{rule.Condition}\"");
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
