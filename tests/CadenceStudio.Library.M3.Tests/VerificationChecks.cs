using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;
using Microsoft.Data.Sqlite;
using static CadenceStudio.Library.M3.Tests.Program;

namespace CadenceStudio.Library.M3.Tests;

internal static class VerificationChecks
{
    public static async Task RunAsync(Func<string, Func<Task>, Task> check)
    {
        await check("Root survives a separate process exiting without application shutdown", async () =>
        {
            using var fixture = new Fixture();
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--save-root-and-exit");
            start.ArgumentList.Add(fixture.DirectoryPath);
            start.ArgumentList.Add(fixture.Music());
            using var worker = Process.Start(start) ?? throw new InvalidOperationException("Worker could not start.");
            var stdout = worker.StandardOutput.ReadToEndAsync();
            var stderr = worker.StandardError.ReadToEndAsync();
            try { await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            finally { if (!worker.HasExited) { worker.Kill(entireProcessTree: true); worker.WaitForExit(); } }
            Require(worker.ExitCode == 0, $"Root-save worker failed: {await stdout} {await stderr}");
            var settings = await new JsonSessionService(fixture.Paths, fixture.Logger).LoadAsync();
            using var restarted = fixture.ViewModel(settings);
            Require(restarted.LibraryRoots.SequenceEqual([fixture.Music()]), "Root disappeared across process restart without Shutdown.");
        });

        await check("Warm scan preserves schema and performs zero track writes", async () =>
        {
            using var fixture = new Fixture();
            var root = fixture.Music();
            Directory.CreateDirectory(root);
            for (var i = 0; i < 150; i++) File.WriteAllBytes(Path.Combine(root, $"song-{i:D3}.mp3"), [1]);
            var engine = new SqliteLibraryService(fixture.Paths, fixture.Metadata, fixture.Logger);
            await engine.ScanAsync([root]);
            var schema = Schema(fixture.Paths.LibraryDatabaseFile);
            Require(schema.Contains("CREATE TABLE Tracks", StringComparison.Ordinal) && schema.Contains("CREATE TABLE Meta", StringComparison.Ordinal), "Expected V2 schema is missing.");
            // Instrument only this disposable fixture, never an owner profile.
            using (var db = Open(fixture.Paths.LibraryDatabaseFile, readOnly: false))
            {
                using var command = db.CreateCommand();
                command.CommandText = """
                    CREATE TABLE TestTrackWrites (Count INTEGER NOT NULL);
                    INSERT INTO TestTrackWrites VALUES (0);
                    CREATE TRIGGER TestInsert AFTER INSERT ON Tracks BEGIN UPDATE TestTrackWrites SET Count=Count+1; END;
                    CREATE TRIGGER TestUpdate AFTER UPDATE ON Tracks BEGIN UPDATE TestTrackWrites SET Count=Count+1; END;
                    CREATE TRIGGER TestDelete AFTER DELETE ON Tracks BEGIN UPDATE TestTrackWrites SET Count=Count+1; END;
                    """;
                command.ExecuteNonQuery();
            }
            var before = TrackFingerprint(fixture.Paths.LibraryDatabaseFile);
            var reads = fixture.Metadata.Reads;
            var published = 0;
            var result = await engine.ScanAsync([root], new DirectProgress<LibraryScanProgress>(p => published += p.PublishedTracks?.Count ?? 0));
            using (var db = Open(fixture.Paths.LibraryDatabaseFile))
            {
                using var command = db.CreateCommand();
                command.CommandText = "SELECT Count FROM TestTrackWrites;";
                Require((long)command.ExecuteScalar()! == 0, "Warm scan inserted, updated or deleted track rows.");
            }
            Require(fixture.Metadata.Reads == reads && result.Timings?.TagReadCalls == 0 && published == 0, "Warm scan read tags or published unchanged tracks.");
            Require(result.Timings?.CommitMilliseconds == 0, "Warm scan performed track-batch commits.");
            Require(before == TrackFingerprint(fixture.Paths.LibraryDatabaseFile), "Track content changed during warm scan.");
            using (var db = Open(fixture.Paths.LibraryDatabaseFile, readOnly: false))
            {
                using var command = db.CreateCommand();
                command.CommandText = "DROP TRIGGER TestInsert; DROP TRIGGER TestUpdate; DROP TRIGGER TestDelete; DROP TABLE TestTrackWrites;";
                command.ExecuteNonQuery();
            }
            Require(schema == Schema(fixture.Paths.LibraryDatabaseFile), "Application scan changed SQLite schema.");
        });

        var copy = Environment.GetEnvironmentVariable("CADENCE_M3_BENCHMARK_COPY");
        if (string.IsNullOrWhiteSpace(copy)) return;
        await check("M2 copied profile startup and unchanged warm scan benchmark", async () =>
        {
            var full = Path.GetFullPath(copy);
            var allowed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
            Require(full.StartsWith(allowed, StringComparison.OrdinalIgnoreCase), "Benchmark must use a disposable copy beneath the test fixture directory.");
            var paths = new AppPaths(full);
            var logger = new TestLogger();
            var metadata = new NoMetadataReads();
            var session = new JsonSessionService(paths, logger);
            var settings = await session.LoadAsync();
            Require(settings.LibraryRoots.Count > 0, "Copied benchmark session has no saved roots.");
            var schema = Schema(paths.LibraryDatabaseFile);
            var before = TrackFingerprint(paths.LibraryDatabaseFile);
            Require(settings.LibraryRoots.Count == 1, "This benchmark requires the accepted single-root layout.");
            var expectedFolders = ExpectedSingleRootFolders(paths.LibraryDatabaseFile, settings.LibraryRoots[0]);
            var engine = new SqliteLibraryService(paths, metadata, logger);
            using var fixture = new Fixture();
            using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = settings.LibraryRoots.ToList() }, session, engine);
            var timer = Stopwatch.StartNew();
            await vm.InitializeLibraryAsync();
            timer.Stop();
            Require(vm.LibraryFolders.Sum(node => node.TrackCount) == 41245, "Copied M2 snapshot did not restore 41,245 tracks.");
            Require(expectedFolders.SetEquals(vm.LibraryFolders.Select(node => node.FullPath)),
                "Copied M2 hierarchy differs from the saved track paths under its configured root.");
            var published = 0;
            var warm = await engine.ScanAsync(settings.LibraryRoots, new DirectProgress<LibraryScanProgress>(p => published += p.PublishedTracks?.Count ?? 0));
            Require(warm.Added == 0 && warm.Updated == 0 && warm.Removed == 0 && warm.Failed == 0, "Real-media warm comparison was not unchanged; do not treat it as a matched benchmark.");
            Require(metadata.Reads == 0 && warm.Timings?.TagReadCalls == 0 && warm.Timings.CommitMilliseconds == 0 && published == 0,
                "Warm scan regressed tags, track-batch commits or visual batches.");
            Require(before == TrackFingerprint(paths.LibraryDatabaseFile), "Warm benchmark modified copied track records.");
            Require(schema == Schema(paths.LibraryDatabaseFile), "Warm benchmark changed V2 schema.");
            Console.WriteLine(fixture.Logger.Messages.Single(message => message.StartsWith("Library startup ready.", StringComparison.Ordinal)));
            Console.WriteLine($"BENCHMARK StartupTotalMs={timer.Elapsed.TotalMilliseconds:F3}; WarmTotalMs={warm.Timings!.TotalMilliseconds:F3}; DiscoveryMs={warm.Timings.DiscoveryMilliseconds:F3}; IndexMs={warm.Timings.IndexingMilliseconds:F3}; TagCalls={metadata.Reads}; TrackBatchWriteMs={warm.Timings.CommitMilliseconds}; PublishedTracks={published}; TopFolders={vm.LibraryFolders.Count}; Tracks={warm.Snapshot.Tracks.Count}; SchemaUnchanged=True; TrackRowsUnchanged=True");
        });
    }

    private static SqliteConnection Open(string file, bool readOnly = true)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    private static string Schema(string file)
    {
        using var db = Open(file);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE sql IS NOT NULL ORDER BY name;";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read()) rows.Add(reader.GetString(0));
        return string.Join('\n', rows);
    }

    private static HashSet<string> ExpectedSingleRootFolders(string file, string root)
    {
        using var db = Open(file);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT FilePath FROM Tracks;";
        using var reader = command.ExecuteReader();
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            var path = reader.GetString(0);
            var relative = Path.GetRelativePath(root, path);
            Require(!relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative),
                "The benchmark contains tracks outside its configured root.");
            var directory = Path.GetDirectoryName(relative);
            var first = directory?.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            folders.Add(first is null ? root : Path.Combine(root, first));
        }
        return folders;
    }

    private static string TrackFingerprint(string file)
    {
        using var db = Open(file);
        using var command = db.CreateCommand();
        command.CommandText = "SELECT FilePath,Length,LastWriteTicks,MetadataJson FROM Tracks ORDER BY FilePath COLLATE NOCASE;";
        using var reader = command.ExecuteReader();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while (reader.Read())
        {
            for (var i = 0; i < 4; i++)
            {
                var bytes = Encoding.UTF8.GetBytes(Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture)!);
                hash.AppendData(BitConverter.GetBytes(bytes.Length));
                hash.AppendData(bytes);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}

internal sealed class DirectProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

internal sealed class NoMetadataReads : IMetadataService
{
    public int Reads { get; private set; }
    public Task<Track> ReadTrackIndexAsync(string path, CancellationToken cancellationToken = default)
    {
        Reads++;
        throw new InvalidOperationException("Metadata reads are forbidden in an unchanged warm benchmark.");
    }
    public Task<Track> ReadTrackAsync(string path, CancellationToken cancellationToken = default) => ReadTrackIndexAsync(path, cancellationToken);
    public Task<Stream?> OpenAlbumArtAsync(string path, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Artwork reads are not part of library hydration.");
}
