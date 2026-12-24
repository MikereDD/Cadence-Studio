using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using CadenceStudio.App.Models;
using CadenceStudio.App.Services;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Enums;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure;
using CadenceStudio.Infrastructure.Services;
using Track = CadenceStudio.Core.Models.Track;

// Project Chameleon (v1.9.0-dev.1) automated validation for native Amazon Music listening:
// source transitions, metadata/artwork, transport routing, audio-derived spectrum,
// theme/typography consistency, explicit local-only action gating, reload/interruption recovery,
// and local playback regression protection. Uses isolated stubs and unshown WPF trees (no native
// playback, no WebView2 browser launch, no production profile access).
internal static class ChameleonListeningChecks
{
    static readonly XNamespace W = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    static void Pump() =>
        System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

    static void Restore()
    {
        ThemeManager.Apply(AppTheme.DarkMonochrome);
        TypographyManager.Apply(TypographyProfile.Cadence, TextScale.Standard);
        Pump();
    }

    sealed class StubPlaybackService : IPlaybackService
    {
        public bool IsPlaybackAvailable => true;
        public PlaybackSnapshot Snapshot { get; private set; } = PlaybackSnapshot.Empty();
        public int PlayCalls { get; private set; }
        public int PauseCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int SeekCalls { get; private set; }
        public double LastVolume { get; private set; } = 0.85;

        public event EventHandler<PlaybackSnapshot>? SnapshotChanged;
        public event EventHandler? PlaybackEnded { add { } remove { } }
        public event EventHandler<VisualizerFrame>? VisualizerFrameReady;

        public Task OpenAsync(Track track, CancellationToken cancellationToken = default)
        {
            Load(track, autoPlay: false);
            return Task.CompletedTask;
        }

        public void Load(Track track, bool autoPlay = true)
        {
            Snapshot = new PlaybackSnapshot(
                autoPlay ? PlaybackState.Playing : PlaybackState.Paused,
                track,
                TimeSpan.FromSeconds(15),
                track.Duration > TimeSpan.Zero ? track.Duration : TimeSpan.FromSeconds(210),
                LastVolume,
                null,
                "FLAC · 44.1 kHz · 16-bit");
            SnapshotChanged?.Invoke(this, Snapshot);
        }

        public void Play()
        {
            PlayCalls++;
            if (Snapshot.CurrentTrack is null) return;
            Snapshot = Snapshot with { State = PlaybackState.Playing };
            SnapshotChanged?.Invoke(this, Snapshot);
        }

        public void Pause()
        {
            PauseCalls++;
            if (Snapshot.CurrentTrack is null) return;
            Snapshot = Snapshot with { State = PlaybackState.Paused };
            SnapshotChanged?.Invoke(this, Snapshot);
        }

        public void Stop()
        {
            StopCalls++;
            Snapshot = Snapshot with { State = PlaybackState.Stopped, Position = TimeSpan.Zero };
            SnapshotChanged?.Invoke(this, Snapshot);
        }

        public void Seek(TimeSpan position)
        {
            SeekCalls++;
            Snapshot = Snapshot with { Position = position };
            SnapshotChanged?.Invoke(this, Snapshot);
        }

        public void PreparePaused(TimeSpan position) =>
            Snapshot = Snapshot with { State = PlaybackState.Paused, Position = position };

        public void SetVolume(double volume) => LastVolume = volume;
        public void SetEqualizer(EqualizerSettings settings) { }
        public void SetVisualizer(VisualizerSettings settings) { }
        public void EmitFrame(float[] levels) => VisualizerFrameReady?.Invoke(this, new VisualizerFrame(DateTimeOffset.UtcNow, levels));
        public void Dispose() { }
    }

    sealed class StubProcessAudioAnalyzer : IProcessAudioAnalyzer
    {
        public ProcessAudioAnalyzerState State { get; private set; } = ProcessAudioAnalyzerState.Idle;
        public int? TargetProcessId { get; private set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }

        public event EventHandler<VisualizerFrame>? FrameReady;
        public event EventHandler? StateChanged;

        public bool Start(int processId, VisualizerSettings settings)
        {
            StartCalls++;
            TargetProcessId = processId;
            State = ProcessAudioAnalyzerState.Running;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public void UpdateSettings(VisualizerSettings settings) { }

        public void Stop()
        {
            StopCalls++;
            State = ProcessAudioAnalyzerState.Idle;
            TargetProcessId = null;
            StateChanged?.Invoke(this, EventArgs.Empty);
        }

        public ProcessAudioDiagnostics TakeDiagnostics() =>
            new(0, 0, 0, 0, 0, null, 1f, 0, 0, 0, 0, 0);

        public void EmitFrame(float[] levels) => FrameReady?.Invoke(this, new VisualizerFrame(DateTimeOffset.UtcNow, levels));
        public void Dispose() => Stop();
    }

    sealed class StubLibraryService : ILibraryService
    {
        public Task<LibrarySnapshot> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(LibrarySnapshot.Empty);
        public Task<LibraryScanResult> ScanAsync(IEnumerable<string> roots, IProgress<LibraryScanProgress>? progress = null, CancellationToken cancellationToken = default, IReadOnlyList<string>? explicitlyRemovedRoots = null) =>
            Task.FromResult(new LibraryScanResult(LibrarySnapshot.Empty, 0, 0, 0, 0, 0));
        public async IAsyncEnumerable<Track> SearchAsync(string query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    sealed class StubMetadataService : IMetadataService
    {
        public Task<Track> ReadTrackAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Track { FilePath = filePath, Title = Path.GetFileNameWithoutExtension(filePath) });
        public Task<Stream?> OpenAlbumArtAsync(string filePath, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream?>(null);
    }

    sealed class StubPlaylistService : IPlaylistService
    {
        public Task<IReadOnlyList<SavedPlaylist>> LoadSavedAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SavedPlaylist>>([]);
        public Task SaveSavedAsync(IEnumerable<SavedPlaylist> playlists, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
        public Task<SavedPlaylist> ImportAsync(string playlistPath, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SavedPlaylist { Name = Path.GetFileNameWithoutExtension(playlistPath) });
        public Task ExportAsync(string playlistPath, SavedPlaylist playlist, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    sealed class StubSessionService : ISessionService
    {
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppSettings());
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    sealed class StubEnrichmentService : ITrackEnrichmentService
    {
        public int Calls { get; private set; }
        public Task<TrackEnrichment> EnrichAsync(Track track, bool forceRefresh = false, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new TrackEnrichment
            {
                TrackPath = track.FilePath,
                MusicBrainzStatus = "Local test match",
                LyricsText = "Local sample lyrics line one\nLocal sample lyrics line two",
                LyricsSource = "Test fixture",
                ArtistBio = "Local test artist biography",
                BioSource = "Test fixture"
            });
        }

        public Task<TrackEnrichment> EnrichArtworkAsync(Track track, bool forceRefresh = false, CancellationToken cancellationToken = default) =>
            EnrichAsync(track, forceRefresh, cancellationToken);

        public Task<TrackEnrichment> SelectReleaseAsync(TrackEnrichment enrichment, MusicBrainzReleaseCandidate candidate, bool forceRefresh = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(enrichment);
    }

    static byte[] CreateSampleArtworkPng(Color accent)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(16, 22, 34), accent, 45), null, new Rect(0, 0, 256, 256));
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(160, 255, 255, 255)), null, new Point(128, 128), 62, 62);
            dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(18, 22, 30)), null, new Point(128, 128), 22, 22);
        }
        var bmp = new RenderTargetBitmap(256, 256, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    sealed class StubFolderPicker : IFolderPickerService
    {
        public string? PickFolder(string title) => null;
    }

    sealed class StubFilePicker : IFilePickerService
    {
        public IReadOnlyList<string> PickAudioFiles() => [];
        public string? PickPlaylistFile() => null;
        public string? PickPlaylistSavePath(string suggestedName) => null;
    }

    sealed class HeadlessPresentationSource : PresentationSource
    {
        public override Visual? RootVisual { get; set; }
        public override bool IsDisposed => false;
        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    static (MainWindowViewModel Vm, StubPlaybackService Playback, StubProcessAudioAnalyzer Analyzer, StubEnrichmentService Enrichment, string TempDir) CreateHarness()
    {
        var temp = Directory.CreateTempSubdirectory("CadenceStudio-chameleon-").FullName;
        var paths = new AppPaths(temp);
        var logger = new FileAppLogger(paths);
        var playback = new StubPlaybackService();
        var analyzer = new StubProcessAudioAnalyzer();
        var enrichment = new StubEnrichmentService();
        var settings = new AppSettings();
        var vm = new MainWindowViewModel(
            playback,
            new StubMetadataService(),
            enrichment,
            new StubLibraryService(),
            new StubPlaylistService(),
            new StubSessionService(),
            new StubFolderPicker(),
            new StubFilePicker(),
            logger,
            settings,
            amazonAudioAnalyzer: analyzer);
        if (!vm.IsVisualizerEnabled) vm.ToggleVisualizerCommand.Execute(null);
        if (!vm.IsAmazonMusicVisualizationEnabled) vm.ToggleAmazonMusicVisualizationCommand.Execute(null);
        return (vm, playback, analyzer, enrichment, temp);
    }

    static void Cleanup(MainWindowViewModel vm, string temp)
    {
        vm.Dispose();
        try { Directory.Delete(temp, recursive: true); } catch (IOException) { }
    }

    static T FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement =>
        TryFindNamed<T>(root, name) ?? throw new InvalidOperationException($"Named element '{name}' ({typeof(T).Name}) not found.");

    static T? TryFindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        if (root is FrameworkElement fe && fe.FindName(name) is T named) return named;
        if (root is T match && match.Name == name) return match;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = TryFindNamed<T>(VisualTreeHelper.GetChild(root, i), name);
            if (found is not null) return found;
        }
        return null;
    }

    static Border LoadMainWindowElement(string root, Func<XDocument, XElement> select)
    {
        var doc = XDocument.Load(Path.Combine(root, "src", "CadenceStudio.App", "MainWindow.xaml"));
        var copy = new XElement(select(doc));
        foreach (var attr in doc.Root!.Attributes().Where(a => a.IsNamespaceDeclaration))
            copy.SetAttributeValue(attr.Name, attr.Value);

        // Strip code-behind event handlers via WPF type reflection (same pattern as HeaderAdoptionChecks).
        var wpfAssemblies = new[] { typeof(FrameworkElement).Assembly, typeof(UIElement).Assembly };
        string[] spaces = ["System.Windows", "System.Windows.Controls", "System.Windows.Controls.Primitives", "System.Windows.Shapes", "System.Windows.Documents"];
        foreach (var el in copy.DescendantsAndSelf().Where(e => e.Name.Namespace == W && !e.Name.LocalName.Contains('.')))
        {
            var type = spaces.SelectMany(ns => wpfAssemblies.Select(a => a.GetType(ns + "." + el.Name.LocalName))).FirstOrDefault(t => t is not null);
            if (type is null) continue;
            foreach (var a in el.Attributes().Where(a => a.Name.Namespace == XNamespace.None && !a.Value.StartsWith('{')).ToArray())
                if (type.GetEvent(a.Name.LocalName) is not null) a.Remove();
        }

        var markup = Regex.Replace(
            copy.ToString(),
            @"""clr-namespace:(CadenceStudio\.App[\w.]*)""",
            @"""clr-namespace:$1;assembly=CadenceStudio""");
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(markup));
        return (Border)XamlReader.Load(stream, new ParserContext { BaseUri = new Uri("pack://application:,,,/CadenceStudio;component/") });
    }

    static float PeakBarTarget(MainWindowViewModel vm) =>
        ((float[])typeof(MainWindowViewModel).GetField("_barTargets", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(vm)!)
            .DefaultIfEmpty().Max();

    static void SavePng(FrameworkElement element, string path)
    {
        var w = Math.Max(1, (int)Math.Ceiling(element.ActualWidth));
        var h = Math.Max(1, (int)Math.Ceiling(element.ActualHeight));
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
            dc.DrawRectangle(new VisualBrush(element) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, w, h));
        bmp.Render(dv);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
    }

    internal static void Run(Action<string, Action> check, string root, string? evidenceDir = null)
    {
        check("Chameleon source transitions & playback ownership: local -> Amazon -> local cleanly switches ImmersiveSource and local-only gating", () =>
        {
            var (vm, playback, _, _, temp) = CreateHarness();
            try
            {
                var localTrack = new Track
                {
                    FilePath = Path.Combine(temp, "local.flac"),
                    Title = "Local Track",
                    Artist = "Local Artist",
                    Album = "Local Album",
                    Duration = TimeSpan.FromSeconds(240)
                };
                playback.Load(localTrack, autoPlay: true);
                Require(vm.IsLocalPlaybackSource && !vm.IsAmazonListeningActive && ReferenceEquals(vm.ImmersiveSource, vm), "Initial state must be local");
                Require(vm.StopPlaybackCommand.CanExecute(null) && vm.ToggleShuffleCommand.CanExecute(null) &&
                        vm.CycleRepeatCommand.CanExecute(null) && vm.ToggleMuteCommand.CanExecute(null) &&
                        vm.RefreshEnrichmentCommand.CanExecute(null) && vm.ShareCurrentTrackToTelegramCommand.CanExecute(null),
                    "Local commands must be enabled while local owns playback");

                vm.SetPlaybackSource(true);
                Require(!vm.IsLocalPlaybackSource && vm.IsAmazonListeningActive && !ReferenceEquals(vm.ImmersiveSource, vm), "Amazon state must own ImmersiveSource");
                Require(!vm.StopPlaybackCommand.CanExecute(null) && !vm.ToggleShuffleCommand.CanExecute(null) &&
                        !vm.CycleRepeatCommand.CanExecute(null) && !vm.ToggleMuteCommand.CanExecute(null) &&
                        !vm.RefreshEnrichmentCommand.CanExecute(null) && !vm.ShareCurrentTrackToTelegramCommand.CanExecute(null),
                    "All local-only commands must be disabled during Amazon playback");

                var shuffleBefore = vm.IsShuffleEnabled;
                var repeatBefore = vm.RepeatMode;
                var mutedBefore = vm.IsMuted;
                var stopsBefore = playback.StopCalls;
                vm.StopPlaybackCommand.Execute(null);
                vm.ToggleShuffleCommand.Execute(null);
                vm.CycleRepeatCommand.Execute(null);
                vm.ToggleMuteCommand.Execute(null);
                Require(vm.IsShuffleEnabled == shuffleBefore && vm.RepeatMode == repeatBefore &&
                        vm.IsMuted == mutedBefore && playback.StopCalls == stopsBefore,
                    "Guarded local commands must not mutate local playback state during Amazon ownership");

                vm.SetPlaybackSource(false);
                Require(vm.IsLocalPlaybackSource && !vm.IsAmazonListeningActive && ReferenceEquals(vm.ImmersiveSource, vm), "Returning to local must restore ImmersiveSource");
                Require(vm.StopPlaybackCommand.CanExecute(null) && vm.ToggleShuffleCommand.CanExecute(null) &&
                        vm.CycleRepeatCommand.CanExecute(null) && vm.ToggleMuteCommand.CanExecute(null) &&
                        vm.RefreshEnrichmentCommand.CanExecute(null) && vm.ShareCurrentTrackToTelegramCommand.CanExecute(null),
                    "Returning to local must re-enable local commands");
            }
            finally { Cleanup(vm, temp); }
        });

        check("Chameleon metadata & artwork: source-aware track fields, artwork loading/replacement, and Insights copy never leak local data", () =>
        {
            var (vm, playback, _, _, temp) = CreateHarness();
            try
            {
                playback.Load(new Track { FilePath = Path.Combine(temp, "a.flac"), Title = "Local Song", Artist = "Local Band", Album = "Local LP", Duration = TimeSpan.FromSeconds(180) });
                vm.SetPlaybackSource(true);

                var snap1 = new AmazonNowPlayingSnapshot("Midnight City", "M83", "Hurry Up, We're Dreaming", null, true, false, 45, 243);
                vm.ObserveImmersiveAmazon(snap1, (_, _, _) => Task.FromResult(true), () => true);

                var src = (AmazonNowPlayingPopupViewModel)vm.ImmersiveSource;
                Require(src.NowPlayingTitle == "Midnight City" && src.NowPlayingArtist == "M83" && src.NowPlayingAlbum == "Hurry Up, We're Dreaming", "Amazon hero metadata mismatch");
                Require(src.NowPlayingBadgeLabel == "AMAZON MUSIC" && src.PlaybackStatusText == "Amazon Music · Playing", $"Unexpected badge/status: {src.NowPlayingBadgeLabel}/{src.PlaybackStatusText}");
                Require(src.NowPlayingMetadata == "Amazon Music · Live stream" && src.NowPlayingFormat == "Browser audio stream", "Unexpected supporting metadata");
                Require(src.NowPlayingArtworkSource == "Cadence fallback" && src.PositionText == "0:45" && src.DurationText == "4:03", "Unexpected initial artwork/clock");
                Require(src.NowPlayingDetailsText.Contains("Midnight City") && !src.NowPlayingDetailsText.Contains("Local Song"), "Details leaked local track");
                Require(src.LyricsText.Contains("local library tracks") && src.ArtistBioText.Contains("local library tracks") && !src.IsEnrichmentLoading, "Insights not gated for Amazon");

                var art = CreateSampleArtworkPng(Color.FromRgb(42, 212, 200));
                src.SetArtwork(art);
                Require(src.NowPlayingArtwork == art && src.NowPlayingArtworkSource == "Amazon Music artwork", "Artwork source did not update");

                vm.ObserveImmersiveAmazon(snap1 with { IsPlaying = false, PositionSeconds = 48 }, (_, _, _) => Task.FromResult(true), () => true);
                Require(ReferenceEquals(vm.ImmersiveSource, src) && !src.IsPlaybackPlaying && src.PlaybackStatusText == "Amazon Music · Paused" && src.PositionText == "0:48", "In-place pause/position update failed");

                vm.ObserveImmersiveAmazon(snap1 with { IsMuted = true, IsPlaying = true }, (_, _, _) => Task.FromResult(true), () => true);
                Require(src.PlaybackStatusText == "Amazon Music · Muted" && src.NowPlayingMetadata == "Amazon Music · Muted", "Muted status not reflected");

                var snap2 = new AmazonNowPlayingSnapshot("Wait", "M83", "Hurry Up, We're Dreaming", null, true, false, 2, 343);
                vm.ObserveImmersiveAmazon(snap2, (_, _, _) => Task.FromResult(true), () => true);
                var src2 = (AmazonNowPlayingPopupViewModel)vm.ImmersiveSource;
                Require(!ReferenceEquals(src, src2) && src2.NowPlayingTitle == "Wait" && src2.NowPlayingArtwork is null && src2.NowPlayingArtworkSource == "Cadence fallback", "Track change leaked prior artwork");
                Require(!src.TogglePlaybackCommand.CanExecute(null), "Prior track transport command must be invalidated");
            }
            finally { Cleanup(vm, temp); }
        });

        check("Chameleon transport controls: Previous, Play/Pause, Next and Space route to Amazon without touching local playback; seeking stays disabled", () =>
        {
            var (vm, playback, _, _, temp) = CreateHarness();
            try
            {
                playback.Load(new Track { FilePath = Path.Combine(temp, "a.flac"), Title = "Local Song", Artist = "Local Band", Duration = TimeSpan.FromSeconds(180) }, autoPlay: false);
                var playsBefore = playback.PlayCalls;
                var pausesBefore = playback.PauseCalls;

                // CH-V03: Local tray transport state and labels
                Require(vm.ActiveTransportSourceLabel == "Local" &&
                        vm.CanExecuteActivePrevious && vm.CanExecuteActiveTogglePlayback && vm.CanExecuteActiveNext,
                    "CH-V03: Local active transport capability/label mismatch");
                Require(vm.ActiveTrayTooltipText.Contains("Local Song") && vm.ActiveTrayTooltipText.Length <= 63,
                    $"CH-V03: Unexpected local tray tooltip '{vm.ActiveTrayTooltipText}'");

                // CH-V03: Amazon waiting state disables tray transport safely
                vm.SetPlaybackSource(true);
                Require(vm.ActiveTransportSourceLabel == "Amazon Music" &&
                        !vm.CanExecuteActivePrevious && !vm.CanExecuteActiveTogglePlayback && !vm.CanExecuteActiveNext,
                    "CH-V03: Waiting Amazon state must disable active transport capabilities");

                var dispatched = new List<AmazonTransportAction>();
                var snap = new AmazonNowPlayingSnapshot("Time", "Hans Zimmer", "Inception", null, true, false, 30, 275);
                vm.ObserveImmersiveAmazon(snap, (action, _, auth) =>
                {
                    if (auth()) dispatched.Add(action);
                    return Task.FromResult(true);
                }, () => true);

                var src = (AmazonNowPlayingPopupViewModel)vm.ImmersiveSource;
                Require(!src.CanSeek, "Amazon playback must disable dock seeking");
                src.PositionSeconds = 120;
                Require(playback.SeekCalls == 0 && src.PositionSeconds == 30, "Amazon PositionSeconds write must be a no-op");

                // CH-V03: Active Amazon snapshot enables source-aware tray/active transport
                Require(vm.CanExecuteActivePrevious && vm.CanExecuteActiveTogglePlayback && vm.CanExecuteActiveNext,
                    "CH-V03: Active Amazon snapshot must enable active transport capabilities");
                Require(vm.ActiveTrayTooltipText.Contains("Time") && vm.ActiveTrayTooltipText.Length <= 63,
                    $"CH-V03: Unexpected Amazon tray tooltip '{vm.ActiveTrayTooltipText}'");

                vm.ExecuteActivePrevious();
                vm.ExecuteActiveTogglePlayback();
                vm.ExecuteActiveNext();
                Pump();

                Require(dispatched.SequenceEqual([AmazonTransportAction.Previous, AmazonTransportAction.TogglePlayback, AmazonTransportAction.Next]),
                    "Amazon transport dispatch mismatch: " + string.Join(",", dispatched));
                Require(playback.PlayCalls == playsBefore && playback.PauseCalls == pausesBefore, "Amazon transport touched local playback");

                // Listen to Amazon navigation event
                var amazonView = new CadenceStudio.App.Views.AmazonMusicView();
                var navRequested = 0;
                amazonView.ListenInNativeViewRequested += (_, _) => navRequested++;
                try
                {
                    typeof(CadenceStudio.App.Views.AmazonMusicView)
                        .GetMethod("ListenToAmazon_Click", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .Invoke(amazonView, [amazonView, new RoutedEventArgs()]);
                    Require(navRequested == 1, "Listen to Amazon did not raise ListenInNativeViewRequested");
                }
                finally { amazonView.DisposeBrowser(); }

                // CH-F02: Space source-aware keyboard routing on real MainWindow (mouse focus vs Tab accessibility vs text entry)
                var prevProfile = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", temp);
                var mainWindow = new CadenceStudio.App.MainWindow(vm);
                try
                {
                    var probe = new HeadlessPresentationSource { RootVisual = mainWindow };
                    KeyEventArgs PressKey(UIElement target, Key key)
                    {
                        var args = new KeyEventArgs(Keyboard.PrimaryDevice, probe, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                        target.RaiseEvent(args);
                        return args;
                    }

                    var dockNext = FindNamed<Button>(mainWindow, "DockNextButton");
                    var searchBox = FindNamed<TextBox>(mainWindow, "LibrarySearchTextBox");

                    // 1. After incidental mouse click (no Tab nav), Space on a Button toggles active Amazon playback
                    dispatched.Clear();
                    var spaceAfterClick = PressKey(dockNext, Key.Space);
                    Pump();
                    Require(spaceAfterClick.Handled && dispatched.SequenceEqual([AmazonTransportAction.TogglePlayback]),
                        "CH-F02: Space after mouse focus on button must toggle active Amazon playback");

                    // 2. Text entry always retains Space
                    dispatched.Clear();
                    var spaceInTextBox = PressKey(searchBox, Key.Space);
                    Require(!spaceInTextBox.Handled && dispatched.Count == 0,
                        "CH-F02: Space inside TextBox must remain unhandled for text entry");

                    // 3. Intentional Tab keyboard navigation preserves Space activation on focused buttons
                    PressKey(mainWindow, Key.Tab);
                    dispatched.Clear();
                    var spaceAfterTab = PressKey(dockNext, Key.Space);
                    Require(!spaceAfterTab.Handled && dispatched.Count == 0,
                        "CH-F02: Intentional Tab navigation onto button must preserve Space button activation");

                    // 4. Subsequent real PreviewMouseDown clears keyboard-navigation mode and restores playback Space routing
                    dockNext.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    {
                        RoutedEvent = Mouse.PreviewMouseDownEvent
                    });
                    var spaceRestored = PressKey(dockNext, Key.Space);
                    Pump();
                    Require(spaceRestored.Handled && dispatched.SequenceEqual([AmazonTransportAction.TogglePlayback]),
                        "CH-F02: Space after mouse click reset must resume toggling active playback");

                    // 5. Local regression: after returning to local, Space toggles local playback even with button focus
                    vm.SetPlaybackSource(false);
                    var localSpace = PressKey(dockNext, Key.Space);
                    Require(localSpace.Handled && playback.PlayCalls == playsBefore + 1, "CH-F02: Local Space toggle regression");
                }
                finally
                {
                    mainWindow.Close();
                    Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", prevProfile);
                }
            }
            finally { Cleanup(vm, temp); }
        });

        check("Chameleon spectrum behavior: genuine audio-derived Amazon process capture drives VisualizerBars and clears on stop/handoff", () =>
        {
            var (vm, playback, analyzer, _, temp) = CreateHarness();
            try
            {
                vm.SetCompactVisualizerHeight(140);
                vm.SetExpandedVisualizerHeight(180);
                vm.SetPlaybackSource(true);
                vm.UpdateAmazonAudio(browserProcessId: 4242, audible: true);
                Require(analyzer.State == ProcessAudioAnalyzerState.Running && analyzer.TargetProcessId == 4242, "Amazon process audio analyzer did not start");

                var levels = Enumerable.Range(0, vm.VisualizerBars.Count).Select(i => 0.25f + 0.65f * (float)Math.Sin((i + 1) * 0.25)).Select(v => Math.Clamp(v, 0.15f, 0.95f)).ToArray();
                analyzer.EmitFrame(levels);
                Pump();
                Require(PeakBarTarget(vm) > 0.10f, "Amazon audio frame did not drive visualizer targets");

                // Deliberate stop (mute/disconnect) clears bars immediately.
                vm.UpdateAmazonAudio(null, audible: false, explicitStop: true);
                Pump();
                Require(analyzer.State == ProcessAudioAnalyzerState.Idle && PeakBarTarget(vm) == 0f && vm.VisualizerBars.All(b => b.Level == 0), "Amazon deliberate stop did not clear spectrum");

                // Local handoff drives the same bars from local playback.
                vm.SetPlaybackSource(false);
                playback.Load(new Track { FilePath = Path.Combine(temp, "a.flac"), Title = "Local", Duration = TimeSpan.FromSeconds(120) }, autoPlay: true);
                playback.EmitFrame(levels);
                Pump();
                Require(PeakBarTarget(vm) > 0.10f, "Local visualizer frames stopped working after Amazon session");
            }
            finally { Cleanup(vm, temp); }
        });

        check("Chameleon reload & interruption recovery: navigation clears stale metadata/transport, fatal browser loss preserves local recovery", () =>
        {
            var (vm, playback, analyzer, _, temp) = CreateHarness();
            try
            {
                playback.Load(new Track { FilePath = Path.Combine(temp, "local.flac"), Title = "Local Keep", Artist = "Local Artist", Duration = TimeSpan.FromSeconds(200) }, autoPlay: false);
                vm.SetPlaybackSource(true);
                vm.UpdateAmazonAudio(7777, audible: true);
                vm.ObserveImmersiveAmazon(new AmazonNowPlayingSnapshot("Active Track", "Artist", "Album", null, true, false, 20, 180), (_, _, _) => Task.FromResult(true), () => true);

                // Browser reload / navigation invalidation -> Observe(null)
                vm.ObserveImmersiveAmazon(null, (_, _, _) => Task.FromResult(true), () => false);
                var waiting = (AmazonNowPlayingPopupViewModel)vm.ImmersiveSource;
                Require(waiting.NowPlayingTitle == "Amazon Music" && waiting.PositionText == "—" &&
                        !waiting.TogglePlaybackCommand.CanExecute(null) && !waiting.PreviousCommand.CanExecute(null) && !waiting.NextCommand.CanExecute(null),
                    "Reload did not clear metadata and disable transport");

                // Recovery after reload completes
                vm.ObserveImmersiveAmazon(new AmazonNowPlayingSnapshot("Recovered Track", "Artist", "Album", null, true, false, 25, 180), (_, _, _) => Task.FromResult(true), () => true);
                Require(((AmazonNowPlayingPopupViewModel)vm.ImmersiveSource).NowPlayingTitle == "Recovered Track", "Reload recovery failed");

                // Fatal browser process disconnect
                vm.SetPlaybackSource(false, interrupted: true);
                vm.UpdateAmazonAudio(null, audible: false, explicitStop: true);
                Require(analyzer.State == ProcessAudioAnalyzerState.Idle, "Analyzer still running after browser disconnect");
                Require(vm.IsLocalPlaybackSource, "Local controls must be recoverable after browser disconnect");
                Require(((AmazonNowPlayingPopupViewModel)vm.ImmersiveSource).NowPlayingTitle == "Amazon Music", "Interrupted visualizer must not flash paused local metadata");

                // User starts local playback -> full local state restored cleanly
                vm.SetPlaybackSource(false);
                Require(ReferenceEquals(vm.ImmersiveSource, vm) && vm.NowPlayingTitle == "Local Keep", "Local playback recovery failed after browser disconnect");
            }
            finally { Cleanup(vm, temp); }
        });

        check("Chameleon real MainWindow XAML: Now Playing, Insights, and Player Dock reflect Amazon vs Local with explicit control gating across all themes", () =>
        {
            var (vm, playback, analyzer, _, temp) = CreateHarness();
            var nowPlayingCard = LoadMainWindowElement(root, doc =>
                doc.Descendants().Single(d => (string?)d.Attribute(X + "Name") == "CompactNowPlayingView").Ancestors(W + "Border").First());
            var playerDock = LoadMainWindowElement(root, doc =>
                doc.Descendants().Single(d => (string?)d.Attribute(X + "Name") == "PlayerDockLayoutGrid").Ancestors(W + "Border").First());

            var rootPanel = new Grid { Width = 1320, Height = 820 };
            rootPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            rootPanel.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(nowPlayingCard, 0);
            Grid.SetRow(playerDock, 1);
            rootPanel.Children.Add(nowPlayingCard);
            rootPanel.Children.Add(playerDock);
            rootPanel.DataContext = vm;

            var window = new Window { Content = rootPanel, ShowActivated = false };
            try
            {
                var localArt = CreateSampleArtworkPng(Color.FromRgb(118, 124, 184));
                var amazonArt = CreateSampleArtworkPng(Color.FromRgb(42, 212, 200));
                playback.Load(new Track
                {
                    FilePath = Path.Combine(temp, "local.flac"),
                    Title = "Local Reverie",
                    Artist = "Studio Ensemble",
                    Album = "Local Sessions",
                    Duration = TimeSpan.FromSeconds(212),
                    ArtworkBytes = localArt
                }, autoPlay: true);

                var statusSub = FindNamed<TextBlock>(nowPlayingCard, "NowPlayingStatusSubtitle");
                var shareBtn = FindNamed<Button>(nowPlayingCard, "ShareCurrentTrackButton");
                var compactHeroHost = FindNamed<Grid>(nowPlayingCard, "CompactNowPlayingHeroHost");
                var compactTitle = FindNamed<TextBlock>(nowPlayingCard, "CompactHeroTitleText");
                var compactArtist = FindNamed<TextBlock>(nowPlayingCard, "CompactHeroArtistText");
                var compactRefresh = FindNamed<Button>(nowPlayingCard, "CompactRefreshEnrichmentButton");
                var expandedRefresh = FindNamed<Button>(nowPlayingCard, "ExpandedRefreshEnrichmentButton");
                var expandedBadge = FindNamed<TextBlock>(nowPlayingCard, "ExpandedNowPlayingBadgeText");
                var dockStop = FindNamed<Button>(playerDock, "DockStopButton");
                var dockRepeat = FindNamed<Button>(playerDock, "DockRepeatButton");
                var dockShuffle = FindNamed<ToggleButton>(playerDock, "DockShuffleButton");
                var dockPrev = FindNamed<Button>(playerDock, "DockPreviousButton");
                var dockPlay = FindNamed<Button>(playerDock, "DockTogglePlaybackButton");
                var dockNext = FindNamed<Button>(playerDock, "DockNextButton");
                var dockSeek = FindNamed<Slider>(playerDock, "DockSeekSlider");
                var dockVolume = FindNamed<Grid>(playerDock, "PlayerDockVolumeGrid");
                var dockVolumeText = FindNamed<TextBlock>(playerDock, "DockVolumePercentText");

                void LayoutNow()
                {
                    rootPanel.Measure(new Size(1320, 820));
                    rootPanel.Arrange(new Rect(0, 0, 1320, 820));
                    rootPanel.UpdateLayout();
                    Pump();
                }

                // 1. Local state verification
                LayoutNow();
                Require(compactTitle.Text == "Local Reverie" && expandedBadge.Text == "NOW PLAYING", $"Local XAML binding mismatch: {compactTitle.Text}/{expandedBadge.Text}");
                Require(shareBtn.IsEnabled && compactRefresh.IsEnabled && expandedRefresh.IsEnabled &&
                        dockStop.IsEnabled && dockRepeat.IsEnabled && dockShuffle.IsEnabled && dockVolume.IsEnabled && dockSeek.IsEnabled,
                    "Local controls must be enabled in Local mode");
                Require(dockVolumeText.Text == vm.VolumePercentText && dockVolume.Opacity == 1.0 && compactRefresh.Opacity == 1.0,
                    $"Local volume/refresh visual state unexpected: text='{dockVolumeText.Text}', volOpacity={dockVolume.Opacity}, refreshOpacity={compactRefresh.Opacity}");
                var localArtistRect = compactArtist.TransformToAncestor(compactHeroHost).TransformBounds(new Rect(compactArtist.RenderSize));
                Require(localArtistRect.Bottom <= compactHeroHost.ActualHeight + 0.5,
                    $"CH-V01: Local compact artist clipped ({localArtistRect.Bottom:0.0} > {compactHeroHost.ActualHeight:0.0})");

                // 2. Switch to Amazon Music with live artwork & spectrum
                vm.SetCompactVisualizerHeight(140);
                vm.SetExpandedVisualizerHeight(180);
                vm.SetPlaybackSource(true);
                vm.UpdateAmazonAudio(9001, audible: true);
                var snap = new AmazonNowPlayingSnapshot("Midnight City", "M83", "Hurry Up, We're Dreaming", null, true, false, 64, 243);
                vm.ObserveImmersiveAmazon(snap, (_, _, _) => Task.FromResult(true), () => true);
                ((AmazonNowPlayingPopupViewModel)vm.ImmersiveSource).SetArtwork(amazonArt);
                var levels = Enumerable.Range(0, vm.VisualizerBars.Count)
                    .Select(i => 0.20f + 0.72f * (float)Math.Abs(Math.Sin((i + 1) * 0.28)))
                    .ToArray();
                analyzer.EmitFrame(levels);
                Pump();
                // Advance rendered bar geometry deterministically for headless PNG capture (no HWND CompositionTarget tick).
                for (var i = 0; i < vm.VisualizerBars.Count; i++)
                {
                    vm.VisualizerBars[i].Level = levels[i];
                    vm.VisualizerBars[i].Height = Math.Max(6d, levels[i] * 140d);
                    vm.VisualizerBars[i].ExpandedHeight = VisualizerBarGeometry.ExpandedHeight(levels[i], 180);
                }

                foreach (var theme in WpfDesignChecks.Themes)
                {
                    ThemeManager.Apply(theme);
                    LayoutNow();
                    Require(compactTitle.Text == "Midnight City", $"{theme}: CompactHeroTitleText='{compactTitle.Text}'");
                    Require(statusSub.Text == "Amazon Music · Playing", $"{theme}: NowPlayingStatusSubtitle='{statusSub.Text}'");
                    Require(expandedBadge.Text == "AMAZON MUSIC", $"{theme}: ExpandedNowPlayingBadgeText='{expandedBadge.Text}'");
                    Require(!shareBtn.IsEnabled && !compactRefresh.IsEnabled && !expandedRefresh.IsEnabled &&
                            !dockStop.IsEnabled && !dockRepeat.IsEnabled && !dockShuffle.IsEnabled && !dockVolume.IsEnabled && !dockSeek.IsEnabled,
                        $"{theme}: Local-only controls not gated during Amazon playback");
                    Require(dockPrev.IsEnabled && dockPlay.IsEnabled && dockNext.IsEnabled,
                        $"{theme}: Amazon dock transport (Prev/Play/Next) must stay enabled");
                    Require(dockVolumeText.Text == "—" && dockVolume.Opacity < 0.6 && compactRefresh.Opacity < 0.6,
                        $"{theme}: CH-V02 volume/refresh must visually dim and not display local volume % (text='{dockVolumeText.Text}', volOpacity={dockVolume.Opacity}, refreshOpacity={compactRefresh.Opacity})");
                    var amazonArtistRect = compactArtist.TransformToAncestor(compactHeroHost).TransformBounds(new Rect(compactArtist.RenderSize));
                    Require(amazonArtistRect.Bottom <= compactHeroHost.ActualHeight + 0.5,
                        $"{theme}: CH-V01 Amazon compact artist clipped ({amazonArtistRect.Bottom:0.0} > {compactHeroHost.ActualHeight:0.0})");
                    Require(Math.Abs(dockSeek.Value - 64.0) < 0.1 && Math.Abs(dockSeek.Maximum - 243.0) < 0.1,
                        $"{theme}: CH-V02 dock progress must reflect Amazon playback position ({dockSeek.Value}/{dockSeek.Maximum})");

                    if (evidenceDir is { Length: > 0 } && theme is AppTheme.DarkMonochrome or AppTheme.OledBlack or AppTheme.AuroraPulse)
                    {
                        Directory.CreateDirectory(evidenceDir);
                        SavePng(rootPanel, Path.Combine(evidenceDir, $"chameleon-amazon-compact-{theme}.png"));
                    }
                }

                // Restore Local state and verify CH-V02 controls/volume restore completely
                vm.SetPlaybackSource(false);
                LayoutNow();
                Require(dockVolume.IsEnabled && dockVolume.Opacity == 1.0 && dockVolumeText.Text == vm.VolumePercentText &&
                        dockSeek.IsEnabled && compactRefresh.IsEnabled && compactRefresh.Opacity == 1.0,
                    $"CH-V02: Local controls did not restore cleanly (volText='{dockVolumeText.Text}', volOpacity={dockVolume.Opacity})");

                // Render Expanded Now Playing + Dock & Local restored evidence if requested
                if (evidenceDir is { Length: > 0 })
                {
                    ThemeManager.Apply(AppTheme.DarkMonochrome);
                    LayoutNow();
                    SavePng(rootPanel, Path.Combine(evidenceDir, "chameleon-local-restored-DarkMonochrome.png"));

                    vm.SetPlaybackSource(true);
                    vm.ObserveImmersiveAmazon(snap, (_, _, _) => Task.FromResult(true), () => true);
                    ((AmazonNowPlayingPopupViewModel)vm.ImmersiveSource).SetArtwork(amazonArt);
                    vm.ToggleNowPlayingModeCommand.Execute(null);
                    LayoutNow();
                    SavePng(rootPanel, Path.Combine(evidenceDir, "chameleon-amazon-expanded-DarkMonochrome.png"));
                    vm.ToggleNowPlayingModeCommand.Execute(null);
                    vm.SetPlaybackSource(false);
                }
            }
            finally
            {
                window.Content = null;
                window.Close();
                Restore();
                Cleanup(vm, temp);
            }
        });

        check("Chameleon F-190-01: fatal Amazon browser failure restores local dock transport and seek without Space", () =>
        {
            var (vm, playback, _, _, temp) = CreateHarness();
            var prevProfile = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
            Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", temp);
            try
            {
                playback.Load(new Track
                {
                    FilePath = Path.Combine(temp, "local-resume.flac"),
                    Title = "Local Resume",
                    Artist = "Studio Band",
                    Duration = TimeSpan.FromSeconds(180)
                }, autoPlay: false);
                var mainWindow = new CadenceStudio.App.MainWindow(vm);
                try
                {
                    Pump();
                    var dockPrev = FindNamed<Button>(mainWindow, "DockPreviousButton");
                    var dockPlay = FindNamed<Button>(mainWindow, "DockTogglePlaybackButton");
                    var dockNext = FindNamed<Button>(mainWindow, "DockNextButton");
                    var dockSeek = FindNamed<Slider>(mainWindow, "DockSeekSlider");

                    // W2 regression check: switching Amazon <-> Local must never seek local track.
                    var localPosBefore = vm.PositionSeconds;
                    var amazon = new AmazonNowPlayingSnapshot("Stream Track", "Artist", "Album", null, true, false, 92, 243);
                    for (var i = 0; i < 3; i++)
                    {
                        vm.SetPlaybackSource(true);
                        vm.ObserveImmersiveAmazon(amazon with { PositionSeconds = 92 + i }, (_, _, _) => Task.FromResult(true), () => true);
                        Pump();
                        vm.SetPlaybackSource(false);
                        Pump();
                    }
                    Require(playback.SeekCalls == 0 && Math.Abs(vm.PositionSeconds - localPosBefore) < 0.01,
                        $"Source switching unexpectedly sought local track (SeekCalls={playback.SeekCalls})");

                    // Now simulate active Amazon listening followed by fatal browser loss (OnAmazonBrowserUnavailable).
                    vm.SetPlaybackSource(true);
                    vm.ObserveImmersiveAmazon(amazon, (_, _, _) => Task.FromResult(true), () => true);
                    Pump();
                    vm.SetPlaybackSource(false, interrupted: true);
                    vm.UpdateAmazonAudio(null, audible: false, explicitStop: true);
                    Pump();

                    Require(vm.IsLocalPlaybackSource && ReferenceEquals(vm.ActiveTransportSource, vm),
                        "ActiveTransportSource must return to local ViewModel immediately after browser loss");
                    Require(dockPrev.IsEnabled && dockPlay.IsEnabled && dockNext.IsEnabled && dockSeek.IsEnabled,
                        $"F-190-01: Local dock controls stayed disabled after browser loss (prev={dockPrev.IsEnabled}, play={dockPlay.IsEnabled}, next={dockNext.IsEnabled}, seek={dockSeek.IsEnabled})");

                    // Clicking dock Play immediately starts local playback without pressing Space.
                    var playsBefore = playback.PlayCalls;
                    dockPlay.Command!.Execute(null);
                    Pump();
                    Require(playback.PlayCalls == playsBefore + 1, "Dock Play did not resume local playback after browser loss");
                }
                finally
                {
                    mainWindow.Close();
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", prevProfile);
                Cleanup(vm, temp);
            }
        });

        check("Chameleon F-190-02/W5: muted Amazon snapshot disables dock transport and unmuting restores it", () =>
        {
            var (vm, _, _, _, temp) = CreateHarness();
            var prevProfile = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
            Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", temp);
            try
            {
                var mainWindow = new CadenceStudio.App.MainWindow(vm);
                try
                {
                    var dockPrev = FindNamed<Button>(mainWindow, "DockPreviousButton");
                    var dockPlay = FindNamed<Button>(mainWindow, "DockTogglePlaybackButton");
                    var dockNext = FindNamed<Button>(mainWindow, "DockNextButton");

                    var active = new AmazonNowPlayingSnapshot("Canvas Song", "Artist", "Album", null, true, false, 40, 210);
                    vm.SetPlaybackSource(true);
                    vm.ObserveImmersiveAmazon(active, (_, _, _) => Task.FromResult(true), () => true);
                    Pump();
                    Require(dockPrev.IsEnabled && dockPlay.IsEnabled && dockNext.IsEnabled,
                        "Unmuted Amazon snapshot must enable dock transport");

                    vm.ObserveImmersiveAmazon(active with { IsMuted = true }, (_, _, _) => Task.FromResult(false), () => true);
                    Pump();
                    var src = (AmazonNowPlayingPopupViewModel)vm.ImmersiveSource;
                    Require(src.PlaybackStatusText == "Amazon Music · Muted", $"Unexpected muted status: {src.PlaybackStatusText}");
                    Require(!dockPrev.IsEnabled && !dockPlay.IsEnabled && !dockNext.IsEnabled,
                        $"W5: Muted Amazon snapshot left dock transport enabled (prev={dockPrev.IsEnabled}, play={dockPlay.IsEnabled}, next={dockNext.IsEnabled})");

                    vm.ObserveImmersiveAmazon(active with { IsMuted = false, IsPlaying = false }, (_, _, _) => Task.FromResult(true), () => true);
                    Pump();
                    Require(dockPrev.IsEnabled && dockPlay.IsEnabled && dockNext.IsEnabled,
                        "Unmuting paused Amazon track must re-enable dock transport");
                }
                finally
                {
                    mainWindow.Close();
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", prevProfile);
                Cleanup(vm, temp);
            }
        });

        check("Chameleon F-190-03/m1: closing WindowVisualizerWindow preserves Amazon ownership and ImmersiveSource", () =>
        {
            var (vm, _, _, _, temp) = CreateHarness();
            try
            {
                var snap = new AmazonNowPlayingSnapshot("Visualizer Track", "Artist", "Album", null, true, false, 35, 220);
                vm.SetPlaybackSource(true);
                vm.ObserveImmersiveAmazon(snap, (_, _, _) => Task.FromResult(true), () => true);
                var beforeSource = vm.ImmersiveSource;

                var visualizer = new CadenceStudio.App.WindowVisualizerWindow(vm);
                typeof(CadenceStudio.App.WindowVisualizerWindow)
                    .GetMethod("OnClosing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(visualizer, [new System.ComponentModel.CancelEventArgs()]);
                visualizer.Close();
                Pump();

                Require(vm.AmazonOwnsMediaKeys, "Closing WindowVisualizerWindow must not drop Amazon playback ownership");
                Require(ReferenceEquals(vm.ImmersiveSource, beforeSource) && ReferenceEquals(vm.ActiveTransportSource, beforeSource),
                    "Closing WindowVisualizerWindow must not reset ImmersiveSource or ActiveTransportSource");
                var amazonVm = (AmazonNowPlayingPopupViewModel)vm.ImmersiveSource;
                Require(amazonVm.NowPlayingTitle == "Visualizer Track" && amazonVm.TogglePlaybackCommand.CanExecute(null) && amazonVm.NextCommand.CanExecute(null),
                    "Closing WindowVisualizerWindow must keep Amazon transport executable");
            }
            finally { Cleanup(vm, temp); }
        });

        check("Chameleon F-190-03/k1: opening and closing Window Visualizer through MainWindow preserves Amazon ownership and dock transport", () =>
        {
            var (vm, playback, _, _, temp) = CreateHarness();
            var prevProfile = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
            Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", temp);
            try
            {
                playback.Load(new Track
                {
                    FilePath = Path.Combine(temp, "local-bg.flac"),
                    Title = "Background Local",
                    Artist = "Local Artist",
                    Duration = TimeSpan.FromSeconds(200)
                }, autoPlay: false);

                var dispatched = new List<AmazonTransportAction>();
                var snap = new AmazonNowPlayingSnapshot("MainWindow Visualizer Track", "Amazon Artist", "Amazon Album", null, true, false, 48, 235);
                vm.SetPlaybackSource(true);
                vm.ObserveImmersiveAmazon(snap, (action, _, _) =>
                {
                    dispatched.Add(action);
                    return Task.FromResult(true);
                }, () => true);

                // Keep the visualizer window off-screen and non-activating during headless qualification.
                vm.CaptureWindowVisualizerPlacement(-32000, -32000, 640, 420);

                var mainWindow = new CadenceStudio.App.MainWindow(vm);
                try
                {
                    Pump();
                    var beforeSource = vm.ImmersiveSource;
                    var dockPrev = FindNamed<Button>(mainWindow, "DockPreviousButton");
                    var dockPlay = FindNamed<Button>(mainWindow, "DockTogglePlaybackButton");
                    var dockNext = FindNamed<Button>(mainWindow, "DockNextButton");

                    var showMethod = typeof(CadenceStudio.App.MainWindow)
                        .GetMethod("ShowWindowVisualizer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    var visField = typeof(CadenceStudio.App.MainWindow)
                        .GetField("_windowVisualizer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                    // Open the real WindowVisualizerWindow through MainWindow so MainWindow attaches its Closed handler.
                    showMethod.Invoke(mainWindow, [false]);
                    Pump();
                    var opened = visField.GetValue(mainWindow) as Window;
                    Require(opened is CadenceStudio.App.WindowVisualizerWindow, "MainWindow did not open WindowVisualizerWindow");

                    // Close through the real window lifecycle so MainWindow's Closed handler executes.
                    opened!.Close();
                    Pump();

                    Require(visField.GetValue(mainWindow) is null, "MainWindow did not clear _windowVisualizer on close");
                    Require(vm.AmazonOwnsMediaKeys && !vm.IsLocalPlaybackSource,
                        "Closing Window Visualizer through MainWindow must not restore local playback ownership");
                    Require(ReferenceEquals(vm.ImmersiveSource, beforeSource) && ReferenceEquals(vm.ActiveTransportSource, beforeSource),
                        "F-190-03/k1: MainWindow Closed handler reset ImmersiveSource/ActiveTransportSource while Amazon owned playback");
                    Require(dockPrev.IsEnabled && dockPlay.IsEnabled && dockNext.IsEnabled,
                        $"F-190-03/k1: Dock transport became disabled after closing visualizer (prev={dockPrev.IsEnabled}, play={dockPlay.IsEnabled}, next={dockNext.IsEnabled})");

                    var localPlaysBefore = playback.PlayCalls;
                    dockNext.Command!.Execute(null);
                    Pump();
                    Require(dispatched.SequenceEqual([AmazonTransportAction.Next]) && playback.PlayCalls == localPlaysBefore,
                        "F-190-03/k1: Dock Next after visualizer close did not route to Amazon transport");

                    // Legitimate transition back to local playback still restores local ownership and controls cleanly.
                    vm.SetPlaybackSource(false);
                    Pump();
                    Require(vm.IsLocalPlaybackSource && ReferenceEquals(vm.ImmersiveSource, vm) && ReferenceEquals(vm.ActiveTransportSource, vm),
                        "Legitimate Amazon -> Local transition failed after visualizer close");
                }
                finally
                {
                    var leftover = typeof(CadenceStudio.App.MainWindow)
                        .GetField("_windowVisualizer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(mainWindow) as Window;
                    leftover?.Close();
                    mainWindow.Close();
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", prevProfile);
                Cleanup(vm, temp);
            }
        });

        check("Chameleon F-190-06: held Space auto-repeat toggles playback once and consumes repeats", () =>
        {
            var (vm, playback, _, _, temp) = CreateHarness();
            var prevProfile = Environment.GetEnvironmentVariable("CADENCE_V2_TEST_PROFILE");
            Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", temp);
            try
            {
                playback.Load(new Track
                {
                    FilePath = Path.Combine(temp, "repeat.flac"),
                    Title = "Repeat Guard",
                    Artist = "Artist",
                    Duration = TimeSpan.FromSeconds(150)
                }, autoPlay: false);
                var mainWindow = new CadenceStudio.App.MainWindow(vm);
                try
                {
                    var source = new HeadlessPresentationSource { RootVisual = mainWindow };
                    var setRepeat = typeof(KeyEventArgs).GetMethod("SetRepeat",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    KeyEventArgs SendSpace(UIElement target, bool repeat)
                    {
                        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Space)
                        {
                            RoutedEvent = Keyboard.PreviewKeyDownEvent
                        };
                        if (repeat) setRepeat.Invoke(args, [true]);
                        target.RaiseEvent(args);
                        return args;
                    }

                    var dockNext = FindNamed<Button>(mainWindow, "DockNextButton");
                    var before = playback.PlayCalls + playback.PauseCalls;
                    var first = SendSpace(dockNext, repeat: false);
                    var allRepeatsHandled = true;
                    for (var i = 0; i < 5; i++)
                    {
                        if (!SendSpace(dockNext, repeat: true).Handled)
                            allRepeatsHandled = false;
                    }
                    Pump();

                    var toggles = playback.PlayCalls + playback.PauseCalls - before;
                    Require(first.Handled && allRepeatsHandled && toggles == 1,
                        $"F-190-06: Held Space with 5 repeats caused {toggles} toggles (allRepeatsHandled={allRepeatsHandled})");
                }
                finally
                {
                    mainWindow.Close();
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable("CADENCE_V2_TEST_PROFILE", prevProfile);
                Cleanup(vm, temp);
            }
        });
    }
}
