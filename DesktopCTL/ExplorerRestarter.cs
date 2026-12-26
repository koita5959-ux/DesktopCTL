using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace DesktopCTL;

/// <summary>
/// 固定（と固定中の保存）のとき、起動アカウントのエクスプローラーを一度終わらせ、保存（ピン情報の削除と
/// 並びの指定）が済んでから起動しなおす（docs/回答_段階Aの報告へ_v1.md 2章）。
/// ・終わらせておくのは、サインインしたまま保存すると、エクスプローラーが古いピンを書き戻すため
/// ・起動しなおしで並びの指定がその場で当たり、管理者が固定したその場で仕上がりを確かめられる
/// 画面（利用者の権限で動く）から呼ぶ。管理者の権限で起動しなおすと管理者として動くエクスプローラーになるため。
/// </summary>
/// <summary>エクスプローラーの起動しなおしの結果。</summary>
internal enum ExplorerRestartResult
{
    /// <summary>終わりきり、タスクバーが続けて応答した。</summary>
    Stable,
    /// <summary>前のエクスプローラーが終わりきらなかった（保存はしていない）。</summary>
    OldRemains,
    /// <summary>起動しなおしても、タスクバーが応答しなかった。</summary>
    TaskbarNotReady
}

internal static class ExplorerRestarter
{
    private static volatile string? _stage;

    /// <summary>今していること（WorkingNotice が画面に出す）。null なら何もしていない。</summary>
    public static string? Stage { get => _stage; set => _stage = value; }

    private const uint WmExitExplorer = 0x5B4; // タスクバーの「エクスプローラーの終了」と同じ知らせ

    /// <summary>
    /// 前のエクスプローラーが終わりきったときだけ保存する。終わりきらないまま進めると、新しいほうが
    /// 応答しなくなり、タスクバーが戻らなかった（2026-12-23 標準_A 実機、v1.24.06）。
    /// </summary>
    public static async Task<(bool Saved, ExplorerRestartResult Result)> AroundAsync(Func<Task<bool>> save)
    {
        int session = Process.GetCurrentProcess().SessionId;
        if (!await Task.Run(() => Exit(session)))
        {
            // 残っている間は、起動しなおしを繰り返してもタスクバーが戻らない（2026-12-24 実機。約84秒待たせた）。
            // 1回だけ起動し、PCの再起動を促す。
            await Task.Run(() => Start(session));
            Stage = null;
            return (false, ExplorerRestartResult.OldRemains);
        }
        bool saved = false, ready = false;
        try
        {
            Stage = "アプリの制限と起動の設定を書き込んでいます";
            saved = await save();
        }
        finally
        {
            ready = await Task.Run(() => StartStable(session));
            Stage = null;
        }
        return (saved, ready ? ExplorerRestartResult.Stable : ExplorerRestartResult.TaskbarNotReady);
    }

    /// <summary>
    /// 固定が安定せず取り消したとき、権限の解放が済んでから起動しなおす。サインアウトやタスクバーの変更を止めていた設定を、
    /// エクスプローラーに読み直させるため。並びには触れない。「解除する」では呼ばない（2026-12-25利用者合意）。
    /// </summary>
    /// <returns>タスクバーが戻ったか。</returns>
    public static Task<bool> RestartAsync()
    {
        int session = Process.GetCurrentProcess().SessionId;
        return Task.Run(() =>
        {
            Exit(session);
            bool ready = StartStable(session);
            Stage = null;
            return ready;
        });
    }

    /// <summary>起動しなおし、タスクバーが戻らなければ1回だけやりなおす。</summary>
    private static bool StartStable(int session)
    {
        if (Start(session))
            return true;
        ExecutionLogger.Irregular("Explorer タスクバーが戻らない", "1回で戻る", "戻らなかった", "もう一度起動しなおす");
        Exit(session);
        return Start(session);
    }

    /// <returns>前のエクスプローラーが終わりきったか。</returns>
    private static bool Exit(int session)
    {
        Stage = "エクスプローラーを終わらせています（タスクバーが消えます）";
        try
        {
            // 終わらせるもの。Windows が自動で起動しなおした新しいものと分けるため、先に控える。
            var targets = Remaining(session).ToHashSet();
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            bool sent = tray != IntPtr.Zero && PostMessage(tray, WmExitExplorer, IntPtr.Zero, IntPtr.Zero);
            if (!sent)
                ExecutionLogger.Irregular("Explorer 終了の合図を送れない", "タスクバーへ送れる",
                    tray == IntPtr.Zero ? "タスクバーがない" : "送るのに失敗した", "そのまま待ち、残れば強制的に止める");

            // 終わるのを待つ（終わるときにピン情報を書き出すので、書き出し終わってから消す）。
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10000 && Explorers(session).Count > 0)
                Thread.Sleep(250);
            int killed = 0;
            foreach (var p in Explorers(session))
            {
                // 残ったもの（フォルダーの窓の別プロセスなど）は止める。止めたあとでは理由を調べられないため、先に様子を残す。
                ExecutionLogger.Irregular($"Explorer 合図で終わらない pid={p.Id}", "10秒以内に自分で終わる",
                    $"{sw.ElapsedMilliseconds}ms 待っても残っている（合図={(sent ? "送れた" : "送れない")} 合図の前からあった={targets.Contains(p.Id)}）",
                    "様子を書き出して、強制的に止める");
                WriteRemains(p.Id);
                try { p.Kill(); p.WaitForExit(3000); killed++; }
                catch (Exception ex)
                {
                    ExecutionLogger.Irregular($"Explorer 止められない pid={p.Id}", "強制的に止められる", ex.Message, "なくなるまで最長10秒待つ");
                }
            }
            // 止めたあとも処理が残ることがあるため、なくなるまで確かめる。
            var remains = Remaining(session).Where(targets.Contains).ToList();
            for (int i = 0; i < 40 && remains.Count > 0; i++)
            {
                Thread.Sleep(250);
                remains = Remaining(session).Where(targets.Contains).ToList();
            }
            if (remains.Count > 0)
            {
                ExecutionLogger.Irregular($"Explorer 終わりきらない session={session}", "止めたあとになくなる",
                    $"pids=[{string.Join(", ", remains)}] ms={sw.ElapsedMilliseconds}", "終わっていないものとして呼び出し元へ返す");
                return false;
            }
            ExecutionLogger.Info($"Explorer: 終わらせた session={session} tray={(tray != IntPtr.Zero)} ms={sw.ElapsedMilliseconds} 強制的に止めた数={killed}");
            return true;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Explorer: 終わらせられなかった", ex);
            return false;
        }
    }

    /// <summary>
    /// 合図で終わらなかったエクスプローラーの様子（残っている窓と、Windows のフォルダーの外から入り込んだ部品）。
    /// 見るだけ。読み取りが長引いても固定を待たせないよう、2秒で切り上げる。
    /// </summary>
    private static void WriteRemains(int pid)
    {
        var read = Task.Run(() =>
        {
            ReadPart("窓", () => DescribeWindows(pid));
            ReadPart("外から入った部品", () => DescribeOutsideModules(pid));
        });
        if (!read.Wait(2000))
            ExecutionLogger.Irregular($"Explorer 残った様子を読みきれない pid={pid}", "2秒以内", "終わらない", "読むのを待たずに先へ進む");

        void ReadPart(string name, Func<string> describe)
        {
            string text;
            try { text = describe(); }
            catch (Exception ex) { text = "読めない " + ex.Message; }
            ExecutionLogger.Info($"Explorer: 残った様子 pid={pid} {name}={text}");
        }
    }

    private static string DescribeWindows(int pid)
    {
        var visible = new List<string>();
        var hidden = new Dictionary<string, int>();
        NativeMethods.EnumWindows((hWnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hWnd, out uint owner);
            if (owner != (uint)pid)
                return true;
            var cls = new StringBuilder(256);
            NativeMethods.GetClassName(hWnd, cls, cls.Capacity);
            string hung = NativeMethods.IsHungAppWindow(hWnd) ? "(応答なし)" : string.Empty;
            if (NativeMethods.IsWindowVisible(hWnd))
            {
                var title = new StringBuilder(256);
                NativeMethods.GetWindowText(hWnd, title, title.Capacity);
                visible.Add($"0x{hWnd.ToInt64():X} {cls}「{title}」{hung}");
            }
            else
            {
                string key = cls + hung;
                hidden[key] = hidden.GetValueOrDefault(key) + 1;
            }
            return true;
        }, IntPtr.Zero);
        return $"見える{visible.Count}個[{string.Join(", ", visible)}] " +
               $"隠れた{hidden.Values.Sum()}個[{string.Join(", ", hidden.OrderByDescending(h => h.Value).Select(h => $"{h.Key}:{h.Value}"))}]";
    }

    private static string DescribeOutsideModules(int pid)
    {
        using var process = Process.GetProcessById(pid);
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows) + @"\";
        var paths = process.Modules.Cast<ProcessModule>().Select(m => m.FileName ?? string.Empty).ToList();
        // 画面の部品（グラフィックスなど）のドライバーは Windows のフォルダーの中にあるが、他社のものなので含める。
        var outside = paths.Where(p => !p.StartsWith(windows, StringComparison.OrdinalIgnoreCase) ||
                                       p.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase)).ToList();
        return $"全{paths.Count}個のうち{outside.Count}個[{string.Join(", ", outside)}]";
    }

    /// <returns>タスクバーが戻ったか。</returns>
    private static bool Start(int session)
    {
        Stage = "タスクバーが戻るのを確かめています";
        try
        {
            // Windows が自動で起動しなおしていれば、二重に起動しない（フォルダーの窓が開くだけになる）。
            Thread.Sleep(1000);
            if (Explorers(session).Count > 0)
            {
                ExecutionLogger.Info("Explorer: すでに動いているため起動しない");
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    UseShellExecute = false
                });
                ExecutionLogger.Info("Explorer: 起動しなおした");
            }
            return WaitTaskbarReady();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Explorer: 起動しなおせなかった", ex);
            return false;
        }
    }

    /// <summary>
    /// タスクバーができて応答するまで待つ（最長20秒）。立ち上げ中に結果のお知らせを出すと、
    /// しばらくOKを押せなかった（2026-12-17利用者報告）ため、それまでは「処理中」の表示を続ける。
    /// </summary>
    private static bool WaitTaskbarReady()
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 20000)
        {
            if (TaskbarResponds())
            {
                // タスクバーが出てすぐは、デスクトップやピンの読み込みが続くため少し待つ。
                // その後も応答していれば、安定したと見る。
                Thread.Sleep(1500);
                if (!TaskbarResponds())
                {
                    ExecutionLogger.Irregular("Explorer 戻ったタスクバーが、また応答しなくなった", "続けて応答する",
                        $"1.5秒後に応答なし ms={sw.ElapsedMilliseconds}", "最長20秒まで待ちなおす");
                    continue;
                }
                ExecutionLogger.Info($"Explorer: タスクバーの立ち上がりを確認 ms={sw.ElapsedMilliseconds}");
                return true;
            }
            Thread.Sleep(250);
        }
        ExecutionLogger.Irregular("Explorer タスクバーの立ち上がりを確認できない", "20秒以内に応答する",
            $"ms={sw.ElapsedMilliseconds}", "戻らなかったものとして呼び出し元へ返す");
        return false;
    }

    private static bool TaskbarResponds()
    {
        IntPtr tray = FindWindow("Shell_TrayWnd", null);
        return tray != IntPtr.Zero &&
               SendMessageTimeout(tray, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0x0002 /* SMTO_ABORTIFHUNG */, 1000, out _) != IntPtr.Zero;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    private static List<Process> Explorers(int session) =>
        Process.GetProcessesByName("explorer").Where(p =>
        {
            try { return p.SessionId == session && !p.HasExited; }
            catch { return false; }
        }).ToList();

    /// <summary>
    /// まだ処理が残っているエクスプローラー。終わりかけのものは HasExited では「終わった」と出るため、
    /// 残っている処理（スレッド）で見る。
    /// </summary>
    private static List<int> Remaining(int session) =>
        Process.GetProcessesByName("explorer").Where(p =>
        {
            try { return p.SessionId == session && p.Threads.Count > 0; }
            catch { return false; }
        }).Select(p => p.Id).ToList();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
