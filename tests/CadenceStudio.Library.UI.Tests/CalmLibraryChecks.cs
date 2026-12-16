using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Enums;
using Track = CadenceStudio.Core.Models.Track;

// The generic Application in LibraryHeaderLayoutChecks loads shipped resources but never
// starts Cadence, constructs a playback service, reads media, or opens a native window.
internal static class CalmLibraryChecks
{
    private static readonly bool[] BooleanStates = [false, true];
    private static readonly string[] SharedStyles = ["CadenceSearchFieldStyle", "CadenceTreeItemStyle", "CadenceQuietIconButtonStyle"];
    private static readonly string[] PlaybackModes = ["playing", "paused", "stopped", "amazon"];
    private static readonly string[] EmptyModes = ["no-roots", "configured-empty", "no-matches", "loading", "scanning", "error"];
    private static readonly double[] WorkspaceWidths = [944d, 1050d, 1628d, 2268d, 3040d];
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    internal static void Run(Action<string, Action> check, XDocument source)
    {
        var evidence = Environment.GetEnvironmentVariable("CADENCE_CALM_EVIDENCE") ?? Path.Combine(Path.GetTempPath(), "CadenceCalmLibrary-" + Guid.NewGuid().ToString("N"));
        Console.WriteLine($"Calm offscreen evidence directory: {evidence}");
        XNamespace w = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        var title = source.Descendants(w + "TextBlock").Single(x => (string?)x.Attribute("Text") == "Music library");
        var fragment = new XElement(title.Ancestors(w + "Border").First());
        foreach (var a in source.Root!.Attributes().Where(a => a.IsNamespaceDeclaration)) fragment.SetAttributeValue(a.Name, a.Value);
        fragment.SetAttributeValue(XNamespace.Xmlns + "vm", "clr-namespace:CadenceStudio.App.ViewModels;assembly=CadenceStudio");
        fragment.SetAttributeValue(XNamespace.Xmlns + "models", "clr-namespace:CadenceStudio.Core.Models;assembly=CadenceStudio.Core");
        fragment.SetAttributeValue(XNamespace.Xmlns + "converters", "clr-namespace:CadenceStudio.App.Converters;assembly=CadenceStudio");
        foreach (var element in fragment.Descendants().Where(e => e.Name.NamespaceName == "clr-namespace:CadenceStudio.App.Converters"))
            element.Name = XNamespace.Get("clr-namespace:CadenceStudio.App.Converters;assembly=CadenceStudio") + element.Name.LocalName;
        check("Calm Library: search is pinned outside every scrolling ancestor", () =>
        {
            var search = fragment.Descendants(w + "TextBox").Single(x => x.Attributes().Any(a => a.Name.LocalName == "Name" && a.Value == "LibrarySearchTextBox"));
            Require(!search.Ancestors(w + "ScrollViewer").Any(), "TD-16: Library search is inside the scrolling controls region");
            Require((string?)search.Attribute("Text") == "{Binding LibrarySearchText, UpdateSourceTrigger=PropertyChanged, Delay=250}", "Search timing/binding changed");
        });
        check("Calm Library: Sources automatic state releases browsing space and preserves manual access", () =>
        {
            var property = typeof(MainWindowViewModel).GetProperty("IsLibrarySourcesOpen");
            Require(property is not null, "Sources presentation state is missing");
            var old = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            var before = key?.GetValue("Cadence Studio");
            using var fixture = new CadenceStudio.Library.M3.Tests.Fixture();
            try
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", fixture.DirectoryPath);
                using var vm = fixture.ViewModel();
                bool Open() => (bool)property!.GetValue(vm)!;
                Require(Open(), "No roots must expose Sources");
                vm.LibraryRoots.Add(@"G:\generated\Music");
                Require(!Open(), "Ordinary browsing must collapse Sources");
                typeof(MainWindowViewModel).GetProperty("IsLibraryScanning")!.SetValue(vm, true);
                Require(Open(), "Scan cancellation must be exposed");
                property!.SetValue(vm, false);
                Require(Open(), "Active scan must not hide cancellation");
                typeof(MainWindowViewModel).GetProperty("IsLibraryScanning")!.SetValue(vm, false);
                Require(!Open(), "Automatic expansion must end after scanning");
                property.SetValue(vm, true); Require(Open(), "Manual Sources access failed");
                property.SetValue(vm, false); Require(!Open(), "Manual collapse failed");
                vm.LibraryRoots.Clear(); Require(Open(), "Last root removal must expose setup");
            }
            finally
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", old);
                Require(Equals(before, key?.GetValue("Cadence Studio")), "Startup Run value changed");
            }
        });
        check("Calm Library: shared row/search/action families resolve from the design system", () =>
        {
            foreach (var name in SharedStyles)
                Require(Application.Current.TryFindResource(name) is Style, $"Missing shared style: {name}");
        });
        check("Calm Library: playback marker uses path, state and source identity", () =>
        {
            var type = typeof(MainWindowViewModel).Assembly.GetType("CadenceStudio.App.Converters.LibraryPlaybackMarkerConverter");
            Require(type is not null, "Playback marker projection is missing");
            var converter = (System.Windows.Data.IMultiValueConverter)Activator.CreateInstance(type!)!;
            var a = new Track { FilePath = @"G:\generated\a.wav", Title = "Duplicate" };
            var b = a with { FilePath = @"G:\generated\b.wav" };
            string Marker(object row, Track? current, PlaybackState state, bool amazon = false) =>
                (string)converter.Convert([row, current!, state, amazon], typeof(string), null!, System.Globalization.CultureInfo.InvariantCulture);
            Require(Marker(a, a, PlaybackState.Playing) == "Playing", "Current local playback not marked");
            Require(Marker(a, a with { FilePath = @"g:\GENERATED\a.wav" }, PlaybackState.Paused) == "Paused", "Paused identity/case handling failed");
            Require(Marker(a, b, PlaybackState.Playing) == "", "Duplicate title falsely marked");
            Require(Marker(a, a, PlaybackState.Stopped) == "" && Marker(a, a, PlaybackState.Faulted) == "", "Stopped/faulted track marked playing");
            Require(Marker(a, a, PlaybackState.Playing, true) == "", "Amazon ownership falsely marked local track");
            Require(Marker(new LibraryFolderNode { Name = "Duplicate", FullPath = a.FilePath }, a, PlaybackState.Playing) == "" && Marker(a, null, PlaybackState.Playing) == "", "Folder/null identity falsely marked");
        });
        check("Calm Library: compact rows retain command identity and context access", () =>
        {
            var folder = fragment.Descendants(w + "HierarchicalDataTemplate").Single();
            var track = fragment.Descendants(w + "DataTemplate").Single(e => ((string?)e.Attribute("DataType"))?.Contains("models:Track", StringComparison.Ordinal) == true);
            Require(folder.Descendants(w + "Grid").First().Attribute("MinHeight")?.Value == "40", "Folder compact row contract missing");
            Require(track.Descendants(w + "Grid").First().Attribute("MinHeight")?.Value == "44", "Track comfortable two-line contract missing");
            foreach (var template in new[] { folder, track })
            {
                var inline = template.Descendants(w + "Button").ToArray();
                var menus = fragment.Descendants(w + "MenuItem").ToArray();
                Require(inline.Length == 3 && menus.Length >= 3, "Each row needs its three inline and context actions");
                Require(inline.All(b => b.Attribute("CommandParameter")?.Value == "{Binding}"), "Exact row parameter changed");
                foreach (var b in inline)
                {
                    var command = b.Attribute("Command")!.Value.Split("DataContext.")[1].Split(',')[0];
                    Require(menus.Any(m => m.Attribute("Command")!.Value.Contains(command, StringComparison.Ordinal)), $"Missing context command {command}");
                }
            }
            Require(fragment.Descendants(w + "MenuItem").Any(m => m.Attribute("Header")?.Value == "Share to Telegram"), "Share action lost");
        });
        check("Calm Library: secondary track text remains one line at narrow widths", () =>
        {
            var track = fragment.Descendants(w + "DataTemplate").Single(e => ((string?)e.Attribute("DataType"))?.Contains("models:Track", StringComparison.Ordinal) == true);
            var secondary = track.Descendants(w + "TextBlock").Single(e => e.Descendants(w + "MultiBinding").Any());
            Require((string?)secondary.Attribute("TextWrapping") == "NoWrap", "Artist/duration wraps into fragments instead of a comfortable second line");
        });
        check("Calm Library: adaptive allocation protects Now Playing and retains queue policy", () =>
        {
            var type = typeof(MainWindowViewModel).Assembly.GetType("CadenceStudio.App.Support.LibraryWorkspaceColumns");
            Require(type is not null, "Testable responsive allocation is missing");
            var method = type!.GetMethod("Calculate")!;
            foreach (var width in WorkspaceWidths)
            {
                var result = method.Invoke(null, [width])!;
                var library = (double)result.GetType().GetField("Item1")!.GetValue(result)!;
                var queue = (double)result.GetType().GetField("Item2")!.GetValue(result)!;
                Require(width - library - queue - 24 >= 360, "Now Playing floor violated");
                Require(Math.Abs(library - Math.Clamp(width * .30, 265, 600)) < .01, "Adaptive Library target differs at supported width");
                Require(Math.Abs(queue - Math.Clamp(width * .220, 235, 300)) < .01, "Queue allocation policy changed");
            }
        });
        check("Calm Library: compact track titles use the reserved action width", () =>
        {
            var track = fragment.Descendants(w + "DataTemplate").Single(e => ((string?)e.Attribute("DataType"))?.Contains("models:Track", StringComparison.Ordinal) == true);
            var titleText = track.Descendants(w + "TextBlock").Single(e => (string?)e.Attribute("Text") == "{Binding Title}");
            Require((string?)titleText.Attribute("Grid.ColumnSpan") == "2", "Compact titles waste hidden-action width and become indistinguishable");
        });
        check("Calm Library: empty copy distinguishes configured roots, activity and recoverable errors", () =>
        {
            using var fixture = new CadenceStudio.Library.M3.Tests.Fixture();
            var old = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            var before = key?.GetValue("Cadence Studio");
            try
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", fixture.DirectoryPath);
                using var vm = fixture.ViewModel();
                Require(vm.LibraryEmptyTitle == "No indexed tracks yet", "No-root state changed unexpectedly");
                vm.LibraryRoots.Add(@"G:\generated\Music");
                Require(vm.LibraryEmptyTitle == "No supported music found", "Configured empty roots are confused with no setup");
                typeof(MainWindowViewModel).GetProperty("IsLibraryScanning")!.SetValue(vm, true);
                Require(vm.LibraryEmptyTitle == "Scanning your music…", "Empty scan activity is not explained");
                typeof(MainWindowViewModel).GetProperty("IsLibraryScanning")!.SetValue(vm, false);
                typeof(MainWindowViewModel).GetMethod("SetLibraryPresentationError", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(vm, [true]);
                Require(vm.LibraryEmptyTitle == "Library needs attention" && vm.LibraryEmptyHint.Length > 0, "Recoverable error lacks useful copy");
                Require(fixture.Metadata.Reads == 0 && fixture.Library.ScanCalls == 0, "Presentation started IO");
            }
            finally
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", old);
                Require(Equals(before, key?.GetValue("Cadence Studio")), "Startup Run value changed");
            }
        });
        check("Calm Library: active scan keeps cancellation, search and 100 DIP browsing viewport", () =>
        {
            var failures = new List<string>();
            foreach (var profile in Enum.GetValues<TypographyProfile>())
            foreach (var scale in Enum.GetValues<TextScale>())
            foreach (var scanning in BooleanStates)
            {
                TypographyManager.Apply(profile, scale);
                using var reader = fragment.CreateReader();
                var card = (Border)XamlReader.Load(reader);
                card.DataContext = new Model { IsLibrarySourcesOpen = true, IsLibraryScanning = scanning };
                card.SetResourceReference(TextElement.FontFamilyProperty, "AppBodyFontFamily");
                card.SetResourceReference(TextElement.FontSizeProperty, "AppBodyFontSize");
                Arrange(card, new Size(275, 328));
                var tree = Descendants<TreeView>(card).Single();
                var viewport = Descendants<ScrollContentPresenter>(tree).First();
                if (viewport.ActualHeight < 100) failures.Add($"{profile}/{scale}/scan={scanning}: tree={viewport.ActualHeight:F2}");
                if (scanning)
                {
                    var cancel = Descendants<Button>(card).Single(b => Equals(b.Content, "Cancel scan"));
                    var bounds = cancel.TransformToAncestor(card).TransformBounds(new Rect(cancel.RenderSize));
                    Require(cancel.Visibility == Visibility.Visible && bounds.Top >= 0 && bounds.Bottom <= 328 && cancel.Command is not null, "Cancellation is unreachable");
                }
            }
            Require(failures.Count == 0, string.Join("\n", failures));
        });
        check("Calm Library: rendered selection, playback transitions, live tokens and state gallery", () =>
        {
            var output = evidence;
            var gallery = Path.Combine(output, "states"); Directory.CreateDirectory(gallery);
            var converter = new CadenceStudio.App.Converters.LibraryRowPresentationConverter();
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            Require(Equals(converter.Convert([212, 200d], typeof(string), "Count", culture), "212") &&
                    Equals(converter.Convert([212, 500d], typeof(string), "Count", culture), "212 tracks") &&
                    Equals(converter.Convert([1, 500d], typeof(string), "Count", culture), "1 track"), "Responsive count/pluralization contract changed");
            var captures = 0;
            foreach (var theme in new[] { AppTheme.DarkMonochrome, AppTheme.OledBlack })
            foreach (var size in new[] { new Size(275, 328), new Size(344, 508), new Size(600, 900) })
            {
                ThemeManager.Apply(theme); TypographyManager.Apply(TypographyProfile.Clear, TextScale.ExtraLarge);
                using var reader = fragment.CreateReader(); var card = (Border)XamlReader.Load(reader);
                var window = new Window { Content = card, ShowActivated = false };
                try
                {
                    var model = new Model();
                    model.CurrentTrack = model.LibraryFolders[0].Children.OfType<Track>().First();
                    model.CurrentPlaybackState = PlaybackState.Playing;
                    card.DataContext = model;
                    card.SetResourceReference(TextElement.FontFamilyProperty, "AppBodyFontFamily");
                    card.SetResourceReference(TextElement.FontSizeProperty, "AppBodyFontSize");
                    card.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
                    ArrangeGallery(card, size);
                    var tree = Descendants<TreeView>(card).Single();
                    var folder = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
                    folder.IsExpanded = true; ArrangeGallery(card, size);
                    var row = (TreeViewItem)folder.ItemContainerGenerator.ContainerFromIndex(0);
                    row.IsSelected = true; ArrangeGallery(card, size);
                    var rowHeight = row.ActualHeight;
                    var actions = Descendants<Button>(row).ToArray();
                    Require(actions.Length == 3 && actions.All(b => b.Visibility == Visibility.Visible && b.Focusable && b.IsTabStop && b.ActualWidth >= 28 && b.ActualHeight >= 28), "Selected row actions lost visibility, size or keyboard entry");
                    Require(Descendants<Grid>(row).Any(g => Equals(g.Tag, "Playing")), "Actual row binding did not mark playback");
                    var shell = (Border)row.Template.FindName("RowShell", row);
                    var rail = (Border)row.Template.FindName("SelectionRail", row);
                    Require(rail.Visibility == Visibility.Visible && ReferenceEquals(rail.Background, Application.Current.FindResource("TextMutedBrush")) &&
                        ReferenceEquals(shell.Background, Application.Current.FindResource("SurfaceHoverBrush")), "Inactive selection did not dim");
                    // The unshown gallery cannot acquire native focus. Exercise the active template state explicitly.
                    var selectionKey = typeof(Selector).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                        .Where(f => f.FieldType == typeof(DependencyPropertyKey)).Select(f => (DependencyPropertyKey)f.GetValue(null)!)
                        .Single(k => k.DependencyProperty == Selector.IsSelectionActiveProperty);
                    row.SetValue(selectionKey, true); ArrangeGallery(card, size);
                    Require(rail.Visibility == Visibility.Visible && ReferenceEquals(rail.Background, Application.Current.FindResource("AccentBrush")), "Active selection lost accent rail");
                    Require(ReferenceEquals(shell.Background, Application.Current.FindResource("AccentSoftBrush")), "Rendered selection does not resolve AccentSoft");
                    // Force read-only state DPs on an unshown tree: this tests actual template
                    // trigger precedence/rendering, NOT native input or focus acceptance.
                    var keys = typeof(UIElement).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)
                        .Where(f => f.FieldType == typeof(DependencyPropertyKey)).Select(f => (DependencyPropertyKey)f.GetValue(null)!).ToArray();
                    var mouseKey = keys.Single(k => k.DependencyProperty == UIElement.IsMouseOverProperty);
                    var focusKey = keys.Single(k => k.DependencyProperty == UIElement.IsKeyboardFocusWithinProperty);
                    row.SetValue(mouseKey, true); row.SetValue(focusKey, true); ArrangeGallery(card, size);
                    Require(ReferenceEquals(shell.Background, Application.Current.FindResource("AccentSoftBrush")), "Hover replaced rendered selection");
                    Require(ReferenceEquals(shell.BorderBrush, Application.Current.FindResource("AccentBrush")), "Rendered focus ring did not resolve AccentBrush");
                    Save(card, size, Path.Combine(gallery, $"{theme}-{size.Width}-forced-selected-hover-focus.png")); captures++;
                    row.IsSelected = false; ArrangeGallery(card, size);
                    Require(actions.All(b => b.Visibility == Visibility.Visible), "Action focus was hidden when selection left the row");
                    row.SetValue(mouseKey, false); row.SetValue(focusKey, false); ArrangeGallery(card, size);
                    var title = Descendants<TextBlock>(row).Single(t => t.Text == model.CurrentTrack!.Title);
                    var subtitle = Descendants<TextBlock>(row).Single(t => BindingOperations.GetMultiBindingExpression(t, TextBlock.TextProperty) is not null);
                    var compact = tree.ActualWidth < 320;
                    Console.WriteLine($"Track text geometry {theme}/{size.Width}: title={title.ActualWidth:F2}, subtitle={subtitle.ActualWidth:F2}, actionsHidden={actions.All(b => b.Visibility == Visibility.Hidden)}");
                    if (compact)
                    {
                        Require(actions.All(b => b.Visibility == Visibility.Hidden), "Unselected compact actions did not hide");
                        Require(subtitle.ActualWidth >= title.ActualWidth - 1, "Hidden row actions unnecessarily reserve artist/duration width");
                    }
                    else Require(Grid.GetColumnSpan(subtitle) == 1, "Wide metadata overlaps visible row actions");
                    Require(Math.Abs(rowHeight - row.ActualHeight) < .1, "Selection changes row height");
                    Save(card, size, Path.Combine(gallery, $"{theme}-{size.Width}-unselected-reclaimed-text.png")); captures++;
                    row.IsSelected = true; ArrangeGallery(card, size);
                    Require(Grid.GetColumnSpan(subtitle) == 1 && actions.All(b => b.Visibility == Visibility.Visible), "Selected metadata covers keyboard-accessible row actions");
                    // The same instantiated card must respond to live resource switching.
                    ThemeManager.Apply(AppTheme.Graphite); TypographyManager.Apply(TypographyProfile.Precision, TextScale.Standard); ArrangeGallery(card, size);
                    Require(ReferenceEquals(shell.Background, Application.Current.FindResource("AccentSoftBrush")), "Live theme switch left stale row selection");
                    ThemeManager.Apply(theme); TypographyManager.Apply(TypographyProfile.Clear, TextScale.ExtraLarge); ArrangeGallery(card, size);
                    foreach (var mode in PlaybackModes)
                    {
                        model.CurrentPlaybackState = mode == "paused" ? PlaybackState.Paused : mode == "stopped" ? PlaybackState.Stopped : PlaybackState.Playing;
                        model.AmazonOwnsMediaKeys = mode == "amazon"; model.NotifyPlayback(); ArrangeGallery(card, size);
                        var expected = mode == "playing" ? "Playing" : mode == "paused" ? "Paused" : "";
                        Require(Descendants<Grid>(row).Any(g => Equals(g.Tag, expected)), "Playback/source transition did not update the rendered marker");
                        Save(card, size, Path.Combine(gallery, $"{theme}-{size.Width}-{mode}.png")); captures++;
                    }
                    foreach (var mode in EmptyModes)
                    {
                        var empty = new Model
                        {
                            LibraryFolders = [], LibraryRoots = mode == "no-roots" ? [] : [@"G:\generated\Music"],
                            IndexedTrackCountText = mode == "no-matches" ? "12 indexed tracks" : "0 indexed tracks", LibraryFolderCountText = "0 top folders",
                            IsLibrarySourcesOpen = mode is "no-roots" or "scanning", IsLibraryLoading = mode == "loading", IsLibraryScanning = mode == "scanning", HasError = mode == "error",
                            IsLibraryFilterActive = mode == "no-matches", CanClearLibrarySearch = mode == "no-matches", LibrarySearchText = mode == "no-matches" ? "absent" : "",
                            LibraryFilterSummaryText = mode == "no-matches" ? "Filtered view · 0 matching tracks" : "",
                            LibraryScanStatus = mode == "loading" ? "Loading generated library index…" : mode == "scanning" ? "Scanning generated fixture · 8 of 12 files" : "Generated source access error — review Sources and retry",
                            LibraryScanFilesProcessed = 8,
                            LibraryEmptyTitle = mode switch { "no-roots" => "No indexed tracks yet", "configured-empty" => "No supported music found", "no-matches" => "No tracks match this search", "loading" => "Loading your library…", "scanning" => "Scanning your music…", _ => "Library needs attention" },
                            LibraryEmptyHint = mode == "no-matches" ? "Clear search to show all indexed tracks." : "Generated state fixture — use the available action to continue."
                        };
                        card.DataContext = empty; ArrangeGallery(card, size);
                        Require(Descendants<TextBlock>(card).Any(t => t.Text == empty.LibraryEmptyTitle), "Empty/loading/error state copy is absent");
                        Save(card, size, Path.Combine(gallery, $"{theme}-{size.Width}-{mode}.png")); captures++;
                    }
                }
                finally { window.Content = null; window.Close(); }
            }
            Console.WriteLine($"Generated offscreen state captures: {captures}; no native windows, audio or scans started by the gallery fixture");
        });
        check("Calm Library: offscreen equivalent-data renders and pinned-search geometry", () =>
        {
            var failures = new List<string>();
            var output = evidence;
            Directory.CreateDirectory(output);
            var metrics = new List<object>();
            foreach (var theme in Enum.GetValues<AppTheme>())
            foreach (var profile in Enum.GetValues<TypographyProfile>())
            foreach (var scale in Enum.GetValues<TextScale>())
            foreach (var size in new[] { new Size(275, 328), new Size(344, 508), new Size(600, 900) })
            {
                ThemeManager.Apply(theme); TypographyManager.Apply(profile, scale);
                using var reader = fragment.CreateReader();
                var card = (Border)XamlReader.Load(reader);
                card.DataContext = new Model();
                card.SetResourceReference(TextElement.FontFamilyProperty, "AppBodyFontFamily");
                card.SetResourceReference(TextElement.FontSizeProperty, "AppBodyFontSize");
                card.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
                card.SetValue(TextElement.FontWeightProperty, FontWeights.Medium);
                Arrange(card, size);
                var tree = Descendants<TreeView>(card).Single();
                var row = (TreeViewItem)tree.ItemContainerGenerator.ContainerFromIndex(0);
                row.IsExpanded = true;
                Arrange(card, size);
                var search = Descendants<TextBox>(card).Single(x => x.Name == "LibrarySearchTextBox");
                foreach (var scroll in Descendants<ScrollViewer>(card)) scroll.ScrollToBottom();
                Arrange(card, size);
                var bounds = search.TransformToAncestor(card).TransformBounds(new Rect(search.RenderSize));
                var viewport = Descendants<ScrollContentPresenter>(tree).First();
                var key = $"{theme}-{profile}-{scale}-{size.Width}x{size.Height}";
                var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
                image.Render(card); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
                using (var file = File.Create(Path.Combine(output, key + ".png"))) encoder.Save(file);
                metrics.Add(new { key, search = bounds.ToString(System.Globalization.CultureInfo.InvariantCulture), treeHeight = viewport.ActualHeight, rowHeight = row.ActualHeight });
                if (bounds.Top < 0 || bounds.Bottom > size.Height || bounds.Width < 50 || viewport.ActualHeight < 100)
                    failures.Add($"{key}: search={bounds}; tree={viewport.ActualHeight:F1}");
            }
            File.WriteAllText(Path.Combine(output, "metrics.json"), System.Text.Json.JsonSerializer.Serialize(metrics, JsonOptions));
            Require(failures.Count == 0, string.Join("\n", failures));
        });
    }
    private static void ArrangeGallery(FrameworkElement card, Size size)
    {
        // Match the established VisualDesign live-switch harness: logical Window host
        // and dispatcher resource invalidation, but never Show or create an HWND.
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Arrange(card, size);
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        card.UpdateLayout();
    }
    private static void Save(FrameworkElement card, Size size, string path)
    {
        var image = new RenderTargetBitmap((int)size.Width, (int)size.Height, 96, 96, PixelFormats.Pbgra32);
        image.Render(card); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
        using var stream = File.Create(path); encoder.Save(stream);
    }
    internal static void Arrange(FrameworkElement e, Size size) { e.Measure(size); e.Arrange(new Rect(size)); e.UpdateLayout(); }
    internal static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    internal static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private sealed class Model : System.ComponentModel.INotifyPropertyChanged
    {
        private readonly ICommand Command = new NoOp();
        public string IndexedTrackCountText { get; init; } = "12 indexed tracks";
        public string LibraryFolderCountText { get; init; } = "1 top folder";
        public string[] LibraryRoots { get; init; } = [@"G:\generated\Music"];
        public string SelectedLibraryRoot { get; set; } = @"G:\generated\Music";
        public LibraryFolderNode[] LibraryFolders { get; init; } = CreateFolders();
        private static LibraryFolderNode[] CreateFolders()
        {
            var folder = new LibraryFolderNode { Name = "Quiet horizons", FullPath = @"G:\generated\Music", TrackCount = 12 };
            for (var i = 1; i <= 12; i++) folder.Children.Add(new Track { FilePath = $@"G:\generated\Music\{i}.wav", Title = i == 1 ? "Blue in Green" : $"Evening light {i}", Artist = "Lumen Ensemble", Duration = TimeSpan.FromSeconds(337), TrackNumber = i });
            return [folder];
        }
        public bool IsLibrarySourcesOpen { get; set; }
        public bool IsLibraryFilterActive { get; init; }
        public bool IsLibraryScanning { get; init; }
        public bool IsLibraryIdle => !IsLibraryScanning;
        public bool IsLibraryLoading { get; init; }
        public bool IsLibraryProgressVisible => IsLibraryScanning || IsLibraryLoading;
        public bool HasError { get; init; }
        public bool IsLibraryStatusVisible => IsLibraryProgressVisible || HasError;
        public bool LibraryScanProgressIsIndeterminate => IsLibraryLoading;
        public double LibraryScanProgressMaximum { get; init; } = 12;
        public double LibraryScanFilesProcessed { get; init; } = 12;
        public string LibraryScanStatus { get; init; } = "Scan complete · 12 files";
        public string LibraryLastScanText { get; init; } = "Last scan Dec 11, 2026";
        public string LibrarySearchText { get; set; } = "";
        public bool CanClearLibrarySearch { get; init; }
        public string LibraryFilterSummaryText { get; init; } = "";
        public string LibraryEmptyTitle { get; init; } = "Your library is empty";
        public string LibraryEmptyHint { get; init; } = "Add a folder to begin.";
        public Track? CurrentTrack { get; set; }
        public PlaybackState CurrentPlaybackState { get; set; } = PlaybackState.Stopped;
        public bool AmazonOwnsMediaKeys { get; set; }
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public void NotifyPlayback()
        {
            PropertyChanged?.Invoke(this, new(nameof(CurrentTrack)));
            PropertyChanged?.Invoke(this, new(nameof(CurrentPlaybackState)));
            PropertyChanged?.Invoke(this, new(nameof(AmazonOwnsMediaKeys)));
        }
        public ICommand ToggleLibrarySourcesCommand => Command;
        public ICommand AddLibraryRootCommand => Command;
        public ICommand ScanLibraryCommand => Command;
        public ICommand CancelLibraryScanCommand => Command;
        public ICommand ClearLibrarySearchCommand => Command;
        public ICommand RemoveLibraryRootCommand => Command;
        public ICommand AddLibraryFolderCommand => Command;
        public ICommand PlayLibraryFolderCommand => Command;
        public ICommand AddLibraryFolderToPlaylistCommand => Command;
        public ICommand AddLibraryTrackCommand => Command;
        public ICommand PlayLibraryTrackCommand => Command;
        public ICommand AddLibraryTrackToPlaylistCommand => Command;
        public ICommand ShareTrackToTelegramCommand => Command;
    }
    private sealed class NoOp : ICommand
    {
        public bool CanExecute(object? p) => true;
        public void Execute(object? p) { }
        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}
