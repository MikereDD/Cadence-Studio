using System;

namespace CadenceStudio.App.Services;

/// <summary>
/// Bounded recovery for Amazon popup artwork. One instance belongs to one
/// popup and its current artwork URI, so the budget ends with the popup or a
/// track change. It never schedules work itself: attempts start only from the
/// popup's existing observation updates.
/// </summary>
internal sealed class AmazonArtworkRetryPolicy
{
    internal const int MaximumAttempts = 3;

    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4)
    };

    private int _attempts;
    private DateTime _notBeforeUtc;

    internal int Attempts => _attempts;

    internal bool CanStart(DateTime utcNow) =>
        _attempts < MaximumAttempts && utcNow >= _notBeforeUtc;

    internal void RecordAttempt() => _attempts++;

    /// <summary>
    /// Records a failed attempt's back-off. Returns false when the budget is
    /// spent and no further attempt may be made.
    /// </summary>
    internal bool ScheduleRetry(DateTime utcNow)
    {
        if (_attempts <= 0 || _attempts >= MaximumAttempts)
            return false;

        _notBeforeUtc = utcNow + RetryDelays[Math.Min(_attempts, RetryDelays.Length) - 1];
        return true;
    }

    internal void Reset()
    {
        _attempts = 0;
        _notBeforeUtc = default;
    }
}
