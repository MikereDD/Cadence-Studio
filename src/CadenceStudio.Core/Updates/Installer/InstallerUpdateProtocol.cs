namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Compiled constants of the installer-managed update protocol (Typezer∅ Windows installer-update
/// profile, updater protocol 4). Nothing here is selectable by remote metadata: the manifest may only
/// repeat these values, and any difference is a rejection.
/// </summary>
public static class InstallerUpdateProtocol
{
    /// <summary>Installer-manifest schema. Distinct from the legacy ZIP release manifest (schema 3).</summary>
    public const int ManifestSchemaVersion = 4;

    /// <summary>Updater protocol implemented by this build. Protocol 4 = authenticated Inno Setup handoff.</summary>
    public const int UpdaterProtocolVersion = 4;

    /// <summary>Only package kind accepted by protocol 4.</summary>
    public const string PackageKind = "inno-setup";

    /// <summary>Only installation scope accepted by protocol 4 (Inno PrivilegesRequired=lowest).</summary>
    public const string InstallScope = "per-user";

    /// <summary>Inno Setup AppId (without braces). Fixed for the life of the product.</summary>
    public const string InnoAppId = "B63B1A23-41A9-4C5E-A4C7-AD4C82CB34E8";

    /// <summary>Per-user Inno uninstall registration key (relative to HKCU).</summary>
    public const string UninstallKeyPath =
        @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{" + InnoAppId + "}_is1";

    /// <summary>
    /// Separate discovery document. Clients at protocol 3 or older (v1.7.0, v1.8.0) only fetch
    /// <c>release-manifest.json</c>, so they can never select an installer-managed release.
    /// </summary>
    public const string ManifestFileName = "installer-manifest.json";
    public const string ManifestSignatureFileName = "installer-manifest.json.sig";

    /// <summary>Install receipt compiled into every protocol-4 Setup at packaging time.</summary>
    public const string ReceiptFileName = "cadence-install-receipt.json";

    public const string InstalledExecutableName = "CadenceStudio.exe";
    public const string UpdaterDirectoryName = "updater";
    public const string UpdaterExecutableName = "CadenceStudio.Updater.exe";

    /// <summary>Same mutex the application holds for single-instance; Setup uses it as AppMutex.</summary>
    public const string ApplicationMutexName = @"Local\CadenceStudio.SingleInstance";

    /// <summary>Only one coordinator may service an installation at a time.</summary>
    public const string CoordinatorMutexName = @"Local\CadenceStudio.InstallerUpdateCoordinator";

    /// <summary>
    /// SetupMutex names declared in installer/CadenceStudio.iss. Inno creates them for the whole Setup run
    /// (including its worker process), so their existence means a Cadence Setup is active.
    /// </summary>
    public static IReadOnlyList<string> SetupMutexNames { get; } =
        ["CadenceStudioSetup_B63B1A23", @"Global\CadenceStudioSetup_B63B1A23"];

    public const long MaximumInstallerBytes = 1024L * 1024 * 1024;
    public const int MaximumManifestBytes = 256 * 1024;
    public const int MaximumReceiptBytes = 4 * 1024 * 1024;
    public const int MaximumInstalledFiles = 20000;

    public static readonly TimeSpan ApplicationExitTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan SetupTimeout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The complete, fixed Setup argument list. The log path is the only variable and is derived from
    /// the validated transaction directory. No remote value is ever appended.
    /// <list type="bullet">
    /// <item>/NOCLOSEAPPLICATIONS: the coordinator already closed Cadence by identity; Setup must not
    /// terminate unrelated processes that hold files (a held file fails the transaction instead).</item>
    /// <item>No /DIR, /TASKS or /GROUP: Inno reuses the registered directory, tasks and group.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> SetupArguments(string logPath) =>
    [
        "/VERYSILENT",
        "/SUPPRESSMSGBOXES",
        "/NORESTART",
        "/NOCANCEL",
        "/SP-",
        "/NOCLOSEAPPLICATIONS",
        "/NORESTARTAPPLICATIONS",
        "/LOG=" + logPath
    ];

    public static string ExpectedInstallerFileName(string version, string architecture) =>
        $"CadenceStudio-{version}-{architecture}-Setup.exe";

    public static string ExpectedDownloadUrl(string version, string fileName) =>
        $"https://github.com/MikereDD/Cadence-Studio/releases/download/v{version}/{fileName}";
}
