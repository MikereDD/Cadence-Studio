using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Identity of the current Windows boot. KUSER_SHARED_DATA.BootId is a per-boot counter maintained by
/// the kernel; unlike a computed boot time it does not move when the clock is adjusted. An empty value
/// means the identity could not be established, which never proves that a restart happened.
/// </summary>
public static class WindowsBootSession
{
    private const long SharedUserDataBootId = 0x7FFE0000 + 0x2C4;

    [SupportedOSPlatform("windows")]
    public static string Identity()
    {
        var id = unchecked((uint)Marshal.ReadInt32(new IntPtr(SharedUserDataBootId)));
        return id == 0 ? string.Empty : id.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>True only when both identities are known and differ.</summary>
    public static bool Restarted(string? recorded, string? current) =>
        !string.IsNullOrEmpty(recorded) && !string.IsNullOrEmpty(current) &&
        !string.Equals(recorded, current, StringComparison.Ordinal);
}

/// <summary>Reads Windows' pending rename lists (readable by standard users).</summary>
[SupportedOSPlatform("windows")]
public static class PendingRenames
{
    private const string NtPrefix = @"\??\";

    public static bool Mentions(string installRoot)
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager", false);
        if (key is null) return false;
        foreach (var name in new[] { "PendingFileRenameOperations", "PendingFileRenameOperations2" })
            if (key.GetValue(name) is string[] entries && Mentions(entries, installRoot)) return true;
        return false;
    }

    /// <summary>
    /// Entries are NT paths, optionally preceded by markers: "!" (replace existing) and "*1"/"*2"
    /// (written by current Windows). Everything up to and including the NT prefix is ignored.
    /// </summary>
    public static bool Mentions(IEnumerable<string> entries, string installRoot)
    {
        var root = installRoot.TrimEnd('\\');
        return entries.Any(entry =>
        {
            if (string.IsNullOrEmpty(entry)) return false;
            var index = entry.IndexOf(NtPrefix, StringComparison.Ordinal);
            var path = index >= 0 ? entry[(index + NtPrefix.Length)..] : entry.TrimStart('!');
            if (path.Contains('~'))
            {
                // MoveFileEx records the path as given, which may use 8.3 names.
                try { path = Path.GetFullPath(path); }
                catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException) { }
            }
            path = path.TrimEnd('\\');
            return path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase);
        });
    }
}
