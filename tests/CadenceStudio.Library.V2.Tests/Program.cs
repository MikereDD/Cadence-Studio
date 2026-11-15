using System.Text.Json;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;

var failures = 0;

async Task Check(string name, Func<Task> action)
{
    try { await action(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failures++; Console.WriteLine($"FAIL {name}: {error}"); }
}

static void Require(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

static string CreateAudioFile(string folder, string name)
{
    Directory.CreateDirectory(folder);
    var path = Path.Combine(folder, name);
    File.WriteAllBytes(path, [1, 2, 3]);
    return path;
}

static async Task WithLibrary(Func<SqliteLibraryService, AppPaths, FakeMetadata, string, Task> action)
{
    var folder = Path.Combine(Path.GetTempPath(), "CadenceLibraryV2-" + Guid.NewGuid().ToString("N"));
    var paths = new AppPaths(folder);
    var fake = new FakeMetadata();
    // Existing cancellation test is intentionally deterministic at one worker.
    try { await action(new SqliteLibraryService(paths, fake, new TestLogger(), metadataWorkers: 1), paths, fake, folder); }
    finally { Directory.Delete(folder, recursive: true); }
}

await Check("First scan publishes usable batches and persists them", () => WithLibrary(async (db, paths, _, folder) =>
{
    var root = Path.Combine(folder, "Music");
    for (var i = 0; i < 260; i++) CreateAudioFile(root, $"song-{i:D3}.mp3");
    var published = 0;
    var reports = new ImmediateProgress<LibraryScanProgress>(p =>
        published += p.PublishedTracks?.Count ?? 0);
    var result = await db.ScanAsync([root], reports);
    Require(result.Snapshot.Tracks.Count == 260, "Snapshot count incorrect");
    Require(published == 260, "Expected every completed track in progress batches");
    var second = new SqliteLibraryService(paths, new FakeMetadata(), new TestLogger());
    Require((await second.LoadAsync()).Tracks.Count == 260, "Index was not persisted");
    Require(File.Exists(paths.LibraryDatabaseFile), "SQLite database missing");
}));

await Check("Interrupted first scan retains completed work", () => WithLibrary(async (db, paths, fake, folder) =>
{
    var root = Path.Combine(folder, "Music");
    for (var i = 0; i < 8; i++) CreateAudioFile(root, $"song-{i:D3}.mp3");
    fake.CancelAtRead = 5;
    try { await db.ScanAsync([root]); throw new InvalidOperationException("Expected cancellation"); }
    catch (OperationCanceledException) { }
    var second = new SqliteLibraryService(paths, new FakeMetadata(), new TestLogger());
    Require((await second.LoadAsync()).Tracks.Count == 4,
        "Completed tracks were not committed on cancellation");
    var complete = await second.ScanAsync([root]);
    Require(complete.Snapshot.Tracks.Count == 8, "Resumed scan failed");
}));

await Check("Legacy index migrates without being overwritten", () => WithLibrary(async (db, paths, _, folder) =>
{
    var root = Path.Combine(folder, "Music");
    var file = CreateAudioFile(root, "migrated.mp3");
    var legacy = new
    {
        SchemaVersion = 2,
        LastScanUtc = DateTimeOffset.UtcNow,
        Entries = new[] { new {
            FilePath = file,
            Length = new FileInfo(file).Length,
            LastWriteTimeUtc = File.GetLastWriteTimeUtc(file),
            Track = Track.FromPath(file)
        }}
    };
    var json = JsonSerializer.Serialize(legacy);
    File.WriteAllText(paths.LibraryIndexFile, json);
    var result = await db.LoadAsync();
    Require(result.Tracks.Count == 1, "Legacy migration lost track");
    Require(File.ReadAllText(paths.LibraryIndexFile) == json, "Legacy index was changed");
    await db.ScanAsync(Array.Empty<string>());
    var reopened = new SqliteLibraryService(paths, new FakeMetadata(), new TestLogger());
    Require((await reopened.LoadAsync()).Tracks.Count == 0,
        "Old JSON unexpectedly restored explicitly deleted tracks on restart");
}));

await Check("Disconnected and unexpectedly empty roots retain tracks", () => WithLibrary(async (db, _, _, folder) =>
{
    var root = Path.Combine(folder, "Music");
    var song = CreateAudioFile(root, "a.mp3");
    await db.ScanAsync([root]);
    Directory.Move(root, Path.Combine(folder, "Offline"));
    var offline = await db.ScanAsync([root]);
    Require(offline.Snapshot.Tracks.Count == 1 && offline.Removed == 0,
        "Offline drive erased index");
    Directory.Move(Path.Combine(folder, "Offline"), root);
    File.Delete(song);
    var empty = await db.ScanAsync([root]);
    Require(empty.Snapshot.Tracks.Count == 1 && empty.Removed == 0,
        "Unexpectedly empty folder erased index");
}));

await Check("Failed metadata reread keeps previous record", () => WithLibrary(async (db, _, fake, folder) =>
{
    var root = Path.Combine(folder, "Music");
    var song = CreateAudioFile(root, "a.mp3");
    await db.ScanAsync([root]);
    File.WriteAllBytes(song, [1, 2, 3, 4, 5, 6]);
    fake.ThrowOnRead = true;
    var failedScan = await db.ScanAsync([root]);
    Require(failedScan.Failed > 0, "Read error not counted");
    Require(failedScan.Snapshot.Tracks.Count == 1, "Old metadata was lost");
}));

await Check("Partial root outage keeps known tracks from both sources", () => WithLibrary(async (db, _, _, folder) =>
{
    var a = Path.Combine(folder, "A");
    var b = Path.Combine(folder, "B");
    CreateAudioFile(a, "a.mp3");
    CreateAudioFile(b, "b.mp3");
    await db.ScanAsync([a, b]);
    Directory.Move(b, Path.Combine(folder, "B-offline"));
    CreateAudioFile(a, "new.mp3");
    var partial = await db.ScanAsync([a, b]);
    Require(partial.Snapshot.Tracks.Count == 3,
        "Partial outage lost cached metadata from the unavailable root");
    Require(partial.Removed == 0, "Partial outage reported unexpected deletion");
}));

await Check("Unexpected bulk deletion is blocked until separately resolved", () => WithLibrary(async (db, _, _, folder) =>
{
    var root = Path.Combine(folder, "Music");
    for (var i = 0; i < 100; i++) CreateAudioFile(root, $"song-{i:D3}.mp3");
    await db.ScanAsync([root]);
    foreach (var path in Directory.GetFiles(root).Take(60)) File.Delete(path);
    var suspicious = await db.ScanAsync([root]);
    Require(suspicious.Snapshot.Tracks.Count == 100,
        "Unexpected mass removal deleted indexed tracks");
    Require(suspicious.Failed > 0, "Large disappearance was not flagged");
}));

await Check("Removing a configured root prunes its entries", () => WithLibrary(async (db, _, _, folder) =>
{
    var a = Path.Combine(folder, "A");
    var b = Path.Combine(folder, "B");
    CreateAudioFile(a, "a.mp3");
    CreateAudioFile(b, "b.mp3");
    await db.ScanAsync([a, b]);
    Require((await db.ScanAsync([a])).Snapshot.Tracks.Count == 1, "Did not remove root B");
    Require((await db.ScanAsync([])).Snapshot.Tracks.Count == 0, "Did not clear all roots");
}));

await Check("Unchanged files do not reread tags", () => WithLibrary(async (db, _, fake, folder) =>
{
    var root = Path.Combine(folder, "Music");
    CreateAudioFile(root, "a.mp3");
    await db.ScanAsync([root]);
    var first = fake.Reads;
    await db.ScanAsync([root]);
    Require(fake.Reads == first, "Metadata unnecessarily reread");
}));

await Check("Parallel metadata workers are bounded and instrumented", async () =>
{
    foreach (var workers in new[] { 2, 4, 8 })
    {
        await WithLibrary(async (_, paths, fake, folder) =>
        {
            var root = Path.Combine(folder, "Music");
            for (var i = 0; i < 64; i++) CreateAudioFile(root, $"track-{i:D3}.mp3");
            fake.ReadDelayMs = 12;
            var engine = new SqliteLibraryService(paths, fake, new TestLogger(), workers);
            var result = await engine.ScanAsync([root]);
            Require(result.Snapshot.Tracks.Count == 64, "Parallel scan lost a track");
            Require(fake.PeakActiveReads > 1 && fake.PeakActiveReads <= workers,
                $"Worker concurrency outside bounds at {workers}: {fake.PeakActiveReads}");
            Require(result.Timings is not null, "No scan timings were returned");
            Require(result.Timings!.TagReadCalls == 64 && result.Timings.Workers == workers,
                "Incorrect tag-read count or worker telemetry");
            Require(result.Timings.TotalMilliseconds > 0 && result.Timings.DiscoveryMilliseconds >= 0,
                "Invalid stage timings");
        });
    }
});

await Check("Warm scan skips database writes, tags and visual batches", () =>
    WithLibrary(async (db, paths, fake, folder) =>
    {
        var root = Path.Combine(folder, "Music");
        for (var i = 0; i < 150; i++) CreateAudioFile(root, $"song-{i:D3}.mp3");
        var first = await db.ScanAsync([root]);
        Require(first.Snapshot.Tracks.Count == 150, "Initial scan incomplete");
        var reads = fake.Reads;
        var republished = 0;
        var progress = new ImmediateProgress<LibraryScanProgress>(item =>
            republished += item.PublishedTracks?.Count ?? 0);
        var second = await db.ScanAsync([root], progress);
        Require(second.Added == 0 && second.Updated == 0, "Unexpected warm changes");
        Require(republished == 0, "Warm scan republished unchanged tracks to WPF");
        Require(fake.Reads == reads && second.Timings?.TagReadCalls == 0,
            "Warm scan reread unchanged metadata");
        var reopened = new SqliteLibraryService(paths, new FakeMetadata(), new TestLogger());
        Require((await reopened.LoadAsync()).Tracks.Count == 150, "Warm scan damaged persisted index");
    }));

Console.WriteLine($"Library V2 test failures: {failures}");
return failures == 0 ? 0 : 1;


sealed class ImmediateProgress<T>(Action<T> accept) : IProgress<T>
{
    public void Report(T value) => accept(value);
}

sealed class FakeMetadata : IMetadataService
{
    private int _reads;
    private int _active;
    private int _peak;
    public int Reads => Volatile.Read(ref _reads);
    public int PeakActiveReads => Volatile.Read(ref _peak);
    public int CancelAtRead { get; set; }
    public int ReadDelayMs { get; set; }
    public bool ThrowOnRead { get; set; }

    public async Task<Track> ReadTrackIndexAsync(
        string path, CancellationToken cancellationToken = default)
    {
        var readNumber = Interlocked.Increment(ref _reads);
        if (CancelAtRead > 0 && readNumber == CancelAtRead)
            throw new OperationCanceledException("Simulated cancellation", cancellationToken);
        if (ThrowOnRead) throw new IOException("Simulated temporary read failure");

        var active = Interlocked.Increment(ref _active);
        while (true)
        {
            var currentPeak = Volatile.Read(ref _peak);
            if (active <= currentPeak ||
                Interlocked.CompareExchange(ref _peak, active, currentPeak) == currentPeak)
                break;
        }
        try
        {
            if (ReadDelayMs > 0) await Task.Delay(ReadDelayMs, cancellationToken);
            return Track.FromPath(path);
        }
        finally { Interlocked.Decrement(ref _active); }
    }

    public Task<Track> ReadTrackAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult(Track.FromPath(path));

    public Task<Stream?> OpenAlbumArtAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream?>(null);
}

sealed class TestLogger : IAppLogger
{
    public void Info(string message) => Console.WriteLine(message);
    public void Warning(string message) => Console.WriteLine("WARN " + message);
    public void Error(string message, Exception? exception = null) =>
        Console.WriteLine("ERROR " + message + " " + exception?.Message);
}
