using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using CadenceStudio.Core.Models;
using CadenceStudio.Library.M3.Tests;

internal static class LibraryStatusLayoutChecks
{
    internal static void Run(Action<string, Action> check, XDocument source)
    {
        check("Actual library progress is indeterminate while loading and hidden after load failure", () =>
        {
            XNamespace wpf = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
            var statusText = source.Descendants(wpf + "TextBlock")
                .Single(element => (string?)element.Attribute("Text") == "{Binding LibraryScanStatus}");
            var fragment = new XElement(statusText.Parent!);
            foreach (var attribute in source.Root!.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                fragment.SetAttributeValue(attribute.Name, attribute.Value);
            using var reader = fragment.CreateReader();
            var control = (Grid)XamlReader.Load(reader);
            using var fixture = new Fixture();
            var release = new TaskCompletionSource<LibrarySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Library.Load = () => release.Task;
            using var vm = fixture.ViewModel();
            control.DataContext = vm;
            var load = vm.InitializeLibraryAsync();
            try
            {
                Arrange(control);
                var bar = control.Children.OfType<ProgressBar>().Single();
                Require(bar.Visibility == Visibility.Visible && bar.IsIndeterminate && !vm.IsLibraryScanning,
                    "Cache hydration is not shown as distinct indeterminate activity");
                release.SetResult(LibrarySnapshot.Empty);
                PumpUntil(() => load.IsCompleted);
                load.GetAwaiter().GetResult();
                fixture.Library.Load = () => Task.FromException<LibrarySnapshot>(new IOException("Generated load failure"));
                var failure = vm.InitializeLibraryAsync();
                PumpUntil(() => failure.IsCompleted);
                failure.GetAwaiter().GetResult();
                Arrange(control);
                Require(control.Visibility == Visibility.Visible && bar.Visibility == Visibility.Collapsed &&
                        !bar.IsIndeterminate && vm.LibraryScanStatus.Contains("could not be loaded", StringComparison.Ordinal),
                    "Error text still displays an idle progress bar or loading animation");
                Require(fixture.Library.ScanCalls == 0, "Progress presentation started a scan");
            }
            finally { release.TrySetResult(LibrarySnapshot.Empty); }
        });
    }

    private static void Arrange(FrameworkElement element)
    {
        PumpFor(TimeSpan.FromMilliseconds(20));
        element.Measure(new Size(195, double.PositiveInfinity));
        element.Arrange(new Rect(0, 0, 195, element.DesiredSize.Height));
        element.UpdateLayout();
    }

    private static void PumpUntil(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline) PumpFor(TimeSpan.FromMilliseconds(10));
        Require(predicate(), "Status binding timed out");
    }

    private static void PumpFor(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
