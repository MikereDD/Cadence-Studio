using CadenceStudio.App.Mvvm;

namespace CadenceStudio.App.ViewModels;

public sealed partial class MainWindowViewModel
{
    private RelayCommand? _clearLibrarySearchCommand;
    private int _libraryLoadsInProgress;

    public bool IsLibraryLoading => Volatile.Read(ref _libraryLoadsInProgress) > 0;
    public bool IsLibraryProgressVisible => IsLibraryLoading || IsLibraryScanning;

    private void ChangeLibraryLoading(int delta)
    {
        Interlocked.Add(ref _libraryLoadsInProgress, delta);
        if (_disposed) return;
        RunOnUiThread(() =>
        {
            OnPropertyChanged(nameof(IsLibraryLoading));
            OnPropertyChanged(nameof(IsLibraryProgressVisible));
            OnPropertyChanged(nameof(LibraryScanProgressIsIndeterminate));
        });
    }

    public bool IsLibraryFilterActive => !string.IsNullOrWhiteSpace(LibrarySearchText);
    public bool CanClearLibrarySearch => LibrarySearchText.Length > 0;
    public int LibraryMatchingTrackCount => LibraryFolders.Sum(folder => folder.TrackCount);
    public string LibraryFilterSummaryText => IsLibraryFilterActive
        ? $"Filtered view • {LibraryMatchingTrackCount} matching {(LibraryMatchingTrackCount == 1 ? "track" : "tracks")}"
        : string.Empty;
    public string LibraryEmptyTitle => _libraryTracks.Count == 0
        ? "No indexed tracks yet"
        : IsLibraryFilterActive ? "No tracks match this search" : "No indexed folders in this view";
    public string LibraryEmptyHint => _libraryTracks.Count == 0
        ? "Add a root or scan saved roots to build your library."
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
