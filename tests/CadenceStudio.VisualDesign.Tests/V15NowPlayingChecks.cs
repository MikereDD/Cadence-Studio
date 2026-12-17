using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

// V1.5 Now Playing: artwork-centred presentation, track-information hierarchy and Insights adoption of the shared
// resources. Source structure plus effective application resources on STA; no App startup, HWND, profile or playback.
internal static class V15NowPlayingChecks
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

    static XElement TextBound(XElement scope, string binding) =>
        scope.Descendants(W + "TextBlock").First(e => A(e, "Text") == "{Binding " + binding + "}");

    internal static void Run(Action<string, Action> check, string root)
    {
        var path = Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml");
        var main = XDocument.Load(path);
        var code = File.ReadAllText(Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml.cs"));
        var artworkBorders = new[] { "NowPlayingArtworkBorder", "ExpandedNowPlayingArtworkBorder" };

        check("V1.5 artwork: both Now Playing surfaces show the artwork uncropped (Uniform) with no overlays on it", () =>
        {
            foreach (var name in artworkBorders)
            {
                var border = Named(main, name);
                var brushes = border.Descendants(W + "ImageBrush").Where(b => (A(b, "ImageSource") ?? "").Contains("NowPlayingArtwork,")).ToList();
                Require(brushes.Count == 1, $"{name}: artwork brushes {brushes.Count}");
                Require(A(brushes[0], "Stretch") == "Uniform", $"{name}: artwork Stretch={A(brushes[0], "Stretch")}");
                Require(!border.Descendants(W + "TextBlock").Any(), $"{name}: text overlay on the artwork");
                // Only the placeholder icon and the artwork surface remain; no tint, stroke or caption layers.
                var layers = border.Elements(W + "Grid").Single().Elements().Where(e => e.Name != W + "Border.Effect").ToList();
                Require(layers.Count == 2 && layers[0].Name == W + "Image" && layers[1].Name == W + "Border",
                    $"{name}: unexpected layers " + string.Join(",", layers.Select(l => l.Name.LocalName)));
                // The pre-existing depth shadow is the only literal colour; the artwork itself carries none.
                var literal = border.DescendantsAndSelf().Where(e => e.Name != W + "DropShadowEffect")
                    .SelectMany(e => e.Attributes()).Where(x => x.Value.StartsWith('#')).Select(x => x.Name.LocalName).ToList();
                Require(literal.Count == 0, $"{name}: hard-coded colour on the artwork: " + string.Join(",", literal));
            }
        });

        check("V1.5 artwork: artwork frames use the shared card radius and soft border and have no fixed size cap", () =>
        {
            foreach (var name in artworkBorders)
            {
                var border = Named(main, name);
                Require(A(border, "CornerRadius") == "{StaticResource CadenceCardCornerRadius}", $"{name}: radius {A(border, "CornerRadius")}");
                Require(A(border, "BorderBrush") == "{DynamicResource BorderSoftBrush}", $"{name}: border {A(border, "BorderBrush")}");
                Require(A(border, "Background") == "{DynamicResource AlbumArtPlaceholderBrush}", $"{name}: placeholder {A(border, "Background")}");
                Require(A(border, "MaxWidth") is null && A(border, "MaxHeight") is null, $"{name}: fixed MaxWidth/MaxHeight");
            }
            // Sizing is computed from the available stage; the former 165/270/300 DIP caps are gone.
            Require(code.Contains("const double maximumArtwork = 720d;", StringComparison.Ordinal), "compact artwork upper bound is not 720");
            Require(code.Contains("Math.Max(legacyArtworkSize, Math.Min(expandedArtByHeight, expandedArtByWidth))", StringComparison.Ordinal),
                "expanded artwork no longer grows from the viewport while keeping the V1.4 minimum");
            Require(!code.Contains("expandedArtByHeight), 175d, 300d)", StringComparison.Ordinal), "fixed 300 DIP expanded cap still present");
        });

        check("V1.5 hierarchy: title > artist > album > supporting metadata, all from typography-preset resources", () =>
        {
            var compact = Named(main, "CompactHeroMetadata");
            var title = Named(main, "CompactHeroTitleText");
            Require(A(title, "FontSize") == "{DynamicResource AppCompactTrackTitleFontSize}" && A(title, "FontWeight") == "Bold", "compact title role");
            Require(A(title, "TextTrimming") == "CharacterEllipsis" && A(title, "ToolTip") == "{Binding NowPlayingTitle}", "compact title overflow");
            Require(A(TextBound(compact, "NowPlayingArtist"), "FontSize") == "{DynamicResource AppPanelTitleFontSize}", "compact artist role");
            Require(A(TextBound(compact, "NowPlayingAlbum"), "FontSize") == "{DynamicResource AppBodyFontSize}", "compact album role");
            var supporting = Named(main, "CompactHeroSupportingText");
            foreach (var b in new[] { "NowPlayingMetadata", "NowPlayingFormat", "NowPlayingArtworkSource" })
                Require(A(TextBound(supporting, b), "FontSize") == "{DynamicResource AppCaptionFontSize}", $"compact {b} is not caption");

            var expandedTitle = Named(main, "ExpandedHeroTitleText");
            Require(A(expandedTitle, "FontSize") == "{DynamicResource AppExpandedTrackTitleFontSize}", "expanded title role");
            Require(A(expandedTitle, "TextTrimming") == "CharacterEllipsis" && A(expandedTitle, "MaxHeight") is not null, "expanded long-title overflow");
            Require(A(Named(main, "ExpandedHeroArtistText"), "FontSize") == "{DynamicResource AppPanelTitleFontSize}", "expanded artist role");
            Require(A(Named(main, "ExpandedHeroAlbumText"), "FontSize") == "{DynamicResource AppNavigationFontSize}", "expanded album role");
            Require(!code.Contains("ExpandedHeroTitleText.FontSize =", StringComparison.Ordinal), "expanded title size still hard-coded in code");
            foreach (var e in new[] { compact, Named(main, "ExpandedHeroGrid") })
            {
                var thin = e.Descendants().Where(d => A(d, "FontWeight") is "Thin" or "ExtraLight" or "Light" or "UltraLight").ToList();
                Require(thin.Count == 0, "thin weight in Now Playing");
            }
        });

        check("V1.5 hierarchy: role sizes stay ordered for every typography and text-size preset", () =>
        {
            var errors = new List<string>();
            foreach (var profile in Enum.GetValues<TypographyProfile>())
            foreach (var scale in Enum.GetValues<TextScale>())
            {
                TypographyManager.Apply(profile, scale);
                double S(string key) => (double)Application.Current.FindResource(key);
                var order = new[] { S("AppExpandedTrackTitleFontSize"), S("AppCompactTrackTitleFontSize"), S("AppPanelTitleFontSize"), S("AppBodyFontSize"), S("AppCaptionFontSize") };
                for (var i = 1; i < order.Length; i++)
                    if (!(order[i - 1] > order[i] || (i == order.Length - 1 && order[i - 1] >= order[i])))
                        errors.Add($"{profile}/{scale}: {string.Join(">", order)}");
                if (S("AppLyricsFontSize") < S("AppBodyFontSize") || S("AppLyricsLineHeight") < S("AppLyricsFontSize") * 1.5)
                    errors.Add($"{profile}/{scale}: lyrics {S("AppLyricsFontSize")}/{S("AppLyricsLineHeight")}");
            }
            TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
            Require(errors.Count == 0, string.Join("; ", errors));
        });

        check("V1.5 Insights: compact and expanded panels share the section title, card geometry, readable lyrics and refresh", () =>
        {
            foreach (var name in new[] { "CompactInsightsBorder", "ExpandedInsightsBorder" })
            {
                var panel = Named(main, name);
                Require(A(panel, "CornerRadius") == "{StaticResource CadenceCardCornerRadius}" && A(panel, "BorderBrush") == "{DynamicResource BorderSoftBrush}", $"{name}: card geometry");
                Require(panel.Descendants(W + "TextBlock").Any(t => A(t, "Text") == "Insights" && A(t, "Style") == "{StaticResource CadenceSectionTitleStyle}"), $"{name}: section title");
                var tabs = panel.Descendants(W + "ToggleButton").Where(t => A(t, "Command") == "{Binding SelectNowPlayingTabCommand}").Select(t => A(t, "CommandParameter") + "=" + A(t, "Content")).ToList();
                Require(tabs.SequenceEqual(new[] { "Details=Details", "Lyrics=Lyrics", "Bio=Bio" }), $"{name}: tabs " + string.Join(",", tabs));
                var lyrics = TextBound(panel, "LyricsText");
                Require(A(lyrics, "FontSize") == "{DynamicResource AppLyricsFontSize}" && A(lyrics, "LineHeight") == "{DynamicResource AppLyricsLineHeight}", $"{name}: lyrics typography");
                Require(A(TextBound(panel, "ArtistBioText"), "FontSize") == "{DynamicResource AppBodyFontSize}", $"{name}: bio size");
                Require(panel.Descendants(W + "Button").Any(b => A(b, "Command") == "{Binding RefreshEnrichmentCommand}"), $"{name}: Refresh removed");
                Require(panel.Descendants().Any(e => A(e, "Style") == "{StaticResource InsightLoadingOverlayStyle}"), $"{name}: loading/failure overlay removed");
            }
            Require(!main.ToString().Contains("NOW PLAYING INSIGHTS"), "legacy uppercase Insights heading");
        });

        check("V1.5 visualizer: both spectrum surfaces keep their controls and adopt the soft border and card radius", () =>
        {
            var expanded = Named(main, "ExpandedVisualizerBorder");
            Require(A(expanded, "BorderBrush") == "{DynamicResource BorderSoftBrush}" && A(expanded, "CornerRadius") == "12,12,0,0", "expanded visualizer frame");
            Require(main.Descendants().Any(e => (string?)e.Attribute(X + "Name") == "ExpandedVisualizerBars"), "expanded bars removed");
            Require(main.Descendants().Any(e => (string?)e.Attribute(X + "Name") == "CompactVisualizerRow"), "compact visualizer row removed");
            Require(code.Contains("_viewModel.SetCompactVisualizerHeight(", StringComparison.Ordinal) &&
                    code.Contains("_viewModel.SetExpandedVisualizerHeight(", StringComparison.Ordinal), "visualizer height hand-off removed");
        });

        check("V1.5 themes: every Now Playing resource resolves to a brush in each theme and the accent varies", () =>
        {
            // Live switching of DynamicResource-bound surfaces is covered by the existing live-switch checks and the
            // supervised acceptance; here every key used by the V1.5 surfaces must exist in every theme.
            var keys = new[] { "AlbumArtPlaceholderBrush", "BorderSoftBrush", "SurfaceBrush", "WindowBrush", "PremiumCardBrush", "AccentBrush", "TextPrimaryBrush", "TextSecondaryBrush", "TextMutedBrush" };
            var errors = new List<string>();
            var accents = new HashSet<Color>();
            foreach (var theme in WpfDesignChecks.Themes)
            {
                ThemeManager.Apply(theme);
                Pump();
                foreach (var key in keys)
                    if (Application.Current.TryFindResource(key) is not Brush) errors.Add($"{theme}: {key}");
                var probe = new Border();
                probe.SetResourceReference(Border.BorderBrushProperty, "BorderSoftBrush");
                if ((probe.BorderBrush as SolidColorBrush)?.Color != (Application.Current.FindResource("BorderSoftBrush") as SolidColorBrush)?.Color)
                    errors.Add($"{theme}: BorderSoftBrush does not resolve through a resource reference");
                accents.Add(((SolidColorBrush)Application.Current.FindResource("AccentBrush")).Color);
            }
            ThemeManager.Apply(AppTheme.DarkMonochrome);
            Require(errors.Count == 0, string.Join("; ", errors));
            Require(accents.Count >= 3, "accent did not vary across themes");
        });
    }
}
