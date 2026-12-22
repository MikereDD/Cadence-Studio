using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>One registry value captured exactly (name, kind, data) so it can be restored bit-for-bit.</summary>
public sealed record RegistryValueSnapshot(string Name, string Kind, string Data);

public interface IInnoRegistrationStore
{
    /// <summary>All values of the per-user Inno key, or null when the key does not exist.</summary>
    IReadOnlyList<RegistryValueSnapshot>? ReadUserRegistration();
    /// <summary>True when a machine-wide (HKLM, either view) registration of the same AppId exists.</summary>
    bool MachineRegistrationExists();
    /// <summary>Makes the per-user key hold exactly <paramref name="values"/> (adds, changes and removes values).</summary>
    void RestoreUserRegistration(IReadOnlyList<RegistryValueSnapshot> values);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsInnoRegistrationStore : IInnoRegistrationStore
{
    public IReadOnlyList<RegistryValueSnapshot>? ReadUserRegistration()
    {
        using var key = Registry.CurrentUser.OpenSubKey(InstallerUpdateProtocol.UninstallKeyPath, writable: false);
        if (key is null) return null;
        var values = new List<RegistryValueSnapshot>();
        foreach (var name in key.GetValueNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            var kind = key.GetValueKind(name);
            var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var data = kind switch
            {
                RegistryValueKind.String or RegistryValueKind.ExpandString => (string)raw!,
                RegistryValueKind.DWord => ((int)raw!).ToString(System.Globalization.CultureInfo.InvariantCulture),
                RegistryValueKind.QWord => ((long)raw!).ToString(System.Globalization.CultureInfo.InvariantCulture),
                RegistryValueKind.MultiString => string.Join('\0', (string[])raw!),
                RegistryValueKind.Binary => Convert.ToBase64String((byte[])raw!),
                _ => throw new InvalidDataException("Unsupported registry value kind in Inno registration: " + name)
            };
            values.Add(new RegistryValueSnapshot(name, kind.ToString(), data));
        }
        return values;
    }

    public bool MachineRegistrationExists()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var key = hive.OpenSubKey(InstallerUpdateProtocol.UninstallKeyPath, writable: false);
            if (key is not null) return true;
        }
        return false;
    }

    public void RestoreUserRegistration(IReadOnlyList<RegistryValueSnapshot> values)
    {
        using var key = Registry.CurrentUser.CreateSubKey(InstallerUpdateProtocol.UninstallKeyPath, writable: true)
            ?? throw new IOException("Could not open the Inno registration for restore.");
        var wanted = values.ToDictionary(v => v.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in key.GetValueNames())
            if (!wanted.ContainsKey(name)) key.DeleteValue(name, throwOnMissingValue: false);
        foreach (var value in values)
        {
            var kind = Enum.Parse<RegistryValueKind>(value.Kind);
            object data = kind switch
            {
                RegistryValueKind.String or RegistryValueKind.ExpandString => value.Data,
                RegistryValueKind.DWord => int.Parse(value.Data, System.Globalization.CultureInfo.InvariantCulture),
                RegistryValueKind.QWord => long.Parse(value.Data, System.Globalization.CultureInfo.InvariantCulture),
                RegistryValueKind.MultiString => value.Data.Split('\0'),
                RegistryValueKind.Binary => Convert.FromBase64String(value.Data),
                _ => throw new InvalidDataException("Unsupported registry value kind.")
            };
            key.SetValue(value.Name, data, kind);
        }
    }
}

/// <summary>A per-user Inno installation of Cadence that is safe to service automatically.</summary>
public sealed record InnoInstallation(
    string InstallRoot,
    string Version,
    string UninstallerPath,
    string IconGroup,
    IReadOnlyList<RegistryValueSnapshot> Registration,
    InstallReceipt Receipt);

/// <summary>
/// Classifies the running installation before any change. Only an unambiguous, coherent per-user Inno
/// installation of the exact running version, at the exact running root, with a matching uninstaller
/// and a fully verifying install receipt, is eligible for automatic servicing. Anything else (portable,
/// machine-wide, redirected, damaged, mixed or profile-overlapping) is refused without mutation.
/// </summary>
public static class InnoInstallationClassifier
{
    private static readonly Regex UninstallerName = new(@"^unins[0-9]{3}\.exe$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static bool IsUninstallerName(string relative) => UninstallerName.IsMatch(relative);

    public static InnoInstallation Classify(IInnoRegistrationStore store, string runningInstallRoot, string runningVersion,
        string? expectedReceiptVersion = null)
    {
        var root = UpdateTransactionPaths.Canonical(Path.TrimEndingDirectorySeparator(runningInstallRoot));
        if (store.MachineRegistrationExists())
            throw new InvalidDataException("A machine-wide Cadence registration also exists; the installation is ambiguous.");
        var values = store.ReadUserRegistration()
            ?? throw new InvalidDataException("No per-user Setup registration exists; portable or unregistered copies are updated manually.");
        string Value(string name) =>
            values.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)) is { } v &&
            v.Kind is "String" or "ExpandString" && !string.IsNullOrWhiteSpace(v.Data)
                ? v.Data
                : throw new InvalidDataException("Setup registration is missing " + name + ".");

        var appPath = UpdateTransactionPaths.Canonical(Path.TrimEndingDirectorySeparator(Value("Inno Setup: App Path")));
        var installLocation = UpdateTransactionPaths.Canonical(Path.TrimEndingDirectorySeparator(Value("InstallLocation")));
        if (!UpdateTransactionPaths.Same(appPath, root) || !UpdateTransactionPaths.Same(installLocation, root))
            throw new InvalidDataException("Setup registration names a different installation directory than the running copy.");
        if (Value("DisplayVersion") != runningVersion)
            throw new InvalidDataException("Setup registration version does not match the running version.");

        var profile = UpdateTransactionPaths.Canonical(UpdateStorageLocation.Current.ProfileRoot);
        if (UpdateTransactionPaths.Same(root, profile) || UpdateTransactionPaths.Within(root, profile) ||
            UpdateTransactionPaths.Within(profile, root))
            throw new InvalidDataException("Installation directory overlaps the user profile data root.");

        var uninstallString = Value("UninstallString").Trim();
        if (uninstallString.Length < 3 || uninstallString[0] != '"' || uninstallString[^1] != '"' ||
            uninstallString[1..^1].Contains('"'))
            throw new InvalidDataException("Setup registration uninstall command is not a single quoted path.");
        var uninstaller = UpdateTransactionPaths.Canonical(uninstallString[1..^1]);
        if (!UpdateTransactionPaths.Same(Path.GetDirectoryName(uninstaller)!, root) ||
            !UninstallerName.IsMatch(Path.GetFileName(uninstaller)) || !File.Exists(uninstaller) ||
            !File.Exists(Path.ChangeExtension(uninstaller, ".dat")))
            throw new InvalidDataException("Setup uninstaller or its uninstall log is missing or outside the installation.");

        var group = Value("Inno Setup: Icon Group");
        if (group.IndexOfAny(['\\', '/', ':']) >= 0 || group.Trim() != group || group is "." or "..")
            throw new InvalidDataException("Setup registration icon group is not a simple name.");

        if (!File.Exists(Path.Combine(root, InstallerUpdateProtocol.ReceiptFileName)))
            throw new InvalidDataException("No install receipt: this copy was installed by a pre-protocol-4 Setup and is migrated by running the bridge Setup manually.");
        var receipt = InstallReceipt.Read(root);
        if (receipt.Version != (expectedReceiptVersion ?? runningVersion) || receipt.Architecture != UpdateMaterials.Architecture)
            throw new InvalidDataException("Install receipt does not describe the running version.");
        receipt.VerifyInstalled(root);
        return new InnoInstallation(root, runningVersion, uninstaller, group, values, receipt);
    }
}
