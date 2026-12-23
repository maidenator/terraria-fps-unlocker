using System.Diagnostics;
using System.Runtime.InteropServices;

namespace unlockfps_terraria.Utility;

internal static class Native
{
    public const int GWL_STYLE = -16;
    public const int GWL_EXSTYLE = -20;

    public const uint WS_CAPTION = 0x00C00000;
    public const uint WS_THICKFRAME = 0x00040000;
    public const uint WS_MINIMIZEBOX = 0x00020000;
    public const uint WS_MAXIMIZEBOX = 0x00010000;
    public const uint WS_SYSMENU = 0x00080000;
    public const uint WS_POPUP = 0x80000000;

    private const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_FRAMECHANGED = 0x0020;
    public const uint SWP_SHOWWINDOW = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int X,
        int Y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    public static ProcessPriorityClass MapPriority(int index) => index switch
    {
        0 => ProcessPriorityClass.RealTime,
        1 => ProcessPriorityClass.High,
        2 => ProcessPriorityClass.AboveNormal,
        3 => ProcessPriorityClass.Normal,
        4 => ProcessPriorityClass.BelowNormal,
        5 => ProcessPriorityClass.Idle,
        _ => ProcessPriorityClass.Normal
    };

    public static void ApplyWindowStyle(IntPtr hwnd, bool popupBorderless, bool customRes, int width, int height, int monitorNum)
    {
        if (hwnd == IntPtr.Zero) return;

        Screen[] screens = Screen.AllScreens;
        Screen targetScreen = (monitorNum >= 1 && monitorNum <= screens.Length)
            ? screens[monitorNum - 1]
            : Screen.PrimaryScreen ?? screens[0];

        if (popupBorderless)
        {
            uint style = unchecked((uint)GetWindowLong(hwnd, GWL_STYLE));
            style &= ~(WS_CAPTION | WS_THICKFRAME | WS_MINIMIZEBOX | WS_MAXIMIZEBOX | WS_SYSMENU);
            style |= WS_POPUP;
            SetWindowLong(hwnd, GWL_STYLE, unchecked((int)style));
        }

        int targetW = customRes ? width : targetScreen.Bounds.Width;
        int targetH = customRes ? height : targetScreen.Bounds.Height;
        int targetX = targetScreen.Bounds.X + Math.Max(0, (targetScreen.Bounds.Width - targetW) / 2);
        int targetY = targetScreen.Bounds.Y + Math.Max(0, (targetScreen.Bounds.Height - targetH) / 2);

        if (popupBorderless || customRes)
        {
            // Terraria owns the client size. Resizing the decorated outer window would shrink it.
            uint flags = SWP_NOZORDER | SWP_SHOWWINDOW | (popupBorderless ? SWP_FRAMECHANGED : SWP_NOSIZE);
            SetWindowPos(hwnd, IntPtr.Zero, targetX, targetY, targetW, targetH, flags);
        }
    }
}
