using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 管理版の設定（docs/管理強化仕様 の policy.json にあたる）。管理者の画面が書き、
/// 利用者のアカウントは読むだけ。置き場所はアプリのフォルダー内の admin（関連ファイルをすべて
/// C:\MyApps のアプリのフォルダーで完結させる規則。2026-12-16）で、Administrators と SYSTEM
/// だけが書き込め、Users は読むだけにする。利用者も書き換えられる data の中には置かない
/// （data ごと名前を変えられると設定がないことにされるため）。昇格していない画面からは補助役（AdminHelper）が書く。
/// 持つもの（2026-12-16利用者合意。管理者のできること 2〜4）。
/// ・起動アカウント（記録した画面を再現するアカウント。サインイン画面に出るアカウントから選ぶ）
/// ・起動許可範囲（アプリ許可のチェックリスト。保存するだけで、まだアプリを止める仕組みにはつないでいない）
/// ・起動の固定（固定中だけ、起動アカウントでの起動時に記録した画面を再現する。解除できる）
/// </summary>
internal sealed class AdminPolicy
{
    public int Version { get; set; } = 1;
    public DateTime? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public List<AllowedApp> Apps { get; set; } = new();
    /// <summary>起動アカウント名（PC名なし）。未指定はnull。</summary>
    public string? ManagedAccount { get; set; }
    /// <summary>起動の固定。trueの間だけ、全アカウント共通のスタートアップに登録する。</summary>
    public bool StartupFixed { get; set; }

    /// <summary>1行のJSON（補助役へ渡す形）。</summary>
    public string ToSingleLineJson() =>
        JsonSerializer.Serialize(this, new JsonSerializerOptions(JsonOptions) { WriteIndented = false });

    public static AdminPolicy? FromJson(string json) =>
        JsonSerializer.Deserialize<AdminPolicy>(json, JsonOptions);

    public sealed class AllowedApp
    {
        /// <summary>照合の鍵。実行ファイルは利用者フォルダーを %LOCALAPPDATA% 等に置き換えたパス、パッケージアプリはAppUserModelId。</summary>
        public string Key { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool Allowed { get; set; }
        /// <summary>remembered（記録した画面にある）／system（Windows標準）／startMenu（スタートメニューにある）</summary>
        public string Source { get; set; } = string.Empty;
    }

    public static string Directory { get; } = Path.Combine(AppPaths.ApplicationDirectory, "admin");

    public static string PolicyPath { get; } = Path.Combine(Directory, "policy.json");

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

    /// <summary>
    /// 書く（管理者の権限が必要）。フォルダーの権限は毎回あるべき形に整え、起動の固定に合わせて
    /// 全アカウント共通のスタートアップへの登録も揃える。
    /// </summary>
    public void Save()
    {
        EnsureProtectedDirectory();
        UpdatedAt = DateTime.Now;
        UpdatedBy = WindowsIdentity.GetCurrent().Name;
        var tempPath = PolicyPath + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tempPath, PolicyPath, overwrite: true);
        StartupRegistration.ApplyCommon(StartupFixed);
    }

    private static void EnsureProtectedDirectory()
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
