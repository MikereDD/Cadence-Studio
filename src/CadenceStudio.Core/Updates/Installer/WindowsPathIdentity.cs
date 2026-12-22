namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// One identity rule for installation-relative paths in receipts, snapshots, runner inventories and
/// ownership evidence: Windows resolves names without regard to case, so "Lib/A.dll" and "lib/a.dll"
/// are the same file. An inventory that names one file twice, or names a file as the parent directory
/// of another, is ambiguous and is rejected instead of being resolved by order.
/// </summary>
public static class WindowsPathIdentity
{
    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>Copies an inventory into a case-insensitive map, rejecting ambiguous or null entries.</summary>
    public static Dictionary<string, string> Map(IEnumerable<KeyValuePair<string, string>>? entries, string what)
    {
        if (entries is null) throw new InvalidDataException(what + " is missing.");
        var map = new Dictionary<string, string>(Comparer);
        foreach (var (relative, value) in entries)
        {
            if (relative is null || value is null) throw new InvalidDataException(what + " has a null entry.");
            if (!map.TryAdd(relative, value))
                throw new InvalidDataException(what + " names the same Windows file more than once: " + relative);
        }
        foreach (var relative in map.Keys)
            foreach (var parent in Parents(relative))
                if (map.ContainsKey(parent))
                    throw new InvalidDataException(what + " uses a file as a directory: " + parent);
        return map;
    }

    /// <summary>Parent directories of a relative path, nearest first.</summary>
    public static IEnumerable<string> Parents(string relative)
    {
        for (var slash = relative.LastIndexOf('/'); slash > 0; slash = relative.LastIndexOf('/', slash - 1))
            yield return relative[..slash];
    }
}
