using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CadenceStudio.Core.Updates;

/// <summary>
/// The single authority for where updater state lives: transaction staging (<c>updates</c>) and
/// manifest replay trust (<c>update-trust</c>).
/// <para>
/// Production resolves the per-user LocalAppData Known Folder exactly as before. Note that the Known
/// Folder API ignores a redirected <c>LOCALAPPDATA</c> environment variable, so environment redirection
/// alone never isolates updater state.
/// </para>
/// <para>
/// A process is isolated only through an explicit root named by <see cref="IsolationVariable"/>. The root
/// must be a canonical local directory, free of reparse points, carrying <see cref="MarkerFileName"/>, and
/// must not overlap the production profile. Isolation that is requested but invalid, missing or ambiguous
/// throws <see cref="UpdateIsolationException"/>; it never falls back to the production profile.
/// The variable is inherited by child processes (updater, health-confirmed restart).
/// </para>
/// <para>The location is resolved once per process and then fixed.</para>
/// </summary>
public sealed class UpdateStorageLocation
{
    public const string IsolationVariable = "CADENCE_UPDATE_ISOLATION_ROOT";
    public const string TestProfileVariable = "CADENCE_V2_TEST_PROFILE";
    public const string MarkerFileName = ".cadence-update-isolation";

    private static readonly object Gate = new();
    private static UpdateStorageLocation? _current;

    private UpdateStorageLocation(string profileRoot, bool isIsolated)
    {
        ProfileRoot = profileRoot;
        IsIsolated = isIsolated;
    }

    public string ProfileRoot { get; }
    public bool IsIsolated { get; }
    public string UpdatesRoot => Path.Combine(ProfileRoot, "updates");
    public string UpdateTrustRoot => Path.Combine(ProfileRoot, "update-trust");

    /// <summary>The real per-user production profile. Computing it never touches the filesystem.</summary>
    public static string ProductionProfileRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadenceStudio");

    /// <summary>The process-wide location; resolved from the environment on first use, then fixed.</summary>
    public static UpdateStorageLocation Current
    {
        get
        {
            lock (Gate)
            {
                return _current ??= Resolve(
                    Environment.GetEnvironmentVariable(IsolationVariable),
                    Environment.GetEnvironmentVariable(TestProfileVariable),
                    ProductionProfileRoot);
            }
        }
    }

    /// <summary>
    /// Pure resolution rule, injectable for tests. <paramref name="isolationRoot"/> is null only when the
    /// isolation variable is absent; any present value, including empty or whitespace, must validate.
    /// </summary>
    public static UpdateStorageLocation Resolve(string? isolationRoot, string? testProfile, string productionProfileRoot)
    {
        var profileActive = !string.IsNullOrWhiteSpace(testProfile);
        if (isolationRoot is null)
        {
            // An isolated app profile must never send updater state to production.
            if (profileActive)
                throw new UpdateIsolationException(
                    $"{TestProfileVariable} is set but update storage is not isolated; {IsolationVariable} is required.");
            return new UpdateStorageLocation(productionProfileRoot, isIsolated: false);
        }

        var root = ValidateRoot(isolationRoot, productionProfileRoot);
        if (!Directory.Exists(root))
            throw new UpdateIsolationException("The update isolation root does not exist.");
        var marker = Path.Combine(root, MarkerFileName);
        FileAttributes attributes;
        try { attributes = File.GetAttributes(marker); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new UpdateIsolationException("The update isolation root has no isolation marker.", e);
        }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new UpdateIsolationException("The update isolation marker must be a regular file.");
        if (profileActive && !SameLocation(testProfile!, root))
            throw new UpdateIsolationException(
                $"{IsolationVariable} and {TestProfileVariable} name different roots; update isolation is ambiguous.");

        var location = new UpdateStorageLocation(root, isIsolated: true);
        RejectReparse(location.UpdatesRoot);
        RejectReparse(location.UpdateTrustRoot);
        return location;
    }

    /// <summary>
    /// Binds this process (and, by inheritance, its children) to a disposable root. Every check runs before
    /// the root or its marker is created. Idempotent for the same root; refuses to rebind a process whose
    /// location was already resolved elsewhere, because earlier updater calls may have used it.
    /// <paramref name="additionalProtectedRoot"/> can only add a protected root; the real production
    /// profile is always protected.
    /// </summary>
    public static UpdateStorageLocation EstablishIsolation(string root, string? additionalProtectedRoot = null)
    {
        lock (Gate)
        {
            var production = ProductionProfileRoot;
            var canonical = ValidateRoot(root, production);
            if (additionalProtectedRoot is not null) ValidateRoot(canonical, additionalProtectedRoot);
            if (_current is not null)
            {
                if (_current.IsIsolated && SameLocation(_current.ProfileRoot, canonical)) return _current;
                throw new UpdateIsolationException(
                    "Update storage was already resolved for this process; isolation must be established before any updater operation.");
            }
            var inherited = Environment.GetEnvironmentVariable(IsolationVariable);
            if (inherited is not null && !SameLocation(inherited, canonical))
                throw new UpdateIsolationException($"An inherited {IsolationVariable} names a different root.");
            var testProfile = Environment.GetEnvironmentVariable(TestProfileVariable);
            if (!string.IsNullOrWhiteSpace(testProfile) && !SameLocation(testProfile, canonical))
                throw new UpdateIsolationException(
                    $"{TestProfileVariable} names a different root; update isolation would be ambiguous.");

            Directory.CreateDirectory(canonical);
            UpdateTransactionPaths.RejectReparsePoints(canonical);
            var marker = Path.Combine(canonical, MarkerFileName);
            if (!File.Exists(marker))
            {
                try
                {
                    using var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    stream.Write("Disposable Cadence Studio update-isolation root.\n"u8);
                }
                catch (IOException) when (File.Exists(marker)) { }
            }
            Environment.SetEnvironmentVariable(IsolationVariable, canonical);
            return _current = Resolve(canonical, testProfile, production);
        }
    }

    // Syntax, reparse ancestry and production overlap; reads attributes only.
    private static string ValidateRoot(string value, string productionProfileRoot)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new UpdateIsolationException($"{IsolationVariable} is set but empty.");
        string root;
        try { root = UpdateTransactionPaths.Canonical(value); }
        catch (InvalidDataException e)
        {
            throw new UpdateIsolationException(
                "The update isolation root must be a canonical absolute local path without reparse points.", e);
        }
        var production = Path.GetFullPath(productionProfileRoot);
        var finalRoot = FinalPath(root);
        // Compare both the literal paths and the resolved final paths (8.3 aliases, substituted drives).
        if (Overlaps(root, production) || Overlaps(finalRoot, FinalPath(production)))
            throw new UpdateIsolationException("The update isolation root overlaps the production profile.");
        // A marker never authorizes a root that is, or contains, a user or system folder, or that overlaps
        // the installed application. Disposable roots live beneath such folders (for example Temp), never above.
        foreach (var folder in ProtectedFolders())
        {
            var full = Path.GetFullPath(folder.Path);
            var finalFolder = FinalPath(full);
            var hit = folder.AnyOverlap
                ? Overlaps(root, full) || Overlaps(finalRoot, finalFolder)
                : Contains(root, full) || Contains(finalRoot, finalFolder);
            if (hit) throw new UpdateIsolationException("The update isolation root overlaps a protected user or system folder.");
        }
        return root;
    }

    private static IEnumerable<(string Path, bool AnyOverlap)> ProtectedFolders()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // The real production profile is always protected, even when a caller supplies another production root.
        if (local.Length > 0) yield return (Path.Combine(local, "CadenceStudio"), true);
        if (local.Length > 0) yield return (Path.Combine(local, "Programs", "Cadence Studio"), true);
        foreach (var folder in new[]
                 {
                     Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.CommonApplicationData,
                     Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86
                 })
        {
            var path = Environment.GetFolderPath(folder);
            if (path.Length > 0) yield return (path, false);
        }
    }

    // True when root equals folder or is an ancestor of it.
    private static bool Contains(string root, string folder)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        folder = Path.TrimEndingDirectorySeparator(folder);
        return string.Equals(root, folder, StringComparison.OrdinalIgnoreCase) ||
            folder.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static void RejectReparse(string path)
    {
        try { UpdateTransactionPaths.RejectReparsePoints(path); }
        catch (InvalidDataException e) { throw new UpdateIsolationException("Reparse points are not permitted in isolated update storage.", e); }
    }

    private static bool SameLocation(string left, string right) =>
        string.Equals(FinalPath(Path.GetFullPath(Path.TrimEndingDirectorySeparator(left))),
            FinalPath(Path.GetFullPath(Path.TrimEndingDirectorySeparator(right))), StringComparison.OrdinalIgnoreCase);

    private static bool Overlaps(string a, string b)
    {
        a = Path.TrimEndingDirectorySeparator(a);
        b = Path.TrimEndingDirectorySeparator(b);
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ||
            a.StartsWith(b + "\\", StringComparison.OrdinalIgnoreCase) ||
            b.StartsWith(a + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // Final path of the nearest existing ancestor with the missing remainder appended. Opens handles for
    // attribute reads only. Fails closed when an existing ancestor cannot be resolved.
    private static string FinalPath(string fullPath)
    {
        var remainder = new Stack<string>();
        var cursor = Path.TrimEndingDirectorySeparator(fullPath);
        while (!Directory.Exists(cursor) && !File.Exists(cursor))
        {
            var parent = Path.GetDirectoryName(cursor);
            if (parent is null) return fullPath;
            remainder.Push(Path.GetFileName(cursor));
            cursor = parent;
        }
        using var handle = CreateFileW(cursor, FileReadAttributes, FileShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new UpdateIsolationException($"Cannot resolve the final path of an update storage ancestor (Win32 {Marshal.GetLastWin32Error()}).");
        var buffer = new char[32768];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length)
            throw new UpdateIsolationException($"Cannot resolve the final path of an update storage ancestor (Win32 {Marshal.GetLastWin32Error()}).");
        var final = new string(buffer, 0, (int)length);
        if (final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) final = @"\\" + final[8..];
        else if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) final = final[4..];
        foreach (var segment in remainder) final = Path.Combine(final, segment);
        return final;
    }

    private const uint FileReadAttributes = 0x80;
    private const uint FileShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint length, uint flags);
}

/// <summary>
/// Update storage isolation was requested but is invalid, missing or ambiguous. Always thrown before any
/// updater write, so existing <see cref="IOException"/> handlers abort the operation rather than redirect it.
/// </summary>
public sealed class UpdateIsolationException : IOException
{
    public UpdateIsolationException(string message) : base(message) { }
    public UpdateIsolationException(string message, Exception inner) : base(message, inner) { }
}
