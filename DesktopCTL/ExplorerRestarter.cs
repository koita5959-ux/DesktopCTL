using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DesktopCTL;

/// <summary>
/// 固定（と固定中の保存）のとき、起動アカウントのエクスプローラーを一度終わらせ、保存（ピン情報の削除と
/// 並びの指定）が済んでから起動しなおす（docs/回答_段階Aの報告へ_v1.md 2章）。
/// ・終わらせておくのは、サインインしたまま保存すると、エクスプローラーが古いピンを書き戻すため
/// ・起動しなおしで並びの指定がその場で当たり、管理者が固定したその場で仕上がりを確かめられる
/// 画面（利用者の権限で動く）から呼ぶ。管理者の権限で起動しなおすと管理者として動くエクスプローラーになるため。
/// </summary>
internal static class ExplorerRestarter
{
    private const uint WmExitExplorer = 0x5B4; // タスクバーの「エクスプローラーの終了」と同じ知らせ

    public static async Task<T> AroundAsync<T>(Func<Task<T>> save)
    {
        int session = Process.GetCurrentProcess().SessionId;
        await Task.Run(() => Exit(session));
        try
        {
            return await save();
        }
        finally
        {
            await Task.Run(() => Start(session));
        }
    }

    /// <summary>
    /// 解除のとき、権限の解放が済んでから起動しなおす。サインアウトやタスクバーの変更を止めていた設定を、
    /// エクスプローラーに読み直させるため。並びには触れない。待つ間も画面を使えるよう、終わらせるのは保存の後にする。
    /// </summary>
    public static Task RestartAsync()
    {
        int session = Process.GetCurrentProcess().SessionId;
        return Task.Run(() =>
        {
            Exit(session);
            Start(session);
        });
    }

    private static void Exit(int session)
    {
        try
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero)
                PostMessage(tray, WmExitExplorer, IntPtr.Zero, IntPtr.Zero);

            // 終わるのを待つ（終わるときにピン情報を書き出すので、書き出し終わってから消す）。
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 10000 && Explorers(session).Count > 0)
                Thread.Sleep(250);
            foreach (var p in Explorers(session))
            {
                // 残ったもの（フォルダーの窓の別プロセスなど）は止める。
                try { p.Kill(); p.WaitForExit(3000); }
                catch (Exception ex) { ExecutionLogger.Warn($"Explorer: 止められない pid={p.Id} error={ex.Message}"); }
            }
            ExecutionLogger.Info($"Explorer: 終わらせた session={session} tray={(tray != IntPtr.Zero)} ms={sw.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Explorer: 終わらせられなかった", ex);
        }
    }

    private static void Start(int session)
    {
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
            WaitTaskbarReady();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("Explorer: 起動しなおせなかった", ex);
        }
    }

    /// <summary>
    /// タスクバーができて応答するまで待つ（最長20秒）。立ち上げ中に結果のお知らせを出すと、
    /// しばらくOKを押せなかった（2026-12-17利用者報告）ため、それまでは「処理中」の表示を続ける。
    /// </summary>
    private static void WaitTaskbarReady()
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 20000)
        {
            IntPtr tray = FindWindow("Shell_TrayWnd", null);
            if (tray != IntPtr.Zero &&
                SendMessageTimeout(tray, 0 /* WM_NULL */, IntPtr.Zero, IntPtr.Zero, 0x0002 /* SMTO_ABORTIFHUNG */, 1000, out _) != IntPtr.Zero)
            {
                // タスクバーが出てすぐは、デスクトップやピンの読み込みが続くため少し待つ。
                Thread.Sleep(1500);
                ExecutionLogger.Info($"Explorer: タスクバーの立ち上がりを確認 ms={sw.ElapsedMilliseconds}");
                return;
            }
            Thread.Sleep(250);
        }
        ExecutionLogger.Warn($"Explorer: タスクバーの立ち上がりを確認できないまま進む ms={sw.ElapsedMilliseconds}");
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
