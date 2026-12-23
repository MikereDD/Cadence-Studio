using System;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using CadenceStudio.App.Models;
using CadenceStudio.App.Services;

namespace CadenceStudio.App.Views;

public partial class AmazonMusicView
{
    private DispatcherTimer? _nowPlayingTimer;
    private bool _nowPlayingBusy;
    private bool _amazonTransportBusy;

    internal bool CanExecuteAmazonTransport =>
        !_disposed &&
        !_browserFailed &&
        _initialized &&
        !_nowPlayingNavigating &&
        !_amazonTransportBusy &&
        _nowPlayingCore is not null;
    private bool _nowPlayingNavigating;
    private long _nowPlayingEpoch;
    private ulong? _nowPlayingNavigationId;
    private bool _nowPlayingOwnership;

    internal void SetNowPlayingOwnership(bool ownsPlayback)
    {
        if (_nowPlayingOwnership == ownsPlayback)
            return;

        _nowPlayingOwnership = ownsPlayback;
        ++_nowPlayingEpoch;
        _trackChangeDetector.Interrupt();

        if (!ownsPlayback)
            NowPlayingObserved?.Invoke(null, false);
    }

    private readonly AmazonTrackChangeDetector
        _trackChangeDetector = new();

    private CoreWebView2? _nowPlayingCore;

    internal event Action<AmazonNowPlayingSnapshot?, bool>?
        NowPlayingObserved;

    internal void RequestImmediateNowPlayingObservation()
    {
        if (_disposed || _browserFailed || !_initialized || _nowPlayingNavigating)
            return;

        _ = ObserveNowPlayingAsync();
    }

    private void StartNowPlayingObservation()
    {
        if (_disposed || _browserFailed ||
            _nowPlayingTimer is not null)
            return;

        _nowPlayingCore = Browser.CoreWebView2;

        if (_nowPlayingCore is null)
            return;

        _nowPlayingCore.NavigationCompleted +=
            OnNowPlayingNavigationCompleted;

        _nowPlayingTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };

        _nowPlayingTimer.Tick += OnNowPlayingTick;
        _nowPlayingTimer.Start();
    }

    private void OnNowPlayingNavigationCompleted(
        object? sender,
        CoreWebView2NavigationCompletedEventArgs args)
    {
        if (_disposed || _browserFailed ||
            !ReferenceEquals(sender, _nowPlayingCore) ||
            _nowPlayingNavigationId != args.NavigationId)
            return;

        ++_nowPlayingEpoch;
        _nowPlayingNavigationId = null;
        _nowPlayingNavigating = !args.IsSuccess;
        ShowNavigationResult(args.IsSuccess);
        _trackChangeDetector.Interrupt();
    }

    private async void OnNowPlayingTick(
        object? sender, EventArgs args)
    {
        await ObserveNowPlayingAsync();
    }

    private async Task ObserveNowPlayingAsync()
    {
        if (_disposed || _browserFailed ||
            !_initialized || _nowPlayingBusy ||
            _nowPlayingNavigating)
            return;

        _nowPlayingBusy = true;

        var epoch = _nowPlayingEpoch;

        try
        {
            var core = _nowPlayingCore;

            if (core is null ||
                !AmazonBrowserPolicy.IsAllowedPlaybackOrigin(
                    core.Source))
            {
                PublishNowPlaying(null);
                return;
            }

            var result = await core.ExecuteScriptAsync(
                AmazonNowPlayingProvider.ObservationScript);


            if (_disposed || _browserFailed ||
                epoch != _nowPlayingEpoch ||
                _nowPlayingNavigating ||
                !ReferenceEquals(core, _nowPlayingCore) ||
                !AmazonBrowserPolicy.IsAllowedPlaybackOrigin(
                    core.Source))
                return;

            var snapshot =
                AmazonNowPlayingProvider.Parse(result);

            if (snapshot is not null && core.IsMuted)
                snapshot = snapshot with { IsMuted = true };

            PublishNowPlaying(snapshot);
        }
        catch (Exception ex)
        {
            if (!_disposed && !_browserFailed &&
                epoch == _nowPlayingEpoch)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"Amazon observation: {ex.GetType().Name}");

                PublishNowPlaying(null);
            }
        }
        finally
        {
            _nowPlayingBusy = false;
        }
    }

    internal async Task<bool> TryAmazonTransportAsync(
        AmazonTransportAction action,
        AmazonNowPlayingSnapshot expected,
        Func<bool> authorized)
    {
        if (!CanExecuteAmazonTransport ||
            !_nowPlayingOwnership ||
            !authorized())
            return false;

        var core = _nowPlayingCore;
        var epoch = _nowPlayingEpoch;

        if (core is null)
            return false;

        _amazonTransportBusy = true;

        try
        {
            if (!authorized() ||
                !_nowPlayingOwnership ||
                core.IsMuted ||
                epoch != _nowPlayingEpoch ||
                !AmazonBrowserPolicy.IsAllowedPlaybackOrigin(core.Source))
                return false;

            if (action == AmazonTransportAction.TogglePlayback && _wasAudible)
                ExplicitPauseRequested?.Invoke(this, EventArgs.Empty);

            var result = await core.ExecuteScriptAsync(
                AmazonTransportBridge.CreateScript(action, expected));

            var accepted = string.Equals(
                result, "true", StringComparison.Ordinal);

            var current =
                !_disposed &&
                !_browserFailed &&
                epoch == _nowPlayingEpoch &&
                ReferenceEquals(core, _nowPlayingCore) &&
                authorized() &&
                AmazonBrowserPolicy.IsAllowedPlaybackOrigin(core.Source);


            return accepted && current;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon transport: {action}, {ex.GetType().Name}");

            return false;
        }
        finally
        {
            _amazonTransportBusy = false;
        }
    }

    private void PublishNowPlaying(
        AmazonNowPlayingSnapshot? snapshot)
    {
        if (!_nowPlayingOwnership)
        {
            _trackChangeDetector.Interrupt();
            NowPlayingObserved?.Invoke(null, false);
            return;
        }

        var changed =
            _trackChangeDetector.Observe(snapshot);

        NowPlayingObserved?.Invoke(snapshot, changed);
    }

    private void InvalidateNowPlayingObservation(
        ulong? navigationId = null)
    {
        ++_nowPlayingEpoch;
        _nowPlayingNavigationId = navigationId;
        _nowPlayingNavigating = true;
        _trackChangeDetector.Interrupt();

        NowPlayingObserved?.Invoke(null, false);
    }

    private void StopNowPlayingObservation()
    {
        ++_nowPlayingEpoch;
        _nowPlayingNavigationId = null;
        _nowPlayingNavigating = true;
        _nowPlayingOwnership = false;

        if (_nowPlayingTimer is not null)
        {
            _nowPlayingTimer.Stop();
            _nowPlayingTimer.Tick -= OnNowPlayingTick;
            _nowPlayingTimer = null;
        }

        try
        {
            if (_nowPlayingCore is not null)
                _nowPlayingCore.NavigationCompleted -=
                    OnNowPlayingNavigationCompleted;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"Amazon observer detach: {ex.GetType().Name}");
        }

        _nowPlayingCore = null;
        _trackChangeDetector.Reset();

        NowPlayingObserved?.Invoke(null, false);
    }
}
