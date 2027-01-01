using System.Text;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// インストーラーで指定した「固定する予定のアカウント」（2026-12-18利用者合意。インストール時に1つ指定し、
/// 運用では利用アカウント管理へ発展させる）。管理者だけが書ける HKLM\SOFTWARE\MediaHouse\DesktopCTL の
/// DesignatedAccount に置く（インストーラーが書き、アンインストール・新規インストールで消す）。
/// 2027-01-01から、管理者のアカウントの「利用アカウント」でも変えられる（RunChange。記録と設定はアカウントごとに残る）。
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

    /// <summary>ほかのアカウントで、記録・保存・固定をしようとしたときの知らせ。what は「画面を記録できる」など。</summary>
    public static string Refusal(string? designated, string what) => designated == null
        ? "固定する予定のアカウントが指定されていません。\n管理者のアカウントで DesktopCTL を開き、「利用アカウント」で指定してください。"
        : $"このアカウント（{AccountRole.CurrentAccountName}）は、固定する予定のアカウントではありません。\n{what}のは、今は {designated} だけです。\n\n" +
          "変えるときは、管理者のアカウントで DesktopCTL を開き、「利用アカウント」で指定してください。";

    // ===== 管理者のアカウントの画面から：固定する予定のアカウントを変える =====

    public const string ChangeArgument = "--designate-account";

    /// <summary>変えられない理由。変えてよければ null。</summary>
    public static string? WhyNotChange(AdminPolicy? active) =>
        active?.StartupFixed == true ? $"{active.ManagedAccount} で固定しています。先に固定を解除してください。"
        : active?.RangeTrial == true ? $"{active.ManagedAccount} で「範囲を効かせて起動テスト」の範囲が残っています。先に {active.ManagedAccount} で DesktopCTL を開いて外してください。"
        : null;

    /// <summary>
    /// 入口。args: [exe, --designate-account, 結果ファイル, アカウント名]。管理者の権限で呼ばれる。終了コード：0＝変えた、1＝変えられない。
    /// 前の人の記録と設定には触れない。だれのものか分からなくなるのを防ぐため、以前の形のものは、変える前に持ち主の分にしておく。
    /// </summary>
    public static int RunChange(string[] args)
    {
        string resultFile = args.Length > 2 ? args[2].Trim('"') : Path.Combine(Path.GetTempPath(), "DesktopCTL_designate.txt");
        string name = args.Length > 3 ? args[3].Trim('"').Trim() : string.Empty;
        string logDir = Path.Combine(AppPaths.ApplicationDirectory, "data", "logs");
        ExecutionLogger.Attach(Directory.Exists(logDir)
            ? Path.Combine(logDir, "current.log")
            : Path.Combine(Path.GetTempPath(), "DesktopCTL_installer.log"));
        string? before = Read();
        ExecutionLogger.Info($"=== 固定する予定のアカウントの変更 {before ?? "未指定"} → {name} ===");
        string message;
        int code = 1;
        try
        {
            string? problem = !AccountRole.IsElevated() ? "管理者の権限で動いていないため、何も変えていません。"
                : WhyNotChange(AdminPolicy.LoadActive())
                  ?? (AccountRole.ListSignInAccounts().Any(a => !a.IsAdmin && a.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ? null
                      : $"{name} は、利用者用のアカウントとして見つかりません。");
            if (problem == null)
            {
                AdminPolicy.NameOwner();
                if (!AccountStore.TakeOver()) problem = "前の画面の記録を、持ち主の分として残せませんでした。何も変えていません。";
            }
            if (problem == null)
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using (var key = baseKey.CreateSubKey(KeyPath, writable: true))
                    key.SetValue(ValueName, name, RegistryValueKind.String);
                if (!string.Equals(Read(), name, StringComparison.OrdinalIgnoreCase)) problem = "書き込んだ内容を確かめられませんでした。";
                else code = 0;
            }
            message = problem ?? $"固定する予定のアカウントを {name} に変えました。" +
                (before != null ? $"\n\n{before} の画面の記録と設定は、そのまま残っています。" : string.Empty) +
                $"\n\n{name} でサインインし、DesktopCTL の「管理者指定起動」から進めてください。";
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("DesignatedAccount: 変えられない", ex);
            message = "固定する予定のアカウントを変える途中で問題が起きました：" + ex.Message;
        }
        try { File.WriteAllText(resultFile, message, new UTF8Encoding(true)); }
        catch (Exception ex) { ExecutionLogger.Warn($"DesignatedAccount: 結果ファイルを書けない error={ex.Message}"); }
        ExecutionLogger.Info($"DesignatedAccount: 変更の結果 exit={code} now={Read() ?? "未指定"} [{message.Replace("\n", " / ")}]");
        return code;
    }
}
