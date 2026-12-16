using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Models;
using CadenceStudio.Library.M3.Tests;

internal static class LibraryTreeLayoutChecks
{
    internal static void Run(Action<string, Action> check, XDocument source)
    {
        check("Deep library rows fit their viewport with every folder and track action reachable", () =>
        {
            XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var treeSource = source.Descendants(wpf + "TreeView")
                .Single(element => (string?)element.Attribute("ItemsSource") == "{Binding LibraryFolders}");
            var fragment = new XElement(treeSource);
            foreach (var attribute in source.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                fragment.SetAttributeValue(attribute.Name, attribute.Value);
            fragment.SetAttributeValue(XNamespace.Xmlns + "vm",
                "clr-namespace:CadenceStudio.App.ViewModels;assembly=CadenceStudio");
            fragment.SetAttributeValue(XNamespace.Xmlns + "converters", "clr-namespace:CadenceStudio.App.Converters;assembly=CadenceStudio");
            foreach (var element in fragment.Descendants().Where(e => e.Name.NamespaceName == "clr-namespace:CadenceStudio.App.Converters"))
                element.Name = XNamespace.Get("clr-namespace:CadenceStudio.App.Converters;assembly=CadenceStudio") + element.Name.LocalName;
            var scenarios = 0;
            foreach (var width in new[] { 195d, 265d, 395d })
            foreach (var depth in new[] { 0, 2, 5, 20 })
            foreach (var profile in new[] { TypographyProfile.Cadence, TypographyProfile.Clear })
            foreach (var scale in new[] { TextScale.Standard, TextScale.ExtraLarge })
            {
                using var fixture = new Fixture();
                var root = fixture.Music();
                var directory = root;
                for (var level = 0; level <= depth; level++)
                    directory = Path.Combine(directory, depth == 20 ? $"D{level}" : $"Folder-{level}-with-a-deliberately-long-generated-name");
                var track = Track.FromPath(Path.Combine(directory, "generated.mp3")) with
                {
                    Title = "A deliberately long generated title that must not push library actions sideways",
                    TrackNumber = 123
                };
                fixture.Library.Snapshot = new LibrarySnapshot([track], null);
                using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
                var load = vm.InitializeLibraryAsync();
                PumpUntil(() => load.IsCompleted);
                load.GetAwaiter().GetResult();
                TypographyManager.Apply(profile, scale);
                using var reader = fragment.CreateReader();
                var tree = (TreeView)XamlReader.Load(reader);
                tree.DataContext = vm;
                Arrange(tree, width);
                ItemsControl parent = tree;
                var containers = new List<TreeViewItem>();
                for (var level = 0; level <= depth + 1; level++)
                {
                    var item = parent.ItemContainerGenerator.ContainerFromIndex(0) as TreeViewItem ??
                        throw new InvalidOperationException($"Missing generated container at depth {level}");
                    containers.Add(item);
                    item.IsExpanded = true;
                    Arrange(tree, width);
                    parent = item;
                }
                // Reflow the same expanded containers, rather than only testing
                // independently constructed trees at each width.
                Arrange(tree, width + 40);
                Arrange(tree, width);
                var scroll = Descendants<ScrollViewer>(tree).First();
                var viewport = Descendants<ScrollContentPresenter>(scroll).First();
                Save(tree, width, depth, profile, scale);
                Require(scroll.ScrollableWidth <= 0.5,
                    $"Library has {scroll.ScrollableWidth:F1} DIPs of horizontal overflow at width {width}, depth {depth}");
                var buttons = Descendants<Button>(tree).ToArray();
                Require(buttons.Length == containers.Count * 3,
                    $"Expected three retained actions per folder/track, got {buttons.Length} for {containers.Count} containers");
                foreach (var button in buttons)
                {
                    // D3: select the row before entering its narrow inline actions.
                    var owningRow = containers.Single(row => ReferenceEquals(row.Header, button.CommandParameter));
                    owningRow.IsSelected = true;
                    Arrange(tree, width);
                    var bounds = button.TransformToAncestor(viewport).TransformBounds(new Rect(button.RenderSize));
                    Require(button.Visibility == Visibility.Visible && button.ActualWidth >= 24 && button.ActualHeight >= 24 &&
                            bounds.Left >= -0.5 && bounds.Right <= viewport.ActualWidth + 0.5,
                        $"Nested action '{button.ToolTip}' clipped at width {width}, depth {depth}: {bounds}; viewport {viewport.ActualWidth:F1}; " +
                        DescribeAncestors(button, viewport));
                    Require(button.Command is not null && button.Focusable && button.IsTabStop &&
                            button.CommandParameter is LibraryFolderNode or Track,
                        "Nested action lost row targeting, command binding or keyboard properties");
                    var owner = VisualTreeHelper.GetParent(button);
                    while (owner is not null && owner is not TreeViewItem) owner = VisualTreeHelper.GetParent(owner);
                    System.Windows.Input.ICommand expectedCommand = System.Windows.Automation.AutomationProperties.GetName(button) switch
                    {
                        "Add folder branch to queue" => vm.AddLibraryFolderCommand,
                        "Play folder branch" => vm.PlayLibraryFolderCommand,
                        "Add folder branch to selected playlist" => vm.AddLibraryFolderToPlaylistCommand,
                        "Add track to queue" => vm.AddLibraryTrackCommand,
                        "Play track" => vm.PlayLibraryTrackCommand,
                        "Add track to selected playlist" => vm.AddLibraryTrackToPlaylistCommand,
                        _ => throw new InvalidOperationException("Unexpected library action")
                    };
                    Require(ReferenceEquals(button.Command, expectedCommand) && owner is TreeViewItem row &&
                            ReferenceEquals(button.CommandParameter, row.Header),
                        "Action command or exact row-object identity changed");
                }
                Require(fixture.Metadata.Reads == 0 && fixture.Library.ScanCalls == 0,
                    "Tree layout caused metadata reads or a library scan");
                scenarios++;
            }
            Console.WriteLine($"Tree viewport/action scenarios verified: {scenarios}");
        });
    }

    private static string DescribeAncestors(DependencyObject child, DependencyObject stop)
    {
        var descriptions = new List<string>();
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null && parent != stop;
             parent = VisualTreeHelper.GetParent(parent))
            if (parent is FrameworkElement element)
                descriptions.Add($"{parent.GetType().Name}(actual={element.ActualWidth:F1},desired={element.DesiredSize.Width:F1},margin={element.Margin})");
        return string.Join(" / ", descriptions);
    }

    private static void Arrange(FrameworkElement element, double width)
    {
        element.Measure(new Size(width, 12000));
        element.Arrange(new Rect(0, 0, width, 12000));
        element.UpdateLayout();
        PumpFor(TimeSpan.FromMilliseconds(5));
        element.UpdateLayout();
    }

    private static void PumpUntil(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline) PumpFor(TimeSpan.FromMilliseconds(10));
        Require(predicate(), "Tree fixture initialization timed out");
    }

    private static void PumpFor(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Save(TreeView tree, double width, int depth, TypographyProfile profile, TextScale scale)
    {
        var output = Environment.GetEnvironmentVariable("CADENCE_HEADER_TEST_EVIDENCE");
        if (string.IsNullOrEmpty(output) || (depth != 5 && depth != 20) || profile != TypographyProfile.Clear || scale != TextScale.ExtraLarge)
            return;
        Directory.CreateDirectory(output);
        var height = Math.Min(6000, (int)Math.Ceiling(tree.Items.Count == 0 ? 1 : tree.DesiredSize.Height));
        var image = new RenderTargetBitmap((int)width, Math.Max(1, height), 96, 96, PixelFormats.Pbgra32);
        image.Render(tree);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(output, $"tree-depth-{depth}-width-{width}.png"));
        encoder.Save(file);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
