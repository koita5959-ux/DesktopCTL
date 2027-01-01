using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace DesktopCTL;

/// <summary>
/// 管理者として動く補助役。DesktopCTL.exe自身を --admin-helper 付きで昇格起動する。
/// 本体は通常の権限のまま動き、補助役が受け持つのは、本体の権限では扱えない次の処理だけ。
/// ・起動時の再現で、管理者として動いていたアプリを管理者で開き、記録した位置へ戻す
///   （管理者のアカウントのときだけ。2026-10-06利用者合意）
/// ・管理者の設定（アプリのフォルダー内の admin\policy.json）の保存と、全アカウント共通の自動起動の登録
/// 利用者のアカウントの「管理者指定起動」では、この補助役の起動に管理者のパスワードが通ったことを
/// 画面の全機能を開く条件にし、画面を閉じるまで補助役を保つ（2026-12-16利用者合意）。
/// 本体との通信は名前付きパイプ（本体側が毎回ランダムな名前で作る）。本体が終わると
/// パイプが切れ、補助役も終わる。
/// </summary>
internal sealed class AdminHelper : IDisposable
{
    public const string Argument = "--admin-helper";

    private readonly NamedPipeServerStream _pipe;
    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly object _sync = new();
    private bool _disposed;

    private AdminHelper(NamedPipeServerStream pipe)
    {
        _pipe = pipe;
        _reader = new StreamReader(pipe, new UTF8Encoding(false));
        _writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
    }

    // ===== 本体側 =====

    /// <summary>
    /// 管理者の許可を求めて補助役を起動する。許可されなかった・起動できなかった場合はnull。
    /// 許可の画面が出ている間は戻らないため、UIスレッドから直接呼ばない。
    /// owner は許可の画面を前面に出すための本体の窓（背後からだとタスクバーで点滅するだけになる）。
    /// </summary>
    public static AdminHelper? TryStart(string purpose, IntPtr owner)
    {
        string pipeName = "DesktopCTLAdminHelper_" + Guid.NewGuid().ToString("N");
        NamedPipeServerStream? pipe = null;
        try
        {
            pipe = new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

            string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"{Argument} {pipeName} \"{ExecutionLogger.LogFilePath}\"",
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
                ErrorDialogParentHandle = owner
            };

            ExecutionLogger.Info($"AdminHelper: 管理者の許可を求める purpose={purpose}");
            using var process = Process.Start(psi);
            if (process == null)
            {
                ExecutionLogger.Warn("AdminHelper: 補助役を起動できなかった");
                pipe.Dispose();
                return null;
            }

            var connect = pipe.WaitForConnectionAsync();
            if (!connect.Wait(TimeSpan.FromSeconds(30)))
            {
                ExecutionLogger.Warn($"AdminHelper: 補助役が30秒以内に接続しなかった pid={process.Id}");
                pipe.Dispose();
                return null;
            }

            var helper = new AdminHelper(pipe);
            string? reply = helper.Send("PING");
            if (reply != "OK")
            {
                ExecutionLogger.Warn($"AdminHelper: 補助役の応答が不正 reply={reply ?? "(なし)"}");
                helper.Dispose();
                return null;
            }

            ExecutionLogger.Info($"AdminHelper: 管理者の許可あり 補助役を開始 pid={process.Id}");
            return helper;
        }
        catch (Win32Exception ex)
        {
            // 許可の画面で「いいえ」を選んだ場合（ERROR_CANCELLED=1223）もここに来る。
            ExecutionLogger.Warn($"AdminHelper: 管理者の許可が得られなかった code={ex.NativeErrorCode} {ex.Message}");
            pipe?.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AdminHelper: 補助役の起動で予期しない例外", ex);
            pipe?.Dispose();
            return null;
        }
    }

    /// <summary>管理者として動いていたアプリを管理者で開き、記録した位置へ戻す。</summary>
    public bool Launch(ProfileEntry entry)
    {
        string? reply = Send("LAUNCH " + JsonSerializer.Serialize(entry));
        ExecutionLogger.Info(
            $"AdminHelper: 管理者のアプリを開く process={entry.ProcessName} title=\"{entry.CapturedWindowTitle}\" " +
            $"reply={reply ?? "(なし)"}");
        return reply != null && reply.StartsWith("OK", StringComparison.Ordinal);
    }

    /// <summary>管理者の設定（アプリのフォルダー内の admin\policy.json）を補助役の権限で保存する。</summary>
    public bool SavePolicy(AdminPolicy policy)
    {
        string? reply = Send("SAVEPOLICY " + policy.ToSingleLineJson());
        // 断られた理由は、そのまま画面に出せるよう例外で返す。
        if (reply?.StartsWith("BLOCKED ", StringComparison.Ordinal) == true)
            throw new PolicyBlockedException(JsonSerializer.Deserialize<string>(reply[8..])!);
        ExecutionLogger.Info($"AdminHelper: 管理者の設定を保存 reply={reply ?? "(なし)"}");
        return reply == "OK";
    }

    /// <summary>固定する前に、共有フォルダーと入口を用意する。用意できなければ、その理由を返す。</summary>
    public string? PrepareShare(string account)
    {
        string? reply = Send("PREPARESHARE " + JsonSerializer.Serialize(account));
        return reply == "OK" ? null
            : reply?.StartsWith("FAILED ", StringComparison.Ordinal) == true ? JsonSerializer.Deserialize<string>(reply[7..])
            : "共有フォルダーを用意する途中で問題が起きました。";
    }

    /// <summary>設定の保存を伴わない変更（画面の記録）を、変更履歴に残す。</summary>
    public bool NoteChange(ChangeLog.Entry entry) => Send("NOTECHANGE " + ChangeLog.EntriesToJson(new[] { entry })) == "OK";

    /// <summary>アカウントごとのメモを保存する。</summary>
    public bool SaveNote(AccountNote note) => Send("SAVENOTE " + note.ToJson()) == "OK";

    /// <summary>
    /// フォルダーの中のフォルダーの名前（「試して直す」で、利用者のアカウントからは開けない場所を選ぶため）。読めなければ null。
    /// </summary>
    public List<string>? ListFolders(string path)
    {
        string? reply = Send("LISTFOLDERS " + JsonSerializer.Serialize(path));
        return reply != null && reply.StartsWith("OK ", StringComparison.Ordinal) ? JsonSerializer.Deserialize<List<string>>(reply[3..]) : null;
    }

    /// <summary>管理者のアカウントだけに登録された起動項目（「スタートアップ」で知らせるだけ）。分からなければ null。</summary>
    public (string Account, List<SignInItems.Item> Items)? AdminStartupItems()
    {
        string? reply = Send("ADMINSTARTUP");
        return reply?.StartsWith("OK ", StringComparison.Ordinal) != true ? null
            : JsonSerializer.Deserialize<AdminStartup>(reply[3..]) is { } found ? (found.Account, found.Items) : null;
    }

    private sealed record AdminStartup(string Account, List<SignInItems.Item> Items);

    /// <summary>補助役との通信がまだ生きているか。</summary>
    public bool IsAlive => !_disposed && _pipe.IsConnected;

    public void Dispose()
    {
        if (_disposed) return;
        Send("EXIT");
        _disposed = true;
        try { _pipe.Dispose(); } catch { }
        ExecutionLogger.Info("AdminHelper: 補助役を終了");
    }

    private string? Send(string command)
    {
        lock (_sync)
        {
            if (_disposed) return null;
            try
            {
                _writer.WriteLine(command);
                return _reader.ReadLine();
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"AdminHelper: 補助役との通信に失敗 command={command.Split(' ')[0]} {ex.Message}");
                return null;
            }
        }
    }

    // ===== 補助役（管理者として動く側） =====

    /// <summary>
    /// 補助役の入口。args: [exe, --admin-helper, パイプ名, ログのパス]
    /// </summary>
    public static void RunHelper(string[] args)
    {
        if (args.Length < 4)
            return;

        ExecutionLogger.Attach(args[3]);
        ExecutionLogger.Info($"AdminHelper(補助役): 開始 pid={Environment.ProcessId}");
        try
        {
            using var pipe = new NamedPipeClientStream(".", args[2], PipeDirection.InOut);
            pipe.Connect(10000);
            using var reader = new StreamReader(pipe, new UTF8Encoding(false));
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                string reply = HandleCommand(line, out bool exit);
                writer.WriteLine(reply);
                if (exit)
                    break;
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("AdminHelper(補助役): 異常終了", ex);
        }
        ExecutionLogger.Info("AdminHelper(補助役): 終了");
    }

    private static string HandleCommand(string line, out bool exit)
    {
        exit = false;
        int space = line.IndexOf(' ');
        string command = space < 0 ? line : line[..space];
        string body = space < 0 ? string.Empty : line[(space + 1)..];
        try
        {
            switch (command)
            {
                case "PING":
                    return "OK";
                case "LAUNCH":
                    var entry = JsonSerializer.Deserialize<ProfileEntry>(body);
                    return entry == null ? "NG invalid-entry" : LaunchEntry(entry);
                case "SAVEPOLICY":
                    var policy = AdminPolicy.FromJson(body);
                    if (policy == null)
                        return "NG invalid-policy";
                    policy.Save();
                    ExecutionLogger.Info($"AdminHelper(補助役): 管理者の設定を保存 by={policy.UpdatedBy}");
                    return "OK";
                case "PREPARESHARE":
                    return SharedFolderFixer.Prepare(JsonSerializer.Deserialize<string>(body)!) is { } problem
                        ? "FAILED " + JsonSerializer.Serialize(problem) : "OK";
                case "NOTECHANGE":
                    AdminPolicy.EnsureProtectedDirectory();
                    ChangeLog.Add(ChangeLog.EntriesFromJson(body));
                    return "OK";
                case "SAVENOTE":
                    if (AccountNote.FromJson(body) is not { Account.Length: > 0 } note)
                        return "NG invalid-note";
                    note.Save();
                    return "OK";
                case "LISTFOLDERS":
                    return "OK " + JsonSerializer.Serialize(VisibleFolders(JsonSerializer.Deserialize<string>(body)!));
                case "ADMINSTARTUP":
                    return "OK " + JsonSerializer.Serialize(new AdminStartup(AccountRole.CurrentAccountName, SignInItems.Read().Where(i => !i.Everyone).ToList()));
                case "EXIT":
                    exit = true;
                    return "OK";
                default:
                    return "NG unknown-command";
            }
        }
        catch (PolicyBlockedException ex)
        {
            return "BLOCKED " + JsonSerializer.Serialize(ex.Message);
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"AdminHelper(補助役): 処理に失敗 command={command}", ex);
            return "NG exception";
        }
    }

    /// <summary>そのフォルダーの中の、ふつうに見えるフォルダーの名前。読めなければ例外。</summary>
    internal static List<string> VisibleFolders(string path) =>
        new DirectoryInfo(path).EnumerateDirectories()
            .Where(d => (d.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0)
            .Select(d => d.Name).OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase).Take(2000).ToList();

    private static string LaunchEntry(ProfileEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.ProcessPath) || !File.Exists(entry.ProcessPath))
            return "NG no-executable";

        var before = FindWindowsOf(entry);
        var psi = new ProcessStartInfo
        {
            FileName = entry.ProcessPath,
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(entry.ProcessPath) ?? string.Empty
        };
        if (!string.IsNullOrWhiteSpace(entry.FilePath))
            psi.Arguments = $"\"{entry.FilePath}\"";
        Process.Start(psi)?.Dispose();
        ExecutionLogger.Info(
            $"AdminHelper(補助役): 起動 exe=\"{entry.ProcessPath}\" file=\"{entry.FilePath}\" existingWindows={before.Count}");

        // 新しく開いた窓を待つ。1つしか開けないアプリ（タスク マネージャー等）は既存の窓を使う。
        IntPtr hWnd = IntPtr.Zero;
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.ElapsedMilliseconds < 20000)
        {
            Thread.Sleep(250);
            hWnd = FindWindowsOf(entry).FirstOrDefault(h => !before.Contains(h));
            if (hWnd != IntPtr.Zero)
                break;
        }
        if (hWnd == IntPtr.Zero && before.Count > 0)
            hWnd = before[0];
        if (hWnd == IntPtr.Zero)
        {
            ExecutionLogger.Warn($"AdminHelper(補助役): 窓が見つからない process={entry.ProcessName} waitedMs={stopwatch.ElapsedMilliseconds}");
            return "NG no-window";
        }

        var bounds = GetRecordedBounds(entry);
        if (bounds == null)
            return $"OK hwnd=0x{hWnd.ToInt64():X} placement=not-recorded";

        WindowHelper.ApplyWindowPlacement(hWnd, bounds.Value, entry.WindowState);
        return $"OK hwnd=0x{hWnd.ToInt64():X}";
    }

    private static List<IntPtr> FindWindowsOf(ProfileEntry entry)
    {
        var result = new List<IntPtr>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd))
                return true;
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
            try
            {
                using var process = Process.GetProcessById((int)processId);
                if (!string.Equals(process.ProcessName, entry.ProcessName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch
            {
                return true;
            }

            if (!string.IsNullOrEmpty(entry.CapturedWindowClassName))
            {
                var className = new StringBuilder(256);
                NativeMethods.GetClassName(hWnd, className, className.Capacity);
                if (!string.Equals(className.ToString(), entry.CapturedWindowClassName, StringComparison.Ordinal))
                    return true;
            }
            else if (string.IsNullOrEmpty(GetWindowTitle(hWnd)))
            {
                return true;
            }

            result.Add(hWnd);
            return true;
        }, IntPtr.Zero);
        return result;
    }

    // 記録した位置はモニター左上からの相対値。同じ名前のモニターが無ければ記録時のモニター位置を使う。
    private static Rectangle? GetRecordedBounds(ProfileEntry entry)
    {
        if (!entry.CapturedX.HasValue || !entry.CapturedY.HasValue ||
            !entry.CapturedWidth.HasValue || !entry.CapturedHeight.HasValue)
            return null;

        var screen = Screen.AllScreens.FirstOrDefault(
            s => string.Equals(s.DeviceName, entry.CapturedMonitorDeviceName, StringComparison.OrdinalIgnoreCase));
        int left = screen?.Bounds.Left ?? entry.CapturedMonitorLeft ?? 0;
        int top = screen?.Bounds.Top ?? entry.CapturedMonitorTop ?? 0;
        return new Rectangle(
            left + entry.CapturedX.Value,
            top + entry.CapturedY.Value,
            entry.CapturedWidth.Value,
            entry.CapturedHeight.Value);
    }

    private static string GetWindowTitle(IntPtr hWnd)
    {
        int length = NativeMethods.GetWindowTextLength(hWnd);
        if (length <= 0)
            return string.Empty;
        var title = new StringBuilder(length + 1);
        NativeMethods.GetWindowText(hWnd, title, title.Capacity);
        return title.ToString();
    }
}
