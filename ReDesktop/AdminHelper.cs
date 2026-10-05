using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Resume;

/// <summary>
/// 管理者として動く補助役。ReDesktop.exe自身を --admin-helper 付きで昇格起動する。
/// 本体は通常の権限のまま常駐し、管理者の許可は1回の操作（PC終了・PC再起動、起動時の復元）
/// につき1回だけ求める（2026-10-06利用者合意）。補助役が受け持つのは、本体の権限では
/// 扱えない次の処理だけ。
/// ・管理者として動くアプリの窓へ閉じる指示を送る（Windowsは低い権限からの指示を拒否する。
///   2026-10-06実機：管理者のタスク マネージャーが閉じられず「PC再起動」を中止した）
/// ・次回起動するOSの固定（bcdedit）
/// ・再起動後、管理者として動いていたアプリを管理者で開き、記録した位置へ戻す
/// 本体との通信は名前付きパイプ（本体側が毎回ランダムな名前で作る）。本体が終わると
/// パイプが切れ、補助役も終わる。
/// </summary>
internal sealed class AdminHelper : IDisposable
{
    public const string Argument = "--admin-helper";

    // {current} は「現在起動中のエントリ」を指すbcdeditの予約識別子。休止状態・高速
    // スタートアップも同じ昇格の中で無効化する（従来のBootControllerと同じ内容）。
    private const string FixNextBootScript =
        "bcdedit /bootsequence {current} & " +
        "powercfg /hibernate off & " +
        "powercfg /h off";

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
        string pipeName = "ReDesktopAdminHelper_" + Guid.NewGuid().ToString("N");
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

    /// <summary>
    /// 本体より高い権限（管理者）で動いているアプリの窓を探し、補助役から閉じる指示を送る。
    /// 強制終了はしない。戻り値は閉じる指示を送った窓の数（無ければ0で、補助役には何も送らない）。
    /// まだ残っている窓は、続くStartFormと同じ閉じる処理が「閉じられなかった窓」として数える。
    /// </summary>
    public int CloseElevatedWindows(string purpose)
    {
        var windows = FindElevatedWindows();
        if (windows.Count == 0)
        {
            ExecutionLogger.Info($"{purpose}: 管理者のアプリの窓なし");
            return 0;
        }

        string list = string.Join(",", windows.Select(h => h.ToInt64().ToString()));
        string? reply = Send("CLOSE " + list);
        ExecutionLogger.Info($"{purpose}: 管理者のアプリへ閉じる指示 windows={windows.Count} reply={reply ?? "(なし)"}");
        return windows.Count;
    }

    /// <summary>次回起動するOSを今のOSに固定する。</summary>
    public bool FixNextBoot()
    {
        string? reply = Send("FIXBOOT");
        ExecutionLogger.Info($"AdminHelper: 次回起動先固定 reply={reply ?? "(なし)"}");
        return reply == "OK";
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

    /// <summary>本体より高い権限（管理者）で動いているアプリの、記録対象になる窓。</summary>
    public static List<IntPtr> FindElevatedWindows()
    {
        var result = new List<IntPtr>();
        uint currentProcessId = (uint)Environment.ProcessId;
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hWnd))
                return true;
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint processId);
            if (processId == 0 || processId == currentProcessId)
                return true;
            try
            {
                using var process = Process.GetProcessById((int)processId);
                if (!ScreenCapturer.IsEligibleCaptureWindow(hWnd, process.ProcessName, allowInvisible: false))
                    return true;
                if (WindowsApplicationSupport.IsProcessMorePrivilegedThanCurrent((int)processId))
                    result.Add(hWnd);
            }
            catch
            {
                // 列挙中に終了したプロセスは対象外
            }
            return true;
        }, IntPtr.Zero);
        return result;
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
                case "CLOSE":
                    return CloseWindows(body);
                case "FIXBOOT":
                    return RunFixNextBoot();
                case "LAUNCH":
                    var entry = JsonSerializer.Deserialize<ProfileEntry>(body);
                    return entry == null ? "NG invalid-entry" : LaunchEntry(entry);
                case "EXIT":
                    exit = true;
                    return "OK";
                default:
                    return "NG unknown-command";
            }
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error($"AdminHelper(補助役): 処理に失敗 command={command}", ex);
            return "NG exception";
        }
    }

    private static string CloseWindows(string body)
    {
        var windows = body
            .Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => new IntPtr(long.Parse(s)))
            .Where(NativeMethods.IsWindow)
            .ToList();

        foreach (var hWnd in windows)
        {
            bool posted = NativeMethods.PostMessage(hWnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            ExecutionLogger.Info(
                $"AdminHelper(補助役): 閉じる指示 hwnd=0x{hWnd.ToInt64():X} title=\"{GetWindowTitle(hWnd)}\" posted={posted}");
        }

        // 保存の確認などで残る窓は、本体側の閉じる処理と知らせに任せる。ここでは短く待つだけ。
        var stopwatch = Stopwatch.StartNew();
        List<IntPtr> remaining = windows;
        while (stopwatch.ElapsedMilliseconds < 5000)
        {
            remaining = windows.Where(h => NativeMethods.IsWindow(h) && NativeMethods.IsWindowVisible(h)).ToList();
            if (remaining.Count == 0)
                break;
            Thread.Sleep(200);
        }

        ExecutionLogger.Info(
            $"AdminHelper(補助役): 閉じる指示の結果 requested={windows.Count} stillOpen={remaining.Count} " +
            $"elapsedMs={stopwatch.ElapsedMilliseconds}");
        return $"OK stillOpen={remaining.Count}";
    }

    private static string RunFixNextBoot()
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{FixNextBootScript}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi);
        if (process == null)
            return "NG start-failed";
        process.WaitForExit();
        ExecutionLogger.Info($"AdminHelper(補助役): 次回起動先固定 exitCode={process.ExitCode}");
        return process.ExitCode == 0 ? "OK" : $"NG exitCode={process.ExitCode}";
    }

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
