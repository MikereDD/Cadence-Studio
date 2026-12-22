using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;

namespace CadenceStudio.Core.Updates.Installer;

public enum InstallerUpdateBlockKind
{
    /// <summary>The installation could not be returned to a proven state; only a manual Setup run repairs it.</summary>
    RollbackFailed,
    /// <summary>Windows holds pending file operations for the installation; only a restart completes them.</summary>
    RebootPending,
    /// <summary>The prior version was restored completely but hung before confirming health; recovery may prove it.</summary>
    RollbackHealthUnconfirmed
}

/// <summary>What was recorded when automatic updates were stopped.</summary>
public sealed record InstallerUpdateBlockRecord(
    string TransactionId,
    InstallerUpdateBlockKind Kind,
    string Reason,
    DateTimeOffset BlockedUtc,
    string BootIdentity,
    string InstallRoot,
    string UninstallLogSha256);

/// <summary>Facts about the running system, separated for tests; production uses <see cref="Windows"/>.</summary>
public sealed class BlockClearanceFacts
{
    public required string BootIdentity { get; init; }
    public required Func<string, bool> RebootPendingFor { get; init; }
    /// <summary>When the installed application now asking for clearance was started.</summary>
    public required DateTimeOffset ApplicationStartedUtc { get; init; }

    [SupportedOSPlatform("windows")]
    public static BlockClearanceFacts Windows()
    {
        using var self = Process.GetCurrentProcess();
        return new()
        {
            BootIdentity = WindowsBootSession.Identity(),
            RebootPendingFor = PendingRenames.Mentions,
            ApplicationStartedUtc = self.StartTime.ToUniversalTime()
        };
    }
}

/// <summary>
/// Durable stop after an unrecoverable or restart-dependent transaction. While present, no automatic
/// update is attempted. That the installed files verify is necessary but never sufficient to clear it:
/// the files also verify right after a rollback whose restored version failed to start, and while a
/// restart is still outstanding. Clearing needs affirmative evidence of recovery:
/// <list type="bullet">
/// <item><b>RollbackFailed</b>: Setup ran again after the block (it rewrote its uninstall log) and the
/// application asking was started from that repaired installation.</item>
/// <item><b>RebootPending</b>: Windows really restarted, no pending operation names the installation, and
/// the transaction then ended in proven health, or Setup was run manually as above.</item>
/// <item><b>RollbackHealthUnconfirmed</b>: recovery of the same transaction ended in proven health, or Setup
/// was run manually as above.</item>
/// </list>
/// Missing, unreadable or inconclusive evidence leaves the block in place.
/// </summary>
public static class InstallerUpdateBlock
{
    private const int CurrentFormatVersion = 2;

    public static string PathFor() => Path.Combine(UpdateStorageLocation.Current.UpdateTrustRoot, "installer-update-blocked.json");

    /// <summary>Records a stop with no recovery evidence; it can only be cleared by an explicit repair of a known root.</summary>
    public static void Write(string transactionId, string reason) =>
        Write(transactionId, InstallerUpdateBlockKind.RollbackFailed, reason, string.Empty);

    public static void Write(string transactionId, InstallerUpdateBlockKind kind, string reason, string installRoot, string? bootIdentity = null)
    {
        var root = UpdateStorageLocation.Current.UpdateTrustRoot;
        Directory.CreateDirectory(root);
        UpdateTransactionPaths.RejectReparsePoints(root);
        var path = UpdateTransactionPaths.Canonical(PathFor());
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, new
                {
                    formatVersion = CurrentFormatVersion,
                    transactionId,
                    kind = kind.ToString(),
                    reason = reason.Length > 1024 ? reason[..1024] : reason,
                    blockedUtc = DateTimeOffset.UtcNow,
                    bootIdentity = bootIdentity ?? (OperatingSystem.IsWindows() ? WindowsBootSession.Identity() : string.Empty),
                    installRoot,
                    uninstallLogSha256 = UninstallLogHash(installRoot)
                });
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string? Read() => ReadRecord()?.Reason;

    /// <summary>Null when there is no block. An unreadable record is still a block, with no usable evidence.</summary>
    public static InstallerUpdateBlockRecord? ReadRecord()
    {
        var path = PathFor();
        if (!File.Exists(path)) return null;
        UpdateTransactionPaths.Canonical(path);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            var root = document.RootElement;
            string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;
            // Anything unknown is the strictest kind.
            var kind = Text("kind") switch
            {
                nameof(InstallerUpdateBlockKind.RebootPending) => InstallerUpdateBlockKind.RebootPending,
                nameof(InstallerUpdateBlockKind.RollbackHealthUnconfirmed) => InstallerUpdateBlockKind.RollbackHealthUnconfirmed,
                _ => InstallerUpdateBlockKind.RollbackFailed
            };
            var reason = Text("reason");
            return new(Text("transactionId"), kind, reason.Length == 0 ? "Blocked." : reason,
                DateTimeOffset.TryParse(Text("blockedUtc"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var utc) ? utc : File.GetLastWriteTimeUtc(path),
                Text("bootIdentity"), Text("installRoot"), Text("uninstallLogSha256"));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new(string.Empty, InstallerUpdateBlockKind.RollbackFailed, "Update block record is unreadable.",
                File.GetLastWriteTimeUtc(path), string.Empty, string.Empty, string.Empty);
        }
    }

    /// <summary>
    /// Clears the block only with affirmative recovery evidence (see the type remarks) and when
    /// <paramref name="installationVerifies"/> confirms the complete installation. Returns true when no
    /// block remains. <paramref name="installRoot"/> supplies the running root for a record without one.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool TryClear(Func<bool> installationVerifies, string? installRoot = null, BlockClearanceFacts? facts = null)
    {
        if (ReadRecord() is not { } record) return true;
        facts ??= BlockClearanceFacts.Windows();
        var root = record.InstallRoot.Length != 0 ? record.InstallRoot : installRoot ?? string.Empty;
        if (root.Length == 0) return false;

        var repaired = SetupRanSince(record, root, facts.ApplicationStartedUtc);
        var recovered = record.Kind switch
        {
            InstallerUpdateBlockKind.RebootPending =>
                WindowsBootSession.Restarted(record.BootIdentity, facts.BootIdentity) && !facts.RebootPendingFor(root) &&
                (repaired || TransactionEndedHealthy(record.TransactionId, root)),
            InstallerUpdateBlockKind.RollbackHealthUnconfirmed => repaired || TransactionEndedHealthy(record.TransactionId, root),
            _ => repaired
        };
        if (!recovered || !installationVerifies()) return false;
        Delete();
        return true;
    }

    /// <summary>
    /// Called by the coordinator once <paramref name="transactionId"/> ended in confirmed startup health,
    /// which is the affirmative completion a restart- or health-dependent block of that transaction was
    /// waiting for. A RollbackFailed block is never released here.
    /// </summary>
    internal static void ResolveConfirmed(string transactionId)
    {
        if (ReadRecord() is { Kind: not InstallerUpdateBlockKind.RollbackFailed } record && record.TransactionId == transactionId) Delete();
    }

    private static void Delete()
    {
        var path = UpdateTransactionPaths.Canonical(PathFor());
        File.Delete(path);
    }

    private static bool SetupRanSince(InstallerUpdateBlockRecord record, string installRoot, DateTimeOffset applicationStartedUtc)
    {
        try
        {
            var known = record.UninstallLogSha256.Split(';');
            return UninstallLogs(installRoot).Any(log =>
            {
                DateTimeOffset written = File.GetLastWriteTimeUtc(log);
                return written > record.BlockedUtc && applicationStartedUtc >= written &&
                       !known.Contains(InstallerMaterials.Sha256File(log), StringComparer.Ordinal);
            });
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    private static bool TransactionEndedHealthy(string transactionId, string installRoot)
    {
        if (!Guid.TryParseExact(transactionId, "N", out _)) return false;
        try
        {
            var file = Path.Combine(InstallerTransactionStore.StagingFor(transactionId), "transaction.json");
            return InstallerTransactionStore.Read(file, installRoot, requireFresh: false).State
                is InstallerUpdateState.Committed or InstallerUpdateState.RolledBack;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Inno's uninstall logs (unins###.dat) in the installation root. Setup rewrites one on every run.</summary>
    private static IEnumerable<string> UninstallLogs(string installRoot) =>
        Directory.EnumerateFiles(UpdateTransactionPaths.Canonical(installRoot), "unins*.dat")
            .Where(f => InnoInstallationClassifier.IsUninstallerName(Path.ChangeExtension(Path.GetFileName(f), ".exe")))
            .Select(UpdateTransactionPaths.Canonical);

    private static string UninstallLogHash(string installRoot)
    {
        if (installRoot.Length == 0) return string.Empty;
        try { return string.Join(';', UninstallLogs(installRoot).Select(InstallerMaterials.Sha256File)); }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException) { return string.Empty; }
    }
}
