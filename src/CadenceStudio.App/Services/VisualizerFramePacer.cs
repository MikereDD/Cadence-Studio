namespace CadenceStudio.App.Services;

/// <summary>
/// Paces visualizer rendering to the selected frame-rate limit (30, 60 or 120 FPS). Called once per
/// display composition tick (vsync-aligned, so there is no busy-waiting); it returns true on the ticks
/// that should produce a visual frame. The effective rate is the lower of the limit and the display
/// refresh rate. Spectrum analysis runs independently and is not paced here.
/// </summary>
internal sealed class VisualizerFramePacer
{
    private TimeSpan _interval;
    private TimeSpan _slack;
    private TimeSpan? _next;

    public VisualizerFramePacer(int frameRateLimit) => SetLimit(frameRateLimit);

    public int FrameRateLimit { get; private set; }

    public static int NormalizeLimit(int frameRateLimit) =>
        frameRateLimit is 30 or 60 or 120 ? frameRateLimit : 60;

    /// <summary>Applies a new limit immediately; the next tick renders and starts the new cadence.</summary>
    public void SetLimit(int frameRateLimit)
    {
        FrameRateLimit = NormalizeLimit(frameRateLimit);
        _interval = TimeSpan.FromSeconds(1.0 / FrameRateLimit);
        // A quarter interval absorbs vsync jitter, so e.g. 30 FPS on a 60 Hz display renders
        // every second tick instead of drifting to every third.
        _slack = _interval / 4;
        _next = null;
    }

    /// <param name="compositionTime">The tick's rendering time (monotonic).</param>
    public bool ShouldRender(TimeSpan compositionTime)
    {
        if (_next is not { } next || compositionTime - next > _interval)
        {
            // First tick, or the UI thread stalled / the display is slower than the limit:
            // resynchronise instead of rendering a burst of owed frames.
            _next = compositionTime + _interval;
            return true;
        }

        if (compositionTime < next - _slack)
            return false;

        _next = next + _interval;
        return true;
    }
}
