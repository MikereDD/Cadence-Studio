using CadenceStudio.App.Models;
using CadenceStudio.App.Services;
using CadenceStudio.Core;

namespace CadenceStudio.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Shared active listening source for MainWindow (Compact/Expanded Now Playing, Insights, Dock)
    // and WindowVisualizerWindow. Local-only controls remain explicitly gated via IsLocalPlaybackSource.
    private AmazonNowPlayingPopupViewModel? _immersiveAmazon;
    private CancellationTokenSource? _immersiveLoad;
    private bool _immersiveInterrupted;
    private static readonly AmazonNowPlayingPopupViewModel WaitingForAmazon = new(
        new AmazonNowPlayingSnapshot("Amazon Music", "", "", null, false, false, 0, 0),
        _ => Task.FromResult(false), () => false, () => false, isPlaceholder: true);

    public object ImmersiveSource => AmazonOwnsMediaKeys || _immersiveInterrupted
        ? _immersiveAmazon ?? WaitingForAmazon : this;

    // Dock transport and progress follow playback ownership directly so an Amazon
    // browser failure leaves local transport and seek immediately usable.
    public object ActiveTransportSource => AmazonOwnsMediaKeys
        ? _immersiveAmazon ?? WaitingForAmazon : this;

    public bool IsLocalPlaybackSource => !AmazonOwnsMediaKeys;

    public bool IsAmazonListeningActive => AmazonOwnsMediaKeys || _immersiveInterrupted;

    public string NowPlayingBadgeLabel => "NOW PLAYING";

    public string ActiveTransportSourceLabel => AmazonOwnsMediaKeys ? "Amazon Music" : "Local";

    public bool CanExecuteActivePrevious => AmazonOwnsMediaKeys
        ? ImmersiveSource is AmazonNowPlayingPopupViewModel amazon && amazon.PreviousCommand.CanExecute(null)
        : PreviousCommand.CanExecute(null);

    public bool CanExecuteActiveTogglePlayback => AmazonOwnsMediaKeys
        ? ImmersiveSource is AmazonNowPlayingPopupViewModel amazon && amazon.TogglePlaybackCommand.CanExecute(null)
        : TogglePlaybackCommand.CanExecute(null);

    public bool CanExecuteActiveNext => AmazonOwnsMediaKeys
        ? ImmersiveSource is AmazonNowPlayingPopupViewModel amazon && amazon.NextCommand.CanExecute(null)
        : NextCommand.CanExecute(null);

    public string ActiveTrayTooltipText
    {
        get
        {
            if (AmazonOwnsMediaKeys)
            {
                if (ImmersiveSource is AmazonNowPlayingPopupViewModel amazon &&
                    !string.IsNullOrWhiteSpace(amazon.NowPlayingTitle) &&
                    !string.Equals(amazon.NowPlayingTitle, "Amazon Music", StringComparison.Ordinal))
                {
                    var amazonText = string.IsNullOrWhiteSpace(amazon.NowPlayingArtist)
                        ? $"{ProductInfo.Name} • {amazon.NowPlayingTitle}"
                        : $"{ProductInfo.Name} • {amazon.NowPlayingArtist} — {amazon.NowPlayingTitle}";
                    return amazonText.Length <= 63 ? amazonText : amazonText[..60] + "...";
                }

                return $"{ProductInfo.Name} • Amazon Music";
            }

            var title = NowPlayingTitle;
            var artist = NowPlayingArtist;
            var text = title == "Nothing playing"
                ? ProductInfo.Name
                : $"{ProductInfo.Name} • {artist} — {title}";
            return text.Length <= 63 ? text : text[..60] + "...";
        }
    }

    public void ExecuteActivePrevious()
    {
        if (AmazonOwnsMediaKeys)
        {
            if (ImmersiveSource is AmazonNowPlayingPopupViewModel amazon &&
                amazon.PreviousCommand.CanExecute(null))
            {
                amazon.PreviousCommand.Execute(null);
            }

            return;
        }

        if (PreviousCommand.CanExecute(null))
        {
            PreviousCommand.Execute(null);
        }
    }

    public void ExecuteActiveTogglePlayback()
    {
        if (AmazonOwnsMediaKeys)
        {
            if (ImmersiveSource is AmazonNowPlayingPopupViewModel amazon &&
                amazon.TogglePlaybackCommand.CanExecute(null))
            {
                amazon.TogglePlaybackCommand.Execute(null);
            }

            return;
        }

        if (TogglePlaybackCommand.CanExecute(null))
        {
            TogglePlaybackCommand.Execute(null);
        }
    }

    public void ExecuteActiveNext()
    {
        if (AmazonOwnsMediaKeys)
        {
            if (ImmersiveSource is AmazonNowPlayingPopupViewModel amazon &&
                amazon.NextCommand.CanExecute(null))
            {
                amazon.NextCommand.Execute(null);
            }

            return;
        }

        if (NextCommand.CanExecute(null))
        {
            NextCommand.Execute(null);
        }
    }

    internal void LogAmazonTransportDiagnostic(string message) => _logger.Info(message);

    internal void ResetImmersiveSource(bool interrupted = false)
    {
        _immersiveInterrupted = interrupted;
        _immersiveAmazon = null;
        CancelImmersiveArtwork();
        OnPropertyChanged(nameof(ImmersiveSource));
        OnPropertyChanged(nameof(ActiveTransportSource));
        OnPropertyChanged(nameof(IsAmazonListeningActive));
    }

    internal void ObserveImmersiveAmazon(AmazonNowPlayingSnapshot? snapshot,
        Func<AmazonTransportAction, AmazonNowPlayingSnapshot, Func<bool>, Task<bool>> transport,
        Func<bool> available)
    {
        if (!AmazonOwnsMediaKeys || snapshot is null)
        {
            if (_immersiveAmazon != null) ResetImmersiveSource();
            return;
        }

        var model = _immersiveAmazon;
        var previousUri = model?.ArtworkUri;
        var wasPlaying = model?.IsPlaybackPlaying;
        if (model == null || !model.Update(snapshot))
        {
            CancelImmersiveArtwork();
            bool Current() => AmazonOwnsMediaKeys && ReferenceEquals(_immersiveAmazon, model);
            model = new AmazonNowPlayingPopupViewModel(snapshot,
                action => transport(action, model!.Snapshot, Current), Current, available);
            _immersiveAmazon = model;
            OnPropertyChanged(nameof(ImmersiveSource));
            OnPropertyChanged(nameof(ActiveTransportSource));
        }
        else
        {
            if (previousUri != model.ArtworkUri) CancelImmersiveArtwork();
            if (wasPlaying != model.IsPlaybackPlaying)
            {
                OnPropertyChanged(nameof(ImmersiveSource));
                OnPropertyChanged(nameof(ActiveTransportSource));
            }
            model.RefreshTransportCommands();
        }

        if (model.ArtworkUri is { } uri && model.NowPlayingArtwork == null && _immersiveLoad == null &&
            model.CanStartArtworkAttempt(DateTime.UtcNow))
        {
            model.RecordArtworkAttempt();
            _immersiveLoad = new CancellationTokenSource();
            _ = LoadImmersiveArtworkAsync(model, uri, _immersiveLoad);
        }
    }

    private void CancelImmersiveArtwork()
    {
        var previous = _immersiveLoad;
        _immersiveLoad = null;
        previous?.Cancel();
    }

    private async Task LoadImmersiveArtworkAsync(AmazonNowPlayingPopupViewModel model, Uri uri, CancellationTokenSource request)
    {
        try
        {
            var bytes = await AmazonArtworkLoader.LoadAsync(uri, request.Token);
            if (!ReferenceEquals(request, _immersiveLoad) || !ReferenceEquals(model, _immersiveAmazon) ||
                !AmazonOwnsMediaKeys || model.ArtworkUri != uri) return;
            if (bytes == null) model.ScheduleArtworkRetry(DateTime.UtcNow);
            else model.SetArtwork(bytes);
        }
        finally
        {
            if (ReferenceEquals(request, _immersiveLoad)) _immersiveLoad = null;
            request.Dispose();
        }
    }
}
