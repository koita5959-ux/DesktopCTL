using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace Resume;

/// <summary>
/// 管理版の設定（docs/管理強化仕様 の policy.json にあたる）。管理画面（管理者の権限）が書き、
/// 利用者側の常駐は読むだけ。置き場所は %ProgramData%\ReDesktop で、Administrators と SYSTEM
/// だけが書き込め、Users は読むだけにする。
/// 今の段階で持つのは次の2つだけ（2026-12-15利用者合意）。
/// ・アプリ許可のチェックリスト（保存するだけで、まだアプリを止める仕組みにはつないでいない）
/// ・「次回の起動では再現しない」予約（1回限り。使ったことは利用者側の data に記録する）
/// </summary>
internal sealed class AdminPolicy
{
    public int Version { get; set; } = 1;
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public List<AllowedApp> Apps { get; set; } = new();
    public MaintenanceReservation? SkipNextRestore { get; set; }

    public sealed class AllowedApp
    {
        /// <summary>照合の鍵。実行ファイルは利用者フォルダーを %LOCALAPPDATA% 等に置き換えたパス、パッケージアプリはAppUserModelId。</summary>
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool Allowed { get; set; }
        /// <summary>remembered（再現の記録にある）／startMenu（スタートメニューにある）</summary>
        public string Source { get; set; } = string.Empty;
    }

    public sealed class MaintenanceReservation
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public DateTime RequestedAtUtc { get; set; }
        public string? RequestedBy { get; set; }
    }

    public static string Directory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ReDesktop");

    public static string PolicyPath { get; } = Path.Combine(Directory, "policy.json");

    /// <summary>予約を使った記録。利用者の権限で書ける data に置く（予約そのものは利用者が消せないため）。</summary>
    public static string ConsumedReservationPath { get; } =
        Path.Combine(AppPaths.DataDirectory, "maintenance-consumed.txt");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>読む。無ければnull（管理版として未設定）。読めない場合もnullでログへ残す。</summary>
    public static AdminPolicy? Load()
    {
        if (!File.Exists(PolicyPath))
            return null;
        try
        {
            return JsonSerializer.Deserialize<AdminPolicy>(File.ReadAllText(PolicyPath), JsonOptions);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"AdminPolicy: 読み込みに失敗 path={PolicyPath}", ex);
            return null;
        }
    }

    /// <summary>書く（管理者の権限が必要）。フォルダーの権限は毎回あるべき形に整える。</summary>
    public void Save()
    {
        EnsureProtectedDirectory();
        UpdatedAt = DateTime.Now;
        UpdatedBy = WindowsIdentity.GetCurrent().Name;
        var tempPath = PolicyPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tempPath, PolicyPath, overwrite: true);
    }

    private static void EnsureProtectedDirectory()
    {
        var info = System.IO.Directory.CreateDirectory(Directory);
        var security = new DirectorySecurity();
        // 親（ProgramData）の権限を引き継がず、ここで決めた3つだけにする。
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

    /// <summary>予約を使った記録のID。無ければnull。</summary>
    public static string? ReadConsumedReservationId()
    {
        try
        {
            if (!File.Exists(ConsumedReservationPath)) return null;
            return File.ReadAllLines(ConsumedReservationPath).FirstOrDefault()?.Trim();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AdminPolicy: 予約の使用記録を読めなかった", ex);
            return null;
        }
    }

    /// <summary>
    /// 起動時に呼ぶ。「次回の起動では再現しない」予約が、予約後の最初の起動として有効なら
    /// 使ったことを記録してtrueを返す（以後は同じ予約で止めない）。
    /// </summary>
    public static bool ConsumeSkipNextRestore()
    {
        var reservation = Load()?.SkipNextRestore;
        if (reservation == null)
            return false;

        if (string.Equals(ReadConsumedReservationId(), reservation.Id, StringComparison.OrdinalIgnoreCase))
        {
            ExecutionLogger.Info($"AdminPolicy: 次回の再現停止の予約は使用済み id={reservation.Id}");
            return false;
        }

        var currentBootAtUtc = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (currentBootAtUtc <= reservation.RequestedAtUtc.ToUniversalTime())
        {
            // 予約したのと同じ起動の間（まだ再起動していない）。
            ExecutionLogger.Info($"AdminPolicy: 次回の再現停止の予約は、まだ次の起動ではない id={reservation.Id}");
            return false;
        }

        try
        {
            File.WriteAllLines(ConsumedReservationPath, new[] { reservation.Id, DateTime.Now.ToString("O") });
        }
        catch (Exception ex)
        {
            // 記録できなくても、この起動の再現は止める（次の起動でも止まり得ることはログで分かる）。
            ExecutionLogger.Error("AdminPolicy: 予約の使用記録を書けなかった", ex);
        }

        ExecutionLogger.Info(
            $"AdminPolicy: 管理者の予約により、この起動では再現しない id={reservation.Id} requestedAtUtc={reservation.RequestedAtUtc:O} by={reservation.RequestedBy}");
        return true;
    }
}
