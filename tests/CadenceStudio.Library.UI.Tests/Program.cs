using System.IO;
using System.Collections.ObjectModel;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Models;

var failures = 0;
void Check(string name, Action action)
{
    try { action(); Console.WriteLine($"PASS {name}"); }
    catch (Exception error) { failures++; Console.WriteLine($"FAIL {name}: {error}"); }
}
static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

if (args.Contains("--library-keyboard", StringComparer.Ordinal))
{
    LibraryHeaderLayoutChecks.Run(Check, keyboardOnly: true);
    Console.WriteLine($"Library UI test failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Contains("--calm-library", StringComparer.Ordinal))
{
    LibraryHeaderLayoutChecks.Run(Check, calmOnly: true);
    Console.WriteLine($"Library UI test failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Contains("--finite-card-only", StringComparer.Ordinal))
{
    LibraryHeaderLayoutChecks.Run(Check, finiteCardOnly: true);
    Console.WriteLine($"Library UI test failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Contains("--status-ui-only", StringComparer.Ordinal))
{
    LibraryHeaderLayoutChecks.Run(Check, statusOnly: true);
    Console.WriteLine($"Library UI test failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Contains("--status-only", StringComparer.Ordinal))
{
    LibraryStatusPresentationChecks.Run(Check);
    Console.WriteLine($"Library UI test failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Contains("--tree-ui-only", StringComparer.Ordinal))
{
    LibraryHeaderLayoutChecks.Run(Check, treeOnly: true);
    Console.WriteLine($"Library UI test failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Contains("--search-ui-only", StringComparer.Ordinal))
{
    LibraryHeaderLayoutChecks.Run(Check, searchOnly: true);
    Console.WriteLine($"Library UI test failures: {failures}");
    return failures == 0 ? 0 : 1;
}

if (args.Contains("--search-only", StringComparer.Ordinal))
{
    LibrarySearchPresentationChecks.Run(Check);
    Console.WriteLine($"Library UI test failures: {failures}");
    return failures == 0 ? 0 : 1;
}

var root = Path.Combine(Path.GetTempPath(), "CadenceLiveUiFixture");
var first = Track.FromPath(Path.Combine(root, "Country", "Album", "01.mp3"));
var second = Track.FromPath(Path.Combine(root, "Country", "Album", "02.mp3"));
var other = Track.FromPath(Path.Combine(root, "Rock", "Album", "03.mp3"));

Check("Committed batches populate nested folder nodes", () =>
{
    var visible = new ObservableCollection<LibraryFolderNode>();
    var live = new LibraryLiveTreeIndex(visible);
    Require(live.Apply([first, second, other], [root], ""), "No visible changes");
    Require(visible.Count == 2, "Expected Country and Rock folders");
    var country = visible.Single(node => node.Name == "Country");
    Require(country.TrackCount == 2 && country.FolderCount == 1, "Incorrect top-level counts");
    var album = (LibraryFolderNode)country.Children.Single();
    Require(album.TrackCount == 2 && album.Children.OfType<Track>().Count() == 2,
        "Album tracks not populated");
});

Check("Incremental updates preserve folder identities", () =>
{
    var visible = new ObservableCollection<LibraryFolderNode>();
    var live = new LibraryLiveTreeIndex(visible);
    live.Apply([first], [root], "");
    var top = visible.Single();
    var album = (LibraryFolderNode)top.Children.Single();
    var notifications = 0;
    top.PropertyChanged += (_, args) =>
    {
        if (args.PropertyName == nameof(LibraryFolderNode.Summary)) notifications++;
    };
    live.Apply([second], [root], "");
    Require(ReferenceEquals(top, visible.Single()), "Top folder was replaced");
    Require(ReferenceEquals(album, top.Children.Single()), "Album folder was replaced");
    Require(top.TrackCount == 2 && notifications > 0, "Track count notification missing");
    live.Apply([first with { Title = "Updated metadata" }], [root], "");
    Require(top.TrackCount == 2, "Metadata update counted as a new track");
});

Check("Live search excludes nonmatches and removes changed matches", () =>
{
    var visible = new ObservableCollection<LibraryFolderNode>();
    var live = new LibraryLiveTreeIndex(visible);
    live.Apply([first with { Title = "Needle" }, second], [root], "Needle");
    Require(visible.Count == 1 && visible[0].TrackCount == 1,
        "Live search included a nonmatching track");
    live.Apply([first with { Title = "Different" }], [root], "Needle");
    Require(visible.Count == 0, "Search folder wasn't removed when its only match disappeared");
});

Check("Reset indexes existing folders so new batches retain identity", () =>
{
    var original = new LibraryFolderNode { Name = "Country", FullPath = Path.Combine(root, "Country"), TrackCount = 1, FolderCount = 1 };
    var album = new LibraryFolderNode { Name = "Album", FullPath = Path.Combine(root, "Country", "Album"), TrackCount = 1 };
    album.Children.Add(first);
    original.Children.Add(album);
    var visible = new ObservableCollection<LibraryFolderNode>();
    var live = new LibraryLiveTreeIndex(visible);
    live.Reset([original]);
    live.Apply([second], [root], "");
    Require(ReferenceEquals(original, visible[0]) && ReferenceEquals(album, original.Children[0]),
        "Existing nodes were recreated");
    Require(original.TrackCount == 2 && album.TrackCount == 2, "Counts not propagated");
});

Check("Final snapshot reconciles removals without replacing expanded folders", () =>
{
    var visible = new ObservableCollection<LibraryFolderNode>();
    var live = new LibraryLiveTreeIndex(visible);
    live.Apply([first, second], [root], "");
    var top = visible.Single();
    var album = (LibraryFolderNode)top.Children.Single();
    live.Synchronize([second, other], [root], "");
    Require(ReferenceEquals(top, visible.Single(node => node.Name == "Country")),
        "Completion recreated the existing top-level folder");
    Require(ReferenceEquals(album, top.Children.Single()),
        "Completion recreated the existing album folder");
    Require(top.TrackCount == 1 && album.TrackCount == 1,
        "Completion did not remove the deleted track");
    Require(visible.Any(node => node.Name == "Rock"), "Completion did not add new root folder");
});

LibrarySearchPresentationChecks.Run(Check);
LibraryStatusPresentationChecks.Run(Check);
LibraryHeaderLayoutChecks.Run(Check);

Console.WriteLine($"Library UI test failures: {failures}");
return failures == 0 ? 0 : 1;
