using System.Runtime.InteropServices;

namespace SqlPlanViz.Common;

/// <summary>
/// The window opens at 1480×920 and can't be made smaller than 960×600 (Sagaro app standard
/// §3), in logical pixels scaled by the window's DPI. Windows App SDK 1.6 has no minimum size
/// on OverlappedPresenter, so the minimum is enforced by answering WM_GETMINMAXINFO.
/// </summary>
internal static partial class WindowSizing
{
    public const int OpenWidth = 1480;
    public const int OpenHeight = 920;
    public const int MinWidth = 960;
    public const int MinHeight = 600;

    private const uint WmGetMinMaxInfo = 0x0024;

    // Kept alive for the life of the window: the native side holds only a function pointer.
    private static SubclassProc? _proc;

    public static double Scale(IntPtr hwnd)
    {
        uint dpi = GetDpiForWindow(hwnd);
        return dpi == 0 ? 1.0 : dpi / 96.0;
    }

    public static Windows.Graphics.SizeInt32 OpenSize(IntPtr hwnd)
    {
        double scale = Scale(hwnd);
        return new Windows.Graphics.SizeInt32((int)Math.Round(OpenWidth * scale), (int)Math.Round(OpenHeight * scale));
    }

    public static void EnforceMinimum(IntPtr hwnd)
    {
        _proc = OnMessage;
        SetWindowSubclass(hwnd, _proc, 1, IntPtr.Zero);
    }

    private static IntPtr OnMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data)
    {
        if (msg == WmGetMinMaxInfo)
        {
            double scale = Scale(hwnd);
            MinMaxInfo info = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            info.MinTrackSize.X = (int)Math.Round(MinWidth * scale);
            info.MinTrackSize.Y = (int)Math.Round(MinHeight * scale);
            Marshal.StructureToPtr(info, lParam, false);
        }

        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private delegate IntPtr SubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, UIntPtr id, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [DllImport("comctl32.dll")]
    private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassProc proc, uint id, IntPtr data);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
