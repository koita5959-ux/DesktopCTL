using System.Text.Json;

namespace DesktopCTL
{
    /// <summary>
    /// UI Automationでのタブ探索を、強制終了できる子プロセスとして実行するためのワーカー。
    /// 相手アプリの応答が悪いと呼び出し自体が長時間戻らないことがあり（2026-09-15実機確認：
    /// Acrobat 10.0で数分以上）、同一プロセス内のスレッドでは時間切れにしても安全に中断できない。
    /// プロセスごとKillできる形にすることで、時間切れ後も裏に残り続ける問題を解消する。
    /// Acrobat固有の対応ではなく、TabConsolidatorが行う探索全般に適用する共通の仕組み。
    /// </summary>
    internal static class TabProbeWorker
    {
        internal const string Argument = "--tab-probe";
        internal const string ModeNames = "names";
        internal const string ModeInspect = "inspect";
        internal const string ModeDiscover = "discover";
        internal const string ModeUrl = "url";
        internal const string ModeChromeProfile = "chrome-profile";
        internal const string ModeWindowInteraction = "window-interaction";
        internal const string ModePhotosPath = "photos-path";
        internal const string ModeVsCodeActiveTabPath = "vscode-active-tab-path";
        internal const string ModeTabTitles = "tab-titles";

        internal static void Run(string[] args)
        {
            try
            {
                // args: [0]=exe [1]=--tab-probe [2]=mode [3]=hwnd [4]=processName [5..]=モード別の追加引数
                string mode = args[2];
                long hwndValue = long.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
                var hWnd = new IntPtr(hwndValue);
                string processName = args[4];

                string output = mode switch
                {
                    ModeNames => JsonSerializer.Serialize(TabConsolidator.ProbeNames(hWnd, processName)),
                    ModeTabTitles => JsonSerializer.Serialize(TabConsolidator.ProbeTitlePerTab(hWnd, processName)),
                    ModeInspect => JsonSerializer.Serialize(
                        TabConsolidator.ProbeInspect(hWnd, processName, args.Skip(5).ToList())),
                    ModeDiscover => JsonSerializer.Serialize(TabConsolidator.ProbeDiscover(hWnd, processName)),
                    ModeUrl => JsonSerializer.Serialize(BrowserUrlCapturer.ProbeUrl(hWnd, processName)),
                    ModeChromeProfile => JsonSerializer.Serialize(
                        ChromeProfileDetector.ProbeProfileDirectory(hWnd, processName)),
                    ModeWindowInteraction => JsonSerializer.Serialize(
                        ProfileExecutor.ProbeWindowInteractionState(hWnd)),
                    ModePhotosPath => JsonSerializer.Serialize(
                        PhotosFileInfoCapturer.ProbeDocumentPath(
                            hWnd,
                            new IntPtr(long.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture)),
                            processName)),
                    ModeVsCodeActiveTabPath => JsonSerializer.Serialize(
                        VisualStudioCodeActiveTabCapturer.ProbeActiveFilePath(hWnd, processName)),
                    _ => string.Empty
                };
                Console.Out.Write(output);
            }
            catch
            {
                // 失敗時は空出力のまま終了する。呼び出し元（親プロセス）は
                // 出力なし・失敗扱いとして処理する。
            }
        }
    }
}
