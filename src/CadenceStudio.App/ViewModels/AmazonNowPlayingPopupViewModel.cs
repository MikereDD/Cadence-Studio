using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Input;
using System.Threading.Tasks;
using CadenceStudio.App.Services;
using CadenceStudio.App.Models;

namespace CadenceStudio.App.ViewModels;

internal sealed class AmazonNowPlayingPopupViewModel
    : INotifyPropertyChanged
{
    private AmazonNowPlayingSnapshot _snapshot;
    private byte[]? _artwork;
    private bool _transportExecuting;
    private readonly bool _isPlaceholder;

    public AmazonNowPlayingSnapshot Snapshot => _snapshot;

    public AmazonNowPlayingPopupViewModel(
        AmazonNowPlayingSnapshot snapshot,
        Func<AmazonTransportAction, Task<bool>> executeTransport,
        Func<bool> authorized,
        Func<bool> available,
        bool isPlaceholder = false)
    {
        _snapshot = snapshot;
        _isPlaceholder = isPlaceholder;

        bool CanExecute() =>
            !_transportExecuting &&
            !_snapshot.IsMuted &&
            authorized() &&
            available();

        async Task<bool> ExecuteTransportAsync(
            AmazonTransportAction action)
        {
            if (!CanExecute())
                return false;

            _transportExecuting = true;

            try
            {
                RefreshTransportCommands();
                return await executeTransport(action);
            }
            finally
            {
                _transportExecuting = false;
                RefreshTransportCommands();
            }
        }

        PreviousCommand = new TransportCommand(
            () => ExecuteTransportAsync(AmazonTransportAction.Previous),
            CanExecute);

        TogglePlaybackCommand = new TransportCommand(
            () => ExecuteTransportAsync(AmazonTransportAction.TogglePlayback),
            CanExecute);

        NextCommand = new TransportCommand(
            () => ExecuteTransportAsync(AmazonTransportAction.Next),
            CanExecute);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string NowPlayingSourceLabel =>
        "AMAZON MUSIC - NOW PLAYING";

    public string NowPlayingBadgeLabel =>
        "AMAZON MUSIC";

    public string TrackIdentity =>
        _snapshot.TrackIdentity;

    public Uri? ArtworkUri =>
        _snapshot.ArtworkUri;

    public string NowPlayingTitle =>
        _snapshot.Title;

    public string NowPlayingArtist =>
        _snapshot.Artist;

    public string NowPlayingAlbum =>
        _snapshot.Album;

    public string PlaybackStatusText =>
        _isPlaceholder
            ? "Amazon Music · Waiting"
            : _snapshot.IsMuted
                ? "Amazon Music · Muted"
                : _snapshot.IsPlaying
                    ? "Amazon Music · Playing"
                    : "Amazon Music · Paused";

    public string NowPlayingMetadata =>
        _isPlaceholder
            ? "Amazon Music"
            : _snapshot.IsMuted
                ? "Amazon Music · Muted"
                : "Amazon Music · Live stream";

    public string NowPlayingFormat =>
        "Browser audio stream";

    public string NowPlayingArtworkSource =>
        _artwork is { Length: > 0 }
            ? "Amazon Music artwork"
            : "Cadence fallback";

    public string NowPlayingDetailsText => BuildDetailsText();

    public string LyricsText =>
        "Lyrics lookup is available for local library tracks.";

    public string LyricsSourceText =>
        string.Empty;

    public string ArtistBioText =>
        "Artist biography enrichment is available for local library tracks.";

    public string BioSourceText =>
        "Amazon Music playback";

    public string MusicBrainzStatus =>
        "Amazon Music stream (local enrichment unavailable)";

    public string EnrichmentStatus =>
        "Enrichment refresh applies to local library tracks.";

    public bool IsEnrichmentLoading => false;

    public bool IsPlaybackPlaying =>
        _snapshot.IsPlaying;

    public bool CanSeek => false;

    public string SeekSliderToolTip =>
        "Playback position (seeking is unavailable for Amazon Music streams)";

    public double PositionSeconds
    {
        get => _snapshot.PositionSeconds;
        set
        {
            // Amazon Music playback position is observed read-only; dock seeking is disabled.
        }
    }

    public double DurationSeconds =>
        _snapshot.DurationSeconds;

    public string PositionText => DurationSeconds > 0 ? Clock(PositionSeconds) : "—";
    public string DurationText => DurationSeconds > 0 ? Clock(DurationSeconds) : "—";

    private static string Clock(double seconds) => seconds >= 0 && seconds < TimeSpan.MaxValue.TotalSeconds
        ? MainWindowViewModel.FormatTime(TimeSpan.FromSeconds(seconds)) : "—";

    public byte[]? NowPlayingArtwork =>
        _artwork;

    public ICommand PreviousCommand { get; }

    public ICommand TogglePlaybackCommand { get; }

    public ICommand NextCommand { get; }

    public bool Update(AmazonNowPlayingSnapshot snapshot)
    {
        if (!string.Equals(
                TrackIdentity,
                snapshot.TrackIdentity,
                StringComparison.Ordinal))
            return false;

        var previous = _snapshot;
        _snapshot = snapshot;

        var stateChanged = previous.IsPlaying != snapshot.IsPlaying || previous.IsMuted != snapshot.IsMuted;
        if (previous.IsPlaying != snapshot.IsPlaying)
            Notify(nameof(IsPlaybackPlaying));

        if (stateChanged)
        {
            Notify(nameof(PlaybackStatusText));
            Notify(nameof(NowPlayingMetadata));
            Notify(nameof(NowPlayingDetailsText));
            if (previous.IsMuted != snapshot.IsMuted)
                RefreshTransportCommands();
        }

        if (previous.PositionSeconds != snapshot.PositionSeconds)
        {
            Notify(nameof(PositionSeconds));
            Notify(nameof(PositionText));
        }

        if (previous.DurationSeconds != snapshot.DurationSeconds)
        {
            Notify(nameof(DurationSeconds));
            Notify(nameof(DurationText));
            Notify(nameof(NowPlayingDetailsText));
        }

        if (previous.ArtworkUri != snapshot.ArtworkUri)
        {
            ResetArtworkAttempts();
            _artwork = null;
            Notify(nameof(NowPlayingArtwork));
            Notify(nameof(NowPlayingArtworkSource));
            Notify(nameof(ArtworkUri));
        }

        return true;
    }

    private string BuildDetailsText()
    {
        if (_isPlaceholder)
        {
            return "Source: Amazon Music\n\nStart or resume playback in Amazon Music to display live track metadata and artwork here.";
        }

        var builder = new StringBuilder();
        builder.AppendLine("Source: Amazon Music");
        builder.AppendLine($"Title: {_snapshot.Title}");
        if (!string.IsNullOrWhiteSpace(_snapshot.Artist))
            builder.AppendLine($"Artist: {_snapshot.Artist}");
        if (!string.IsNullOrWhiteSpace(_snapshot.Album))
            builder.AppendLine($"Album: {_snapshot.Album}");
        if (DurationSeconds > 0)
            builder.AppendLine($"Duration: {DurationText}");
        builder.AppendLine($"State: {(_snapshot.IsMuted ? "Muted" : _snapshot.IsPlaying ? "Playing" : "Paused")}");
        builder.AppendLine();
        builder.Append("Local file tags, MusicBrainz enrichment, lyrics, and local file actions are unavailable while streaming Amazon Music.");
        return builder.ToString();
    }

    // Bounded artwork recovery for this popup's current artwork URI.
    private readonly AmazonArtworkRetryPolicy _artworkRetry = new();

    internal bool CanStartArtworkAttempt(DateTime utcNow) =>
        _artworkRetry.CanStart(utcNow);

    internal void RecordArtworkAttempt() => _artworkRetry.RecordAttempt();

    /// <summary>Returns true when another attempt is allowed later.</summary>
    internal bool ScheduleArtworkRetry(DateTime utcNow) =>
        _artworkRetry.ScheduleRetry(utcNow);

    private void ResetArtworkAttempts() => _artworkRetry.Reset();

    public void SetArtwork(byte[]? artwork)
    {
        _artwork = artwork;
        Notify(nameof(NowPlayingArtwork));
        Notify(nameof(NowPlayingArtworkSource));
    }

    private void Notify(
        [CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(
            this,
            new PropertyChangedEventArgs(propertyName));
    }

    private sealed class TransportCommand(
        Func<Task<bool>> execute,
        Func<bool> authorized) : ICommand
    {
        private bool _executing;

        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) =>
            !_executing && authorized();

        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter))
                return;

            _executing = true;

            try
            {
                Refresh();
                await execute();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Amazon command: {ex.GetType().Name}");
            }
            finally
            {
                _executing = false;
                Refresh();
            }
        }

        public void Refresh() =>
            CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RefreshTransportCommands()
    {
        ((TransportCommand)PreviousCommand).Refresh();
        ((TransportCommand)TogglePlaybackCommand).Refresh();
        ((TransportCommand)NextCommand).Refresh();
    }
}
