namespace DesktopCTL;

/// <summary>
/// PC起動時の自動起動の登録。管理者が「起動の固定」をしている間だけ、全アカウント共通の
/// スタートアップ（%ProgramData%\Microsoft\Windows\Start Menu\Programs\StartUp）に
/// --startup 付きのショートカットを置く。起動後に今のアカウントが起動アカウントかを判定し、
/// 違えば何もせず閉じる（MainForm.RestoreOnStartupAsync）。
/// 全アカウント共通の場所に書くため管理者の権限が要り、AdminPolicy.Save（管理者の権限で動く）から呼ぶ。
/// </summary>
internal static class StartupRegistration
{
    /// <summary>PC起動時の自動起動に付ける引数。付いていれば画面を出さずに再現だけ行って閉じる。</summary>
    public const string StartupArgument = "--startup";

    /// <summary>
    /// タスクバーの「元の画面に戻す」に付ける引数（段階A）。画面を出さずに記録した画面を再現して閉じる。
    /// 開いているウインドウはそのまま使い、閉じたものだけを開き直す（StartFormの再現 Step1）。
    /// </summary>
    public const string RestoreArgument = "--restore";

    /// <summary>
    /// タスクバーの「すべて閉じる」に付ける引数（2026-12-26利用者指示）。画面を出さずに、開いているウインドウを
    /// 「再起動(確認)」と同じ閉じ方ですべて閉じる。強制終了はしない。
    /// </summary>
    public const string CloseAllArgument = "--close-all";

    private const string ShortcutName = "DesktopCTL.lnk";

    private static string CommonShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), ShortcutName);

    /// <summary>全アカウント共通のスタートアップへの登録・削除（管理者の権限で呼ぶ）。</summary>
    public static void ApplyCommon(bool enabled)
    {
        string path = CommonShortcutPath;
        if (!enabled)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                ExecutionLogger.Info($"StartupRegistration: 自動起動を削除 path={path}");
            }
            return;
        }

        string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("ショートカットを作る部品を使えません。");
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(path);
        shortcut.TargetPath = exePath;
        shortcut.Arguments = StartupArgument;
        shortcut.WorkingDirectory = Path.GetDirectoryName(exePath);
        shortcut.Description = "DesktopCTL";
        shortcut.Save();
        ExecutionLogger.Info($"StartupRegistration: 自動起動を登録 path={path} exe={exePath}");
    }

    /// <summary>全アカウント共通のスタートアップに登録されているか（表示用）。</summary>
    public static bool IsCommonRegistered => File.Exists(CommonShortcutPath);
}
