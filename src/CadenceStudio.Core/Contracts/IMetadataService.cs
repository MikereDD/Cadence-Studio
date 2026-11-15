using CadenceStudio.Core.Models;

namespace CadenceStudio.Core.Contracts;

public interface IMetadataService
{
    Task<Track> ReadTrackAsync(string filePath, CancellationToken cancellationToken = default);

    // Bulk scans must not retain artwork in memory. Implementations may override
    // this to avoid artwork extraction and avoid long-lived track caches entirely.
    async Task<Track> ReadTrackIndexAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var track = await ReadTrackAsync(filePath, cancellationToken).ConfigureAwait(false);
        return track with { ArtworkBytes = null, ArtworkSource = "Indexed metadata" };
    }
    Task<Stream?> OpenAlbumArtAsync(string filePath, CancellationToken cancellationToken = default);
}
