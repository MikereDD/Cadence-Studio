using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Enums;

internal static class LibraryFiniteCardLayoutChecks
{
    internal static void Run(Action<string, Action> check, XDocument source)
    {
        check("Whole finite-height Library card retains a full tree row and reachable controls", () =>
        {
            XNamespace w = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var title = source.Descendants(w + "TextBlock").Single(x => (string?)x.Attribute("Text") == "Music library");
            var fragment = new XElement(title.Ancestors(w + "Border").First());
            foreach (var attribute in source.Root!.Attributes().Where(x => x.IsNamespaceDeclaration))
                fragment.SetAttributeValue(attribute.Name, attribute.Value);
            fragment.SetAttributeValue(XNamespace.Xmlns + "vm", "clr-namespace:CadenceStudio.App.ViewModels;assembly=CadenceStudio");
            var count = 0;
            var minimumViewport = double.PositiveInfinity;
            foreach (var profile in Enum.GetValues<TypographyProfile>())
            foreach (var scale in Enum.GetValues<TextScale>())
            foreach (var height in new[] { 328d, 600d })
            foreach (var filtered in new[] { false, true })
            foreach (var scanning in new[] { false, true })
            {
                TypographyManager.Apply(profile, scale);
                using var reader = fragment.CreateReader();
                var card = (Border)XamlReader.Load(reader);
                var model = new CardModel { IsLibraryFilterActive = filtered, IsLibraryScanning = scanning,
                    LibrarySearchText = filtered ? "generated" : "" };
                card.DataContext = model;
                card.SetResourceReference(TextElement.FontFamilyProperty, "AppBodyFontFamily");
                card.SetResourceReference(TextElement.FontSizeProperty, "AppBodyFontSize");
                card.SetValue(TextElement.FontWeightProperty, FontWeights.Medium);
                // Exercise the same controls and binding cap through a resize cycle.
                Arrange(card, height + 160);
                Arrange(card, height);
                var tree = Descendants<TreeView>(card).Single();
                var viewport = Descendants<ScrollContentPresenter>(tree).First();
                var first = (TreeViewItem?)tree.ItemContainerGenerator.ContainerFromIndex(0);
                Require(first is not null && first.ActualHeight > 24, "Expected a real generated folder row");
                Save(card, height, profile, scale, filtered, scanning);
                Require(viewport.ActualHeight >= first!.ActualHeight + 1,
                    $"Finite card 250x{height} ({profile}/{scale}, filter={filtered}, scan={scanning}) starves tree: " +
                    $"viewport {viewport.ActualWidth:F1}x{viewport.ActualHeight:F1}, row height {first.ActualHeight:F1}");
                Require(Descendants<ScrollViewer>(tree).First().ScrollableWidth <= 0.5,
                    "Finite-card tree introduced horizontal scrolling");
                var controls = Descendants<ScrollViewer>(card).Single(x => x.Name == "LibraryControlsScroll");
                var controlsViewport = Descendants<ScrollContentPresenter>(controls).First();
                Require(controls.ScrollableWidth <= 0.5 && controlsViewport.ActualHeight > 32,
                    "Controls area must retain a usable vertically scrollable viewport");
                var targets = Descendants<Button>(controls).Where(b => b.Visibility == Visibility.Visible).Cast<FrameworkElement>()
                    .Concat(Descendants<TextBox>(controls))
                    .Concat(Descendants<ListBox>(controls))
                    .Concat(Descendants<TextBlock>(controls).Where(t => t.Text == model.LibraryScanStatus ||
                        (filtered && t.Text == model.LibraryFilterSummaryText)))
                    .ToArray();
                Require(targets.OfType<Button>().Count() == (filtered ? 3 : 2), "Required toolbar buttons were hidden or added");
                foreach (var target in targets)
                {
                    if (target is ListBox list)
                    {
                        var item = (ListBoxItem?)list.ItemContainerGenerator.ContainerFromIndex(0);
                        Require(list.Focusable && list.IsEnabled && item is { Focusable: true, IsTabStop: true, IsEnabled: true },
                            "Root list lost its native item-based keyboard entry");
                    }
                    else if (target is Control control)
                        Require(control.Focusable && control.IsTabStop && control.IsEnabled,
                            $"Required {control.GetType().Name} lost keyboard properties: Focusable={control.Focusable}, IsTabStop={control.IsTabStop}, Enabled={control.IsEnabled}");
                    if (target is Button button) Require(button.Command is not null, "Required button lost its command");
                    controls.ScrollToVerticalOffset(0); Pump();
                    target.BringIntoView(); Pump();
                    var bounds = target.TransformToAncestor(controlsViewport).TransformBounds(new Rect(target.RenderSize));
                    Require(bounds.Top >= -0.5 && bounds.Bottom <= controlsViewport.ActualHeight + 0.5,
                        $"Control/status '{target.GetType().Name}' cannot be brought into controls viewport: {bounds}; viewport height {controlsViewport.ActualHeight:F1}");
                    Require(bounds.Left >= -0.5 && bounds.Right <= controlsViewport.ActualWidth + 0.5,
                        "Required toolbar control overflows horizontally");
                }
                var remove = Descendants<Button>(card).Single(b => Equals(b.Content, "Remove root"));
                var removeBounds = remove.TransformToAncestor(card).TransformBounds(new Rect(remove.RenderSize));
                var treeBounds = tree.TransformToAncestor(card).TransformBounds(new Rect(tree.RenderSize));
                Require(removeBounds.Bottom <= height + 0.5 && treeBounds.Bottom <= removeBounds.Top + 0.5,
                    "Tree or retained footer control extends beyond the finite card");
                Require(Descendants<TextBlock>(card).Where(t => t.Text == "Music library").All(t => t.FontWeight >= FontWeights.Medium),
                    "Card title typography was reduced");
                if (height == 600 && profile == TypographyProfile.Cadence && scale == TextScale.Standard && !filtered && !scanning)
                    Require(controls.ScrollableHeight <= 0.5, "Roomy standard card unnecessarily scrolls its controls");
                minimumViewport = Math.Min(minimumViewport, viewport.ActualHeight);
                count++;
            }
            Console.WriteLine($"Finite whole-card scenarios verified: {count}; minimum tree viewport height: {minimumViewport:F1} DIPs");
        });
    }

    private static void Arrange(FrameworkElement card, double height)
    {
        card.Measure(new Size(250, height)); card.Arrange(new Rect(0, 0, 250, height)); card.UpdateLayout();
        Pump(); card.UpdateLayout();
    }
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(5) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start(); Dispatcher.PushFrame(frame);
    }
    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T result) yield return result;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static void Save(Border card, double height, TypographyProfile profile, TextScale scale, bool filtered, bool scanning)
    {
        var output = Environment.GetEnvironmentVariable("CADENCE_HEADER_TEST_EVIDENCE");
        if (string.IsNullOrEmpty(output) || profile != TypographyProfile.Cadence || scale != TextScale.Standard) return;
        Directory.CreateDirectory(output);
        var image = new RenderTargetBitmap(250, (int)height, 96, 96, PixelFormats.Pbgra32); image.Render(card);
        var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(output, $"finite-card-{height}-filter-{filtered}-scan-{scanning}.png")); png.Save(file);
    }
    private static void Require(bool condition, string message)
    { if (!condition) throw new InvalidOperationException(message); }

    private sealed class CardModel
    {
        private static readonly ICommand Command = new NoOpCommand();
        public string IndexedTrackCountText => "297 indexed tracks";
        public string LibraryFolderCountText => "2 top folders";
        public string[] LibraryRoots { get; } = [@"G:\generated\Library-A-generated", @"G:\generated\Library-B-generated"];
        public string SelectedLibraryRoot { get; set; } = @"G:\generated\Library-A-generated";
        public LibraryFolderNode[] LibraryFolders { get; } =
        [new() { Name = "Library-A-generated", FullPath = @"G:\generated\Library-A-generated", TrackCount = 289, FolderCount = 13 },
         new() { Name = "Library-B-generated", FullPath = @"G:\generated\Library-B-generated", TrackCount = 8, FolderCount = 1 }];
        public bool IsLibraryFilterActive { get; init; }
        public bool IsLibraryScanning { get; init; }
        public bool IsLibraryIdle => !IsLibraryScanning;
        public bool IsLibraryProgressVisible => IsLibraryScanning;
        public bool LibraryScanProgressIsIndeterminate => IsLibraryScanning;
        public double LibraryScanProgressMaximum => 297;
        public double LibraryScanFilesProcessed => 100;
        public string LibraryScanStatus => IsLibraryScanning ? "Indexing generated music files…" : "Scan complete • 297 files";
        public string LibraryLastScanText => "Last scan: Nov 21, 2026";
        public string LibrarySearchText { get; set; } = "generated";
        public bool CanClearLibrarySearch => IsLibraryFilterActive;
        public string LibraryFilterSummaryText => "Filter active • 1 matching track of 297 indexed tracks • 1 matching top folder of 2 total";
        public ICommand AddLibraryRootCommand => Command;
        public ICommand ScanLibraryCommand => Command;
        public ICommand CancelLibraryScanCommand => Command;
        public ICommand ClearLibrarySearchCommand => Command;
        public ICommand RemoveLibraryRootCommand => Command;
        public ICommand AddLibraryFolderCommand => Command;
        public ICommand PlayLibraryFolderCommand => Command;
        public ICommand AddLibraryFolderToPlaylistCommand => Command;
    }
    private sealed class NoOpCommand : ICommand
    {
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
        public event EventHandler? CanExecuteChanged { add { } remove { } }
    }
}
