using CadenceStudio.App.Models;
using CadenceStudio.App.Services;

namespace CadenceStudio.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    // Only the listening panel and transport change source. The stage and settings stay on the main VM.
    private AmazonNowPlayingPopupViewModel? _immersiveAmazon;
    private CancellationTokenSource? _immersiveLoad;
    private bool _immersiveInterrupted;
    private static readonly AmazonNowPlayingPopupViewModel WaitingForAmazon = new(
        new AmazonNowPlayingSnapshot("Amazon Music", "", "", null, false, false, 0, 0),
        _ => Task.FromResult(false), () => false, () => false);

    public object ImmersiveSource => AmazonOwnsMediaKeys || _immersiveInterrupted
        ? _immersiveAmazon ?? WaitingForAmazon : this;

    internal void ResetImmersiveSource(bool interrupted = false)
    {
        _immersiveInterrupted = interrupted;
        _immersiveAmazon = null;
        CancelImmersiveArtwork();
        OnPropertyChanged(nameof(ImmersiveSource));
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
        }
        else
        {
            if (previousUri != model.ArtworkUri) CancelImmersiveArtwork();
            if (wasPlaying != model.IsPlaybackPlaying) OnPropertyChanged(nameof(ImmersiveSource));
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
