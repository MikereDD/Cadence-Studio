// Intentional test-only source shadow of RegistryKey. The actual service source is
// compiled into this executable, without a reference to the production App DLL.
// CS0436 is suppressed ONLY in this test project; this type wins C# name resolution.
// Program verifies that this type and the service are in the same test assembly
// BEFORE invoking the service. Nothing here opens a registry hive or native handle.
namespace Microsoft.Win32;

public sealed class RegistryKey : IDisposable
{
    internal static int AccessCalls { get; private set; }
    internal static int Sets { get; private set; }
    internal static int Deletes { get; private set; }
    internal static object? StoredValue { get; private set; }
    internal static RegistryHive? OpenedHive { get; private set; }
    internal static RegistryView? OpenedView { get; private set; }
    internal static string? LastPath { get; private set; }
    internal static string? LastValueName { get; private set; }

    internal static void Reset(object? value)
    {
        AccessCalls = Sets = Deletes = 0;
        StoredValue = value;
        OpenedHive = null; OpenedView = null; LastPath = null; LastValueName = null;
    }
    public static RegistryKey OpenBaseKey(RegistryHive hive, RegistryView view)
    { AccessCalls++; OpenedHive = hive; OpenedView = view; return new RegistryKey(); }
    public RegistryKey OpenSubKey(string path, bool writable)
    { AccessCalls++; LastPath = path; return new RegistryKey(); }
    public RegistryKey CreateSubKey(string path, bool writable)
    { AccessCalls++; LastPath = path; return new RegistryKey(); }
    public object? GetValue(string name, object? defaultValue = null,
        RegistryValueOptions options = RegistryValueOptions.None)
    { AccessCalls++; LastValueName = name; return StoredValue ?? defaultValue; }
    public void SetValue(string name, object value, RegistryValueKind kind)
    { AccessCalls++; Sets++; LastValueName = name; StoredValue = value; }
    public void DeleteValue(string name, bool throwOnMissingValue)
    { AccessCalls++; Deletes++; LastValueName = name; StoredValue = null; }
    public void Flush() { AccessCalls++; }
    public void Dispose() { }
}
