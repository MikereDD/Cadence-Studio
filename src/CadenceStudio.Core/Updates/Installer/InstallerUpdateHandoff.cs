using System.Diagnostics;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Application side of an installer-managed update: consent has been given by the caller. Classifies
/// the installation, stages and verifies the exact Setup bytes, copies the receipt-verified updater
/// out of the installation tree, and returns the runner to launch. The application then exits; the
/// runner (coordinator) re-verifies everything independently.
/// </summary>
public static class InstallerUpdateHandoff
{
    public sealed record Handoff(InstallerUpdateTransaction Transaction, string RunnerExecutable);

    public static async Task<Handoff> PrepareAsync(
        InstallerCheckResult check,
        IInstallerUpdateFeed feed,
        IInnoRegistrationStore registration,
        string installRoot,
        CancellationToken cancellationToken = default)
    {
        if (check.State != InstallerCheckState.UpdateAvailable || check.Selection is null ||
            check.ManifestBytes is null || check.ManifestSignature is null)
            throw new InvalidDataException("Check for an eligible update first.");
        if (InstallerUpdateBlock.Read() is { } blocked) throw new InvalidDataException("Automatic updates are blocked: " + blocked);

        installRoot = UpdateTransactionPaths.Canonical(Path.TrimEndingDirectorySeparator(installRoot));
        var (pid, startTicks) = InstallerTransactionStore.CurrentProcessIdentity();
        using (var self = Process.GetCurrentProcess())
        {
            if (!UpdateTransactionPaths.Same(ProcessImage.PathOf(self), Path.Combine(installRoot, InstallerUpdateProtocol.InstalledExecutableName)))
                throw new InvalidDataException("The handoff must originate in the installed Cadence executable.");
        }

        // Re-authenticate the exact bytes being handed off; never trust the in-memory selection alone.
        ReleaseManifestAuthentication.VerifyExact(check.ManifestBytes, check.ManifestSignature);
        var manifest = InstallerReleaseManifest.Parse(check.ManifestBytes);
        if (InstallerManifestValidator.Validate(manifest, UpdateMaterials.Architecture, ProductInfo.InformationalVersion).Eligibility
            != InstallerEligibility.Eligible)
            throw new InvalidDataException("The release is not eligible for this installation.");

        var installation = InnoInstallationClassifier.Classify(registration, installRoot, ProductInfo.InformationalVersion);
        InstallerTransactionStore.CleanupAbandoned();
        var t = InstallerTransactionStore.Prepare(installRoot, check.ManifestBytes, check.ManifestSignature, manifest, pid, startTicks);
        using var lease = InstallerTransactionStore.AcquireLock(t);
        try
        {
            await DownloadMaterialsAsync(feed, manifest.Installer, t.InstallerPath, t.InstallerSignaturePath, cancellationToken);
            var runner = StageRunner(t, installation);
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.MaterialsVerified,
                "Application verified installer name, size, SHA-256 and pinned detached signature; runner staged from the receipt-verified updater.",
                x => x with { RunnerFiles = runner });
            return new Handoff(t, Path.Combine(t.RunnerRoot, InstallerUpdateProtocol.UpdaterExecutableName));
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            try { InstallerTransactionStore.Transition(t, InstallerUpdateState.Failed, "Handoff refused before any change: " + exception.Message); }
            catch (Exception persistence) when (persistence is IOException or InvalidDataException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Downloads Setup and its detached signature and authenticates the exact stored bytes.</summary>
    internal static async Task DownloadMaterialsAsync(IInstallerUpdateFeed feed, InstallerPackage package,
        string installerPath, string signaturePath, CancellationToken cancellationToken)
    {
        await feed.DownloadAsync(package.DownloadUrl, installerPath, package.Size, cancellationToken);
        await feed.DownloadAsync(package.Signature.DownloadUrl, signaturePath, package.Signature.Size, cancellationToken);
        using (InstallerMaterials.OpenVerified(installerPath, signaturePath, package)) { }
    }

    /// <summary>Copies exactly the receipt's updater/* files out of the installation tree, verifying each hash.</summary>
    private static Dictionary<string, string> StageRunner(InstallerUpdateTransaction t, InnoInstallation installation)
    {
        var entries = PackagedRunner(installation.Receipt);
        UpdateTransactionPaths.Canonical(t.RunnerRoot);
        if (Directory.Exists(t.RunnerRoot)) throw new IOException("Runner directory already exists.");
        using var tree = new UpdateFileTree();
        foreach (var (inner, hash) in entries)
        {
            var source = InstallReceipt.Resolve(installation.InstallRoot, RunnerPrefix + inner);
            var destination = InstallReceipt.Resolve(t.RunnerRoot, inner);
            tree.Copy(source, destination, hash);
        }
        return entries;
    }

    private const string RunnerPrefix = InstallerUpdateProtocol.UpdaterDirectoryName + "/";

    /// <summary>The updater files a release packaged (path below updater/ → SHA-256), from its install receipt.</summary>
    private static Dictionary<string, string> PackagedRunner(InstallReceipt receipt)
    {
        var entries = WindowsPathIdentity.Map(receipt.Files
            .Where(f => f.Key.StartsWith(RunnerPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(f => KeyValuePair.Create(f.Key[RunnerPrefix.Length..], f.Value)), "Packaged updater inventory");
        if (!entries.ContainsKey(InstallerUpdateProtocol.UpdaterExecutableName))
            throw new InvalidDataException("The install receipt does not include the packaged updater.");
        return entries;
    }

    /// <summary>
    /// Verifies the staged runner before it is started for recovery. The inventory in transaction.json is
    /// only a claim; the runner must be exactly the updater that the <em>prior release</em> packaged,
    /// according to that release's install receipt. The receipt comes from the verified backup or, before
    /// a backup exists, from the installation Setup has not touched yet. Without either there is no
    /// trusted evidence and the runner is refused.
    /// </summary>
    public static void VerifyRunner(InstallerUpdateTransaction t)
    {
        if (t.RunnerFiles is null) throw new InvalidDataException("Transaction has no runner inventory.");
        var packaged = PackagedRunner(PriorReleaseReceipt(t));
        if (packaged.Count != t.RunnerFiles.Count ||
            packaged.Any(p => !t.RunnerFiles.TryGetValue(p.Key, out var claimed) || claimed != p.Value))
            throw new InvalidDataException("Runner inventory does not match the updater packaged with " + t.CurrentVersion + ".");
        using var tree = new UpdateFileTree();
        var actual = tree.Inventory(t.RunnerRoot);
        if (actual.Count != packaged.Count) throw new InvalidDataException("Runner inventory changed.");
        foreach (var (relative, hash) in packaged)
            if (!actual.TryGetValue(relative, out var found) || !string.Equals(found, hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Runner file changed: " + relative);
    }

    /// <summary>The prior release's receipt: backup evidence first, then the still-prior installation.</summary>
    internal static InstallReceipt PriorReleaseReceipt(InstallerUpdateTransaction t)
    {
        InstallReceipt receipt;
        if (File.Exists(Path.Combine(t.BackupRoot, "snapshot.json")))
        {
            var snapshot = InstallationSnapshot.Load(t.BackupRoot, t.InstallRoot);
            var files = InstallationSnapshot.FilesRoot(t.BackupRoot);
            if (!snapshot.Files.TryGetValue(InstallerUpdateProtocol.ReceiptFileName, out var recorded))
                throw new InvalidDataException("The backup holds no install receipt.");
            UpdateFileTree.Verify(InstallReceipt.Resolve(files, InstallerUpdateProtocol.ReceiptFileName), recorded);
            receipt = InstallReceipt.Read(files);
            // The snapshot itself must agree with the receipt about the updater it backed up.
            foreach (var (relative, hash) in receipt.Files)
                if (relative.StartsWith(RunnerPrefix, StringComparison.OrdinalIgnoreCase) &&
                    (!snapshot.Files.TryGetValue(relative, out var backedUp) || !string.Equals(backedUp, hash, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("The backup and its install receipt disagree about " + relative);
        }
        else receipt = InstallReceipt.Read(t.InstallRoot);
        if (receipt.Version != t.CurrentVersion)
            throw new InvalidDataException("No install receipt of the prior release is available to verify the runner.");
        return receipt;
    }
}

/// <summary>Startup reconciliation: finds an interrupted installer transaction for this installation.</summary>
public static class InstallerUpdateRecovery
{
    public sealed record Interrupted(string TransactionFile, string RunnerExecutable, InstallerUpdateState State, bool RestartedSince = false);

    public static Interrupted? Find(string installRoot)
    {
        var root = UpdateTransactionPaths.UpdatesRoot;
        if (!Directory.Exists(root)) return null;
        installRoot = UpdateTransactionPaths.Canonical(Path.TrimEndingDirectorySeparator(installRoot));
        foreach (var directory in Directory.EnumerateDirectories(root).Take(256))
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
                var file = Path.Combine(directory, "transaction.json");
                if (!File.Exists(file))
                {
                    // A held lock throws and is skipped: a coordinator is servicing it.
                    InstallerTransactionStore.CloseWithoutJournal(directory, installRoot);
                    continue;
                }
                var (format, recordedRoot) = InstallerTransactionStore.Peek(file);
                if (format != InstallerUpdateTransaction.CurrentFormatVersion || recordedRoot is null ||
                    !UpdateTransactionPaths.Same(recordedRoot, installRoot)) continue;
                var t = InstallerTransactionStore.Read(file, installRoot, requireFresh: false);
                if (InstallerUpdateStates.IsTerminal(t.State) || t.State is InstallerUpdateState.Prepared) continue;
                // A held lock means a coordinator is servicing it right now.
                FileStream lease;
                try { lease = InstallerTransactionStore.AcquireLock(t); }
                catch (IOException) { continue; }
                using (lease)
                {
                    try { InstallerUpdateHandoff.VerifyRunner(t); }
                    catch (Exception refusal) when (refusal is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        CloseUnrecoverable(t, refusal.Message);
                        continue;
                    }
                }
                return new Interrupted(file, Path.Combine(t.RunnerRoot, InstallerUpdateProtocol.UpdaterExecutableName), t.State,
                    OperatingSystem.IsWindows() && WindowsBootSession.Restarted(t.SetupBootIdentity, WindowsBootSession.Identity()));
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
        return null;
    }

    /// <summary>
    /// No trustworthy runner exists, so nothing may execute from this transaction again. If Setup may have
    /// changed the installation, automatic updates stop until the user repairs it with Setup.
    /// </summary>
    private static void CloseUnrecoverable(InstallerUpdateTransaction t, string why)
    {
        t = InstallerTransactionStore.Read(t.TransactionFile, t.InstallRoot, requireFresh: false);
        if (InstallerUpdateStates.IsTerminal(t.State)) return;
        if (!InstallerUpdateStates.MayHaveMutated(t.State))
        {
            InstallerTransactionStore.Transition(t, InstallerUpdateState.Failed, "Interrupted before Setup started; installation untouched. Runner refused: " + why);
            return;
        }
        InstallerUpdateBlock.Write(t.TransactionId, InstallerUpdateBlockKind.RollbackFailed,
            "An interrupted update could not be recovered safely. Reinstall Cadence Studio with Setup.", t.InstallRoot);
        InstallerTransactionStore.Transition(t, InstallerUpdateState.RollbackFailed, "Recovery refused; manual repair required. " + why);
    }
}
