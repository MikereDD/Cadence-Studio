using System.IO;
using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

// V1.4a WPF design gates. They run against the real App.xaml dictionaries in a generic test Application
// (no Cadence startup, profile, playback or update side effects) and read *effective* resources the way
// WPF resolves them. Nothing is shown: element trees are hosted in Windows that never get an HWND.
internal static class WpfDesignChecks
{
    internal static readonly AppTheme[] Themes = Enum.GetValues<AppTheme>();
    internal static readonly TextScale[] Scales = Enum.GetValues<TextScale>();
    internal static readonly TypographyProfile[] Profiles = Enum.GetValues<TypographyProfile>();

    // 27 palette colours ThemeManager writes as <Name>Color + <Name>Brush.
    internal static readonly string[] PaletteTokens =
    {
        "Window", "Sidebar", "Surface", "SurfaceRaised", "SurfaceHover", "Border", "BorderSoft", "TextPrimary",
        "TextSecondary", "TextMuted", "Accent", "AccentText", "Danger", "Success", "ControlFill", "ControlThumb",
        "ControlActive", "AccentSoft", "VisualizerBand0", "VisualizerBand1", "VisualizerBand2", "VisualizerBand3",
        "VisualizerBand4", "VisualizerBand5", "VisualizerBand6", "VisualizerCore", "VisualizerAtmosphere"
    };

    // Intentional CadenceUniversal solid overrides and the palette colour each must carry (ThemeManager.Apply).
    internal static readonly (string Key, string Palette)[] UniversalSolids =
    {
        ("WindowDepthBrush", "Window"), ("PremiumCardBrush", "SurfaceRaised"), ("PremiumCardHoverBrush", "SurfaceHover"),
        ("PremiumButtonBrush", "SurfaceRaised"), ("PremiumButtonHoverBrush", "SurfaceHover"), ("PremiumButtonPressedBrush", "Surface"),
        ("PremiumAccentButtonBrush", "Accent"), ("PremiumAccentButtonHoverBrush", "Accent"), ("PremiumMenuBrush", "SurfaceRaised"),
        ("PremiumSelectionBrush", "AccentSoft"), ("CadenceOnAccentBrush", "Window")
    };

    internal static readonly (object Key, string Name, string Palette)[] SystemBrushes =
    {
        (SystemColors.ControlBrushKey, "Control", "Surface"), (SystemColors.ControlLightBrushKey, "ControlLight", "SurfaceRaised"),
        (SystemColors.ControlDarkBrushKey, "ControlDark", "Window"), (SystemColors.WindowBrushKey, "Window", "Window"),
        (SystemColors.HighlightBrushKey, "Highlight", "AccentSoft"), (SystemColors.HighlightTextBrushKey, "HighlightText", "TextPrimary"),
        (SystemColors.InactiveSelectionHighlightBrushKey, "InactiveSelectionHighlight", "SurfaceHover"),
        (SystemColors.InactiveSelectionHighlightTextBrushKey, "InactiveSelectionHighlightText", "TextPrimary")
    };

    internal static readonly string[] ScaleTokens =
    {
        "Small", "Caption", "Body", "Control", "Navigation", "PanelTitle", "PageTitle", "CompactTrackTitle",
        "ExpandedTrackTitle", "QueueTitle", "Lyrics", "LyricsLineHeight", "DialogHero"
    };

    static string ScaleKey(string token) => token == "LyricsLineHeight" ? "AppLyricsLineHeight" : $"App{token}FontSize";

    // ---------- expected values, read from the managers' own tables (reflection: test-only) ----------

    internal static Color Expected(AppTheme theme, string token)
    {
        var palettes = (IDictionary)typeof(ThemeManager).GetField("Palettes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var palette = palettes[theme]!;
        return (Color)palette.GetType().GetProperty(token)!.GetValue(palette)!;
    }

    internal static double ExpectedSize(TextScale scale, string token)
    {
        var scales = (IDictionary)typeof(TypographyManager).GetField("Scales", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var palette = scales[scale]!;
        return (double)palette.GetType().GetProperty(token)!.GetValue(palette)!;
    }

    internal static string ExpectedFamily(TypographyProfile profile, string role)
    {
        var profiles = (IDictionary)typeof(TypographyManager).GetField("Profiles", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var palette = profiles[profile]!;
        return (string)palette.GetType().GetProperty(role + "Family")!.GetValue(palette)!;
    }

    // ---------- harness ----------

    internal static string SourceRoot([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    internal static void Run(Action<string, Action> check, string[] args)
    {
        Exception? setupError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var application = CreateApplication();
                if (args.Length >= 2 && args[0] == "--dump-effective-resources")
                {
                    File.WriteAllText(args[1], JsonSerializer.Serialize(DumpEffective(), new JsonSerializerOptions { WriteIndented = true }));
                    Console.WriteLine($"effective resources written to {args[1]}");
                    return;
                }
                RunChecks(check);
                application.Shutdown();
            }
            catch (Exception exception) { setupError = exception; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (setupError is not null) check("WPF design harness setup", () => throw setupError);
    }

    static Application CreateApplication()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var appXaml = XDocument.Load(Path.Combine(SourceRoot(), "src/CadenceStudio.App/App.xaml"));
        foreach (var d in appXaml.Descendants(wpf + "ResourceDictionary").Where(e => e.Attribute("Source") is not null))
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/CadenceStudio;component/" + d.Attribute("Source")!.Value)
            });
        application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
        application.Resources["LibraryRowWidthConverter"] = new CadenceStudio.App.Converters.LibraryRowWidthConverter();
        application.Resources["AlbumArtConverter"] = new CadenceStudio.App.Converters.ByteArrayToImageSourceConverter();
        application.Resources["VisualizerStageHeightConverter"] = new CadenceStudio.App.Converters.VisualizerStageHeightConverter();
        return application;
    }

    internal static ResourceDictionary SettingsDictionary() =>
        new() { Source = new Uri("pack://application:,,,/CadenceStudio;component/Themes/SettingsControls.xaml") };

    static void Pump() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    static void Restore()
    {
        ThemeManager.Apply(AppTheme.DarkMonochrome);
        TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
        Pump();
    }

    static Color BrushColor(object? resource, string what) =>
        resource is SolidColorBrush b ? b.Color : throw new InvalidOperationException($"{what} is {resource?.GetType().Name ?? "missing"}, not a SolidColorBrush");

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // ---------- checks ----------

    static void RunChecks(Action<string, Action> check)
    {
        var app = Application.Current;

        check("Theme switching: every palette Color/Brush resolves to the selected theme", () =>
        {
            var errors = new List<string>();
            foreach (var theme in Themes)
            {
                ThemeManager.Apply(theme);
                foreach (var token in PaletteTokens)
                {
                    var expected = Expected(theme, token);
                    if (app.FindResource(token + "Color") is not Color c || c != expected) errors.Add($"{theme} {token}Color");
                    if (BrushColor(app.FindResource(token + "Brush"), token + "Brush") != expected) errors.Add($"{theme} {token}Brush");
                }
            }
            Restore();
            Require(errors.Count == 0, "stale effective resources: " + string.Join(", ", errors.Take(12)));
        });

        check("Theme switching: intentional CadenceUniversal solid overrides stay solid and follow the theme", () =>
        {
            var errors = new List<string>();
            foreach (var theme in Themes)
            {
                ThemeManager.Apply(theme);
                foreach (var (key, palette) in UniversalSolids)
                    if (BrushColor(app.FindResource(key), key) != Expected(theme, palette)) errors.Add($"{theme} {key}");
            }
            Restore();
            Require(errors.Count == 0, "override not following theme: " + string.Join(", ", errors));
        });

        check("Theme switching: WPF system brushes follow the theme (no white native selection)", () =>
        {
            var errors = new List<string>();
            foreach (var theme in Themes)
            {
                ThemeManager.Apply(theme);
                foreach (var (key, name, palette) in SystemBrushes)
                    if (BrushColor(app.FindResource(key), name) != Expected(theme, palette)) errors.Add($"{theme} {name}");
            }
            Restore();
            Require(errors.Count == 0, string.Join(", ", errors));
        });

        check("Typography switching: every size token and family resolves to the selected profile and scale", () =>
        {
            var errors = new List<string>();
            foreach (var profile in Profiles)
                foreach (var scale in Scales)
                {
                    TypographyManager.Apply(profile, scale);
                    foreach (var token in ScaleTokens)
                        if (app.FindResource(ScaleKey(token)) is not double v || v != ExpectedSize(scale, token)) errors.Add($"{profile}/{scale} {ScaleKey(token)}");
                    foreach (var role in new[] { "Body", "Display", "Technical" })
                        if (app.FindResource($"App{role}FontFamily") is not FontFamily f || f.Source != ExpectedFamily(profile, role))
                            errors.Add($"{profile}/{scale} App{role}FontFamily");
                }
            Restore();
            Require(errors.Count == 0, string.Join(", ", errors.Take(12)));
        });

        check("Live switching reaches DynamicResource consumers hosted in a Window", () =>
        {
            var border = new Border();
            border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            var text = new TextBlock { Text = "Sample" };
            text.SetResourceReference(TextBlock.FontSizeProperty, "AppBodyFontSize");
            text.SetResourceReference(TextBlock.FontFamilyProperty, "AppBodyFontFamily");
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            border.Child = text;
            var window = new Window { Content = border, ShowActivated = false };
            try
            {
                foreach (var theme in Themes)
                    foreach (var (profile, scale) in new[] { (TypographyProfile.Cadence, TextScale.Standard), (TypographyProfile.Precision, TextScale.Large), (TypographyProfile.Clear, TextScale.ExtraLarge) })
                    {
                        ThemeManager.Apply(theme);
                        TypographyManager.Apply(profile, scale);
                        Pump();
                        Require(BrushColor(border.Background, "Border.Background") == Expected(theme, "Surface"), $"{theme}: Border.Background stale");
                        Require(BrushColor(text.Foreground, "TextBlock.Foreground") == Expected(theme, "TextPrimary"), $"{theme}: TextBlock.Foreground stale");
                        Require(text.FontSize == ExpectedSize(scale, "Body"), $"{profile}/{scale}: FontSize {text.FontSize}");
                        Require(text.FontFamily.Source == ExpectedFamily(profile, "Body"), $"{profile}/{scale}: FontFamily {text.FontFamily.Source}");
                    }
            }
            finally { window.Content = null; window.Close(); Restore(); }
        });

        check("Resource scopes: Apply never rewrites window- or view-local resources", () =>
        {
            var local = new SolidColorBrush(Colors.Red);
            var border = new Border();
            var text = new TextBlock { Text = "Local" };
            border.Child = text;
            var window = new Window { Content = border, ShowActivated = false };
            window.Resources["SurfaceBrush"] = local;
            window.Resources["AppBodyFontSize"] = 21.0;
            border.SetResourceReference(Border.BackgroundProperty, "SurfaceBrush");
            text.SetResourceReference(TextBlock.FontSizeProperty, "AppBodyFontSize");
            try
            {
                foreach (var theme in Themes)
                {
                    ThemeManager.Apply(theme);
                    TypographyManager.Apply(TypographyProfile.Clear, TextScale.ExtraLarge);
                    Pump();
                    Require(ReferenceEquals(window.Resources["SurfaceBrush"], local) && local.Color == Colors.Red, $"{theme}: window-local SurfaceBrush was modified");
                    Require((double)window.Resources["AppBodyFontSize"] == 21.0, $"{theme}: window-local AppBodyFontSize was modified");
                    Require(BrushColor(border.Background, "local Background") == Colors.Red && text.FontSize == 21.0, $"{theme}: local override no longer wins in its scope");
                }
            }
            finally { window.Content = null; window.Close(); Restore(); }
        });

        check("Settings 2.0 dictionary defines no theme- or typography-managed key", () =>
        {
            var settings = SettingsDictionary();
            var managed = DesignLint.Run(SourceRoot()).ManagedKeys;
            var shadowing = settings.Keys.OfType<string>().Where(managed.Contains).ToList();
            Require(shadowing.Count == 0, "SettingsControls.xaml shadows managed keys: " + string.Join(", ", shadowing));
        });

        check("V16 precedence: Apply updates the definition WPF resolves when a later dictionary redefines a managed key", () =>
        {
            // A later merged dictionary wins WPF lookup. It duplicates one key of each value kind Apply writes:
            // a Color, a frozen brush (forces replacement), a size and a font family.
            var frozen = new SolidColorBrush(Colors.Magenta);
            frozen.Freeze();
            var later = new ResourceDictionary
            {
                ["SurfaceColor"] = Colors.Magenta,
                ["TextMutedBrush"] = frozen,
                ["AppBodyFontSize"] = 99.0,
                ["AppDisplayFontFamily"] = new FontFamily("Courier New"),
            };
            app.Resources.MergedDictionaries.Add(later);
            var errors = new List<string>();
            try
            {
                foreach (var (theme, profile, scale) in new[] { (AppTheme.Graphite, TypographyProfile.Precision, TextScale.Large), (AppTheme.AuroraPulse, TypographyProfile.Clear, TextScale.ExtraLarge) })
                {
                    ThemeManager.Apply(theme);
                    TypographyManager.Apply(profile, scale);
                    if (app.FindResource("SurfaceColor") is not Color c || c != Expected(theme, "Surface")) errors.Add($"{theme} SurfaceColor effective {app.FindResource("SurfaceColor")}");
                    if (BrushColor(app.FindResource("TextMutedBrush"), "TextMutedBrush") != Expected(theme, "TextMuted")) errors.Add($"{theme} TextMutedBrush effective {app.FindResource("TextMutedBrush")}");
                    if (app.FindResource("AppBodyFontSize") is not double d || d != ExpectedSize(scale, "Body")) errors.Add($"{profile}/{scale} AppBodyFontSize effective {app.FindResource("AppBodyFontSize")}");
                    if (app.FindResource("AppDisplayFontFamily") is not FontFamily f || f.Source != ExpectedFamily(profile, "Display")) errors.Add($"{profile}/{scale} AppDisplayFontFamily effective {(app.FindResource("AppDisplayFontFamily") as FontFamily)?.Source}");
                }
            }
            finally
            {
                app.Resources.MergedDictionaries.Remove(later);
                Restore();
            }
            Require(errors.Count == 0, "write landed in a shadowed definition: " + string.Join("; ", errors));
        });

        check("V16 precedence: Apply leaves shadowed definitions alone (CadenceUniversal overrides keep the original gradients beneath)", () =>
        {
            var shadowed = new List<(string Key, object Before)>();
            var foundation = app.Resources.MergedDictionaries.First(d => d.Source?.OriginalString.EndsWith("PremiumFoundation.xaml") == true);
            foreach (var (key, _) in UniversalSolids.Where(u => foundation.Contains(u.Key)))
                shadowed.Add((key, foundation[key]));
            Require(shadowed.Count > 0 && shadowed.All(s => s.Before is LinearGradientBrush), "expected shadowed PremiumFoundation gradients");
            var stops = shadowed.ToDictionary(s => s.Key, s => string.Join(",", ((LinearGradientBrush)s.Before).GradientStops.Select(g => g.Color)));
            foreach (var theme in Themes) ThemeManager.Apply(theme);
            Restore();
            var changed = shadowed.Where(s => !ReferenceEquals(foundation[s.Key], s.Before) ||
                                              string.Join(",", ((LinearGradientBrush)foundation[s.Key]).GradientStops.Select(g => g.Color)) != stops[s.Key])
                                  .Select(s => s.Key).ToList();
            Require(changed.Count == 0, "shadowed gradients rewritten: " + string.Join(", ", changed));
        });

        DesignSystemChecks(check);
        ContrastChecks(check);
        LiveSwitchChecks(check);
    }

    // ---------- V1.1 shared design system ----------

    // Settings 2.0 styles promoted under neutral application-wide names. Settings keys remain as compatibility aliases.
    internal static readonly (string Neutral, string Settings, Type Target)[] DesignSystemStyles =
    {
        ("CadencePageTitleStyle", "SettingsPageTitleStyle", typeof(TextBlock)),
        ("CadenceSectionTitleStyle", "SettingsSectionTitleStyle", typeof(TextBlock)),
        ("CadenceLabelStyle", "SettingsLabelStyle", typeof(TextBlock)),
        ("CadenceDescriptionStyle", "SettingsDescriptionStyle", typeof(TextBlock)),
        ("CadenceCardStyle", "SettingsCardStyle", typeof(Border)),
        ("CadenceDividerStyle", "SettingsDividerStyle", typeof(Border)),
        ("CadenceNavigationStyle", "SettingsNavigationStyle", typeof(RadioButton)),
        ("CadenceSwitchStyle", "SettingsSwitchStyle", typeof(ToggleButton)),
        ("CadenceChoiceStyle", "SettingsChoiceStyle", typeof(RadioButton)),
        ("CadenceButtonStyle", "SettingsActionButtonStyle", typeof(Button)),
        ("CadenceVerticalSliderStyle", "SettingsEqualizerSliderStyle", typeof(Slider)),
        ("CadenceSliderStyle", "SettingsHorizontalSliderStyle", typeof(Slider)),
    };

    // Theme-invariant metrics taken from the Settings 2.0 values (StaticResource is acceptable for these only).
    internal static readonly (string Key, object Value)[] DesignTokens =
    {
        ("CadenceCardCornerRadius", new CornerRadius(12)), ("CadenceControlCornerRadius", new CornerRadius(8)),
        ("CadenceChoiceCornerRadius", new CornerRadius(9)), ("CadenceCardPadding", new Thickness(18)),
        ("CadenceCardMargin", new Thickness(0, 0, 0, 14)), ("CadenceDividerMargin", new Thickness(0, 14, 0, 14)),
        ("CadenceButtonPadding", new Thickness(16, 10, 16, 10)), ("CadenceChoicePadding", new Thickness(14)),
        ("CadenceDividerThickness", 1.0), ("CadenceControlMinHeight", 40.0), ("CadenceNavigationMinHeight", 46.0),
        ("CadenceChoiceMinHeight", 72.0), ("CadenceDisabledOpacity", 0.45),
    };

    static void DesignSystemChecks(Action<string, Action> check)
    {
        var app = Application.Current;

        check("Design system: theme-invariant tokens are global and equal the Settings 2.0 metrics", () =>
        {
            var errors = DesignTokens.Where(t => !Equals(app.TryFindResource(t.Key), t.Value))
                                     .Select(t => $"{t.Key}={app.TryFindResource(t.Key) ?? "missing"} (expected {t.Value})").ToList();
            Require(errors.Count == 0, string.Join("; ", errors));
        });

        check("Design system: neutral styles are global with the Settings 2.0 target types", () =>
        {
            var errors = new List<string>();
            foreach (var (neutral, _, target) in DesignSystemStyles)
                if (app.TryFindResource(neutral) is not Style s) errors.Add($"{neutral} missing");
                else if (s.TargetType != target) errors.Add($"{neutral} targets {s.TargetType?.Name}");
            Require(errors.Count == 0, string.Join("; ", errors));
        });

        check("Design system: Settings 2.0 keys are pure compatibility aliases of the neutral styles", () =>
        {
            var settings = SettingsDictionary();
            var errors = new List<string>();
            foreach (var (neutral, key, target) in DesignSystemStyles)
            {
                if (settings[key] is not Style alias) { errors.Add($"{key} missing"); continue; }
                if (!ReferenceEquals(alias.BasedOn, app.TryFindResource(neutral))) errors.Add($"{key} is not BasedOn {neutral}");
                if (alias.Setters.Count > 0 || alias.Triggers.Count > 0 || alias.Resources.Count > 0) errors.Add($"{key} adds its own setters/triggers");
                if (alias.TargetType != target) errors.Add($"{key} targets {alias.TargetType?.Name}");
            }
            var extra = settings.Keys.OfType<string>().Except(DesignSystemStyles.Select(d => d.Settings)).ToList();
            if (extra.Count > 0) errors.Add("unexpected SettingsControls keys: " + string.Join(", ", extra));
            Require(errors.Count == 0, string.Join("; ", errors));
        });

        check("Design system: every neutral style renders pixel-identically to its Settings alias (6 themes × 3 sizes)", () =>
        {
            var settings = SettingsDictionary();
            var root = new WrapPanel { Width = 1800 };
            root.Resources.MergedDictionaries.Add(settings);
            var window = new Window { Content = root, ShowActivated = false };
            var errors = new List<string>();
            var compared = 0;
            try
            {
                var pairs = new List<(string Id, Border Neutral, Border Alias)>();
                foreach (var (neutral, key, target) in DesignSystemStyles)
                {
                    var n = Samples(new StyleSample(neutral, (Style)app.FindResource(neutral), target)).ToList();
                    var a = Samples(new StyleSample(key, (Style)settings[key], target)).ToList();
                    for (var i = 0; i < n.Count; i++)
                    {
                        var hn = Host(n[i].Element); var ha = Host(a[i].Element);
                        root.Children.Add(hn); root.Children.Add(ha);
                        pairs.Add((n[i].Id, hn, ha));
                    }
                }
                foreach (var theme in Themes)
                    foreach (var scale in Scales)
                    {
                        ThemeManager.Apply(theme);
                        TypographyManager.Apply(TypographyProfile.Cadence, scale);
                        root.InvalidateMeasure();
                        Layout(root);
                        foreach (var (id, hn, ha) in pairs)
                        {
                            compared++;
                            if (hn.ActualWidth != ha.ActualWidth || hn.ActualHeight != ha.ActualHeight || !Render(hn).SequenceEqual(Render(ha)))
                                errors.Add($"{theme}/{scale} {id}");
                        }
                    }
            }
            finally { window.Content = null; window.Close(); Restore(); }
            Console.WriteLine($"  neutral vs alias: {compared} renders compared");
            Require(compared >= 12 * 18 && errors.Count == 0, $"{errors.Count} differ: " + string.Join(", ", errors.Take(10)));
        });

        check("Design system: neutral styles resolve only live theme brushes and typography tokens", () =>
        {
            // Every brush the style sets directly must be a DynamicResource to a managed key, so theme switching reaches it.
            var managed = DesignLint.Run(SourceRoot()).ManagedKeys;
            var errors = new List<string>();
            foreach (var (neutral, _, _) in DesignSystemStyles)
            {
                var style = (Style)app.FindResource(neutral);
                foreach (var setter in style.Setters.OfType<Setter>())
                {
                    var isBrushOrFont = typeof(Brush).IsAssignableFrom(setter.Property.PropertyType) || setter.Property.Name is "FontSize" or "FontFamily";
                    if (!isBrushOrFont) continue;
                    if (setter.Value is SolidColorBrush { Color.A: 0 }) continue; // Transparent carries no theme colour
                    if (setter.Value is not DynamicResourceExtension d || d.ResourceKey is not string k || !managed.Contains(k))
                        errors.Add($"{neutral}.{setter.Property.Name} = {setter.Value?.GetType().Name}");
                }
            }
            Require(errors.Count == 0, string.Join("; ", errors));
        });
    }

    // ---------- contrast ----------

    internal static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    internal static double Contrast(Color a, Color b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    // Normal-size text needs 4.5:1. Non-text indicators (focus ring, accent marks) need 3:1.
    internal static readonly (string Foreground, string Background, double Minimum, string Role)[] ContrastPairs =
    {
        ("TextPrimary", "Window", 4.5, "text"), ("TextPrimary", "Sidebar", 4.5, "text"), ("TextPrimary", "Surface", 4.5, "text"),
        ("TextPrimary", "SurfaceRaised", 4.5, "text"), ("TextPrimary", "SurfaceHover", 4.5, "text"), ("TextPrimary", "AccentSoft", 4.5, "selected text"),
        ("TextSecondary", "Window", 4.5, "text"), ("TextSecondary", "Surface", 4.5, "text"), ("TextSecondary", "SurfaceRaised", 4.5, "text"),
        ("TextMuted", "Window", 4.5, "text"), ("TextMuted", "Surface", 4.5, "text"),
        ("Window", "Accent", 4.5, "on-accent text (CadenceOnAccentBrush)"),
        ("Accent", "Surface", 3.0, "accent indicator / focus ring"), ("Accent", "Window", 3.0, "accent indicator / focus ring"),
    };

    // Documented, currently failing pairs. They are measured and reported, and guarded so no effective style
    // starts depending on them. Removing an entry once fixed keeps the gate honest.
    internal static readonly Dictionary<(string, string, AppTheme), string> KnownContrastExceptions = new()
    {
        [("AccentText", "Accent", AppTheme.ObsidianGold)] = "V19: AccentTextBrush on AccentBrush; not used by any effective style",
        [("AccentText", "Accent", AppTheme.AuroraPulse)] = "V19: AccentTextBrush on AccentBrush; not used by any effective style",
    };

    static void ContrastChecks(Action<string, Action> check)
    {
        foreach (var theme in Themes)
            check($"Contrast {theme}: text and indicators meet 4.5:1 / 3:1", () =>
            {
                ThemeManager.Apply(theme);
                var failures = new List<string>();
                foreach (var (fg, bg, minimum, role) in ContrastPairs)
                {
                    var ratio = Contrast((Color)Application.Current.FindResource(fg + "Color"), (Color)Application.Current.FindResource(bg + "Color"));
                    if (ratio < minimum) failures.Add($"{fg} on {bg} {ratio:0.00}:1 < {minimum} ({role})");
                }
                Restore();
                Require(failures.Count == 0, string.Join("; ", failures));
            });

        check("Contrast: known AccentText-on-Accent failures are still exactly the documented ones", () =>
        {
            var failing = new List<string>();
            foreach (var theme in Themes)
            {
                var ratio = Contrast(Expected(theme, "AccentText"), Expected(theme, "Accent"));
                var known = KnownContrastExceptions.ContainsKey(("AccentText", "Accent", theme));
                if (ratio < 4.5 && !known) failing.Add($"{theme} undocumented {ratio:0.00}:1");
                if (ratio >= 4.5 && known) failing.Add($"{theme} now passes ({ratio:0.00}:1): remove the documented exception");
            }
            Require(failing.Count == 0, string.Join("; ", failing));
        });
    }

    // ---------- styles and live switching ----------

    static readonly Type[] SampleTargets =
    {
        typeof(Button), typeof(ToggleButton), typeof(RepeatButton), typeof(RadioButton), typeof(CheckBox), typeof(TextBox),
        typeof(ComboBox), typeof(Slider), typeof(ListBoxItem), typeof(Border), typeof(TextBlock), typeof(MenuItem)
    };

    internal sealed record StyleSample(string Key, Style Style, Type ControlType);

    // Every keyed style referenced from XAML (or defined by Settings 2.0) whose target can be instantiated.
    internal static List<StyleSample> ReferencedStyles(ResourceDictionary settings)
    {
        var app = Path.Combine(SourceRoot(), "src", "CadenceStudio.App");
        var referenced = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in Directory.GetFiles(app, "*.xaml", SearchOption.AllDirectories).Where(p => !p.Contains("\\obj\\") && !p.Contains("\\bin\\")))
            foreach (Match m in Regex.Matches(File.ReadAllText(path), @"\{(?:Static|Dynamic)Resource\s+(?:ResourceKey=)?([\w.]+)\s*\}"))
                referenced.Add(m.Groups[1].Value);
        foreach (var key in settings.Keys.OfType<string>()) referenced.Add(key);
        var list = new List<StyleSample>();
        foreach (var key in referenced)
        {
            var resource = settings.Contains(key) ? settings[key] : Application.Current.TryFindResource(key);
            if (resource is not Style style || style.TargetType is null) continue;
            var t = style.TargetType;
            if (!SampleTargets.Any(b => b.IsAssignableFrom(t)) || t.IsAbstract || t.GetConstructor(Type.EmptyTypes) is null) continue;
            list.Add(new StyleSample(key, style, t));
        }
        return list;
    }

    internal static IEnumerable<(string Id, FrameworkElement Element)> Samples(StyleSample s)
    {
        FrameworkElement Make(Action<FrameworkElement>? init = null)
        {
            var el = (FrameworkElement)Activator.CreateInstance(s.ControlType)!;
            el.Style = s.Style;
            switch (el)
            {
                case ComboBox cb: foreach (var i in new[] { "Sample option", "Second" }) cb.Items.Add(i); cb.SelectedIndex = 0; cb.MinWidth = 160; break;
                case Slider sl: sl.Minimum = 0; sl.Maximum = 100; sl.Value = 40; if (sl.Orientation == Orientation.Vertical) sl.Height = 140; else sl.Width = 220; break;
                case TextBox tb: tb.Text = "Sample text"; tb.MinWidth = 180; break;
                case MenuItem mi: mi.Header = "Sample menu item"; mi.InputGestureText = "Ctrl+S"; break;
                case HeaderedContentControl: break;
                case ContentControl cc: cc.Content = "Sample"; break;
                case TextBlock tbl: tbl.Text = "Sample text block"; break;
                case Border b:
                    var child = new TextBlock { Text = "Sample", Margin = new Thickness(4) };
                    child.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
                    b.Child = child; b.MinWidth = Math.Max(b.MinWidth, 120); break;
            }
            init?.Invoke(el);
            return el;
        }
        if (typeof(ToggleButton).IsAssignableFrom(s.ControlType))
        {
            yield return (s.Key + " [off]", Make(e => ((ToggleButton)e).IsChecked = false));
            yield return (s.Key + " [on]", Make(e => ((ToggleButton)e).IsChecked = true));
        }
        else if (typeof(ListBoxItem).IsAssignableFrom(s.ControlType))
        {
            yield return (s.Key + " [normal]", Make());
            yield return (s.Key + " [selected]", Make(e => ((ListBoxItem)e).IsSelected = true));
        }
        else yield return (s.Key, Make());
    }

    internal static Border Host(FrameworkElement el)
    {
        var host = new Border { Padding = new Thickness(14), Child = el, UseLayoutRounding = true, SnapsToDevicePixels = true, Margin = new Thickness(6), VerticalAlignment = VerticalAlignment.Top };
        host.SetResourceReference(Border.BackgroundProperty, "WindowBrush");
        host.SetResourceReference(TextElement.FontFamilyProperty, "AppBodyFontFamily");
        host.SetResourceReference(TextElement.FontSizeProperty, "AppBodyFontSize");
        host.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
        return host;
    }

    internal static void Layout(FrameworkElement e)
    {
        e.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        e.Arrange(new Rect(e.DesiredSize));
        e.UpdateLayout();
        Pump();
    }

    internal static byte[] Render(FrameworkElement e)
    {
        int w = Math.Max(1, (int)Math.Ceiling(e.ActualWidth)), h = Math.Max(1, (int)Math.Ceiling(e.ActualHeight));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            dc.DrawRectangle(new VisualBrush(e) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, w, h));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var pixels = new byte[w * h * 4];
        rtb.CopyPixels(pixels, w * 4, 0);
        return pixels;
    }

    // Cells whose rendering legitimately does not depend on text size, and the two documented defects.
    internal static readonly Dictionary<string, string> ScaleIndependentCells = new(StringComparer.Ordinal)
    {
        ["CadenceMenuRuleStyle"] = "rule line, no text",
        ["SettingsDividerStyle"] = "divider, no text",
        ["InsightLoadingOverlayStyle"] = "renders empty with sample content",
        ["ScrollPageButtonStyle"] = "renders empty with sample content",
        ["PlayButtonStyle"] = "fixed transport geometry (preserved)",
        ["PlayerSliderStyle"] = "slider geometry, no text",
        ["SettingsHorizontalSliderStyle"] = "slider geometry, no text",
        ["SettingsEqualizerSliderStyle"] = "slider geometry, no text",
        ["CadenceDividerStyle"] = "divider, no text (neutral name of SettingsDividerStyle)",
        ["CadenceSliderStyle"] = "slider geometry, no text (neutral name of SettingsHorizontalSliderStyle)",
        ["CadenceVerticalSliderStyle"] = "slider geometry, no text (neutral name of SettingsEqualizerSliderStyle)",
        ["CadenceMenuHeadingStyle"] = "KNOWN DEFECT V24: literal 12 pt setter",
        ["SecondaryDialogTitleStyle"] = "KNOWN DEFECT V24: literal 15 pt setter",
    };

    static void LiveSwitchChecks(Action<string, Action> check)
    {
        check("Live switch: every referenced style re-renders on theme change, and on text-size change unless documented", () =>
        {
            Restore();
            var settings = SettingsDictionary();
            var root = new WrapPanel { Width = 1800 };
            root.Resources.MergedDictionaries.Add(settings);
            var window = new Window { Content = root, ShowActivated = false };
            try
            {
                var cells = new List<(string Id, string Key, FrameworkElement El, Border Host)>();
                foreach (var s in ReferencedStyles(settings))
                    foreach (var (id, el) in Samples(s))
                    {
                        var host = Host(el);
                        root.Children.Add(host);
                        cells.Add((id, s.Key, el, host));
                    }
                Require(cells.Count >= 80, $"only {cells.Count} style cells were instantiated");
                Layout(root);
                var before = cells.Select(c => Render(c.Host)).ToList();
                ThemeManager.Apply(AppTheme.ObsidianGold);
                Layout(root);
                var afterTheme = cells.Select(c => Render(c.Host)).ToList();
                var sizeBefore = cells.Select(c => (c.El.ActualWidth, c.El.ActualHeight)).ToList();
                TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Large);
                root.InvalidateMeasure();
                Layout(root);
                var afterScale = cells.Select(c => Render(c.Host)).ToList();
                var themeStale = new List<string>();
                var scaleStale = new List<string>();
                var documentedButChanging = new List<string>();
                for (var i = 0; i < cells.Count; i++)
                {
                    if (before[i].SequenceEqual(afterTheme[i])) themeStale.Add(cells[i].Id);
                    var sizeChanged = sizeBefore[i] != (cells[i].El.ActualWidth, cells[i].El.ActualHeight);
                    var scaled = sizeChanged || !afterTheme[i].SequenceEqual(afterScale[i]);
                    var documented = ScaleIndependentCells.ContainsKey(cells[i].Key);
                    if (!scaled && !documented) scaleStale.Add(cells[i].Id);
                    if (scaled && documented) documentedButChanging.Add(cells[i].Id);
                }
                Console.WriteLine($"  live switch: {cells.Count} cells, theme-stale {themeStale.Count}, scale-stale {scaleStale.Count}, documented scale-independent {cells.Count(c => ScaleIndependentCells.ContainsKey(c.Key))}");
                Require(themeStale.Count == 0, "did not follow the theme: " + string.Join(", ", themeStale));
                Require(scaleStale.Count == 0, "did not follow the text size: " + string.Join(", ", scaleStale));
                Require(documentedButChanging.Count == 0, "now scale with text size; remove from ScaleIndependentCells: " + string.Join(", ", documentedButChanging));
            }
            finally { window.Content = null; window.Close(); Restore(); }
        });

        check("V19 guard: no referenced style renders AccentTextBrush (failing contrast in two themes)", () =>
        {
            ThemeManager.Apply(AppTheme.ObsidianGold);
            var accentText = Application.Current.FindResource("AccentTextBrush");
            var settings = SettingsDictionary();
            var root = new WrapPanel { Width = 1800 };
            root.Resources.MergedDictionaries.Add(settings);
            var window = new Window { Content = root, ShowActivated = false };
            var users = new SortedSet<string>(StringComparer.Ordinal);
            try
            {
                var cells = new List<(string Key, FrameworkElement El)>();
                foreach (var s in ReferencedStyles(settings))
                    foreach (var (_, el) in Samples(s)) { root.Children.Add(Host(el)); cells.Add((s.Key, el)); }
                Layout(root);
                var brushProperties = new[] { Control.ForegroundProperty, Control.BackgroundProperty, Control.BorderBrushProperty, TextBlock.ForegroundProperty,
                    Border.BackgroundProperty, Border.BorderBrushProperty, Shape.FillProperty, Shape.StrokeProperty, TextElement.ForegroundProperty };
                foreach (var (key, el) in cells)
                {
                    var queue = new Queue<DependencyObject>();
                    queue.Enqueue(el);
                    while (queue.Count > 0)
                    {
                        var d = queue.Dequeue();
                        foreach (var p in brushProperties)
                            if (ReferenceEquals(d.GetValue(p), accentText)) users.Add(key);
                        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) queue.Enqueue(VisualTreeHelper.GetChild(d, i));
                    }
                }
            }
            finally { window.Content = null; window.Close(); Restore(); }
            Require(users.Count == 0, "AccentTextBrush rendered by: " + string.Join(", ", users));
        });
    }

    static class Shape
    {
        internal static readonly DependencyProperty FillProperty = System.Windows.Shapes.Shape.FillProperty;
        internal static readonly DependencyProperty StrokeProperty = System.Windows.Shapes.Shape.StrokeProperty;
    }

    // ---------- effective-resource dump (before/after evidence for resolution changes) ----------

    static Dictionary<string, object> DumpEffective()
    {
        var app = Application.Current;
        var managed = DesignLint.Run(SourceRoot()).ManagedKeys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, object>();
        string Describe(object? r) => r switch
        {
            SolidColorBrush b => $"Solid {b.Color}",
            LinearGradientBrush g => "Linear " + string.Join(",", g.GradientStops.Select(s => $"{s.Color}@{s.Offset}")),
            Color c => $"Color {c}",
            FontFamily f => $"Family {f.Source}",
            double d => $"Double {d}",
            null => "missing",
            _ => r.GetType().Name
        };
        foreach (var theme in Themes)
            foreach (var profile in Profiles)
                foreach (var scale in Scales)
                {
                    ThemeManager.Apply(theme);
                    TypographyManager.Apply(profile, scale);
                    var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
                    foreach (var key in managed) values[key] = Describe(app.TryFindResource(key));
                    foreach (var (key, name, _) in SystemBrushes) values["System." + name] = Describe(app.TryFindResource(key));
                    result[$"{theme}/{profile}/{scale}"] = values;
                }
        Restore();
        return result;
    }
}
