namespace CadenceStudio.Core.Models;

public sealed record LibrarySnapshot(
    IReadOnlyList<Track> Tracks,
    DateTimeOffset? LastScanUtc)
{
    public static LibrarySnapshot Empty { get; } = new([], null);
}

public sealed record LibraryScanResult(
    LibrarySnapshot Snapshot,
    int FilesDiscovered,
    int Added,
    int Updated,
    int Removed,
    int Failed,
    LibraryScanTimings? Timings = null);

// Timings are measured on the worker host, not extrapolated from test sizes.
// TagReadCumulativeMilliseconds is the sum across all workers (not wall time).
public sealed record LibraryScanTimings(
    double DiscoveryMilliseconds,
    double IndexingMilliseconds,
    double CommitMilliseconds,
    double TotalMilliseconds,
    long TagReadCalls,
    double TagReadCumulativeMilliseconds,
    int Workers);

public sealed record LibraryScanProgress(
    string Stage,
    int FilesDiscovered,
    int FilesProcessed,
    int TracksIndexed,
    int Errors,
    string? CurrentPath,
    IReadOnlyList<Track>? PublishedTracks = null);
