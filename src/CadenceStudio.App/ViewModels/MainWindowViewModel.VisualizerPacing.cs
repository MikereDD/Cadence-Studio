using System.Diagnostics;
using System.Windows.Media;
using CadenceStudio.Core.Contracts;
using CadenceStudio.App.Services;

namespace CadenceStudio.App.ViewModels;

/// <summary>
/// Frame-rate-limited bar rendering. Spectrum frames (local playback or Amazon analysis, at their own
/// rate) only set per-bar targets. A handler on the display's composition tick, paced to the selected
/// 30/60/120 FPS limit, moves the bars toward their targets with time-based motion. It is attached only
/// while something is moving and detaches once every bar has settled, so idle and paused visualizers
/// cost nothing.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private float[] _barTargets = [];
    private VisualizerFramePacer? _framePacer;
    private bool _visualizerRenderingHooked;
    private TimeSpan _lastCompositionTime = TimeSpan.MinValue;
    private TimeSpan? _lastBarRenderTime;

    // Local frames whose audio has not reached the output device yet, oldest first (UI thread only).
    private readonly Queue<VisualizerFrame> _deferredLocalFrames = new();

    // Measured intervals for the presentation lead (see VisualizerPresentationLead).
    private double _localFrameSeconds = VisualizerPresentationLead.DefaultFrameSeconds;
    private double _compositionSeconds = VisualizerPresentationLead.DefaultCompositionSeconds;
    private long _lastLocalPresentAt;

    /// <summary>
    /// Local playback is analysed before its audio enters the output buffer, so a frame is applied when its
    /// audio reaches the device, brought forward by the measured analysis, motion, pacing and display delays,
    /// so the bars become visible when the sound is heard (V1.8 B-11B).
    /// </summary>
    private void PresentLocalVisualizerFrame(VisualizerFrame frame)
    {
        if (frame.PresentAtTimestamp != 0)
        {
            if (_lastLocalPresentAt != 0)
            {
                _localFrameSeconds = VisualizerPresentationLead.Track(
                    _localFrameSeconds, (frame.PresentAtTimestamp - _lastLocalPresentAt) / (double)Stopwatch.Frequency, 0.005, 0.05);
            }

            _lastLocalPresentAt = frame.PresentAtTimestamp;
        }

        if (_deferredLocalFrames.Count == 0 && DueTimestamp(frame) <= Stopwatch.GetTimestamp())
        {
            ApplyVisualizerFrame(frame);
            return;
        }

        _deferredLocalFrames.Enqueue(frame);
        HookVisualizerRendering();
    }

    private void ApplyDueLocalFrames()
    {
        if (_deferredLocalFrames.Count == 0)
        {
            return;
        }

        var now = Stopwatch.GetTimestamp();
        while (_deferredLocalFrames.TryPeek(out var frame) && DueTimestamp(frame) <= now)
        {
            _deferredLocalFrames.Dequeue();
            ApplyVisualizerFrame(frame);
        }
    }

    /// <summary>The Stopwatch time at which a local frame is applied (0 = immediately).</summary>
    private long DueTimestamp(VisualizerFrame frame)
    {
        if (frame.PresentAtTimestamp == 0)
        {
            return 0;
        }

        var lead = VisualizerPresentationLead.Seconds(_localFrameSeconds, FramePacer.FrameRateLimit, _compositionSeconds);
        return frame.PresentAtTimestamp - (long)(lead * Stopwatch.Frequency);
    }

    /// <summary>The selected visualizer frame-rate limit (30, 60 or 120 FPS).</summary>
    public int VisualizerFrameRateLimit => Experience.FrameRateLimit;

    private VisualizerFramePacer FramePacer => _framePacer ??= new VisualizerFramePacer(Experience.FrameRateLimit);

    private void ApplyVisualizerFrameRateLimit(int frameRateLimit)
    {
        FramePacer.SetLimit(frameRateLimit);
        OnPropertyChanged(nameof(VisualizerFrameRateLimit));
    }

    private void SetVisualizerTargets(IReadOnlyList<float> bands)
    {
        if (_barTargets.Length != VisualizerBars.Count)
        {
            _barTargets = new float[VisualizerBars.Count];
        }

        var count = Math.Min(bands.Count, _barTargets.Length);
        for (var index = 0; index < count; index++)
        {
            _barTargets[index] = Math.Clamp(bands[index], 0f, 1f);
        }

        HookVisualizerRendering();
    }

    private void HookVisualizerRendering()
    {
        if (_visualizerRenderingHooked || _disposed)
        {
            return;
        }

        _visualizerRenderingHooked = true;
        _lastBarRenderTime = null;
        CompositionTarget.Rendering += OnVisualizerRendering;
    }

    private void UnhookVisualizerRendering()
    {
        if (!_visualizerRenderingHooked)
        {
            return;
        }

        _visualizerRenderingHooked = false;
        CompositionTarget.Rendering -= OnVisualizerRendering;
    }

    private void OnVisualizerRendering(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            UnhookVisualizerRendering();
            return;
        }

        if (e is not RenderingEventArgs rendering)
        {
            return;
        }

        ApplyDueLocalFrames();

        // WPF can raise Rendering more than once for the same composition frame.
        var time = rendering.RenderingTime;
        if (time != _lastCompositionTime && _lastCompositionTime != TimeSpan.MinValue)
        {
            _compositionSeconds = VisualizerPresentationLead.Track(_compositionSeconds, (time - _lastCompositionTime).TotalSeconds, 0.002, 0.05);
        }
        if (time == _lastCompositionTime || !FramePacer.ShouldRender(time))
        {
            _lastCompositionTime = time;
            return;
        }

        _lastCompositionTime = time;
        var elapsed = _lastBarRenderTime is { } last
            ? (time - last).TotalSeconds
            : 1d / FramePacer.FrameRateLimit;
        _lastBarRenderTime = time;

        var compactRange = Math.Max(0, _compactVisualizerMaxBarHeight - 6);
        var count = Math.Min(VisualizerBars.Count, _barTargets.Length);
        var settled = count == VisualizerBars.Count;

        for (var index = 0; index < count; index++)
        {
            var bar = VisualizerBars[index];
            var target = (double)_barTargets[index];
            var level = VisualizerBarMotion.Step(bar.Level, target, elapsed, VisualizerDecay);

            if (level != bar.Level)
            {
                bar.Level = level;
                bar.Height = 6 + (level * compactRange);
                bar.ExpandedHeight = VisualizerBarGeometry.ExpandedHeight(level, _expandedVisualizerMaxBarHeight);
            }

            if (level != target)
            {
                settled = false;
            }
        }

        RecordVisualizerFramePaced();

        if (settled && _deferredLocalFrames.Count == 0)
        {
            UnhookVisualizerRendering();
        }
    }
}
