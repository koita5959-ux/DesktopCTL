using System.Diagnostics;

namespace Resume;

/// <summary>
/// 「PC終了」「PC再起動」メニューの実行順序を担う。
/// OSのSessionEnding通知に依存せず、ReDesktop自身が保存完了を確認してから
/// 次回起動先を固定し、OSの終了操作を行う。
/// bcdedit操作は管理者権限が必要なため、「PC終了」「PC再起動」の初めに許可を得た
/// 補助役（AdminHelper）に任せる（アプリ本体は非昇格の常駐プロセスのまま）。
/// </summary>
public static class BootController
{
    public enum BootAction
    {
        Shutdown,
        Restart
    }

    /// <summary>
    /// 保存完了後に呼び出す。次回起動先固定→休止状態/高速スタートアップ無効化→
    /// OS終了操作、の順で実行する。
    /// 固定は「PC終了」「PC再起動」の初めに管理者の許可を得た補助役で行い、ここで改めて
    /// 許可を求めない（許可の確認を1回にまとめる。2026-10-06利用者合意）。
    /// 許可がなかった場合や固定の失敗は、ログに記録した上で通常のshutdown/restartへ進む。
    /// </summary>
    internal static void Execute(BootAction action, bool fixNextBoot, AdminHelper? adminHelper,
        IReadOnlyCollection<string>? closedProcessNames = null)
    {
        _closedProcessNames = closedProcessNames;
        ExecutionLogger.Info(
            $"=== BootController.Execute開始: action={action} fixNextBoot={fixNextBoot} adminHelper={adminHelper != null} ===");

        // 設定「PC終了・PC再起動の後も同じOSで起動する」がオフなら、次回起動先を固定しない。
        // 高速スタートアップの影響はRunShutdownの完全終了指定で避ける。
        if (!fixNextBoot)
        {
            ExecutionLogger.Info("BootController: 次回起動先固定 設定オフのため実行しない");
        }
        else if (adminHelper == null)
        {
            ExecutionLogger.Warn("BootController: 次回起動先固定 管理者の許可がないため実行しない");
        }
        else
        {
            // マルチブートかどうかを事前に判定せず、常に固定を試みる（非昇格の列挙の失敗を
            // 単一ブートと誤判定し、ブート選択画面が出た不具合があったため。2026-08-19実機）。
            var fixedOk = adminHelper.FixNextBoot();
            ExecutionLogger.Info($"BootController: 次回起動先固定 結果={(fixedOk ? "成功" : "失敗（通常終了へフォールバック）")}");
        }

        RunShutdown(action);
        ExecutionLogger.Info("=== BootController.Execute完了 ===");
    }

    // 閉じたアプリのプロセス名（終了直前の残存確認ログ用）
    private static IReadOnlyCollection<string>? _closedProcessNames;

    /// <summary>
    /// OS終了を指示する直前に、閉じたアプリと同じ名前のプロセスが残っているかを記録する。
    /// 判定や動きには使わない（2026-10-05、再起動後にLibreOfficeの回復画面が出た件の切り分け用）。
    /// </summary>
    private static void LogRemainingProcesses()
    {
        if (_closedProcessNames == null || _closedProcessNames.Count == 0)
            return;

        foreach (var name in _closedProcessNames)
        {
            try
            {
                var processes = Process.GetProcessesByName(name);
                ExecutionLogger.Info(
                    $"BootController: 終了直前の残存プロセス name={name} count={processes.Length} " +
                    $"pids=[{string.Join(", ", processes.Select(p => p.Id))}]");
                foreach (var p in processes)
                    p.Dispose();
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"BootController: 終了直前の残存プロセス確認に失敗 name={name} {ex.Message}");
            }
        }
    }

    private static void RunShutdown(BootAction action)
    {
        // 終了は /full で高速スタートアップ（休止状態を使う終了）を避ける。これを使うと
        // 次回起動が「再起動後」と判定されず、復元予約が無効になるおそれがある。
        // /full は管理者権限不要で、/r（再起動）は元から完全な起動になる。
        string args = action == BootAction.Restart ? "/r /t 0" : "/s /full /t 0";
        LogRemainingProcesses();
        ExecutionLogger.Info($"BootController: shutdown {args} 実行");

        var psi = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        Process.Start(psi);
    }
}
