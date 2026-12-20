namespace CadenceStudio.App.Services;

/// <summary>
/// V1.8 B-11B: how much earlier than "audio at the output device" a local spectrum frame must be applied so that the
/// bars become visible when the sound is heard. Every term is either a property of Cadence's own processing or is
/// measured at run time on the running machine; nothing is specific to one audio device or display.
/// <list type="bullet">
/// <item>Analysis: a frame completes one analysis hop after the audio it first shows (measured frame interval).</item>
/// <item>Motion: bars rise toward a new target over time; the time to cover <see cref="VisibleRiseFraction"/> of a
/// step follows from <see cref="VisualizerBarMotion"/>.</item>
/// <item>Pacing: the frame-rate limit renders at most once per paced interval (1 / limit, or the display tick if
/// slower).</item>
/// <item>Display: WPF renders on the next composition tick and the desktop compositor presents one to two ticks
/// later; <see cref="DisplayPipelineTicks"/> composition ticks (measured interval) cover that pipeline.</item>
/// </list>
/// The output device clock itself needs no correction: on this path it was measured to agree with the endpoint
/// loopback within a few milliseconds. Acoustic latency after the device is not knowable in software and is not
/// assumed. The result never exceeds <see cref="MaximumLeadSeconds"/>, so bars cannot run far ahead of the sound.
/// </summary>
internal static class VisualizerPresentationLead
{
    public const double VisibleRiseFraction = 0.25;
    public const double DisplayPipelineTicks = 3;
    public const double MaximumLeadSeconds = 0.1;

    public const double DefaultFrameSeconds = 1024.0 / 48000.0;
    public const double DefaultCompositionSeconds = 1.0 / 60.0;

    /// <summary>Seconds for a rising bar to cover <paramref name="fraction"/> of a step toward its target.</summary>
    public static double RiseSeconds(double fraction) =>
        VisualizerBarMotion.ReferenceFrameSeconds * Math.Log(1d - Math.Clamp(fraction, 0d, 0.99d)) / Math.Log(1d - VisualizerBarMotion.Attack);

    /// <param name="analysisFrameSeconds">Measured interval between local spectrum frames.</param>
    /// <param name="frameRateLimit">Selected visualizer frame-rate limit (30, 60 or 120).</param>
    /// <param name="compositionSeconds">Measured interval between display composition ticks.</param>
    public static double Seconds(double analysisFrameSeconds, int frameRateLimit, double compositionSeconds)
    {
        var frame = Sane(analysisFrameSeconds, 0.005, 0.05, DefaultFrameSeconds);
        var tick = Sane(compositionSeconds, 0.002, 0.05, DefaultCompositionSeconds);
        var paced = Math.Max(1d / VisualizerFramePacer.NormalizeLimit(frameRateLimit), tick);
        var lead = frame + RiseSeconds(VisibleRiseFraction) + paced + (DisplayPipelineTicks * tick);
        return Math.Clamp(lead, 0d, MaximumLeadSeconds);
    }

    /// <summary>Exponential moving average of a measured interval, ignoring implausible samples.</summary>
    public static double Track(double current, double sample, double minimum, double maximum)
    {
        if (!double.IsFinite(sample) || sample < minimum || sample > maximum)
            return current;
        return current + (0.1 * (sample - current));
    }

    private static double Sane(double value, double minimum, double maximum, double fallback) =>
        double.IsFinite(value) && value >= minimum && value <= maximum ? value : fallback;
}
