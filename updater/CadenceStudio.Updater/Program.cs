using CadenceStudio.Core.Updates;
using CadenceStudio.Core.Updates.Installer;

// Modes (unknown, duplicate, or missing arguments fail closed):
//   --install-setup --transaction <path>  protocol 4: authenticated, installer-managed update (coordinator)
//   --recover       --transaction <path>  protocol 4: reconcile an interrupted installer transaction once
//   --dry-run       --transaction <path>  legacy diagnostic handoff, never installs
// The protocol-3 ZIP tree-replacement mode (--install) is retired: it treated presence in the archive as
// ownership and could delete Setup's uninstaller and unrelated files (U1). Installed payloads are now
// written only by Inno Setup.
if (args.Length != 3 || args[0] is not ("--dry-run" or "--install-setup" or "--recover") || args[1] != "--transaction")
{
    Console.Error.WriteLine("Usage: CadenceStudio.Updater.exe --install-setup|--recover|--dry-run --transaction <absolute transaction.json>");
    return 2;
}

if (args[0] is "--install-setup" or "--recover")
{
    try
    {
        if (!OperatingSystem.IsWindows()) return 2;
        InstallerRunLocation.Require(AppContext.BaseDirectory, args[2]);
        var coordinator = new InstallerUpdateCoordinator(CoordinatorEnvironment.Windows());
        var outcome = args[0] == "--install-setup" ? coordinator.Install(args[2]) : coordinator.Recover(args[2]);
        Console.WriteLine("Coordinator outcome: " + outcome);
        return outcome switch
        {
            CoordinatorOutcome.Committed or CoordinatorOutcome.NothingToDo => 0,
            CoordinatorOutcome.FailedUnchanged or CoordinatorOutcome.RolledBack => 10,
            CoordinatorOutcome.RebootPending or CoordinatorOutcome.Deferred => 11,
            _ => 12
        };
    }
    catch (Exception exception)
    {
        // Unvalidated input must never select a log destination.
        Console.Error.WriteLine($"Updater rejected: {exception.GetType().Name}: {exception.Message}");
        return 1;
    }
}

UpdateTransaction? transaction = null;
FileStream? lease = null;
var ownsValidatedTransaction = false;
try
{
    var installRoot = UpdaterRunLocation.Resolve(AppContext.BaseDirectory, args[2]);
    transaction = UpdateTransactionStore.Read(args[2], installRoot, requirePrepared: true);
    var lockPath = Path.Combine(transaction.StagingRoot, "active.lock");
    UpdateTransactionPaths.Canonical(lockPath);
    lease = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    transaction = UpdateTransactionStore.Read(args[2], installRoot, requirePrepared: true);
    ownsValidatedTransaction = true;
    transaction = UpdateTransactionStore.Transition(transaction, UpdateTransactionState.Validated, "Installation and staging paths validated.");
    var closed = UpdateProcessIdentity.IsClosed(transaction);
    transaction = UpdateTransactionStore.Transition(transaction, closed ? UpdateTransactionState.ProcessClosed : UpdateTransactionState.ProcessRunning,
        closed ? "Main process already exited." : "Main process identity matches; dry run leaves it running.");
    transaction = UpdateTransactionStore.Transition(transaction, UpdateTransactionState.DryRunCompleted,
        "No download, verification, extraction, backup, replacement, restart, health handshake, or rollback performed.");
    Console.WriteLine($"Dry run completed: {transaction.TransactionId}");
    return 0;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Updater rejected: {exception.GetType().Name}: {exception.Message}");
    if (ownsValidatedTransaction && transaction is not null)
    {
        try { UpdateTransactionStore.Transition(transaction, UpdateTransactionState.Failed, exception.GetType().Name); }
        catch (Exception persistenceException)
        {
            Console.Error.WriteLine($"Could not record Failed state: {persistenceException.GetType().Name}: {persistenceException.Message}");
        }
    }
    return 1;
}
finally
{
    lease?.Dispose();
}

/// <summary>
/// Protocol-4 runner location: the coordinator runs only from <c>&lt;updates&gt;\&lt;id&gt;\runner</c> of
/// the transaction it services, outside the installation tree Setup will rewrite.
/// </summary>
internal static class InstallerRunLocation
{
    public static void Require(string baseDirectory, string transactionFile)
    {
        var directory = UpdateTransactionPaths.Canonical(Path.TrimEndingDirectorySeparator(baseDirectory));
        var file = UpdateTransactionPaths.Canonical(transactionFile);
        if (!string.Equals(Path.GetFileName(file), "transaction.json", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected transaction file name.");
        var staging = Path.GetDirectoryName(file)!;
        var id = Path.GetFileName(staging);
        if (!Guid.TryParseExact(id, "N", out var parsed) || parsed == Guid.Empty || id != parsed.ToString("N") ||
            !UpdateTransactionPaths.Same(staging, Path.Combine(UpdateTransactionPaths.UpdatesRoot, id)) ||
            !UpdateTransactionPaths.Same(directory, Path.Combine(staging, "runner")))
            throw new InvalidDataException("The coordinator must run from its own transaction's runner directory.");
    }
}
