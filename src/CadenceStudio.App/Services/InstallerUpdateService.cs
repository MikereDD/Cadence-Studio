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
    public static bool TryStartRecovery(Action<string> log)
    {
        try
        {
            var interrupted = InstallerUpdateRecovery.Find(InstallRoot);
            if (interrupted is null) return false;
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

    /// <summary>Returns the active block reason, clearing it first if the running installation verifies completely.</summary>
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
        });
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
