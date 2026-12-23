using System;
using System.Threading;
using System.Threading.Tasks;
using CadenceStudio.App.Models;
using CadenceStudio.App.Services;
using CadenceStudio.App.ViewModels;

namespace CadenceStudio.App;

public partial class MainWindow
{
    private AmazonNowPlayingPopupViewModel? _amazonPopupModel;
    private CancellationTokenSource? _amazonPopupArtwork;
    private string? _amazonArtworkRequested;

    private void OnAmazonNowPlayingObserved(
        AmazonNowPlayingSnapshot? snapshot,
        bool trackChanged)
    {

        // Observation feeds MainWindow (Now Playing, Insights, Dock) and WindowVisualizerWindow
        // independently of popup preferences, focus suppression, or detached visualizer state.
        if (!_amazonPauseCoordinationClosed)
            _viewModel.ObserveImmersiveAmazon(snapshot, AmazonMusicWorkspace.TryAmazonTransportAsync,
                () => AmazonMusicWorkspace.CanExecuteAmazonTransport);

        if (_amazonPauseCoordinationClosed ||
            !_viewModel.AmazonOwnsMediaKeys ||
            snapshot is null ||
            snapshot.IsMuted ||
            !_viewModel.AmazonSongChangePopupEnabled)
        {
            CloseAmazonNotification();
            return;
        }

        if (_amazonPopupModel is { } current)
        {
            if (current.Update(snapshot))
            {
                current.RefreshTransportCommands();
                RequestAmazonPopupArtwork(current);
                return;
            }

            CloseAmazonNotification();
        }

        if (!trackChanged || !snapshot.IsPlaying)
            return;

        if (_viewModel.SuppressPopupWhileCadenceFocused &&
            IsActive)
            return;

        _nowPlayingPopup?.Close();

        AmazonNowPlayingPopupViewModel? popupModel = null;

        bool Authorized() =>
            !_amazonPauseCoordinationClosed &&
            _viewModel.AmazonOwnsMediaKeys &&
            _viewModel.AmazonSongChangePopupEnabled &&
            popupModel is not null &&
            ReferenceEquals(_amazonPopupModel, popupModel) &&
            _nowPlayingPopup is { IsAcceptingCommands: true };

        var model = new AmazonNowPlayingPopupViewModel(
            snapshot,
            action => popupModel is { } active
                ? AmazonMusicWorkspace.TryAmazonTransportAsync(
                    action, active.Snapshot, Authorized)
                : Task.FromResult(false),
            Authorized,
            () => AmazonMusicWorkspace.CanExecuteAmazonTransport);

        popupModel = model;

        var window = new NowPlayingPopupWindow(
            model, _viewModel, this);

        _amazonPopupModel = model;
        _nowPlayingPopup = window;

        window.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_nowPlayingPopup, window))
                return;

            _nowPlayingPopup = null;
            _amazonPopupModel = null;
            CancelAmazonPopupArtwork();
        };

        try
        {
            window.Show();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon notification: {ex.GetType().Name}");


            CloseAmazonNotification();
            return;
        }

        model.RefreshTransportCommands();
        RequestAmazonPopupArtwork(model);
    }

    private void RequestAmazonPopupArtwork(
        AmazonNowPlayingPopupViewModel model)
    {
        var uri = model.ArtworkUri;

        if (uri is null)
        {
            CancelAmazonPopupArtwork();
            return;
        }

        // Loading, loaded, or out of attempts for this URI.
        if (string.Equals(
                _amazonArtworkRequested,
                uri.AbsoluteUri,
                StringComparison.Ordinal))
            return;

        // A failed URI is retried only from later observation updates of this
        // same popup, within its bounded attempt budget and back-off.
        if (!model.CanStartArtworkAttempt(DateTime.UtcNow))
            return;

        CancelAmazonPopupArtwork();

        _amazonArtworkRequested = uri.AbsoluteUri;
        model.RecordArtworkAttempt();

        var cancellation = new CancellationTokenSource();
        _amazonPopupArtwork = cancellation;

        _ = LoadAmazonPopupArtworkAsync(
            model, uri, cancellation);
    }

    private async Task LoadAmazonPopupArtworkAsync(
        AmazonNowPlayingPopupViewModel model,
        Uri uri,
        CancellationTokenSource cancellation)
    {
        try
        {
            var token = cancellation.Token;

            var artwork = await AmazonArtworkLoader.LoadAsync(
                uri, token);

            if (token.IsCancellationRequested ||
                !ReferenceEquals(
                    _amazonPopupArtwork, cancellation) ||
                !ReferenceEquals(_amazonPopupModel, model) ||
                model.ArtworkUri != uri)
                return;

            if (artwork is null)
            {
                ReleaseFailedAmazonArtworkRequest(model, uri, cancellation);
                return;
            }

            model.SetArtwork(artwork);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon popup artwork: {ex.GetType().Name}");

            if (!cancellation.IsCancellationRequested)
                ReleaseFailedAmazonArtworkRequest(model, uri, cancellation);
        }
        finally
        {
            if (ReferenceEquals(
                    _amazonPopupArtwork, cancellation))
                _amazonPopupArtwork = null;

            cancellation.Dispose();
        }
    }

    // Permits a later retry only while this exact request is still the
    // current one for the current popup. Otherwise the URI stays marked and
    // no further request is made for it.
    private void ReleaseFailedAmazonArtworkRequest(
        AmazonNowPlayingPopupViewModel model,
        Uri uri,
        CancellationTokenSource cancellation)
    {
        if (!ReferenceEquals(_amazonPopupArtwork, cancellation) ||
            !ReferenceEquals(_amazonPopupModel, model) ||
            model.ArtworkUri != uri ||
            !string.Equals(_amazonArtworkRequested, uri.AbsoluteUri, StringComparison.Ordinal))
            return;

        if (model.ScheduleArtworkRetry(DateTime.UtcNow))
            _amazonArtworkRequested = null;
    }

    private void CancelAmazonPopupArtwork()
    {
        var cancellation = _amazonPopupArtwork;

        _amazonPopupArtwork = null;
        _amazonArtworkRequested = null;

        cancellation?.Cancel();
    }

    private void ApplyNotificationPreferences()
    {
        if (_amazonPopupModel is not null)
        {
            if (!_viewModel.AmazonSongChangePopupEnabled)
            {
                CloseAmazonNotification();
            }

            return;
        }

        if (!_viewModel.LocalSongChangePopupEnabled)
        {
            var window = _nowPlayingPopup;
            _nowPlayingPopup = null;
            window?.Close();
        }
    }

    private void CloseAmazonNotification()
    {
        if (_amazonPopupModel is null)
            return;

        CancelAmazonPopupArtwork();

        _amazonPopupModel = null;

        var window = _nowPlayingPopup;
        _nowPlayingPopup = null;

        window?.Close();
    }
}
