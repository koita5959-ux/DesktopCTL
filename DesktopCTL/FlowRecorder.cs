using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// 流れの記録役（2026-12-30利用者合意）。固定中だけ、管理者の権限で裏で動き、固定したアカウントの「止まったもの」を、
/// 開いたファイルと呼び出し元と一緒に残す。見守り役（Watcher）が読んで、改善が必要かを見立てる。見るだけで、何も変えない。
/// ・アプリの正式な機能。開発システムログ（AdminRecorder）とはタスクも記録も別で、あちらを外しても動く
///   （本体の置き場所とタスクの登録のしかただけ、AdminRecorder のものを使う）
/// ・置き場所は C:\Program Files\DesktopCTL\flow。読めるのは、固定したアカウントと管理者だけ
/// ・固定を解除すると、記録を消して終わる
/// </summary>
internal static class FlowRecorder
{
    public const string Argument = "--flow-recorder";
    private const string TaskName = "DesktopCTL Flow";
    private const long MaxFileBytes = 2L * 1024 * 1024;

    private static string Folder => Path.Combine(AdminRecorder.Home, "flow");
    private static string FilePath => Path.Combine(Folder, "flow.jsonl");
    private static string OldPath => Path.Combine(Folder, "flow.old.jsonl");

    // ===== 固定したアカウントの側から =====

    private static bool _launchFailed;

    /// <summary>動いていなければ動かす。登録がないPC（インストーラーで入れていない）では、何もしない。</summary>
    public static bool EnsureRunning()
    {
        try
        {
            if (AdminRecorder.IsTaskRunning(TaskName)) return true;
            AdminRecorder.RunTask(TaskName);
            ExecutionLogger.Info("FlowRecorder: 流れの記録役を起動");
            _launchFailed = false;
            return true;
        }
        catch (Exception ex)
        {
            if (!_launchFailed)
                ExecutionLogger.Irregular("流れの記録役を起動できない", "起動できる", ex.Message, "止まった記録と窓だけで続ける（開いたファイルの名前と、呼び出し元が分からない）");
            _launchFailed = true;
            return false;
        }
    }

    /// <summary>続きを読む人。書いている途中の行は、次の回に読む。</summary>
    public sealed class Reader
    {
        private long _position;
        private bool _first = true;

        public List<FlowLine> Next()
        {
            var lines = new List<FlowLine>();
            var info = new FileInfo(FilePath);
            if (_first)
            {
                _first = false;
                if (File.Exists(OldPath)) { long all = 0; Read(OldPath, ref all, lines); }
            }
            if (!info.Exists) return lines;
            // 大きくなって新しいファイルに替わったときは、前のファイルの残りから読む。
            if (info.Length < _position)
            {
                if (File.Exists(OldPath)) Read(OldPath, ref _position, lines);
                _position = 0;
            }
            if (info.Length > _position) Read(FilePath, ref _position, lines);
            return lines;
        }

        private static void Read(string path, ref long position, List<FlowLine> lines)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length <= position) return;
            file.Position = position;
            var bytes = new byte[file.Length - position];
            int read = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            int end = Array.LastIndexOf(bytes, (byte)'\n', Math.Max(0, read - 1)) + 1;
            position += end;
            foreach (var text in Encoding.UTF8.GetString(bytes, 0, end).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (FlowLine.FromJson(text) is { } line) lines.Add(line);
        }
    }

    // ===== 登録と片付け（管理者の権限で） =====

    public static void Register(string exe, string appDir)
    {
        AdminRecorder.RegisterTask(TaskName, "DesktopCTL の固定中に、止まったものの原因を調べるための記録。固定していないときは、すぐ終わります。", exe, $"{Argument} \"{appDir}\"");
        // 固定したまま更新したときは、そのまま続ける。
        if (FixedAccount(appDir) != null) AdminRecorder.RunTask(TaskName);
    }

    /// <summary>登録と記録を消す（動いている本体は、AdminRecorder.Remove が同じ名前で止める）。</summary>
    public static bool RemoveTask() => AdminRecorder.DeleteTask(TaskName);

    public static bool RemoveFiles()
    {
        ProcessTrace.StopSessions(SessionTail);
        if (!Directory.Exists(Folder)) return false;
        Directory.Delete(Folder, recursive: true);
        return true;
    }

    // ===== 記録役 =====

    private const string SessionTail = " (Flow)";

    /// <summary>固定中のアカウント。固定していなければ空。読めなければ null。</summary>
    private static string? ReadAccount(string appDir)
    {
        string path = Path.Combine(appDir, "admin", "policy.json");
        try
        {
            if (!File.Exists(path)) return string.Empty;
            return AdminPolicy.FromJson(File.ReadAllText(path)) is { StartupFixed: true, ManagedAccount: { Length: > 0 } account } ? account : string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { return null; }
    }

    private static string? FixedAccount(string appDir) => ReadAccount(appDir) is { Length: > 0 } account ? account : null;

    /// <summary>引数：--flow-recorder &lt;インストール先&gt;。固定が解除されるまで戻らない。</summary>
    public static int Run(string[] args)
    {
        string appDir = args[2].Trim('"');
        if (FixedAccount(appDir) is not { } account) return 0;
        var user = (SecurityIdentifier)new NTAccount(Environment.MachineName, account).Translate(typeof(SecurityIdentifier));
        Prepare(user);
        var tree = new FlowTree(user.Value);
        var gate = new object();
        void Write(FlowLine? line)
        {
            if (line == null) return;
            try
            {
                if (new FileInfo(FilePath) is { Exists: true, Length: > MaxFileBytes }) File.Move(FilePath, OldPath, overwrite: true);
                File.AppendAllText(FilePath, line.ToJson() + "\n", new UTF8Encoding(false));
            }
            catch (IOException) { }   // 読んでいる側と重なったとき。1行を落としても、止まった記録そのものは Windows に残る。
        }
        using var trace = new ProcessTrace(SessionTail, kills: false);
        trace.OnStarted += e =>
        {
            string path = AdminRecorder.PathOf(e.Pid) ?? e.Name;
            lock (gate) tree.Started(e.At, e.Pid, e.ParentPid, e.Sid, path, e.CommandLine, e.AlreadyRunning);
        };
        trace.OnEnded += e => { lock (gate) Write(tree.Ended(e.Pid, e.ExitCode)); };
        trace.Start();
        while (true)
        {
            Thread.Sleep(2000);
            // 保存の途中で読めないときは、前のまま続ける。
            if (ReadAccount(appDir) is { } now && !now.Equals(account, StringComparison.OrdinalIgnoreCase)) break;
        }
        trace.Dispose();
        lock (gate)
            for (int i = 0; i < 5; i++)
                try { RemoveFiles(); break; }
                catch (IOException) { Thread.Sleep(500); }   // 見守り役が読んでいる途中のことがある。
        // 人が替わっただけなら、その人の分を始めからやりなおす。
        return FixedAccount(appDir) != null ? Run(args) : 0;
    }

    /// <summary>開いたファイルの名前が残るため、ほかの利用者には読ませない。</summary>
    private static void Prepare(SecurityIdentifier user)
    {
        var info = Directory.CreateDirectory(Folder);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        void Allow(IdentityReference who, FileSystemRights rights) =>
            security.AddAccessRule(new FileSystemAccessRule(who, rights, inherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl);
        Allow(user, FileSystemRights.ReadAndExecute);
        info.SetAccessControl(security);
    }
}
