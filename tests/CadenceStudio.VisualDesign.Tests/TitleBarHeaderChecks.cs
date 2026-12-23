using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.App.Views;
using CadenceStudio.Core;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Updates.Installer;

// Chameleon v1.9 header refinement & reliable build classification checks.
// Loads the real MainWindow custom title bar and AboutView into an unshown generic Window:
// no App startup, no HWND, no profile mutation, no playback.
internal static class TitleBarHeaderChecks
{
    static readonly XNamespace W = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    sealed class HeaderModel
    {
        public bool ShowHeaderBuildBadge { get; init; }
        public string HeaderBuildBadgeText { get; init; } = string.Empty;
        public string VersionText { get; init; } = ProductInfo.DisplayVersion;
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Pump() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    static void Restore()
    {
        ThemeManager.Apply(AppTheme.DarkMonochrome);
        TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
        Pump();
    }

    static Color BrushColor(Brush? brush, string label) =>
        brush is SolidColorBrush solid ? solid.Color : throw new InvalidOperationException($"{label} is {brush?.GetType().Name ?? "null"}, expected SolidColorBrush");

    static Border LoadTitleBar(string root)
    {
        var doc = XDocument.Load(Path.Combine(root, "src", "CadenceStudio.App", "MainWindow.xaml"));
        var titleBar = doc.Root!
            .Elements(W + "Border").Single()
            .Element(W + "Grid")!
            .Elements(W + "Border").First();
        var copy = new XElement(titleBar);
        foreach (var attr in doc.Root.Attributes().Where(a => a.IsNamespaceDeclaration))
            copy.SetAttributeValue(attr.Name, attr.Value);

        // Strip code-behind event handlers (Click, MouseLeftButtonDown) for headless XAML load.
        foreach (var el in copy.DescendantsAndSelf())
        {
            foreach (var ev in new[] { "MouseLeftButtonDown", "Click" })
                el.Attribute(ev)?.Remove();
        }

        var markup = Regex.Replace(
            copy.ToString(),
            @"""clr-namespace:(CadenceStudio\.App[\w.]*)""",
            @"""clr-namespace:$1;assembly=CadenceStudio""");
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(markup));
        return (Border)XamlReader.Load(stream, new ParserContext { BaseUri = new Uri("pack://application:,,,/CadenceStudio;component/") });
    }

    static T FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T match && match.Name == name) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = TryFindNamed<T>(VisualTreeHelper.GetChild(root, i), name);
            if (found is not null) return found;
        }
        throw new InvalidOperationException($"Named element '{name}' ({typeof(T).Name}) not found in visual tree.");
    }

    static T? TryFindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is T match && match.Name == name) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = TryFindNamed<T>(VisualTreeHelper.GetChild(root, i), name);
            if (found is not null) return found;
        }
        return null;
    }

    static IEnumerable<TextBlock> AllTextBlocks(DependencyObject root)
    {
        if (root is TextBlock tb) yield return tb;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in AllTextBlocks(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    static void Layout(FrameworkElement element, double width, double height)
    {
        element.Width = width;
        element.Height = height;
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        element.UpdateLayout();
        Pump();
    }

    static Rect BoundsIn(FrameworkElement child, Visual ancestor) =>
        child.TransformToAncestor(ancestor).TransformBounds(new Rect(child.RenderSize));

    static void SavePng(FrameworkElement element, string path)
    {
        var w = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var h = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, w, h));
        bmp.Render(dv);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    internal static void Run(Action<string, Action> check, string root)
    {
        check("Title bar build classification: reliable build-type classification without hardcoded version comparisons", () =>
        {
            var prodCurrent = ProductBuildClassification.Classify(false, false, "stable", "v1.8.1", "1.8.1");
            Require(prodCurrent.Kind == ProductBuildKind.Production && prodCurrent.IsProductionBuild && !prodCurrent.ShowHeaderBuildBadge && prodCurrent.HeaderBuildBadgeText == "" && prodCurrent.AboutStageLabel == "STABLE RELEASE",
                $"unexpected stable release classification: {prodCurrent}");

            // Arbitrary future version on stable channel must classify identically (no version hardcoding).
            var prodFuture = ProductBuildClassification.Classify(false, false, "stable", "v2.4.0", "2.4.0");
            Require(prodFuture.Kind == ProductBuildKind.Production && prodFuture.IsProductionBuild && !prodFuture.ShowHeaderBuildBadge,
                $"arbitrary stable version misclassified: {prodFuture}");

            var debugStable = ProductBuildClassification.Classify(true, false, "stable", "v1.8.1", "1.8.1");
            Require(debugStable.Kind == ProductBuildKind.Debug && !debugStable.IsProductionBuild && debugStable.ShowHeaderBuildBadge && debugStable.HeaderBuildBadgeText == "v1.8.1 · DEBUG" && debugStable.AboutStageLabel == "DEBUG BUILD",
                $"unexpected debug classification: {debugStable}");

            var qualRelease = ProductBuildClassification.Classify(false, true, "stable", "v1.8.1", "1.8.1");
            Require(qualRelease.Kind == ProductBuildKind.Qualification && !qualRelease.IsProductionBuild && qualRelease.ShowHeaderBuildBadge && qualRelease.HeaderBuildBadgeText == "v1.8.1 · QUAL" && qualRelease.AboutStageLabel == "QUALIFICATION BUILD",
                $"unexpected qualification classification: {qualRelease}");

            var qualDebug = ProductBuildClassification.Classify(true, true, "stable", "v1.8.1", "1.8.1");
            Require(qualDebug.Kind == ProductBuildKind.Debug && !qualDebug.IsProductionBuild && qualDebug.ShowHeaderBuildBadge && qualDebug.HeaderBuildBadgeText == "v1.8.1 · QUAL DEBUG" && qualDebug.AboutStageLabel == "QUALIFICATION DEBUG BUILD",
                $"unexpected qualification debug classification: {qualDebug}");

            var devPrerelease = ProductBuildClassification.Classify(false, false, "development", "v1.9.0-dev.1", "1.9.0-dev.1");
            Require(devPrerelease.Kind == ProductBuildKind.Development && !devPrerelease.IsProductionBuild && devPrerelease.ShowHeaderBuildBadge && devPrerelease.HeaderBuildBadgeText == "v1.9.0-dev.1" && devPrerelease.AboutStageLabel == "DEVELOPMENT BUILD",
                $"unexpected dev prerelease classification: {devPrerelease}");

            var devChannelPlain = ProductBuildClassification.Classify(false, false, "development", "v1.9.0", "1.9.0");
            Require(devChannelPlain.Kind == ProductBuildKind.Development && !devChannelPlain.IsProductionBuild && devChannelPlain.ShowHeaderBuildBadge && devChannelPlain.HeaderBuildBadgeText == "v1.9.0 · DEV",
                $"unexpected dev channel classification: {devChannelPlain}");

            var prereleaseOnStableChannel = ProductBuildClassification.Classify(false, false, "stable", "v1.9.0-dev.2", "1.9.0-dev.2");
            Require(prereleaseOnStableChannel.Kind == ProductBuildKind.Development && !prereleaseOnStableChannel.IsProductionBuild && prereleaseOnStableChannel.ShowHeaderBuildBadge,
                "prerelease informational version must never classify as production");

            var unknownChannel = ProductBuildClassification.Classify(false, false, "canary", "v1.9.0", "1.9.0");
            Require(unknownChannel.Kind == ProductBuildKind.Test && !unknownChannel.IsProductionBuild && unknownChannel.ShowHeaderBuildBadge && unknownChannel.AboutStageLabel == "TEST BUILD",
                "unknown channel must fail closed to non-production");

            var current = ProductInfo.Build;
#if DEBUG
            Require(!current.IsProductionBuild && current.ShowHeaderBuildBadge && current.Kind == ProductBuildKind.Debug,
                $"DEBUG build must classify as Debug: {current}");
#else
            if (InstallerUpdateFeedConfiguration.IsQualificationBuild)
                Require(!current.IsProductionBuild && current.ShowHeaderBuildBadge && current.Kind == ProductBuildKind.Qualification,
                    $"qualification Release build must classify as Qualification: {current}");
            else if (ProductInfo.UpdateChannel == "development")
                Require(!current.IsProductionBuild && current.ShowHeaderBuildBadge && current.Kind == ProductBuildKind.Development,
                    $"development Release build must classify as Development: {current}");
            else if (ProductInfo.UpdateChannel == "stable")
                Require(current.IsProductionBuild && !current.ShowHeaderBuildBadge && current.Kind == ProductBuildKind.Production,
                    $"stable Release build must classify as Production: {current}");
#endif
        });

        check("Title bar header: retains icon + CADENCE STUDIO vertically centered, removes AUDIO EXPERIENCE, hides badge in production and shows it in dev/test across all themes and scales", () =>
        {
            var mainXaml = File.ReadAllText(Path.Combine(root, "src", "CadenceStudio.App", "MainWindow.xaml"));
            Require(!mainXaml.Contains("AUDIO EXPERIENCE", StringComparison.OrdinalIgnoreCase),
                "AUDIO EXPERIENCE subtitle must be removed from MainWindow.xaml");

            var titleBar = LoadTitleBar(root);
            var window = new Window { Content = titleBar, ShowActivated = false };
            var errors = new List<string>();
            try
            {
                var icon = FindNamed<Border>(titleBar, "TitleBarAppIconBorder");
                var appName = FindNamed<TextBlock>(titleBar, "TitleBarAppNameText");
                var badge = FindNamed<Border>(titleBar, "TitleBarBuildBadge");
                var badgeText = FindNamed<TextBlock>(titleBar, "TitleBarBuildBadgeText");

                foreach (var isProd in new[] { true, false })
                {
                    titleBar.DataContext = isProd
                        ? new HeaderModel { ShowHeaderBuildBadge = false, HeaderBuildBadgeText = string.Empty }
                        : new HeaderModel { ShowHeaderBuildBadge = true, HeaderBuildBadgeText = $"{ProductInfo.DisplayVersion} · DEBUG" };

                    foreach (var theme in WpfDesignChecks.Themes)
                    {
                        ThemeManager.Apply(theme);
                        foreach (var profile in WpfDesignChecks.Profiles)
                            foreach (var scale in WpfDesignChecks.Scales)
                            {
                                TypographyManager.Apply(profile, scale);
                                Layout(titleBar, 1260, 58);
                                var tag = $"{(isProd ? "prod" : "dev")}/{theme}/{profile}/{scale}";

                                if (appName.Text != "CADENCE STUDIO")
                                    errors.Add($"{tag}: title text '{appName.Text}'");
                                if (AllTextBlocks(titleBar).Any(t => t.Text.Contains("AUDIO EXPERIENCE", StringComparison.OrdinalIgnoreCase)))
                                    errors.Add($"{tag}: AUDIO EXPERIENCE present in visual tree");
                                if (appName.FontWeight != FontWeights.Bold)
                                    errors.Add($"{tag}: FontWeight {appName.FontWeight}");
                                if (appName.FontSize != WpfDesignChecks.ExpectedSize(scale, "PanelTitle"))
                                    errors.Add($"{tag}: FontSize {appName.FontSize}");
                                if (appName.FontFamily.Source != WpfDesignChecks.ExpectedFamily(profile, "Display"))
                                    errors.Add($"{tag}: FontFamily {appName.FontFamily.Source}");
                                if (BrushColor(appName.Foreground, "TitleBarAppNameText.Foreground") != WpfDesignChecks.Expected(theme, "TextPrimary"))
                                    errors.Add($"{tag}: Foreground does not follow theme TextPrimary");

                                var iconRect = BoundsIn(icon, titleBar);
                                var nameRect = BoundsIn(appName, titleBar);
                                var iconMidY = iconRect.Top + iconRect.Height / 2.0;
                                var nameMidY = nameRect.Top + nameRect.Height / 2.0;
                                if (Math.Abs(iconMidY - nameMidY) > 1.5)
                                    errors.Add($"{tag}: title not vertically centered with icon (iconMidY={iconMidY:0.0}, nameMidY={nameMidY:0.0})");
                                if (nameRect.Top < 0 || nameRect.Bottom > 58)
                                    errors.Add($"{tag}: title clipped vertically ({nameRect})");

                                if (isProd)
                                {
                                    if (badge.Visibility != Visibility.Collapsed || badge.ActualWidth > 0)
                                        errors.Add($"{tag}: production build must collapse version badge (vis={badge.Visibility}, w={badge.ActualWidth})");
                                }
                                else
                                {
                                    if (badge.Visibility != Visibility.Visible || badgeText.Text != $"{ProductInfo.DisplayVersion} · DEBUG")
                                        errors.Add($"{tag}: dev/test badge missing or wrong text ('{badgeText.Text}')");
                                    var badgeRect = BoundsIn(badge, titleBar);
                                    var badgeMidY = badgeRect.Top + badgeRect.Height / 2.0;
                                    if (Math.Abs(iconMidY - badgeMidY) > 1.5)
                                        errors.Add($"{tag}: badge not vertically centered with icon (iconMidY={iconMidY:0.0}, badgeMidY={badgeMidY:0.0})");
                                    if (BrushColor(badge.Background, "TitleBarBuildBadge.Background") != WpfDesignChecks.Expected(theme, "SurfaceRaised"))
                                        errors.Add($"{tag}: badge background stale");
                                }
                            }
                    }
                }
            }
            finally { window.Content = null; window.Close(); Restore(); }
            Require(errors.Count == 0, $"{errors.Count} issues: " + string.Join("; ", errors.Take(8)));
        });

        check("About view: retains full version and accurate build classification for the active build", () =>
        {
            var previousProfile = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
            var tempProfile = Directory.CreateTempSubdirectory("CadenceStudio-about-check-").FullName;
            Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", tempProfile);
            Window? window = null;
            try
            {
                var about = new AboutView { DataContext = new HeaderModel { VersionText = ProductInfo.DisplayVersion } };
                window = new Window { Content = about, ShowActivated = false };
                Layout(about, 760, 560);

                var iconImage = FindNamed<Image>(about, "AboutAppIconImage");
                Require(iconImage.Source is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 },
                    $"About application icon failed to load (source={iconImage.Source?.ToString() ?? "null"})");
                var versionBlock = FindNamed<TextBlock>(about, "AboutVersionText");
                var stageBlock = FindNamed<TextBlock>(about, "ReleaseStageText");
                Require(versionBlock.Text == ProductInfo.DisplayVersion, $"About version '{versionBlock.Text}' != '{ProductInfo.DisplayVersion}'");
                Require(stageBlock.Text == ProductInfo.Build.AboutStageLabel, $"About stage '{stageBlock.Text}' != '{ProductInfo.Build.AboutStageLabel}'");
            }
            finally
            {
                if (window is not null) { window.Content = null; window.Close(); }
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", previousProfile);
                try { Directory.Delete(tempProfile, recursive: true); } catch (IOException) { }
                Restore();
            }
        });
    }

    internal static void RenderEvidence(string root, string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        var variantTag = ProductInfo.Build.Kind.ToString().ToLowerInvariant();

        // 1. Real title bar using ProductInfo.Build (actual compiled build behavior) across 3 representative themes.
        var sampleThemes = new[] { AppTheme.DarkMonochrome, AppTheme.OledBlack, AppTheme.AuroraPulse };
        var stack = new StackPanel { Orientation = Orientation.Vertical };
        var hostWindow = new Window { Content = stack, ShowActivated = false };
        try
        {
            foreach (var theme in sampleThemes)
            {
                var bar = LoadTitleBar(root);
                bar.DataContext = new HeaderModel
                {
                    ShowHeaderBuildBadge = ProductInfo.Build.ShowHeaderBuildBadge,
                    HeaderBuildBadgeText = ProductInfo.Build.HeaderBuildBadgeText,
                    VersionText = ProductInfo.DisplayVersion
                };
                var container = new Border { Child = bar, Margin = new Thickness(0, 0, 0, 10) };
                stack.Children.Add(container);
                ThemeManager.Apply(theme);
                TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
                Layout(bar, 1100, 58);
                SavePng(bar, Path.Combine(outputDir, $"titlebar-{variantTag}-{theme}.png"));
            }

            // 2. Build-variant comparison sheet (Production vs Debug vs Qualification vs Development) in DarkMonochrome.
            ThemeManager.Apply(AppTheme.DarkMonochrome);
            TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
            var variants = new[]
            {
                ("production", ProductBuildClassification.Classify(false, false, "stable", ProductInfo.DisplayVersion, ProductInfo.InformationalVersion)),
                ("debug", ProductBuildClassification.Classify(true, false, "stable", ProductInfo.DisplayVersion, ProductInfo.InformationalVersion)),
                ("qualification", ProductBuildClassification.Classify(false, true, "stable", ProductInfo.DisplayVersion, ProductInfo.InformationalVersion)),
                ("development", ProductBuildClassification.Classify(false, false, "development", "v1.9.0-dev.1", "1.9.0-dev.1")),
            };
            var sheet = new StackPanel { Orientation = Orientation.Vertical, Background = (Brush)Application.Current.FindResource("WindowBrush") };
            foreach (var (label, classification) in variants)
            {
                var caption = new TextBlock
                {
                    Text = $"{label.ToUpperInvariant()} — ShowHeaderBuildBadge={classification.ShowHeaderBuildBadge} | AboutStage={classification.AboutStageLabel}",
                    Margin = new Thickness(16, 10, 16, 4),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold
                };
                caption.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
                sheet.Children.Add(caption);

                var bar = LoadTitleBar(root);
                bar.DataContext = new HeaderModel
                {
                    ShowHeaderBuildBadge = classification.ShowHeaderBuildBadge,
                    HeaderBuildBadgeText = classification.HeaderBuildBadgeText,
                    VersionText = ProductInfo.DisplayVersion
                };
                bar.Width = 1100;
                bar.Height = 58;
                sheet.Children.Add(bar);
            }
            hostWindow.Content = sheet;
            Layout(sheet, 1100, 360);
            SavePng(sheet, Path.Combine(outputDir, $"titlebar-variants-sheet-{variantTag}.png"));

            // 3. AboutView in the active compiled build configuration.
            var previousProfile = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
            var tempProfile = Directory.CreateTempSubdirectory("CadenceStudio-about-render-").FullName;
            Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", tempProfile);
            try
            {
                var aboutHost = new Border { Padding = new Thickness(24) };
                aboutHost.SetResourceReference(Border.BackgroundProperty, "WindowBrush");
                aboutHost.Child = new AboutView { DataContext = new HeaderModel { VersionText = ProductInfo.DisplayVersion } };
                hostWindow.Content = aboutHost;
                Layout(aboutHost, 820, 560);
                SavePng(aboutHost, Path.Combine(outputDir, $"about-{variantTag}-DarkMonochrome.png"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", previousProfile);
                try { Directory.Delete(tempProfile, recursive: true); } catch (IOException) { }
            }
        }
        finally { hostWindow.Content = null; hostWindow.Close(); Restore(); }
        Console.WriteLine($"title header evidence written to {outputDir} ({variantTag})");
    }
}
