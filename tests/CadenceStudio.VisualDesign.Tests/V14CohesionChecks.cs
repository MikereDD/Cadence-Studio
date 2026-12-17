using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

// V1.4 visual cohesion: the application shell, playback dock and Playlists/Queue surfaces adopt the Settings 2.0
// resources. Effective application resources on STA; no App startup, HWND, profile or playback.
internal static class V14CohesionChecks
{
    static readonly XNamespace W = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Pump() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    static string? DynamicKey(object? value) => value is DynamicResourceExtension d ? d.ResourceKey as string : null;

    static ControlTemplate TemplateOf(Style style)
    {
        for (var s = style; s is not null; s = s.BasedOn)
            if (s.Setters.OfType<Setter>().LastOrDefault(x => x.Property == Control.TemplateProperty)?.Value is ControlTemplate t)
                return t;
        throw new InvalidOperationException("style has no template");
    }

    static object? SetterValue(Style style, DependencyProperty property)
    {
        for (var s = style; s is not null; s = s.BasedOn)
            if (s.Setters.OfType<Setter>().LastOrDefault(x => x.Property == property) is { } setter)
                return setter.Value;
        return null;
    }

    // (state, target, property) -> value for plain triggers and multi-triggers ("A=x&B=y").
    static List<(string State, string? Target, string Property, object? Value)> Triggers(ControlTemplate template)
    {
        var list = new List<(string, string?, string, object?)>();
        foreach (var trigger in template.Triggers)
        {
            string state;
            IEnumerable<Setter> setters;
            if (trigger is Trigger t) { state = $"{t.Property.Name}={t.Value}"; setters = t.Setters.OfType<Setter>(); }
            else if (trigger is MultiTrigger m) { state = string.Join("&", m.Conditions.Select(c => $"{c.Property.Name}={c.Value}")); setters = m.Setters.OfType<Setter>(); }
            else continue;
            foreach (var s in setters) list.Add((state, s.TargetName, s.Property.Name, s.Value));
        }
        return list;
    }

    static Border Host(FrameworkElement el)
    {
        var host = new Border { Padding = new Thickness(6), Child = el, UseLayoutRounding = true, SnapsToDevicePixels = true };
        host.SetResourceReference(Border.BackgroundProperty, "WindowBrush");
        host.SetResourceReference(TextElement.FontFamilyProperty, "AppBodyFontFamily");
        host.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
        return host;
    }

    static byte[] Render(FrameworkElement e, out int width, out int height)
    {
        e.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        e.Arrange(new Rect(e.DesiredSize));
        e.UpdateLayout();
        Pump();
        width = Math.Max(1, (int)Math.Ceiling(e.ActualWidth));
        height = Math.Max(1, (int)Math.Ceiling(e.ActualHeight));
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(e);
        var pixels = new byte[width * height * 4];
        rtb.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    static int CountColour(byte[] bgra, Color c)
    {
        var n = 0;
        for (var i = 0; i + 3 < bgra.Length; i += 4)
            if (bgra[i] == c.B && bgra[i + 1] == c.G && bgra[i + 2] == c.R) n++;
        return n;
    }

    static Color Solid(string key) =>
        Application.Current.FindResource(key) is SolidColorBrush b ? b.Color : throw new InvalidOperationException(key + " is not solid");

    internal static void Run(Action<string, Action> check, string root)
    {
        var app = Application.Current;
        var main = XDocument.Load(Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml"));
        var mainText = File.ReadAllText(Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml"));

        check("V1.4 shell: the five sidebar sections use the shared navigation style; the legacy NavToggleButtonStyle is unused", () =>
        {
            var nav = main.Descendants(W + "ToggleButton").Where(e => (string?)e.Attribute("Command") == "{Binding NavigateCommand}").ToList();
            var parameters = nav.Select(e => (string?)e.Attribute("CommandParameter")).OrderBy(x => x).ToList();
            Require(parameters.SequenceEqual(new[] { "Amazon Music", "Library", "Playlists", "Queue", "Settings" }), "navigation set: " + string.Join(",", parameters));
            var off = nav.Where(e => (string?)e.Attribute("Style") != "{StaticResource CadenceNavigationToggleStyle}").Select(e => (string?)e.Attribute("CommandParameter")).ToList();
            Require(off.Count == 0, "not adopted: " + string.Join(",", off));
            Require(!mainText.Contains("NavToggleButtonStyle"), "NavToggleButtonStyle still referenced");
        });

        check("V1.4 shell: navigation selection (soft accent fill + rail) and keyboard focus (accent border) are distinct states", () =>
        {
            var style = (Style)app.FindResource("CadenceNavigationToggleStyle");
            var t = Triggers(TemplateOf(style));
            Require(t.Any(x => x.State == "IsChecked=True" && x.Target == "Shell" && x.Property == "Background" && DynamicKey(x.Value) == "AccentSoftBrush"), "checked fill is not AccentSoftBrush");
            Require(t.Any(x => x.State == "IsChecked=True" && x.Target == "SelectionRail" && x.Property == "Visibility" && Equals(x.Value, Visibility.Visible)), "checked rail missing");
            Require(t.Any(x => x.State == "IsKeyboardFocused=True" && x.Target == "Shell" && x.Property == "BorderBrush" && DynamicKey(x.Value) == "AccentBrush"), "focus border missing");
            Require(!t.Any(x => x.State == "IsChecked=True" && x.Property == "BorderBrush"), "selection must not draw the focus border");
            Require(SetterValue(style, FrameworkElement.FocusVisualStyleProperty) is null, "native dashed focus visual must be suppressed (template draws focus)");
            Require(DynamicKey(SetterValue(style, Control.FontSizeProperty)) == "AppNavigationFontSize", "navigation text must follow the text-size preset");
            Require(Equals(SetterValue(style, Control.FontWeightProperty), FontWeights.SemiBold), "navigation weight must be SemiBold");
        });

        check("V1.4 shell: rendered navigation selection follows every theme's accent (live switch)", () =>
        {
            var errors = new List<string>();
            foreach (var theme in WpfDesignChecks.Themes)
            {
                ThemeManager.Apply(theme);
                Pump();
                var accent = Solid("AccentBrush");
                int Rail(bool isChecked)
                {
                    var button = new ToggleButton { Content = "Library", IsChecked = isChecked, Width = 220, Style = (Style)app.FindResource("CadenceNavigationToggleStyle") };
                    return CountColour(Render(Host(button), out _, out _), accent);
                }
                int on = Rail(true), off = Rail(false);
                if (on < 40 || off != 0) errors.Add($"{theme} accent pixels checked={on} unchecked={off}");
            }
            ThemeManager.Apply(AppTheme.DarkMonochrome);
            TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
            Pump();
            Require(errors.Count == 0, string.Join("; ", errors));
        });

        check("V1.4 dock: Previous/Stop/Next use the quiet dock transport style; popup/visualizer transport is unchanged", () =>
        {
            var dock = main.Descendants(W + "Button").Where(e => (string?)e.Attribute("Style") == "{StaticResource CadenceDockTransportButtonStyle}")
                           .Select(e => (string?)e.Attribute("AutomationProperties.Name")).OrderBy(x => x).ToList();
            Require(dock.SequenceEqual(new[] { "Next", "Previous", "Stop" }), "dock transport: " + string.Join(",", dock));
            var quiet = (Style)app.FindResource("CadenceDockTransportButtonStyle");
            var shared = (Style)app.FindResource("TransportButtonStyle");
            Require(ReferenceEquals(quiet.BasedOn, shared), "dock style must be BasedOn TransportButtonStyle (same reactions)");
            Require(SetterValue(quiet, Control.BackgroundProperty) is SolidColorBrush { Color.A: 0 }, "dock transport must have no resting fill");
            Require(SetterValue(quiet, Control.BorderBrushProperty) is SolidColorBrush { Color.A: 0 }, "dock transport must have no resting outline");
            Require(SetterValue(shared, Control.BackgroundProperty) is not SolidColorBrush { Color.A: 0 }, "shared TransportButtonStyle must keep its surface");
            foreach (var key in new[] { "ReactiveRepeatModeButtonStyle", "ReactiveShuffleModeToggleStyle" })
            {
                var s = (Style)app.FindResource(key);
                var tr = s.Triggers.OfType<Trigger>().SelectMany(t => t.Setters.OfType<Setter>()).Concat(
                         s.Triggers.OfType<DataTrigger>().SelectMany(t => t.Setters.OfType<Setter>())).ToList();
                Require(tr.Any(x => x.Property == Control.BorderBrushProperty && DynamicKey(x.Value) == "AccentBrush")
                        || Triggers(TemplateOf(s)).Any(x => x.Property == "BorderBrush" && DynamicKey(x.Value) == "AccentBrush"),
                    key + ": active mode must still show the accent border");
            }
        });

        check("V1.4 dock: seek/volume slider is flat and shows a focus ring only when deliberately focused", () =>
        {
            var style = (Style)app.FindResource("PlayerSliderStyle");
            var template = TemplateOf(style);
            var t = Triggers(template);
            Require(t.Any(x => x.State == "IsKeyboardFocused=True" && x.Target == "FocusRing" && x.Property == "Visibility" && Equals(x.Value, Visibility.Visible)), "slider focus ring trigger missing");
            var slider = new Slider { Style = style, Width = 240, Minimum = 0, Maximum = 100, Value = 40 };
            var host = Host(slider);
            Render(host, out _, out _);
            var effects = new List<string>();
            void Walk(DependencyObject d)
            {
                if (d is UIElement { Effect: DropShadowEffect }) effects.Add(d.GetType().Name);
                for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i));
            }
            Walk(slider);
            Require(effects.Count == 0, "drop shadows remain: " + string.Join(",", effects));
            Require(template.FindName("FocusRing", slider) is Border { Visibility: Visibility.Collapsed }, "focus ring must be hidden when not keyboard focused");
        });

        check("V1.4 Playlists/Queue: actions adopt the shared Cadence action hierarchy; search fields adopt the Library search family", () =>
        {
            string? StyleOf(string label) => main.Descendants(W + "Button").FirstOrDefault(e => (string?)e.Attribute("Content") == label)?.Attribute("Style")?.Value;
            var expect = new Dictionary<string, string>
            {
                ["Rename"] = "CadenceSecondaryButtonStyle", ["Export"] = "CadenceSecondaryButtonStyle", ["Load queue"] = "CadenceSecondaryButtonStyle",
                ["Play"] = "CadencePrimaryButtonStyle", ["Add current queue"] = "CadenceSecondaryButtonStyle",
                ["Import M3U"] = "CadenceSecondaryButtonStyle", ["Save playlist"] = "CadenceSecondaryButtonStyle", ["Export queue"] = "CadenceSecondaryButtonStyle",
                ["Fetch artwork"] = "CadenceSecondaryButtonStyle",
            };
            var errors = expect.Where(kv => StyleOf(kv.Key) != "{StaticResource " + kv.Value + "}").Select(kv => $"{kv.Key}={StyleOf(kv.Key)}").ToList();
            foreach (var name in new[] { "PlaylistSearchTextBox", "QueueSearchTextBox" })
            {
                var box = main.Descendants(W + "TextBox").Single(e => (string?)e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == name);
                var field = box.Ancestors(W + "Border").First();
                if ((string?)field.Attribute("Style") != "{StaticResource CadenceSearchFieldStyle}") errors.Add(name + " field=" + (string?)field.Attribute("Style"));
            }
            Require(errors.Count == 0, string.Join("; ", errors));
        });

        check("V1.4 Playlists/Queue: list rows follow the Library row language (active vs inactive selection, distinct focus)", () =>
        {
            var t = Triggers(TemplateOf((Style)app.FindResource("DarkListBoxItemStyle")));
            Require(t.Any(x => x.State == "IsSelected=True&IsSelectionActive=True" && x.Target == "Shell" && x.Property == "Background" && DynamicKey(x.Value) == "AccentSoftBrush"), "active selection fill");
            Require(t.Any(x => x.State == "IsSelected=True&IsSelectionActive=False" && x.Target == "Rail" && x.Property == "Background" && DynamicKey(x.Value) == "TextMutedBrush"), "inactive selection rail");
            Require(t.Any(x => x.State == "IsKeyboardFocused=True" && x.Target == "Shell" && x.Property == "BorderBrush" && DynamicKey(x.Value) == "AccentBrush"), "focus border");
            Require(!t.Any(x => x.State.StartsWith("IsSelected") && x.Property == "BorderBrush"), "selection must not draw the focus border");
        });

        check("V1.4 cards: page header, Playlists detail and Queue cards use the soft card border without drop shadows", () =>
        {
            Require(DynamicKey(SetterValue((Style)app.FindResource("SecondaryHeroCardStyle"), Border.BorderBrushProperty)) == "BorderSoftBrush", "SecondaryHeroCardStyle border");
            var header = main.Descendants(W + "Border").FirstOrDefault(e => (string?)e.Attribute("Margin") == "2,0,2,18" && (string?)e.Attribute("Padding") == "18,13");
            Require(header is not null, "page header card not found");
            Require((string?)header!.Attribute("CornerRadius") == "{StaticResource CadenceCardCornerRadius}" && (string?)header.Attribute("BorderBrush") == "{DynamicResource BorderSoftBrush}", "page header card tokens");
            Require(!header.Elements(W + "Border.Effect").Any(), "page header shadow remains");
        });
    }
}
