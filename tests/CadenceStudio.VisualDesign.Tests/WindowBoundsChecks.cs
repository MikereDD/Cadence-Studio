using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Path = System.IO.Path;

// ---------- window bounds (c6, TD-14 and TD-15) ----------
// TD-14 (c4/c5b native i1 Z): a real resize drag to 1100x600 was accepted although MainWindow declares MinWidth 1260 and
// MinHeight 720. Cause (c6 probe, td15-probe-app vs -nohook): MainWindow's WM_GETMINMAXINFO hook marks the message
// handled, so WPF's own Window handler, which turns MinWidth/MinHeight into ptMinTrackSize, never runs (ptMinTrackSize
// stayed at the system 14x14).
// TD-15 (native i1 Z): maximised on DISPLAY3 the window was [-2560,-66,0,1554] against the work area [-2560,-66,0,1486].
// Cause (probe): the window manager treats ptMaxSize as primary-monitor relative; for DISPLAY3 (1600 high, primary 1440)
// it added the 160 px difference to the hook's 1552 (WM_WINDOWPOSCHANGING proposed 2560x1712) and the result was then
// clamped to ptMaxTrackSize (1620), giving the 68 px overhang. MainWindow now delegates to Support/WindowWorkArea:
// ptMinTrackSize from the DIP minimum at the window's DPI, limited to the work area, and a zoomed window's proposed
// position replaced by its monitor's work area in WM_WINDOWPOSCHANGING.
// This case checks the pure geometry on synthetic monitor arrangements and DPI scales (including the owner's three
// displays and the observed proposals), the marshalled structures, and the window wiring. Real window-manager behaviour
// is the c6 probe (product mode) and native acceptance.
internal static class WindowBoundsChecks
{
    internal const string TypeName = "CadenceStudio.App.Support.WindowWorkArea";
    const uint NoSize = 0x0001, NoMove = 0x0002, FrameChanged = 0x0020, NoCopyBits = 0x0100, NoOwnerZOrder = 0x0200;

    internal static void Run(string defaultRoot)
    {
        var failures = new List<string>();
        void Expect(bool ok, string message) { if (!ok) failures.Add(message); }
        var type = typeof(CadenceStudio.App.App).Assembly.GetType(TypeName);
        if (type is null)
        {
            failures.Add($"{TypeName} does not exist: the window hook leaves ptMinTrackSize at the system minimum (TD-14) and a maximised window on a monitor larger than the primary takes the window manager's primary-relative size (TD-15)");
        }
        else
        {
            Geometry(type, Expect);
            Interop(type, Expect);
        }
        Wiring(defaultRoot, Expect);
        if (failures.Count > 0)
            throw new InvalidOperationException($"{failures.Count} window-bounds violations; first: " + Environment.NewLine + string.Join(Environment.NewLine, failures.Take(12)));
    }

    static object Rect(Type type, int l, int t, int r, int b) => Activator.CreateInstance(type.GetNestedType("PixelRect")!, l, t, r, b)!;
    static int[] Ints(object value, params string[] names) => [.. names.Select(n => (int)value.GetType().GetProperty(n)!.GetValue(value)!)];
    static string S(int[] v) => "[" + string.Join(", ", v) + "]";

    static void Geometry(Type type, Action<bool, string> expect)
    {
        var limits = type.GetMethod("Limits", BindingFlags.Public | BindingFlags.Static);
        var correct = type.GetMethod("TryCorrectMaximized", BindingFlags.Public | BindingFlags.Static);
        expect(limits is not null, "WindowWorkArea.Limits(monitor, work, minWidth, minHeight, dpiScale) not found");
        expect(correct is not null, "WindowWorkArea.TryCorrectMaximized(zoomed, flags, proposed, work, out bounds, out flags) not found");
        if (limits is null || correct is null) return;

        // (monitor, work, min DIP, DPI scale) -> [maxPosX, maxPosY, maxW, maxH, minTrackW, minTrackH]
        var cases = new (string Name, int[] Mon, int[] Work, double MinW, double MinH, double Dpi, int[] Expected)[]
        {
            ("owner DISPLAY1 (primary), bottom taskbar", [0, 0, 2560, 1440], [0, 0, 2560, 1392], 1260, 720, 1.0, [0, 0, 2560, 1392, 1260, 720]),
            ("owner DISPLAY2, right of the primary", [2560, 0, 5120, 1440], [2560, 0, 5120, 1392], 1260, 720, 1.0, [0, 0, 2560, 1392, 1260, 720]),
            ("owner DISPLAY3, negative x, raised 66 px, 1600 high", [-2560, -66, 0, 1534], [-2560, -66, 0, 1486], 1260, 720, 1.0, [0, 0, 2560, 1552, 1260, 720]),
            ("left taskbar", [0, 0, 1920, 1080], [62, 0, 1920, 1080], 1260, 720, 1.0, [62, 0, 1858, 1080, 1260, 720]),
            ("top taskbar on a monitor above and left of the primary", [-1920, -1080, 0, 0], [-1920, -1032, 0, 0], 1260, 720, 1.0, [0, 48, 1920, 1032, 1260, 720]),
            ("right taskbar, vertical offset", [5120, 200, 7040, 1280], [5120, 200, 6978, 1280], 1260, 720, 1.0, [0, 0, 1858, 1080, 1260, 720]),
            ("125 % (minimum in DIP scales)", [0, 0, 2560, 1440], [0, 0, 2560, 1380], 1260, 720, 1.25, [0, 0, 2560, 1380, 1575, 900]),
            ("150 % 4K", [0, 0, 3840, 2160], [0, 0, 3840, 2088], 1260, 720, 1.5, [0, 0, 3840, 2088, 1890, 1080]),
            ("175 % 4K", [0, 0, 3840, 2160], [0, 0, 3840, 2076], 1260, 720, 1.75, [0, 0, 3840, 2076, 2205, 1260]),
            ("110 % (no rounding up of exact products)", [0, 0, 2560, 1440], [0, 0, 2560, 1392], 1260, 720, 1.1, [0, 0, 2560, 1392, 1386, 792]),
            ("fractional minimum rounds up", [0, 0, 2560, 1440], [0, 0, 2560, 1392], 1260.4, 720.2, 1.0, [0, 0, 2560, 1392, 1261, 721]),
            ("1366x768: minimum fits", [0, 0, 1366, 768], [0, 0, 1366, 728], 1260, 720, 1.0, [0, 0, 1366, 728, 1260, 720]),
            ("1280x720: height limited to the work area", [0, 0, 1280, 720], [0, 0, 1280, 680], 1260, 720, 1.0, [0, 0, 1280, 680, 1260, 680]),
            ("1920x1080 at 150 %: height limited to the work area", [0, 0, 1920, 1080], [0, 0, 1920, 1032], 1260, 720, 1.5, [0, 0, 1920, 1032, 1890, 1032]),
            ("1600x900 at 150 %: both limited to the work area", [-1600, 0, 0, 900], [-1600, 0, 0, 852], 1260, 720, 1.5, [0, 0, 1600, 852, 1600, 852]),
            ("no minimum declared", [0, 0, 1920, 1080], [0, 0, 1920, 1040], 0, 0, 1.0, [0, 0, 1920, 1040, 0, 0]),
            ("invalid minimum and DPI are neutral", [0, 0, 1920, 1080], [0, 0, 1920, 1040], double.NaN, -5, 0, [0, 0, 1920, 1040, 0, 0]),
            ("infinite minimum is limited to the work area", [0, 0, 1920, 1080], [0, 0, 1920, 1040], double.PositiveInfinity, 720, 1.0, [0, 0, 1920, 1040, 1920, 720]),
            ("non-finite DPI scale is neutral", [0, 0, 1920, 1080], [0, 0, 1920, 1040], 1260, 720, double.NaN, [0, 0, 1920, 1040, 1260, 720]),
        };
        foreach (var c in cases)
        {
            var result = limits.Invoke(null, [Rect(type, c.Mon[0], c.Mon[1], c.Mon[2], c.Mon[3]), Rect(type, c.Work[0], c.Work[1], c.Work[2], c.Work[3]), c.MinW, c.MinH, c.Dpi])!;
            var got = Ints(result, "MaxPositionX", "MaxPositionY", "MaxWidth", "MaxHeight", "MinTrackWidth", "MinTrackHeight");
            expect(got.SequenceEqual(c.Expected), $"Limits, {c.Name}: {S(got)}, expected {S(c.Expected)} [maxPos x,y, maxSize w,h, minTrack w,h]");
        }

        // Maximised bounds: whatever the window manager proposes for a zoomed window becomes the work area of its monitor.
        var d3 = new[] { -2560, -66, 0, 1486 };
        var corrections = new (string Name, bool Zoomed, uint Flags, int[] Proposed, int[] Work, bool Expected, int[] Bounds, uint OutFlags)[]
        {
            ("DISPLAY3 as observed (hook values + primary-relative adjustment)", true, FrameChanged | 0x8000, [-2560, -66, 0, 1646], d3, true, d3, FrameChanged | 0x8000),
            ("DISPLAY3 as observed without the hook", true, FrameChanged | 0x8000, [-2567, -73, 7, 1541], d3, true, d3, FrameChanged | 0x8000),
            ("already the work area: unchanged", true, FrameChanged, [-2560, -66, 0, 1486], d3, false, [-2560, -66, 0, 1486], FrameChanged),
            ("size change with SWP_NOMOVE: position applied too", true, NoMove | NoOwnerZOrder, [0, 0, 2574, 1454], [0, 0, 2560, 1392], true, [0, 0, 2560, 1392], NoOwnerZOrder),
            ("SWP_NOSIZE (move or z-order only): unchanged", true, NoSize | NoMove, [0, 0, 0, 0], [0, 0, 2560, 1392], false, [0, 0, 0, 0], NoSize | NoMove),
            ("not zoomed (normal resize, restore): unchanged", false, NoCopyBits, [100, 100, 1200, 700], [0, 0, 2560, 1392], false, [100, 100, 1200, 700], NoCopyBits),
            ("primary, overhanging by the frame", true, 0, [-7, -7, 2567, 1447], [0, 0, 2560, 1392], true, [0, 0, 2560, 1392], 0),
            ("top taskbar, monitor above the primary", true, 0, [-1920, -1080, 0, 0], [-1920, -1032, 0, 0], true, [-1920, -1032, 0, 0], 0),
        };
        foreach (var c in corrections)
        {
            object?[] args = [c.Zoomed, c.Flags, Rect(type, c.Proposed[0], c.Proposed[1], c.Proposed[2], c.Proposed[3]), Rect(type, c.Work[0], c.Work[1], c.Work[2], c.Work[3]), null, null];
            var changed = (bool)correct.Invoke(null, args)!;
            var bounds = Ints(args[4]!, "Left", "Top", "Right", "Bottom"); var flags = (uint)args[5]!;
            expect(changed == c.Expected, $"TryCorrectMaximized, {c.Name}: changed {changed}, expected {c.Expected}");
            expect(bounds.SequenceEqual(c.Bounds), $"TryCorrectMaximized, {c.Name}: bounds {S(bounds)}, expected {S(c.Bounds)}");
            expect(flags == c.OutFlags, $"TryCorrectMaximized, {c.Name}: flags 0x{flags:x}, expected 0x{c.OutFlags:x}");
        }
    }

    // The marshalled structures match the Win32 layouts, and the native entry points write the fields the geometry names
    // (run on this process's monitor with no window: MonitorFromWindow(NULL, nearest) is the primary, DPI 96 assumed).
    static void Interop(Type type, Action<bool, string> expect)
    {
        var mmi = type.GetNestedType("MinMaxInfo", BindingFlags.NonPublic); var pos = type.GetNestedType("WindowPos", BindingFlags.NonPublic);
        expect(mmi is not null && Marshal.SizeOf(mmi) == 40, $"MINMAXINFO marshals as {(mmi is null ? "missing" : Marshal.SizeOf(mmi))} bytes, expected 40");
        expect(pos is not null && Marshal.SizeOf(pos) == (IntPtr.Size == 8 ? 40 : 28), $"WINDOWPOS marshals as {(pos is null ? "missing" : Marshal.SizeOf(pos))} bytes");
        var apply = type.GetMethod("ApplyMinMaxInfo", BindingFlags.Public | BindingFlags.Static, [typeof(IntPtr), typeof(IntPtr), typeof(double), typeof(double)]);
        var applyPos = type.GetMethod("ApplyWindowPosChanging", BindingFlags.Public | BindingFlags.Static, [typeof(IntPtr), typeof(IntPtr)]);
        expect(apply is not null, "WindowWorkArea.ApplyMinMaxInfo(IntPtr, IntPtr, double, double) not found");
        expect(applyPos is not null, "WindowWorkArea.ApplyWindowPosChanging(IntPtr, IntPtr) not found");
        if (apply is null || applyPos is null) return;
        var buffer = Marshal.AllocHGlobal(64);
        try
        {
            int[] seed = [11, 12, 2574, 1454, -7, -7, 14, 14, 7700, 1620];
            for (var i = 0; i < 16; i++) Marshal.WriteInt32(buffer, i * 4, i < seed.Length ? seed[i] : 0x5A5A5A5A);
            apply.Invoke(null, [IntPtr.Zero, buffer, 1260d, 720d]);
            var v = Enumerable.Range(0, 16).Select(i => Marshal.ReadInt32(buffer, i * 4)).ToArray();
            expect(v[0] == 11 && v[1] == 12, $"ApplyMinMaxInfo changed ptReserved ({v[0]}, {v[1]})");
            expect(v[8] == 7700 && v[9] == 1620, $"ApplyMinMaxInfo changed ptMaxTrackSize ({v[8]}, {v[9]})");
            expect(v[6] is > 14 and <= 1260 && v[7] is > 14 and <= 720 && (v[6] == 1260 || v[6] == v[2]) && (v[7] == 720 || v[7] == v[3]),
                $"ApplyMinMaxInfo ptMinTrackSize ({v[6]}, {v[7]}) is not the 1260x720 minimum limited to the work area {v[2]}x{v[3]}");
            expect(v[2] > 0 && v[3] > 0 && v[4] >= 0 && v[5] >= 0, $"ApplyMinMaxInfo maximised size/position ({v[2]}, {v[3]}) at ({v[4]}, {v[5]}) not set from a work area");
            expect(v.Skip(10).All(x => x == 0x5A5A5A5A), "ApplyMinMaxInfo wrote past MINMAXINFO");
            // No declared minimum keeps the system's own minimum track size (caption and frame).
            for (var i = 0; i < 16; i++) Marshal.WriteInt32(buffer, i * 4, i < seed.Length ? seed[i] : 0x5A5A5A5A);
            apply.Invoke(null, [IntPtr.Zero, buffer, 0d, 0d]);
            expect(Marshal.ReadInt32(buffer, 24) == 14 && Marshal.ReadInt32(buffer, 28) == 14,
                $"ApplyMinMaxInfo without a minimum lowered the system minimum track size to ({Marshal.ReadInt32(buffer, 24)}, {Marshal.ReadInt32(buffer, 28)})");

            // A window that is not zoomed keeps its proposed position, even a size-changing one (flags 0).
            for (var i = 0; i < 16; i++) Marshal.WriteInt32(buffer, i * 4, 0x33);
            var flagsOffset = 2 * IntPtr.Size + 16; Marshal.WriteInt32(buffer, flagsOffset, 0);
            applyPos.Invoke(null, [IntPtr.Zero, buffer]);
            expect(Enumerable.Range(0, 16).All(i => Marshal.ReadInt32(buffer, i * 4) == (i * 4 == flagsOffset ? 0 : 0x33)), "ApplyWindowPosChanging changed the position of a window that is not zoomed");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    // MainWindow keeps one WM_GETMINMAXINFO handler (handled, with the declared DIP minimum) and passes WM_WINDOWPOSCHANGING
    // on unhandled after correction; the old handler and its interop are gone. Exact text: Behaviour (ApprovedCodeBehindEdits).
    static void Wiring(string defaultRoot, Action<bool, string> expect)
    {
        var code = File.ReadAllText(Path.Combine(defaultRoot, "src/CadenceStudio.App/MainWindow.xaml.cs")).Replace("\r\n", "\n");
        expect(code.Contains("            WindowWorkArea.ApplyMinMaxInfo(windowHandle, lParam, MinWidth, MinHeight);\n            handled = true;\n", StringComparison.Ordinal),
            "MainWindow does not apply WindowWorkArea.ApplyMinMaxInfo with MinWidth/MinHeight in its handled WM_GETMINMAXINFO branch");
        var start = code.IndexOf("        if (message == WmWindowPosChanging)\n        {\n", StringComparison.Ordinal);
        var end = start < 0 ? -1 : code.IndexOf("\n        }\n", start, StringComparison.Ordinal);
        expect(start >= 0 && end > start && code[start..end].Contains("WindowWorkArea.ApplyWindowPosChanging(windowHandle, lParam);", StringComparison.Ordinal)
            && !code[start..end].Contains("handled =", StringComparison.Ordinal),
            "MainWindow does not pass WM_WINDOWPOSCHANGING through WindowWorkArea.ApplyWindowPosChanging unhandled");
        expect(code.Contains("    private const int WmWindowPosChanging = 0x0046;\n", StringComparison.Ordinal), "WM_WINDOWPOSCHANGING constant missing");
        expect(!code.Contains("ApplyMonitorWorkArea", StringComparison.Ordinal), "the replaced ApplyMonitorWorkArea handler is still present");
    }
}
