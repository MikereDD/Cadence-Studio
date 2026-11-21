using System.Text.Json;
using CadenceStudio.Core.Models;

namespace CadenceStudio.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private Task _sessionSaveTask = Task.CompletedTask;
    private long _libraryRootRevision;
    private long _libraryContentRevision;
    private long _libraryCompleteContentRevision;
    private long _libraryScanGeneration;
    private bool _libraryRootsSaved = true;
    private readonly HashSet<string> _pendingRootRemovals = new(StringComparer.OrdinalIgnoreCase);
    private string[] _libraryTreeRoots = [];
    private const string MissingLibraryRootConfigurationStatus =
        "Library root configuration is missing • Cached tracks preserved; add a root to recover grouping";

    private string[] CurrentLibraryRootContext() => LibraryRoots
        .Where(root => !string.IsNullOrWhiteSpace(root))
        .Select(NormalizeDirectoryPath)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(root => root, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private bool EnsureLibraryTopology()
    {
        if (_libraryTreeRoots.SequenceEqual(CurrentLibraryRootContext(), StringComparer.OrdinalIgnoreCase)) return false;
        RebuildLibraryBrowser();
        return true;
    }

    // Capture before yielding: queued writes own snapshots, not mutable UI state.
    private Task QueueSessionSave()
    {
        CaptureSessionState();
        var snapshot = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(_settings))!;
        var previous = _sessionSaveTask;
        return _sessionSaveTask = SaveSessionSnapshotAsync(previous, snapshot);
    }

    private async Task SaveSessionSnapshotAsync(Task previous, AppSettings snapshot)
    {
        try { await previous.ConfigureAwait(false); }
        catch (Exception) { /* The previous caller reports its failure; allow retry. */ }
        await _sessionService.SaveAsync(snapshot).ConfigureAwait(false);
    }

    private async Task ClearCompletedRootRemovalsAsync(string[] removedRoots, long rootRevision)
    {
        if (removedRoots.Length == 0) return;
        // The index has committed pruning. Only now may a queued session write
        // retire its authorization; a failed write keeps an idempotent retry.
        foreach (var root in removedRoots) _pendingRootRemovals.Remove(root);
        try { await SaveSessionAsync(); }
        catch (Exception exception)
        {
            _pendingRootRemovals.UnionWith(removedRoots.Except(LibraryRoots, StringComparer.OrdinalIgnoreCase));
            _logger.Error("Completed library root removals could not be saved.", exception);
            if (_disposed || rootRevision != _libraryRootRevision) return;
            LibraryScanStatus = "Removal cleanup not saved • Scan to retry";
            StatusText = $"Library updated • Removal cleanup could not be saved: {exception.Message}";
        }
    }

    private async Task PersistLibraryRootsAndScanAsync()
    {
        var revision = ++_libraryRootRevision;
        _libraryRootsSaved = false;
        _libraryScanCancellation?.Cancel();
        EnsureLibraryTopology();
        LibraryScanStatus = "Saving library roots…";
        StatusText = "Saving library roots…";
        try
        {
            await SaveSessionAsync();
            if (_disposed || revision != _libraryRootRevision) return;
            _libraryRootsSaved = true;
            StatusText = "Library roots saved • Starting background scan";
            await ScanLibraryAsync();
        }
        catch (Exception exception)
        {
            _logger.Error("Library roots could not be saved.", exception);
            if (_disposed || revision != _libraryRootRevision) return;
            LibraryScanStatus = "Library roots not saved • Scan to retry saving";
            StatusText = $"Library roots could not be saved: {exception.Message}";
        }
    }
}
