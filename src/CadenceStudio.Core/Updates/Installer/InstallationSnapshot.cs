using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>Where Setup-owned shortcuts live for this user.</summary>
public sealed record ShortcutLocations(string GroupDirectory, string DesktopShortcut)
{
    public const string DesktopShortcutName = "Cadence Studio.lnk";

    public static ShortcutLocations ForUser(string iconGroup) => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), iconGroup),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), DesktopShortcutName));
}

public sealed class ShortcutRecord
{
    public required string Location { get; init; } // "group" or "desktop"
    public required string Name { get; init; }
    public required string Sha256 { get; init; }
}

/// <summary>
/// Complete pre-transaction state of a Setup-managed installation: every file under the installation
/// root (Setup payload, Inno uninstaller and uninstall log, and any foreign files), the exact per-user
/// Inno registration, and Setup-owned shortcuts. Restoring all three returns Inno to its prior state;
/// a file backup alone could not restore registration, and a prior Setup alone could not remove files
/// or uninstall-log actions introduced by the newer Setup.
/// </summary>
public sealed class InstallationSnapshot
{
    private static readonly Regex InnoUninstallerFile = new(@"^unins[0-9]{3}\.(exe|dat|msg)$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public required int FormatVersion { get; init; }
    public required string InstallRoot { get; init; }
    public required Dictionary<string, string> Files { get; init; }
    public required List<string> Directories { get; init; }
    public required List<RegistryValueSnapshot> Registration { get; init; }
    public required string GroupDirectory { get; init; }
    public required bool GroupDirectoryExisted { get; init; }
    public required string DesktopShortcut { get; init; }
    public required List<ShortcutRecord> Shortcuts { get; init; }

    public static string FilesRoot(string backupRoot) => Path.Combine(backupRoot, "files");
    private static string SnapshotPath(string backupRoot) => Path.Combine(backupRoot, "snapshot.json");
    private static string ShortcutBackup(string backupRoot, string location, string name) =>
        Path.Combine(backupRoot, "shortcuts", location, name);

    public static long MeasureBytes(string installRoot)
    {
        long total = 0;
        foreach (var file in Directory.EnumerateFiles(installRoot, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            total = checked(total + new FileInfo(file).Length);
        return total;
    }

    /// <summary>Copies and hash-verifies the complete prior state into a new backup directory.</summary>
    public static InstallationSnapshot Capture(string installRoot, string backupRoot,
        IReadOnlyList<RegistryValueSnapshot> registration, ShortcutLocations shortcuts)
    {
        UpdateTransactionPaths.Canonical(backupRoot);
        if (Directory.Exists(backupRoot) || File.Exists(backupRoot)) throw new IOException("Backup directory already exists.");
        Directory.CreateDirectory(FilesRoot(backupRoot));
        using var tree = new UpdateFileTree();
        tree.Pin(installRoot);
        tree.Pin(FilesRoot(backupRoot));
        var files = tree.Inventory(installRoot);
        var directories = Directory.EnumerateDirectories(installRoot, "*", SearchOption.AllDirectories)
            .Select(d => Path.GetRelativePath(installRoot, UpdateTransactionPaths.Canonical(d)).Replace('\\', '/'))
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var (relative, hash) in files)
            tree.Copy(tree.Resolve(installRoot, relative), tree.Resolve(FilesRoot(backupRoot), relative), hash);
        foreach (var (relative, hash) in files)
            UpdateFileTree.Verify(tree.Resolve(FilesRoot(backupRoot), relative), hash);

        var records = new List<ShortcutRecord>();
        var groupExisted = Directory.Exists(shortcuts.GroupDirectory);
        if (groupExisted)
        {
            UpdateTransactionPaths.Canonical(shortcuts.GroupDirectory);
            foreach (var link in Directory.GetFiles(shortcuts.GroupDirectory, "*.lnk", SearchOption.TopDirectoryOnly))
                records.Add(BackupShortcut(backupRoot, "group", link));
        }
        if (File.Exists(shortcuts.DesktopShortcut)) records.Add(BackupShortcut(backupRoot, "desktop", shortcuts.DesktopShortcut));

        var snapshot = new InstallationSnapshot
        {
            FormatVersion = 1,
            InstallRoot = installRoot,
            Files = files,
            Directories = directories,
            Registration = registration.ToList(),
            GroupDirectory = shortcuts.GroupDirectory,
            GroupDirectoryExisted = groupExisted,
            DesktopShortcut = shortcuts.DesktopShortcut,
            Shortcuts = records
        };
        var temporary = Path.Combine(backupRoot, "snapshot.tmp");
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, snapshot, Json);
            stream.Flush(true);
        }
        File.Move(temporary, SnapshotPath(backupRoot));
        return snapshot;
    }

    public static InstallationSnapshot Load(string backupRoot, string expectedInstallRoot)
    {
        var path = UpdateTransactionPaths.Canonical(SnapshotPath(backupRoot));
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > 16 * 1024 * 1024) throw new InvalidDataException("Backup snapshot size is invalid.");
        var snapshot = JsonSerializer.Deserialize<InstallationSnapshot>(stream, Json) ?? throw new InvalidDataException("Backup snapshot is empty.");
        if (snapshot.FormatVersion != 1 || !UpdateTransactionPaths.Same(snapshot.InstallRoot, expectedInstallRoot))
            throw new InvalidDataException("Backup snapshot does not describe this installation.");
        foreach (var relative in snapshot.Files.Keys.Concat(snapshot.Directories)) InstallReceipt.ValidateRelative(relative);
        foreach (var record in snapshot.Shortcuts)
            if (record.Location is not ("group" or "desktop") || record.Name != Path.GetFileName(record.Name) ||
                !record.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup shortcut record is invalid.");
        return snapshot;
    }

    /// <summary>True when the installation is byte-identical to the snapshot for every prior file and no file
    /// owned by <paramref name="newReceipt"/> was added (i.e. Setup changed nothing).</summary>
    public bool InstallationUnchanged(InstallReceipt? newReceipt)
    {
        using var tree = new UpdateFileTree();
        var current = tree.Inventory(InstallRoot);
        foreach (var (relative, hash) in Files)
            if (!current.TryGetValue(relative, out var now) || !string.Equals(now, hash, StringComparison.OrdinalIgnoreCase)) return false;
        return current.Keys.All(relative => Files.ContainsKey(relative) || !IsSetupOwned(relative, newReceipt));
    }

    private bool IsSetupOwned(string relative, InstallReceipt? newReceipt) =>
        (newReceipt?.Files.ContainsKey(relative) ?? false) ||
        (!relative.Contains('/') && (InnoUninstallerFile.IsMatch(relative) ||
            string.Equals(relative, InstallerUpdateProtocol.ReceiptFileName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Restores the complete prior Inno state. Files added by the newer Setup (per its receipt, or Inno's
    /// own uninstaller files) are removed; foreign files are never removed. Returns foreign files that
    /// appeared during the transaction and were deliberately kept.
    /// </summary>
    public IReadOnlyList<string> Restore(string backupRoot, IInnoRegistrationStore registrationStore, InstallReceipt? newReceipt)
    {
        var kept = new List<string>();
        using (var tree = new UpdateFileTree())
        {
            tree.Pin(InstallRoot);
            tree.Pin(FilesRoot(backupRoot));
            var current = tree.Inventory(InstallRoot);
            foreach (var relative in current.Keys.Where(r => !Files.ContainsKey(r)).ToList())
            {
                if (IsSetupOwned(relative, newReceipt))
                {
                    var path = tree.Resolve(InstallRoot, relative);
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
                else kept.Add(relative);
            }
            foreach (var (relative, hash) in Files)
            {
                if (current.TryGetValue(relative, out var now) && string.Equals(now, hash, StringComparison.OrdinalIgnoreCase)) continue;
                tree.Copy(tree.Resolve(FilesRoot(backupRoot), relative), tree.Resolve(InstallRoot, relative), hash);
            }
            foreach (var (relative, hash) in Files) UpdateFileTree.Verify(tree.Resolve(InstallRoot, relative), hash);
        }

        var priorDirectories = new HashSet<string>(Directories, StringComparer.OrdinalIgnoreCase);
        foreach (var directory in Directory.EnumerateDirectories(InstallRoot, "*", SearchOption.AllDirectories)
                     .OrderByDescending(d => d.Length).ToList())
        {
            var relative = Path.GetRelativePath(InstallRoot, directory).Replace('\\', '/');
            UpdateTransactionPaths.Canonical(directory);
            if (!priorDirectories.Contains(relative) && !Directory.EnumerateFileSystemEntries(directory).Any())
                Directory.Delete(directory, recursive: false);
        }

        registrationStore.RestoreUserRegistration(Registration);
        var restored = registrationStore.ReadUserRegistration() ?? throw new IOException("Registration disappeared during restore.");
        if (!SameRegistration(restored, Registration)) throw new IOException("Restored registration does not match the snapshot.");

        RestoreShortcuts(backupRoot);
        return kept;
    }

    public static bool SameRegistration(IReadOnlyList<RegistryValueSnapshot> left, IReadOnlyList<RegistryValueSnapshot> right) =>
        left.Count == right.Count &&
        left.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
            .Zip(right.OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            .All(p => string.Equals(p.First.Name, p.Second.Name, StringComparison.OrdinalIgnoreCase) &&
                      p.First.Kind == p.Second.Kind && p.First.Data == p.Second.Data);

    private void RestoreShortcuts(string backupRoot)
    {
        var groupRecords = Shortcuts.Where(s => s.Location == "group").ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(GroupDirectory))
        {
            UpdateTransactionPaths.Canonical(GroupDirectory);
            foreach (var link in Directory.GetFiles(GroupDirectory, "*.lnk", SearchOption.TopDirectoryOnly))
                if (!groupRecords.ContainsKey(Path.GetFileName(link))) File.Delete(link);
        }
        if (groupRecords.Count > 0) Directory.CreateDirectory(GroupDirectory);
        foreach (var record in groupRecords.Values)
            RestoreShortcut(ShortcutBackup(backupRoot, "group", record.Name), Path.Combine(GroupDirectory, record.Name), record.Sha256);
        if (!GroupDirectoryExisted && Directory.Exists(GroupDirectory) && !Directory.EnumerateFileSystemEntries(GroupDirectory).Any())
            Directory.Delete(GroupDirectory);

        var desktop = Shortcuts.FirstOrDefault(s => s.Location == "desktop");
        if (desktop is not null) RestoreShortcut(ShortcutBackup(backupRoot, "desktop", desktop.Name), DesktopShortcut, desktop.Sha256);
        else if (File.Exists(DesktopShortcut)) File.Delete(DesktopShortcut);
    }

    private static ShortcutRecord BackupShortcut(string backupRoot, string location, string path)
    {
        UpdateTransactionPaths.Canonical(path);
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Shortcut is a reparse point.");
        var name = Path.GetFileName(path);
        var destination = ShortcutBackup(backupRoot, location, name);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(path, destination, overwrite: false);
        var hash = InstallerMaterials.Sha256File(destination);
        if (hash != InstallerMaterials.Sha256File(path)) throw new IOException("Shortcut backup verification failed.");
        return new ShortcutRecord { Location = location, Name = name, Sha256 = hash };
    }

    private static void RestoreShortcut(string source, string destination, string hash)
    {
        if (File.Exists(destination) && InstallerMaterials.Sha256File(destination) == hash) return;
        if (InstallerMaterials.Sha256File(source) != hash) throw new InvalidDataException("Shortcut backup changed.");
        File.Copy(source, destination, overwrite: true);
        if (InstallerMaterials.Sha256File(destination) != hash) throw new IOException("Shortcut restore verification failed.");
    }
}
