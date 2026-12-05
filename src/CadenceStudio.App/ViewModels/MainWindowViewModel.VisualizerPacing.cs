using System.Windows.Media;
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

        // WPF can raise Rendering more than once for the same composition frame.
        var time = rendering.RenderingTime;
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
        var expandedRange = Math.Max(0, _expandedVisualizerMaxBarHeight - 8);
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
                bar.ExpandedHeight = 8 + (level * expandedRange);
            }

            if (level != target)
            {
                settled = false;
            }
        }

        RecordVisualizerFramePaced();

        if (settled)
        {
            UnhookVisualizerRendering();
        }
    }
}
