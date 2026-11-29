using System;

namespace CadenceStudio.App.Models;

internal sealed record AmazonNowPlayingSnapshot(
    string Title,
    string Artist,
    string Album,
    Uri? ArtworkUri,
    bool IsPlaying,
    bool IsMuted,
    double PositionSeconds,
    double DurationSeconds)
{
    public string TrackIdentity =>
        $"{Title.Length}:{Title}" +
        $"{Artist.Length}:{Artist}" +
        $"{Album.Length}:{Album}";
}
