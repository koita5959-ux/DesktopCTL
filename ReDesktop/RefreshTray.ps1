Add-Type @"
using System;
using System.Runtime.InteropServices;
public class TRX {
    [DllImport("user32.dll", SetLastError=true)]
    public static extern IntPtr FindWindowEx(IntPtr p, IntPtr a, string c, IntPtr w);
    [DllImport("user32.dll", SetLastError=true)]
    public static extern IntPtr FindWindow(string c, IntPtr w);
    [DllImport("user32.dll")]
    public static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int L, T, R, B; }
    static void Sweep(IntPtr t) {
        if (t == IntPtr.Zero) return;
        RECT r; GetClientRect(t, out r);
        for (int x = 0; x < r.R; x += 5)
            for (int y = 0; y < r.B; y += 5)
                SendMessage(t, 0x0200, IntPtr.Zero, (IntPtr)((y << 16) + x));
    }
    public static void Go() {
        IntPtr tray = FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", IntPtr.Zero);
        IntPtr nfy = FindWindowEx(tray, IntPtr.Zero, "TrayNotifyWnd", IntPtr.Zero);
        Sweep(FindWindowEx(nfy, IntPtr.Zero, "ToolbarWindow32", IntPtr.Zero));
        IntPtr pg = FindWindowEx(nfy, IntPtr.Zero, "SysPager", IntPtr.Zero);
        Sweep(FindWindowEx(pg, IntPtr.Zero, "ToolbarWindow32", IntPtr.Zero));
        IntPtr ov = FindWindow("NotifyIconOverflowWindow", IntPtr.Zero);
        if (ov != IntPtr.Zero) Sweep(FindWindowEx(ov, IntPtr.Zero, "ToolbarWindow32", IntPtr.Zero));
    }
}
"@
[TRX]::Go()
