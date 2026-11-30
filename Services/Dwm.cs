using System.Runtime.InteropServices;

namespace ResMonitor.Services;

public enum BackdropKind
{
    /// <summary>DWM system acrylic (Windows 11 22H2+), like native flyouts.</summary>
    Acrylic,

    /// <summary>Legacy acrylic blur via SetWindowCompositionAttribute; stays on while the window is inactive.</summary>
    Blur,

    /// <summary>No blur at all: the window background is truly see-through, the tint alone sets opacity.</summary>
    Clear,

    Mica,
    Solid
}

/// <summary>Native Windows 11 window chrome: dark mode, system backdrop, rounded corners, DWM shadow.</summary>
internal static class Dwm
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    private const int DWMWCP_ROUND = 2;
    private const int DWMWCP_ROUNDSMALL = 3;

    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_MAINWINDOW = 2;     // Mica
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic

    /// <summary>
    /// Clear / Blur need a layered window (WPF AllowsTransparency): with a native DWM frame the
    /// client area is never actually see-through. Layered windows have no DWM shadow/corners, so the
    /// UI draws its own. Switching between the two kinds requires recreating the window (restart).
    /// </summary>
    public static bool IsLayered(BackdropKind kind) => kind is BackdropKind.Clear or BackdropKind.Blur;

    public static string Name(BackdropKind kind) => kind.ToString().ToLowerInvariant();

    /// <summary>Layered window: only the optional accent blur behind it.</summary>
    public static void ApplyLayered(IntPtr hwnd, BackdropKind kind)
    {
        if (hwnd == IntPtr.Zero) return;
        SetAccent(hwnd, kind == BackdropKind.Blur ? AccentAcrylicBlur : AccentDisabled);
    }

    public static BackdropKind Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "blur" or "legacy" => BackdropKind.Blur,
        "clear" or "transparent" => BackdropKind.Clear,
        "mica" => BackdropKind.Mica,
        "solid" or "none" => BackdropKind.Solid,
        _ => BackdropKind.Acrylic
    };

    /// <summary>Returns true when a translucent backdrop is actually active (otherwise paint a solid background).</summary>
    public static bool Apply(IntPtr hwnd, BackdropKind kind)
    {
        if (hwnd == IntPtr.Zero) return false;

        SetInt(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, 1);
        SetInt(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
        SetInt(hwnd, DWMWA_BORDER_COLOR, 0x00403A36); // COLORREF 0x00BBGGRR, subtle neutral edge

        var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(hwnd, ref margins);

        SetAccent(hwnd, AccentDisabled);

        switch (kind)
        {
            case BackdropKind.Acrylic:
                return SetInt(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_TRANSIENTWINDOW);
            case BackdropKind.Mica:
                return SetInt(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_MAINWINDOW);
            default:
                SetInt(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_NONE);
                return false;
        }
    }

    public static void SetSmallCorners(IntPtr hwnd, bool small)
        => SetInt(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, small ? DWMWCP_ROUNDSMALL : DWMWCP_ROUND);

    private static bool SetInt(IntPtr hwnd, int attribute, int value)
    {
        try
        {
            return DwmSetWindowAttribute(hwnd, attribute, ref value, sizeof(int)) == 0;
        }
        catch
        {
            return false;
        }
    }

    private const int AccentDisabled = 0;
    private const int AccentAcrylicBlur = 4;   // ACCENT_ENABLE_ACRYLICBLURBEHIND

    private static bool SetAccent(IntPtr hwnd, int state)
    {
        const int WCA_ACCENT_POLICY = 19;

        var policy = new ACCENT_POLICY
        {
            AccentState = state,
            // AABBGGRR. The visible tint comes from the UI layer (backgroundOpacity).
            GradientColor = state == AccentAcrylicBlur ? 0x01141414u : 0u
        };

        var size = Marshal.SizeOf<ACCENT_POLICY>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WINDOWCOMPOSITIONATTRIBDATA { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
            return SetWindowCompositionAttribute(hwnd, ref data) != 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    // ---------------------------------------------------------------- window messages

    /// <summary>
    /// With the frame extended over the whole client area DWM paints the native caption buttons
    /// on top of our header (the second, non-clickable ✕). Dropping WS_SYSMENU and the min/max boxes
    /// removes them while keeping WS_CAPTION, which the system shadow and backdrop rely on.
    /// </summary>
    public static void RemoveCaptionButtons(IntPtr hwnd)
    {
        const int GWL_STYLE = -16;
        const long WS_SYSMENU = 0x00080000, WS_MINIMIZEBOX = 0x00020000, WS_MAXIMIZEBOX = 0x00010000;
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;

        var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
        style &= ~(WS_SYSMENU | WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
        SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
            SWP_NOSIZE | SWP_NOMOVE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public const int WM_GETMINMAXINFO = 0x0024;
    public const int WM_NCACTIVATE = 0x0086;

    /// <summary>Captioned windows have a ~136px minimum width; the auto-hide rail needs a few pixels.</summary>
    public static void RelaxMinSize(IntPtr lParam)
    {
        var info = Marshal.PtrToStructure<MINMAXINFO>(lParam);
        info.MinTrackSize = new POINT { X = 1, Y = 1 };
        Marshal.StructureToPtr(info, lParam, true);
    }

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    public static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    // ------------------------------------------------------------------------ interop

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int Left, Right, Top, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT Reserved;
        public POINT MaxSize;
        public POINT MaxPosition;
        public POINT MinTrackSize;
        public POINT MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACCENT_POLICY
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWCOMPOSITIONATTRIBDATA
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);
}
