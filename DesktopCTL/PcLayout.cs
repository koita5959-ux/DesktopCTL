using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// このPCの場所の構成（仕事の範囲）。ドライブの名前からは判断せず、中身と形式で見分ける。
/// 画面（起動アカウント）と、書き込み（管理者）の両方が、同じ「選べない場所」の判定に使う。
/// </summary>
internal sealed class PcLayout
{
    public const string ReasonNetwork = "貸している側のPCで決めます";
    public const string ReasonFormat = "このドライブの形式では決められません";
    public const string ReasonShared = "受け渡し場所のため、いつも使えます";
    public const string ReasonSystem = "PCやアプリが動かなくなるため選べません";
    public const string ReasonOtherWindows = "別の Windows のドライブのため選べません";

    /// <summary>扱いは決められないが、DesktopCTL が何も制限しないため、今までどおり使える場所か。</summary>
    public static bool StaysAsBefore(string? reason) => reason is ReasonNetwork or ReasonFormat or ReasonShared or ReasonSystem;

    /// <summary>C の直下にあっても、利用者が作ったものではないフォルダー。</summary>
    private static readonly string[] WindowsMade =
        { "Windows", "Windows.old", "Program Files", "Program Files (x86)", "ProgramData", "Users", "PerfLogs", "Recovery", "ESD", "inetpub", "boot" };

    /// <summary>この Windows があるドライブ（C:\）。</summary>
    public string SystemDrive { get; init; } = @"C:\";
    /// <summary>ほかの内蔵ドライブ（別の Windows と、形式が違うものを除く）。</summary>
    public List<string> DataDrives { get; init; } = new();
    public List<string> OtherWindows { get; init; } = new();
    /// <summary>NTFS・ReFS でないドライブ。</summary>
    public List<string> OtherFormats { get; init; } = new();
    /// <summary>C の直下に作ったフォルダー。</summary>
    public List<string> RootFolders { get; init; } = new();
    public Dictionary<string, string> Labels { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public string Desktop { get; init; } = string.Empty;
    /// <summary>このアカウントの共有フォルダー（受け渡し場所）。まだなくても、固定したときに作る場所を入れる。</summary>
    public string Shared { get; init; } = string.Empty;
    /// <summary>ドキュメント・ピクチャ。</summary>
    public List<string> Documents { get; init; } = new();
    /// <summary>ほかの自分のフォルダー（ダウンロード・ミュージックなど）。別のドライブへ移してあれば、使える場所にする。</summary>
    public List<string> OwnFolders { get; init; } = new();
    /// <summary>それ自身と中を選べない場所。</summary>
    public List<string> Closed { get; init; } = new();
    /// <summary>それ自身を選べない場所（中は選べる）。</summary>
    public List<string> ClosedSelf { get; init; } = new();

    public IEnumerable<string> Elsewhere => DataDrives.Concat(RootFolders);

    /// <param name="profilePath">起動アカウントのフォルダー。null なら今のアカウント。</param>
    public static PcLayout Read(string? profilePath = null)
    {
        string system = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!;
        string profile = profilePath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string app = Path.TrimEndingDirectorySeparator(AppPaths.ApplicationDirectory);
        var layout = new PcLayout
        {
            SystemDrive = system,
            Desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Shared = SharedFolderFixer.FolderPath(AccountRole.CurrentAccountName),
            Documents = new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures }
                .Select(Environment.GetFolderPath).Where(p => p.Length > 0).ToList(),
            OwnFolders = ReadOwnFolders(),
            Closed = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Path.Combine(profile, "AppData"), app
            }.Where(p => p.Length > 0).ToList(),
            ClosedSelf = new List<string> { system, profile }
        };
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady)
                    continue;
                string root = drive.Name;
                layout.Labels[root] = drive.VolumeLabel;
                if (Same(root, system))
                    continue;
                (drive.DriveFormat is not ("NTFS" or "ReFS") ? layout.OtherFormats
                    : Directory.Exists(Path.Combine(root, "Windows", "System32")) ? layout.OtherWindows
                    : layout.DataDrives).Add(root);
            }
            catch (Exception ex)
            {
                ExecutionLogger.Info($"PcLayout: ドライブを読めない drive={drive.Name} error={ex.Message}");
            }
        }
        try
        {
            foreach (var dir in new DirectoryInfo(system).EnumerateDirectories())
            {
                if ((dir.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0 ||
                    WindowsMade.Contains(dir.Name, StringComparer.OrdinalIgnoreCase) || dir.Name.StartsWith('$') ||
                    layout.RefuseReason(dir.FullName) != null)
                    continue;
                layout.RootFolders.Add(dir.FullName);
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"PcLayout: {system} の直下を読めない error={ex.Message}");
        }
        return layout;
    }

    private static List<string> ReadOwnFolders()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
        return (key?.GetValueNames() ?? Array.Empty<string>())
            .Select(n => key!.GetValue(n) as string).Where(p => p is { Length: > 3 } && Path.IsPathFullyQualified(p))
            .Select(p => p!.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>その場所の扱いを決められない理由。決められるなら null。</summary>
    public string? RefuseReason(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
            return ReasonNetwork;
        if (path.Length < 3 || path[1] != ':' || path[2] != '\\')
            return "このPCの場所ではありません";
        string root = path[..3];
        if (OtherWindows.Any(w => Same(w, root)))
            return ReasonOtherWindows;
        if (OtherFormats.Any(w => Same(w, root)))
            return ReasonFormat;
        if (!Same(root, SystemDrive) && !DataDrives.Any(d => Same(d, root)))
        {
            try
            {
                var drive = new DriveInfo(root);
                if (drive.DriveType == DriveType.Network) return ReasonNetwork;
                if (!drive.IsReady) return "ドライブがつながっていません";
                if (drive.DriveFormat is not ("NTFS" or "ReFS")) return ReasonFormat;
            }
            catch (Exception ex) { return ex.Message; }
        }
        string? top = path.Split('\\', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1);
        if (Same(root, SystemDrive) && top?.EndsWith("_共有", StringComparison.Ordinal) == true)
            return ReasonShared;
        if (Closed.Any(c => Same(path, c) || Contains(c, path) || Contains(path, c)) ||
            ClosedSelf.Any(c => Same(path, c) || Contains(path, c)))
            return ReasonSystem;
        return null;
    }

    public string DisplayName(string path)
    {
        if (path.Length != 3)
            return path;
        string label = Labels.GetValueOrDefault(path, string.Empty);
        return $"{(label.Length > 0 ? label : "ドライブ")}（{path[..2]}）";
    }

    public static bool Same(string a, string b) =>
        a.TrimEnd('\\').Equals(b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ネットワークのドライブ名（S:\…）を \\ で始まる書き方にそろえる。ほかの場所はそのまま返す。
    /// 相手の機器へは問い合わせない（つながらない相手で待たされないため）。
    /// </summary>
    public static string NetworkPath(string path)
    {
        if (path.Length < 3 || path[1] != ':' || path[2] != '\\')
            return path;
        var name = new StringBuilder(1024);
        int length = name.Capacity;
        return WNetGetConnection(path[..2], name, ref length) == 0 && name.Length > 0
            ? (name.ToString().TrimEnd('\\') + path[2..]).TrimEnd('\\') : path;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetGetConnectionW")]
    private static extern int WNetGetConnection(string local, StringBuilder remote, ref int length);

    /// <summary>folder の中に path があるか（同じ場所は含まない）。</summary>
    public static bool Contains(string folder, string path) =>
        path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) && !Same(folder, path);
}
