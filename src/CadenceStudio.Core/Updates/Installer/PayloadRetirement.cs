namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Obsolete-file retirement contract. Inno never removes files an older release installed and a newer
/// one no longer ships. A file is retired only when every condition holds:
/// <list type="number">
/// <item>the new release's receipt (covered by the Setup signature) names it in <c>retired</c>;</item>
/// <item>the new release does not ship it;</item>
/// <item>the prior release's receipt, taken from the verified backup, records that Cadence installed it;</item>
/// <item>its bytes are still exactly what that release installed.</item>
/// </list>
/// Everything else is kept. Directories are removed only when they held a retired file and are now empty.
/// It runs after the new installation verifies and before startup health is confirmed, while the complete
/// backup exists, so a new release that still needed a file fails health and is rolled back.
/// </summary>
public static class PayloadRetirement
{
    public sealed record Outcome(IReadOnlyList<string> Retired, IReadOnlyList<string> Kept);

    public static Outcome Apply(string installRoot, InstallReceipt target, InstallReceipt? prior)
    {
        var retired = new List<string>();
        var kept = new List<string>();
        if (target.Retired.Count == 0) return new(retired, kept);
        using var tree = new UpdateFileTree();
        tree.Pin(installRoot);
        foreach (var relative in target.Retired)
        {
            if (target.Files.ContainsKey(relative)) throw new InvalidDataException("A shipped file cannot be retired: " + relative);
            string path;
            try { path = tree.Resolve(installRoot, relative); }
            catch (InvalidDataException) { kept.Add(relative + " (not a plain path)"); continue; }
            if (!File.Exists(path)) continue;
            if (prior is null || !prior.Files.TryGetValue(relative, out var shipped)) { kept.Add(relative + " (not installed by the prior release)"); continue; }
            tree.EnsureParent(path);
            if (InstallerMaterials.Sha256File(path) != shipped) { kept.Add(relative + " (modified)"); continue; }
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
            retired.Add(relative);
        }
        tree.Dispose();
        RemoveEmptyParents(installRoot, retired);
        return new(retired, kept);
    }

    /// <summary>Removes directories that contained the given owned files and are now empty. Never recursive.</summary>
    internal static void RemoveEmptyParents(string installRoot, IEnumerable<string> ownedFiles, IReadOnlySet<string>? keep = null)
    {
        foreach (var relative in ownedFiles.SelectMany(WindowsPathIdentity.Parents).Distinct(WindowsPathIdentity.Comparer)
                     .OrderByDescending(d => d.Length).ToList())
        {
            if (keep?.Contains(relative) ?? false) continue;
            var directory = InstallReceipt.Resolve(installRoot, relative);
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory, recursive: false);
        }
    }
}
