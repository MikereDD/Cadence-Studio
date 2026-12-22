using System.Runtime.InteropServices;
using System.Text.Json;
using CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Child process that runs the real coordinator and terminates itself, without unwinding, immediately
/// after the n-th durable write of a journal state ("State#n"): the closest repeatable equivalent of a
/// crash or power loss at that transition.
/// </summary>
internal static class CrashingCoordinator
{
    public const int KilledExitCode = 77;

    public static int Run(string configPath, string at)
    {
        if (!UpdateIsolationHarness.TryRequireInherited()) return UpdateIsolationHarness.RefusedExitCode;
        var config = JsonDocument.Parse(File.ReadAllText(configPath)).RootElement;
        string S(string name) => config.GetProperty(name).GetString()!;
        var state = Enum.Parse<InstallerUpdateState>(at.Split('#')[0]);
        var remaining = int.Parse(at.Split('#')[1], System.Globalization.CultureInfo.InvariantCulture);
        InstallerTransactionStore.TransitionPersisted = t =>
        {
            if (t.State == state && --remaining == 0) TerminateProcess(new IntPtr(-1), KilledExitCode);
        };
        var environment = new CoordinatorEnvironment
        {
            Registration = new JsonRegistrationStore(S("registrationFile")),
            Shortcuts = _ => new ShortcutLocations(S("group"), S("desktop")),
            RebootPendingFor = _ => false,
            ApplicationExitTimeout = TimeSpan.FromSeconds(10),
            SetupTimeout = TimeSpan.FromSeconds(60),
            HealthTimeout = TimeSpan.FromSeconds(20),
            FreeSpaceMarginBytes = 1024 * 1024,
            CoordinatorMutexName = S("mutex")
        };
        var coordinator = new InstallerUpdateCoordinator(environment);
        var outcome = S("mode") == "install" ? coordinator.Install(S("transactionFile")) : coordinator.Recover(S("transactionFile"));
        Console.Error.WriteLine("Finished with " + outcome);
        return 1;
    }

    [DllImport("kernel32.dll")]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
