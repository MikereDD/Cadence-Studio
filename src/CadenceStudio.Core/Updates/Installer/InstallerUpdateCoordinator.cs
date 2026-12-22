using System.Diagnostics;
using System.Runtime.Versioning;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>Seams used by qualification tests; production uses <see cref="CoordinatorEnvironment.Windows"/>.</summary>
[SupportedOSPlatform("windows")]
public sealed class CoordinatorEnvironment
{
    public required IInnoRegistrationStore Registration { get; init; }
    public required Func<string, ShortcutLocations> Shortcuts { get; init; }
    public required Func<string, bool> RebootPendingFor { get; init; }
    public TimeSpan ApplicationExitTimeout { get; init; } = InstallerUpdateProtocol.ApplicationExitTimeout;
    public TimeSpan SetupTimeout { get; init; } = InstallerUpdateProtocol.SetupTimeout;
    public TimeSpan HealthTimeout { get; init; } = UpdateHealthHandshake.StartupTimeout;
    public long FreeSpaceMarginBytes { get; init; } = 256L * 1024 * 1024;
    /// <summary>Observes whether any part of Setup may still be writing.</summary>
    public Func<InstallerUpdateTransaction, SetupObservation> ObserveSetup { get; init; } = SetupActivityProbe.Observe;
    public Func<string> BootIdentity { get; init; } = WindowsBootSession.Identity;
    public Func<string, long> AvailableFreeSpace { get; init; } = root => new DriveInfo(root).AvailableFreeSpace;

    /// <summary>Only one coordinator runs per Windows session. Parallel test shards use their own name.</summary>
    internal string CoordinatorMutexName { get; init; } = InstallerUpdateProtocol.CoordinatorMutexName;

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
    /// <summary>Setup (any of its processes) or Cadence is still running, or that could not be ruled out.
    /// It is never raced: the journal is unchanged and the next application start reconciles.</summary>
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
[SupportedOSPlatform("windows")]
public sealed class InstallerUpdateCoordinator(CoordinatorEnvironment environment)
{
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
            foreach (var (volume, bytes) in RequiredSpace(t.StagingRoot, installRoot, installedBytes, manifest.Installer.Size, environment.FreeSpaceMarginBytes))
            {
                var available = environment.AvailableFreeSpace(volume);
                if (available < bytes)
                    throw new IOException($"Not enough free space on {volume} for the backup and installation ({bytes / (1024 * 1024)} MiB required, {available / (1024 * 1024)} MiB available).");
            }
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
            if (environment.ObserveSetup(t) is { Activity: not SetupActivity.Quiet } other)
                throw new IOException("Another Cadence Setup may be running: " + other.Detail + ".");
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstallerStarting, "Launching authenticated Setup with fixed arguments.",
                x => x with { SetupBootIdentity = environment.BootIdentity() });
            mutated = true;
            (t, var timedOut) = RunSetup(t);
            installer.Dispose();
            // The stub's exit does not end Setup: its worker may live on. Nothing below may observe or
            // change the installation until every part of Setup is established to be gone.
            if (timedOut) return Defer(t, "Setup did not finish within the bounded time");
            if (!WaitForSetupQuiescence(t, out var active)) return Defer(t, active);

            if (environment.RebootPendingFor(installRoot))
            {
                InstallerUpdateBlock.Write(t.TransactionId, InstallerUpdateBlockKind.RebootPending,
                    "Restart Windows to finish the Cadence Studio update.", installRoot, environment.BootIdentity());
                t = InstallerTransactionStore.Transition(t, InstallerUpdateState.RebootPending,
                    "Windows reports pending file operations under the installation; completion is verified after restart.");
                return CoordinatorOutcome.RebootPending;
            }
            if (t.SetupExitCode != 0) throw new IOException($"Setup exited with code {t.SetupExitCode}.");

            // 6. Final target verification through Inno's own state and the authenticated receipt.
            VerifyInstalledTarget(t, installRoot);
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstalledVerified,
                "Registration, uninstaller, shortcuts and every receipt file match the target release.");
            RetireObsoleteFiles(t);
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
    /// repaired by a later manual Setup → left alone; anything else → restore the complete prior state.
    /// Waiting changes nothing, so the single attempt is only consumed once Setup and Cadence are gone.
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

        if (!InstallerUpdateStates.MayHaveMutated(t.State))
        {
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.Failed, "Interrupted before Setup started; installation untouched.");
            if (InstalledApplicationsExited(t.InstalledExecutable)) RelaunchApplication(t, "after recovery of an untouched installation");
            return CoordinatorOutcome.FailedUnchanged;
        }

        if (!WaitForSetupQuiescence(t, out var active)) return Defer(t, active);
        try
        {
            StopRecordedLaunch(t);
            if (!InstalledApplicationsExited(t.InstalledExecutable)) return Defer(t, "Cadence Studio is still running");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException) { return Defer(t, exception.Message); }

        if (SupersededByManualSetup(t, installRoot) is { } repairedVersion)
        {
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.Failed,
                $"Superseded: Setup {repairedVersion} was run manually and its installation verifies completely; nothing was changed.");
            RelaunchApplication(t, "after a manual Setup superseded the interrupted update");
            return CoordinatorOutcome.FailedUnchanged;
        }
        if (t.State == InstallerUpdateState.RebootPending &&
            (!WindowsBootSession.Restarted(t.SetupBootIdentity, environment.BootIdentity()) || environment.RebootPendingFor(installRoot)))
        {
            Record("Windows has not been restarted since the update.");
            return CoordinatorOutcome.RebootPending;
        }
        if (t.RecoveryAttempts >= 1)
            return FailRollback(t, "A second interruption occurred during recovery; manual repair required.",
                "An interrupted update could not be completed automatically. Reinstall Cadence Studio with Setup.");
        t = InstallerTransactionStore.Transition(t, t.State, "Recovery started for interrupted transaction.", x => x with { RecoveryAttempts = 1 });

        InstallationSnapshot? snapshot = null;
        try { snapshot = InstallationSnapshot.Load(t.BackupRoot, installRoot); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Record("Backup snapshot unavailable: " + exception.Message);
        }

        // Once a rollback has begun it is only ever completed; restoring again is idempotent.
        if (t.State is not (InstallerUpdateState.RollingBack or InstallerUpdateState.RollbackHealthPending))
        {
            if (environment.RebootPendingFor(installRoot))
            {
                InstallerUpdateBlock.Write(t.TransactionId, InstallerUpdateBlockKind.RebootPending,
                    "Restart Windows to finish the Cadence Studio update.", installRoot, environment.BootIdentity());
                InstallerTransactionStore.Transition(t, InstallerUpdateState.RebootPending, "File operations are pending a Windows restart.",
                    x => x with { RecoveryAttempts = 0, SetupBootIdentity = environment.BootIdentity() });
                return CoordinatorOutcome.RebootPending;
            }
            try
            {
                VerifyInstalledTarget(t, installRoot);
                t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstalledVerified,
                    "Recovery found the complete target installation; confirming startup health.");
                RetireObsoleteFiles(t);
                return ConfirmHealthAndCommit(t, snapshot);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                Record("Target installation incomplete: " + exception.Message);
            }
            if (snapshot is not null && InstallationUnchanged(t, snapshot))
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

        // Health is proven and recorded: from here a bookkeeping failure must never undo a good update.
        // An unrecorded Committed leaves HealthConfirmed, which the next start simply confirms again.
        t = TryTransition(t, InstallerUpdateState.Committed, "Update committed. Prior backup retained as the one known-good version.");
        Quietly("release the block of this transaction", () => InstallerUpdateBlock.ResolveConfirmed(t.TransactionId));
        Quietly("remove older backups", () => PurgeOlderBackups(t.TransactionId));
        return CoordinatorOutcome.Committed;
    }

    private CoordinatorOutcome RollBack(InstallerUpdateTransaction t, InstallationSnapshot? snapshot, string cause)
    {
        // Decide from the persisted journal (Setup PID, launched PID), never from a possibly stale copy.
        try { t = InstallerTransactionStore.Read(t.TransactionFile, t.InstallRoot, requireFresh: false); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        { Record("Using in-memory journal for rollback: " + exception.Message); }
        if (!WaitForSetupQuiescence(t, out var active)) return Defer(t, active);
        t = TryTransition(t, InstallerUpdateState.RollingBack, "Restoring the complete prior installation. Cause: " + cause);
        try
        {
            if (snapshot is null) throw new InvalidDataException("No verified backup snapshot exists for this transaction.");
            StopRecordedLaunch(t);
            if (!InstalledApplicationsExited(t.InstalledExecutable)) return Defer(t, "Cadence Studio is still running");
            var owned = SetupOwnership.From(t.TargetVersion, t.SetupLogPath, snapshot.InstallRoot);
            var kept = snapshot.Restore(t.BackupRoot, environment.Registration, owned.Receipt, owned.Shortcuts);
            InnoInstallationClassifier.Classify(environment.Registration, snapshot.InstallRoot, t.CurrentVersion);
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.RollbackHealthPending,
                $"Prior files, uninstall log, registration and shortcuts restored and verified; {kept.Count} item(s) not proven to be Setup's preserved{DescribeKept(kept)}. Waiting for {t.CurrentVersion} to confirm startup health. Cause: {cause}",
                x => x with { LaunchedProcessId = null, LaunchedProcessStartUtcTicks = null });
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            return FailRollback(t, "Backup and transaction retained for manual repair. " + failure.Message,
                "The last update could not be rolled back. Reinstall Cadence Studio with Setup.");
        }

        // Prove the restored version starts. Its own health handshake targets its own version. The journal
        // stays non-terminal until then, so an interruption here is always reconciled by the next start.
        Process? relaunched = null;
        long ticks = 0;
        try
        {
            var marker = t.HealthMarkerPath;
            if (File.Exists(marker)) File.Move(marker, Path.Combine(t.StagingRoot, $"health-target-{Guid.NewGuid():N}.json"));
            relaunched = LaunchForHealth(t, t.CurrentVersion, out ticks);
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.RollbackHealthPending,
                $"Launched restored {t.CurrentVersion} as PID {relaunched.Id}; waiting for transaction-bound health confirmation.",
                x => x with { LaunchedProcessId = relaunched.Id, LaunchedProcessStartUtcTicks = ticks });
            var expected = new UpdateHealthHandshake.HealthExpectation(t.TransactionId, t.CurrentVersion, marker,
                t.HealthToken, t.CreatedUtc, t.InstalledExecutable);
            if (!UpdateHealthHandshake.WaitForConfirmation(expected, relaunched, ticks, environment.HealthTimeout, out var error))
                throw new IOException(error);
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            if (relaunched is not null && IsRunning(relaunched))
                return StopHungRestoredVersion(t, relaunched, ticks, failure.Message);
            return FailRollback(t, "Files were restored but the prior version did not confirm health: " + failure.Message,
                "Cadence Studio was restored but did not start correctly. Reinstall it with Setup.");
        }
        finally { relaunched?.Dispose(); }

        t = TryTransition(t, InstallerUpdateState.RolledBack,
            $"Restored {t.CurrentVersion} confirmed startup health as PID {t.LaunchedProcessId}. No automatic retry. Cause: {cause}");
        Quietly("release the block of this transaction", () => InstallerUpdateBlock.ResolveConfirmed(t.TransactionId));
        return CoordinatorOutcome.RolledBack;
    }

    private static bool IsRunning(Process process)
    {
        try { return !process.HasExited; }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) { return true; }
    }

    /// <summary>
    /// The restored version is running but never confirmed its health. Its files are restored and verified, so
    /// only the process launched for this transaction is stopped, to release its locks. Stopping it proves
    /// nothing: updates are blocked, the journal stays RollbackHealthPending, and the next application start
    /// makes the one bounded recovery attempt from the retained backup.
    /// </summary>
    private CoordinatorOutcome StopHungRestoredVersion(InstallerUpdateTransaction t, Process relaunched, long startTicks, string failure)
    {
        WriteBlock(t, InstallerUpdateBlockKind.RollbackHealthUnconfirmed,
            "The previous version was restored but did not finish starting. Start Cadence Studio again; if it still does not start, reinstall it with Setup.");
        string stopped;
        try
        {
            UpdateHealthHandshake.StopForRollback(relaunched, t.InstalledExecutable, startTicks);
            stopped = $"Stopped the hung process PID {relaunched.Id} (identity matched).";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { stopped = $"PID {relaunched.Id} could not be stopped: {exception.Message}"; }
        return Defer(t, $"restored {t.CurrentVersion} did not confirm health: {failure} {stopped}");
    }

    /// <summary>
    /// The block is written before the terminal state: an interruption between the two leaves a journal that
    /// is reconciled (and blocked) again, never a terminal failure without a block.
    /// </summary>
    private CoordinatorOutcome FailRollback(InstallerUpdateTransaction t, string reason, string userMessage)
    {
        WriteBlock(t, InstallerUpdateBlockKind.RollbackFailed, userMessage);
        TryTransition(t, InstallerUpdateState.RollbackFailed, reason);
        return CoordinatorOutcome.RollbackFailed;
    }

    private void WriteBlock(InstallerUpdateTransaction t, InstallerUpdateBlockKind kind, string userMessage)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                InstallerUpdateBlock.Write(t.TransactionId, kind, userMessage, t.InstallRoot, environment.BootIdentity());
                break;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Record($"Could not write update block (attempt {attempt}): {exception.Message}");
                Thread.Sleep(200);
            }
        }
    }

    private CoordinatorOutcome Defer(InstallerUpdateTransaction t, string why)
    {
        Record($"Deferred in state {t.State}: {why}. The next application start reconciles.");
        Quietly("log the deferral", () => InstallerTransactionStore.Log(t, "Deferred: " + why));
        return CoordinatorOutcome.Deferred;
    }

    private void RetireObsoleteFiles(InstallerUpdateTransaction t)
    {
        var target = InstallReceipt.Read(t.InstallRoot);
        if (target.Retired.Count == 0) return;
        var outcome = PayloadRetirement.Apply(t.InstallRoot, target, InstallerUpdateHandoff.PriorReleaseReceipt(t));
        InstallerTransactionStore.Log(t, $"Retired {outcome.Retired.Count} obsolete file(s){DescribeKept(outcome.Retired)}; kept {outcome.Kept.Count}{DescribeKept(outcome.Kept)}.");
    }

    /// <summary>
    /// The version of a complete installation that is neither side of this transaction: only a Setup the
    /// user ran afterwards can have produced it, and restoring the backup would undo that repair.
    /// </summary>
    private string? SupersededByManualSetup(InstallerUpdateTransaction t, string installRoot)
    {
        var registered = environment.Registration.ReadUserRegistration()?
            .FirstOrDefault(v => string.Equals(v.Name, "DisplayVersion", StringComparison.OrdinalIgnoreCase))?.Data;
        if (string.IsNullOrEmpty(registered) || registered == t.CurrentVersion || registered == t.TargetVersion) return null;
        try { return InnoInstallationClassifier.Classify(environment.Registration, installRoot, registered).Version; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private bool InstallationUnchanged(InstallerUpdateTransaction t, InstallationSnapshot snapshot)
    {
        try
        {
            return snapshot.InstallationUnchanged(SetupOwnership.From(t.TargetVersion, t.SetupLogPath, t.InstallRoot).Receipt) &&
                   InstallationSnapshot.SameRegistration(environment.Registration.ReadUserRegistration() ?? [], snapshot.Registration);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Record("The installation could not be compared with the backup: " + exception.Message);
            return false;
        }
    }

    private static string DescribeKept(IReadOnlyList<string> kept) =>
        kept.Count == 0 ? string.Empty : " (" + string.Join(", ", kept.Take(20)) + (kept.Count > 20 ? ", ..." : string.Empty) + ")";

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

    private bool InstalledApplicationsExited(string executable)
    {
        var deadline = DateTime.UtcNow + environment.ApplicationExitTimeout;
        while (AnyInstalledApplicationRunning(executable))
        {
            if (DateTime.UtcNow >= deadline) return false;
            Thread.Sleep(200);
        }
        return true;
    }

    /// <summary>
    /// Bounded wait until every part of Setup is affirmatively gone. "Could not tell" counts as running.
    /// </summary>
    private bool WaitForSetupQuiescence(InstallerUpdateTransaction t, out string active)
    {
        var deadline = DateTime.UtcNow + environment.SetupTimeout;
        while (true)
        {
            var observed = environment.ObserveSetup(t);
            active = observed.Activity == SetupActivity.Unknown ? "Setup state cannot be established: " + observed.Detail : "Setup is still active: " + observed.Detail;
            if (observed.Activity == SetupActivity.Quiet) return true;
            if (DateTime.UtcNow >= deadline) return false;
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
                catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException) { }
                catch (System.ComponentModel.Win32Exception)
                {
                    // Unreadable but alive in this session: it may be the installed copy, so assume it is.
                    if (IsLiveInThisSession(process)) return true;
                }
            }
        }
        return false;
    }

    private static bool IsLiveInThisSession(Process process)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return process.SessionId == self.SessionId && !process.HasExited;
        }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    private string RegisteredInstallRoot()
    {
        var values = environment.Registration.ReadUserRegistration()
            ?? throw new InvalidDataException("No per-user Setup registration exists.");
        var appPath = values.FirstOrDefault(v => string.Equals(v.Name, "Inno Setup: App Path", StringComparison.OrdinalIgnoreCase))?.Data
            ?? throw new InvalidDataException("Setup registration has no application path.");
        return UpdateTransactionPaths.Canonical(Path.TrimEndingDirectorySeparator(appPath));
    }

    /// <summary>
    /// Free space needed per volume. The backup and Setup's new copies exist at the same time, so their
    /// needs add up when both live on one volume, which is the default layout.
    /// </summary>
    public static IReadOnlyDictionary<string, long> RequiredSpace(string stagingRoot, string installRoot, long installedBytes, long installerBytes, long marginBytes)
    {
        var needs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void Need(string path, long bytes)
        {
            var volume = Path.GetPathRoot(path)!;
            needs[volume] = checked(needs.GetValueOrDefault(volume, marginBytes) + bytes);
        }
        Need(stagingRoot, installedBytes);
        Need(installRoot, checked(installedBytes + installerBytes));
        return needs;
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

    private IDisposable AcquireCoordinatorMutex()
    {
        var mutex = new Mutex(false, environment.CoordinatorMutexName);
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

    private void Quietly(string what, Action action)
    {
        try { action(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException) { Record($"Could not {what}: {exception.Message}"); }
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
