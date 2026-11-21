using System.IO;
using System.Text.Json;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure.Services;
using static CadenceStudio.Library.M3.Tests.Program;

namespace CadenceStudio.Library.M3.Tests;

internal static class ReviewRegressionChecks
{
    public static async Task RunAsync(Func<string, Func<Task>, Task> check)
    {
        foreach (var sqlite in new[] { false, true })
        foreach (var failClear in new[] { false, true })
            await check($"Review last-root ordinary Scan retries durable intent with {(sqlite ? "SQLite" : "JSON")} and {(failClear ? "failed" : "successful")} clearing save",
                () => LastRootRetryAsync(sqlite, failClear));

        foreach (var sessionState in new[] { "missing", "old", "null intent", "corrupt" })
            await check($"Review {sessionState} session never infers removal intent", () => NoInferredRemovalAsync(sessionState));

        foreach (var sqlite in new[] { false, true })
        foreach (var failClear in new[] { false, true })
            await check($"Review removal intent survives interruption with {(sqlite ? "SQLite" : "JSON")} and {(failClear ? "failed" : "successful")} clearing save",
                () => RemovalRestartAsync(sqlite, failClear));

        foreach (var cancelled in new[] { true, false })
            await check($"Review startup merges published deltas after scan {(cancelled ? "cancellation" : "failure")}",
                () => StartupDeltaOverlapAsync(cancelled));

        await check("Review pending removal startup is not misreported as missing configuration", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            fixture.Library.Snapshot = new LibrarySnapshot([Track.FromPath(Path.Combine(root, "cached.mp3"))], null);
            using var vm = fixture.ViewModel(new AppSettings { PendingLibraryRootRemovals = [root] });
            await vm.InitializeLibraryAsync();
            Require(vm.LibraryScanStatus.Contains("removal pending", StringComparison.OrdinalIgnoreCase),
                "Durable explicit removal was misreported as missing root configuration.");
            Require(!vm.LibraryScanStatus.Contains("add a root", StringComparison.OrdinalIgnoreCase),
                "Pending removal incorrectly asks the user to re-add a root.");
            Require(fixture.Library.ScanCalls == 0, "Startup unexpectedly executed pending pruning without Scan.");
        });

        await check("Review startup respects deletions in a newer complete snapshot", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            var deleted = Track.FromPath(Path.Combine(root, "deleted.mp3"));
            var old = Track.FromPath(Path.Combine(root, "updated.mp3"));
            var updated = old with { Title = "New authoritative title" };
            var added = Track.FromPath(Path.Combine(root, "added.mp3"));
            var initial = new HeldTrackList([deleted, old]);
            fixture.Library.Load = () => Task.FromResult(new LibrarySnapshot(initial, null));
            fixture.Library.Snapshot = new LibrarySnapshot([updated, added], DateTimeOffset.UtcNow);
            using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
            var startup = vm.InitializeLibraryAsync();
            await initial.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            try
            {
                vm.ScanLibraryCommand.Execute(null);
                await Until(() => fixture.Library.ScanCalls == 1 && !vm.IsLibraryScanning, "Complete scan did not finish.");
            }
            finally { initial.Release.TrySetResult(); }
            await startup;
            var tracks = vm.LibraryFolders.SelectMany(node => node.DescendantTracks()).ToArray();
            Require(tracks.Length == 2 && !tracks.Any(track => track.FilePath == deleted.FilePath),
                "Startup resurrected a deletion from a newer complete scan.");
            Require(tracks.Single(track => track.FilePath == old.FilePath).Title == updated.Title,
                "Startup restored stale metadata over a complete scan.");
            Require(vm.SearchGlobal("deleted").Count == 0, "Global search resurrected a deleted track.");
        });
    }

    private static string[] ReadPendingRemovals(Fixture fixture)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(fixture.Paths.SessionFile));
        return document.RootElement.TryGetProperty("PendingLibraryRootRemovals", out var pending)
            ? pending.EnumerateArray().Select(value => value.GetString()!).ToArray() : [];
    }

    private static async Task LastRootRetryAsync(bool sqlite, bool failClear)
    {
        using var fixture = new Fixture();
        var root = fixture.Music("Removed");
        var omitted = fixture.Music("Omitted");
        foreach (var folder in new[] { root, omitted })
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, "song.mp3"), [1]);
        }
        ILibraryService Engine() => sqlite
            ? new SqliteLibraryService(fixture.Paths, fixture.Metadata, fixture.Logger)
            : new JsonLibraryService(fixture.Paths, fixture.Metadata, fixture.Logger);
        await Engine().ScanAsync([root, omitted]);
        var session = new JsonSessionService(fixture.Paths, fixture.Logger);
        await session.SaveAsync(new AppSettings { LibraryRoots = [root] });
        var controlled = new ControlledSession(session);
        fixture.Library.Load = () => Engine().LoadAsync();
        fixture.Library.Scan = _ => Task.FromException<LibraryScanResult>(new IOException("Injected pruning scan failure."));
        using (var vm = fixture.ViewModel(await session.LoadAsync(), controlled))
        {
            await vm.InitializeLibraryAsync();
            vm.SelectedLibraryRoot = root;
            vm.RemoveLibraryRootCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 1 && !vm.IsLibraryScanning, "Injected pruning scan did not finish.");
            Require((await session.LoadAsync()).LibraryRoots.Count == 0 && ReadPendingRemovals(fixture).SequenceEqual([root]),
                "Failed pruning lost the successful root save or durable retry intent.");
            Require((await Engine().LoadAsync()).Tracks.Count == 2, "Failed pruning removed cached tracks.");
            fixture.Library.Scan = async token =>
            {
                var result = await Engine().ScanAsync(fixture.Library.ScanRoots.Last(), fixture.Library.Progress.Last(),
                    token, fixture.Library.RemovedRoots.Last());
                controlled.Fail = failClear;
                return result;
            };
            vm.ScanLibraryCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 2 && !vm.IsLibraryScanning,
                "Ordinary Scan rejected durable pending last-root removal after a scan failure.");
            Require(fixture.Library.ScanRoots.Last().Length == 0 && fixture.Library.RemovedRoots.Last().SequenceEqual([root]),
                "Empty-root retry lost narrow authorization.");
            if (failClear)
                Require(ReadPendingRemovals(fixture).SequenceEqual([root]), "Failed clearing save erased restart authorization.");
        }
        controlled.Fail = false;
        fixture.Library.Scan = token => Engine().ScanAsync(fixture.Library.ScanRoots.Last(), fixture.Library.Progress.Last(),
            token, fixture.Library.RemovedRoots.Last());
        using var restarted = fixture.ViewModel(await new JsonSessionService(fixture.Paths, fixture.Logger).LoadAsync());
        await restarted.InitializeLibraryAsync();
        restarted.ScanLibraryCommand.Execute(null);
        if (failClear)
            await Until(() => fixture.Library.ScanCalls == 3 && !restarted.IsLibraryScanning, "Restored last-root intent could not retry ordinary Scan.");
        else
        {
            await Task.Delay(30);
            Require(fixture.Library.ScanCalls == 2, "Empty roots without pending intent authorized scanning.");
        }
        Require(ReadPendingRemovals(fixture).Length == 0, "Last-root retry did not durably clear intent.");
        Require((await Engine().LoadAsync()).Tracks.Single().FilePath == Path.Combine(omitted, "song.mp3"),
            "Last-root retry removed unrelated omitted tracks or retained the authorized root.");
    }

    private static async Task NoInferredRemovalAsync(string state)
    {
        using var fixture = new Fixture();
        var roots = new[] { fixture.Music("A"), fixture.Music("B") };
        foreach (var root in roots)
        {
            Directory.CreateDirectory(root);
            File.WriteAllBytes(Path.Combine(root, "song.mp3"), [1]);
        }
        var engine = new SqliteLibraryService(fixture.Paths, fixture.Metadata, fixture.Logger);
        await engine.ScanAsync(roots);
        if (state != "missing")
            File.WriteAllText(fixture.Paths.SessionFile, state switch
            {
                "old" => JsonSerializer.Serialize(new { LibraryRoots = new[] { roots[0] } }),
                "null intent" => JsonSerializer.Serialize(new { LibraryRoots = new[] { roots[0] }, PendingLibraryRootRemovals = (string[]?)null }),
                _ => "{\"PendingLibraryRootRemovals\":[\"broken\"],"
            });
        fixture.Library.Load = () => engine.LoadAsync();
        fixture.Library.Scan = token => engine.ScanAsync(fixture.Library.ScanRoots.Last(), fixture.Library.Progress.Last(), token,
            fixture.Library.RemovedRoots.Last());
        var session = new JsonSessionService(fixture.Paths, fixture.Logger);
        using var vm = fixture.ViewModel(await session.LoadAsync());
        await vm.InitializeLibraryAsync();
        vm.ScanLibraryCommand.Execute(null);
        if (vm.LibraryRoots.Count > 0)
            await Until(() => fixture.Library.ScanCalls == 1 && !vm.IsLibraryScanning, "Old session scan did not complete.");
        else
        {
            await Task.Delay(30);
            Require(fixture.Library.ScanCalls == 0, "Missing configuration inferred empty-root removal authorization.");
        }
        Require(fixture.Library.RemovedRoots.All(removed => removed.Length == 0) && (await engine.LoadAsync()).Tracks.Count == 2,
            "Session omission or corruption authorized deletion of cached tracks.");
    }

    private static async Task RemovalRestartAsync(bool sqlite, bool failClear)
    {
        using var fixture = new Fixture();
        var roots = new[] { fixture.Music("A"), fixture.Music("B"), fixture.Music("C") };
        var paths = roots.Select(root => Path.Combine(root, "song.mp3")).ToArray();
        foreach (var path in paths)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1]);
        }
        ILibraryService Engine() => sqlite
            ? new SqliteLibraryService(fixture.Paths, fixture.Metadata, fixture.Logger)
            : new JsonLibraryService(fixture.Paths, fixture.Metadata, fixture.Logger);
        await Engine().ScanAsync(roots);
        var session = new JsonSessionService(fixture.Paths, fixture.Logger);
        await session.SaveAsync(new AppSettings { LibraryRoots = [roots[0], roots[1]] });
        fixture.Library.Load = () => Engine().LoadAsync();
        fixture.Library.Scan = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException("Interrupted scan should not reach pruning.");
        };
        using (var first = fixture.ViewModel(await session.LoadAsync()))
        {
            await first.InitializeLibraryAsync();
            first.SelectedLibraryRoot = roots[1];
            first.RemoveLibraryRootCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 1, "Removal scan did not start after saving roots.");
            try
            {
                Require((await session.LoadAsync()).LibraryRoots.SequenceEqual([roots[0]]), "Root edit did not save before scanning.");
                Require(ReadPendingRemovals(fixture).SequenceEqual([roots[1]]),
                    "Durable root edit omitted explicit pending removal authorization.");
                Require((await Engine().LoadAsync()).Tracks.Count == 3, "Held scan pruned before successful completion.");
            }
            finally
            {
                first.CancelLibraryScanCommand.Execute(null);
                await Until(() => !first.IsLibraryScanning, "Interrupted removal scan did not cancel.");
            }
        }
        // No Shutdown/save on the old view model. Recreate both session and engine.
        session = new JsonSessionService(fixture.Paths, fixture.Logger);
        var controlled = new ControlledSession(session);
        fixture.Library.Scan = async token =>
        {
            var result = await Engine().ScanAsync(fixture.Library.ScanRoots.Last(), fixture.Library.Progress.Last(),
                token, fixture.Library.RemovedRoots.Last());
            controlled.Fail = failClear;
            return result;
        };
        using (var restarted = fixture.ViewModel(await session.LoadAsync(), controlled))
        {
            await restarted.InitializeLibraryAsync();
            restarted.ScanLibraryCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 2 && !restarted.IsLibraryScanning, "Restarted removal scan did not finish.");
            Require(fixture.Library.RemovedRoots.Last().SequenceEqual([roots[1]]), "Restart lost narrow removal authorization.");
            Require((await Engine().LoadAsync()).Tracks.Select(track => track.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    .SetEquals([paths[0], paths[2]]), "Restart failed to remove B or deleted unrelated omitted C.");
            if (failClear)
            {
                Require(ReadPendingRemovals(fixture).SequenceEqual([roots[1]]), "Failed clearing save erased durable retry intent.");
                Require(restarted.LibraryScanStatus.Contains("not saved", StringComparison.OrdinalIgnoreCase),
                    "Failed clearing save was silently acknowledged.");
                controlled.Fail = false;
                fixture.Library.Scan = token => Engine().ScanAsync(fixture.Library.ScanRoots.Last(), fixture.Library.Progress.Last(),
                    token, fixture.Library.RemovedRoots.Last());
                restarted.ScanLibraryCommand.Execute(null);
                await Until(() => fixture.Library.ScanCalls == 3 && !restarted.IsLibraryScanning, "Clearing failure could not retry in the same view model.");
                Require(fixture.Library.RemovedRoots.Last().SequenceEqual([roots[1]]), "Clearing failure lost in-memory retry intent.");
            }
            Require(ReadPendingRemovals(fixture).Length == 0, "Successful pruning did not durably clear intent.");
        }
        using var cleanRestart = fixture.ViewModel(await new JsonSessionService(fixture.Paths, fixture.Logger).LoadAsync());
        cleanRestart.ScanLibraryCommand.Execute(null);
        var expectedCalls = failClear ? 4 : 3;
        await Until(() => fixture.Library.ScanCalls == expectedCalls && !cleanRestart.IsLibraryScanning, "Clean restart did not finish scanning.");
        Require(fixture.Library.RemovedRoots.Last().Length == 0, "Cleared removal intent reappeared on restart.");
        Require((await Engine().LoadAsync()).Tracks.Select(track => track.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals([paths[0], paths[2]]), "Idempotent retry damaged omitted-root tracks.");
    }

    private static async Task StartupDeltaOverlapAsync(bool cancelled)
    {
        using var fixture = new Fixture();
        var root = fixture.Music();
        var retained = Track.FromPath(Path.Combine(root, "retained.mp3")) with { Title = "Retained cached title" };
        var old = Track.FromPath(Path.Combine(root, "updated.mp3")) with { Title = "Stale cached title" };
        var updated = old with { Title = "Updated published title" };
        var added = Track.FromPath(Path.Combine(root, "added.mp3")) with { Title = "Added published title" };
        var initial = new HeldTrackList([retained, old]);
        var failure = new TaskCompletionSource<LibraryScanResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Library.Load = () => Task.FromResult(new LibrarySnapshot(initial, null));
        fixture.Library.Scan = token => failure.Task.WaitAsync(token);
        using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
        var startup = vm.InitializeLibraryAsync();
        await initial.Entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            vm.ScanLibraryCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 1, "Overlapping scan did not start.");
            fixture.Library.Progress.Single()!.Report(new LibraryScanProgress("Published", 2, 2, 2, 0, null, [updated, added]));
            await Until(() => vm.LibraryScanFilesProcessed == 2, "Committed deltas did not reach the view model.");
            if (cancelled) vm.CancelLibraryScanCommand.Execute(null);
            else failure.TrySetException(new IOException("Injected overlapping scan failure."));
            await Until(() => !vm.IsLibraryScanning, "Overlapping scan did not stop.");
        }
        finally
        {
            initial.Release.TrySetResult();
            failure.TrySetCanceled();
        }
        await startup;
        var tracks = vm.LibraryFolders.SelectMany(node => node.DescendantTracks()).ToArray();
        Require(tracks.Length == 3 && tracks.Any(track => track.FilePath == retained.FilePath),
            "Partial publication replaced the complete startup cache and lost an unchanged track.");
        Require(tracks.Single(track => track.FilePath == old.FilePath).Title == updated.Title &&
                tracks.Count(track => track.FilePath == added.FilePath) == 1,
            "Startup lost published metadata or duplicated a published track.");
        foreach (var track in new[] { retained, updated, added })
            Require(vm.SearchGlobal(track.Title).Any(result => result.Track?.FilePath == track.FilePath),
                $"Global search lost {track.Title} after partial publication.");
        Require(vm.SearchGlobal(old.Title).Count == 0, "Global search retained stale metadata.");
    }
}
