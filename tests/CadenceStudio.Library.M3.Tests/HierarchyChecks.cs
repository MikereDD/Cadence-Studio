using System.Collections;
using System.IO;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure.Services;
using static CadenceStudio.Library.M3.Tests.Program;

namespace CadenceStudio.Library.M3.Tests;

internal static class HierarchyChecks
{
    public static async Task RunAsync(Func<string, Func<Task>, Task> check)
    {
        await check("Unchanged cached tracks regroup when a root is added", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            fixture.Library.Snapshot = new LibrarySnapshot([
                Track.FromPath(Path.Combine(root, "Country", "Album", "one.mp3")),
                Track.FromPath(Path.Combine(root, "Rock", "Album", "two.mp3"))], null);
            using var vm = fixture.ViewModel();
            await vm.InitializeLibraryAsync();
            Require(vm.LibraryFolders.All(node => node.Name == "Album"), "Unrooted fixture did not reproduce leaf grouping.");
            fixture.Picker.Folder = root;
            vm.AddLibraryRootCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls > 0 && !vm.IsLibraryScanning, "Root recovery scan did not finish.");
            Require(vm.LibraryFolders.Select(node => node.Name).SequenceEqual(["Country", "Rock"]),
                "Unchanged tracks retained the unrooted hierarchy after root recovery.");
            Require(fixture.Metadata.Reads == 0, "Hierarchy recovery reread metadata.");
            var country = vm.LibraryFolders[0];
            vm.ScanLibraryCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 2 && !vm.IsLibraryScanning, "Warm fixture scan did not finish.");
            Require(ReferenceEquals(country, vm.LibraryFolders[0]), "Unchanged roots recreated stable folder nodes.");
        });

        await check("Multiple and nested roots regroup cached tracks without duplicates", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            var nested = Path.Combine(root, "Country");
            var outside = fixture.Music("Other");
            fixture.Library.Snapshot = new LibrarySnapshot([
                Track.FromPath(Path.Combine(nested, "Album", "a.mp3")),
                Track.FromPath(Path.Combine(root, "Rock", "Album", "b.mp3")),
                Track.FromPath(Path.Combine(outside, "c.mp3"))], null);
            using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
            await vm.InitializeLibraryAsync();
            fixture.Picker.Folder = nested;
            vm.AddLibraryRootCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls > 0 && !vm.IsLibraryScanning, "Nested-root scan did not finish.");
            Require(vm.LibraryFolders.Any(node => node.FullPath == nested && node.TrackCount == 1), "Longest matching nested root was not a root container.");
            Require(vm.LibraryFolders.Any(node => node.FullPath == root && node.TrackCount == 1), "Parent container contains nested-root tracks twice.");
            Require(vm.LibraryFolders.Sum(node => node.TrackCount) == 3, "Root transition duplicated or hid cached tracks.");
            vm.SelectedLibraryRoot = nested;
            vm.RemoveLibraryRootCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 2 && !vm.IsLibraryScanning, "Nested-root removal did not finish.");
            Require(vm.LibraryFolders.Any(node => node.FullPath == nested && node.Name == "Country"), "Single-root category grouping was not restored.");
            Require(vm.LibraryFolders.Sum(node => node.TrackCount) == 3, "Regrouping lost tracks still covered by parent root.");
            Require(fixture.Metadata.Reads == 0, "Root transitions reread metadata.");
        });

        await check("Startup rejects hierarchy prepared against stale roots and search", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            var country = Path.Combine(root, "Country");
            var needle = Track.FromPath(Path.Combine(country, "Album", "one.mp3")) with { Title = "Needle" };
            var other = Track.FromPath(Path.Combine(root, "Rock", "Album", "two.mp3"));
            var tracks = new HeldTrackList([needle, other]);
            fixture.Library.Snapshot = new LibrarySnapshot(tracks, null);
            using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
            var startup = vm.InitializeLibraryAsync();
            await tracks.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                vm.LibraryRoots.Clear();
                vm.LibraryRoots.Add(country);
                vm.LibrarySearchText = "Needle";
            }
            finally { tracks.Release.TrySetResult(); }
            await startup;
            Require(vm.LibraryFolders.Count == 1 && vm.LibraryFolders[0].FullPath == Path.Combine(country, "Album"),
                "A stale background hierarchy overwrote the current roots or search.");
            Require(vm.LibraryFolders[0].DescendantTracks().Single().Title == "Needle", "Stale search results remained visible.");
            Require(fixture.Library.ScanCalls == 0, "Startup recovery unnecessarily scanned media.");
        });

        foreach (var corrupt in new[] { false, true })
        {
            await check($"{(corrupt ? "Unreadable" : "Missing")} session preserves intact SQLite and reports missing configuration", async () =>
            {
                using var fixture = new Fixture();
                var root = fixture.Music();
                Directory.CreateDirectory(Path.Combine(root, "Country", "Album"));
                File.WriteAllBytes(Path.Combine(root, "Country", "Album", "a.mp3"), [1]);
                var engine = new SqliteLibraryService(fixture.Paths, fixture.Metadata, fixture.Logger);
                await engine.ScanAsync([root]);
                var reads = fixture.Metadata.Reads;
                if (corrupt) File.WriteAllText(fixture.Paths.SessionFile, "{ not valid JSON");
                var settings = await new JsonSessionService(fixture.Paths, fixture.Logger).LoadAsync();
                using var vm = fixture.ViewModel(settings, library: engine);
                await vm.InitializeLibraryAsync();
                Require(vm.LibraryRoots.Count == 0 && vm.LibraryFolders.Sum(node => node.TrackCount) == 1, "Missing configuration hid indexed tracks.");
                Require(vm.LibraryScanStatus.Contains("configuration", StringComparison.OrdinalIgnoreCase), "Startup did not report missing root configuration.");
                vm.ScanLibraryCommand.Execute(null);
                await Task.Delay(30);
                Require((await engine.LoadAsync()).Tracks.Count == 1 && fixture.Metadata.Reads == reads, "Missing settings authorized index pruning or metadata rereads.");
            });
        }

        await check("Offline saved roots hydrate the expected hierarchy without scanning", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            for (var i = 0; i < 11; i++)
            {
                var album = Path.Combine(root, $"Category-{i:D2}", "Album");
                Directory.CreateDirectory(album);
                File.WriteAllBytes(Path.Combine(album, "a.mp3"), [1]);
            }
            var engine = new SqliteLibraryService(fixture.Paths, fixture.Metadata, fixture.Logger);
            await engine.ScanAsync([root]);
            var session = new JsonSessionService(fixture.Paths, fixture.Logger);
            await session.SaveAsync(new AppSettings { LibraryRoots = [root] });
            Directory.Move(root, root + "-offline");
            var reads = fixture.Metadata.Reads;
            using var vm = fixture.ViewModel(await session.LoadAsync(), library: engine);
            await vm.InitializeLibraryAsync();
            Require(vm.LibraryRoots.SequenceEqual([root]), "Offline root was dropped from settings.");
            Require(vm.LibraryFolders.Count == 11 && vm.LibraryFolders.Sum(node => node.TrackCount) == 11, "Offline startup hierarchy differs from the saved root layout.");
            Require(fixture.Metadata.Reads == reads && !vm.IsLibraryScanning, "Startup probed metadata or scanned an offline root.");
        });
    }
}

internal sealed class HeldTrackList(Track[] tracks) : IReadOnlyList<Track>
{
    private int _held;
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Count => tracks.Length;
    public Track this[int index] => tracks[index];
    public IEnumerator<Track> GetEnumerator()
    {
        if (Interlocked.Exchange(ref _held, 1) == 0)
        {
            Entered.TrySetResult();
            Release.Task.GetAwaiter().GetResult();
        }
        return ((IEnumerable<Track>)tracks).GetEnumerator();
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
