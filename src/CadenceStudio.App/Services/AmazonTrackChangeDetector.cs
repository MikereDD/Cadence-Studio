using System;
using CadenceStudio.App.Models;

namespace CadenceStudio.App.Services;

internal sealed class AmazonTrackChangeDetector
{
    private string? _lastAnnounced;
    private string? _candidate;
    private int _candidateCount;

    public bool Observe(AmazonNowPlayingSnapshot? snapshot)
    {
        if (snapshot is null ||
            !snapshot.IsPlaying ||
            snapshot.IsMuted)
        {
            Interrupt();
            return false;
        }

        var identity = snapshot.TrackIdentity;

        if (string.Equals(identity, _lastAnnounced,
                StringComparison.Ordinal))
        {
            Interrupt();
            return false;
        }

        if (!string.Equals(identity, _candidate,
                StringComparison.Ordinal))
        {
            _candidate = identity;
            _candidateCount = 1;
            return false;
        }

        if (++_candidateCount < 2)
            return false;

        _lastAnnounced = identity;
        Interrupt();

        return true;
    }

    public void Interrupt()
    {
        _candidate = null;
        _candidateCount = 0;
    }

    public void Reset()
    {
        Interrupt();
        _lastAnnounced = null;
    }
}
