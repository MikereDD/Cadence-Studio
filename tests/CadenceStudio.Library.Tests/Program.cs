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

        var partial = await library.ScanAsync([first]);
        Require(partial.Snapshot.Tracks.Count == 1 && partial.Removed == 1,
            "Explicitly removed root was not pruned");
        var empty = await library.ScanAsync(Array.Empty<string>());
        Require(empty.Snapshot.Tracks.Count == 0 && empty.Removed == 1,
            "Explicit removal of all roots did not clear the index");
    }));

Console.WriteLine($"Failures: {failures}");
return failures == 0 ? 0 : 1;

sealed class FakeMetadata : IMetadataService
{
    public Task<Track> ReadTrackAsync(
        string path, CancellationToken cancellationToken = default) =>
        Task.FromResult(Track.FromPath(path));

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
