using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;

var failures = 0;

async Task CheckAsync(string name, Func<Task> test)
{
    try
    {
        await test();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {exception}");
    }
}

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static string AddFakeTrack(string root, string filename)
{
    Directory.CreateDirectory(root);
    var path = Path.Combine(root, filename);
    File.WriteAllBytes(path, []);
    return path;
}

static async Task InTemporaryLibrary(Func<JsonLibraryService, AppPaths, string, Task> test)
{
    var directory = Path.Combine(
        Path.GetTempPath(), "CadenceLibraryProtection-" + Guid.NewGuid().ToString("N"));
    var paths = new AppPaths(directory);
    var library = new JsonLibraryService(paths, new FakeMetadata(), new TestLogger());

    try { await test(library, paths, directory); }
    finally { Directory.Delete(directory, recursive: true); }
}

await CheckAsync("Empty roots without removal intent preserve the warm index", () =>
    InTemporaryLibrary(async (_, paths, directory) =>
    {
        var metadata = new FakeMetadata();
        var library = new JsonLibraryService(paths, metadata, new TestLogger());
        var music = Path.Combine(directory, "Music");
        AddFakeTrack(music, "a.mp3");
        var first = await library.ScanAsync([music]);
        var bytes = File.ReadAllBytes(paths.LibraryIndexFile);
        var reads = metadata.Reads;
        var reports = new List<LibraryScanProgress>();
        var result = await library.ScanAsync([], new ImmediateProgress<LibraryScanProgress>(reports.Add));
        Require(result.Snapshot.Tracks.Count == 1 && result.Removed == 0,
            "No-intent empty roots erased the index");
        Require(result.Snapshot.LastScanUtc == first.Snapshot.LastScanUtc &&
                bytes.SequenceEqual(File.ReadAllBytes(paths.LibraryIndexFile)),
            "No-intent empty roots rewrote the index");
        Require(metadata.Reads == reads && reports.Count == 0,
            "No-intent empty roots performed metadata or scan work");
        foreach (var intent in new IReadOnlyList<string>[] { [], [" ", null!] })
        {
            var noOp = await library.ScanAsync([" ", null!],
                new ImmediateProgress<LibraryScanProgress>(reports.Add), explicitlyRemovedRoots: intent);
            Require(noOp.Removed == 0 && noOp.Snapshot.Tracks.Count == 1 &&
                    noOp.Snapshot.LastScanUtc == first.Snapshot.LastScanUtc && reports.Count == 0,
                "Empty normalized roots or intent did not preserve the warm index");
        }
        Require(bytes.SequenceEqual(File.ReadAllBytes(paths.LibraryIndexFile)) && metadata.Reads == reads,
            "Blank normalized roots or intent rewrote the index or reread tags");
        var reopened = new JsonLibraryService(paths, new FakeMetadata(), new TestLogger());
        Require((await reopened.LoadAsync()).Tracks.Count == 1, "Empty roots damaged persisted index");
    }));

await CheckAsync("Subset roots without removal intent preserve omitted tracks", () =>
    InTemporaryLibrary(async (_, paths, directory) =>
    {
        var metadata = new FakeMetadata();
        var library = new JsonLibraryService(paths, metadata, new TestLogger());
        var a = Path.Combine(directory, "A");
        var b = Path.Combine(directory, "B");
        AddFakeTrack(a, "a.mp3");
        AddFakeTrack(b, "b.mp3");
        await library.ScanAsync([a, b]);
        var reads = metadata.Reads;
        var reports = new List<LibraryScanProgress>();
        var result = await library.ScanAsync([a], new ImmediateProgress<LibraryScanProgress>(reports.Add));
        Require(result.Snapshot.Tracks.Count == 2 && result.Removed == 0,
            "No-intent subset erased an omitted root");
        Require(metadata.Reads == reads, "Warm subset reread metadata");
        Require(reports.All(p => (p.PublishedTracks?.Count ?? 0) == 0),
            "Warm subset published unchanged track batches");
        var reopened = new JsonLibraryService(paths, new FakeMetadata(), new TestLogger());
        Require((await reopened.LoadAsync()).Tracks.Count == 2, "Subset roots damaged persisted index");
    }));

await CheckAsync("Temporarily unavailable root retains disk index and tracks", () =>
    InTemporaryLibrary(async (library, paths, directory) =>
    {
        var music = Path.Combine(directory, "Music");
        AddFakeTrack(music, "first.mp3");
        AddFakeTrack(music, "second.mp3");
        Require((await library.ScanAsync([music])).Snapshot.Tracks.Count == 2,
            "Expected two indexed tracks initially");

        Directory.Move(music, Path.Combine(directory, "Detached"));
        var result = await library.ScanAsync([music]);
        Require(result.Snapshot.Tracks.Count == 2, "Missing root erased cached tracks");
        Require(result.Removed == 0, "Missing root reported removal");
        Require(result.Failed > 0, "Missing root not reported as a scan problem");

        var fresh = new JsonLibraryService(paths, new FakeMetadata(), new TestLogger());
        Require((await fresh.LoadAsync()).Tracks.Count == 2,
            "Persisted index was replaced or corrupted");
    }));

await CheckAsync("Available root updates while missing root entries survive", () =>
    InTemporaryLibrary(async (library, _, directory) =>
    {
        var first = Path.Combine(directory, "Music-A");
        var second = Path.Combine(directory, "Music-B");
        AddFakeTrack(first, "a.mp3");
        AddFakeTrack(second, "b.mp3");
        Require((await library.ScanAsync([first, second])).Snapshot.Tracks.Count == 2,
            "Expected initial two-root index");

        Directory.Move(second, Path.Combine(directory, "Music-B-offline"));
        AddFakeTrack(first, "new.mp3");
        var updated = await library.ScanAsync([first, second]);
        Require(updated.Snapshot.Tracks.Count == 3, "Lost cached tracks from missing root");
        Require(updated.Added == 1 && updated.Removed == 0,
            "Incorrect added/removed counts on partial outage");
    }));

await CheckAsync("Unexpectedly empty root does not erase known music", () =>
    InTemporaryLibrary(async (library, _, directory) =>
    {
        var music = Path.Combine(directory, "Music");
        var track = AddFakeTrack(music, "song.mp3");
        await library.ScanAsync([music]);
        File.Delete(track);

        var result = await library.ScanAsync([music]);
        Require(result.Snapshot.Tracks.Count == 1,
            "Empty root erased the prior index");
        Require(result.Failed > 0, "Suspicious empty root was not flagged");
    }));

await CheckAsync("Explicit removal of a root prunes only that root", () =>
    InTemporaryLibrary(async (library, _, directory) =>
    {
        var first = Path.Combine(directory, "Music-A");
        var second = Path.Combine(directory, "Music-B");
        AddFakeTrack(first, "a.mp3");
        AddFakeTrack(second, "b.mp3");
        await library.ScanAsync([first, second]);

        var partial = await library.ScanAsync([first], explicitlyRemovedRoots: [second]);
        Require(partial.Snapshot.Tracks.Count == 1 && partial.Removed == 1,
            "Explicitly removed root was not pruned");
        var empty = await library.ScanAsync(Array.Empty<string>(), explicitlyRemovedRoots: [first]);
        Require(empty.Snapshot.Tracks.Count == 0 && empty.Removed == 1,
            "Explicit removal of all roots did not clear the index");
    }));

await CheckAsync("Removal authorization is normalized and bounded to the named root", () => InTemporaryLibrary(async (library, paths, folder) =>
{
    var metadata = new FakeMetadata();
    library = new JsonLibraryService(paths, metadata, new TestLogger());
    var a = Path.Combine(folder, "A");
    var b = Path.Combine(folder, "B");
    var sibling = Path.Combine(folder, "B-sibling");
    var other = Path.Combine(folder, "Other");
    var kept = new[] { AddFakeTrack(a, "a.mp3"), AddFakeTrack(sibling, "s.mp3"), AddFakeTrack(other, "o.mp3") };
    AddFakeTrack(b, "b.mp3");
    await library.ScanAsync([a, b, sibling, other]);
    var reads = metadata.Reads;
    var reports = new List<LibraryScanProgress>();
    var result = await library.ScanAsync([a], new ImmediateProgress<LibraryScanProgress>(reports.Add),
        explicitlyRemovedRoots: ["  " + b.ToUpperInvariant() + "/./  ", b + "/", " ", null!]);
    Require(result.Removed == 1 && result.Snapshot.Tracks.Select(t => t.FilePath)
        .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(kept),
        "Removal authorization leaked into an omitted root or prefix sibling");
    Require(reports.All(p => (p.PublishedTracks?.Count ?? 0) == 0), "Removal republished warm tracks");
    Require(metadata.Reads == reads, "Warm scan reread metadata");
    var reopened = new JsonLibraryService(paths, new FakeMetadata(), new TestLogger());
    Require((await reopened.LoadAsync()).Tracks.Select(t => t.FilePath)
        .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(kept), "Bounded removal did not persist");
}));

await CheckAsync("Removed parent cannot delete a configured nested root even during outage", () => InTemporaryLibrary(async (library, paths, folder) =>
{
    var parent = Path.Combine(folder, "Parent");
    var child = Path.Combine(parent, "Child");
    var other = Path.Combine(folder, "Other");
    AddFakeTrack(parent, "parent.mp3");
    var nested = AddFakeTrack(child, "nested.mp3");
    var unrelated = AddFakeTrack(other, "unrelated.mp3");
    await library.ScanAsync([parent, child, other]);
    Directory.Move(child, Path.Combine(folder, "Child-offline"));
    var result = await library.ScanAsync([child], explicitlyRemovedRoots: [parent, child]);
    Require(result.Removed == 1 && result.Failed > 0 && result.Snapshot.Tracks.Select(t => t.FilePath)
        .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals([nested, unrelated]),
        "Removed parent overrode configured nested-root outage protection");
    var reopened = new JsonLibraryService(paths, new FakeMetadata(), new TestLogger());
    Require((await reopened.LoadAsync()).Tracks.Count == 2, "Nested-root retention did not persist");
}));

await CheckAsync("Removed child cannot override a still-configured parent", () => InTemporaryLibrary(async (library, paths, folder) =>
{
    var parent = Path.Combine(folder, "Parent");
    var child = Path.Combine(parent, "Child");
    AddFakeTrack(parent, "parent.mp3");
    AddFakeTrack(child, "nested.mp3");
    await library.ScanAsync([parent, child]);
    var result = await library.ScanAsync([parent], explicitlyRemovedRoots: [child]);
    Require(result.Removed == 0 && result.Snapshot.Tracks.Count == 2,
        "Removed child overrode still-configured parent");
}));

await CheckAsync("Missing files in scanned roots are pruned while omitted roots survive", () => InTemporaryLibrary(async (library, paths, folder) =>
{
    var metadata = new FakeMetadata();
    library = new JsonLibraryService(paths, metadata, new TestLogger());
    var a = Path.Combine(folder, "A");
    var b = Path.Combine(folder, "B");
    var missing = AddFakeTrack(a, "missing.mp3");
    var kept = new[] { AddFakeTrack(a, "kept.mp3"), AddFakeTrack(b, "omitted.mp3") };
    await library.ScanAsync([a, b]);
    File.Delete(missing);
    var reads = metadata.Reads;
    var reports = new List<LibraryScanProgress>();
    var result = await library.ScanAsync([a], new ImmediateProgress<LibraryScanProgress>(reports.Add),
        explicitlyRemovedRoots: []);
    Require(result.Removed == 1 && result.Snapshot.Tracks.Select(t => t.FilePath)
        .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(kept),
        "Normal missing-file pruning or omitted-root retention failed");
    Require(reports.All(p => (p.PublishedTracks?.Count ?? 0) == 0), "Missing-file scan republished warm tracks");
    Require(metadata.Reads == reads, "Warm scan reread metadata");
    var reopened = new JsonLibraryService(paths, new FakeMetadata(), new TestLogger());
    Require((await reopened.LoadAsync()).Tracks.Select(t => t.FilePath)
        .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(kept), "Pruning result did not persist");
}));

await CheckAsync("Cancellation cannot apply explicit removal intent", () => InTemporaryLibrary(async (library, paths, folder) =>
{
    var a = Path.Combine(folder, "A");
    var b = Path.Combine(folder, "B");
    AddFakeTrack(a, "a.mp3");
    AddFakeTrack(b, "b.mp3");
    var first = await library.ScanAsync([a, b]);
    using var cancellation = new CancellationTokenSource();
    var reports = new ImmediateProgress<LibraryScanProgress>(_ => cancellation.Cancel());
    try
    {
        await library.ScanAsync([a], reports, cancellation.Token, [b]);
        throw new InvalidOperationException("Expected cancellation");
    }
    catch (OperationCanceledException) { }
    var reopened = new JsonLibraryService(paths, new FakeMetadata(), new TestLogger());
    var snapshot = await reopened.LoadAsync();
    Require(snapshot.Tracks.Count == 2 && snapshot.LastScanUtc == first.Snapshot.LastScanUtc,
        "Cancellation committed explicit root removal");
}));

await CheckAsync("Relative or malformed removal roots are rejected before scan work", () => InTemporaryLibrary(async (library, paths, folder) =>
{
    var a = Path.Combine(folder, "A");
    var b = Path.Combine(folder, "B");
    AddFakeTrack(a, "a.mp3");
    AddFakeTrack(b, "b.mp3");
    var first = await library.ScanAsync([a, b]);
    var reports = new List<LibraryScanProgress>();
    var invalidRoots = new[] { Path.GetRelativePath(Environment.CurrentDirectory, b), ".", "C:Music", @"\Music", "bad\0root" };
    foreach (var invalid in invalidRoots)
    {
        var rejected = false;
        try
        {
            await library.ScanAsync([], new ImmediateProgress<LibraryScanProgress>(reports.Add),
                explicitlyRemovedRoots: [a, invalid]);
        }
        catch (ArgumentException) { rejected = true; }
        Require(rejected, "Unsafe removal root was accepted: " + invalid);
        var snapshot = await library.LoadAsync();
        Require(snapshot.Tracks.Count == 2 && snapshot.LastScanUtc == first.Snapshot.LastScanUtc,
            "Invalid removal arguments changed the index");
    }
    Require(reports.Count == 0, "Invalid removal arguments started scan work");
}));

Console.WriteLine($"Failures: {failures}");
return failures == 0 ? 0 : 1;

sealed class ImmediateProgress<T>(Action<T> accept) : IProgress<T>
{
    public void Report(T value) => accept(value);
}

sealed class FakeMetadata : IMetadataService
{
    public int Reads { get; private set; }

    public Task<Track> ReadTrackAsync(
        string path, CancellationToken cancellationToken = default)
    {
        Reads++;
        return Task.FromResult(Track.FromPath(path));
    }

    public Task<Stream?> OpenAlbumArtAsync(
        string path, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream?>(null);
}

sealed class TestLogger : IAppLogger
{
    public void Info(string message) => Console.WriteLine(message);
    public void Warning(string message) => Console.WriteLine("WARN " + message);
    public void Error(string message, Exception? error = null) =>
        Console.WriteLine("ERROR " + message + ": " + error?.Message);
}
