using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;

internal static class LibraryHeaderLayoutChecks
{
    internal static void Run(Action<string, Action> check, bool searchOnly = false, bool treeOnly = false, bool statusOnly = false, bool finiteCardOnly = false)
    {
        Exception? setupError = null;
        var thread = new Thread(() =>
        {
            Application? application = null;
            try
            {
                // A generic test Application loads actual styles without Cadence's
                // startup, profile, playback, single-instance or update side effects.
                application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var sourceRoot = FindSourceRoot();
                XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
                var appSource = XDocument.Load(Path.Combine(sourceRoot, "src/CadenceStudio.App/App.xaml"));
                foreach (var dictionary in appSource.Descendants(wpf + "ResourceDictionary")
                             .Where(element => element.Attribute("Source") is not null))
                {
                    application.Resources.MergedDictionaries.Add(new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/CadenceStudio;component/" +
                                         dictionary.Attribute("Source")!.Value)
                    });
                }
                application.Resources["BooleanToVisibilityConverter"] = new BooleanToVisibilityConverter();
                application.Resources["LibraryRowWidthConverter"] = new CadenceStudio.App.Converters.LibraryRowWidthConverter();

                var source = XDocument.Load(Path.Combine(sourceRoot, "src/CadenceStudio.App/MainWindow.xaml"));
                if (finiteCardOnly)
                {
                    LibraryFiniteCardLayoutChecks.Run(check, source);
                    return;
                }
                if (statusOnly)
                {
                    LibraryStatusLayoutChecks.Run(check, source);
                    return;
                }
                if (treeOnly)
                {
                    LibraryTreeLayoutChecks.Run(check, source);
                    return;
                }
                if (searchOnly)
                {
                    LibrarySearchLayoutChecks.Run(check, source);
                    return;
                }
                var title = source.Descendants(wpf + "TextBlock")
                    .Single(element => (string?)element.Attribute("Text") == "Music library");
                var fragment = new XElement(title.Parent!.Parent!);
                foreach (var attribute in source.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                    fragment.SetAttributeValue(attribute.Name, attribute.Value);

                check("Library header text and actions fit narrow, large-type and scanning layouts", () =>
                {
                    var scenarios = 0;
                    foreach (var profile in Enum.GetValues<TypographyProfile>())
                    foreach (var scale in Enum.GetValues<TextScale>())
                    foreach (var width in new[] { 195d, 225d, 300d, 395d })
                    foreach (var scanning in new[] { false, true })
                    {
                        TypographyManager.Apply(profile, scale);
                        var model = new HeaderModel { IsLibraryScanning = scanning };
                        var header = LoadHeader(fragment, model, width);
                        SaveRender(header, profile, scale, width, scanning);
                        AssertFits(header, model, width);
                        scenarios++;
                    }
                    Console.WriteLine($"Header measure/arrange scenarios verified: {scenarios}");
                });

                check("Scan and Cancel retain the same action bounds when scan state changes", () =>
                {
                    TypographyManager.Apply(TypographyProfile.Clear, TextScale.ExtraLarge);
                    var model = new HeaderModel();
                    var header = LoadHeader(fragment, model, 195);
                    var buttons = Descendants<Button>(header).ToArray();
                    var scan = buttons.Single(button => Equals(button.Content, "Scan"));
                    var cancel = buttons.Single(button => Equals(button.Content, "Cancel scan"));
                    var before = scan.TransformToAncestor(header).TransformBounds(new Rect(scan.RenderSize));
                    model.IsLibraryScanning = true;
                    Arrange(header, 195);
                    AssertFits(header, model, 195);
                    var after = cancel.TransformToAncestor(header).TransformBounds(new Rect(cancel.RenderSize));
                    Require(Math.Abs(before.X - after.X) < 0.1 && Math.Abs(before.Y - after.Y) < 0.1 &&
                            Math.Abs(before.Width - after.Width) < 0.1 && Math.Abs(before.Height - after.Height) < 0.1,
                        $"Action bounds moved from {before} to {after}");
                    model.IsLibraryScanning = false;
                    Arrange(header, 195);
                    AssertFits(header, model, 195);
                    Require(scan.Visibility == Visibility.Visible && cancel.Visibility != Visibility.Visible,
                        "Idle state did not restore the Scan action");
                });
                LibrarySearchLayoutChecks.Run(check, source);
                LibraryTreeLayoutChecks.Run(check, source);
                LibraryStatusLayoutChecks.Run(check, source);
                LibraryFiniteCardLayoutChecks.Run(check, source);
            }
            catch (Exception error) { setupError = error; }
            finally { application?.Shutdown(); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (setupError is not null)
            check("Library header WPF harness setup", () => ExceptionDispatchInfo.Capture(setupError).Throw());
    }

    private static Grid LoadHeader(XElement fragment, HeaderModel model, double width)
    {
        using var reader = fragment.CreateReader();
        var header = (Grid)XamlReader.Load(reader);
        header.DataContext = model;
        Arrange(header, width);
        return header;
    }

    private static void Arrange(FrameworkElement header, double width)
    {
        header.Measure(new Size(width, double.PositiveInfinity));
        header.Arrange(new Rect(0, 0, width, header.DesiredSize.Height));
        header.UpdateLayout();
    }

    private static void AssertFits(Grid header, HeaderModel model, double width)
    {
        var textBounds = new List<Rect>();
        foreach (var text in Descendants<TextBlock>(header).Where(text => !InsideButton(text, header)))
        {
            var rectangle = text.TransformToAncestor(header).TransformBounds(new Rect(text.RenderSize));
            Require(rectangle.Left >= -0.5 && rectangle.Right <= width + 0.5,
                $"Header text '{text.Text}' overflows its viewport: {rectangle}, width {width}");
            textBounds.Add(rectangle);
            var measured = MeasureText(text);
            Require(measured.Width <= text.ActualWidth + 0.5 &&
                    measured.Height <= text.ActualHeight + 0.5,
                $"Clipped '{text.Text}': needs {measured.Width:F1}x{measured.Height:F1}, " +
                $"has {text.ActualWidth:F1}x{text.ActualHeight:F1}, header {width} DIPs");
            Require(text.FontWeight.ToOpenTypeWeight() >= FontWeights.Medium.ToOpenTypeWeight(),
                "Header text became lighter than Medium");
        }
        var visible = Descendants<Button>(header).Where(button => button.Visibility == Visibility.Visible).ToArray();
        Require(visible.Length == 2, "Exactly Root and the active scan action must be visible");
        var bounds = new List<Rect>();
        foreach (var button in visible)
        {
            var rectangle = button.TransformToAncestor(header).TransformBounds(new Rect(button.RenderSize));
            Require(rectangle.Left >= -0.5 && rectangle.Right <= width + 0.5 && rectangle.Height >= 32,
                $"Action '{button.Content}' lies outside header: {rectangle}, width {width}");
            Require(!textBounds.Any(other => Rect.Intersect(other, rectangle).Width > 0.5 &&
                                             Rect.Intersect(other, rectangle).Height > 0.5),
                $"Action '{button.Content}' overlaps header text");
            Require(button.Focusable && button.IsTabStop && button.IsEnabled && button.Command is not null,
                $"Action '{button.Content}' lost keyboard or command access");
            var caption = Descendants<TextBlock>(button).Single();
            var formatted = MeasureText(caption);
            Require(formatted.Width <= caption.ActualWidth + 0.5,
                $"Action caption '{button.Content}' is clipped: needs {formatted.Width:F1}, has {caption.ActualWidth:F1}");
            Require(!bounds.Any(other => Rect.Intersect(other, rectangle).Width > 0.5 &&
                                        Rect.Intersect(other, rectangle).Height > 0.5), "Header actions overlap");
            bounds.Add(rectangle);
        }
        Require(visible.Any(button => Equals(button.Content, model.IsLibraryScanning ? "Cancel scan" : "Scan")),
            "The active scan action is incorrect");
    }

    private static bool InsideButton(DependencyObject element, DependencyObject header)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null && parent != header;
             parent = VisualTreeHelper.GetParent(parent))
            if (parent is Button) return true;
        return false;
    }

    private static Size MeasureText(TextBlock text)
    {
        // Match WPF's actual display-formatting mode rather than approximate glyph
        // sizes with FormattedText; detached visuals do not report IsVisible.
        var probe = new TextBlock
        {
            Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize,
            FontWeight = text.FontWeight, FontStyle = text.FontStyle, FontStretch = text.FontStretch,
            FlowDirection = text.FlowDirection, TextWrapping = text.TextWrapping
        };
        TextOptions.SetTextFormattingMode(probe, TextOptions.GetTextFormattingMode(text));
        probe.Measure(new Size(text.TextWrapping == TextWrapping.NoWrap
            ? double.PositiveInfinity : Math.Max(0.1, text.ActualWidth), double.PositiveInfinity));
        return probe.DesiredSize;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T matching) yield return matching;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static string FindSourceRoot()
    {
        var configuredRoot = Environment.GetEnvironmentVariable("CADENCE_UI_TEST_SOURCE_ROOT");

        if (!string.IsNullOrWhiteSpace(configuredRoot))
        {
            if (!Path.IsPathFullyQualified(configuredRoot))
                throw new InvalidOperationException("UI test source root must be fully qualified.");

            var root = Path.GetFullPath(configuredRoot);

            if (!File.Exists(Path.Combine(root, "src/CadenceStudio.App/MainWindow.xaml")))
                throw new InvalidOperationException("Configured UI test source root is invalid.");

            return root;
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src/CadenceStudio.App/MainWindow.xaml")))
                return directory.FullName;
        throw new InvalidOperationException("Header layout tests require the source tree containing the built test project.");
    }

    private static void SaveRender(Grid header, TypographyProfile profile, TextScale scale, double width, bool scanning)
    {
        var output = Environment.GetEnvironmentVariable("CADENCE_HEADER_TEST_EVIDENCE");
        if (string.IsNullOrWhiteSpace(output) || profile != TypographyProfile.Clear ||
            scale != TextScale.ExtraLarge || width != 195) return;
        Directory.CreateDirectory(output);
        var image = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(header.ActualHeight),
            96, 96, PixelFormats.Pbgra32);
        image.Render(header);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(output, scanning ? "header-cancel.png" : "header-idle.png"));
        encoder.Save(file);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class HeaderModel : INotifyPropertyChanged
    {
        private bool _scanning;
        public string IndexedTrackCountText => "41245 indexed tracks";
        public string LibraryFolderCountText => "16 top folders";
        public bool IsLibraryIdle => !_scanning;
        public bool IsLibraryScanning
        {
            get => _scanning;
            set
            {
                _scanning = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLibraryScanning)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLibraryIdle)));
            }
        }
        public ICommand AddLibraryRootCommand { get; } = new TestCommand();
        public ICommand ScanLibraryCommand { get; } = new TestCommand();
        public ICommand CancelLibraryScanCommand { get; } = new TestCommand();
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class TestCommand : ICommand
    {
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}
