using System.Runtime.InteropServices;

namespace DesktopCTL
{
    internal static class WindowHelper
    {
        private const int BoundsTolerance = 12;

        /// <summary>
        /// バックグラウンドプロセスからの単純なSetForegroundWindowはWindowsの制約で
        /// 失敗し得るため、失敗時はAttachThreadInputで入力スレッドを一時的に結合してから
        /// 再試行する。
        /// </summary>
        public static bool TryActivateWindowForInput(IntPtr hWnd)
        {
            if (NativeMethods.GetForegroundWindow() == hWnd)
                return true;

            if (NativeMethods.SetForegroundWindow(hWnd) &&
                NativeMethods.GetForegroundWindow() == hWnd)
                return true;

            IntPtr foregroundWindow = NativeMethods.GetForegroundWindow();
            uint foregroundThread = foregroundWindow == IntPtr.Zero
                ? 0
                : NativeMethods.GetWindowThreadProcessId(foregroundWindow, out _);
            uint currentThread = NativeMethods.GetCurrentThreadId();
            bool attached = foregroundThread != 0 && foregroundThread != currentThread &&
                            NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
            try
            {
                NativeMethods.SetForegroundWindow(hWnd);
                return NativeMethods.GetForegroundWindow() == hWnd;
            }
            finally
            {
                if (attached)
                    NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        /// <summary>
        /// シャドウを除いた実際の描画領域を取得
        /// </summary>
        public static NativeMethods.RECT GetExtendedFrameBounds(IntPtr hWnd)
        {
            NativeMethods.DwmGetWindowAttribute(
                hWnd,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out NativeMethods.RECT rect,
                Marshal.SizeOf<NativeMethods.RECT>());
            return rect;
        }

        public static bool TryGetExtendedFrameBounds(IntPtr hWnd, out Rectangle bounds)
        {
            int hr = NativeMethods.DwmGetWindowAttribute(
                hWnd,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out NativeMethods.RECT rect,
                Marshal.SizeOf<NativeMethods.RECT>());

            if (hr == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top)
            {
                bounds = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
                return true;
            }

            bounds = Rectangle.Empty;
            return false;
        }

        /// <summary>
        /// 今の画面で、窓が自分より手前にある表示中の窓に完全に覆われているか。
        /// 常時最前面の帯（タスクバー等）、見えない窓、最小化・隠し状態の窓は数えない。
        /// </summary>
        public static bool IsFullyCoveredByWindowsAbove(IntPtr hWnd)
        {
            if (!TryGetExtendedFrameBounds(hWnd, out Rectangle target))
                return false;

            var coverers = new List<Rectangle>();
            for (IntPtr above = NativeMethods.GetWindow(hWnd, NativeMethods.GW_HWNDPREV);
                 above != IntPtr.Zero;
                 above = NativeMethods.GetWindow(above, NativeMethods.GW_HWNDPREV))
            {
                if (!NativeMethods.IsWindowVisible(above) || NativeMethods.IsIconic(above) || IsCloaked(above))
                    continue;
                long exStyle = NativeMethods.GetWindowLongPtr(above, NativeMethods.GWL_EXSTYLE).ToInt64();
                if ((exStyle & NativeMethods.WS_EX_TOPMOST) != 0)
                    continue;
                if (TryGetExtendedFrameBounds(above, out Rectangle bounds))
                    coverers.Add(bounds);
            }
            return ScreenCapturer.IsRectFullyCovered(target, coverers);
        }

        public static bool IsCloaked(IntPtr hWnd)
        {
            int cloaked;
            int hr = NativeMethods.DwmGetWindowAttribute(
                hWnd,
                NativeMethods.DWMWA_CLOAKED,
                out cloaked,
                Marshal.SizeOf<int>());

            return hr == 0 && cloaked != 0;
        }

        /// <summary>
        /// タスクバーに表示され得る通常のトップレベルウィンドウかどうかを判定する。
        /// アプリを問わない一般規則: 拡張スタイルにWS_EX_APPWINDOWがあれば対象、
        /// WS_EX_TOOLWINDOWがあれば対象外（Windows自体のタスクバー表示規則と同じ）。
        /// アプリ内部のポップアップ・コンボボックス・ツールチップ等の付随ウィンドウが、
        /// 一時的に可視になった瞬間を状況抽出で拾ってしまうことを防ぐための一般判定であり、
        /// 特定アプリ向けの例外ではない。
        /// </summary>
        public static bool IsTaskbarEligibleWindow(IntPtr hWnd)
        {
            long exStyle = NativeMethods.GetWindowLongPtr(hWnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            if ((exStyle & NativeMethods.WS_EX_APPWINDOW) != 0)
                return true;
            return (exStyle & NativeMethods.WS_EX_TOOLWINDOW) == 0;
        }

        /// <summary>
        /// GetWindowRect と ExtendedFrameBounds の差分からシャドウ幅を算出
        /// </summary>
        public static (int left, int right, int top, int bottom) GetShadowMargins(IntPtr hWnd)
        {
            NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT windowRect);
            var frameRect = GetExtendedFrameBounds(hWnd);

            int left = frameRect.Left - windowRect.Left;
            int right = windowRect.Right - frameRect.Right;
            int top = frameRect.Top - windowRect.Top;
            int bottom = windowRect.Bottom - frameRect.Bottom;

            return (left, right, top, bottom);
        }

        /// <summary>
        /// シャドウ分を補正したRECTを返す
        /// </summary>
        public static Rectangle AdjustBoundsForShadow(IntPtr hWnd, Rectangle bounds)
        {
            var shadow = GetShadowMargins(hWnd);

            return new Rectangle(
                bounds.X - shadow.left,
                bounds.Y - shadow.top,
                bounds.Width + shadow.left + shadow.right,
                bounds.Height + shadow.top + shadow.bottom);
        }

        /// <summary>
        /// シャドウ補正込みで配置し、必要なら最終状態も適用する
        /// </summary>
        public static bool ApplyWindowPlacement(IntPtr hWnd, Rectangle bounds, string windowState)
        {
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
            {
                ExecutionLogger.Warn($"ApplyWindowPlacement skipped: invalid window handle={hWnd}");
                return false;
            }

            bool maximizeTarget = string.Equals(windowState, "Maximized", StringComparison.OrdinalIgnoreCase);
            bool minimizeTarget = string.Equals(windowState, "Minimized", StringComparison.OrdinalIgnoreCase);
            var adjustedBounds = maximizeTarget
                ? bounds
                : AdjustBoundsForShadow(hWnd, bounds);
            var placement = new NativeMethods.WINDOWPLACEMENT
            {
                length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
                showCmd = NativeMethods.SW_SHOWNORMAL,
                rcNormalPosition = new NativeMethods.RECT
                {
                    Left = adjustedBounds.Left,
                    Top = adjustedBounds.Top,
                    Right = adjustedBounds.Right,
                    Bottom = adjustedBounds.Bottom
                }
            };

            NativeMethods.GetWindowPlacement(hWnd, ref placement);
            placement.length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>();
            placement.flags = 0;
            placement.showCmd = NativeMethods.SW_SHOWNORMAL;
            placement.rcNormalPosition = new NativeMethods.RECT
            {
                Left = adjustedBounds.Left,
                Top = adjustedBounds.Top,
                Right = adjustedBounds.Right,
                Bottom = adjustedBounds.Bottom
            };

            bool placementResult = NativeMethods.SetWindowPlacement(hWnd, ref placement);
            bool showResult = minimizeTarget || maximizeTarget
                ? true
                : NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_SHOWNORMAL);
            bool posResult = maximizeTarget
                ? true
                : NativeMethods.SetWindowPos(
                    hWnd,
                    IntPtr.Zero,
                    adjustedBounds.X,
                    adjustedBounds.Y,
                    adjustedBounds.Width,
                    adjustedBounds.Height,
                    NativeMethods.SWP_NOZORDER |
                    NativeMethods.SWP_NOOWNERZORDER |
                    NativeMethods.SWP_NOACTIVATE |
                    NativeMethods.SWP_ASYNCWINDOWPOS |
                    (minimizeTarget ? 0u : NativeMethods.SWP_SHOWWINDOW));

            ApplyWindowState(hWnd, windowState);
            ExecutionLogger.Info(
                $"ApplyWindowPlacement hwnd=0x{hWnd.ToInt64():X} target={bounds} adjusted={adjustedBounds} state={windowState} " +
                $"setPlacement={placementResult} show={showResult} setPos={posResult}");
            return true;
        }

        public static Rectangle GetStableWindowBounds(IntPtr hWnd)
        {
            var placement = new NativeMethods.WINDOWPLACEMENT
            {
                length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>()
            };

            if (NativeMethods.GetWindowPlacement(hWnd, ref placement) &&
                placement.showCmd == NativeMethods.SW_SHOWMINIMIZED)
            {
                var rect = placement.rcNormalPosition;
                return Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            }

            if (TryGetExtendedFrameBounds(hWnd, out Rectangle frameBounds))
                return frameBounds;

            NativeMethods.GetWindowRect(hWnd, out NativeMethods.RECT windowRect);
            return Rectangle.FromLTRB(windowRect.Left, windowRect.Top, windowRect.Right, windowRect.Bottom);
        }

        public static bool IsPlacementClose(IntPtr hWnd, Rectangle targetBounds, int tolerance = BoundsTolerance)
        {
            if (hWnd == IntPtr.Zero || !NativeMethods.IsWindow(hWnd))
                return false;

            var current = GetStableWindowBounds(hWnd);
            return Math.Abs(current.X - targetBounds.X) <= tolerance &&
                   Math.Abs(current.Y - targetBounds.Y) <= tolerance &&
                   Math.Abs(current.Width - targetBounds.Width) <= tolerance &&
                   Math.Abs(current.Height - targetBounds.Height) <= tolerance;
        }

        /// <summary>
        /// ウィンドウの表示状態を文字列で返す
        /// </summary>
        public static string GetWindowState(IntPtr hWnd)
        {
            var placement = new NativeMethods.WINDOWPLACEMENT();
            placement.length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>();
            NativeMethods.GetWindowPlacement(hWnd, ref placement);

            return placement.showCmd switch
            {
                1 => "Normal",
                2 => "Minimized",
                3 => "Maximized",
                _ => "Normal"
            };
        }

        public static void ApplyWindowState(IntPtr hWnd, string windowState)
        {
            bool result;
            switch (windowState)
            {
                case "Maximized":
                    result = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_MAXIMIZE);
                    break;
                case "Minimized":
                    result = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_MINIMIZE);
                    break;
                default:
                    result = NativeMethods.ShowWindowAsync(hWnd, NativeMethods.SW_RESTORE);
                    break;
            }

            ExecutionLogger.Info(
                $"ApplyWindowState hwnd=0x{hWnd.ToInt64():X} state={windowState} result={result}");
        }
    }

    internal static class NativeMethods
    {
        // ウィンドウの位置・サイズを設定
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);

        // ウィンドウの位置・サイズ・Z順序を設定
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        // ウィンドウの表示状態を変更
        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        // DWM拡張フレーム境界の取得（シャドウ補正用）
        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

        [DllImport("dwmapi.dll")]
        public static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

        // ウィンドウの配置情報を取得
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT lpwndpl);

        // ウィンドウの配置情報を設定
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPlacement(IntPtr hWnd, [In] ref WINDOWPLACEMENT lpwndpl);

        // ウィンドウの矩形を取得
        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        // EnumWindows用
        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        public static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        // 定数
        public static readonly IntPtr HWND_TOP = IntPtr.Zero;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_ASYNCWINDOWPOS = 0x4000;
        public const uint SWP_NOOWNERZORDER = 0x0200;
        public const uint SWP_SHOWWINDOW = 0x0040;
        public const int SW_SHOWNORMAL = 1;
        public const int SW_SHOWMINIMIZED = 2;
        public const int SW_RESTORE = 9;
        public const int SW_SHOW = 5;
        public const int SW_MAXIMIZE = 3;
        public const int SW_MINIMIZE = 6;
        public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        public const int DWMWA_CLOAKED = 14;

        [DllImport("user32.dll")]
        public static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // 相手の窓へ何も送らずに、応答不能状態かどうかだけを読み取る。
        [DllImport("user32.dll")]
        public static extern bool IsHungAppWindow(IntPtr hWnd);

        public const uint GW_OWNER = 4;
        public const uint GW_HWNDPREV = 3;
        public const uint WM_CLOSE = 0x0010;
        public const int GWL_EXSTYLE = -20;
        public const long WS_EX_TOOLWINDOW = 0x00000080;
        public const long WS_EX_APPWINDOW = 0x00040000;
        public const long WS_EX_TOPMOST = 0x00000008;

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        // 構造体
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPLACEMENT
        {
            public int length;
            public int flags;
            public int showCmd;
            public System.Drawing.Point ptMinPosition;
            public System.Drawing.Point ptMaxPosition;
            public RECT rcNormalPosition;
        }
    }
}
