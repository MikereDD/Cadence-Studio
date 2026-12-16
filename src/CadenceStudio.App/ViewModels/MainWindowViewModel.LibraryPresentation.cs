using CadenceStudio.App.Mvvm;

namespace CadenceStudio.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private RelayCommand? _clearLibrarySearchCommand;
    private int _libraryLoadsInProgress;
    private bool _librarySourcesRequested;

    // Automatic exposure is transient; scanning never persists the user's open state.
    public bool IsLibrarySourcesOpen
    {
        get => _librarySourcesRequested || LibraryRoots.Count == 0 || IsLibraryScanning;
        set
        {
            if (SetProperty(ref _librarySourcesRequested, value))
                OnPropertyChanged(nameof(IsLibrarySourcesOpen));
        }
    }

    public RelayCommand ToggleLibrarySourcesCommand => _toggleLibrarySourcesCommand ??=
        new RelayCommand(() => IsLibrarySourcesOpen = !IsLibrarySourcesOpen);
    private RelayCommand? _toggleLibrarySourcesCommand;

    public bool IsLibraryLoading => Volatile.Read(ref _libraryLoadsInProgress) > 0;
    public bool IsLibraryProgressVisible => IsLibraryLoading || IsLibraryScanning;
    private bool _libraryHasPresentationError;
    public bool IsLibraryStatusVisible => IsLibraryProgressVisible || _libraryHasPresentationError;

    private void SetLibraryPresentationError(bool value)
    {
        if (_libraryHasPresentationError == value) return;
        _libraryHasPresentationError = value;
        OnPropertyChanged(nameof(IsLibraryStatusVisible));
        NotifyLibraryPresentationChanged();
    }

    private void ChangeLibraryLoading(int delta)
    {
        Interlocked.Add(ref _libraryLoadsInProgress, delta);
        if (_disposed) return;
        RunOnUiThread(() =>
        {
            OnPropertyChanged(nameof(IsLibraryLoading));
            OnPropertyChanged(nameof(IsLibraryProgressVisible));
            OnPropertyChanged(nameof(IsLibraryStatusVisible));
            OnPropertyChanged(nameof(LibraryScanProgressIsIndeterminate));
            NotifyLibraryPresentationChanged();
        });
    }

    public bool IsLibraryFilterActive => !string.IsNullOrWhiteSpace(LibrarySearchText);
    public bool CanClearLibrarySearch => LibrarySearchText.Length > 0;
    public int LibraryMatchingTrackCount => LibraryFolders.Sum(folder => folder.TrackCount);
    public string LibraryFilterSummaryText => IsLibraryFilterActive
        ? $"Filtered view • {LibraryMatchingTrackCount} matching {(LibraryMatchingTrackCount == 1 ? "track" : "tracks")}"
        : string.Empty;
    public string LibraryEmptyTitle => IsLibraryProgressVisible
        ? IsLibraryScanning ? "Scanning your music…" : "Loading your library…"
        : _libraryHasPresentationError ? "Library needs attention"
        : _libraryTracks.Count == 0
            ? LibraryRoots.Count == 0 ? "No indexed tracks yet" : "No supported music found"
            : IsLibraryFilterActive ? "No tracks match this search" : "No indexed folders in this view";
    public string LibraryEmptyHint => _libraryHasPresentationError
        ? string.IsNullOrWhiteSpace(LibraryScanStatus) ? "Open Sources to review folders and retry the scan." : LibraryScanStatus
        : IsLibraryProgressVisible ? "Your library remains available while the index is updated."
        : _libraryTracks.Count == 0
            ? LibraryRoots.Count == 0 ? "Add a music folder to start browsing." : "Rescan your sources or choose another music folder."
            : IsLibraryFilterActive ? "Clear search to show all indexed tracks." : "Check library roots and scan status.";

    public RelayCommand ClearLibrarySearchCommand => _clearLibrarySearchCommand ??=
        new RelayCommand(() => LibrarySearchText = string.Empty, () => CanClearLibrarySearch);

    private void NotifyLibraryPresentationChanged()
    {
        OnPropertyChanged(nameof(IsLibraryFilterActive));
        OnPropertyChanged(nameof(CanClearLibrarySearch));
        OnPropertyChanged(nameof(LibraryMatchingTrackCount));
        OnPropertyChanged(nameof(LibraryFilterSummaryText));
        OnPropertyChanged(nameof(LibraryEmptyTitle));
        OnPropertyChanged(nameof(LibraryEmptyHint));
        _clearLibrarySearchCommand?.RaiseCanExecuteChanged();
    }
}
