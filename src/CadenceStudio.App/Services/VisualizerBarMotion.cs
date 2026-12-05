namespace CadenceStudio.App.Services;

/// <summary>
/// Time-based bar motion between spectrum frames. Spectrum frames only set targets; every rendered
/// frame moves each bar toward its target by an amount proportional to the elapsed time, so motion
/// speed does not depend on the frame-rate limit and higher limits only add intermediate frames.
/// At one reference frame the step equals the v1.7 per-spectrum-frame behaviour (attack 0.72,
/// multiplicative decay), which applied once per delivered spectrum frame.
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
            next = Math.Max(target, level * Math.Pow(Math.Clamp(decayPerReferenceFrame, 0d, 1d), frames));
        }

        if (target <= 0d && next < SilenceFloor)
            next = 0d;

        if (Math.Abs(target - next) < SettleDistance)
            next = target;

        return Math.Clamp(next, 0d, 1d);
    }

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
