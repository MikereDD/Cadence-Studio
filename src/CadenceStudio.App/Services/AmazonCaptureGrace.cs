using System;

namespace CadenceStudio.App.Services;

/// <summary>
/// V1.8 B-11B: keeps Amazon Music process capture alive across a brief drop of the browser's
/// "document playing audio" signal (observed during track start-up), instead of stopping and
/// restarting capture on every flicker.
/// <para>
/// Only an unexplained audible→silent transition starts the grace period. An explicit mute, an
/// unavailable browser, or a pause requested through Cadence's own Amazon transport stops at once.
/// Visualization disablement, source changes and browser closure never reach the grace period:
/// they make the capture target itself invalid (see <see cref="AmazonVisualizerPolicy.TargetProcess"/>).
/// </para>
/// <para>
/// During the grace period capture continues, so genuinely silent audio decays the bars through
/// the normal release. If capture delivers no frames at all, <see cref="FrameIsStale"/> tells the
/// caller to feed silence, so the last frame is never held on screen.
/// </para>
/// Times are monotonic offsets supplied by the caller (testable without a clock).
/// </summary>
internal sealed class AmazonCaptureGrace
{
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(1.5);

    /// <summary>Longest gap between Amazon frames before the bars are fed silence (frames normally arrive every ~21 ms).</summary>
    public static readonly TimeSpan StaleFrameLimit = TimeSpan.FromMilliseconds(100);

    /// <summary>How long a Cadence-issued pause marks the next audible→silent transition as explicit.</summary>
    public static readonly TimeSpan ExplicitPauseWindow = TimeSpan.FromSeconds(2);

    private TimeSpan? _deadline;
    private TimeSpan? _explicitPauseUntil;

    public bool IsActive(TimeSpan now) => _deadline is { } deadline && now < deadline;

    /// <summary>True while a grace period is pending, including one whose deadline has just passed.</summary>
    public bool IsPending => _deadline is not null;

    /// <summary>Cadence's own Amazon transport is pausing audible playback: the coming silence is deliberate.</summary>
    public void NoteExplicitPause(TimeSpan now)
    {
        _explicitPauseUntil = now + ExplicitPauseWindow;
        _deadline = null;
    }

    /// <summary>
    /// Records an audibility transition. Returns true when a grace period starts, i.e. capture should be
    /// retained even though the browser now reports no audible audio.
    /// </summary>
    public bool OnAudibleChanged(bool wasAudible, bool audible, bool explicitStop, TimeSpan now)
    {
        if (audible)
        {
            _deadline = null;
            _explicitPauseUntil = null;
            return false;
        }

        var deliberate = explicitStop || (_explicitPauseUntil is { } until && now < until);
        _explicitPauseUntil = null;
        if (!wasAudible || deliberate)
        {
            _deadline = null;
            return false;
        }

        _deadline = now + Period;
        return true;
    }

    public void Cancel() => _deadline = null;

    public static bool FrameIsStale(TimeSpan lastFrame, TimeSpan now) => now - lastFrame > StaleFrameLimit;
}
