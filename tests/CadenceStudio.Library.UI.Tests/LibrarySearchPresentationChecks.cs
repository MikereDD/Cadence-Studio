using System.IO;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Models;
using CadenceStudio.Library.M3.Tests;

internal static class LibrarySearchPresentationChecks
{
    internal static void Run(Action<string, Action> check)
    {
        check("Library search identifies matching folders without changing indexed totals", () =>
            FilterCountsAsync().GetAwaiter().GetResult());
        check("Filter indication and Clear restore cached tracks without scan or root changes", () =>
            FilterAndClearAsync().GetAwaiter().GetResult());
        check("Matching counts notify during a committed background library batch", () =>
            CountsDuringScanAsync().GetAwaiter().GetResult());
    }

    private static async Task FilterCountsAsync()
    {
        using var fixture = new Fixture();
        var root = fixture.Music();
        fixture.Library.Snapshot = new LibrarySnapshot([
            Track.FromPath(Path.Combine(root, "Country", "Album", "one.mp3")) with { Title = "Needle" },
            Track.FromPath(Path.Combine(root, "Country", "Album", "two.mp3")),
            Track.FromPath(Path.Combine(root, "Rock", "Album", "three.mp3"))], null);
        using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
        await vm.InitializeLibraryAsync();
        Require(vm.IndexedTrackCountText == "3 indexed tracks" && vm.LibraryFolderCountText == "2 top folders",
            "Unfiltered baseline totals incorrect");
        vm.LibrarySearchText = "Needle";
        Require(vm.LibraryFolderCountText == "1 matching folder",
            "Filtered folder count is still described as an unfiltered top-folder total");
        Require(vm.IndexedTrackCountText == "3 indexed tracks" && vm.LibraryFolders.Sum(n => n.TrackCount) == 1,
            "Filtering changed the indexed count or visible matches");
        Require(fixture.Metadata.Reads == 0 && fixture.Library.ScanCalls == 0,
            "Presentation-only filtering scanned media or reread metadata");
    }

    private static async Task FilterAndClearAsync()
    {
        using var fixture = new Fixture();
        var root = fixture.Music();
        fixture.Library.Snapshot = new LibrarySnapshot([
            Track.FromPath(Path.Combine(root, "Country", "one.mp3")) with { Title = "Needle" },
            Track.FromPath(Path.Combine(root, "Rock", "two.mp3"))], null);
        using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
        await vm.InitializeLibraryAsync();
        var original = vm.LibraryFolders.SelectMany(folder => folder.DescendantTracks()).ToArray();
        var notifications = new HashSet<string>();
        vm.PropertyChanged += (_, args) => notifications.Add(args.PropertyName ?? "");
        var clear = Get<System.Windows.Input.ICommand>(vm, "ClearLibrarySearchCommand");
        Require(!clear.CanExecute(null) && !Get<bool>(vm, "IsLibraryFilterActive"), "Empty query is treated as filtered");
        vm.LibrarySearchText = " Needle ";
        Require(Get<bool>(vm, "IsLibraryFilterActive") && Get<int>(vm, "LibraryMatchingTrackCount") == 1,
            "Trimmed query did not expose matching count");
        Require(Get<string>(vm, "LibraryFilterSummaryText").Contains("1 matching track", StringComparison.Ordinal),
            "Explicit filter/matching summary missing");
        Require(notifications.Contains("IsLibraryFilterActive") && notifications.Contains("LibraryFilterSummaryText"),
            "Bound filter properties were not notified");
        Require(clear.CanExecute(null), "Clear is disabled for nonempty search");
        vm.LibrarySearchText = "no-such-generated-track";
        Require(Get<int>(vm, "LibraryMatchingTrackCount") == 0 &&
                Get<string>(vm, "LibraryEmptyTitle").Contains("match", StringComparison.OrdinalIgnoreCase),
            "No matches is confused with an empty index");
        clear.Execute(null);
        Require(vm.LibrarySearchText == string.Empty && !Get<bool>(vm, "IsLibraryFilterActive") &&
                Get<int>(vm, "LibraryMatchingTrackCount") == 2 && vm.LibraryFolderCountText == "2 top folders",
            "Clear did not restore unfiltered view");
        Require(vm.LibraryFolders.SelectMany(folder => folder.DescendantTracks()).SequenceEqual(original),
            "Clear lost or changed original cached records");
        clear.Execute(null); // Idempotent when already clear.
        vm.LibrarySearchText = "   ";
        Require(!Get<bool>(vm, "IsLibraryFilterActive") && vm.LibraryFolderCountText == "2 top folders",
            "Whitespace-only search is incorrectly filtered");
        clear.Execute(null);
        Require(fixture.Metadata.Reads == 0 && fixture.Library.ScanCalls == 0 && vm.LibraryRoots.SequenceEqual([root]) &&
                !File.Exists(fixture.Paths.SessionFile), "Search/Clear mutated roots, persisted settings, or scanned media");
    }

    private static async Task CountsDuringScanAsync()
    {
        using var fixture = new Fixture();
        var root = fixture.Music();
        var first = Track.FromPath(Path.Combine(root, "Country", "one.mp3")) with { Title = "Needle one" };
        var other = Track.FromPath(Path.Combine(root, "Rock", "other.mp3"));
        var added = Track.FromPath(Path.Combine(root, "Rock", "two.mp3")) with { Title = "Needle two" };
        fixture.Library.Snapshot = new LibrarySnapshot([first, other], null);
        var release = new TaskCompletionSource<LibraryScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Library.Scan = token => release.Task.WaitAsync(token);
        using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
        await vm.InitializeLibraryAsync();
        vm.LibrarySearchText = "Needle";
        var notifications = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.LibraryFilterSummaryText)) Interlocked.Increment(ref notifications);
        };
        var completed = new LibraryScanResult(new LibrarySnapshot([first, other, added], null), 3, 1, 0, 0, 0);
        try
        {
            vm.ScanLibraryCommand.Execute(null);
            await WaitUntilAsync(() => fixture.Library.ScanCalls == 1 && fixture.Library.Progress.Count == 1);
            fixture.Library.Progress[0]!.Report(new LibraryScanProgress(
                "Reading tags and updating index", 3, 3, 3, 0, null, [added]));
            await WaitUntilAsync(() => vm.LibraryMatchingTrackCount == 2 && Volatile.Read(ref notifications) > 0);
            Require(vm.IndexedTrackCountText == "3 indexed tracks" && vm.LibraryFolderCountText == "2 matching folders",
                "Live matching/total counts are stale or mislabeled");
            release.SetResult(completed);
            await WaitUntilAsync(() => !vm.IsLibraryScanning);
            vm.ClearLibrarySearchCommand.Execute(null);
            Require(vm.LibraryMatchingTrackCount == 3 && vm.LibraryFolderCountText == "2 top folders" &&
                    fixture.Library.ScanCalls == 1 && fixture.Metadata.Reads == 0,
                "Clearing the live filtered view triggered extra work or lost cached records");
        }
        finally { release.TrySetResult(completed); }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Require(condition(), "Timed out waiting for presentation notification");
    }

    private static T Get<T>(MainWindowViewModel vm, string name)
    {
        var property = typeof(MainWindowViewModel).GetProperty(name) ??
            throw new InvalidOperationException($"Missing presentation contract: {name}");
        return (T)property.GetValue(vm)!;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
