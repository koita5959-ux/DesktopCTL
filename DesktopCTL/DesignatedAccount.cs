using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// インストーラーで指定した「固定する予定のアカウント」（2026-12-18利用者合意。インストール時に1つ指定し、
/// 運用では利用アカウント管理へ発展させる）。管理者だけが書ける HKLM\SOFTWARE\MediaHouse\DesktopCTL の
/// DesignatedAccount に置く（インストーラーが書き、アンインストール・新規インストールで消す）。
/// アプリは、このアカウント以外での固定を止める。
/// </summary>
internal static class DesignatedAccount
{
    public const string KeyPath = @"SOFTWARE\MediaHouse\DesktopCTL";
    public const string ValueName = "DesignatedAccount";

    public static string? Read()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(KeyPath);
            return key?.GetValue(ValueName) is string name && !string.IsNullOrWhiteSpace(name) ? name.Trim() : null;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"DesignatedAccount: 読めない error={ex.Message}");
            return null;
        }
    }
}
