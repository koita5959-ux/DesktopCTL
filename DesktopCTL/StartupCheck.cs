using System.Diagnostics;
using System.Management;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 固定したあとの起動で、起動項目が「動いた」か「止めた」かの控え。見守り役が、サインインから2分後に NoteResult で残し、「スタートアップ」に出す。
/// 見るだけで、何も変えない。指示の全文は残さない（パスワードが入ることがあるため）。
/// 固定する前に再起動して確かめる「確かめる（再起動）」は、手順として間違いのためなくした（2027-01-02利用者の決定。PCの状況は起動テストで読む）。
/// </summary>
internal static class StartupCheck
{
    /// <summary>1.24.40 までの「確かめる（再起動）」が、次のサインイン用に登録した引数。残っていても、何もせず終わるために見分ける。</summary>
    public const string OldArgument = "--startup-check";
    public const string ResultFile = "startup_result.json";
    public const int Seconds = 120;
    public const string Ran = "動いた", Stopped = "止めた";

    /// <summary>固定したあとの起動の結果（起動項目の見分け → 動いた・止めた）。確かに言えるものだけを入れる。</summary>
    public sealed class Outcome
    {
        public DateTime At { get; set; }
        public Dictionary<string, string> Results { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static Outcome? LoadOutcome()
    {
        string path = AccountStore.PathFor(AccountRole.CurrentAccountName, ResultFile);
        try { return File.Exists(path) ? JsonSerializer.Deserialize<Outcome>(File.ReadAllText(path), JsonOptions) : null; }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"StartupCheck: 読めない file={ResultFile} error={ex.Message}");
            return null;
        }
    }

    /// <summary>このサインインで、起動項目が動いたか止まったかを残す（見守り役が、サインインから2分後に呼ぶ）。</summary>
    public static void NoteResult(AdminPolicy policy, DateTime signedIn)
    {
        var now = Look();
        var blocked = BlockedAppLog.ReadBetween(signedIn, DateTime.Now).Select(b => StartupPlan.KeyOf(b.Target)).ToHashSet();
        var outcome = new Outcome { At = DateTime.Now };
        foreach (var item in SignInItems.ReadAll())
            if (StartupPlan.ResultOf(AppCatalog.IsPathUsable(policy, item.Program), blocked.Contains(StartupPlan.KeyOf(item.Program)), now.Any(p => IsOf(item, p))) is { } result)
                outcome.Results[StartupPlan.IdOf(item)] = result;
        string path = AccountStore.PathFor(AccountRole.CurrentAccountName, ResultFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(outcome, JsonOptions), new UTF8Encoding(false));
        File.Move(path + ".tmp", path, overwrite: true);
        ExecutionLogger.Info($"StartupCheck: 起動の結果 [{string.Join(", ", outcome.Results.Select(r => $"{r.Key}={r.Value}"))}]");
    }

    private sealed record Running(string Path, string Opened);

    /// <summary>今動いている、このサインインのプログラム。場所を読めないもの（管理者の権限で動くものなど）は除く。</summary>
    private static List<Running> Look()
    {
        var result = new List<Running>();
        using var self = Process.GetCurrentProcess();
        using var search = new ManagementObjectSearcher($"SELECT ExecutablePath, CommandLine FROM Win32_Process WHERE SessionId = {self.SessionId}");
        foreach (ManagementObject p in search.Get())
            using (p)
                if (p["ExecutablePath"] is string { Length: > 0 } path)
                    result.Add(new Running(path, FlowTree.OpenedFile(p["CommandLine"] as string ?? string.Empty)));
        return result;
    }

    private static bool IsOf(SignInItems.Item item, Running p) =>
        StartupPlan.KeyOf(item.Program) == StartupPlan.KeyOf(p.Path) && (item.File.Length == 0 || AppComposition.SamePath(item.File, p.Opened));

    /// <summary>このサインインでつないだドライブ。Windows が自分でつなぎなおすもの（記憶した接続）は除く。相手の機器へは問い合わせない。</summary>
    public static List<string> NetworkDrives()
    {
        using var kept = Registry.CurrentUser.OpenSubKey("Network");
        var remembered = (kept?.GetSubKeyNames() ?? Array.Empty<string>()).Select(n => n.ToUpperInvariant() + ":").ToHashSet();
        return DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Network).Select(d => d.Name[..2].ToUpperInvariant()).Where(d => !remembered.Contains(d)).ToList();
    }
}
