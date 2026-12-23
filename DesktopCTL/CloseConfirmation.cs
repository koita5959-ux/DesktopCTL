using System.Windows.Automation;

namespace DesktopCTL;

/// <summary>
/// 窓の中に描かれた確認（保存の確認など）が出ているかを調べる（2026-12-23実機：ペイント）。
/// 今のペイントなどは、確認を別の窓ではなく自分の窓の中に描き、その間も窓は操作を受け付ける状態のままになる。
/// 窓が無効かどうかでは気づけず、閉じる指示を送りなおすと、出ている確認が取り消されて消える。
/// </summary>
internal static class CloseConfirmation
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    /// <summary>確認が出ていれば true。読み取れないとき・応答がないときは false。</summary>
    public static async Task<bool> IsShownAsync(IntPtr hWnd)
    {
        var find = Task.Run(() =>
        {
            try
            {
                var found = AutomationElement.FromHandle(hWnd).FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window),
                    new PropertyCondition(AutomationElement.IsWindowPatternAvailableProperty, true),
                    new PropertyCondition(WindowPattern.IsModalProperty, true),
                    new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
                if (found == null) return false;
                ExecutionLogger.Info($"CloseConfirmation: 窓の中の確認あり hwnd=0x{hWnd.ToInt64():X} name=\"{found.Current.Name}\"");
                return true;
            }
            catch (Exception ex)
            {
                ExecutionLogger.Warn($"CloseConfirmation: 読み取れない hwnd=0x{hWnd.ToInt64():X} {ex.Message}");
                return false;
            }
        });
        if (await Task.WhenAny(find, Task.Delay(Limit)) == find)
            return await find;
        ExecutionLogger.Warn($"CloseConfirmation: 応答なし hwnd=0x{hWnd.ToInt64():X}");
        return false;
    }
}
