using System.Collections.ObjectModel;
using System.IO;
using CadenceStudio.Core.Models;

namespace CadenceStudio.App.ViewModels;

/// <summary>
/// Applies committed scan batches directly to stable TreeView folder objects.
/// All methods must be called on the WPF dispatcher thread. No filesystem reads.
/// </summary>
public sealed class LibraryLiveTreeIndex
{
    private readonly ObservableCollection<LibraryFolderNode> _visibleRoots;
    private readonly Dictionary<string, LibraryFolderNode> _folders =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string?> _parentPaths =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (LibraryFolderNode Parent, Track Track)> _tracks =
        new(StringComparer.OrdinalIgnoreCase);

    public LibraryLiveTreeIndex(ObservableCollection<LibraryFolderNode> visibleRoots) =>
        _visibleRoots = visibleRoots;

    public void Reset(IReadOnlyList<LibraryFolderNode> nodes)
    {
        _folders.Clear();
        _parentPaths.Clear();
        _tracks.Clear();
        _visibleRoots.Clear();
        foreach (var node in nodes)
        {
            _visibleRoots.Add(node);
            IndexNode(node, null);
        }
    }

    // Returns whether the visual tree changed; the caller can then refresh the
    // top-level folder count label without rebuilding any folders.
    public bool Apply(IReadOnlyList<Track> batch, IEnumerable<string> libraryRoots, string? search)
    {
        if (batch.Count == 0) return false;
        var roots = libraryRoots
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(value => value.Length)
            .ToArray();
        var query = search?.Trim() ?? string.Empty;
        var changed = false;

        foreach (var track in batch)
        {
            if (query.Length > 0 && !Matches(track, query))
            {
                changed |= Remove(track.FilePath);
                continue;
            }

            if (_tracks.TryGetValue(track.FilePath, out var existing))
            {
                var previousIndex = existing.Parent.Children.IndexOf(existing.Track);
                if (previousIndex >= 0)
                {
                    existing.Parent.Children.RemoveAt(previousIndex);
                    InsertTrack(existing.Parent, track);
                    _tracks[track.FilePath] = (existing.Parent, track);
                    changed = true;
                    continue;
                }
                _tracks.Remove(track.FilePath);
            }

            var pathChain = FolderChain(track.FilePath, roots);
            LibraryFolderNode? parent = null;
            foreach (var folder in pathChain)
            {
                if (!_folders.TryGetValue(folder.Path, out var node))
                {
                    node = new LibraryFolderNode { Name = folder.Name, FullPath = folder.Path };
                    _folders[folder.Path] = node;
                    _parentPaths[folder.Path] = parent?.FullPath;
                    if (parent is null) InsertRoot(node);
                    else
                    {
                        InsertFolder(parent, node);
                        parent.FolderCount++;
                    }
                }
                parent = node;
            }

            if (parent is null) continue;
            InsertTrack(parent, track);
            _tracks[track.FilePath] = (parent, track);
            IncreaseAncestors(parent, +1);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Reconcile the final committed snapshot without recreating existing folders.
    /// This preserves expanded folder identities across scan completion as well as
    /// between intermediate scan batches.
    /// </summary>
    public bool Synchronize(
        IReadOnlyList<Track> snapshot, IEnumerable<string> libraryRoots, string? search)
    {
        var query = search?.Trim() ?? string.Empty;
        var visiblePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var toApply = new List<Track>();
        foreach (var track in snapshot)
        {
            if (query.Length > 0 && !Matches(track, query)) continue;
            visiblePaths.Add(track.FilePath);
            if (!_tracks.TryGetValue(track.FilePath, out var current) ||
                !EqualityComparer<Track>.Default.Equals(current.Track, track))
                toApply.Add(track);
        }

        var changed = false;
        foreach (var path in _tracks.Keys.ToArray())
            if (!visiblePaths.Contains(path)) changed |= Remove(path);
        return Apply(toApply, libraryRoots, search) || changed;
    }

    private void IndexNode(LibraryFolderNode node, string? parent)
    {
        _folders[node.FullPath] = node;
        _parentPaths[node.FullPath] = parent;
        foreach (var child in node.Children)
        {
            if (child is LibraryFolderNode nested) IndexNode(nested, node.FullPath);
            else if (child is Track track) _tracks[track.FilePath] = (node, track);
        }
    }

    private bool Remove(string trackPath)
    {
        if (!_tracks.Remove(trackPath, out var existing)) return false;
        existing.Parent.Children.Remove(existing.Track);
        IncreaseAncestors(existing.Parent, -1);
        var current = existing.Parent;
        while (current.TrackCount == 0 && current.Children.Count == 0)
        {
            if (!_parentPaths.TryGetValue(current.FullPath, out var parentPath)) break;
            _parentPaths.Remove(current.FullPath);
            _folders.Remove(current.FullPath);
            if (parentPath is null)
            {
                _visibleRoots.Remove(current);
                break;
            }
            if (!_folders.TryGetValue(parentPath, out var parent)) break;
            parent.Children.Remove(current);
            parent.FolderCount--;
            current = parent;
        }
        return true;
    }

    private void IncreaseAncestors(LibraryFolderNode node, int difference)
    {
        while (true)
        {
            node.TrackCount += difference;
            if (!_parentPaths.TryGetValue(node.FullPath, out var parentPath) || parentPath is null ||
                !_folders.TryGetValue(parentPath, out var next)) break;
            node = next;
        }
    }

    private void InsertRoot(LibraryFolderNode node)
    {
        var index = 0;
        while (index < _visibleRoots.Count &&
               StringComparer.CurrentCultureIgnoreCase.Compare(_visibleRoots[index].Name, node.Name) <= 0)
            index++;
        _visibleRoots.Insert(index, node);
    }

    private static void InsertFolder(LibraryFolderNode parent, LibraryFolderNode node)
    {
        var index = 0;
        while (index < parent.Children.Count && parent.Children[index] is LibraryFolderNode folder &&
               StringComparer.CurrentCultureIgnoreCase.Compare(folder.Name, node.Name) <= 0)
            index++;
        parent.Children.Insert(index, node);
    }

    private static void InsertTrack(LibraryFolderNode parent, Track track)
    {
        var index = 0;
        while (index < parent.Children.Count && parent.Children[index] is LibraryFolderNode)
            index++;
        while (index < parent.Children.Count && parent.Children[index] is Track other &&
               CompareTracks(other, track) <= 0)
            index++;
        parent.Children.Insert(index, track);
    }

    private static int CompareTracks(Track first, Track second)
    {
        var result = (first.DiscNumber ?? 0).CompareTo(second.DiscNumber ?? 0);
        if (result != 0) return result;
        result = (first.TrackNumber ?? int.MaxValue).CompareTo(second.TrackNumber ?? int.MaxValue);
        if (result != 0) return result;
        result = StringComparer.CurrentCultureIgnoreCase.Compare(first.Title, second.Title);
        return result == 0
            ? StringComparer.OrdinalIgnoreCase.Compare(first.FilePath, second.FilePath)
            : result;
    }

    private static IReadOnlyList<(string Name, string Path)> FolderChain(string trackPath, string[] roots)
    {
        var root = roots.FirstOrDefault(candidate => WithinRoot(trackPath, candidate));
        var folders = new List<(string Name, string Path)>();
        if (root is null)
        {
            var containing = Path.GetDirectoryName(trackPath) ?? trackPath;
            folders.Add((DisplayName(containing), containing));
            return folders;
        }

        var relative = Path.GetRelativePath(root, trackPath);
        var relativeDirectory = Path.GetDirectoryName(relative) ?? string.Empty;
        var segments = relativeDirectory.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var currentPath = root;
        var position = 0;

        if (roots.Length > 1 || segments.Length == 0)
            folders.Add((DisplayName(root), root));
        else
        {
            currentPath = Path.Combine(root, segments[0]);
            folders.Add((segments[0], currentPath));
            position = 1;
        }
        for (; position < segments.Length; position++)
        {
            currentPath = Path.Combine(currentPath, segments[position]);
            folders.Add((segments[position], currentPath));
        }
        return folders;
    }

    private static bool Matches(Track track, string query) =>
        Contains(track.Title, query) || Contains(track.Artist, query) ||
        Contains(track.AlbumArtist, query) || Contains(track.Album, query) ||
        Contains(track.Genre, query) || Contains(track.FilePath, query);

    private static bool Contains(string? text, string query) =>
        !string.IsNullOrWhiteSpace(text) &&
        text.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool WithinRoot(string path, string root) =>
        string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static string DisplayName(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }
}
