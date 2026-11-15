using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using CadenceStudio.Core.Models;

namespace CadenceStudio.App.ViewModels;

/// <summary>
/// A stable, mutable folder node. Summary notifications let scan batches update
/// counts without replacing the TreeViewItem (or its expanded state).
/// </summary>
public sealed class LibraryFolderNode : INotifyPropertyChanged
{
    private int _trackCount;
    private int _folderCount;

    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public ObservableCollection<object> Children { get; } = [];

    public int TrackCount
    {
        get => _trackCount;
        set
        {
            if (_trackCount == value) return;
            _trackCount = value;
            Changed();
            Changed(nameof(Summary));
        }
    }

    public int FolderCount
    {
        get => _folderCount;
        set
        {
            if (_folderCount == value) return;
            _folderCount = value;
            Changed();
            Changed(nameof(Summary));
        }
    }

    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (FolderCount > 0)
                parts.Add($"{FolderCount} {(FolderCount == 1 ? "folder" : "folders")}");
            parts.Add($"{TrackCount} {(TrackCount == 1 ? "track" : "tracks")}");
            return string.Join(" • ", parts);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public IEnumerable<Track> DescendantTracks()
    {
        foreach (var child in Children)
        {
            if (child is Track track) yield return track;
            else if (child is LibraryFolderNode folder)
                foreach (var descendant in folder.DescendantTracks()) yield return descendant;
        }
    }
}
