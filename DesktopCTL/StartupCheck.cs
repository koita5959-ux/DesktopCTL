using System.Diagnostics;
using System.Management;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Win32;

namespace DesktopCTL;

/// <summary>
/// 「スタートアップ」の控え（2027-01-02利用者合意）。「確かめなおす（再起動）」を押したときだけ、次のサインインから2分、裏で見て、
/// いつもの準備として何が動き、何が残ったか（動き続けているか・つながったドライブ・出た画面）を残す。見るだけで、何も変えない。
/// ・次のサインインで動かすために、そのアカウントの RunOnce に1つだけ書く（動くときに Windows が消す）。起動項目の登録には触れない
/// ・固定中は使わない（止まったものは見守り役が見る）。固定したあとの結果は、見守り役が2分後に NoteResult で残す
/// ・指示の全文は残さない（パスワードが入ることがあるため）
/// </summary>
internal static class StartupCheck
{
    public const string Argument = "--startup-check";
    private const string RunOnce = @"Software\Microsoft\Windows\CurrentVersion\RunOnce", ValueName = "DesktopCTL Startup Check";
    private const string InstanceName = "DesktopCTL_StartupCheck";
    public const string CheckFile = "startup_check.json", ResultFile = "startup_result.json", RequestFile = "startup_request.json";
    public const int Seconds = 120;

    /// <summary>1つの起動項目について、分かったこと。</summary>
    public sealed class Seen
    {
        public bool Ran { get; set; }
        /// <summary>2分たっても動いていたか。</summary>
        public bool StillRunning { get; set; }
        public bool Window { get; set; }
        /// <summary>つないだドライブ（"S:"）。</summary>
        public List<string> Drives { get; set; } = new();
    }

    /// <summary>登録にないのに、自分で動いたもの。</summary>
    public sealed class Other
    {
        public string Path { get; set; } = string.Empty;
        public bool StillRunning { get; set; }
    }

    public sealed class Report
    {
        public DateTime CheckedAt { get; set; }
        public Dictionary<string, Seen> Items { get; set; } = new();
        public List<Other> Others { get; set; } = new();
    }

    /// <summary>固定したあとの起動の結果（起動項目の見分け → 同じ結果か）。</summary>
    public sealed class Outcome
    {
        public DateTime At { get; set; }
        public Dictionary<string, bool> Same { get; set; } = new();
    }

    private sealed class Request { public DateTime At { get; set; } }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string PathFor(string file) => AccountStore.PathFor(AccountRole.CurrentAccountName, file);

    private static T? Read<T>(string file) where T : class
    {
        string path = PathFor(file);
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions) : null; }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"StartupCheck: 読めない file={file} error={ex.Message}");
            return null;
        }
    }

    private static void Write<T>(string file, T value)
    {
        string path = PathFor(file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, JsonOptions), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    public static Report? Load() => Read<Report>(CheckFile);
    public static Outcome? LoadOutcome() => Read<Outcome>(ResultFile);

    public static bool IsRunning()
    {
        if (!Mutex.TryOpenExisting(InstanceName, out var running)) return false;
        running.Dispose();
        return true;
    }

    /// <summary>頼んだのに、控えができないまま次のサインインを迎えたか（途中で電源が切れたなど）。</summary>
    public static bool WasInterrupted() =>
        !IsRunning() && Read<Request>(RequestFile) is { } request && !(Load()?.CheckedAt > request.At) && SignedInAt() > request.At;

    private static DateTime SignedInAt()
    {
        using var self = Process.GetCurrentProcess();
        return SystemFacts.SignInTime(self.SessionId) ?? DateTime.MinValue;
    }

    // ===== 頼む =====

    /// <summary>次のサインインで1回だけ確かめるようにする。</summary>
    public static void Ask()
    {
        string self = Environment.ProcessPath ?? Application.ExecutablePath;
        Write(RequestFile, new Request { At = DateTime.Now });
        using var key = Registry.CurrentUser.CreateSubKey(RunOnce);
        key.SetValue(ValueName, $"\"{self}\" {Argument}");
        ExecutionLogger.Info("StartupCheck: 次のサインインで確かめるように登録した");
    }

    /// <summary>再起動をやめたとき。</summary>
    public static void Cancel()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunOnce, writable: true)) key?.DeleteValue(ValueName, throwOnMissingValue: false);
        File.Delete(PathFor(RequestFile));
        ExecutionLogger.Info("StartupCheck: 登録を取り消した");
    }

    // ===== 見る =====

    private sealed record Running(int Pid, int Parent, string Path, string Opened, DateTime FirstAt);

    /// <summary>入口。サインインから2分まで見て、控えを残す。</summary>
    public static void Run()
    {
        try
        {
            using var own = new Mutex(true, InstanceName, out bool isNew);
            if (!isNew || AdminPolicy.LoadActive()?.StartupFixed == true) return;
            var items = SignInItems.ReadAll();
            SignInItems.Log("起動の確かめ", items, AdminPolicy.Load(), null);
            var signedIn = SignedInAt();
            var until = (signedIn == DateTime.MinValue || DateTime.Now - signedIn > TimeSpan.FromMinutes(5) ? DateTime.Now : signedIn).AddSeconds(Seconds);
            var all = new Dictionary<(int, string), Running>();
            var windows = new HashSet<int>();
            while (true)
            {
                foreach (var p in Look()) all.TryAdd((p.Pid, p.Path), p);
                NoteWindows(windows);
                if (DateTime.Now >= until) break;
                Thread.Sleep(500);
            }
            var report = Summarize(items, all.Values.ToList(), Look().Select(p => (p.Pid, p.Path)).ToHashSet(), windows, NetworkDrives());
            Write(CheckFile, report);
            File.Delete(PathFor(RequestFile));
            ExecutionLogger.Info($"StartupCheck: 確かめた 起動項目={report.Items.Count} 動いた={report.Items.Count(i => i.Value.Ran)} ほか=[{string.Join(", ", report.Others.Select(o => o.Path))}] " +
                                 $"つないだドライブ=[{string.Join(", ", report.Items.SelectMany(i => i.Value.Drives).Distinct())}]");
            ApplicationConfiguration.Initialize();
            MessageBox.Show("起動のときの準備を確かめました。\n\nDesktopCTL を開き、「管理者指定起動」のあと、左の「スタートアップ」を見てください。",
                Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("StartupCheck: 確かめられなかった", ex);
        }
    }

    /// <summary>今動いている、このサインインのプログラム。場所を読めないもの（管理者の権限で動くものなど）は除く。</summary>
    private static List<Running> Look()
    {
        var result = new List<Running>();
        using var self = Process.GetCurrentProcess();
        using var search = new ManagementObjectSearcher($"SELECT ProcessId, ParentProcessId, ExecutablePath, CommandLine FROM Win32_Process WHERE SessionId = {self.SessionId}");
        foreach (ManagementObject p in search.Get())
            using (p)
                if (p["ExecutablePath"] is string { Length: > 0 } path && Convert.ToInt32(p["ProcessId"]) != Environment.ProcessId)
                    result.Add(new Running(Convert.ToInt32(p["ProcessId"]), Convert.ToInt32(p["ParentProcessId"]), path, FlowTree.OpenedFile(p["CommandLine"] as string ?? string.Empty), DateTime.Now));
        return result;
    }

    private static void NoteWindows(HashSet<int> pids) => NativeMethods.EnumWindows((hWnd, _) =>
    {
        if (!NativeMethods.IsWindowVisible(hWnd) || NativeMethods.GetWindowTextLength(hWnd) == 0) return true;
        NativeMethods.GetWindowThreadProcessId(hWnd, out uint pid);
        pids.Add((int)pid);
        return true;
    }, IntPtr.Zero);

    /// <summary>このサインインでつないだドライブ。Windows が自分でつなぎなおすもの（記憶した接続）は除く。相手の機器へは問い合わせない。</summary>
    public static List<string> NetworkDrives()
    {
        using var kept = Registry.CurrentUser.OpenSubKey("Network");
        var remembered = (kept?.GetSubKeyNames() ?? Array.Empty<string>()).Select(n => n.ToUpperInvariant() + ":").ToHashSet();
        return DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Network).Select(d => d.Name[..2].ToUpperInvariant()).Where(d => !remembered.Contains(d)).ToList();
    }

    private static bool IsOf(SignInItems.Item item, Running p) =>
        StartupPlan.KeyOf(item.Program) == StartupPlan.KeyOf(p.Path) && (item.File.Length == 0 || AppComposition.SamePath(item.File, p.Opened));

    private static Report Summarize(List<SignInItems.Item> items, List<Running> all, HashSet<(int, string)> now, HashSet<int> windows, List<string> drives)
    {
        var report = new Report { CheckedAt = DateTime.Now };
        foreach (var item in items)
        {
            var mine = all.Where(p => IsOf(item, p)).ToList();
            report.Items[StartupPlan.IdOf(item)] = new Seen
            {
                Ran = mine.Count > 0, StillRunning = mine.Any(p => now.Contains((p.Pid, p.Path))), Window = mine.Any(p => windows.Contains(p.Pid)),
                Drives = mine.Count > 0 ? SignInItems.DrivesOf(item, drives) : new()
            };
        }
        // 1つの台本しか動いていなければ、残ったドライブはその台本がつないだもの。
        var left = drives.Except(report.Items.Values.SelectMany(s => s.Drives)).ToList();
        var scripts = items.Where(i => i.File.Length > 0 && report.Items[StartupPlan.IdOf(i)].Ran).ToList();
        if (left.Count > 0 && scripts.Count == 1) report.Items[StartupPlan.IdOf(scripts[0])].Drives.AddRange(left);

        var byPid = all.GroupBy(p => p.Pid).ToDictionary(g => g.Key, g => g.First());
        foreach (var group in all.Where(p => IsSelfStarted(p, byPid, items)).GroupBy(p => StartupPlan.KeyOf(p.Path)))
            report.Others.Add(new Other { Path = group.First().Path, StillRunning = group.Any(p => now.Contains((p.Pid, p.Path))) });
        return report;
    }

    /// <summary>人が開いたものでも、登録された起動項目でもなく、自分で動いたものか。Windows の中のものは、固定しても止まらないため数えない。</summary>
    private static bool IsSelfStarted(Running p, Dictionary<int, Running> byPid, List<SignInItems.Item> items)
    {
        if (AppCatalog.IsUnder(p.Path, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
            Path.GetFileName(p.Path).Equals("DesktopCTL.exe", StringComparison.OrdinalIgnoreCase)) return false;
        for (int i = 0; i < 12; i++)
        {
            if (items.Any(item => IsOf(item, p))) return false;
            if (!byPid.TryGetValue(p.Parent, out var parent) || parent.Pid == p.Pid) return true;
            // エクスプローラーから始まったもの＝人が開いた（登録されたものは、上で除いてある）。
            if (Path.GetFileName(parent.Path).Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)) return false;
            p = parent;
        }
        return true;
    }

    // ===== 固定したあとの結果 =====

    /// <summary>固定したあとの起動が、控えたときと同じ結果になったかを残す（見守り役が、サインインから2分後に呼ぶ）。</summary>
    public static void NoteResult(AdminPolicy policy)
    {
        var report = Load();
        var now = Look();
        var outcome = new Outcome { At = DateTime.Now };
        foreach (var item in SignInItems.ReadAll().Where(i => AppCatalog.IsPathUsable(policy, i.Program)))
        {
            string id = StartupPlan.IdOf(item);
            if (StartupPlan.SameResult(report?.Items.GetValueOrDefault(id), now.Any(p => IsOf(item, p)), d => new DriveInfo(d).DriveType == DriveType.Network) is { } same)
                outcome.Same[id] = same;
        }
        Write(ResultFile, outcome);
        ExecutionLogger.Info($"StartupCheck: 起動の結果 [{string.Join(", ", outcome.Same.Select(s => $"{s.Key}={(s.Value ? "○" : "△")}"))}]");
    }
}
