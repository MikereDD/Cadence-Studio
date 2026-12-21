using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>Seams used by qualification tests; production uses <see cref="CoordinatorEnvironment.Windows"/>.</summary>
public sealed class CoordinatorEnvironment
{
    public required IInnoRegistrationStore Registration { get; init; }
    public required Func<string, ShortcutLocations> Shortcuts { get; init; }
    public required Func<string, bool> RebootPendingFor { get; init; }
    public TimeSpan ApplicationExitTimeout { get; init; } = InstallerUpdateProtocol.ApplicationExitTimeout;
    public TimeSpan SetupTimeout { get; init; } = InstallerUpdateProtocol.SetupTimeout;
    public TimeSpan HealthTimeout { get; init; } = UpdateHealthHandshake.StartupTimeout;
    public long FreeSpaceMarginBytes { get; init; } = 256L * 1024 * 1024;

    [SupportedOSPlatform("windows")]
    public static CoordinatorEnvironment Windows() => new()
    {
        Registration = new WindowsInnoRegistrationStore(),
        Shortcuts = ShortcutLocations.ForUser,
        RebootPendingFor = PendingRenames.Mentions
    };
}

public enum CoordinatorOutcome
{
    Committed,
    FailedUnchanged,
    RolledBack,
    RollbackFailed,
    RebootPending,
    /// <summary>Setup outlived its bound. It is never raced: the journal stays InstallerRunning and the
    /// next application start reconciles once Setup has exited.</summary>
    Deferred,
    Rejected,
    NothingToDo
}

/// <summary>
/// The single writer for an installer-managed update. It owns the transaction lock, independent
/// re-authentication, the journal, the complete-state backup and recovery. Setup (Inno) alone writes
/// the installed payload, registration, shortcuts and uninstall state. The application owns consent,
/// discovery and the startup-health confirmation.
/// </summary>
public sealed class InstallerUpdateCoordinator(CoordinatorEnvironment environment)
{
    private static readonly Regex InnoTemporary = new(@"^is-[A-Z0-9]{5,16}\.tmp$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public List<string> Trace { get; } = [];

    // ---------------------------------------------------------------- install

    public CoordinatorOutcome Install(string transactionFile)
    {
        using var coordinatorMutex = AcquireCoordinatorMutex();
        var installRoot = RegisteredInstallRoot();
        var t = InstallerTransactionStore.Read(transactionFile, installRoot);
        using var lease = InstallerTransactionStore.AcquireLock(t);
        t = InstallerTransactionStore.Read(transactionFile, installRoot);
        if (t.State != InstallerUpdateState.MaterialsVerified)
            throw new InvalidDataException($"Transaction is {t.State}; only MaterialsVerified handoffs are installed. Completed or replayed handoffs are never re-run.");

        var mutated = false;
        InstallationSnapshot? snapshot = null;
        try
        {
            // 1. Classify the actual installation and independently re-authenticate everything.
            var installation = InnoInstallationClassifier.Classify(environment.Registration, installRoot, t.CurrentVersion);
            var manifest = Reauthenticate(t);
            using var installer = InstallerMaterials.OpenVerified(t.InstallerPath, t.InstallerSignaturePath, manifest.Installer);
            Record($"Installer re-verified: {manifest.Installer.FileName} {manifest.Installer.Size} bytes sha256 {manifest.Installer.Sha256}.");

            // 2. Quiescence: the exact originating Cadence process must exit; nothing is ever killed here.
            WaitForApplicationExit(t);
            if (AnyInstalledApplicationRunning(t.InstalledExecutable))
                throw new IOException("Another Cadence Studio process is running from the installation.");
            installation = InnoInstallationClassifier.Classify(environment.Registration, installRoot, t.CurrentVersion);

            // 3. Preflight: free space for the complete backup and for Setup.
            var installedBytes = InstallationSnapshot.MeasureBytes(installRoot);
            RequireFreeSpace(t.StagingRoot, installedBytes + environment.FreeSpaceMarginBytes, "backup");
            RequireFreeSpace(installRoot, installedBytes + manifest.Installer.Size + environment.FreeSpaceMarginBytes, "installation");
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.Preflighted,
                $"Registration, receipt ({installation.Receipt.Files.Count} files), manifest sequence {t.ManifestSequence}, installer and quiescence verified.");

            // 4. Complete prior state: files, uninstall log, registration, shortcuts.
            snapshot = InstallationSnapshot.Capture(installRoot, t.BackupRoot, installation.Registration,
                environment.Shortcuts(installation.IconGroup));
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.BackupReady,
                $"Backed up {snapshot.Files.Count} files, {snapshot.Registration.Count} registration values and {snapshot.Shortcuts.Count} shortcuts.");

            // 5. Final recheck while the verified installer handle is still held, then hand off to Setup.
            using (InstallerMaterials.OpenVerified(t.InstallerPath, t.InstallerSignaturePath, manifest.Installer)) { }
            if (AnyInstalledApplicationRunning(t.InstalledExecutable)) throw new IOException("Cadence Studio started during preparation.");
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstallerStarting, "Launching authenticated Setup with fixed arguments.");
            mutated = true;
            (t, var timedOut) = RunSetup(t);
            installer.Dispose();
            if (timedOut)
            {
                // Never race a live Setup: leave the journal at InstallerRunning; the next application
                // start reconciles once the recorded Setup process has exited.
                Record("Setup did not finish within the bounded time; deferred to recovery.");
                InstallerTransactionStore.Log(t, "Deferred: Setup still running after the bounded wait.");
                return CoordinatorOutcome.Deferred;
            }

            if (environment.RebootPendingFor(installRoot))
            {
                t = InstallerTransactionStore.Transition(t, InstallerUpdateState.RebootPending,
                    "Windows reports pending file operations under the installation; completion is verified after restart.");
                InstallerUpdateBlock.Write(t.TransactionId, "Restart Windows to finish the Cadence Studio update.");
                return CoordinatorOutcome.RebootPending;
            }
            if (t.SetupExitCode != 0) throw new IOException($"Setup exited with code {t.SetupExitCode}.");

            // 6. Final target verification through Inno's own state and the authenticated receipt.
            VerifyInstalledTarget(t, installRoot);
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstalledVerified,
                "Registration, uninstaller, shortcuts and every receipt file match the target release.");
            return ConfirmHealthAndCommit(t, snapshot);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Record("Failure: " + failure.Message);
            if (!mutated)
            {
                t = TryTransition(t, InstallerUpdateState.Failed, "Installation untouched. " + failure.Message);
                RelaunchApplication(t, "after a pre-installation refusal");
                return CoordinatorOutcome.FailedUnchanged;
            }
            return RollBack(t, snapshot, failure.Message);
        }
    }

    // ---------------------------------------------------------------- recovery

    /// <summary>
    /// Reconciles an interrupted transaction exactly once. Never races a live Setup, never blindly reruns
    /// Setup; decides from the actual installation: complete target → health; untouched → Failed;
    /// anything else → restore the complete prior state.
    /// </summary>
    public CoordinatorOutcome Recover(string transactionFile)
    {
        using var coordinatorMutex = AcquireCoordinatorMutex();
        var (_, peekRoot) = InstallerTransactionStore.Peek(transactionFile);
        var installRoot = UpdateTransactionPaths.Canonical(peekRoot ?? throw new InvalidDataException("Transaction has no installation root."));
        var t = InstallerTransactionStore.Read(transactionFile, installRoot, requireFresh: false);
        using var lease = InstallerTransactionStore.AcquireLock(t);
        t = InstallerTransactionStore.Read(transactionFile, installRoot, requireFresh: false);
        if (InstallerUpdateStates.IsTerminal(t.State)) return CoordinatorOutcome.NothingToDo;
        if (t.RecoveryAttempts >= 1)
        {
            t = TryTransition(t, InstallerUpdateState.RollbackFailed, "A second interruption occurred during recovery; manual repair required.");
            InstallerUpdateBlock.Write(t.TransactionId, "An interrupted update could not be completed automatically. Reinstall Cadence Studio with Setup.");
            return CoordinatorOutcome.RollbackFailed;
        }
        t = InstallerTransactionStore.Transition(t, t.State, "Recovery started for interrupted transaction.", x => x with { RecoveryAttempts = 1 });

        if (!InstallerUpdateStates.MayHaveMutated(t.State))
        {
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.Failed, "Interrupted before Setup started; installation untouched.");
            WaitForAllInstalledApplicationsToExit(t.InstalledExecutable);
            RelaunchApplication(t, "after recovery of an untouched installation");
            return CoordinatorOutcome.FailedUnchanged;
        }

        WaitForRecordedSetupExit(t);
        StopRecordedLaunch(t);
        WaitForAllInstalledApplicationsToExit(t.InstalledExecutable);
        InstallationSnapshot? snapshot = null;
        try { snapshot = InstallationSnapshot.Load(t.BackupRoot, installRoot); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Record("Backup snapshot unavailable: " + exception.Message);
        }

        if (t.State != InstallerUpdateState.RollingBack)
        {
            if (environment.RebootPendingFor(installRoot))
            {
                InstallerTransactionStore.Transition(t, InstallerUpdateState.RebootPending, "File operations are still pending a Windows restart.",
                    x => x with { RecoveryAttempts = 0 });
                return CoordinatorOutcome.RebootPending;
            }
            try
            {
                VerifyInstalledTarget(t, installRoot);
                t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstalledVerified,
                    "Recovery found the complete target installation; confirming startup health.");
                return ConfirmHealthAndCommit(t, snapshot);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Record("Target installation incomplete: " + exception.Message);
            }
            if (snapshot is not null && snapshot.InstallationUnchanged(ReadReceiptOrNull(installRoot)) &&
                InstallationSnapshot.SameRegistration(environment.Registration.ReadUserRegistration() ?? [], snapshot.Registration))
            {
                t = InstallerTransactionStore.Transition(t, InstallerUpdateState.Failed, "Recovery found the installation unchanged.");
                RelaunchApplication(t, "after recovery found the installation unchanged");
                return CoordinatorOutcome.FailedUnchanged;
            }
        }
        return RollBack(t, snapshot, "Interrupted transaction recovery.");
    }

    // ---------------------------------------------------------------- steps

    private InstallerReleaseManifest Reauthenticate(InstallerUpdateTransaction t)
    {
        var manifestBytes = ReadBounded(t.ManifestPath, InstallerUpdateProtocol.MaximumManifestBytes);
        var signature = ReadBounded(t.ManifestSignaturePath, ReleaseManifestAuthentication.MaximumSignatureBytes);
        ReleaseManifestAuthentication.VerifyExact(manifestBytes, signature);
        var hash = InstallerMaterials.Sha256(manifestBytes);
        if (hash != t.ManifestSha256) throw new InvalidDataException("Staged manifest differs from the one the application authenticated.");
        var manifest = InstallerReleaseManifest.Parse(manifestBytes);
        if (manifest.ManifestSequence != t.ManifestSequence || manifest.Version != t.TargetVersion)
            throw new InvalidDataException("Staged manifest identity differs from the transaction.");
        var selection = InstallerManifestValidator.Validate(manifest, UpdateMaterials.Architecture, t.CurrentVersion);
        if (selection.Eligibility != InstallerEligibility.Eligible)
            throw new InvalidDataException("Release is no longer eligible: " + selection.Eligibility);
        // Stale handoff: the trusted high-water mark must still be exactly this manifest.
        var current = new ManifestReplayStateStore().Current()
            ?? throw new InvalidDataException("No trusted manifest state exists for this handoff.");
        if (current.Sequence != manifest.ManifestSequence || current.Sha256 != hash)
            throw new InvalidDataException("A newer or different manifest has been trusted since this handoff; refusing a stale transaction.");
        return manifest;
    }

    private (InstallerUpdateTransaction, bool TimedOut) RunSetup(InstallerUpdateTransaction t)
    {
        var start = new ProcessStartInfo(t.InstallerPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = t.StagingRoot
        };
        foreach (var argument in InstallerUpdateProtocol.SetupArguments(t.SetupLogPath)) start.ArgumentList.Add(argument);
        start.Environment.Remove(UpdateHealthHandshake.TokenEnvironmentVariable);
        using var setup = Process.Start(start) ?? throw new IOException("Setup could not be started.");
        long startTicks;
        try { startTicks = setup.StartTime.ToUniversalTime().Ticks; }
        catch (InvalidOperationException) { startTicks = DateTime.UtcNow.Ticks; }
        t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstallerRunning, $"Setup running as PID {setup.Id}.",
            x => x with { SetupProcessId = setup.Id, SetupProcessStartUtcTicks = startTicks });
        if (!setup.WaitForExit(environment.SetupTimeout)) return (t, true);
        var exitCode = setup.ExitCode;
        return (InstallerTransactionStore.Transition(t, InstallerUpdateState.InstallerExited, $"Setup exited with code {exitCode}.",
            x => x with { SetupExitCode = exitCode }), false);
    }

    private void VerifyInstalledTarget(InstallerUpdateTransaction t, string installRoot)
    {
        var installation = InnoInstallationClassifier.Classify(environment.Registration, installRoot, t.TargetVersion);
        var links = environment.Shortcuts(installation.IconGroup);
        var expectedGroupLink = Path.Combine(links.GroupDirectory, "Cadence Studio.lnk");
        if (!File.Exists(expectedGroupLink)) throw new InvalidDataException("Setup did not maintain the Start menu shortcut.");
        if (!File.Exists(t.InstalledExecutable)) throw new InvalidDataException("Installed executable is missing.");
    }

    private CoordinatorOutcome ConfirmHealthAndCommit(InstallerUpdateTransaction t, InstallationSnapshot? snapshot)
    {
        Process? launched = null;
        try
        {
            if (File.Exists(t.HealthMarkerPath))
                File.Move(t.HealthMarkerPath, Path.Combine(t.StagingRoot, $"health-stale-{Guid.NewGuid():N}.json"));
            launched = LaunchForHealth(t, t.TargetVersion, out var startTicks);
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.HealthPending,
                $"Launched installed {t.TargetVersion} as PID {launched.Id}; waiting for transaction-bound health confirmation.",
                x => x with { LaunchedProcessId = launched.Id, LaunchedProcessStartUtcTicks = startTicks });
            var expected = new UpdateHealthHandshake.HealthExpectation(t.TransactionId, t.TargetVersion, t.HealthMarkerPath,
                t.HealthToken, t.CreatedUtc, t.InstalledExecutable);
            if (!UpdateHealthHandshake.WaitForConfirmation(expected, launched, startTicks, environment.HealthTimeout, out var error))
                throw new IOException(error);
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.HealthConfirmed, $"PID {launched.Id} confirmed startup health for {t.TargetVersion}.");
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.Committed, "Update committed. Prior backup retained as the one known-good version.");
            PurgeOlderBackups(t.TransactionId);
            return CoordinatorOutcome.Committed;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            Record("Health failure: " + failure.Message);
            if (launched is not null && t.LaunchedProcessStartUtcTicks is long ticks)
            {
                try { UpdateHealthHandshake.StopForRollback(launched, t.InstalledExecutable, ticks); }
                catch (Exception stop) when (stop is IOException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
                { Record("Could not stop launched process: " + stop.Message); }
            }
            return RollBack(t, snapshot, failure.Message);
        }
        finally { launched?.Dispose(); }
    }

    private CoordinatorOutcome RollBack(InstallerUpdateTransaction t, InstallationSnapshot? snapshot, string cause)
    {
        // Decide from the persisted journal (Setup PID, launched PID), never from a possibly stale copy.
        try { t = InstallerTransactionStore.Read(t.TransactionFile, t.InstallRoot, requireFresh: false); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        { Record("Using in-memory journal for rollback: " + exception.Message); }
        t = TryTransition(t, InstallerUpdateState.RollingBack, "Restoring the complete prior installation. Cause: " + cause);
        try
        {
            if (snapshot is null) throw new InvalidDataException("No verified backup snapshot exists for this transaction.");
            WaitForRecordedSetupExit(t);
            StopRecordedLaunch(t);
            WaitForAllInstalledApplicationsToExit(t.InstalledExecutable);
            var owned = SetupOwnedReceipt(t, snapshot.InstallRoot);
            var kept = snapshot.Restore(t.BackupRoot, environment.Registration, owned);
            InnoInstallationClassifier.Classify(environment.Registration, snapshot.InstallRoot, t.CurrentVersion);
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.RolledBack,
                $"Prior files, uninstall log, registration and shortcuts restored and verified; {kept.Count} foreign file(s) preserved{DescribeKept(kept)}. No automatic retry. Cause: {cause}");
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            TryTransition(t, InstallerUpdateState.RollbackFailed, "Backup and transaction retained for manual repair. " + failure.Message);
            TryBlock(t.TransactionId, "The last update could not be rolled back. Reinstall Cadence Studio with Setup.");
            return CoordinatorOutcome.RollbackFailed;
        }

        // Prove the restored version starts. Its own health handshake targets its own version.
        Process? relaunched = null;
        try
        {
            var marker = t.HealthMarkerPath;
            if (File.Exists(marker)) File.Move(marker, Path.Combine(t.StagingRoot, $"health-target-{Guid.NewGuid():N}.json"));
            relaunched = LaunchForHealth(t, t.CurrentVersion, out var ticks);
            var expected = new UpdateHealthHandshake.HealthExpectation(t.TransactionId, t.CurrentVersion, marker,
                t.HealthToken, t.CreatedUtc, t.InstalledExecutable);
            if (!UpdateHealthHandshake.WaitForConfirmation(expected, relaunched, ticks, environment.HealthTimeout, out var error))
                throw new IOException(error);
            InstallerTransactionStore.Log(t, $"Restored {t.CurrentVersion} confirmed startup health as PID {relaunched.Id}.");
            return CoordinatorOutcome.RolledBack;
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            TryTransition(t, InstallerUpdateState.RollbackFailed, "Files were restored but the prior version did not confirm health: " + failure.Message);
            TryBlock(t.TransactionId, "Cadence Studio was restored but did not start correctly. Reinstall it with Setup.");
            return CoordinatorOutcome.RollbackFailed;
        }
        finally { relaunched?.Dispose(); }
    }

    private static string DescribeKept(IReadOnlyList<string> kept) =>
        kept.Count == 0 ? string.Empty : " (" + string.Join(", ", kept.Take(20)) + (kept.Count > 20 ? ", ..." : string.Empty) + ")";

    /// <summary>Ownership evidence for files the newer Setup introduced: its receipt (if it landed) plus every
    /// destination Setup itself logged, plus Inno temporary files.</summary>
    private static InstallReceipt SetupOwnedReceipt(InstallerUpdateTransaction t, string installRoot)
    {
        var owned = new InstallReceipt { FormatVersion = 1, Version = t.TargetVersion };
        var receipt = ReadReceiptOrNull(installRoot);
        if (receipt is not null && receipt.Version == t.TargetVersion)
            foreach (var key in receipt.Files.Keys) owned.Files[key] = string.Empty;
        if (File.Exists(t.SetupLogPath))
        {
            foreach (var line in File.ReadLines(t.SetupLogPath).Take(200_000))
            {
                var index = line.IndexOf("Dest filename: ", StringComparison.Ordinal);
                if (index < 0) continue;
                var path = line[(index + "Dest filename: ".Length)..].Trim();
                try
                {
                    var full = UpdateTransactionPaths.Canonical(path);
                    if (UpdateTransactionPaths.Within(full, installRoot))
                        owned.Files[Path.GetRelativePath(installRoot, full).Replace('\\', '/')] = string.Empty;
                }
                catch (Exception exception) when (exception is InvalidDataException or ArgumentException or IOException) { }
            }
        }
        foreach (var file in Directory.EnumerateFiles(installRoot, "is-*.tmp", SearchOption.AllDirectories))
            if (InnoTemporary.IsMatch(Path.GetFileName(file)))
                owned.Files[Path.GetRelativePath(installRoot, file).Replace('\\', '/')] = string.Empty;
        return owned;
    }

    private static InstallReceipt? ReadReceiptOrNull(string installRoot)
    {
        try { return InstallReceipt.Read(installRoot); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private Process LaunchForHealth(InstallerUpdateTransaction t, string version, out long startTicks)
    {
        UpdateTransactionPaths.Canonical(t.InstalledExecutable);
        var start = new ProcessStartInfo(t.InstalledExecutable) { UseShellExecute = false, WorkingDirectory = t.InstallRoot };
        start.ArgumentList.Add("--update-health");
        start.ArgumentList.Add("--transaction-id");
        start.ArgumentList.Add(t.TransactionId);
        start.ArgumentList.Add("--target-version");
        start.ArgumentList.Add(version);
        start.ArgumentList.Add("--health-marker");
        start.ArgumentList.Add(t.HealthMarkerPath);
        start.Environment[UpdateHealthHandshake.TokenEnvironmentVariable] = t.HealthToken;
        var process = Process.Start(start) ?? throw new IOException("Could not launch Cadence Studio.");
        startTicks = process.StartTime.ToUniversalTime().Ticks;
        return process;
    }

    private void RelaunchApplication(InstallerUpdateTransaction t, string why)
    {
        try
        {
            if (!File.Exists(t.InstalledExecutable) || AnyInstalledApplicationRunning(t.InstalledExecutable)) return;
            using var process = Process.Start(new ProcessStartInfo(t.InstalledExecutable) { UseShellExecute = false, WorkingDirectory = t.InstallRoot });
            Record($"Relaunched Cadence Studio {why}.");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Record("Could not relaunch Cadence Studio: " + exception.Message);
        }
    }

    private void WaitForApplicationExit(InstallerUpdateTransaction t)
    {
        var deadline = DateTime.UtcNow + environment.ApplicationExitTimeout;
        while (!IsClosed(t.ProcessId, t.ProcessStartUtcTicks, t.InstalledExecutable))
        {
            if (DateTime.UtcNow >= deadline) throw new IOException("Cadence Studio did not exit within the bounded time.");
            Thread.Sleep(100);
        }
    }

    private void WaitForAllInstalledApplicationsToExit(string executable)
    {
        var deadline = DateTime.UtcNow + environment.ApplicationExitTimeout;
        while (AnyInstalledApplicationRunning(executable))
        {
            if (DateTime.UtcNow >= deadline) throw new IOException("Cadence Studio is still running; recovery will not race it.");
            Thread.Sleep(200);
        }
    }

    private void WaitForRecordedSetupExit(InstallerUpdateTransaction t)
    {
        if (t.SetupProcessId is not int pid || t.SetupProcessStartUtcTicks is not long ticks) return;
        var deadline = DateTime.UtcNow + environment.SetupTimeout;
        while (true)
        {
            Process process;
            try { process = Process.GetProcessById(pid); }
            catch (ArgumentException) { return; }
            using (process)
            {
                try
                {
                    if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != ticks) return;
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { return; }
            }
            if (DateTime.UtcNow >= deadline) throw new IOException("Setup from the interrupted transaction is still running.");
            Thread.Sleep(250);
        }
    }

    private void StopRecordedLaunch(InstallerUpdateTransaction t)
    {
        if (t.LaunchedProcessId is not int pid || t.LaunchedProcessStartUtcTicks is not long ticks) return;
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        {
            try
            {
                if (process.HasExited || process.StartTime.ToUniversalTime().Ticks != ticks) return;
                UpdateHealthHandshake.StopForRollback(process, t.InstalledExecutable, ticks);
                Record($"Stopped the update-launched process PID {pid} (identity matched).");
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    internal static bool IsClosed(int pid, long startTicks, string executable)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return true; }
        using (process)
        {
            try
            {
                if (process.HasExited) return true;
                if (process.StartTime.ToUniversalTime().Ticks != startTicks) return true; // PID reused by another process
                if (!UpdateTransactionPaths.Same(ProcessImage.PathOf(process), executable))
                    throw new InvalidDataException("Process identity conflicts with the transaction.");
                return false;
            }
            catch (InvalidOperationException) { return true; }
            catch (System.ComponentModel.Win32Exception) when (process.HasExited) { return true; }
        }
    }

    public static bool AnyInstalledApplicationRunning(string executable)
    {
        var name = Path.GetFileNameWithoutExtension(executable);
        foreach (var process in Process.GetProcessesByName(name))
        {
            using (process)
            {
                try
                {
                    if (!process.HasExited && UpdateTransactionPaths.Same(ProcessImage.PathOf(process), executable)) return true;
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or InvalidDataException) { }
            }
        }
        return false;
    }

    private string RegisteredInstallRoot()
    {
        var values = environment.Registration.ReadUserRegistration()
            ?? throw new InvalidDataException("No per-user Setup registration exists.");
        var appPath = values.FirstOrDefault(v => string.Equals(v.Name, "Inno Setup: App Path", StringComparison.OrdinalIgnoreCase))?.Data
            ?? throw new InvalidDataException("Setup registration has no application path.");
        return UpdateTransactionPaths.Canonical(Path.TrimEndingDirectorySeparator(appPath));
    }

    private static void RequireFreeSpace(string path, long bytes, string label)
    {
        var drive = new DriveInfo(Path.GetPathRoot(path)!);
        if (drive.AvailableFreeSpace < bytes)
            throw new IOException($"Not enough free space for the {label} ({bytes / (1024 * 1024)} MiB required).");
    }

    private void PurgeOlderBackups(string keepTransactionId)
    {
        var root = UpdateTransactionPaths.UpdatesRoot;
        foreach (var directory in Directory.EnumerateDirectories(root).Take(512))
        {
            var id = Path.GetFileName(directory);
            if (id == keepTransactionId || !Guid.TryParseExact(id, "N", out _)) continue;
            try
            {
                var file = Path.Combine(directory, "transaction.json");
                if (!File.Exists(file) || InstallerTransactionStore.Peek(file).Format != InstallerUpdateTransaction.CurrentFormatVersion) continue;
                var (_, installRoot) = InstallerTransactionStore.Peek(file);
                var other = InstallerTransactionStore.Read(file, installRoot!, requireFresh: false);
                if (!InstallerUpdateStates.IsTerminal(other.State) || !Directory.Exists(other.BackupRoot)) continue;
                using var lease = InstallerTransactionStore.AcquireLock(other);
                SafeDelete.Tree(other.BackupRoot, other.StagingRoot);
                Record("Removed older backup " + other.TransactionId);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
    }

    private static byte[] ReadBounded(string path, int maximum)
    {
        UpdateTransactionPaths.Canonical(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 || stream.Length > maximum) throw new InvalidDataException("Staged metadata size is invalid.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static IDisposable AcquireCoordinatorMutex()
    {
        var mutex = new Mutex(false, InstallerUpdateProtocol.CoordinatorMutexName);
        try
        {
            if (!mutex.WaitOne(TimeSpan.FromSeconds(5)))
            {
                mutex.Dispose();
                throw new IOException("Another update coordinator is active.");
            }
        }
        catch (AbandonedMutexException) { }
        return new OwnedMutex(mutex);
    }

    private sealed class OwnedMutex(Mutex inner) : IDisposable
    {
        public void Dispose()
        {
            try { inner.ReleaseMutex(); } catch (ApplicationException) { }
            inner.Dispose();
        }
    }

    private InstallerUpdateTransaction TryTransition(InstallerUpdateTransaction t, InstallerUpdateState state, string reason)
    {
        try { return InstallerTransactionStore.Transition(t, state, reason); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Record($"Could not persist {state}: {exception.Message}");
            return t with { State = state, Reason = reason };
        }
    }

    private void TryBlock(string transactionId, string reason)
    {
        try { InstallerUpdateBlock.Write(transactionId, reason); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { Record("Could not write update block: " + exception.Message); }
    }

    private void Record(string message)
    {
        Trace.Add($"{DateTimeOffset.UtcNow:O} {message}");
        Console.Error.WriteLine(message);
    }
}

/// <summary>Deletes a directory tree this code created, refusing reparse points and anything outside the expected parent.</summary>
public static class SafeDelete
{
    public static void Tree(string directory, string mustBeWithin)
    {
        directory = UpdateTransactionPaths.Canonical(directory);
        if (!UpdateTransactionPaths.Within(directory, mustBeWithin)) throw new InvalidDataException("Refusing to delete outside the owned root.");
        Remove(directory);
        static void Remove(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Refusing to traverse a reparse point.");
            foreach (var file in Directory.GetFiles(path))
            {
                UpdateTransactionPaths.Canonical(file);
                File.SetAttributes(file, FileAttributes.Normal);
                File.Delete(file);
            }
            foreach (var child in Directory.GetDirectories(path)) Remove(child);
            Directory.Delete(path, recursive: false);
        }
    }
}

/// <summary>Reads Windows' pending rename list (readable by standard users).</summary>
[SupportedOSPlatform("windows")]
public static class PendingRenames
{
    public static bool Mentions(string installRoot)
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager", false);
        if (key?.GetValue("PendingFileRenameOperations") is not string[] entries) return false;
        var prefix = installRoot.TrimEnd('\\') + "\\";
        return entries.Any(e => e.Replace(@"\??\", string.Empty, StringComparison.Ordinal)
            .StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}
