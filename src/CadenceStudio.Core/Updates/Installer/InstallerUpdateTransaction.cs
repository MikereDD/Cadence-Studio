using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CadenceStudio.Core.Updates.Installer;

/// <summary>
/// Journal states. Ordering matters only for documentation; recovery decides from the recorded state.
/// Prepared → MaterialsVerified → Preflighted → BackupReady → InstallerStarting → InstallerRunning →
/// InstallerExited → InstalledVerified → HealthPending → HealthConfirmed → Committed.
/// Failure before InstallerStarting → Failed (installation untouched).
/// Failure at or after InstallerStarting → RollingBack → RollbackHealthPending → RolledBack | RollbackFailed.
/// RolledBack is terminal and is recorded only after the restored version confirmed startup health.
/// </summary>
public enum InstallerUpdateState
{
    Prepared,
    MaterialsVerified,
    Preflighted,
    BackupReady,
    InstallerStarting,
    InstallerRunning,
    InstallerExited,
    InstalledVerified,
    HealthPending,
    HealthConfirmed,
    Committed,
    Failed,
    RollingBack,
    /// <summary>Prior files and registration are restored and verified; the prior version has not yet proven it starts.</summary>
    RollbackHealthPending,
    RolledBack,
    RollbackFailed,
    RebootPending
}

public static class InstallerUpdateStates
{
    public static bool IsTerminal(InstallerUpdateState state) =>
        state is InstallerUpdateState.Committed or InstallerUpdateState.Failed or
            InstallerUpdateState.RolledBack or InstallerUpdateState.RollbackFailed;

    /// <summary>States in which Setup may have changed the installation.</summary>
    public static bool MayHaveMutated(InstallerUpdateState state) =>
        state is InstallerUpdateState.InstallerStarting or InstallerUpdateState.InstallerRunning or
            InstallerUpdateState.InstallerExited or InstallerUpdateState.InstalledVerified or
            InstallerUpdateState.HealthPending or InstallerUpdateState.HealthConfirmed or
            InstallerUpdateState.RollingBack or InstallerUpdateState.RollbackHealthPending or
            InstallerUpdateState.RebootPending;
}

/// <summary>Local transaction format 3: installer-managed update. Deliberately distinct from format 2 (ZIP).</summary>
public sealed record InstallerUpdateTransaction
{
    public const int CurrentFormatVersion = 3;

    public required int FormatVersion { get; init; }
    public required string AppId { get; init; }
    public required string TransactionId { get; init; }
    public required string CurrentVersion { get; init; }
    public required string TargetVersion { get; init; }
    public required string InstallRoot { get; init; }
    public required string InstalledExecutable { get; init; }
    public required string StagingRoot { get; init; }
    public required string ManifestPath { get; init; }
    public required string ManifestSignaturePath { get; init; }
    public required long ManifestSequence { get; init; }
    public required string ManifestSha256 { get; init; }
    public required string InstallerPath { get; init; }
    public required string InstallerSignaturePath { get; init; }
    public required string RunnerRoot { get; init; }
    public required string BackupRoot { get; init; }
    public required string SetupLogPath { get; init; }
    public required string HealthMarkerPath { get; init; }
    public required string HealthToken { get; init; }
    public required int ProcessId { get; init; }
    public required long ProcessStartUtcTicks { get; init; }
    public int? SetupProcessId { get; init; }
    public long? SetupProcessStartUtcTicks { get; init; }
    /// <summary>Windows boot in which Setup was started; recorded PIDs are meaningless in any other boot.</summary>
    public string? SetupBootIdentity { get; init; }
    public int? SetupExitCode { get; init; }
    public int? LaunchedProcessId { get; init; }
    public long? LaunchedProcessStartUtcTicks { get; init; }
    public required int RecoveryAttempts { get; init; }
    /// <summary>Runner files (relative → sha256) copied from the installed updater and verified against the install receipt.</summary>
    public Dictionary<string, string>? RunnerFiles
    {
        get => _runnerFiles;
        init => _runnerFiles = value is null ? null : WindowsPathIdentity.Map(value, "Runner inventory");
    }
    private readonly Dictionary<string, string>? _runnerFiles;
    public required DateTimeOffset CreatedUtc { get; init; }
    public required InstallerUpdateState State { get; init; }
    public string? Reason { get; init; }

    public string TransactionFile => Path.Combine(StagingRoot, "transaction.json");
    public string LockPath => Path.Combine(StagingRoot, "active.lock");
    public string LogPath => Path.Combine(StagingRoot, "updater.log");
}

public static class InstallerTransactionStore
{
    public const int MaximumTransactionBytes = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<InstallerUpdateState>(allowIntegerValues: false) }
    };

    public static string StagingFor(string transactionId) => Path.Combine(UpdateTransactionPaths.UpdatesRoot, transactionId);

    /// <summary>Creates a new transaction directory holding the exact authenticated manifest bytes.</summary>
    public static InstallerUpdateTransaction Prepare(
        string installRoot,
        ReadOnlySpan<byte> manifestBytes,
        ReadOnlySpan<byte> manifestSignature,
        InstallerReleaseManifest manifest,
        int processId,
        long processStartUtcTicks)
    {
        var id = Guid.NewGuid().ToString("N");
        var staging = StagingFor(id);
        var t = Build(id, staging, installRoot, manifest, InstallerMaterials.Sha256(manifestBytes), processId, processStartUtcTicks);
        Validate(t, t.TransactionFile, installRoot, requireFresh: true);

        Directory.CreateDirectory(UpdateTransactionPaths.UpdatesRoot);
        UpdateTransactionPaths.RejectReparsePoints(UpdateTransactionPaths.UpdatesRoot);
        if (Directory.Exists(staging) || File.Exists(staging)) throw new IOException("Transaction collision.");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(Path.GetDirectoryName(t.ManifestPath)!);
        Directory.CreateDirectory(Path.GetDirectoryName(t.InstallerPath)!);
        WriteNew(t.ManifestPath, manifestBytes);
        WriteNew(t.ManifestSignaturePath, manifestSignature);
        using (var stream = new FileStream(t.TransactionFile, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, t, Json);
            stream.Flush(true);
        }
        Log(t, "Prepared installer-managed update; manifest authenticated by the application, installer not yet staged.");
        return t;
    }

    private static InstallerUpdateTransaction Build(string id, string staging, string installRoot, InstallerReleaseManifest manifest,
        string manifestSha256, int processId, long processStartUtcTicks) => new()
    {
        FormatVersion = InstallerUpdateTransaction.CurrentFormatVersion,
        AppId = ProductInfo.AppId,
        TransactionId = id,
        CurrentVersion = ProductInfo.InformationalVersion,
        TargetVersion = manifest.Version,
        InstallRoot = installRoot,
        InstalledExecutable = Path.Combine(installRoot, InstallerUpdateProtocol.InstalledExecutableName),
        StagingRoot = staging,
        ManifestPath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName),
        ManifestSignaturePath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName),
        ManifestSequence = manifest.ManifestSequence,
        ManifestSha256 = manifestSha256,
        InstallerPath = Path.Combine(staging, "payload", manifest.Installer.FileName),
        InstallerSignaturePath = Path.Combine(staging, "payload", manifest.Installer.Signature.FileName),
        RunnerRoot = Path.Combine(staging, "runner"),
        BackupRoot = Path.Combine(staging, "backup"),
        SetupLogPath = Path.Combine(staging, "setup.log"),
        HealthMarkerPath = Path.Combine(staging, "health.json"),
        HealthToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant(),
        ProcessId = processId,
        ProcessStartUtcTicks = processStartUtcTicks,
        RecoveryAttempts = 0,
        CreatedUtc = DateTimeOffset.UtcNow,
        State = InstallerUpdateState.Prepared
    };

    public static InstallerUpdateTransaction Read(string transactionFile, string knownInstallRoot, bool requireFresh = true)
    {
        UpdateTransactionPaths.Canonical(transactionFile);
        if (!UpdateTransactionPaths.Within(transactionFile, UpdateTransactionPaths.UpdatesRoot))
            throw new InvalidDataException("Transaction is outside the owned update root.");
        using var stream = new FileStream(transactionFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaximumTransactionBytes) throw new InvalidDataException("Transaction size is invalid.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        InstallerUpdateTransaction t;
        try
        {
            using (var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 }))
                JsonGuards.RejectDuplicates(document.RootElement);
            t = JsonSerializer.Deserialize<InstallerUpdateTransaction>(bytes, Json) ?? throw new InvalidDataException("Missing transaction.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("Transaction JSON is invalid.", exception);
        }
        Validate(t, transactionFile, knownInstallRoot, requireFresh);
        return t;
    }

    /// <summary>Peeks at the format and install root of a transaction without trusting it (used by recovery scans).</summary>
    public static (int Format, string? InstallRoot) Peek(string transactionFile)
    {
        using var stream = new FileStream(transactionFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is <= 0 or > MaximumTransactionBytes) return (0, null);
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("FormatVersion", out var format) ||
            format.ValueKind != JsonValueKind.Number) return (0, null);
        var installRoot = root.TryGetProperty("InstallRoot", out var ir) && ir.ValueKind == JsonValueKind.String ? ir.GetString() : null;
        return (format.GetInt32(), installRoot);
    }

    public static void Validate(InstallerUpdateTransaction t, string transactionFile, string knownInstallRoot, bool requireFresh)
    {
        if (t.FormatVersion != InstallerUpdateTransaction.CurrentFormatVersion || t.AppId != ProductInfo.AppId ||
            !Guid.TryParseExact(t.TransactionId, "N", out var id) || id == Guid.Empty || t.TransactionId != id.ToString("N") ||
            !Enum.IsDefined(t.State) || !IsLowerHex(t.HealthToken, 64) || !IsLowerHex(t.ManifestSha256, 64) ||
            t.ManifestSequence <= 0 || t.ProcessId <= 0 || t.ProcessStartUtcTicks <= 0 ||
            t.ProcessStartUtcTicks > DateTime.UtcNow.Ticks || t.RecoveryAttempts is < 0 or > 1 ||
            t.CreatedUtc > DateTimeOffset.UtcNow.AddMinutes(1) ||
            (requireFresh && t.CreatedUtc < DateTimeOffset.UtcNow.AddDays(-7)) ||
            (t.Reason?.Length ?? 0) > 2048 || (t.SetupBootIdentity?.Length ?? 0) > 32)
            throw new InvalidDataException("Invalid installer transaction identity, format, state or lifetime.");
        if (!ReleaseVersion.TryParse(t.CurrentVersion, out var current) || !ReleaseVersion.TryParse(t.TargetVersion, out var target) ||
            target!.CompareTo(current) <= 0 || current!.IsDevelopment != target.IsDevelopment)
            throw new InvalidDataException("Invalid installer transaction version transition.");
        if (t.RunnerFiles is not null)
        {
            if (t.RunnerFiles.Count is 0 or > 512) throw new InvalidDataException("Runner inventory is invalid.");
            foreach (var (relative, hash) in t.RunnerFiles)
            {
                InstallReceipt.ValidateRelative(relative);
                if (!IsLowerHex(hash, 64)) throw new InvalidDataException("Runner inventory hash is invalid.");
            }
        }

        var staging = StagingFor(t.TransactionId);
        var installer = Path.GetFileName(t.InstallerPath);
        if (installer != InstallerUpdateProtocol.ExpectedInstallerFileName(t.TargetVersion, UpdateMaterials.Architecture))
            throw new InvalidDataException("Transaction installer name is not the exact expected name.");
        if (!UpdateTransactionPaths.Same(t.InstallRoot, knownInstallRoot) ||
            !UpdateTransactionPaths.Same(t.InstalledExecutable, Path.Combine(knownInstallRoot, InstallerUpdateProtocol.InstalledExecutableName)) ||
            !UpdateTransactionPaths.Same(t.StagingRoot, staging) ||
            !UpdateTransactionPaths.Same(transactionFile, Path.Combine(staging, "transaction.json")) ||
            !UpdateTransactionPaths.Same(t.ManifestPath, Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName)) ||
            !UpdateTransactionPaths.Same(t.ManifestSignaturePath, Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName)) ||
            !UpdateTransactionPaths.Same(t.InstallerPath, Path.Combine(staging, "payload", installer)) ||
            !UpdateTransactionPaths.Same(t.InstallerSignaturePath, Path.Combine(staging, "payload", installer + ".sig")) ||
            !UpdateTransactionPaths.Same(t.RunnerRoot, Path.Combine(staging, "runner")) ||
            !UpdateTransactionPaths.Same(t.BackupRoot, Path.Combine(staging, "backup")) ||
            !UpdateTransactionPaths.Same(t.SetupLogPath, Path.Combine(staging, "setup.log")) ||
            !UpdateTransactionPaths.Same(t.HealthMarkerPath, Path.Combine(staging, "health.json")))
            throw new InvalidDataException("Installer transaction paths do not match the reserved layout.");
        var updates = UpdateTransactionPaths.UpdatesRoot;
        if (UpdateTransactionPaths.Same(t.InstallRoot, updates) || UpdateTransactionPaths.Within(t.InstallRoot, updates) ||
            UpdateTransactionPaths.Within(updates, t.InstallRoot))
            throw new InvalidDataException("Installation and update staging overlap.");
    }

    /// <summary>Test seam: called after a transition is durable, where interruption tests end the process.</summary>
    internal static Action<InstallerUpdateTransaction>? TransitionPersisted { get; set; }

    /// <summary>Caller owns active.lock. Persist first (flushed, replaced by one rename), then append the log line.</summary>
    public static InstallerUpdateTransaction Transition(InstallerUpdateTransaction t, InstallerUpdateState state, string reason,
        Func<InstallerUpdateTransaction, InstallerUpdateTransaction>? change = null)
    {
        var next = (change?.Invoke(t) ?? t) with { State = state, Reason = Truncate(reason) };
        Validate(next, next.TransactionFile, t.InstallRoot, requireFresh: false);
        var temporary = Path.Combine(t.StagingRoot, $"transaction-{Guid.NewGuid():N}.tmp");
        UpdateTransactionPaths.Canonical(temporary);
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, Json);
                stream.Flush(flushToDisk: true);
            }
            DurableFile.Replace(temporary, next.TransactionFile);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        TransitionPersisted?.Invoke(next);
        Log(next, reason);
        return next;
    }

    public static void Log(InstallerUpdateTransaction t, string message) =>
        AppendLog(t.LogPath, $"{t.TransactionId} {t.CurrentVersion} -> {t.TargetVersion}", t.State, message);

    private static void AppendLog(string logPath, string transaction, InstallerUpdateState state, string message)
    {
        var path = UpdateTransactionPaths.Canonical(logPath);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        if (stream.Length > 256 * 1024) return;
        using var writer = new StreamWriter(stream);
        writer.WriteLine($"{DateTimeOffset.UtcNow:O} {transaction} {state}: {Truncate(message)}");
        writer.Flush();
        stream.Flush(true);
    }

    /// <summary>
    /// A transaction directory without its journal cannot be recovered. If its log shows that Setup may have
    /// changed this installation, automatic updates stop until the user repairs it with Setup. The log then
    /// records the end, so a repaired installation is not blocked again. Nothing in the directory is trusted
    /// enough to be executed or restored.
    /// </summary>
    internal static void CloseWithoutJournal(string directory, string installRoot)
    {
        var logPath = Path.Combine(directory, "updater.log");
        if (!File.Exists(logPath) || File.Exists(Path.Combine(directory, "transaction.json"))) return;
        using var lease = new FileStream(UpdateTransactionPaths.Canonical(Path.Combine(directory, "active.lock")),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        InstallerUpdateState? last = null;
        foreach (var line in File.ReadLines(UpdateTransactionPaths.Canonical(logPath)))
            if (LoggedState.Match(line) is { Success: true } match && Enum.TryParse<InstallerUpdateState>(match.Groups[1].Value, out var state))
                last = state;
        if (last is not { } reached || !InstallerUpdateStates.MayHaveMutated(reached)) return;
        if (InstallationSnapshot.RecordedInstallRoot(Path.Combine(directory, "backup")) is { } recorded &&
            !string.Equals(recorded, installRoot, StringComparison.OrdinalIgnoreCase)) return;
        var id = Path.GetFileName(directory);
        InstallerUpdateBlock.Write(id, InstallerUpdateBlockKind.RollbackFailed,
            "The record of an interrupted update is missing. Reinstall Cadence Studio with Setup.", installRoot);
        AppendLog(logPath, $"{id} ? -> ?", InstallerUpdateState.RollbackFailed,
            $"The journal is missing after {reached}; manual repair required.");
    }

    private static readonly System.Text.RegularExpressions.Regex LoggedState =
        new(@"^\S+ [0-9a-f]{32} \S+ -> \S+ (\w+): ", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static FileStream AcquireLock(InstallerUpdateTransaction t)
    {
        UpdateTransactionPaths.Canonical(t.LockPath);
        return new FileStream(t.LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    /// <summary>
    /// Removes installer transactions that ended more than seven days ago, except the most recent
    /// committed one (its backup is the retained known-good version). Non-terminal transactions,
    /// foreign formats and unreadable records are never removed.
    /// </summary>
    public static int CleanupAbandoned()
    {
        var root = UpdateTransactionPaths.UpdatesRoot;
        if (!Directory.Exists(root)) return 0;
        var terminal = new List<InstallerUpdateTransaction>();
        foreach (var directory in Directory.EnumerateDirectories(root).Take(512))
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _)) continue;
                var file = Path.Combine(directory, "transaction.json");
                if (!File.Exists(file)) continue;
                var (format, installRoot) = Peek(file);
                if (format != InstallerUpdateTransaction.CurrentFormatVersion || installRoot is null) continue;
                var t = Read(file, installRoot, requireFresh: false);
                if (InstallerUpdateStates.IsTerminal(t.State)) terminal.Add(t);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException) { }
        }
        var keep = terminal.Where(t => t.State == InstallerUpdateState.Committed).MaxBy(t => t.CreatedUtc)?.TransactionId;
        var removed = 0;
        foreach (var t in terminal.Where(t => t.TransactionId != keep && t.CreatedUtc < DateTimeOffset.UtcNow.AddDays(-7)))
        {
            try
            {
                using (AcquireLock(t)) { }
                SafeDelete.Tree(t.StagingRoot, UpdateTransactionPaths.UpdatesRoot);
                removed++;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return removed;
    }

    private static void WriteNew(string path, ReadOnlySpan<byte> bytes)
    {
        UpdateTransactionPaths.Canonical(path);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(bytes);
        stream.Flush(true);
    }

    private static string Truncate(string value) => value.Length <= 2048 ? value : value[..2048];

    private static bool IsLowerHex(string? value, int length) =>
        value is not null && value.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static (int Id, long StartUtcTicks) CurrentProcessIdentity()
    {
        using var process = Process.GetCurrentProcess();
        return (process.Id, process.StartTime.ToUniversalTime().Ticks);
    }
}
