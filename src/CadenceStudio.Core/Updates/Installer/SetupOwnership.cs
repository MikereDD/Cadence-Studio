namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Affirmative evidence of what the newer Setup wrote, used to decide what a rollback may remove.
/// A path qualifies only when Setup itself logged it as a destination, or when the newer Setup's own
/// receipt lists it and the bytes on disk are the receipt's bytes. Names and patterns are never evidence:
/// Inno leaves a partly written is-XXXXXXXXXX.tmp behind when it is killed and logs no name for it, so
/// such a file cannot be told apart from someone else's and is preserved and reported.
/// </summary>
public sealed class SetupOwnership
{
    private const string LogMarker = "Dest filename: ";

    /// <summary>
    /// Ownership inventory: each path maps to the SHA-256 the file must have to be Setup's, or to an empty
    /// string when Setup logged the path itself and the bytes therefore do not matter.
    /// </summary>
    public InstallReceipt Receipt { get; } = new() { FormatVersion = 1 };

    private Dictionary<string, string> Files => Receipt.Files;

    /// <summary>Full paths of shortcuts Setup logged.</summary>
    public HashSet<string> Shortcuts { get; } = new(WindowsPathIdentity.Comparer);

    public static SetupOwnership From(string targetVersion, string setupLogPath, string installRoot)
    {
        var owned = new SetupOwnership();
        try
        {
            var receipt = InstallReceipt.Read(installRoot);
            owned.Receipt.Version = targetVersion;
            if (receipt.Version == targetVersion)
                foreach (var (relative, hash) in receipt.Files) owned.Files[relative] = hash;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException) { }

        UpdateTransactionPaths.Canonical(setupLogPath);
        if (!File.Exists(setupLogPath)) return owned;
        var prefix = installRoot.TrimEnd('\\') + "\\";
        foreach (var line in File.ReadLines(setupLogPath).Take(200_000))
        {
            var index = line.IndexOf(LogMarker, StringComparison.Ordinal);
            if (index < 0) continue;
            var path = line[(index + LogMarker.Length)..].Trim();
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var relative = path[prefix.Length..].Replace('\\', '/');
                try { InstallReceipt.ValidateRelative(relative); }
                catch (InvalidDataException) { continue; }
                owned.Files[relative] = string.Empty;
            }
            else if (path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) owned.Shortcuts.Add(path);
        }
        // Setup writes the uninstall log beside the uninstaller it logged, without logging it separately.
        foreach (var uninstaller in owned.Files.Keys.Where(InnoInstallationClassifier.IsUninstallerName).ToList())
            foreach (var extension in new[] { ".dat", ".msg" })
                owned.Files.TryAdd(Path.ChangeExtension(uninstaller, extension), string.Empty);
        return owned;
    }
}
