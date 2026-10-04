using System.Text.Json;

namespace Resume;

public class AppSettings
{
    public bool AutoStartWithWindows { get; set; } = true;
    // 「PC終了」「PC再起動」のとき、次回も今のOSで起動するよう固定する（マルチブート用）。
    // 固定には毎回管理者の許可が要るため、OSが1つの利用者に確認を出さないよう既定はオフ。
    public bool FixNextBootToCurrentOs { get; set; } = false;
    // 旧版の「終了確認時間」「再生状態監視時間」は、閉じる処理と復元をStartFormの実装へ
    // 置き換えたため廃止した（閉じる処理の待ちと復元後の最終確認はStartForm側が持つ）。
    // 旧版のsettings.jsonに値が残っていても読み込みでは無視される。
    public Dictionary<string, string> AppRestoreMethods { get; set; } = new();

    // アプリフォルダー内のdataへ保存する（旧版の%AppData%\ReDesktop\ResumeからはAppPathsが移す）。
    private static string SettingsPath => AppPaths.SettingsPath;

    private static readonly string StartupKey = "ReDesktop";
    private static readonly string StartupFolder =
        Environment.GetFolderPath(Environment.SpecialFolder.Startup);

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var json = File.ReadAllText(SettingsPath);
                return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            }
        }
        catch { }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            var json = JsonSerializer.Serialize(this, options);
            File.WriteAllText(SettingsPath, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Settings save error: " + ex.Message);
        }
    }

    /// <summary>
    /// アプリごとの復元方法を取得する。
    /// "Restore" = 復元する / "LaunchOnly" = 起動のみ / "Excluded" = 対象外
    /// 未登録のアプリは "Restore" として扱う。
    /// </summary>
    public string GetRestoreMethod(string processName)
    {
        if (AppRestoreMethods.TryGetValue(processName, out var method))
        {
            return method;
        }
        return "Restore";
    }

    /// <summary>
    /// 設定値（AutoStartWithWindows）とスタートアップショートカットを同期する。
    /// ショートカットが存在していても、旧Resume.exeなど現在とは異なる実行ファイルを
    /// 指している場合は作り直す。
    /// </summary>
    public void EnsureAutoStartApplied()
    {
        var shortcutPath = Path.Combine(StartupFolder, StartupKey + ".lnk");
        var shortcutExists = File.Exists(shortcutPath);

        if (AutoStartWithWindows != shortcutExists ||
            (AutoStartWithWindows && !ShortcutTargetsCurrentExecutable(shortcutPath)))
        {
            ApplyAutoStart();
        }
    }

    private static bool ShortcutTargetsCurrentExecutable(string shortcutPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                return false;

            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            var targetPath = (string)shortcut.TargetPath;
            if (string.IsNullOrWhiteSpace(targetPath))
                return false;

            return string.Equals(
                Path.GetFullPath(targetPath),
                Path.GetFullPath(Application.ExecutablePath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Windows起動時の自動起動を設定する（スタートアップフォルダにショートカット）
    /// </summary>
    public void ApplyAutoStart()
    {
        // 旧名のショートカットが残っていれば削除（StartupKey変更に伴う移行処理）
        var oldShortcut = Path.Combine(StartupFolder, "ReDesktopResume.lnk");
        try { if (File.Exists(oldShortcut)) File.Delete(oldShortcut); } catch { }

        var shortcutPath = Path.Combine(StartupFolder, StartupKey + ".lnk");

        if (AutoStartWithWindows)
        {
            try
            {
                var exePath = Application.ExecutablePath;
                // WScript.Shell を使ってショートカットを作成
                var shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType != null)
                {
                    dynamic shell = Activator.CreateInstance(shellType)!;
                    var shortcut = shell.CreateShortcut(shortcutPath);
                    shortcut.TargetPath = exePath;
                    shortcut.WorkingDirectory = Path.GetDirectoryName(exePath);
                    shortcut.Description = "ReDesktop";
                    shortcut.Save();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("AutoStart setup error: " + ex.Message);
            }
        }
        else
        {
            try
            {
                if (File.Exists(shortcutPath))
                {
                    File.Delete(shortcutPath);
                }
            }
            catch { }
        }
    }
}
