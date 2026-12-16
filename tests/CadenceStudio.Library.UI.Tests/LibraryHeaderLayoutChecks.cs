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
    internal static void Run(Action<string, Action> check, bool searchOnly = false, bool treeOnly = false, bool statusOnly = false, bool finiteCardOnly = false, bool calmOnly = false, bool keyboardOnly = false)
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
                if (keyboardOnly)
                {
                    LibraryKeyboardRoutingChecks.Run(check, sourceRoot);
                    return;
                }
                if (calmOnly)
                {
                    CalmLibraryChecks.Run(check, source);
                    return;
                }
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

                // Scan/Cancel moved into Sources and the pinned activity line (D1).
                // This retained header case now protects the single Sources target's geometry.
                check("Sources retains the same action bounds when scan state changes", () =>
                {
                    TypographyManager.Apply(TypographyProfile.Clear, TextScale.ExtraLarge);
                    var model = new HeaderModel();
                    var header = LoadHeader(fragment, model, 195);
                    var button = Descendants<Button>(header).Single();
                    var before = button.TransformToAncestor(header).TransformBounds(new Rect(button.RenderSize));
                    model.IsLibraryScanning = true; Arrange(header, 195); AssertFits(header, model, 195);
                    var after = button.TransformToAncestor(header).TransformBounds(new Rect(button.RenderSize));
                    Require(before == after, "Sources target moved during scan transition");
                });
                LibrarySearchLayoutChecks.Run(check, source);
                LibraryTreeLayoutChecks.Run(check, source);
                LibraryStatusLayoutChecks.Run(check, source);
                LibraryFiniteCardLayoutChecks.Run(check, source);
                CalmLibraryChecks.Run(check, source);
                LibraryKeyboardRoutingChecks.Run(check, sourceRoot);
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
        var texts = Descendants<TextBlock>(header).Where(t => !InsideButton(t, header)).ToArray();
        foreach (var text in texts)
        {
            var bounds = text.TransformToAncestor(header).TransformBounds(new Rect(text.RenderSize));
            Require(bounds.Left >= -.5 && bounds.Right <= width + .5, "Header text overflows");
            var natural = MeasureText(text);
            Require((natural.Width <= text.ActualWidth + .5 || text.TextTrimming == TextTrimming.CharacterEllipsis) && natural.Height <= text.ActualHeight + .5, "Header text clips without intentional trimming");
            Require(text.FontWeight >= FontWeights.Medium, "Header text weight was reduced");
        }
        var button = Descendants<Button>(header).Single();
        var rect = button.TransformToAncestor(header).TransformBounds(new Rect(button.RenderSize));
        Require(rect.Left >= 0 && rect.Right <= width + .5 && rect.Height >= 28 && rect.Width >= 28, "Sources target clips or is undersized");
        Require(button.Focusable && button.IsTabStop && button.IsEnabled && button.Command is not null, "Sources lost keyboard/command access");
        Require(System.Windows.Automation.AutomationProperties.GetName(button) == "Library sources", "Sources accessible name changed");
        foreach (var text in texts)
        {
            var bounds = text.TransformToAncestor(header).TransformBounds(new Rect(text.RenderSize));
            var overlap = Rect.Intersect(bounds, rect);
            Require(overlap.IsEmpty || overlap.Width < .5 || overlap.Height < .5, "Sources overlaps header text");
        }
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
        public ICommand ToggleLibrarySourcesCommand { get; } = new TestCommand();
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
