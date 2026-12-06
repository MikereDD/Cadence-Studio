using System.IO;
using System.Windows.Threading;
using Microsoft.Win32;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;

// Real MainWindowViewModel + real JsonPlaylistService on an isolated generated root. Characterises (does not change)
// the five collection-card commands: guards, immediate delete of only the selected record, queue preservation,
// CanExecute policy and durable persistence across a fresh view model. No window, playback, network or picker UI.
internal static class PlaylistCommandCharacterisationChecks
{
    static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }

    static void Settle(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        // Pump first: the view model applies loaded state through Dispatcher.InvokeAsync.
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        while (!condition())
        {
            Require(DateTime.UtcNow < until, "Timed out waiting for " + what);
            Thread.Sleep(20);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }
    }

    internal static void Run()
    {
        var root = Path.Combine(Path.GetTempPath(), "CadencePilotVm-" + Guid.NewGuid().ToString("N"));
        // Self-guarding: constructing the view model applies settings.StartWithWindows to the current user's Run key
        // (WindowsStartupService) unless CADENCE_V2_TEST_PROFILE is set. Set it here rather than relying on the runner;
        // the outer finally restores the previous value on every path, including failures before any view model exists.
        const string StartupGuard = "CADENCE_V2_TEST_PROFILE";
        var previousGuard = Environment.GetEnvironmentVariable(StartupGuard);
        try
        {
            Environment.SetEnvironmentVariable(StartupGuard, Path.Combine(root, "profile"));
            RunGuarded(root);
        }
        finally
        {
            Environment.SetEnvironmentVariable(StartupGuard, previousGuard);
        }
    }

    static void RunGuarded(string root)
    {
        // Prove the Run value is unchanged afterwards (read-only registry reads).
        var runValueBefore = ReadRunValue();
        // Compare with the production root by path only: the default AppPaths constructor creates directories.
        var productionRoot = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadenceStudio"));
        var paths = new AppPaths(root);
        Require(!Path.GetFullPath(paths.Root).StartsWith(productionRoot, StringComparison.OrdinalIgnoreCase), "Fixture resolved inside the production root");
        Require(Path.GetFullPath(paths.PlaylistsFile).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase), "Playlist file is outside the isolated temporary root");
        var logger = new Logger();
        IReadOnlyList<SavedPlaylist> Stored() => new JsonPlaylistService(paths, logger).LoadSavedAsync().GetAwaiter().GetResult();
        string Shape(IEnumerable<SavedPlaylist> items) => string.Join(" | ", items.OrderBy(p => p.Id).Select(p => $"{p.Id}:{p.Name}:{string.Join(",", p.TrackPaths)}"));
        MainWindowViewModel Create(Picker picker) => new(new Playback(), new Metadata(), new Enrichment(), new Library(), new JsonPlaylistService(paths, logger),
            new JsonSessionService(paths, logger), picker, picker, logger, new AppSettings(), amazonAudioAnalyzer: new Analyzer());
        try
        {
            var picker = new Picker();
            var vm = Create(picker);
            vm.InitializePlaylistsAsync().GetAwaiter().GetResult();
            Settle(() => vm.Playlists.Count == 0, "initial (empty) load to be applied");
            var commands = new[] { vm.ImportPlaylistCommand, vm.CreatePlaylistCommand, vm.SaveQueueAsPlaylistCommand, vm.DuplicatePlaylistCommand, vm.DeletePlaylistCommand };
            Require(commands.All(c => c.CanExecute(null)), "CanExecute policy changed (all five were always executable)");

            // Guards with nothing selected and an empty queue: no record, no persistence.
            vm.SelectedPlaylist = null;
            vm.DuplicatePlaylistCommand.Execute(null); Require(vm.Playlists.Count == 0 && vm.StatusText == "Select a playlist before duplicating it.", "Duplicate guard changed: " + vm.StatusText);
            vm.DeletePlaylistCommand.Execute(null); Require(vm.Playlists.Count == 0 && vm.StatusText == "Select a playlist before deleting it.", "Delete guard changed: " + vm.StatusText);
            vm.SaveQueueAsPlaylistCommand.Execute(null); Require(vm.Playlists.Count == 0 && vm.StatusText == "Add music to the queue before saving a playlist.", "Save-queue guard changed: " + vm.StatusText);
            vm.ImportPlaylistCommand.Execute(null); Settle(() => vm.StatusText == "Playlist import cancelled.", "import cancel status");
            Require(vm.Playlists.Count == 0 && !File.Exists(paths.PlaylistsFile), "Guards created or persisted a record");

            // Create (named, then a unique name for a duplicate request).
            vm.PlaylistNameText = "Generated A"; vm.CreatePlaylistCommand.Execute(null);
            vm.PlaylistNameText = "Generated A"; vm.CreatePlaylistCommand.Execute(null);
            Require(vm.Playlists.Select(p => p.Name).SequenceEqual(["Generated A", "Generated A (2)"]) && vm.SelectedPlaylist == vm.Playlists[1], "Create naming/selection changed: " + string.Join(", ", vm.Playlists.Select(p => p.Name)));

            // Save queue: generated paths only; the queue itself and its order are untouched.
            var generated = Enumerable.Range(1, 3).Select(i => Path.Combine(root, "generated", $"track-{i}.mp3")).ToList();
            foreach (var path in generated) vm.Queue.Add(Track.FromPath(path));
            vm.PlaylistNameText = "Generated queue"; vm.SaveQueueAsPlaylistCommand.Execute(null);
            var saved = vm.SelectedPlaylist!;
            Require(saved.Name == "Generated queue" && saved.TrackPaths.SequenceEqual(generated), "Save queue record changed");
            Require(vm.Queue.Select(t => t.FilePath).SequenceEqual(generated), "Save queue altered the queue");

            // Duplicate the selected record: new id, same tracks, selected.
            vm.DuplicatePlaylistCommand.Execute(null);
            var copy = vm.SelectedPlaylist!;
            Require(copy.Id != saved.Id && copy.Name == "Generated queue Copy" && copy.TrackPaths.SequenceEqual(saved.TrackPaths), "Duplicate record changed");

            // Delete: immediate (no confirmation), only the selected record, selection moves to the neighbour.
            var before = vm.Playlists.ToList();
            vm.SelectedPlaylist = before[1];
            vm.DeletePlaylistCommand.Execute(null);
            Require(vm.Playlists.Count == before.Count - 1 && !vm.Playlists.Contains(before[1]) && before.Where((p, i) => i != 1).SequenceEqual(vm.Playlists), "Delete removed other records or reordered them");
            Require(vm.SelectedPlaylist == before[2], "Delete selection policy changed");
            Require(vm.Queue.Select(t => t.FilePath).SequenceEqual(generated), "Delete altered the queue");

            // Durable: the stored file equals the in-memory records, and a fresh view model reloads them.
            // Never read while a save may be replacing the file: an open reader makes File.Move fail (see report).
            // Saves start synchronously in each command; wait until none is in flight and the file is quiet.
            var expected = Shape(vm.Playlists);
            var quietSince = DateTime.UtcNow; var lastWrite = DateTime.MinValue;
            Settle(() =>
            {
                var write = File.Exists(paths.PlaylistsFile) ? File.GetLastWriteTimeUtc(paths.PlaylistsFile) : DateTime.MinValue;
                if (write != lastWrite || File.Exists(paths.PlaylistsFile + ".tmp")) { lastWrite = write; quietSince = DateTime.UtcNow; return false; }
                return write != DateTime.MinValue && DateTime.UtcNow - quietSince > TimeSpan.FromSeconds(1);
            }, "playlist saves to finish");
            var stored = Shape(Stored());
            Require(stored == expected, "Persisted playlists differ from the view model:\n stored   " + stored + "\n expected " + expected);
            Require(logger.Errors.Count == 0, "View model logged errors: " + string.Join("; ", logger.Errors));
            vm.Dispose();
            var reopened = Create(new Picker());
            reopened.InitializePlaylistsAsync().GetAwaiter().GetResult();
            Settle(() => Shape(reopened.Playlists) == expected, "reloaded playlists to match");
            reopened.Dispose();
            Require(logger.Errors.Count == 0, "View model logged errors: " + string.Join("; ", logger.Errors));
            Require(ReadRunValue() == runValueBefore, "The current-user Windows startup registration changed");
            Console.WriteLine($"Playlist real-VM characterisation: {vm.Playlists.Count} records persisted and reloaded; store {paths.PlaylistsFile}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    static string? ReadRunValue()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: false);
        return key?.GetValue("Cadence Studio", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    sealed class Analyzer : IProcessAudioAnalyzer
    {
        public ProcessAudioAnalyzerState State => ProcessAudioAnalyzerState.Idle;
        public int? TargetProcessId => null;
        public event EventHandler<VisualizerFrame>? FrameReady { add { } remove { } }
        public event EventHandler? StateChanged { add { } remove { } }
        public bool Start(int processId, VisualizerSettings settings) => throw new InvalidOperationException("Process audio capture is outside these checks.");
        public void UpdateSettings(VisualizerSettings settings) { }
        public void Stop() { }
        public ProcessAudioDiagnostics TakeDiagnostics() => new(0, 0, 0, 0, 0, null, 0, 0, 0, 0, 0, 0);
        public void Dispose() { }
    }
    sealed class Picker : IFolderPickerService, IFilePickerService
    {
        public string? PickFolder(string title) => null;
        public IReadOnlyList<string> PickAudioFiles() => [];
        public string? PickPlaylistFile() => null;
        public string? PickPlaylistSavePath(string suggestedName) => null;
    }
    sealed class Logger : IAppLogger
    {
        public List<string> Errors { get; } = [];
        public void Info(string message) { }
        public void Warning(string message) { }
        public void Error(string message, Exception? exception = null) { lock (Errors) Errors.Add(message + " " + exception?.Message); Console.WriteLine("VM log error: " + message + " " + exception?.Message); }
    }
    sealed class Metadata : IMetadataService
    {
        public Task<Track> ReadTrackIndexAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(Track.FromPath(path));
        public Task<Track> ReadTrackAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(Track.FromPath(path));
        public Task<Stream?> OpenAlbumArtAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult<Stream?>(null);
    }
    sealed class Library : ILibraryService
    {
        public Task<LibrarySnapshot> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(LibrarySnapshot.Empty);
        public Task<LibraryScanResult> ScanAsync(IEnumerable<string> roots, IProgress<LibraryScanProgress>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Library scanning is outside these checks.");
        public Task<LibraryScanResult> ScanAsync(IEnumerable<string> roots, IProgress<LibraryScanProgress>? progress, CancellationToken cancellationToken, IReadOnlyList<string>? explicitlyRemovedRoots) =>
            throw new InvalidOperationException("Library scanning is outside these checks.");
        public async IAsyncEnumerable<Track> SearchAsync(string query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) { await Task.CompletedTask; yield break; }
    }
    sealed class Playback : IPlaybackService
    {
        public bool IsPlaybackAvailable => true;
        public PlaybackSnapshot Snapshot => PlaybackSnapshot.Empty();
        public event EventHandler<PlaybackSnapshot>? SnapshotChanged { add { } remove { } }
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<VisualizerFrame>? VisualizerFrameReady { add { } remove { } }
        public Task OpenAsync(Track track, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Playback is outside these checks.");
        public void Play() => throw new InvalidOperationException("Playback is outside these checks.");
        public void Pause() { }
        public void Stop() { }
        public void Seek(TimeSpan position) { }
        public void PreparePaused(TimeSpan position) { }
        public void SetVolume(double volume) { }
        public void SetEqualizer(EqualizerSettings settings) { }
        public void SetVisualizer(VisualizerSettings settings) { }
        public void Dispose() { }
    }
    sealed class Enrichment : ITrackEnrichmentService
    {
        public Task<TrackEnrichment> EnrichAsync(Track track, bool forceRefresh = false, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Network enrichment is outside these checks.");
        public Task<TrackEnrichment> EnrichArtworkAsync(Track track, bool forceRefresh = false, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Network enrichment is outside these checks.");
        public Task<TrackEnrichment> SelectReleaseAsync(TrackEnrichment enrichment, MusicBrainzReleaseCandidate candidate, bool forceRefresh = false, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Network enrichment is outside these checks.");
    }
}
