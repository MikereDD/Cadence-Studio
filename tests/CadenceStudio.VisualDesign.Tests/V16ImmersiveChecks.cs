using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

// V1.6 Immersive Listening: the Window Visualizer gains an artwork-first listening panel, theme-driven scene colours,
// preset typography, keyboard-revealed dock and clearer entry/exit. Source structure plus effective application
// resources on STA; no App startup, HWND, profile or playback.
internal static class V16ImmersiveChecks
{
    static readonly XNamespace W = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Pump() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    static XElement Named(XDocument doc, string name) =>
        doc.Descendants().Single(e => (string?)e.Attribute(X + "Name") == name);

    static string? A(XElement e, string attribute) => (string?)e.Attribute(attribute);

    // Fully transparent stops and pure white/black alpha highlights are theme-neutral; any other literal is a palette.
    static bool IsNeutralLiteral(string value)
    {
        var hex = value.TrimStart('#');
        if (hex.Length == 6) hex = "FF" + hex;
        if (hex.Length != 8) return false;
        var alpha = hex[..2];
        var rgb = hex[2..].ToUpperInvariant();
        return alpha == "00" || rgb == "FFFFFF" || rgb == "000000";
    }

    internal static void Run(Action<string, Action> check, string root)
    {
        var xamlPath = Path.Combine(root, "src/CadenceStudio.App/WindowVisualizerWindow.xaml");
        var window = XDocument.Load(xamlPath);
        check("V17 immersive: both metadata surfaces and transport follow the active context", () =>
        {
            foreach (var name in (ReadOnlySpan<string>)["ImmersiveListeningPanel", "ImmersiveDockTrack", "ImmersiveTransport"])
                Require(A(Named(window, name), "DataContext") == "{Binding ImmersiveSource}", name + " still uses the local player");
        });
        var code = File.ReadAllText(Path.Combine(root, "src/CadenceStudio.App/WindowVisualizerWindow.xaml.cs"));
        var main = File.ReadAllText(Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml"));

        check("V1.6 immersive: the listening artwork is uncropped (Uniform) on the shared card frame with no overlay", () =>
        {
            var frame = Named(window, "ImmersiveArtworkFrame");
            Require(A(frame, "CornerRadius") == "{StaticResource CadenceCardCornerRadius}", "frame radius " + A(frame, "CornerRadius"));
            Require(A(frame, "BorderBrush") == "{DynamicResource BorderSoftBrush}", "frame border " + A(frame, "BorderBrush"));
            Require(A(frame, "Background") == "{DynamicResource AlbumArtPlaceholderBrush}", "frame placeholder " + A(frame, "Background"));
            var brushes = frame.Descendants(W + "ImageBrush").ToList();
            Require(brushes.Count == 1 && (A(brushes[0], "ImageSource") ?? "").Contains("NowPlayingArtwork,"), "artwork brush missing");
            Require(A(brushes[0], "Stretch") == "Uniform", "artwork Stretch=" + A(brushes[0], "Stretch"));
            Require(!frame.Descendants(W + "TextBlock").Any(), "text overlay on the artwork");
            Require(!frame.DescendantsAndSelf().SelectMany(e => e.Attributes()).Any(x => x.Value.StartsWith('#')), "literal colour on the artwork frame");
        });

        check("V1.6 immersive: title > artist > album > position from typography presets, bold/semibold, trimmed", () =>
        {
            var expected = new[]
            {
                ("ImmersiveTitleText", "{Binding NowPlayingTitle}", "AppExpandedTrackTitleFontSize", "Bold", "TextPrimaryBrush"),
                ("ImmersiveArtistText", "{Binding NowPlayingArtist}", "AppPanelTitleFontSize", "SemiBold", "AccentBrush"),
                ("ImmersiveAlbumText", "{Binding NowPlayingAlbum}", "AppBodyFontSize", "SemiBold", "TextSecondaryBrush"),
            };
            var panel = Named(window, "ImmersiveListeningPanel");
            var order = panel.Elements(W + "TextBlock").Select(e => (string?)e.Attribute(X + "Name")).ToList();
            Require(order.SequenceEqual(new[] { "ImmersiveTitleText", "ImmersiveArtistText", "ImmersiveAlbumText", "ImmersivePositionText" }),
                "panel order " + string.Join(",", order));
            foreach (var (name, text, size, weight, brush) in expected)
            {
                var e = Named(window, name);
                Require(A(e, "Text") == text, $"{name} text {A(e, "Text")}");
                Require(A(e, "FontSize") == "{DynamicResource " + size + "}", $"{name} size {A(e, "FontSize")}");
                Require(A(e, "FontWeight") == weight, $"{name} weight {A(e, "FontWeight")}");
                Require(A(e, "Foreground") == "{DynamicResource " + brush + "}", $"{name} foreground {A(e, "Foreground")}");
                Require(A(e, "TextTrimming") == "CharacterEllipsis", $"{name} is not trimmed");
            }
            var position = Named(window, "ImmersivePositionText");
            Require(A(position, "FontSize") == "{DynamicResource AppCaptionFontSize}" && A(position, "FontWeight") == "SemiBold", "position typography");
            Require(position.Descendants(W + "Run").Any(r => (A(r, "Text") ?? "").Contains("PositionText"))
                    && position.Descendants(W + "Run").Any(r => (A(r, "Text") ?? "").Contains("DurationText")), "position/duration runs");
            // The compact title preset is selected for smaller windows; the title wraps to at most two lines.
            Require(code.Contains("\"AppCompactTrackTitleFontSize\"") && code.Contains("ImmersiveTitleText.MaxHeight"), "title sizing/line cap");
        });

        check("V1.6 immersive: the panel adds no focus stops or hit targets and is named for assistive technology", () =>
        {
            var panel = Named(window, "ImmersiveListeningPanel");
            Require(A(panel, "IsHitTestVisible") == "False", "panel is hit-testable");
            Require(A(panel, "AutomationProperties.Name") == "Now playing", "panel automation name");
            Require(!panel.Descendants().Any(e => e.Name == W + "Button" || e.Name == W + "Slider" || e.Name == W + "ComboBox"), "interactive control in the panel");
            Require(!window.Descendants().Any(e => (string?)e.Attribute(X + "Name") == "ImmersiveSceneSeam"), "seam overlay returned");
        });

        check("V1.6 immersive: artwork is sized from the window, bounded, and absent from compact windows and display mirrors", () =>
        {
            Require(Regex.IsMatch(code, @"VisualizerWindow_SizeChanged[^}]*UpdateImmersiveLayout\(\);[^}]*UpdateVisualizerSceneLayout\(\);", RegexOptions.Singleline),
                "SizeChanged does not lay out the panel before the scene");
            Require(code.Contains("UpdateImmersiveLayout();\n            UpdateVisualizerSceneLayout();") || code.Contains("UpdateImmersiveLayout();\r\n            UpdateVisualizerSceneLayout();"),
                "Loaded does not lay out the panel");
            Require(code.Contains("!_isDisplayMirror && width >= 860 && artwork >= ImmersiveMinArtwork"), "compact/mirror gate changed");
            Require(code.Contains("width * 0.36") && code.Contains("ImmersiveMaxArtwork") && code.Contains("ImmersiveTopReserve") && code.Contains("ImmersiveBottomReserve"),
                "artwork is not derived from the available area");
            // Metadata is measured at the artwork width so large presets shrink the artwork rather than clip text.
            Require(code.Contains("available - MeasureImmersiveMetadata(artwork)") && code.Contains("text.Measure(new Size("), "metadata is estimated, not measured");
            // The scene keeps clear of the transport dock and fades in from the left instead of meeting a seam.
            Require(code.Contains("Math.Max(1.0, ActualHeight - _sceneBottomInset)") && code.Contains("_sceneBottomInset = ImmersiveSceneDockClearance"), "scene floor can run under the dock");
            Require(code.Contains("VisualizerSceneViewbox.OpacityMask = new LinearGradientBrush(") && code.Contains("VisualizerSceneViewbox.OpacityMask = null;"), "scene fade mask");
            var frame = Named(window, "ImmersiveArtworkFrame");
            Require(A(frame, "MaxWidth") is null && A(frame, "MaxHeight") is null, "fixed artwork cap in XAML");
            Require(code.Contains("Math.Max(1.0, ActualWidth - _sceneInset)") && code.Contains("!_fullscreen && _sceneInset <= 0"),
                "the inset scene is not aspect-fitted beside the panel");
        });

        check("V1.6 immersive: scene and chrome carry no chromatic literal colours (theme and visualizer resources only)", () =>
        {
            var offenders = window.Descendants().SelectMany(e => e.Attributes())
                .Where(x => x.Value.StartsWith('#') && !IsNeutralLiteral(x.Value))
                .Select(x => $"{x.Parent!.Name.LocalName}.{x.Name.LocalName}={x.Value}").ToList();
            Require(offenders.Count == 0, "chromatic literals: " + string.Join(", ", offenders));
            Require(window.ToString().Contains("{DynamicResource DangerBrush}"), "close hover does not use the theme danger brush");
        });

        check("V1.6 immersive: dock artwork is uncropped and dock text follows the typography presets", () =>
        {
            Require(window.Descendants(W + "ImageBrush").All(b => A(b, "Stretch") == "Uniform"), "an artwork brush still crops");
            var dock = Named(window, "ControlsPanel");
            foreach (var binding in new[] { "{Binding NowPlayingTitle}", "{Binding NowPlayingArtist}", "{Binding WindowVisualizerQualityLabel}" })
            {
                var text = dock.Descendants(W + "TextBlock").Single(e => A(e, "Text") == binding);
                Require((A(text, "FontSize") ?? "").StartsWith("{DynamicResource App"), $"{binding} size {A(text, "FontSize")}");
            }
        });

        check("V1.6 entry/exit: Ctrl+Shift+V is advertised; Esc restores fullscreen first, then closes the windowed view", () =>
        {
            Require(main.Contains("immersive listening (Ctrl+Shift+V)") && main.Contains("InputGestureText=\"Ctrl+Shift+V\""), "entry shortcut not advertised");
            var fullscreen = code.IndexOf("e.Key == Key.Escape && _fullscreen", StringComparison.Ordinal);
            var close = code.IndexOf("else if (e.Key == Key.Escape)", StringComparison.Ordinal);
            Require(fullscreen > 0 && close > fullscreen, "Esc ordering");
            Require(Regex.IsMatch(code[close..], @"^else if \(e\.Key == Key\.Escape\)\s*\{[^}]*Close\(\);", RegexOptions.Singleline), "windowed Esc does not close");
            Require(!Regex.IsMatch(code[close..(close + 300)], "Toggle(Playback|Mute)|Stop|Pause"), "Esc touches playback");
            Require(window.ToString().Contains("Close visualizer (Esc)"), "close tooltip does not mention Esc");
        });

        check("V1.6 exit: closing immersive listening returns activation to the main window so it can be reopened", () =>
        {
            var mainCode = File.ReadAllText(Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml.cs"));
            var show = mainCode.IndexOf("private void ShowWindowVisualizer(bool activate)", StringComparison.Ordinal);
            Require(show > 0, "ShowWindowVisualizer missing");
            var body = mainCode[show..mainCode.IndexOf("_viewModel.NotifyWindowVisualizerOpened();", show, StringComparison.Ordinal)];
            Require(body.Contains("window.Closing += (_, _) => closedWhileActive = window.IsActive;"), "active state not captured on close");
            Require(Regex.IsMatch(body, @"if \(closedWhileActive && !_replacingWindowVisualizer && IsVisible && WindowState != WindowState\.Minimized &&\s*!Dispatcher\.HasShutdownStarted\)\s*Activate\(\);"),
                "main window is not re-activated after a user close (Ctrl+Shift+V would go to another application)");
            Require(!Regex.IsMatch(body, "Toggle(Playback|Mute)|Stop|Pause"), "close path touches playback");
            // The closed-state tooltip keeps advertising the shortcut after the first open/close cycle.
            Require(mainCode.Contains(": \"Window Visualizer — immersive listening (Ctrl+Shift+V)\";"), "closed tooltip drops the shortcut");
        });

        check("V1.6 accessible dock: keyboard focus reveals the auto-hidden dock and it stays while focused or hovered", () =>
        {
            Require(code.Contains("PreviewGotKeyboardFocus += (_, _) => ShowControls();"), "focus does not reveal the dock");
            Require(code.Contains("ControlsPanel.IsKeyboardFocusWithin || ControlsPanel.IsMouseOver"), "dock hides under focus/pointer");
            // Existing window keys are preserved: Space playback, Left/Right presets, F11 fullscreen, Ctrl+Shift+arrows monitors.
            foreach (var key in new[] { "e.Key == Key.Space", "e.Key is Key.Left or Key.PageUp", "e.Key is Key.Right or Key.PageDown", "e.Key == Key.F11", "CycleFullscreenMonitor" })
                Require(code.Contains(key), "window key handling lost: " + key);
        });

        check("V1.6 themes: every immersive resource resolves in each theme", () =>
        {
            var brushes = new[] { "AlbumArtPlaceholderBrush", "BorderSoftBrush", "WindowBrush", "TextPrimaryBrush", "TextSecondaryBrush", "TextMutedBrush", "AccentBrush", "DangerBrush" };
            var colors = new[] { "DangerColor", "VisualizerCoreColor", "VisualizerBand6Color" };
            var sizes = new[] { "AppExpandedTrackTitleFontSize", "AppCompactTrackTitleFontSize", "AppPanelTitleFontSize", "AppBodyFontSize", "AppCaptionFontSize", "AppSmallFontSize" };
            var errors = new List<string>();
            foreach (var theme in WpfDesignChecks.Themes)
            {
                ThemeManager.Apply(theme);
                Pump();
                errors.AddRange(brushes.Where(k => Application.Current.TryFindResource(k) is not Brush).Select(k => $"{theme}: {k}"));
                errors.AddRange(colors.Where(k => Application.Current.TryFindResource(k) is not Color).Select(k => $"{theme}: {k}"));
                errors.AddRange(sizes.Where(k => Application.Current.TryFindResource(k) is not double).Select(k => $"{theme}: {k}"));
            }
            ThemeManager.Apply(AppTheme.DarkMonochrome);
            Require(errors.Count == 0, string.Join("; ", errors));
        });
    }
}
