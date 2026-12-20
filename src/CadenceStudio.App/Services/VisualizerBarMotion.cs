namespace CadenceStudio.App.Services;

/// <summary>
/// Time-based bar motion between spectrum frames. Spectrum frames only set targets; every rendered
/// frame moves each bar toward its target by an amount proportional to the elapsed time, so motion
/// speed does not depend on the frame-rate limit and higher limits only add intermediate frames.
/// Rising keeps the v1.7 attack (0.72 per reference frame). Falling is a constant rate (V1.8, B-11B):
/// the display is already logarithmic, so a constant fall is a constant dB/s release like a meter,
/// and bars reach a quiet target or exact zero promptly instead of trailing an exponential tail.
/// The Decay setting keeps its meaning (higher = slower): the default 0.82 falls full scale in 0.15 s.
/// </summary>
internal static class VisualizerBarMotion
{
    /// <summary>Measured spectrum-to-UI delivery interval (about 23.4 frames per second).</summary>
    public const double ReferenceFrameSeconds = 1.0 / 23.4;

    public const double Attack = 0.72;

    /// <summary>Longest step applied after a stall, so bars never jump after the UI thread pauses.</summary>
    public const double MaxStepSeconds = 0.1;

    private const double SilenceFloor = 0.001;

    /// <summary>Below this distance a bar snaps to its target, so motion settles and rendering can stop.</summary>
    private const double SettleDistance = 0.0001;

    public static double Step(double level, double target, double elapsedSeconds, double decayPerReferenceFrame)
    {
        var frames = Math.Clamp(elapsedSeconds, 0d, MaxStepSeconds) / ReferenceFrameSeconds;
        target = Math.Clamp(target, 0d, 1d);
        double next;

        if (target >= level)
        {
            next = level + ((target - level) * (1d - Math.Pow(1d - Attack, frames)));
        }
        else
        {
            next = Math.Max(target, level - (Math.Clamp(elapsedSeconds, 0d, MaxStepSeconds) / FullScaleFallSeconds(decayPerReferenceFrame)));
        }

        if (target <= 0d && next < SilenceFloor)
            next = 0d;

        if (Math.Abs(target - next) < SettleDistance)
            next = target;

        return Math.Clamp(next, 0d, 1d);
    }

    /// <summary>Seconds to fall from full scale to zero: 0.15 s at the default Decay 0.82, longer for higher Decay.</summary>
    public static double FullScaleFallSeconds(double decayPerReferenceFrame)
    {
        var decay = Math.Clamp(double.IsFinite(decayPerReferenceFrame) ? decayPerReferenceFrame : 0.82, 0.5, 0.97);
        return DefaultFullScaleFallSeconds * Math.Log(0.82) / Math.Log(decay);
    }

    public const double DefaultFullScaleFallSeconds = 0.15;

    /// <summary>True when every bar has reached its target: nothing is left to animate.</summary>
    public static bool IsSettled(IReadOnlyList<double> levels, IReadOnlyList<float> targets)
    {
        if (levels.Count != targets.Count)
            return false;

        for (var index = 0; index < levels.Count; index++)
        {
            if (levels[index] != Math.Clamp((double)targets[index], 0d, 1d))
                return false;
        }

        return true;
    }
}
