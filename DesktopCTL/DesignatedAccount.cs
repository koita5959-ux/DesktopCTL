using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// インストーラーで選んだ「はじめに設定するアカウント」。管理者だけが書ける HKLM\SOFTWARE\MediaHouse\DesktopCTL の
/// DesignatedAccount に置く（インストーラーが書き、アンインストール・新規インストールで消す）。
/// 以前は、このアカウントだけが記録・保存・固定をできた。2027-01-01から、だれを固定するかは、そのアカウントで「固定する」を押して決め、
/// 固定できるのが1人だけであることは AdminPolicy.WhyBlocked で守る。今は、持ち主の名前がない以前の設定と記録の持ち主を知るためと、
/// 「利用アカウント」で最初に見せる相手を決めるために読むだけ。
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
