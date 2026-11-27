using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Models;
using CadenceStudio.Library.M3.Tests;

internal static class LibrarySearchLayoutChecks
{
    internal static void Run(Action<string, Action> check, XDocument source)
    {
        check("Actual search controls show matching state and Clear cancels a pending delayed query", () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            fixture.Library.Snapshot = new LibrarySnapshot([
                Track.FromPath(Path.Combine(root, "Country", "one.mp3")) with { Title = "Needle" },
                Track.FromPath(Path.Combine(root, "Rock", "two.mp3"))], null);
            using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
            var load = vm.InitializeLibraryAsync();
            PumpUntil(() => load.IsCompleted);
            load.GetAwaiter().GetResult();
            XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
            var inputSource = source.Descendants(wpf + "TextBox")
                .Single(element => (string?)element.Attribute(x + "Name") == "LibrarySearchTextBox");
            var panel = inputSource.Ancestors(wpf + "Border").First();
            var fragment = new XElement(panel);
            foreach (var attribute in source.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                fragment.SetAttributeValue(attribute.Name, attribute.Value);
            using var reader = fragment.CreateReader();
            var control = (Border)XamlReader.Load(reader);
            var host = new Grid { DataContext = vm };
            host.Children.Add(control);
            TypographyManager.Apply(TypographyProfile.Clear, TextScale.ExtraLarge);
            Arrange(host);
            var input = Descendants<TextBox>(host).Single();
            var clear = Descendants<Button>(host).SingleOrDefault(button => Equals(button.Content, "Clear")) ??
                throw new InvalidOperationException("Visible Clear Search action is missing from the actual search XAML");
            Require(clear.Visibility == Visibility.Collapsed, "Empty search exposes an unnecessary Clear action");
            input.SetCurrentValue(TextBox.TextProperty, "Needle");
            PumpUntil(() => vm.LibrarySearchText == "Needle");
            Arrange(host);
            Require(clear.Visibility == Visibility.Visible && clear.Command?.CanExecute(clear.CommandParameter) == true &&
                    clear.Focusable && clear.IsTabStop, "Clear is not bound, visible, enabled or keyboard-accessible");
            Require(Descendants<TextBlock>(host).Any(text => text.Text.Contains("Filtered view", StringComparison.Ordinal)),
                "Filter indicator/matching count is absent from actual search control");
            var rectangle = clear.TransformToAncestor(host).TransformBounds(new Rect(clear.RenderSize));
            Require(rectangle.Left >= 0 && rectangle.Right <= 195 && clear.ActualHeight >= 28,
                "Clear action lies outside the narrow search viewport");
            Save(host, "search-filtered.png");
            input.SetCurrentValue(TextBox.TextProperty, "no-such-track");
            // Execute before the 250-ms source update. The delayed input must not
            // reapply a stale query after the command clears the bound source.
            clear.Command!.Execute(clear.CommandParameter);
            PumpUntil(() => input.Text.Length == 0);
            PumpFor(TimeSpan.FromMilliseconds(350));
            Arrange(host);
            Require(vm.LibrarySearchText.Length == 0 && input.Text.Length == 0 && vm.LibraryFolders.Count == 2 &&
                    clear.Visibility == Visibility.Collapsed, "Delayed input undid Clear or the view did not restore");
            Save(host, "search-cleared.png");
            Require(fixture.Metadata.Reads == 0 && fixture.Library.ScanCalls == 0,
                "Search control caused metadata reads or a library scan");
        });

        check("Actual empty-view copy distinguishes no matches from an empty index", () =>
        {
            XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var panel = source.Descendants(wpf + "StackPanel").Single(element =>
                element.Elements(wpf + "StackPanel.Style").Descendants(wpf + "DataTrigger")
                    .Any(trigger => (string?)trigger.Attribute("Binding") == "{Binding LibraryFolders.Count}"));
            var fragment = new XElement(panel);
            foreach (var attribute in source.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                fragment.SetAttributeValue(attribute.Name, attribute.Value);
            using var fixture = new Fixture();
            var root = fixture.Music();
            fixture.Library.Snapshot = new LibrarySnapshot([
                Track.FromPath(Path.Combine(root, "Country", "one.mp3"))], null);
            using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
            var load = vm.InitializeLibraryAsync();
            PumpUntil(() => load.IsCompleted);
            load.GetAwaiter().GetResult();
            using var reader = fragment.CreateReader();
            var control = (StackPanel)XamlReader.Load(reader);
            control.DataContext = vm;
            vm.LibrarySearchText = "no-such-generated-track";
            PumpFor(TimeSpan.FromMilliseconds(20));
            Arrange(control);
            Require(Descendants<TextBlock>(control).Any(text => text.Text == "No tracks match this search") &&
                    Descendants<TextBlock>(control).Any(text => text.Text == "Clear search to show all indexed tracks."),
                $"Actual empty view does not explain filtering: expected {vm.LibraryEmptyTitle}; " +
                $"rendered [{string.Join(" | ", Descendants<TextBlock>(control).Select(text => text.Text))}], visibility {control.Visibility}");
            Save(control, "empty-filtered.png");
            using var emptyFixture = new Fixture();
            using var emptyVm = emptyFixture.ViewModel();
            var emptyLoad = emptyVm.InitializeLibraryAsync();
            PumpUntil(() => emptyLoad.IsCompleted);
            emptyLoad.GetAwaiter().GetResult();
            control.DataContext = emptyVm;
            PumpFor(TimeSpan.FromMilliseconds(20));
            Arrange(control);
            Require(Descendants<TextBlock>(control).Any(text => text.Text == "No indexed tracks yet"),
                "An empty index is confused with zero search matches");
            Require(fixture.Library.ScanCalls == 0 && emptyFixture.Library.ScanCalls == 0,
                "Empty-view presentation triggered a scan");
            Save(control, "empty-index.png");
        });
    }

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(195, double.PositiveInfinity));
        element.Arrange(new Rect(0, 0, 195, element.DesiredSize.Height));
        element.UpdateLayout();
    }

    private static void PumpUntil(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline) PumpFor(TimeSpan.FromMilliseconds(10));
        Require(predicate(), "Timed out waiting for actual WPF binding/initialization");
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
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T value) yield return value;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Save(FrameworkElement host, string name)
    {
        var directory = Environment.GetEnvironmentVariable("CADENCE_HEADER_TEST_EVIDENCE");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        var image = new RenderTargetBitmap(195, (int)Math.Ceiling(host.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        image.Render(host);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        using var file = File.Create(Path.Combine(directory, name));
        encoder.Save(file);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
