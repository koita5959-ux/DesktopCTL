using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 「DesktopCTL が書いた」という印を Windows 側に残す（2026-12-17利用者合意）。
/// インストーラーの初期化（InstallerCleanup）は、記録（policy.json）の値ではなく、この印と
/// DesktopCTL だと分かる跡だけを手がかりにして、DesktopCTL が書いたものだけを標準の状態へ戻す。
/// ・PC全体：HKLM\SOFTWARE\MediaHouse\DesktopCTL\Marks（固定で書いたとき付け、解除で戻したとき外す）
/// ・アカウント：HKU\&lt;SID&gt;\Software\MediaHouse\DesktopCTL\Marks（固定で付け、解除では外さない。外すのはインストーラーの初期化だけ）
/// </summary>
internal static class DesktopCtlMarks
{
    public const string MachineKey = @"SOFTWARE\MediaHouse\DesktopCTL\Marks";
    public const string UserKey = @"Software\MediaHouse\DesktopCTL\Marks";

    /// <summary>PC全体：ユーザーの切り替えを隠した（HideFastUserSwitching）。</summary>
    public const string UserSwitchHidden = "UserSwitchHidden";
    /// <summary>PC全体：起動するOSと待ち時間を固定した（bcdedit）。</summary>
    public const string BootFixed = "BootFixed";
    /// <summary>アカウント：タスクバー・スタートメニュー・サインアウト等の表示を書き換えた。</summary>
    public const string AccountSettings = "AccountSettings";

    /// <summary>PC全体の印を付ける・外す。失敗しても本来の処理は止めない（ログだけ残す）。</summary>
    public static void SetMachine(string name, bool on)
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            if (on)
            {
                using var key = baseKey.CreateSubKey(MachineKey, writable: true);
                key?.SetValue(name, 1, RegistryValueKind.DWord);
            }
            else
            {
                using var key = baseKey.OpenSubKey(MachineKey, writable: true);
                key?.DeleteValue(name, throwOnMissingValue: false);
            }
            ExecutionLogger.Info($"Marks: PC全体の印 {name}={(on ? "付けた" : "外した")}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"Marks: PC全体の印を{(on ? "付け" : "外せ")}られない name={name} error={ex.Message}");
        }
    }

    public static bool HasMachine(string name)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = baseKey.OpenSubKey(MachineKey);
        return key?.GetValue(name) != null;
    }

    /// <summary>アカウントの印を付ける（root はそのアカウントの HKU\&lt;SID&gt;）。</summary>
    public static void SetAccount(RegistryKey root)
    {
        try
        {
            using var key = root.CreateSubKey(UserKey, writable: true);
            key?.SetValue(AccountSettings, 1, RegistryValueKind.DWord);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"Marks: アカウントの印を付けられない error={ex.Message}");
        }
    }

    public static bool HasAccount(RegistryKey root)
    {
        using var key = root.OpenSubKey(UserKey);
        return key?.GetValue(AccountSettings) != null;
    }
}
