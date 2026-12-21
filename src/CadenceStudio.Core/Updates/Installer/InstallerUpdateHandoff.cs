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
            if (!UpdateTransactionPaths.Same(self.MainModule!.FileName!, Path.Combine(installRoot, InstallerUpdateProtocol.InstalledExecutableName)))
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
            await feed.DownloadAsync(manifest.Installer.DownloadUrl, t.InstallerPath, manifest.Installer.Size, cancellationToken);
            await feed.DownloadAsync(manifest.Installer.Signature.DownloadUrl, t.InstallerSignaturePath, manifest.Installer.Signature.Size, cancellationToken);
            using (InstallerMaterials.OpenVerified(t.InstallerPath, t.InstallerSignaturePath, manifest.Installer)) { }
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

    /// <summary>Copies exactly the receipt's updater/* files out of the installation tree, verifying each hash.</summary>
    private static Dictionary<string, string> StageRunner(InstallerUpdateTransaction t, InnoInstallation installation)
    {
        const string prefix = InstallerUpdateProtocol.UpdaterDirectoryName + "/";
        var entries = installation.Receipt.Files.Where(f => f.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        if (!entries.Any(e => string.Equals(e.Key, prefix + InstallerUpdateProtocol.UpdaterExecutableName, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("The install receipt does not include the packaged updater.");
        UpdateTransactionPaths.Canonical(t.RunnerRoot);
        if (Directory.Exists(t.RunnerRoot)) throw new IOException("Runner directory already exists.");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var tree = new UpdateFileTree();
        foreach (var (relative, hash) in entries)
        {
            var inner = relative[prefix.Length..];
            var source = InstallReceipt.Resolve(installation.InstallRoot, relative);
            var destination = InstallReceipt.Resolve(t.RunnerRoot, inner);
            tree.Copy(source, destination, hash);
            result[inner] = hash;
        }
        return result;
    }

    /// <summary>Verifies the staged runner still matches the inventory recorded at handoff.</summary>
    public static void VerifyRunner(InstallerUpdateTransaction t)
    {
        if (t.RunnerFiles is null) throw new InvalidDataException("Transaction has no runner inventory.");
        var actual = Directory.EnumerateFiles(t.RunnerRoot, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(t.RunnerRoot, UpdateTransactionPaths.Canonical(f)).Replace('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (actual.Count != t.RunnerFiles.Count) throw new InvalidDataException("Runner inventory changed.");
        foreach (var (relative, hash) in t.RunnerFiles)
        {
            if (!actual.Contains(relative) || InstallerMaterials.Sha256File(InstallReceipt.Resolve(t.RunnerRoot, relative)) != hash)
                throw new InvalidDataException("Runner file changed: " + relative);
        }
    }
}

/// <summary>Startup reconciliation: finds an interrupted installer transaction for this installation.</summary>
public static class InstallerUpdateRecovery
{
    public sealed record Interrupted(string TransactionFile, string RunnerExecutable, InstallerUpdateState State);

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
                if (!File.Exists(file)) continue;
                var (format, recordedRoot) = InstallerTransactionStore.Peek(file);
                if (format != InstallerUpdateTransaction.CurrentFormatVersion || recordedRoot is null ||
                    !UpdateTransactionPaths.Same(recordedRoot, installRoot)) continue;
                var t = InstallerTransactionStore.Read(file, installRoot, requireFresh: false);
                if (InstallerUpdateStates.IsTerminal(t.State) || t.State is InstallerUpdateState.Prepared) continue;
                // A held lock means a coordinator is servicing it right now.
                try { using (InstallerTransactionStore.AcquireLock(t)) { } }
                catch (IOException) { continue; }
                InstallerUpdateHandoff.VerifyRunner(t);
                return new Interrupted(file, Path.Combine(t.RunnerRoot, InstallerUpdateProtocol.UpdaterExecutableName), t.State);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        }
        return null;
    }
}
