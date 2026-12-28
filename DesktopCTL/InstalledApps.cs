using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// スタートメニューのショートカットだけでは、アプリの本体が分からないものを補う（2026-12-28 標準_A 実機）。
/// ・FileMaker：ショートカットの相手が、本体ではなくアイコン用のファイル（C:\Windows\Installer の中）
/// ・Copilot：ショートカットがなく、同じ名前の別のアプリだけが一覧に出ていた
/// </summary>
internal static class InstalledApps
{
    /// <summary>「すべてのアプリ」の相手（{フォルダーの番号}\…\本体.exe の形）を、このPCの場所に直す。直せなければ null。</summary>
    public static string? ResolveAppsFolderPath(string path)
    {
        int cut = path.IndexOf('\\');
        if (cut <= 0 || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        string full = path;
        if (path[0] == '{')
        {
            if (!Guid.TryParse(path[..cut], out var id) || SHGetKnownFolderPath(id, 0, IntPtr.Zero, out IntPtr text) != 0)
                return null;
            try { full = Marshal.PtrToStringUni(text) + path[cut..]; }
            finally { Marshal.FreeCoTaskMem(text); }
        }
        return Path.IsPathFullyQualified(full) && File.Exists(full) ? full : null;
    }

    /// <summary>インストールの登録にあるアプリの本体。登録のアイコンと同じ名前の実行ファイルが、インストール先の直下にあるものだけ。</summary>
    public static List<(string Exe, string Name, string Folder)> Registered()
    {
        var result = new List<(string Exe, string Name, string Folder)>();
        foreach (var (hive, view) in new[]
                 {
                     (RegistryHive.LocalMachine, RegistryView.Registry64),
                     (RegistryHive.LocalMachine, RegistryView.Registry32),
                     (RegistryHive.CurrentUser, RegistryView.Default)
                 })
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var uninstall = root.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
                foreach (var id in uninstall?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    using var entry = uninstall!.OpenSubKey(id);
                    if (entry == null || entry.GetValue("SystemComponent") is 1) continue;
                    string name = (entry.GetValue("DisplayName") as string ?? string.Empty).Trim();
                    string folder = (entry.GetValue("InstallLocation") as string ?? string.Empty).Trim().Trim('"').TrimEnd('\\');
                    string icon = (entry.GetValue("DisplayIcon") as string ?? string.Empty).Trim();
                    int comma = icon.LastIndexOf(',');
                    if (comma > 0 && !icon[comma..].Contains('\\')) icon = icon[..comma];
                    string file = Path.GetFileName(icon.Trim().Trim('"'));
                    if (name.Length == 0 || folder.Length <= 3 || !Path.IsPathFullyQualified(folder) ||
                        !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                        file.Contains("unins", StringComparison.OrdinalIgnoreCase) || file.Contains("setup", StringComparison.OrdinalIgnoreCase))
                        continue;
                    string exe = Path.Combine(folder, file);
                    if (File.Exists(exe) && !result.Any(r => r.Exe.Equals(exe, StringComparison.OrdinalIgnoreCase)))
                        result.Add((exe, name, folder));
                }
            }
            catch (Exception ex)
            {
                ExecutionLogger.Error($"InstalledApps: インストールの登録を読めなかった hive={hive} view={view}", ex);
            }
        }
        return result;
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);
}
