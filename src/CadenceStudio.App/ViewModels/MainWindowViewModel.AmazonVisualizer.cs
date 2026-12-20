using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using CadenceStudio.App.Mvvm;
using CadenceStudio.App.Services;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Enums;
using CadenceStudio.Infrastructure.Services;

namespace CadenceStudio.App.ViewModels;

/// <summary>
/// Feeds the existing visualizers from genuine Amazon Music audio: the WebView2 browser
/// process tree is analysed while Amazon is the audible playback source.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private IProcessAudioAnalyzer? _amazonAudioAnalyzer;
    private int? _amazonBrowserProcessId;
    private bool _amazonAudible;
    private readonly AmazonCaptureGrace _amazonCaptureGrace = new();
    private readonly Stopwatch _amazonGraceClock = Stopwatch.StartNew();
    private DispatcherTimer? _amazonGraceTimer;
    private TimeSpan _lastAmazonFrameAt;
    private EventHandler<VisualizerFrame>? _amazonFrameHandler;
    private long _amazonCaptureEpoch;

    public RelayCommand ToggleAmazonMusicVisualizationCommand { get; private set; } = null!;

    /// <summary>Opt-in for Amazon Music visualization; the live FFT switch remains authoritative.</summary>
    public bool IsAmazonMusicVisualizationEnabled => Experience.AmazonMusicVisualizationEnabled;

    private void InitializeAmazonVisualizer(IProcessAudioAnalyzer? analyzer)
    {
        ToggleAmazonMusicVisualizationCommand = new RelayCommand(() =>
        {
            Experience.AmazonMusicVisualizationEnabled = !Experience.AmazonMusicVisualizationEnabled;
            _logger.Info(Experience.AmazonMusicVisualizationEnabled
                ? "Amazon Music visualization enabled."
                : "Amazon Music visualization disabled.");
            OnPropertyChanged(nameof(IsAmazonMusicVisualizationEnabled));
            ReevaluateAmazonVisualizer();
        });

        _amazonAudioAnalyzer = analyzer ?? new ProcessAudioAnalyzer(_logger);
        _amazonAudioAnalyzer.StateChanged += OnAmazonAnalyzerStateChanged;
        InitializeAmazonVisualizerDiagnostics();
    }

    /// <summary>Reports Amazon's browser process and whether its audio is currently audible.</summary>
    /// <param name="explicitStop">
    /// The silence is deliberate (Amazon muted or its browser unavailable): stop capture at once instead of
    /// allowing the brief-signal-drop grace period.
    /// </param>
    public void UpdateAmazonAudio(int? browserProcessId, bool audible, bool explicitStop = false)
    {
        var now = _amazonGraceClock.Elapsed;
        var wasAudible = _amazonAudible;
        var processChanged = browserProcessId != _amazonBrowserProcessId;
        _amazonBrowserProcessId = browserProcessId;
        _amazonAudible = audible;

        if (audible != wasAudible)
        {
            _logger.Info($"Amazon Music audio signal: {(audible ? "audible" : "silent")}{(explicitStop ? " (muted or unavailable)" : string.Empty)}.");
        }

        var graceStarted = _amazonCaptureGrace.OnAudibleChanged(
            wasAudible, audible, explicitStop || processChanged || browserProcessId is null, now);
        if (graceStarted && IsAmazonVisualizerRunning)
        {
            _lastAmazonFrameAt = now;
            StartAmazonGraceTimer();
            _logger.Info("Amazon Music audio signal dropped; capture retained for up to 1.5 s.");
        }
        else if (graceStarted)
        {
            _amazonCaptureGrace.Cancel();
        }

        ReevaluateAmazonVisualizer();
        ReevaluateWindowVisualizerAutoOpen();
    }

    private bool IsAmazonVisualizerRunning =>
        _amazonAudioAnalyzer?.State == ProcessAudioAnalyzerState.Running;

    private void ReevaluateAmazonVisualizer()
    {
        if (_disposed || _amazonAudioAnalyzer is not { } analyzer)
        {
            return;
        }

        var target = AmazonVisualizerPolicy.TargetProcess(
            _amazonOwnsMediaKeys,
            _amazonAudible,
            IsVisualizerEnabled,
            Experience.AmazonMusicVisualizationEnabled,
            _amazonBrowserProcessId);

        if (target is { } processId)
        {
            StopAmazonGraceTimer();
            if (!IsAmazonVisualizerRunning || analyzer.TargetProcessId != processId)
            {
                var replacing = _amazonFrameHandler is not null;
                RetireAmazonFrames(analyzer);
                // Retire the producer before installing the replacement subscription.
                if (IsAmazonVisualizerRunning) analyzer.Stop();
                if (replacing && AmazonVisualizerPolicy.AmazonStopClearsSpectrum(_playbackService.Snapshot.State == PlaybackState.Playing))
                    ResetVisualizerBars();
                var epoch = _amazonCaptureEpoch;
                _amazonFrameHandler = (_, frame) => OnAmazonVisualizerFrameReady(epoch, frame);
                analyzer.FrameReady += _amazonFrameHandler;
            }
            analyzer.Start(processId, BuildVisualizerSettings());
        }
        else if (analyzer.State == ProcessAudioAnalyzerState.Running &&
                 _amazonCaptureGrace.IsActive(_amazonGraceClock.Elapsed) &&
                 AmazonVisualizerPolicy.TargetProcess(
                     _amazonOwnsMediaKeys,
                     amazonAudible: true,
                     IsVisualizerEnabled,
                     Experience.AmazonMusicVisualizationEnabled,
                     _amazonBrowserProcessId) is not null)
        {
            // Only the audible signal is missing, within the grace period: keep capturing. Every other reason
            // (source change, visualization off, browser gone) makes the target invalid and stops immediately.
        }
        else if (IsAmazonVisualizerRunning || _amazonFrameHandler is not null)
        {
            StopAmazonGraceTimer();
            RetireAmazonFrames(analyzer);
            analyzer.Stop();
            if (AmazonVisualizerPolicy.AmazonStopClearsSpectrum(_playbackService.Snapshot.State == PlaybackState.Playing))
            {
                // Amazon paused, muted, opted out, its browser stopped or it handed over to a local track that is not
                // playing yet: clear the Amazon bars like a local pause. A playing local track owns the bars instead.
                ResetVisualizerBars();
            }
        }

        OnPropertyChanged(nameof(VisualizerActivityText));
    }

    private void RetireAmazonFrames(IProcessAudioAnalyzer analyzer)
    {
        // A queued dispatcher operation (or an already captured delegate) outlives unsubscribe.
        _amazonCaptureEpoch++;
        if (_amazonFrameHandler is not null) analyzer.FrameReady -= _amazonFrameHandler;
        _amazonFrameHandler = null;
    }

    private void OnAmazonVisualizerFrameReady(long epoch, VisualizerFrame frame)
    {
        var received = _amazonGraceClock.Elapsed;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = dispatcher.BeginInvoke(
            DispatcherPriority.Render,
            new Action(() =>
            {
                if (epoch != _amazonCaptureEpoch || !IsAmazonVisualizerRunning ||
                    AmazonCaptureGrace.FrameIsStale(received, _amazonGraceClock.Elapsed)) return;
                _lastAmazonFrameAt = received;
                ApplyVisualizerFrame(frame, fromAmazon: true);
            }));
    }

    /// <summary>Cadence's own Amazon transport is about to pause audible playback: skip the grace period.</summary>
    public void NoteAmazonExplicitPause()
    {
        if (!_amazonAudible)
        {
            return;
        }

        _amazonCaptureGrace.NoteExplicitPause(_amazonGraceClock.Elapsed);
    }

    private void StartAmazonGraceTimer()
    {
        if (_amazonGraceTimer is null)
        {
            _amazonGraceTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(25) };
            _amazonGraceTimer.Tick += OnAmazonGraceTick;
        }

        _amazonGraceTimer.Start();
    }

    private void StopAmazonGraceTimer()
    {
        _amazonCaptureGrace.Cancel();
        _amazonGraceTimer?.Stop();
    }

    private void OnAmazonGraceTick(object? sender, EventArgs e)
    {
        var now = _amazonGraceClock.Elapsed;
        if (_disposed || !_amazonCaptureGrace.IsActive(now))
        {
            // Grace expired without the signal returning: stop capture (and clear per ownership policy) now.
            _amazonGraceTimer?.Stop();
            if (_amazonCaptureGrace.IsPending)
            {
                _logger.Info("Amazon Music audio signal did not return within 1.5 s; capture stopped.");
            }

            _amazonCaptureGrace.Cancel();
            ReevaluateAmazonVisualizer();
            return;
        }

        if (AmazonCaptureGrace.FrameIsStale(_lastAmazonFrameAt, now) && VisualizerBars.Count > 0)
        {
            // Capture is retained but delivering nothing: feed silence so the bars fall through the normal
            // release instead of holding the last frame.
            ApplyVisualizerFrame(new VisualizerFrame(DateTimeOffset.UtcNow, new float[VisualizerBars.Count]), fromAmazon: true);
        }
    }

    private void OnAmazonAnalyzerStateChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        _ = dispatcher.BeginInvoke(new Action(() =>
        {
            if (_disposed || _amazonAudioAnalyzer is not { } analyzer) return;
            // Read current state on the UI thread; an old failure must not clear a replacement.
            if (_amazonFrameHandler is not null && analyzer.State is ProcessAudioAnalyzerState.Failed or ProcessAudioAnalyzerState.Unsupported)
            {
                StopAmazonGraceTimer();
                RetireAmazonFrames(analyzer);
                if (_amazonOwnsMediaKeys && AmazonVisualizerPolicy.AmazonStopClearsSpectrum(_playbackService.Snapshot.State == PlaybackState.Playing))
                    ResetVisualizerBars();
            }
            OnPropertyChanged(nameof(VisualizerActivityText));
        }));
    }

    private string? AmazonVisualizerUnavailableText =>
        AmazonVisualizerPolicy.DisabledNotice(_amazonOwnsMediaKeys, Experience.AmazonMusicVisualizationEnabled) is { } notice
            ? notice
        : !_amazonOwnsMediaKeys
            ? null
            : _amazonAudioAnalyzer?.State switch
            {
                ProcessAudioAnalyzerState.Unsupported => "Amazon Music spectrum needs Windows 10 build 20348 or later",
                ProcessAudioAnalyzerState.Failed => "Amazon Music spectrum unavailable",
                _ => null
            };

    private void DisposeAmazonVisualizer()
    {
        DisposeAmazonVisualizerDiagnostics();
        if (_amazonGraceTimer is { } graceTimer)
        {
            graceTimer.Stop();
            graceTimer.Tick -= OnAmazonGraceTick;
            _amazonGraceTimer = null;
        }

        if (_amazonAudioAnalyzer is not { } analyzer)
        {
            return;
        }

        RetireAmazonFrames(analyzer);
        analyzer.StateChanged -= OnAmazonAnalyzerStateChanged;
        analyzer.Dispose();
        _amazonAudioAnalyzer = null;
    }
}
