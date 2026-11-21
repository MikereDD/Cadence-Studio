using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;

namespace CadenceStudio.Library.M3.Tests;

internal sealed class Fixture : IDisposable
{
    public string DirectoryPath { get; } = Path.Combine(Path.GetTempPath(), "CadenceM3-" + Guid.NewGuid().ToString("N"));
    public AppPaths Paths { get; }
    public TestLogger Logger { get; } = new();
    public TestMetadata Metadata { get; } = new();
    public TestPicker Picker { get; } = new();
    public TestLibrary Library { get; } = new();
    public Fixture() => Paths = new AppPaths(DirectoryPath);
    public MainWindowViewModel ViewModel(AppSettings? settings = null, ISessionService? session = null,
        ILibraryService? library = null) => new(new TestPlayback(), Metadata, new TestEnrichment(),
            library ?? Library, new TestPlaylists(), session ?? new JsonSessionService(Paths, Logger),
            Picker, Picker, Logger, settings ?? new AppSettings());
    public string Music(string relative = "Music") => Path.Combine(DirectoryPath, relative);
    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
}

internal sealed class ControlledSession(ISessionService inner) : ISessionService
{
    public bool Hold { get; set; }
    public bool Fail { get; set; }
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _active;
    public int MaximumActive { get; private set; }
    public bool MutatedInput { get; private set; }
    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => inner.LoadAsync(cancellationToken);
    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        var rootsAtCall = settings.LibraryRoots.ToArray();
        MaximumActive = Math.Max(MaximumActive, ++_active);
        try
        {
            if (Hold) await Release.Task.ConfigureAwait(false);
            if (!settings.LibraryRoots.SequenceEqual(rootsAtCall)) MutatedInput = true;
            if (Fail) throw new IOException("Injected session-save failure.");
            await inner.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        finally { _active--; }
    }
}

internal sealed class TestPicker : IFolderPickerService, IFilePickerService
{
    public string? Folder { get; set; }
    public string? PickFolder(string title) => Folder;
    public IReadOnlyList<string> PickAudioFiles() => [];
    public string? PickPlaylistFile() => null;
    public string? PickPlaylistSavePath(string suggestedName) => null;
}

internal sealed class TestLogger : IAppLogger
{
    public List<string> Messages { get; } = [];
    public void Info(string message) => Messages.Add(message);
    public void Warning(string message) => Messages.Add(message);
    public void Error(string message, Exception? exception = null) => Messages.Add(message + exception?.Message);
}

internal sealed class TestMetadata : IMetadataService
{
    public int Reads { get; private set; }
    public Task<Track> ReadTrackIndexAsync(string path, CancellationToken cancellationToken = default)
    {
        Reads++;
        return Task.FromResult(Track.FromPath(path));
    }
    public Task<Track> ReadTrackAsync(string path, CancellationToken cancellationToken = default) =>
        ReadTrackIndexAsync(path, cancellationToken);
    public Task<Stream?> OpenAlbumArtAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
}

internal sealed class TestLibrary : ILibraryService
{
    public LibrarySnapshot Snapshot { get; set; } = LibrarySnapshot.Empty;
    private int _scanCalls;
    public int ScanCalls => Volatile.Read(ref _scanCalls);
    public Func<Task<LibrarySnapshot>>? Load { get; set; }
    public Func<CancellationToken, Task<LibraryScanResult>>? Scan { get; set; }
    public List<IProgress<LibraryScanProgress>?> Progress { get; } = [];
    public List<string[]> ScanRoots { get; } = [];
    public List<string[]> RemovedRoots { get; } = [];
    public Task<LibrarySnapshot> LoadAsync(CancellationToken cancellationToken = default) => Load?.Invoke() ?? Task.FromResult(Snapshot);
    public Task<LibraryScanResult> ScanAsync(IEnumerable<string> roots, IProgress<LibraryScanProgress>? progress = null,
        CancellationToken cancellationToken = default) => ScanAsync(roots, progress, cancellationToken, null);
    public Task<LibraryScanResult> ScanAsync(IEnumerable<string> roots, IProgress<LibraryScanProgress>? progress,
        CancellationToken cancellationToken, IReadOnlyList<string>? explicitlyRemovedRoots)
    {
        ScanRoots.Add(roots.ToArray());
        RemovedRoots.Add(explicitlyRemovedRoots?.ToArray() ?? []);
        Progress.Add(progress);
        Interlocked.Increment(ref _scanCalls);
        return Scan?.Invoke(cancellationToken) ?? Task.FromResult(new LibraryScanResult(Snapshot, Snapshot.Tracks.Count, 0, 0, 0, 0));
    }
    public async IAsyncEnumerable<Track> SearchAsync(string query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask;
        foreach (var track in Snapshot.Tracks) yield return track;
    }
}

internal sealed class TestPlayback : IPlaybackService
{
    public bool IsPlaybackAvailable => true;
    public PlaybackSnapshot Snapshot => PlaybackSnapshot.Empty();
    public event EventHandler<PlaybackSnapshot>? SnapshotChanged { add { } remove { } }
    public event EventHandler? PlaybackEnded { add { } remove { } }
    public event EventHandler<VisualizerFrame>? VisualizerFrameReady { add { } remove { } }
    public Task OpenAsync(Track track, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public void Play() { }
    public void Pause() { }
    public void Stop() { }
    public void Seek(TimeSpan position) { }
    public void PreparePaused(TimeSpan position) { }
    public void SetVolume(double volume) { }
    public void SetEqualizer(EqualizerSettings settings) { }
    public void SetVisualizer(VisualizerSettings settings) { }
    public void Dispose() { }
}

internal sealed class TestEnrichment : ITrackEnrichmentService
{
    public Task<TrackEnrichment> EnrichAsync(Track track, bool forceRefresh = false, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Network enrichment is outside these tests.");
    public Task<TrackEnrichment> EnrichArtworkAsync(Track track, bool forceRefresh = false, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Network enrichment is outside these tests.");
    public Task<TrackEnrichment> SelectReleaseAsync(TrackEnrichment enrichment, MusicBrainzReleaseCandidate candidate,
        bool forceRefresh = false, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Unexpected enrichment.");
}

internal sealed class TestPlaylists : IPlaylistService
{
    public Task<IReadOnlyList<SavedPlaylist>> LoadSavedAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SavedPlaylist>>([]);
    public Task SaveSavedAsync(IEnumerable<SavedPlaylist> playlists, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<SavedPlaylist> ImportAsync(string playlistPath, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ExportAsync(string playlistPath, SavedPlaylist playlist, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
