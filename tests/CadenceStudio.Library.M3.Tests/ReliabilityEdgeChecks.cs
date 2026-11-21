using System.IO;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure.Services;
using static CadenceStudio.Library.M3.Tests.Program;

namespace CadenceStudio.Library.M3.Tests;

internal static class ReliabilityEdgeChecks
{
    public static async Task RunAsync(Func<string, Func<Task>, Task> check)
    {
        await check("Cancelled older scan cannot hide a root-save failure", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music("A");
            var session = new ControlledSession(new JsonSessionService(fixture.Paths, fixture.Logger)) { Fail = true };
            fixture.Library.Scan = async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Scan should have been cancelled.");
            };
            using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] }, session);
            vm.ScanLibraryCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 1, "Old scan did not start.");
            fixture.Picker.Folder = fixture.Music("B");
            vm.AddLibraryRootCommand.Execute(null);
            await Until(() => !vm.IsLibraryScanning, "Old scan did not cancel.");
            Require(vm.LibraryScanStatus.Contains("not saved", StringComparison.OrdinalIgnoreCase), "Old scan status overwrote the root-save failure.");
        });

        await check("Late progress from a restarted scan cannot update its successor", async () =>
        {
            using var fixture = new Fixture();
            fixture.Library.Scan = async token =>
            {
                await Task.Delay(Timeout.Infinite, token);
                throw new InvalidOperationException("Scan should have been cancelled.");
            };
            using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [fixture.Music()] });
            vm.ScanLibraryCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 1, "First scan did not start.");
            vm.ScanLibraryCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 2 && vm.IsLibraryScanning, "Replacement scan did not start.");
            try
            {
                fixture.Library.Progress[0]!.Report(new LibraryScanProgress("Stale progress", 999999, 0, 0, 0, null));
                await Task.Delay(30);
                Require(vm.LibraryScanFilesDiscovered == 0, "Old scan progress updated the new scan.");
            }
            finally
            {
                vm.CancelLibraryScanCommand.Execute(null);
                await Until(() => !vm.IsLibraryScanning, "Replacement fixture scan did not cancel.");
            }
        });

        await check("Failed last-root removal can retry saving without re-adding the root", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            var settings = new AppSettings { LibraryRoots = [root] };
            var realSession = new JsonSessionService(fixture.Paths, fixture.Logger);
            await realSession.SaveAsync(settings);
            var session = new ControlledSession(realSession) { Fail = true };
            using var vm = fixture.ViewModel(settings, session);
            vm.SelectedLibraryRoot = root;
            vm.RemoveLibraryRootCommand.Execute(null);
            await Until(() => vm.LibraryScanStatus.Contains("not saved", StringComparison.OrdinalIgnoreCase), "Removal save failure was not reported.");
            Require((await realSession.LoadAsync()).LibraryRoots.SequenceEqual([root]), "Failed removal changed durable settings.");
            Require(fixture.Library.ScanCalls == 0, "Failed removal authorized pruning.");
            session.Fail = false;
            vm.ScanLibraryCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 1 && !vm.IsLibraryScanning, "Scan did not retry pending root removal safely.");
            Require((await realSession.LoadAsync()).LibraryRoots.Count == 0, "Retried removal was not durable.");
            Require(fixture.Library.RemovedRoots.Single().SequenceEqual([root]), "Retry lost explicit removal intent.");
        });

        await check("Startup preparation cannot overwrite a newer committed scan snapshot", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            var first = Track.FromPath(Path.Combine(root, "Country", "Album", "a.mp3"));
            var second = Track.FromPath(Path.Combine(root, "Rock", "Album", "b.mp3"));
            var initial = new HeldTrackList([first]);
            fixture.Library.Load = () => Task.FromResult(new LibrarySnapshot(initial, null));
            fixture.Library.Snapshot = new LibrarySnapshot([first, second], DateTimeOffset.UtcNow);
            using var vm = fixture.ViewModel();
            var startup = vm.InitializeLibraryAsync();
            await initial.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                fixture.Picker.Folder = root;
                vm.AddLibraryRootCommand.Execute(null);
                await Until(() => fixture.Library.ScanCalls == 1 && !vm.IsLibraryScanning, "Overlapping fixture scan did not complete.");
            }
            finally { initial.Release.TrySetResult(); }
            await startup;
            Require(vm.LibraryFolders.Sum(node => node.TrackCount) == 2, "Old startup snapshot erased a newer scan result from the UI.");
            Require(vm.LibraryFolders.SelectMany(node => node.DescendantTracks()).Any(track => track.FilePath == second.FilePath), "Latest committed track is missing.");
        });

        await check("Shutdown drains ordered root saves without dispatcher deadlock", async () =>
        {
            using var fixture = new Fixture();
            var session = new ControlledSession(new JsonSessionService(fixture.Paths, fixture.Logger)) { Hold = true };
            using var vm = fixture.ViewModel(session: session);
            fixture.Picker.Folder = fixture.Music("A");
            vm.AddLibraryRootCommand.Execute(null);
            fixture.Picker.Folder = fixture.Music("B");
            vm.AddLibraryRootCommand.Execute(null);
            var release = Task.Run(async () => { await Task.Delay(30).ConfigureAwait(false); session.Release.TrySetResult(); });
            vm.Shutdown();
            await release;
            var restored = await new JsonSessionService(fixture.Paths, fixture.Logger).LoadAsync();
            Require(restored.LibraryRoots.SequenceEqual([fixture.Music("A"), fixture.Music("B")]), "Shutdown overwrote newer root configuration.");
            Require(session.MaximumActive == 1 && !session.MutatedInput, "Shutdown bypassed save ordering or snapshot ownership.");
            Require(fixture.Library.ScanCalls == 0, "Shutdown started a pending scan.");
        });
    }
}
