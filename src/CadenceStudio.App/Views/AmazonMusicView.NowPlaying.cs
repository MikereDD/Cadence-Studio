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
        _nowPlayingCore is { IsMuted: false };
    private bool _nowPlayingNavigating;
    private long _nowPlayingEpoch;
    private ulong? _nowPlayingNavigationId;
    private bool _nowPlayingOwnership;

    internal event Action<string>? TransportDiagnostic;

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
        if (!CanExecuteAmazonTransport)
        {
            ReportTransportDiagnostic(action, "preflight:unavailable");
            return false;
        }

        if (!_nowPlayingOwnership)
        {
            ReportTransportDiagnostic(action, "preflight:no-ownership");
            return false;
        }

        if (!authorized())
        {
            ReportTransportDiagnostic(action, "preflight:not-authorized");
            return false;
        }

        var core = _nowPlayingCore;
        var epoch = _nowPlayingEpoch;

        if (core is null)
        {
            ReportTransportDiagnostic(action, "preflight:no-core");
            return false;
        }

        _amazonTransportBusy = true;

        try
        {
            if (!authorized() || !_nowPlayingOwnership || epoch != _nowPlayingEpoch)
            {
                ReportTransportDiagnostic(action, "preflight:stale-state");
                return false;
            }

            if (core.IsMuted)
            {
                ReportTransportDiagnostic(action, "preflight:browser-muted");
                return false;
            }

            if (!AmazonBrowserPolicy.IsAllowedPlaybackOrigin(core.Source))
            {
                ReportTransportDiagnostic(action, "preflight:origin-denied");
                return false;
            }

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

            if (accepted && current)
            {
                if (action == AmazonTransportAction.TogglePlayback && (expected.IsPlaying || _wasAudible))
                    ExplicitPauseRequested?.Invoke(this, EventArgs.Empty);

                SchedulePostTransportObservation(epoch);
                return true;
            }

            if (!accepted)
                await ReportTransportRejectionReasonAsync(core, action, expected);
            else
                ReportTransportDiagnostic(action, "postflight:superseded");

            return false;
        }
        catch (Exception ex)
        {
            ReportTransportDiagnostic(action, $"exception:{ex.GetType().Name}");
            System.Diagnostics.Debug.WriteLine(
                $"Amazon transport: {action}, {ex.GetType().Name}");

            return false;
        }
        finally
        {
            _amazonTransportBusy = false;
        }
    }

    private void ReportTransportDiagnostic(AmazonTransportAction action, string reason)
    {
        var message = $"Amazon transport rejected ({action}): {reason}.";
        System.Diagnostics.Debug.WriteLine(message);
        TransportDiagnostic?.Invoke(message);
    }

    private async Task ReportTransportRejectionReasonAsync(
        CoreWebView2 core,
        AmazonTransportAction action,
        AmazonNowPlayingSnapshot expected)
    {
        try
        {
            var selector = action switch
            {
                AmazonTransportAction.Previous => "IconButton,MiniPlayer_PreviousButton",
                AmazonTransportAction.Next => "IconButton,MiniPlayer_NextButton",
                AmazonTransportAction.TogglePlayback => expected.IsPlaying
                    ? "IconButton,MiniPlayer_Pause"
                    : "IconButton,MiniPlayer_Play",
                _ => string.Empty
            };
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                title = expected.Title,
                artist = expected.Artist,
                album = expected.Album,
                playing = expected.IsPlaying,
                selector
            });
            // Read-only, non-PII diagnostic: reports only structural failure reason codes.
            var script = """
                (() => {
                    if (window.location.origin !== 'https://music.amazon.com') return 'js:origin';
                    const expected = __PAYLOAD__;
                    const meta = navigator.mediaSession?.metadata;
                    if (!meta) return 'js:no-metadata';
                    const clean = v => typeof v === 'string' ? v.slice(0, 512).trim() : '';
                    if (clean(meta.title) !== expected.title || clean(meta.artist) !== expected.artist || clean(meta.album) !== expected.album)
                        return 'js:metadata-mismatch';
                    const media = Array.from(document.querySelectorAll('audio, video')).filter(e =>
                        e.readyState >= 2 && !e.ended && Number.isFinite(e.duration) && e.duration > 0 && Number.isFinite(e.currentTime));
                    const unmuted = media.filter(e => !e.muted);
                    const unmutedPlaying = unmuted.filter(e => !e.paused);
                    const playing = media.filter(e => !e.paused);
                    const current = unmutedPlaying.length === 1
                        ? unmutedPlaying[0]
                        : unmutedPlaying.length > 1
                            ? null
                            : unmuted.length === 1
                                ? unmuted[0]
                                : unmuted.length > 1
                                    ? null
                                    : playing.length === 1
                                        ? playing[0]
                                        : (playing.length === 0 && media.length === 1 ? media[0] : null);
                    if (!current) return 'js:media-count=' + media.length + ',unmuted=' + unmuted.length + ',playing=' + playing.length + ',unmutedPlaying=' + unmutedPlaying.length;
                    if (current.muted) return 'js:media-muted';
                    if ((!current.paused) !== expected.playing) return 'js:playing-mismatch(actual=' + (!current.paused) + ',expected=' + expected.playing + ')';
                    const raw = Array.from(document.querySelectorAll('button[data-testid="' + expected.selector + '"]'));
                    const visible = raw.filter(e => e instanceof HTMLButtonElement && e.isConnected && e.getClientRects().length > 0);
                    if (visible.length !== 1) return 'js:selector-raw=' + raw.length + ',visible=' + visible.length + ',vis=' + document.visibilityState;
                    const btn = visible[0];
                    if (btn.disabled || btn.getAttribute('aria-disabled') === 'true') return 'js:button-disabled';
                    return 'js:unknown';
                })()
                """.Replace("__PAYLOAD__", payload, StringComparison.Ordinal);

            var rawReason = await core.ExecuteScriptAsync(script);
            var reason = string.IsNullOrWhiteSpace(rawReason) ? "js:empty" : rawReason.Trim('"');
            ReportTransportDiagnostic(action, reason);
        }
        catch (Exception ex)
        {
            ReportTransportDiagnostic(action, $"js-diag-exception:{ex.GetType().Name}");
        }
    }

    private void SchedulePostTransportObservation(long epoch)
    {
        RequestImmediateNowPlayingObservation();
        _ = Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(220);
            if (!_disposed && !_browserFailed && epoch == _nowPlayingEpoch)
                RequestImmediateNowPlayingObservation();
        });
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
