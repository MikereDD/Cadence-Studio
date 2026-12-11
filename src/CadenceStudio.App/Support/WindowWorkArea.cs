using System.Runtime.InteropServices;

namespace CadenceStudio.App.Support;

/// <summary>
/// Window-manager geometry for the borderless main window (<c>WindowStyle.None</c> with <c>WindowChrome</c>), whose
/// <c>WM_GETMINMAXINFO</c> handler replaces WPF's own (TD-14, TD-15).
/// <list type="bullet">
/// <item>Minimum track size: the window's DIP minimum at the window's DPI, limited to the monitor's work area so the
/// window still fits a smaller work area. WPF converts MinWidth/MinHeight in its own handler, which no longer runs.</item>
/// <item>Maximised size and position: the monitor's work area (taskbar excluded), relative to the monitor.</item>
/// <item>Maximised bounds: the window manager reads <c>ptMaxSize</c> as primary-monitor relative and adds the size
/// difference of a monitor larger than the primary, then clamps to <c>ptMaxTrackSize</c> (observed: 1552 + 160, clamped to
/// 1620, on a 1600-high secondary monitor with a 1440-high primary). The position proposed for a zoomed window in
/// <c>WM_WINDOWPOSCHANGING</c> is therefore replaced with the work area of the monitor it is on.</item>
/// </list>
/// All values are physical pixels in the window's coordinate space; <see cref="Limits"/> and
/// <see cref="TryCorrectMaximized"/> are pure.
/// </summary>
public static class WindowWorkArea
{
    private const uint MonitorDefaultToNearest = 0x00000002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const double DefaultDpi = 96d;

    /// <summary>A rectangle in physical pixels (right and bottom exclusive).</summary>
    public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;

        public int Height => Bottom - Top;
    }

    /// <summary><c>MINMAXINFO</c> values: maximised position (relative to the monitor) and size; minimum track size.</summary>
    public readonly record struct MinMaxLimits(
        int MaxPositionX, int MaxPositionY, int MaxWidth, int MaxHeight, int MinTrackWidth, int MinTrackHeight);

    /// <summary>Limits for a window on a monitor with bounds <paramref name="monitor"/> and work area <paramref name="work"/>.</summary>
    /// <param name="minWidth">Minimum width in DIPs (non-finite or negative: none, infinite: the work area).</param>
    /// <param name="minHeight">Minimum height in DIPs.</param>
    /// <param name="dpiScale">Physical pixels per DIP for the window (non-finite or not positive: 1).</param>
    public static MinMaxLimits Limits(PixelRect monitor, PixelRect work, double minWidth, double minHeight, double dpiScale)
    {
        var scale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1d;
        return new MinMaxLimits(
            work.Left - monitor.Left,
            work.Top - monitor.Top,
            work.Width,
            work.Height,
            MinimumPixels(minWidth, scale, work.Width),
            MinimumPixels(minHeight, scale, work.Height));
    }

    /// <summary>
    /// For a zoomed window, replaces the proposed position with the work area of its monitor (clearing SWP_NOMOVE so the
    /// position applies). Returns false, with the proposal unchanged, when the window is not zoomed, the size is not
    /// changing (SWP_NOSIZE) or the proposal already equals the work area.
    /// </summary>
    public static bool TryCorrectMaximized(bool zoomed, uint flags, PixelRect proposed, PixelRect work, out PixelRect bounds, out uint correctedFlags)
    {
        bounds = proposed;
        correctedFlags = flags;
        if (!zoomed || (flags & SwpNoSize) != 0 || proposed == work)
        {
            return false;
        }

        bounds = work;
        correctedFlags = flags & ~SwpNoMove;
        return true;
    }

    /// <summary>Applies <see cref="Limits"/> to the <c>MINMAXINFO</c> at <paramref name="minMaxInfoPointer"/>.</summary>
    /// <param name="windowHandle">The window; its nearest monitor and DPI are used.</param>
    /// <param name="minMaxInfoPointer"><c>WM_GETMINMAXINFO</c>'s lParam.</param>
    /// <param name="minWidth">The window's MinWidth in DIPs.</param>
    /// <param name="minHeight">The window's MinHeight in DIPs.</param>
    public static void ApplyMinMaxInfo(IntPtr windowHandle, IntPtr minMaxInfoPointer, double minWidth, double minHeight)
    {
        if (minMaxInfoPointer == IntPtr.Zero || !TryGetMonitor(MonitorFromWindow(windowHandle, MonitorDefaultToNearest), out var monitor, out var work))
        {
            return;
        }

        var dpi = GetDpiForWindow(windowHandle);
        var limits = Limits(monitor, work, minWidth, minHeight, dpi > 0 ? dpi / DefaultDpi : 1d);
        var info = Marshal.PtrToStructure<MinMaxInfo>(minMaxInfoPointer);
        info.MaxPosition = new Point(limits.MaxPositionX, limits.MaxPositionY);
        info.MaxSize = new Point(limits.MaxWidth, limits.MaxHeight);
        // Never below the system's own minimum (caption and frame).
        info.MinTrackSize = new Point(Math.Max(info.MinTrackSize.X, limits.MinTrackWidth), Math.Max(info.MinTrackSize.Y, limits.MinTrackHeight));
        Marshal.StructureToPtr(info, minMaxInfoPointer, false);
    }

    /// <summary>Applies <see cref="TryCorrectMaximized"/> to the <c>WINDOWPOS</c> at <paramref name="windowPosPointer"/>.</summary>
    /// <param name="windowHandle">The window.</param>
    /// <param name="windowPosPointer"><c>WM_WINDOWPOSCHANGING</c>'s lParam.</param>
    public static void ApplyWindowPosChanging(IntPtr windowHandle, IntPtr windowPosPointer)
    {
        if (windowPosPointer == IntPtr.Zero || !IsZoomed(windowHandle))
        {
            return;
        }

        var position = Marshal.PtrToStructure<WindowPos>(windowPosPointer);
        if ((position.Flags & SwpNoSize) != 0)
        {
            return;
        }

        var left = position.X;
        var top = position.Y;
        if ((position.Flags & SwpNoMove) != 0 && GetWindowRect(windowHandle, out var current))
        {
            left = current.Left;
            top = current.Top;
        }

        var proposed = new Rectangle { Left = left, Top = top, Right = left + position.Width, Bottom = top + position.Height };
        if (!TryGetMonitor(MonitorFromRect(ref proposed, MonitorDefaultToNearest), out _, out var work) ||
            !TryCorrectMaximized(true, position.Flags, ToPixelRect(proposed), work, out var bounds, out var flags))
        {
            return;
        }

        position.X = bounds.Left;
        position.Y = bounds.Top;
        position.Width = bounds.Width;
        position.Height = bounds.Height;
        position.Flags = flags;
        Marshal.StructureToPtr(position, windowPosPointer, false);
    }

    private static int MinimumPixels(double dips, double scale, int available)
    {
        if (double.IsNaN(dips) || dips <= 0)
        {
            return 0;
        }

        // Round to a micro-pixel first so an exact product such as 1260 x 1.1 is not pushed up by floating-point error.
        var pixels = Math.Ceiling(Math.Round(dips * scale, 6));
        return (int)Math.Min(pixels, Math.Max(available, 0));
    }

    private static bool TryGetMonitor(IntPtr monitorHandle, out PixelRect monitor, out PixelRect work)
    {
        monitor = default;
        work = default;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitorHandle == IntPtr.Zero || !GetMonitorInfo(monitorHandle, ref info))
        {
            return false;
        }

        monitor = ToPixelRect(info.MonitorArea);
        work = ToPixelRect(info.WorkArea);
        return true;
    }

    private static PixelRect ToPixelRect(Rectangle rectangle) => new(rectangle.Left, rectangle.Top, rectangle.Right, rectangle.Bottom);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitorHandle, ref MonitorInfo monitorInfo);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr windowHandle, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(ref Rectangle rectangle, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(IntPtr windowHandle);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr windowHandle, out Rectangle rectangle);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;

        public Point(int x, int y)
        {
            X = x;
            Y = y;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public Point Reserved;
        public Point MaxSize;
        public Point MaxPosition;
        public Point MinTrackSize;
        public Point MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPos
    {
        public IntPtr Window;
        public IntPtr InsertAfter;
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rectangle
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rectangle MonitorArea;
        public Rectangle WorkArea;
        public uint Flags;
    }
}
