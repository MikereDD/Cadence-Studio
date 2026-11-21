using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using Microsoft.Data.Sqlite;

namespace CadenceStudio.Infrastructure.Services;

/// <summary>
/// Progressive, crash-resilient library index. A completed batch is immediately
/// persisted; an interrupted scan never prunes old rows. Artwork is not indexed.
/// </summary>
public sealed class SqliteLibraryService : ILibraryService
{
    private const int BatchSize = 128;
    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".m4a", ".aac", ".wma", ".ogg", ".opus", ".aiff", ".aif"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly AppPaths _paths;
    private readonly IMetadataService _metadata;
    private readonly IAppLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly int _metadataWorkers;
    private bool _initialized;

    public SqliteLibraryService(
        AppPaths paths, IMetadataService metadata, IAppLogger logger, int metadataWorkers = 4)
    {
        if (metadataWorkers is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(metadataWorkers), "Use 1–16 metadata workers.");
        _paths = paths;
        _metadata = metadata;
        _logger = logger;
        _metadataWorkers = metadataWorkers;
    }

    public async Task<LibrarySnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
            return ReadSnapshot(db, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    public async Task<LibraryScanResult> ScanAsync(
        IEnumerable<string> roots,
        IProgress<LibraryScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? explicitlyRemovedRoots = null)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var removedRoots = (explicitlyRemovedRoots ?? [])
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root =>
            {
                var path = root.Trim();
                if (!Path.IsPathFullyQualified(path))
                    throw new ArgumentException("Removed roots must be fully qualified paths.", nameof(explicitlyRemovedRoots));
                return Path.GetFullPath(path);
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var scanWatch = Stopwatch.StartNew();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var db = await OpenAsync(cancellationToken).ConfigureAwait(false);
            var discoveryWatch = Stopwatch.StartNew();
            var configuredRoots = roots
                .Where(root => !string.IsNullOrWhiteSpace(root))
                .Select(root => Path.GetFullPath(root.Trim()))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (configuredRoots.Length == 0 && removedRoots.Length == 0)
                return new LibraryScanResult(ReadSnapshot(db, cancellationToken), 0, 0, 0, 0, 0);

            var previous = ReadStoredEntries(db, cancellationToken);
            var availableRoots = configuredRoots.Where(Directory.Exists).ToArray();
            var failedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failed = 0;
            var added = 0;
            var updated = 0;
            var processed = 0;

            foreach (var root in configuredRoots.Except(availableRoots, StringComparer.OrdinalIgnoreCase))
            {
                failedDirectories.Add(root);
                failed++;
                _logger.Warning($"Library root unavailable; retaining indexed tracks: {root}");
            }

            progress?.Report(new LibraryScanProgress("Discovering music files", 0, 0, 0, failed, null));

            foreach (var root in availableRoots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var path in EnumerateAudioFiles(root, directory =>
                {
                    failedDirectories.Add(directory);
                    failed++;
                    _logger.Warning($"Cannot enumerate library directory; retaining old entries: {directory}");
                }, cancellationToken))
                {
                    discovered.Add(path);
                    if (discovered.Count % 250 == 0)
                    {
                        progress?.Report(new LibraryScanProgress(
                            "Discovering music files", discovered.Count, 0, 0, failed, path));
                    }
                }
            }

            var files = discovered.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
            discoveryWatch.Stop();
            var indexWatch = Stopwatch.StartNew();
            var tagReadTicks = 0L;
            var tagReadCalls = 0L;
            var commitTicks = 0L;
            var pending = new List<StagedTrack>(BatchSize);
            var stagedForUi = new List<Track>(BatchSize);
            var scanSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Only changed/new records need database writes or WPF updates.
            // An unchanged track remains in SQLite and stays visible without a redraw.
            void PublishBatch()
            {
                if (pending.Count == 0) return;
                var started = Stopwatch.GetTimestamp();
                CommitTracks(db, pending);
                commitTicks += Stopwatch.GetTimestamp() - started;
                progress?.Report(new LibraryScanProgress(
                    "Reading tags and updating index", files.Length, processed,
                    scanSeen.Count, failed, null, stagedForUi.ToArray()));
                pending.Clear();
                stagedForUi.Clear();
            }

            async ValueTask<IndexedFile> ReadFileAsync(string path, CancellationToken token)
            {
                long length = 0;
                long writeTicks = 0;
                try
                {
                    var info = new FileInfo(path);
                    length = info.Length;
                    writeTicks = info.LastWriteTimeUtc.Ticks;
                    Track? track;
                    var existed = previous.TryGetValue(path, out var old);
                    if (existed && old is not null &&
                        old.Length == length && old.LastWriteTicks == writeTicks)
                    {
                        // The row is already persisted. Avoid JSON deserialization and
                        // any SQLite write or WPF notification for an unchanged song.
                        return new IndexedFile(null, length, writeTicks, false, false, false);
                    }

                    var started = Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref tagReadCalls);
                    try
                    {
                        track = await _metadata.ReadTrackIndexAsync(path, token).ConfigureAwait(false);
                    }
                    finally
                    {
                        Interlocked.Add(ref tagReadTicks, Stopwatch.GetTimestamp() - started);
                    }
                    return new IndexedFile(track, length, writeTicks, !existed, existed, false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception exception)
                {
                    _logger.Error($"Library indexing failed; preserving previous metadata: {path}", exception);
                    if (previous.TryGetValue(path, out var old))
                    {
                        try
                        {
                            var retained = JsonSerializer.Deserialize<Track>(old.MetadataJson, JsonOptions);
                            return new IndexedFile(retained, old.Length, old.LastWriteTicks,
                                false, false, true);
                        }
                        catch (Exception badMetadata)
                        {
                            _logger.Error($"Previously indexed metadata is unreadable: {path}", badMetadata);
                        }
                    }
                    return new IndexedFile(null, 0, 0, false, false, true);
                }
            }

            // Bounded concurrency, deterministic batch persistence, and no database
            // writes from metadata workers. Partial completed results are committed
            // before cancellation escapes this method.
            foreach (var group in files.Chunk(BatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var results = new IndexedFile?[group.Length];
                var cancelled = false;
                try
                {
                    await Parallel.ForEachAsync(
                        Enumerable.Range(0, group.Length),
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = _metadataWorkers,
                            CancellationToken = cancellationToken
                        },
                        async (index, token) =>
                        {
                            results[index] = await ReadFileAsync(group[index], token)
                                .ConfigureAwait(false);
                        }).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelled = true;
                }
                catch (AggregateException error) when (
                    error.Flatten().InnerExceptions.All(inner => inner is OperationCanceledException))
                {
                    cancelled = true;
                }

                for (var index = 0; index < results.Length; index++)
                {
                    var item = results[index];
                    if (item is null) continue;
                    processed++;
                    if (item.Failed) failed++;
                    var path = group[index];
                    scanSeen.Add(path);
                    if (item.Track is null) continue;
                    if (item.Added || item.Updated)
                    {
                        var track = item.Track with
                        {
                            FilePath = path,
                            ArtworkBytes = null,
                            ArtworkSource = "Indexed metadata"
                        };
                        pending.Add(new StagedTrack(path, item.Length, item.Ticks,
                            JsonSerializer.Serialize(track, JsonOptions)));
                        stagedForUi.Add(track);
                        if (item.Added) added++;
                        if (item.Updated) updated++;
                    }
                }

                PublishBatch();
                progress?.Report(new LibraryScanProgress(
                    "Reading tags and updating index", files.Length, processed,
                    scanSeen.Count, failed, null));
                if (cancelled || cancellationToken.IsCancellationRequested)
                {
                    _logger.Warning($"Library scan cancelled; {scanSeen.Count} processed tracks are safely persisted.");
                    throw new OperationCanceledException(cancellationToken);
                }
            }
            indexWatch.Stop();

            foreach (var root in availableRoots)
            {
                if (!Directory.Exists(root))
                {
                    failedDirectories.Add(root);
                    failed++;
                    _logger.Warning($"Library root disappeared during scan: {root}");
                    continue;
                }

                var hadBefore = previous.Keys.Any(path => WithinRoot(path, root));
                if (hadBefore && !discovered.Any(path => WithinRoot(path, root)))
                {
                    failedDirectories.Add(root);
                    failed++;
                    _logger.Warning($"Unexpectedly empty library root; retaining old entries: {root}");
                }

                // An unannounced mass removal is more likely to be an outage than
                // an intentional deletion. Explicit removal of the root still works.
                var priorCount = previous.Keys.Count(path => WithinRoot(path, root));
                var absentCount = previous.Keys.Count(path =>
                    WithinRoot(path, root) && !discovered.Contains(path));
                if (priorCount >= 50 && absentCount >= 50 && absentCount > priorCount / 4)
                {
                    failedDirectories.Add(root);
                    failed++;
                    _logger.Warning($"Large library disappearance ({absentCount}/{priorCount}) blocked for {root}");
                }
            }

            // Do not discard any previous entries on cancellation or failed discovery.
            // The scan can only prune after all work and all root checks have finished.
            var removed = 0;
            var deletedPaths = new List<string>();
            foreach (var path in previous.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var belongsToConfiguredRoot = configuredRoots.Any(root => WithinRoot(path, root));
                if (!belongsToConfiguredRoot)
                {
                    // Absence from settings is not deletion authorization. A removed
                    // parent also cannot override a still-configured nested root.
                    if (removedRoots.Any(root => WithinRoot(path, root)))
                        deletedPaths.Add(path);
                }
                else if (!discovered.Contains(path) &&
                         !failedDirectories.Any(directory => WithinRoot(path, directory)))
                {
                    deletedPaths.Add(path);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            using (var tx = db.BeginTransaction())
            {
                using var delete = db.CreateCommand();
                delete.Transaction = tx;
                delete.CommandText = "DELETE FROM Tracks WHERE FilePath = $path;";
                var parameter = delete.Parameters.Add("$path", SqliteType.Text);
                foreach (var path in deletedPaths)
                {
                    parameter.Value = path;
                    removed += delete.ExecuteNonQuery();
                }

                using var meta = db.CreateCommand();
                meta.Transaction = tx;
                meta.CommandText = "INSERT INTO Meta(Key, Value) VALUES('LastScanUtc', $utc) " +
                                   "ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
                meta.Parameters.AddWithValue("$utc", DateTimeOffset.UtcNow.ToString("O"));
                meta.ExecuteNonQuery();
                tx.Commit();
            }

            var snapshot = ReadSnapshot(db, cancellationToken);
            progress?.Report(new LibraryScanProgress(
                "Library scan complete", files.Length, processed,
                snapshot.Tracks.Count, failed, null));
            scanWatch.Stop();
            var timings = new LibraryScanTimings(
                discoveryWatch.Elapsed.TotalMilliseconds,
                indexWatch.Elapsed.TotalMilliseconds,
                StopwatchTicksToMs(commitTicks),
                scanWatch.Elapsed.TotalMilliseconds,
                tagReadCalls,
                StopwatchTicksToMs(Interlocked.Read(ref tagReadTicks)),
                _metadataWorkers);
            _logger.Info($"Library V2 scan complete. Files={files.Length}, Indexed={snapshot.Tracks.Count}, " +
                         $"Added={added}, Updated={updated}, Removed={removed}, Failed={failed}. " +
                         $"DiscoveryMs={timings.DiscoveryMilliseconds:F0}, IndexMs={timings.IndexingMilliseconds:F0}, " +
                         $"DbWriteMs={timings.CommitMilliseconds:F0}, TagCalls={timings.TagReadCalls}, " +
                         $"TagCumulativeMs={timings.TagReadCumulativeMilliseconds:F0}, " +
                         $"TotalMs={timings.TotalMilliseconds:F0}, Workers={timings.Workers}.");
            return new LibraryScanResult(snapshot, files.Length, added, updated, removed, failed, timings);
        }
        finally { _gate.Release(); }
    }

    public async IAsyncEnumerable<Track> SearchAsync(
        string query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(cancellationToken).ConfigureAwait(false);
        foreach (var track in snapshot.Tracks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(query) ||
                new[] { track.Title, track.Artist, track.Album, track.Genre, track.FilePath }
                    .Any(text => text?.Contains(query, StringComparison.CurrentCultureIgnoreCase) == true))
            {
                yield return track;
            }
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _paths.LibraryDatabaseFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        var db = new SqliteConnection(builder.ToString());
        try
        {
            await db.OpenAsync(cancellationToken).ConfigureAwait(false);
            // Connection-scoped pragmas must run on every connection, not just
            // during first-time schema initialization.
            using (var configure = db.CreateCommand())
            {
                configure.CommandText = "PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
                configure.ExecuteNonQuery();
            }
            if (!_initialized)
            {
                using var setup = db.CreateCommand();
                setup.CommandText = """
                    PRAGMA journal_mode=WAL;
                    CREATE TABLE IF NOT EXISTS Tracks (
                        FilePath TEXT PRIMARY KEY COLLATE NOCASE,
                        Length INTEGER NOT NULL,
                        LastWriteTicks INTEGER NOT NULL,
                        MetadataJson TEXT NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS Meta (
                        Key TEXT PRIMARY KEY,
                        Value TEXT NOT NULL
                    );
                    """;
                setup.ExecuteNonQuery();
                MigrateLegacyIndex(db);
                _initialized = true;
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private void MigrateLegacyIndex(SqliteConnection db)
    {
        // A migration marker is essential: a legitimately emptied V2 index must
        // never repopulate itself from an old JSON file on the next launch.
        using (var check = db.CreateCommand())
        {
            check.CommandText = "SELECT Value FROM Meta WHERE Key='LegacyMigrationDone';";
            if (check.ExecuteScalar() is not null) return;
        }

        using var tx = db.BeginTransaction();
        try
        {
            using var count = db.CreateCommand();
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM Tracks;";
            var alreadyIndexed = Convert.ToInt64(count.ExecuteScalar()) != 0;
            var imported = 0;
            if (!alreadyIndexed && File.Exists(_paths.LibraryIndexFile))
            {
                using var source = JsonDocument.Parse(File.ReadAllText(_paths.LibraryIndexFile));
                if (source.RootElement.TryGetProperty("Entries", out var entries) &&
                    entries.ValueKind == JsonValueKind.Array)
                {
                    using var command = CreateUpsert(db, tx);
                    foreach (var entry in entries.EnumerateArray())
                    {
                        if (!entry.TryGetProperty("FilePath", out var pathElement) ||
                            !entry.TryGetProperty("Track", out var trackElement)) continue;
                        var path = pathElement.GetString();
                        if (string.IsNullOrWhiteSpace(path)) continue;
                        var track = JsonSerializer.Deserialize<Track>(trackElement.GetRawText(), JsonOptions);
                        if (track is null) continue;
                        track = track with { FilePath = Path.GetFullPath(path), ArtworkBytes = null };
                        var length = entry.TryGetProperty("Length", out var lengthElement)
                            ? lengthElement.GetInt64() : 0;
                        var ticks = entry.TryGetProperty("LastWriteTimeUtc", out var dateElement)
                            ? dateElement.GetDateTime().Ticks : 0;
                        ExecuteUpsert(command, new StagedTrack(track.FilePath, length, ticks,
                            JsonSerializer.Serialize(track, JsonOptions)));
                        imported++;
                    }
                }

                if (source.RootElement.TryGetProperty("LastScanUtc", out var scanTime) &&
                    scanTime.ValueKind == JsonValueKind.String)
                {
                    using var scan = db.CreateCommand();
                    scan.Transaction = tx;
                    scan.CommandText = "INSERT INTO Meta(Key, Value) VALUES('LastScanUtc', $utc) " +
                                       "ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
                    scan.Parameters.AddWithValue("$utc", scanTime.GetString()!);
                    scan.ExecuteNonQuery();
                }
            }

            using var marker = db.CreateCommand();
            marker.Transaction = tx;
            marker.CommandText = "INSERT INTO Meta(Key, Value) VALUES('LegacyMigrationDone','1') " +
                                 "ON CONFLICT(Key) DO UPDATE SET Value=excluded.Value;";
            marker.ExecuteNonQuery();
            tx.Commit();
            if (imported > 0)
                _logger.Info($"Library V2 migrated {imported} tracks from JSON without modifying it.");
        }
        catch (Exception exception)
        {
            _logger.Error("Library V2 migration failed; legacy JSON left unchanged.", exception);
            throw;
        }
    }

    private static Dictionary<string, StoredTrack> ReadStoredEntries(
        SqliteConnection db, CancellationToken cancellationToken)
    {
        using var command = db.CreateCommand();
        command.CommandText = "SELECT FilePath, Length, LastWriteTicks, MetadataJson FROM Tracks;";
        using var reader = command.ExecuteReader();
        var stored = new Dictionary<string, StoredTrack>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            stored[reader.GetString(0)] = new StoredTrack(reader.GetInt64(1),
                reader.GetInt64(2), reader.GetString(3));
        }
        return stored;
    }

    private static LibrarySnapshot ReadSnapshot(SqliteConnection db, CancellationToken cancellationToken)
    {
        var tracks = new List<Track>();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT MetadataJson FROM Tracks ORDER BY FilePath COLLATE NOCASE;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var track = JsonSerializer.Deserialize<Track>(reader.GetString(0), JsonOptions);
                if (track is not null) tracks.Add(track with { ArtworkBytes = null });
            }
        }

        DateTimeOffset? lastScan = null;
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT Value FROM Meta WHERE Key='LastScanUtc';";
            if (command.ExecuteScalar() is string text && DateTimeOffset.TryParse(text, out var parsed))
                lastScan = parsed;
        }
        return new LibrarySnapshot(tracks, lastScan);
    }

    private static void CommitTracks(SqliteConnection db, List<StagedTrack> tracks)
    {
        using var tx = db.BeginTransaction();
        using var cmd = CreateUpsert(db, tx);
        foreach (var track in tracks) ExecuteUpsert(cmd, track);
        tx.Commit();
    }

    private static SqliteCommand CreateUpsert(SqliteConnection db, SqliteTransaction tx)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            INSERT INTO Tracks(FilePath, Length, LastWriteTicks, MetadataJson)
            VALUES($path, $length, $ticks, $json)
            ON CONFLICT(FilePath) DO UPDATE SET
                Length=excluded.Length,
                LastWriteTicks=excluded.LastWriteTicks,
                MetadataJson=excluded.MetadataJson;
            """;
        command.Parameters.Add("$path", SqliteType.Text);
        command.Parameters.Add("$length", SqliteType.Integer);
        command.Parameters.Add("$ticks", SqliteType.Integer);
        command.Parameters.Add("$json", SqliteType.Text);
        return command;
    }

    private static void ExecuteUpsert(SqliteCommand command, StagedTrack track)
    {
        command.Parameters["$path"].Value = track.Path;
        command.Parameters["$length"].Value = track.Length;
        command.Parameters["$ticks"].Value = track.Ticks;
        command.Parameters["$json"].Value = track.Json;
        command.ExecuteNonQuery();
    }

    private static IEnumerable<string> EnumerateAudioFiles(
        string root, Action<string> onError, CancellationToken cancellationToken)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Pop();
            string[] files;
            string[] folders;
            try { files = Directory.GetFiles(directory); }
            catch { onError(directory); continue; }
            foreach (var path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (AudioExtensions.Contains(Path.GetExtension(path)))
                    yield return Path.GetFullPath(path);
            }
            try { folders = Directory.GetDirectories(directory); }
            catch { onError(directory); continue; }
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(folder);
                }
                catch { onError(folder); }
            }
        }
    }

    private static bool WithinRoot(string path, string root)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static double StopwatchTicksToMs(long ticks) =>
        ticks * 1000.0 / Stopwatch.Frequency;

    private sealed record IndexedFile(
        Track? Track, long Length, long Ticks, bool Added, bool Updated, bool Failed);
    private sealed record StagedTrack(string Path, long Length, long Ticks, string Json);
    private sealed record StoredTrack(long Length, long LastWriteTicks, string MetadataJson);
}
