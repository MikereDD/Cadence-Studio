using System.Diagnostics;
using System.IO;
using CadenceStudio.Core;
using CadenceStudio.Core.Updates.Installer;

namespace CadenceStudio.App.Services;

/// <summary>
/// Application half of the protocol-4 installer-managed update: stage and verify, hand off to the
/// out-of-tree coordinator, then exit so Setup can service the installation.
/// </summary>
public static class InstallerUpdateService
{
    private static string InstallRoot => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);

    public static async Task InstallAsync(InstallerCheckResult eligible, IInstallerUpdateFeed feed)
    {
        var handoff = await InstallerUpdateHandoff.PrepareAsync(eligible, feed, new WindowsInnoRegistrationStore(), InstallRoot);
        StartRunner(handoff.RunnerExecutable, "--install-setup", handoff.Transaction.TransactionFile);
        if (System.Windows.Application.Current is App app) app.RequestExit(ShutdownTrigger.UpdateInstall);
    }

    /// <summary>
    /// Startup reconciliation. Returns true when an interrupted transaction was handed to its staged
    /// coordinator, in which case the application must exit without starting.
    /// </summary>
    public static bool TryStartRecovery(Action<string> log, Action showRestartRequired) =>
        TryStartRecovery(InstallRoot, log, showRestartRequired);

    internal static bool TryStartRecovery(string installRoot, Action<string> log, Action showRestartRequired)
    {
        try
        {
            var interrupted = InstallerUpdateRecovery.Find(installRoot);
            if (interrupted is null) return false;
            if (interrupted.State == InstallerUpdateState.RebootPending && !interrupted.RestartedSince)
            {
                // The files Windows will replace at restart are still the old ones; do not run a mixed installation.
                log("An installer update is waiting for a Windows restart.");
                // The dialog only informs. However it ends, including by failing, this start must not continue.
                try { showRestartRequired(); }
                catch (Exception exception) { log("The restart notice could not be shown: " + exception.Message); }
                return true;
            }
            log($"Interrupted installer update found in state {interrupted.State}; handing it to its staged coordinator for one recovery attempt.");
            StartRunner(interrupted.RunnerExecutable, "--recover", interrupted.TransactionFile);
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            log("Installer update recovery was not started: " + exception.Message);
            return false;
        }
    }

    /// <summary>
    /// Returns the active block reason. The block is cleared first only when there is affirmative evidence of
    /// recovery (Setup was run again, or Windows restarted and the update finished) and the installation verifies.
    /// </summary>
    public static string? RefreshBlock()
    {
        InstallerUpdateBlock.TryClear(() =>
        {
            try
            {
                InnoInstallationClassifier.Classify(new WindowsInnoRegistrationStore(), InstallRoot, ProductInfo.InformationalVersion);
                return true;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return false;
            }
        }, InstallRoot);
        return InstallerUpdateBlock.Read();
    }

    private static void StartRunner(string runner, string mode, string transactionFile)
    {
        var start = new ProcessStartInfo(runner)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(runner)!
        };
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add("--transaction");
        start.ArgumentList.Add(transactionFile);
        using var process = Process.Start(start) ?? throw new IOException("The update coordinator could not be started.");
    }
}
