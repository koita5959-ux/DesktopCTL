namespace DesktopCTL;

/// <summary>
/// 開発システムログ（2026-12-28利用者の決定）。「管理者指定起動」で自動で始める。記録は人ごと。
/// 見るのは Claude だけなので、終了と削除は画面に出さない（2027-01-01利用者合意）。公開する版では、このファイルごと外す。
/// </summary>
public partial class MainForm
{
    /// <summary>記録していなければ、知らせて始める。始められなくても、管理者の操作は続けられる。</summary>
    private void StartSystemLogIfNeeded()
    {
        try
        {
            // 印が残っていても、大きさの上限などで止まっていれば、新しい記録を始める。
            if (SystemLog.Current(AccountRole.CurrentAccountName) != null && SystemLog.IsRunning()) return;
            SystemLog.Start();
        }
        catch (Exception ex)
        {
            ExecutionLogger.Error("SystemLog: 自動で始められなかった", ex);
            MessageBox.Show(this, $"開発・システムログを開始できませんでした。このまま操作は続けられます。\n{ex.Message}", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        MessageBox.Show(this, "開発・システムログを開始します。", Program.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
