using System.Diagnostics;

namespace Resume;

/// <summary>
/// 「PC終了」「PC再起動」メニューの実行順序を担う。
/// OSのSessionEnding通知に依存せず、ReDesktop自身が保存完了を確認してから
/// 次回起動先を固定し、OSの終了操作を行う。
/// bcdedit操作は管理者権限が必要なため、この処理単位のみ実行時昇格する
/// （アプリ本体は非昇格の常駐プロセスのまま）。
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
    /// bcdedit操作の失敗（昇格拒否・コマンドエラーいずれも含む）は、
    /// ログに記録した上で通常のshutdown/restartへ黙ってフォールバックする。
    /// </summary>
    public static void Execute(BootAction action, bool fixNextBoot, IReadOnlyCollection<string>? closedProcessNames = null)
    {
        _closedProcessNames = closedProcessNames;
        ExecutionLogger.Info($"=== BootController.Execute開始: action={action} fixNextBoot={fixNextBoot} ===");

        // 設定「PC終了・PC再起動の後も同じOSで起動する」がオフなら、管理者の確認を出さず
        // 次回起動先を固定しない。高速スタートアップの影響はRunShutdownの完全終了指定で避ける。
        if (!fixNextBoot)
        {
            ExecutionLogger.Info("BootController: 次回起動先固定 設定オフのため実行しない");
            RunShutdown(action);
            ExecutionLogger.Info("=== BootController.Execute完了 ===");
            return;
        }

        // 非昇格の bcdedit /enum はアクセス拒否等でExitCode!=0になることがあり、
        // その結果を「単一ブート」と誤判定すると次回起動先の固定自体が
        // スキップされ、ブートマネージャーの選択待ちになってしまう
        // （2026-08-19実機で確認）。列挙の成否にかかわらず常に固定を試み、
        // 固定コマンド自体の失敗（環境が本当に単一ブートの場合を含む）は
        // TryFixNextBootEntryElevated側で黙ってフォールバックする。
        var fixedOk = TryFixNextBootEntryElevated();
        ExecutionLogger.Info($"BootController: 次回起動先固定 結果={(fixedOk ? "成功" : "失敗（通常終了へフォールバック）")}");

        RunShutdown(action);
        ExecutionLogger.Info("=== BootController.Execute完了 ===");
    }

    /// <summary>
    /// bcdedit /bootsequence を昇格実行し、休止状態/高速スタートアップも同じ昇格プロセス内で無効化する。
    /// UAC昇格プロンプトの表示・承諾はユーザー操作として必須。
    /// それ以降のコマンド自体の失敗は、確認を挟まず失敗として扱う。
    /// </summary>
    private static bool TryFixNextBootEntryElevated()
    {
        try
        {
            // {current} は「現在起動中のエントリ」を指すbcdeditの予約識別子。
            // GUIDを別途取得しなくても、これで確実に「今起動しているOS」を次回起動先に固定できる。
            const string script =
                "bcdedit /bootsequence {current} & " +
                "powercfg /hibernate off & " +
                "powercfg /h off";

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"{script}\"",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
            {
                ExecutionLogger.Warn("BootController: 昇格プロセス起動に失敗");
                return false;
            }

            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                ExecutionLogger.Warn($"BootController: 昇格コマンド異常終了 ExitCode={proc.ExitCode}");
                return false;
            }

            return true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            // UACプロンプトのキャンセル（ERROR_CANCELLED=1223）もここに来る。
            ExecutionLogger.Warn($"BootController: 昇格が拒否またはエラー {ex.Message}");
            return false;
        }
        catch (Exception ex)
        {
            ExecutionLogger.Warn($"BootController: 次回起動先固定で予期しない例外 {ex.Message}");
            return false;
        }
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
