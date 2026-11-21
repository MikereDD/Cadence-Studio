using CadenceStudio.Core.Models;

namespace CadenceStudio.Core.Contracts;

public interface ILibraryService
{
    Task<LibrarySnapshot> LoadAsync(CancellationToken cancellationToken = default);

    // Omitted roots are retained. Only explicitlyRemovedRoots authorizes deletion
    // outside configured roots; tracks in configured roots use normal scan pruning.
    // Removal paths must be fully qualified; blank entries are ignored. Invalid
    // removal paths are rejected before any scan work or index changes.
    Task<LibraryScanResult> ScanAsync(
        IEnumerable<string> roots,
        IProgress<LibraryScanProgress>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<string>? explicitlyRemovedRoots = null);

    IAsyncEnumerable<Track> SearchAsync(
        string query,
        CancellationToken cancellationToken = default);
}
