using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadenceStudio.Core;
using CadenceStudio.Core.Updates;
using CadenceStudio.Core.Updates.Installer;

// Protocol-4 installer-managed updater qualification (host, offline, disposable roots only).
// Usage: CadenceStudio.InstallerUpdate.Tests [<fake-setup.exe> <fake-cadence-build-dir> [evidence.json]]
// Without arguments every check runs, with the fixtures the build placed beside this executable.
if (args.Length == 3 && args[0] == "--coordinate") return CrashingCoordinator.Run(args[1], args[2]);
if (args.Length == 2 && args[0] == "--replace-forever")
    for (var n = 0; ; n++)
    {
        var next = args[1] + "." + n + ".tmp";
        File.WriteAllText(next, "complete-" + n);
        DurableFile.Replace(next, args[1]);
    }
if (args.Length is 1 or > 3) { Console.Error.WriteLine("Usage: [<fake-setup.exe> <fake-cadence-dir> [evidence.json]]"); return 2; }
var fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");
var fakeSetup = Path.GetFullPath(args.Length > 1 ? args[0] : Path.Combine(fixtures, "fake-setup", "FakeSetup.exe"));
var fakeCadence = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine(fixtures, "fake-cadence"));
foreach (var required in new[] { fakeSetup, Path.Combine(fakeCadence, "CadenceStudio.exe") })
    if (!File.Exists(required)) { Console.Error.WriteLine("Required fixture not found: " + required + ". Build this test project, or pass both fixture paths."); return 2; }
var evidencePath = args.Length > 2 ? Path.GetFullPath(args[2]) : null;

var location = UpdateIsolationHarness.BindOrInherit("installer-update-tests");
var work = Path.Combine(Path.GetTempPath(), "CadenceStudio-installer-work-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
var key = ECDsa.Create();
key.ImportFromPem(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "test-only-private.pem")));
var testKeyFingerprint = Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
var results = new List<(string Name, bool Pass, string Detail)>();
long sequence = 100;
const string Current = ProductInfo.InformationalVersion;
const string Channel = ProductInfo.UpdateChannel;
var wrongChannel = string.Equals(Channel, "stable", StringComparison.Ordinal) ? "development" : "stable";
// CADENCE_TEST_SHARD: "i/n" runs every n-th check, "exclusive" runs only the checks that hold machine-wide
// Setup evidence. Setup is recognised machine-wide by file name, so each shard updates to its own version.
var shard = Environment.GetEnvironmentVariable("CADENCE_TEST_SHARD") ?? "";
var shardIndex = shard.Contains('/') ? int.Parse(shard.Split('/')[0], System.Globalization.CultureInfo.InvariantCulture) : 0;
var shardCount = shard.Contains('/') ? int.Parse(shard.Split('/')[1], System.Globalization.CultureInfo.InvariantCulture) : 1;
var defined = 0;
var (Target, Newer, Older) = DeriveFixtureVersions(Current, shardIndex);
var coordinatorMutex = InstallerUpdateProtocol.CoordinatorMutexName + (shard.Contains('/') ? ".test-shard-" + shardIndex : "");
var arch = UpdateMaterials.Architecture;

static (string Target, string Newer, string Older) DeriveFixtureVersions(string currentVersion, int offset)
{
    var devMarker = currentVersion.IndexOf("-dev.", StringComparison.Ordinal);
    if (devMarker >= 0)
    {
        var corePart = currentVersion[..devMarker];
        var devParts = currentVersion[(devMarker + 5)..].Split('.');
        var devLast = int.Parse(devParts[^1], System.Globalization.CultureInfo.InvariantCulture);
        var devPrefix = devParts.Length > 1 ? string.Join(".", devParts[..^1]) + "." : string.Empty;
        var target = $"{corePart}-dev.{devPrefix}{devLast + 1 + offset}";
        var newer = $"{corePart}-dev.{devPrefix}{devLast + 99}";
        var coreParsed = Version.Parse(corePart);
        var older = coreParsed > new Version(1, 8, 0) ? "1.8.0-dev.1" : "0.1.0-dev.1";
        return (target, newer, older);
    }

    var parsed = Version.Parse(currentVersion);
    var patch = Math.Max(0, parsed.Build);
    var stableTarget = $"{parsed.Major}.{parsed.Minor}.{patch + 1 + offset}";
    var stableNewer = $"{parsed.Major}.{parsed.Minor}.{patch + 99}";
    var stableOlder = parsed > new Version(1, 8, 0) ? "1.8.0" : "0.1.0";
    return (stableTarget, stableNewer, stableOlder);
}

void Check(string name, Func<string> body, bool exclusive = false)
{
    var index = defined++;
    if (shard == "exclusive" ? !exclusive : shard.Length > 0 && (exclusive || index % shardCount != shardIndex)) return;
    try
    {
        var detail = body();
        results.Add((name, true, detail));
        Console.WriteLine($"PASS {name} {detail}");
    }
    catch (Exception exception)
    {
        results.Add((name, false, exception.GetType().Name + ": " + exception.Message));
        Console.WriteLine($"FAIL {name}: {exception}");
    }
}
static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
static T Throws<T>(Action action, string because) where T : Exception
{
    try { action(); }
    catch (T expected) { return expected; }
    throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + because);
}
byte[] Sign(byte[] bytes, ECDsa? signer = null) => (signer ?? key).SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
string Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

JsonObject ManifestNode(string version, byte[] installer, byte[] installerSignature, long seq, string minimum = Current)
{
    var name = InstallerUpdateProtocol.ExpectedInstallerFileName(version, arch);
    var url = InstallerUpdateProtocol.ExpectedDownloadUrl(version, name);
    return new JsonObject
    {
        ["schemaVersion"] = 4, ["manifestSequence"] = seq, ["appId"] = "cadence-studio", ["displayName"] = "Cadence Studio",
        ["platform"] = "windows", ["architecture"] = arch, ["channel"] = Channel, ["version"] = version,
        ["publishedAt"] = "2026-12-20T12:00:00Z", ["minimumVersion"] = minimum, ["updaterProtocolVersion"] = 4,
        ["minimumUpdaterProtocolVersion"] = 4, ["mandatory"] = false, ["mandatoryReason"] = null,
        ["releaseNotesUrl"] = "docs/releases/v" + version + ".md", ["changelogUrl"] = "CHANGELOG.md",
        ["installer"] = new JsonObject
        {
            ["packageKind"] = "inno-setup", ["installScope"] = "per-user", ["innoAppId"] = InstallerUpdateProtocol.InnoAppId,
            ["fileName"] = name, ["downloadUrl"] = url, ["size"] = installer.Length, ["sha256"] = Hex(installer),
            ["signature"] = new JsonObject
            {
                ["algorithm"] = "ecdsa-sha256", ["fileName"] = name + ".sig", ["downloadUrl"] = url + ".sig",
                ["size"] = installerSignature.Length, ["sha256"] = Hex(installerSignature), ["keyId"] = "cadence-test-only",
                ["publicKeySha256"] = testKeyFingerprint
            },
            ["authenticodeSignerThumbprint"] = null
        },
        ["source"] = new JsonObject { ["repositoryUrl"] = "https://github.com/MikereDD/Cadence-Studio", ["tag"] = "v" + version, ["commit"] = new string('a', 40) },
        ["rollback"] = new JsonObject { ["supported"] = true, ["retainVersions"] = 1, ["minimumRollbackVersion"] = Current }
    };
}
byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
InstallerSelection ValidateNode(JsonNode node, string installed = Current) =>
    InstallerManifestValidator.Validate(InstallerReleaseManifest.Parse(Bytes(node)), arch, installed);

var installerBytes = File.ReadAllBytes(fakeSetup);
var installerSig = Sign(installerBytes);

// ======================================================================== G1 offline controls
Check("G1.valid-manifest-eligible", () =>
{
    var s = ValidateNode(ManifestNode(Target, installerBytes, installerSig, 1));
    Require(s.Eligibility == InstallerEligibility.Eligible, s.Eligibility.ToString());
    return $"{Current} -> {Target} eligible";
});
Check("G1.same-version-not-reinstalled", () => { Require(ValidateNode(ManifestNode(Current, installerBytes, installerSig, 1)).Eligibility == InstallerEligibility.Current, "same"); return "Current"; });
Check("G1.downgrade-never-offered", () => { Require(ValidateNode(ManifestNode(Target, installerBytes, installerSig, 1), Newer).Eligibility == InstallerEligibility.NewerThanPublished, "down"); return "NewerThanPublished"; });
Check("G1.below-minimum-manual", () => { Require(ValidateNode(ManifestNode(Target, installerBytes, installerSig, 1, minimum: Current), Older).Eligibility == InstallerEligibility.BelowMinimumVersion, "min"); return "BelowMinimumVersion"; });
Check("G1.fixture-version-derivation-stable-and-dev", () =>
{
    foreach (var (sample, expectDev) in new[] { ("1.8.1", false), ("1.9.0", false), ("1.10.0-dev.1", true) })
    {
        var (t, n, o) = DeriveFixtureVersions(sample, 0);
        Require(ReleaseVersion.TryParse(sample, out var vc), $"Unparseable sample {sample}");
        Require(ReleaseVersion.TryParse(t, out var vt), $"Unparseable target {t}");
        Require(ReleaseVersion.TryParse(n, out var vn), $"Unparseable newer {n}");
        Require(ReleaseVersion.TryParse(o, out var vo), $"Unparseable older {o}");
        Require(vc!.IsDevelopment == expectDev && vt!.IsDevelopment == expectDev && vn!.IsDevelopment == expectDev && vo!.IsDevelopment == expectDev,
            $"Channel kind mismatch for {sample}: {o}, {t}, {n}");
        Require(vo.CompareTo(vc) < 0 && vc.CompareTo(vt) < 0 && vt.CompareTo(vn) < 0,
            $"Ordering violated for {sample}: {o} < {sample} < {t} < {n}");
    }
    return "1.8.1, 1.9.0, 1.10.0-dev.1 derived consistently";
});
Check("G1.transaction-rejects-equal-version", () =>
{
    var root = Path.Combine(work, "tx-equal");
    var txId = Guid.NewGuid().ToString("N");
    var staging = InstallerTransactionStore.StagingFor(txId);
    var instName = InstallerUpdateProtocol.ExpectedInstallerFileName(Current, arch);
    var tx = new InstallerUpdateTransaction
    {
        FormatVersion = InstallerUpdateTransaction.CurrentFormatVersion,
        TransactionId = txId,
        AppId = ProductInfo.AppId,
        State = InstallerUpdateState.Prepared,
        CreatedUtc = DateTimeOffset.UtcNow,
        CurrentVersion = Current,
        TargetVersion = Current,
        ManifestSequence = 1,
        ManifestSha256 = new string('a', 64),
        InstallRoot = root,
        InstalledExecutable = Path.Combine(root, InstallerUpdateProtocol.InstalledExecutableName),
        StagingRoot = staging,
        ManifestPath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName),
        ManifestSignaturePath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName),
        InstallerPath = Path.Combine(staging, "payload", instName),
        InstallerSignaturePath = Path.Combine(staging, "payload", instName + ".sig"),
        RunnerRoot = Path.Combine(staging, "runner"),
        BackupRoot = Path.Combine(staging, "backup"),
        SetupLogPath = Path.Combine(staging, "setup.log"),
        HealthMarkerPath = Path.Combine(staging, "health.json"),
        HealthToken = new string('b', 64),
        ProcessId = Environment.ProcessId,
        ProcessStartUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks,
        RecoveryAttempts = 0
    };
    return Throws<InvalidDataException>(() => InstallerTransactionStore.Validate(tx, tx.TransactionFile, root, requireFresh: false), "equal-version transaction").Message;
});
Check("G1.transaction-rejects-downgrade", () =>
{
    var root = Path.Combine(work, "tx-downgrade");
    foreach (var (fromVer, toVer) in new[] { (Target, Current), (Current, Older) })
    {
        var txId = Guid.NewGuid().ToString("N");
        var staging = InstallerTransactionStore.StagingFor(txId);
        var instName = InstallerUpdateProtocol.ExpectedInstallerFileName(toVer, arch);
        var tx = new InstallerUpdateTransaction
        {
            FormatVersion = InstallerUpdateTransaction.CurrentFormatVersion,
            TransactionId = txId,
            AppId = ProductInfo.AppId,
            State = InstallerUpdateState.Prepared,
            CreatedUtc = DateTimeOffset.UtcNow,
            CurrentVersion = fromVer,
            TargetVersion = toVer,
            ManifestSequence = 1,
            ManifestSha256 = new string('a', 64),
            InstallRoot = root,
            InstalledExecutable = Path.Combine(root, InstallerUpdateProtocol.InstalledExecutableName),
            StagingRoot = staging,
            ManifestPath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName),
            ManifestSignaturePath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName),
            InstallerPath = Path.Combine(staging, "payload", instName),
            InstallerSignaturePath = Path.Combine(staging, "payload", instName + ".sig"),
            RunnerRoot = Path.Combine(staging, "runner"),
            BackupRoot = Path.Combine(staging, "backup"),
            SetupLogPath = Path.Combine(staging, "setup.log"),
            HealthMarkerPath = Path.Combine(staging, "health.json"),
            HealthToken = new string('b', 64),
            ProcessId = Environment.ProcessId,
            ProcessStartUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks,
            RecoveryAttempts = 0
        };
        Throws<InvalidDataException>(() => InstallerTransactionStore.Validate(tx, tx.TransactionFile, root, requireFresh: false), $"downgrade {fromVer} -> {toVer}");
    }
    return $"{Target}->{Current} and {Current}->{Older} rejected";
});
Check("G1.transaction-rejects-cross-channel", () =>
{
    var root = Path.Combine(work, "tx-cross-channel");
    var txId = Guid.NewGuid().ToString("N");
    var staging = InstallerTransactionStore.StagingFor(txId);
    var crossTarget = Current.Contains("-dev.", StringComparison.Ordinal) ? "9.9.9" : "9.9.9-dev.1";
    var instName = InstallerUpdateProtocol.ExpectedInstallerFileName(crossTarget, arch);
    var tx = new InstallerUpdateTransaction
    {
        FormatVersion = InstallerUpdateTransaction.CurrentFormatVersion,
        TransactionId = txId,
        AppId = ProductInfo.AppId,
        State = InstallerUpdateState.Prepared,
        CreatedUtc = DateTimeOffset.UtcNow,
        CurrentVersion = Current,
        TargetVersion = crossTarget,
        ManifestSequence = 1,
        ManifestSha256 = new string('a', 64),
        InstallRoot = root,
        InstalledExecutable = Path.Combine(root, InstallerUpdateProtocol.InstalledExecutableName),
        StagingRoot = staging,
        ManifestPath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName),
        ManifestSignaturePath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName),
        InstallerPath = Path.Combine(staging, "payload", instName),
        InstallerSignaturePath = Path.Combine(staging, "payload", instName + ".sig"),
        RunnerRoot = Path.Combine(staging, "runner"),
        BackupRoot = Path.Combine(staging, "backup"),
        SetupLogPath = Path.Combine(staging, "setup.log"),
        HealthMarkerPath = Path.Combine(staging, "health.json"),
        HealthToken = new string('b', 64),
        ProcessId = Environment.ProcessId,
        ProcessStartUtcTicks = DateTime.UtcNow.AddSeconds(-1).Ticks,
        RecoveryAttempts = 0
    };
    return Throws<InvalidDataException>(() => InstallerTransactionStore.Validate(tx, tx.TransactionFile, root, requireFresh: false), "cross-channel transaction").Message;
});

Check("N02.reused-parent-pid-of-unopenable-older-process-is-quiet", () =>
{
    var root = Path.Combine(work, "n02-older-ppl");
    var txId = Guid.NewGuid().ToString("N");
    var staging = InstallerTransactionStore.StagingFor(txId);
    var instName = InstallerUpdateProtocol.ExpectedInstallerFileName(Target, arch);
    var setupStarted = DateTime.UtcNow.AddMinutes(-1).Ticks;
    var tx = new InstallerUpdateTransaction
    {
        FormatVersion = InstallerUpdateTransaction.CurrentFormatVersion,
        TransactionId = txId,
        AppId = ProductInfo.AppId,
        State = InstallerUpdateState.InstallerRunning,
        CreatedUtc = DateTimeOffset.UtcNow,
        CurrentVersion = Current,
        TargetVersion = Target,
        ManifestSequence = 1,
        ManifestSha256 = new string('a', 64),
        InstallRoot = root,
        InstalledExecutable = Path.Combine(root, InstallerUpdateProtocol.InstalledExecutableName),
        StagingRoot = staging,
        ManifestPath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName),
        ManifestSignaturePath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName),
        InstallerPath = Path.Combine(staging, "payload", instName),
        InstallerSignaturePath = Path.Combine(staging, "payload", instName + ".sig"),
        RunnerRoot = Path.Combine(staging, "runner"),
        BackupRoot = Path.Combine(staging, "backup"),
        SetupLogPath = Path.Combine(staging, "setup.log"),
        HealthMarkerPath = Path.Combine(staging, "health.json"),
        HealthToken = new string('b', 64),
        ProcessId = Environment.ProcessId,
        ProcessStartUtcTicks = DateTime.UtcNow.AddMinutes(-2).Ticks,
        RecoveryAttempts = 0,
        SetupProcessId = 16536,
        SetupProcessStartUtcTicks = setupStarted,
        SetupBootIdentity = WindowsBootSession.Identity()
    };
    var olderPpl = new SetupActivityProbe.ProcessEntry(33908, 16536, "csrss.exe", DateTime.UtcNow.AddDays(-3).Ticks);
    var obs = SetupActivityProbe.Evaluate(tx, [olderPpl], e => (SetupActivityProbe.Lookup.Found, e.CreateUtcTicks!.Value), bootRestarted: false);
    Require(obs.Activity == SetupActivity.Quiet, $"Expected Quiet for older PPL child, got {obs.Activity}: {obs.Detail}");

    // Also exercise live host snapshot: find any real unopenable process whose parent PID is gone and started earlier.
    var live = SetupActivityProbe.Snapshot();
    var liveIds = live.Select(p => p.Id).ToHashSet();
    var realOrphanPpl = live.FirstOrDefault(p => p.Id > 4 && p.ParentId > 4 && !liveIds.Contains(p.ParentId) && p.CreateUtcTicks is long ct && ct < setupStarted);
    if (realOrphanPpl is not null)
    {
        var liveObs = SetupActivityProbe.Observe(tx with { SetupProcessId = realOrphanPpl.ParentId });
        Require(liveObs.Activity == SetupActivity.Quiet, $"Live host N-02 repro failed for {realOrphanPpl.Name} (PID {realOrphanPpl.Id}, PPID {realOrphanPpl.ParentId}): {liveObs.Activity} {liveObs.Detail}");
        return $"unit Quiet; live host Quiet for {realOrphanPpl.Name} (PPID {realOrphanPpl.ParentId})";
    }
    return "unit Quiet (no orphaned PPL on host)";
});
Check("N02.unopenable-child-started-after-setup-still-active", () =>
{
    var root = Path.Combine(work, "n02-newer-ppl");
    var txId = Guid.NewGuid().ToString("N");
    var staging = InstallerTransactionStore.StagingFor(txId);
    var instName = InstallerUpdateProtocol.ExpectedInstallerFileName(Target, arch);
    var setupStarted = DateTime.UtcNow.AddMinutes(-2).Ticks;
    var tx = new InstallerUpdateTransaction
    {
        FormatVersion = InstallerUpdateTransaction.CurrentFormatVersion,
        TransactionId = txId,
        AppId = ProductInfo.AppId,
        State = InstallerUpdateState.InstallerRunning,
        CreatedUtc = DateTimeOffset.UtcNow,
        CurrentVersion = Current,
        TargetVersion = Target,
        ManifestSequence = 1,
        ManifestSha256 = new string('a', 64),
        InstallRoot = root,
        InstalledExecutable = Path.Combine(root, InstallerUpdateProtocol.InstalledExecutableName),
        StagingRoot = staging,
        ManifestPath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName),
        ManifestSignaturePath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName),
        InstallerPath = Path.Combine(staging, "payload", instName),
        InstallerSignaturePath = Path.Combine(staging, "payload", instName + ".sig"),
        RunnerRoot = Path.Combine(staging, "runner"),
        BackupRoot = Path.Combine(staging, "backup"),
        SetupLogPath = Path.Combine(staging, "setup.log"),
        HealthMarkerPath = Path.Combine(staging, "health.json"),
        HealthToken = new string('b', 64),
        ProcessId = Environment.ProcessId,
        ProcessStartUtcTicks = DateTime.UtcNow.AddMinutes(-3).Ticks,
        RecoveryAttempts = 0,
        SetupProcessId = 22222,
        SetupProcessStartUtcTicks = setupStarted,
        SetupBootIdentity = WindowsBootSession.Identity()
    };
    var newerChild = new SetupActivityProbe.ProcessEntry(22223, 22222, "elevated-helper.exe", DateTime.UtcNow.AddMinutes(-1).Ticks);
    var obs = SetupActivityProbe.Evaluate(tx, [newerChild], e => (SetupActivityProbe.Lookup.Found, e.CreateUtcTicks!.Value), bootRestarted: false);
    Require(obs.Activity == SetupActivity.Active, $"Expected Active for child started after Setup, got {obs.Activity}: {obs.Detail}");
    return obs.Detail;
});
Check("N02.unopenable-child-without-kernel-createtime-fails-closed", () =>
{
    var root = Path.Combine(work, "n02-null-createtime");
    var txId = Guid.NewGuid().ToString("N");
    var staging = InstallerTransactionStore.StagingFor(txId);
    var instName = InstallerUpdateProtocol.ExpectedInstallerFileName(Target, arch);
    var tx = new InstallerUpdateTransaction
    {
        FormatVersion = InstallerUpdateTransaction.CurrentFormatVersion,
        TransactionId = txId,
        AppId = ProductInfo.AppId,
        State = InstallerUpdateState.InstallerRunning,
        CreatedUtc = DateTimeOffset.UtcNow,
        CurrentVersion = Current,
        TargetVersion = Target,
        ManifestSequence = 1,
        ManifestSha256 = new string('a', 64),
        InstallRoot = root,
        InstalledExecutable = Path.Combine(root, InstallerUpdateProtocol.InstalledExecutableName),
        StagingRoot = staging,
        ManifestPath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName),
        ManifestSignaturePath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName),
        InstallerPath = Path.Combine(staging, "payload", instName),
        InstallerSignaturePath = Path.Combine(staging, "payload", instName + ".sig"),
        RunnerRoot = Path.Combine(staging, "runner"),
        BackupRoot = Path.Combine(staging, "backup"),
        SetupLogPath = Path.Combine(staging, "setup.log"),
        HealthMarkerPath = Path.Combine(staging, "health.json"),
        HealthToken = new string('b', 64),
        ProcessId = Environment.ProcessId,
        ProcessStartUtcTicks = DateTime.UtcNow.AddMinutes(-3).Ticks,
        RecoveryAttempts = 0,
        SetupProcessId = 33333,
        SetupProcessStartUtcTicks = DateTime.UtcNow.AddMinutes(-2).Ticks,
        SetupBootIdentity = WindowsBootSession.Identity()
    };
    var unknownChild = new SetupActivityProbe.ProcessEntry(33334, 33333, "opaque.exe", null);
    var obs = SetupActivityProbe.Evaluate(tx, [unknownChild], _ => (SetupActivityProbe.Lookup.Unknown, 0), bootRestarted: false);
    Require(obs.Activity == SetupActivity.Unknown, $"Expected Unknown when CreateTime unavailable, got {obs.Activity}: {obs.Detail}");
    return obs.Detail;
});
Check("N02.reused-setup-pid-by-unopenable-newer-process-sets-reuse-bound", () =>
{
    var root = Path.Combine(work, "n02-reused-setup-pid");
    var txId = Guid.NewGuid().ToString("N");
    var staging = InstallerTransactionStore.StagingFor(txId);
    var instName = InstallerUpdateProtocol.ExpectedInstallerFileName(Target, arch);
    var setupStarted = DateTime.UtcNow.AddMinutes(-5).Ticks;
    var reusedAt = DateTime.UtcNow.AddMinutes(-2).Ticks;
    var tx = new InstallerUpdateTransaction
    {
        FormatVersion = InstallerUpdateTransaction.CurrentFormatVersion,
        TransactionId = txId,
        AppId = ProductInfo.AppId,
        State = InstallerUpdateState.InstallerRunning,
        CreatedUtc = DateTimeOffset.UtcNow,
        CurrentVersion = Current,
        TargetVersion = Target,
        ManifestSequence = 1,
        ManifestSha256 = new string('a', 64),
        InstallRoot = root,
        InstalledExecutable = Path.Combine(root, InstallerUpdateProtocol.InstalledExecutableName),
        StagingRoot = staging,
        ManifestPath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestFileName),
        ManifestSignaturePath = Path.Combine(staging, "manifest", InstallerUpdateProtocol.ManifestSignatureFileName),
        InstallerPath = Path.Combine(staging, "payload", instName),
        InstallerSignaturePath = Path.Combine(staging, "payload", instName + ".sig"),
        RunnerRoot = Path.Combine(staging, "runner"),
        BackupRoot = Path.Combine(staging, "backup"),
        SetupLogPath = Path.Combine(staging, "setup.log"),
        HealthMarkerPath = Path.Combine(staging, "health.json"),
        HealthToken = new string('b', 64),
        ProcessId = Environment.ProcessId,
        ProcessStartUtcTicks = DateTime.UtcNow.AddMinutes(-6).Ticks,
        RecoveryAttempts = 0,
        SetupProcessId = 44444,
        SetupProcessStartUtcTicks = setupStarted,
        SetupBootIdentity = WindowsBootSession.Identity()
    };
    var reusedParent = new SetupActivityProbe.ProcessEntry(44444, 100, "new-service.exe", reusedAt);
    var childOfReused = new SetupActivityProbe.ProcessEntry(44445, 44444, "service-child.exe", DateTime.UtcNow.AddMinutes(-1).Ticks);
    var obsQuiet = SetupActivityProbe.Evaluate(tx, [reusedParent, childOfReused], e => (SetupActivityProbe.Lookup.Found, e.CreateUtcTicks!.Value), bootRestarted: false);
    Require(obsQuiet.Activity == SetupActivity.Quiet, $"Expected Quiet for child started after PID reuse, got {obsQuiet.Activity}: {obsQuiet.Detail}");

    var childOfSetup = new SetupActivityProbe.ProcessEntry(44446, 44444, "setup-child.exe", DateTime.UtcNow.AddMinutes(-4).Ticks);
    var obsActive = SetupActivityProbe.Evaluate(tx, [reusedParent, childOfReused, childOfSetup], e => (SetupActivityProbe.Lookup.Found, e.CreateUtcTicks!.Value), bootRestarted: false);
    Require(obsActive.Activity == SetupActivity.Active, $"Expected Active for child started before PID reuse, got {obsActive.Activity}: {obsActive.Detail}");
    return "post-reuse child Quiet; pre-reuse child Active";
});

var negative = new (string Name, Action<JsonObject> Mutate)[]
{
    ("schema-3", n => n["schemaVersion"] = 3),
    ("wrong-app", n => n["appId"] = "couchlink"),
    ("wrong-channel", n => n["channel"] = wrongChannel),
    ("wrong-arch", n => n["architecture"] = arch == "win-x64" ? "win-arm64" : "win-x64"),
    ("protocol-3", n => n["updaterProtocolVersion"] = 3),
    ("min-protocol-3", n => n["minimumUpdaterProtocolVersion"] = 3),
    ("zip-package", n => n["installer"]!["packageKind"] = "zip"),
    ("machine-scope", n => n["installer"]!["installScope"] = "per-machine"),
    ("foreign-inno-appid", n => n["installer"]!["innoAppId"] = "00000000-0000-0000-0000-000000000000"),
    ("renamed-installer", n => n["installer"]!["fileName"] = "Setup.exe"),
    ("foreign-origin", n => n["installer"]!["downloadUrl"] = $"https://example.com/CadenceStudio-{Target}-" + arch + "-Setup.exe"),
    ("zip-alias", n => n["installer"]!["fileName"] = $"Cadence-Studio-v{Target}-{arch}.zip"),
    ("uppercase-hash", n => n["installer"]!["sha256"] = n["installer"]!["sha256"]!.GetValue<string>().ToUpperInvariant()),
    ("unpinned-authenticode", n => n["installer"]!["authenticodeSignerThumbprint"] = new string('A', 40)),
    ("pending-key", n => n["installer"]!["signature"]!["keyId"] = "cadence-test-pending"),
    ("retired-key", n => n["installer"]!["signature"]!["keyId"] = "cadence-test-retired"),
    ("revoked-key", n => n["installer"]!["signature"]!["keyId"] = "cadence-test-revoked"),
    ("recovery-role-key", n => n["installer"]!["signature"]!["keyId"] = "cadence-test-recovery"),
    ("unknown-key", n => n["installer"]!["signature"]!["keyId"] = "attacker"),
    ("wrong-fingerprint", n => n["installer"]!["signature"]!["publicKeySha256"] = new string('0', 64)),
    ("wrong-tag", n => n["source"]!["tag"] = "v9.9.9"),
    ("no-rollback", n => n["rollback"]!["supported"] = false),
    ("unknown-property", n => n["arguments"] = "/DIR=C:\\Windows"),
    ("installer-arguments", n => n["installer"]!["arguments"] = "/DIR=C:\\Windows"),
};
foreach (var (name, mutate) in negative)
    Check("G1.reject." + name, () =>
    {
        var node = ManifestNode(Target, installerBytes, installerSig, 1);
        mutate(node);
        var e = Throws<InvalidDataException>(() => ValidateNode(node), name);
        return e.Message;
    });
Check("G1.reject.duplicate-property", () =>
{
    var text = Encoding.UTF8.GetString(Bytes(ManifestNode(Target, installerBytes, installerSig, 1)));
    text = text.Replace($"\"version\": \"{Target}\",", $"\"version\": \"{Target}\", \"version\": \"9.9.9\",");
    return Throws<InvalidDataException>(() => InstallerReleaseManifest.Parse(Encoding.UTF8.GetBytes(text)), "dup").Message;
});

Check("G1.manifest-signature-tamper", () =>
{
    var bytes = Bytes(ManifestNode(Target, installerBytes, installerSig, 1));
    var sig = Sign(bytes);
    ReleaseManifestAuthentication.VerifyExact(bytes, sig);
    bytes[^3] ^= 1;
    return Throws<InvalidDataException>(() => ReleaseManifestAuthentication.VerifyExact(bytes, sig), "tamper").Message;
});
Check("G1.manifest-wrong-signer", () =>
{
    using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var bytes = Bytes(ManifestNode(Target, installerBytes, installerSig, 1));
    return Throws<InvalidDataException>(() => ReleaseManifestAuthentication.VerifyExact(bytes, Sign(bytes, other)), "signer").Message;
});

Check("G1.replay-rollback-and-equivocation", () =>
{
    var store = new ManifestReplayStateStore(Path.Combine(work, "replay-unit"));
    Require(store.Observe(10, new string('1', 64), "2026-12-20T00:00:00Z"), "advance");
    Require(!store.Observe(10, new string('1', 64), "2026-12-20T00:00:00Z"), "same bytes accepted without advance");
    Throws<InvalidDataException>(() => store.Observe(9, new string('2', 64), "2026-12-20T00:00:00Z"), "rollback");
    Throws<InvalidDataException>(() => store.Observe(10, new string('3', 64), "2026-12-20T00:00:00Z"), "equivocation");
    Require(store.Current() == (10, new string('1', 64)), "high-water");
    return "seq 9 rejected; seq 10 different bytes rejected";
});

Check("G1.legacy-clients-cannot-select-installer-release", () =>
{
    // v1.7.0/v1.8.0 deserialize release-manifest.json with unknown members disallowed and require schema 3
    // plus a ZIP asset. The installer document lives at a different path and fails every legacy gate.
    Require(InstallerUpdateProtocol.ManifestFileName != "release-manifest.json", "separate document");
    var bytes = Bytes(ManifestNode(Target, installerBytes, installerSig, 1));
    var legacyOptions = new JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    Throws<JsonException>(() => JsonSerializer.Deserialize<ReleaseManifest>(bytes, legacyOptions), "legacy deserializer");
    var node = ManifestNode(Target, installerBytes, installerSig, 1);
    node.Remove("installer");
    var legacy = JsonSerializer.Deserialize<ReleaseManifest>(Bytes(node), legacyOptions)!;
    Require(!ReleaseManifestValidator.TryValidateForCadence(legacy, arch, out _, out _, out var error), "legacy validator accepted");
    return "legacy: " + error;
});

Check("G1.installer-materials", () =>
{
    var dir = Path.Combine(work, "materials");
    Directory.CreateDirectory(dir);
    var manifest = InstallerReleaseManifest.Parse(Bytes(ManifestNode(Target, installerBytes, installerSig, 1)));
    var path = Path.Combine(dir, manifest.Installer.FileName);
    var sigPath = path + ".sig";
    File.WriteAllBytes(path, installerBytes);
    File.WriteAllBytes(sigPath, installerSig);
    using (var held = InstallerMaterials.OpenVerified(path, sigPath, manifest.Installer))
    {
        Throws<IOException>(() => File.WriteAllBytes(path, [1]), "verified installer must be write-locked while held");
        Throws<IOException>(() => File.Delete(path), "verified installer must be delete-locked while held");
    }
    var tampered = (byte[])installerBytes.Clone();
    tampered[tampered.Length / 2] ^= 0x40;
    File.WriteAllBytes(path, tampered);
    var m1 = Throws<InvalidDataException>(() => InstallerMaterials.OpenVerified(path, sigPath, manifest.Installer), "tamper").Message;
    File.WriteAllBytes(path, installerBytes);
    using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var foreignSig = Sign(installerBytes, other);
    var node = ManifestNode(Target, installerBytes, foreignSig, 1);
    var foreign = InstallerReleaseManifest.Parse(Bytes(node));
    File.WriteAllBytes(sigPath, foreignSig);
    var m2 = Throws<InvalidDataException>(() => InstallerMaterials.OpenVerified(path, sigPath, foreign.Installer), "foreign signer").Message;
    File.WriteAllBytes(sigPath, installerSig);
    File.AppendAllText(path, "x");
    var m3 = Throws<InvalidDataException>(() => InstallerMaterials.OpenVerified(path, sigPath, manifest.Installer), "size").Message;
    return $"tamper: {m1} | foreign signer: {m2} | size: {m3}";
});

Check("G1.discovery-end-to-end", () =>
{
    var replay = new ManifestReplayStateStore(Path.Combine(work, "replay-discovery"));
    var bytes = Bytes(ManifestNode(Target, installerBytes, installerSig, 50));
    var feed = new MemoryFeed(bytes, Sign(bytes));
    var result = new InstallerUpdateDiscovery(feed, replay).CheckAsync(Current).GetAwaiter().GetResult();
    Require(result.State == InstallerCheckState.UpdateAvailable, result.Message);
    var older = Bytes(ManifestNode(Target, installerBytes, installerSig, 49));
    var replayed = new InstallerUpdateDiscovery(new MemoryFeed(older, Sign(older)), replay).CheckAsync(Current).GetAwaiter().GetResult();
    Require(replayed.State == InstallerCheckState.Rejected, "replay accepted: " + replayed.Message);
    var unpublished = new InstallerUpdateDiscovery(new MemoryFeed(null, null), replay).CheckAsync(Current).GetAwaiter().GetResult();
    Require(unpublished.State == InstallerCheckState.Unavailable, unpublished.Message);
    return result.Message + " | replay: " + replayed.Message;
});

// Sandbox finding: Process.MainModule is null until the loader populates the module list, so identity
// checks on a just-launched process threw NullReferenceException (restored version reported unhealthy).
Check("P.process-image-path-immediately-after-start", () =>
{
    var dir = Path.Combine(work, "image-path");
    Directory.CreateDirectory(dir);
    foreach (var file in Directory.GetFiles(fakeCadence))
        if (Path.GetExtension(file) is ".exe" or ".dll" or ".json") File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), true);
    File.WriteAllText(Path.Combine(dir, "fake-version.txt"), Current);
    File.WriteAllText(Path.Combine(dir, "fake-unhealthy"), "exit at once");
    var exe = Path.Combine(dir, "CadenceStudio.exe");
    for (var i = 0; i < 20; i++)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true })!;
        var path = CadenceStudio.Core.Updates.ProcessImage.PathOf(p);
        Require(CadenceStudio.Core.Updates.UpdateTransactionPaths.Same(path, exe), "image path " + path);
        if (!p.WaitForExit(10000)) p.Kill();
    }
    return "20 immediate queries matched";
});

// ======================================================================== installation fixtures
var payloadOld = MakePayload(Current, healthy: true);
var payloadNew = MakePayload(Target, healthy: true);
var payloadBroken = MakePayload(Target, healthy: false, label: "broken");

string MakePayload(string version, bool healthy, string? label = null, string[]? retired = null, Dictionary<string, string>? extra = null)
{
    var dir = Path.Combine(work, "payload-" + (label ?? version));
    Directory.CreateDirectory(Path.Combine(dir, "updater"));
    foreach (var file in Directory.GetFiles(fakeCadence))
        if (Path.GetExtension(file) is ".exe" or ".dll" or ".json") File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
    File.WriteAllText(Path.Combine(dir, "fake-version.txt"), version);
    File.WriteAllText(Path.Combine(dir, "updater", "CadenceStudio.Updater.exe"), "updater-" + version);
    File.WriteAllText(Path.Combine(dir, $"only-in-{version}.txt"), version);
    File.WriteAllText(Path.Combine(dir, "shared.txt"), "shared " + version);
    if (!healthy) File.WriteAllText(Path.Combine(dir, "fake-unhealthy"), "broken release");
    foreach (var (name, text) in extra ?? []) File.WriteAllText(Path.Combine(dir, name), text);
    var receipt = new JsonObject
    {
        ["formatVersion"] = 1, ["appId"] = "cadence-studio", ["innoAppId"] = InstallerUpdateProtocol.InnoAppId,
        ["version"] = version, ["architecture"] = arch, ["files"] = new JsonObject()
    };
    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        receipt["files"]![Path.GetRelativePath(dir, file).Replace('\\', '/')] = InstallerMaterials.Sha256File(file);
    if (retired is not null) receipt["retired"] = new JsonArray(retired.Select(x => (JsonNode)x).ToArray());
    File.WriteAllText(Path.Combine(dir, InstallerUpdateProtocol.ReceiptFileName), receipt.ToJsonString());
    return dir;
}

Fixture NewInstallation(string label)
{
    var root = Path.Combine(work, "inst-" + label);
    var install = Path.Combine(root, "Cadence Studio");
    var group = Path.Combine(root, "StartMenu", "Cadence Studio");
    var desktop = Path.Combine(root, "Desktop", "Cadence Studio.lnk");
    Directory.CreateDirectory(install);
    Directory.CreateDirectory(group);
    Directory.CreateDirectory(Path.GetDirectoryName(desktop)!);
    foreach (var file in Directory.GetFiles(payloadOld, "*", SearchOption.AllDirectories))
    {
        var destination = Path.Combine(install, Path.GetRelativePath(payloadOld, file));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(file, destination);
    }
    File.WriteAllText(Path.Combine(install, "unins000.exe"), "inno uninstaller");
    File.WriteAllText(Path.Combine(install, "unins000.dat"), "inno uninstall log 1.8.1" + Environment.NewLine);
    Directory.CreateDirectory(Path.Combine(install, "foreign"));
    File.WriteAllText(Path.Combine(install, "foreign", "user-notes.txt"), "foreign nested sentinel");
    File.WriteAllText(Path.Combine(install, "extras.txt"), "foreign root sentinel");
    File.WriteAllText(Path.Combine(group, "Cadence Studio.lnk"), "shortcut-1.8.1");
    File.WriteAllText(Path.Combine(group, "Release Notes.lnk"), "notes-1.8.1");
    File.WriteAllText(desktop, "desktop-1.8.1");
    var registration = Path.Combine(root, "registration.json");
    var values = new List<Dictionary<string, string>>
    {
        new() { ["Name"] = "Inno Setup: App Path", ["Kind"] = "String", ["Data"] = install },
        new() { ["Name"] = "InstallLocation", ["Kind"] = "String", ["Data"] = install + "\\" },
        new() { ["Name"] = "DisplayVersion", ["Kind"] = "String", ["Data"] = Current },
        new() { ["Name"] = "UninstallString", ["Kind"] = "String", ["Data"] = $"\"{install}\\unins000.exe\"" },
        new() { ["Name"] = "Inno Setup: Icon Group", ["Kind"] = "String", ["Data"] = "Cadence Studio" },
        new() { ["Name"] = "Inno Setup: Selected Tasks", ["Kind"] = "String", ["Data"] = "desktopicon" },
        new() { ["Name"] = "EstimatedSize", ["Kind"] = "DWord", ["Data"] = "12345" },
    };
    File.WriteAllText(registration, JsonSerializer.Serialize(values));
    return new Fixture(install, group, desktop, new JsonRegistrationStore(registration), registration);
}

(InstallerUpdateTransaction T, CoordinatorEnvironment Env, string Plan) Stage(Fixture f, string label, int exitCode = 0,
    int copyLimit = int.MaxValue, string? payload = null, bool hang = false, Func<string, bool>? reboot = null, TimeSpan? setupTimeout = null,
    Func<string>? boot = null, Func<InstallerUpdateTransaction, SetupObservation>? observe = null, Func<string, long>? freeSpace = null,
    int orphanWorker = 0, string workerName = "", string extraShortcut = "", TimeSpan? healthTimeout = null)
{
    // Any previously relaunched instance (e.g. after a rollback) exits first, as a user would close it.
    for (var i = 0; i < 100 && InstallerUpdateCoordinator.AnyInstalledApplicationRunning(Path.Combine(f.Install, "CadenceStudio.exe")); i++) Thread.Sleep(100);
    // The originating Cadence process has already exited before the coordinator starts (standard rule 13).
    using (var app = Process.Start(new ProcessStartInfo(Path.Combine(f.Install, "CadenceStudio.exe")) { UseShellExecute = false })!)
    {
        app.WaitForExit();
        var ticks = app.StartTime.ToUniversalTime().Ticks;
        var seq = ++sequence;
        var manifestBytes = Bytes(ManifestNode(Target, installerBytes, installerSig, seq));
        new ManifestReplayStateStore().Observe(seq, Hex(manifestBytes), "2026-12-20T12:00:00Z");
        var manifest = InstallerReleaseManifest.Parse(manifestBytes);
        var t = InstallerTransactionStore.Prepare(f.Install, manifestBytes, Sign(manifestBytes), manifest, app.Id, ticks);
        File.WriteAllBytes(t.InstallerPath, installerBytes);
        File.WriteAllBytes(t.InstallerSignaturePath, installerSig);
        using (InstallerTransactionStore.AcquireLock(t))
            t = InstallerTransactionStore.Transition(t, InstallerUpdateState.MaterialsVerified, "test staging verified");
        var plan = Path.Combine(work, "plan-" + label + ".json");
        File.WriteAllText(plan, JsonSerializer.Serialize(new
        {
            installRoot = f.Install, payloadRoot = payload ?? payloadNew, registrationFile = f.RegistrationFile,
            groupDirectory = f.Group, desktopShortcut = f.Desktop, version = Target, exitCode, copyLimit, hang, orphanWorker, workerName, extraShortcut,
            ranMarker = Path.Combine(work, "setup-ran-" + label + ".txt")
        }));
        Environment.SetEnvironmentVariable("CADENCE_FAKE_SETUP_PLAN", plan);
        var env = new CoordinatorEnvironment
        {
            Registration = f.Registration,
            Shortcuts = _ => new ShortcutLocations(f.Group, f.Desktop),
            RebootPendingFor = reboot ?? (_ => false),
            ApplicationExitTimeout = TimeSpan.FromSeconds(10),
            SetupTimeout = setupTimeout ?? TimeSpan.FromSeconds(60),
            HealthTimeout = healthTimeout ?? TimeSpan.FromSeconds(20),
            FreeSpaceMarginBytes = 1024 * 1024,
            CoordinatorMutexName = coordinatorMutex,
            BootIdentity = boot ?? WindowsBootSession.Identity,
            ObserveSetup = observe ?? SetupActivityProbe.Observe,
            AvailableFreeSpace = freeSpace ?? (root => new DriveInfo(root).AvailableFreeSpace)
        };
        return (t, env, plan);
    }
}

Dictionary<string, string> State(Fixture f)
{
    var state = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var file in Directory.GetFiles(f.Install, "*", SearchOption.AllDirectories))
    {
        var relative = Path.GetRelativePath(f.Install, file).Replace('\\', '/');
        if (relative is "launches.log") continue;
        state["file:" + relative] = InstallerMaterials.Sha256File(file);
    }
    foreach (var file in Directory.GetFiles(f.Group)) state["group:" + Path.GetFileName(file)] = InstallerMaterials.Sha256File(file);
    if (File.Exists(f.Desktop)) state["desktop"] = InstallerMaterials.Sha256File(f.Desktop);
    foreach (var value in f.Registration.ReadUserRegistration()!) state["reg:" + value.Name] = value.Kind + "=" + value.Data;
    return state;
}
string Diff(Dictionary<string, string> a, Dictionary<string, string> b) =>
    string.Join(", ", a.Keys.Union(b.Keys).Where(k => !a.TryGetValue(k, out var x) || !b.TryGetValue(k, out var y) || x != y));
// Everything Setup touched is exactly as before. The one permitted difference is a partly written Inno
// temporary file: nothing proves who wrote it, so it must be preserved, and the journal must name it.
void RequireRestored(Dictionary<string, string> before, Fixture f, InstallerUpdateTransaction t)
{
    var after = State(f);
    foreach (var key in after.Keys.Where(k => !before.ContainsKey(k)).ToList())
    {
        var name = key["file:".Length..];
        Require(key.StartsWith("file:is-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal), "left behind: " + key);
        Require(File.ReadAllText(t.LogPath).Contains(name), "unreported residue: " + name);
        after.Remove(key);
    }
    Require(Diff(before, after) == "", "not restored: " + Diff(before, after));
}
InstallerUpdateTransaction Reload(InstallerUpdateTransaction t) => InstallerTransactionStore.Read(t.TransactionFile, t.InstallRoot, requireFresh: false);
string Journal(InstallerUpdateTransaction t) => string.Join(" > ", File.ReadAllLines(t.LogPath).Select(l => l.Split(' ')[5].TrimEnd(':')));

// ======================================================================== classification
Check("C.classify-coherent-installation", () =>
{
    var f = NewInstallation("classify");
    var i = InnoInstallationClassifier.Classify(f.Registration, f.Install, Current);
    return $"{i.Receipt.Files.Count} receipt files, uninstaller {Path.GetFileName(i.UninstallerPath)}";
});
var refusals = new (string Name, Action<Fixture> Damage)[]
{
    ("portable-no-registration", f => File.Delete(f.RegistrationFile)),
    ("machine-wide-duplicate", f => f.Registration.Machine = true),
    ("registered-elsewhere", f => f.SetValue("Inno Setup: App Path", Path.Combine(Path.GetTempPath(), "Elsewhere"))),
    ("version-mismatch", f => f.SetValue("DisplayVersion", Older)),
    ("uninstaller-missing", f => File.Delete(Path.Combine(f.Install, "unins000.exe"))),
    ("uninstall-log-missing", f => File.Delete(Path.Combine(f.Install, "unins000.dat"))),
    ("uninstaller-outside-root", f => f.SetValue("UninstallString", "\"C:\\Windows\\unins000.exe\"")),
    ("uninstall-command-arguments", f => f.SetValue("UninstallString", $"\"{f.Install}\\unins000.exe\" /SILENT")),
    ("receipt-missing-legacy-install", f => File.Delete(Path.Combine(f.Install, InstallerUpdateProtocol.ReceiptFileName))),
    ("payload-modified", f => File.AppendAllText(Path.Combine(f.Install, "shared.txt"), "tampered")),
    ("payload-file-missing", f => File.Delete(Path.Combine(f.Install, $"only-in-{Current}.txt"))),
};
foreach (var (name, damage) in refusals)
    Check("C.refuse." + name, () =>
    {
        var f = NewInstallation("refuse-" + name);
        damage(f);
        return Throws<InvalidDataException>(() => InnoInstallationClassifier.Classify(f.Registration, f.Install, Current), name).Message;
    });

// ======================================================================== G2/G3 coordinator lifecycle (fake Setup)
Check("L.update-commits-and-preserves-foreign-files", () =>
{
    var f = NewInstallation("happy");
    var (t, env, _) = Stage(f, "happy");
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.Committed && t.State == InstallerUpdateState.Committed, $"{outcome} {t.State} {t.Reason}");
    InnoInstallationClassifier.Classify(f.Registration, f.Install, Target);
    Require(File.ReadAllText(Path.Combine(f.Install, "foreign", "user-notes.txt")) == "foreign nested sentinel", "nested sentinel");
    Require(File.ReadAllText(Path.Combine(f.Install, "extras.txt")) == "foreign root sentinel", "root sentinel");
    Require(File.Exists(Path.Combine(f.Install, "unins000.exe")), "uninstaller preserved");
    Require(File.ReadAllText(Path.Combine(f.Install, "unins000.dat")).Contains("appended-by-" + Target), "uninstall log maintained by Setup");
    Require(File.Exists(Path.Combine(t.BackupRoot, "snapshot.json")), "one prior version retained");
    Require(File.ReadAllText(Path.Combine(f.Install, "launches.log")).Contains("--update-health"), "health launch");
    return Journal(t);
});

Check("L.replayed-handoff-refused-without-change", () =>
{
    var f = NewInstallation("replay");
    var (t, env, _) = Stage(f, "replay");
    Require(new InstallerUpdateCoordinator(env).Install(t.TransactionFile) == CoordinatorOutcome.Committed, "first");
    var before = State(f);
    var e = Throws<InvalidDataException>(() => new InstallerUpdateCoordinator(env).Install(t.TransactionFile), "replay");
    Require(Diff(before, State(f)) == "", "changed: " + Diff(before, State(f)));
    return e.Message;
});

Check("L.setup-failure-rolls-back-complete-state", () =>
{
    var f = NewInstallation("setupfail");
    var before = State(f);
    var (t, env, _) = Stage(f, "setupfail", exitCode: 4, copyLimit: 6);
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.RolledBack && t.State == InstallerUpdateState.RolledBack, $"{outcome} {t.State} {t.Reason}");
    RequireRestored(before, f, t);
    Require(File.ReadAllText(t.LogPath).Contains($"Restored {Current} confirmed startup health"), "prior health");
    return Journal(t);
});

Check("L.unhealthy-release-rolls-back", () =>
{
    var f = NewInstallation("unhealthy");
    var before = State(f);
    var (t, env, _) = Stage(f, "unhealthy", payload: payloadBroken);
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.RolledBack, $"{outcome} {t.State} {t.Reason}");
    var diff = Diff(before, State(f));
    Require(diff == "", "not restored: " + diff);
    Require(!File.Exists(Path.Combine(f.Install, "fake-unhealthy")), "new-only file left behind");
    return Journal(t);
});

Check("L.tampered-staging-refused-before-setup", () =>
{
    var f = NewInstallation("tamper");
    var before = State(f);
    var (t, env, plan) = Stage(f, "tamper");
    var bytes = File.ReadAllBytes(t.InstallerPath);
    bytes[100] ^= 1;
    File.WriteAllBytes(t.InstallerPath, bytes);
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.FailedUnchanged && t.State == InstallerUpdateState.Failed, $"{outcome} {t.State}");
    Require(!File.Exists(Path.Combine(work, "setup-ran-tamper.txt")), "Setup ran");
    Require(Diff(before, State(f)) == "", "changed");
    return t.Reason!;
});

Check("L.stale-handoff-refused-before-setup", () =>
{
    var f = NewInstallation("stale");
    var before = State(f);
    var (t, env, _) = Stage(f, "stale");
    new ManifestReplayStateStore().Observe(++sequence, new string('9', 64), "2026-12-21T00:00:00Z");
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.FailedUnchanged && !File.Exists(Path.Combine(work, "setup-ran-stale.txt")), outcome.ToString());
    Require(Diff(before, State(f)) == "", "changed");
    return t.Reason!;
});

Check("L.collision-modified-payload-refused", () =>
{
    var f = NewInstallation("collision");
    var (t, env, _) = Stage(f, "collision");
    File.AppendAllText(Path.Combine(f.Install, "shared.txt"), "locally modified");
    var before = State(f);
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.FailedUnchanged && Diff(before, State(f)) == "", outcome.ToString());
    return Reload(t).Reason!;
});

Check("L.hung-setup-is-never-raced", () =>
{
    var f = NewInstallation("hung");
    var (t, env, _) = Stage(f, "hung", copyLimit: 6, hang: true, setupTimeout: TimeSpan.FromSeconds(4));
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.Deferred && t.State == InstallerUpdateState.InstallerRunning, $"{outcome} {t.State}");
    // Recovery waits for the recorded Setup; once it is gone (here: terminated), recovery restores.
    using (var setup = Process.GetProcessById(t.SetupProcessId!.Value)) { setup.Kill(); setup.WaitForExit(); }
    var recovered = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
    t = Reload(t);
    Require(recovered == CoordinatorOutcome.RolledBack, $"{recovered} {t.State} {t.Reason}");
    return Journal(t);
});

Check("L.interrupted-partial-setup-recovers-to-prior", () =>
{
    var f = NewInstallation("interrupt-partial");
    var before = State(f);
    var (t, env, plan) = Stage(f, "interrupt-partial", exitCode: 6, copyLimit: 6);
    t = SimulateCrashDuringSetup(t, f, env);
    var mutatedBy = Diff(before, State(f));
    Require(mutatedBy != "", "the interrupted Setup changed nothing");
    var outcome = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.RolledBack, $"{outcome} {t.State} {t.Reason}");
    RequireRestored(before, f, t);
    return "interrupted Setup changed [" + mutatedBy + "]; " + Journal(t);
});

Check("L.interrupted-after-complete-setup-commits", () =>
{
    var f = NewInstallation("interrupt-complete");
    var (t, env, _) = Stage(f, "interrupt-complete", exitCode: 0);
    t = SimulateCrashDuringSetup(t, f, env);
    var outcome = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.Committed, $"{outcome} {t.State} {t.Reason}");
    InnoInstallationClassifier.Classify(f.Registration, f.Install, Target);
    return Journal(t);
});

Check("L.interrupted-before-setup-is-untouched", () =>
{
    var f = NewInstallation("interrupt-before");
    var before = State(f);
    var (t, env, _) = Stage(f, "interrupt-before");
    using (InstallerTransactionStore.AcquireLock(t))
    {
        InstallationSnapshot.Capture(f.Install, t.BackupRoot, f.Registration.ReadUserRegistration()!, new ShortcutLocations(f.Group, f.Desktop));
        t = InstallerTransactionStore.Transition(t, InstallerUpdateState.BackupReady, "crash after backup");
    }
    var outcome = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.FailedUnchanged && Diff(before, State(f)) == "", outcome.ToString());
    return Journal(Reload(t));
});

Check("L.second-interruption-blocks", () =>
{
    var f = NewInstallation("interrupt-twice");
    var (t, env, _) = Stage(f, "interrupt-twice", exitCode: 6, copyLimit: 6);
    t = SimulateCrashDuringSetup(t, f, env);
    using (InstallerTransactionStore.AcquireLock(t))
        t = InstallerTransactionStore.Transition(t, InstallerUpdateState.RollingBack, "crash during recovery", x => x with { RecoveryAttempts = 1 });
    var outcome = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.RollbackFailed && InstallerUpdateBlock.Read() is not null, outcome.ToString());
    var reason = InstallerUpdateBlock.Read()!;
    File.Delete(InstallerUpdateBlock.PathFor());
    return reason;
});

Check("L.rollback-failure-blocks-and-retains-evidence", () =>
{
    var f = NewInstallation("rollbackfail");
    var (t, env, _) = Stage(f, "rollbackfail", exitCode: 4);
    // Corrupt the backup after Setup ran (the reboot probe runs right after Setup exits): restore must
    // refuse to install unverified bytes, record RollbackFailed, block, and keep the evidence.
    var corrupted = false;
    env = new CoordinatorEnvironment
    {
        Registration = env.Registration, Shortcuts = env.Shortcuts, ApplicationExitTimeout = env.ApplicationExitTimeout,
        SetupTimeout = env.SetupTimeout, HealthTimeout = env.HealthTimeout, FreeSpaceMarginBytes = env.FreeSpaceMarginBytes,
        RebootPendingFor = _ =>
        {
            foreach (var file in Directory.GetFiles(InstallationSnapshot.FilesRoot(t.BackupRoot), "shared.txt")) File.AppendAllText(file, "corrupt");
            corrupted = true;
            return false;
        }
    };
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    t = Reload(t);
    Require(outcome == CoordinatorOutcome.RollbackFailed && t.State == InstallerUpdateState.RollbackFailed, $"{outcome} {t.State} (corrupted={corrupted})");
    Require(InstallerUpdateBlock.Read() is not null && Directory.Exists(t.BackupRoot), "block/evidence");
    File.Delete(InstallerUpdateBlock.PathFor());
    return t.Reason!;
});

Check("L.reboot-pending-then-completed-after-restart", () =>
{
    var f = NewInstallation("reboot");
    var pending = true;
    var boot = "100";
    var (t, env, _) = Stage(f, "reboot", reboot: _ => pending, boot: () => boot);
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.RebootPending && InstallerUpdateBlock.Read() is not null, outcome.ToString());
    // The files are complete and nothing is pending any more, but Windows was not restarted.
    pending = false;
    Require(new InstallerUpdateCoordinator(env).Recover(t.TransactionFile) == CoordinatorOutcome.RebootPending, "completed without a restart");
    Require(InstallerUpdateBlock.Read() is not null, "block lost without a restart");
    boot = "101";
    pending = true;
    Require(new InstallerUpdateCoordinator(env).Recover(t.TransactionFile) == CoordinatorOutcome.RebootPending, "completed while operations are pending");
    pending = false;
    var recovered = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
    Require(recovered == CoordinatorOutcome.Committed, recovered.ToString());
    Require(InstallerUpdateBlock.Read() is null, "confirmed health after the restart must release the restart block");
    return Journal(Reload(t));
});

Check("L.subsequent-update-after-rollback", () =>
{
    var f = NewInstallation("again");
    var (t1, env1, _) = Stage(f, "again-1", exitCode: 4, copyLimit: 6);
    Require(new InstallerUpdateCoordinator(env1).Install(t1.TransactionFile) == CoordinatorOutcome.RolledBack, "first");
    var (t2, env2, _) = Stage(f, "again-2");
    Require(new InstallerUpdateCoordinator(env2).Install(t2.TransactionFile) == CoordinatorOutcome.Committed, "second");
    return "rolled back, then a fresh transaction committed";
});

InstallerUpdateTransaction SimulateCrashDuringSetup(InstallerUpdateTransaction t, Fixture f, CoordinatorEnvironment env)
{
    // Reproduce exactly what the coordinator journals up to InstallerRunning, then let the (fake) Setup
    // run detached from any coordinator, as after a coordinator crash or power loss.
    using (InstallerTransactionStore.AcquireLock(t))
    {
        InstallationSnapshot.Capture(f.Install, t.BackupRoot, f.Registration.ReadUserRegistration()!, new ShortcutLocations(f.Group, f.Desktop));
        t = InstallerTransactionStore.Transition(t, InstallerUpdateState.BackupReady, "backup");
        t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstallerStarting, "starting");
        var start = new ProcessStartInfo(t.InstallerPath) { UseShellExecute = false };
        foreach (var a in InstallerUpdateProtocol.SetupArguments(t.SetupLogPath)) start.ArgumentList.Add(a);
        using var setup = Process.Start(start)!;
        var ticks = setup.StartTime.ToUniversalTime().Ticks;
        t = InstallerTransactionStore.Transition(t, InstallerUpdateState.InstallerRunning, "running (coordinator then crashed)",
            x => x with { SetupProcessId = setup.Id, SetupProcessStartUtcTicks = ticks });
        setup.WaitForExit();
    }
    return t;
}

// ======================================================================== remediation of the independent review
BlockClearanceFacts Facts(string boot = "100", bool pending = false, DateTimeOffset? started = null) => new()
{ BootIdentity = boot, RebootPendingFor = _ => pending, ApplicationStartedUtc = started ?? DateTimeOffset.UtcNow.AddSeconds(5) };
bool Verifies(Fixture f, string version = Current) { InnoInstallationClassifier.Classify(f.Registration, f.Install, version); return true; }
void Unblock() { if (File.Exists(InstallerUpdateBlock.PathFor())) File.Delete(InstallerUpdateBlock.PathFor()); }

// ---- F-01: only affirmative recovery evidence clears a block
Check("F01.rollback-failed-survives-a-verifying-installation", () =>
{
    var f = NewInstallation("f01-verify");
    InstallerUpdateBlock.Write("t", InstallerUpdateBlockKind.RollbackFailed, "failed", f.Install, "100");
    Require(Verifies(f), "fixture must verify");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts()), "cleared because files verify");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts(boot: "101")), "cleared by a restart alone");
    // The uninstall log being touched, without Setup having written anything new, is not a repair.
    File.SetLastWriteTimeUtc(Path.Combine(f.Install, "unins000.dat"), DateTime.UtcNow.AddSeconds(2));
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts()), "cleared by a timestamp");
    Require(InstallerUpdateBlock.Read() == "failed", "block lost");
    Unblock();
    return "verified files, a restart and a touched uninstall log all leave the block";
});
Check("F01.rollback-failed-clears-after-setup-ran-and-app-restarted", () =>
{
    var f = NewInstallation("f01-repair");
    InstallerUpdateBlock.Write("t", InstallerUpdateBlockKind.RollbackFailed, "failed", f.Install, "100");
    Thread.Sleep(50);
    var log = Path.Combine(f.Install, "unins000.dat");
    File.AppendAllText(log, "appended by a manual Setup run");
    var written = new DateTimeOffset(File.GetLastWriteTimeUtc(log));
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts(started: written.AddSeconds(-1))), "cleared by an application started before the repair");
    Require(!InstallerUpdateBlock.TryClear(() => false, f.Install, Facts(started: written.AddSeconds(1))), "cleared although the installation does not verify");
    Require(InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts(started: written.AddSeconds(1))) && InstallerUpdateBlock.Read() is null, "repair not recognised");
    return "Setup rewrote its uninstall log, then the repaired application started";
});
Check("F01.reboot-pending-needs-restart-and-completion", () =>
{
    var f = NewInstallation("f01-reboot");
    var (t, _, _) = Stage(f, "f01-reboot");
    InstallerUpdateBlock.Write(t.TransactionId, InstallerUpdateBlockKind.RebootPending, "restart", f.Install, "100");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts()), "cleared without a restart");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts("101", pending: true)), "cleared while operations are pending");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts("")), "cleared with an unknown boot identity");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts("101")), "cleared although the transaction never completed");
    using (InstallerTransactionStore.AcquireLock(t)) InstallerTransactionStore.Transition(t, InstallerUpdateState.Committed, "completed after restart");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts()), "cleared without a restart after completion");
    Require(InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts("101")), "completed restart not recognised");
    return "restart, no pending operations and proven completion are all required";
});
Check("F01.records-without-evidence-stay-blocked", () =>
{
    var f = NewInstallation("f01-unreadable");
    foreach (var content in new[] { "not json", "[]", "{}", "{\"reason\":5}", "{\"formatVersion\":1,\"transactionId\":\"x\",\"reason\":\"old\",\"blockedUtc\":\"2026-12-20T00:00:00Z\"}" })
    {
        Directory.CreateDirectory(Path.GetDirectoryName(InstallerUpdateBlock.PathFor())!);
        File.WriteAllText(InstallerUpdateBlock.PathFor(), content);
        File.SetLastWriteTimeUtc(Path.Combine(f.Install, "unins000.dat"), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Require(InstallerUpdateBlock.Read() is not null, "not treated as a block: " + content);
        Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts("101")), "cleared: " + content);
    }
    Unblock();
    return "5 malformed or legacy records";
});
Check("F01.failed-health-rollback-block-survives-update-check", () =>
{
    // The review's real-world path: files restored and verifying, prior version cannot start.
    var f = NewInstallation("f01-e2e");
    MakePriorUnhealthy(f);
    var (t, env, _) = Stage(f, "f01-e2e", exitCode: 4, copyLimit: 6);
    Require(new InstallerUpdateCoordinator(env).Install(t.TransactionFile) == CoordinatorOutcome.RollbackFailed, "outcome");
    Require(Verifies(f), "restored files must verify");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install), "update check cleared the block");
    var reason = InstallerUpdateBlock.Read();
    Unblock();
    return reason!;
});

// ---- F-02: RolledBack is terminal and only follows confirmed health
Check("F02.rolled-back-only-after-confirmed-health", () =>
{
    var f = NewInstallation("f02-order");
    var (t, env, _) = Stage(f, "f02-order", exitCode: 4, copyLimit: 6);
    var atHealth = new List<string>();
    InstallerTransactionStore.TransitionPersisted = x =>
    {
        if (x.State == InstallerUpdateState.RolledBack) atHealth.Add("health.json at RolledBack: " + File.Exists(x.HealthMarkerPath));
    };
    try { Require(new InstallerUpdateCoordinator(env).Install(t.TransactionFile) == CoordinatorOutcome.RolledBack, "outcome"); }
    finally { InstallerTransactionStore.TransitionPersisted = null; }
    Require(atHealth.SequenceEqual(["health.json at RolledBack: True"]), string.Join(";", atHealth));
    Require(Journal(t).EndsWith("RollingBack > RollbackHealthPending > RollbackHealthPending > RolledBack", StringComparison.Ordinal), Journal(t));
    return Journal(t);
});
Check("F02.unhealthy-prior-never-records-rolled-back", () =>
{
    var f = NewInstallation("f02-unhealthy");
    MakePriorUnhealthy(f);
    var (t, env, _) = Stage(f, "f02-unhealthy", exitCode: 4, copyLimit: 6);
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    var states = Journal(t).Split(" > ");
    Require(outcome == CoordinatorOutcome.RollbackFailed && !states.Contains("RolledBack") && states[^1] == "RollbackFailed", outcome + " " + Journal(t));
    Require(InstallerUpdateBlock.ReadRecord() is { Kind: InstallerUpdateBlockKind.RollbackFailed } r && r.TransactionId == t.TransactionId, "block");
    Unblock();
    return Journal(t);
});

// ---- F-R2-03: a restored version that hangs is stopped, and nothing is concluded from stopping it
bool Alive(InstallerUpdateTransaction t)
{
    try
    {
        using var p = Process.GetProcessById(t.LaunchedProcessId!.Value);
        return !p.HasExited && p.StartTime.ToUniversalTime().Ticks == t.LaunchedProcessStartUtcTicks;
    }
    catch (ArgumentException) { return false; }
}
string MakePriorHang(Fixture f, string label)
{
    // The installed file only names a control file outside the installation, so a restore cannot change the behaviour.
    var control = Path.Combine(work, "hang-" + label);
    File.WriteAllText(control, "hang");
    File.WriteAllText(Path.Combine(f.Install, "fake-hang"), control);
    return control;
}
Check("FR203.hung-restored-version-is-stopped-blocked-and-recoverable", () =>
{
    var f = NewInstallation("hang-once");
    var control = MakePriorHang(f, "once");
    var before = State(f);
    // Another CadenceStudio.exe that this transaction did not launch.
    var other = NewInstallation("hang-bystander");
    File.WriteAllText(Path.Combine(other.Install, "fake-hang"), control);
    using var bystander = Process.Start(new ProcessStartInfo(Path.Combine(other.Install, "CadenceStudio.exe"), "--update-health") { UseShellExecute = false })!;
    try
    {
        var (t, env, _) = Stage(f, "hang-once", exitCode: 4, copyLimit: 6, healthTimeout: TimeSpan.FromSeconds(3));
        var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
        t = Reload(t);
        Require(!Alive(t), "hung restored process left running");
        Require(!bystander.HasExited, "a process of another installation was stopped");
        Require(outcome == CoordinatorOutcome.Deferred && t.State == InstallerUpdateState.RollbackHealthPending, $"{outcome} {t.State}");
        Require(!Journal(t).Contains("RolledBack"), Journal(t));
        Require(InstallerUpdateBlock.ReadRecord() is { Kind: InstallerUpdateBlockKind.RollbackHealthUnconfirmed } r && r.TransactionId == t.TransactionId, "block");
        Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts("101")), "verified files and a restart cleared the block");
        RequireRestored(before, f, t);
        InstallationSnapshot.Load(t.BackupRoot, f.Install);
        Require(File.Exists(t.LogPath) && File.ReadAllText(t.LogPath).Contains("Stopped the hung process"), "evidence");

        File.Delete(control); // the next start works
        outcome = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
        t = Reload(t);
        Require(outcome == CoordinatorOutcome.RolledBack && t.State == InstallerUpdateState.RolledBack, $"{outcome} {t.State} {t.Reason}");
        Require(InstallerUpdateBlock.Read() is null, "confirmed health must release this transaction's block");
        RequireRestored(before, f, t);
        return Journal(t);
    }
    finally { if (!bystander.HasExited) bystander.Kill(); bystander.WaitForExit(); }
});
Check("FR203.repeated-hang-ends-in-manual-repair", () =>
{
    var f = NewInstallation("hang-twice");
    MakePriorHang(f, "twice");
    var before = State(f);
    var (t, env, _) = Stage(f, "hang-twice", exitCode: 4, copyLimit: 6, healthTimeout: TimeSpan.FromSeconds(3));
    foreach (var run in new[] { "install", "recover" })
    {
        var coordinator = new InstallerUpdateCoordinator(env);
        var outcome = run == "install" ? coordinator.Install(t.TransactionFile) : coordinator.Recover(t.TransactionFile);
        t = Reload(t);
        Require(outcome == CoordinatorOutcome.Deferred && t.State == InstallerUpdateState.RollbackHealthPending && !Alive(t), $"{run}: {outcome} {t.State}");
        Require(InstallerUpdateBlock.Read() is not null, run + ": not blocked");
    }
    Require(new InstallerUpdateCoordinator(env).Recover(t.TransactionFile) == CoordinatorOutcome.RollbackFailed, "recovery must be bounded");
    Require(InstallerUpdateBlock.ReadRecord() is { Kind: InstallerUpdateBlockKind.RollbackFailed }, "final block");
    Require(!Journal(Reload(t)).Contains("RolledBack") && Directory.Exists(t.BackupRoot), "evidence");
    RequireRestored(before, f, t);
    Unblock();
    return Journal(t);
});
Check("FR203.unconfirmed-health-block-needs-proof", () =>
{
    var f = NewInstallation("hang-block");
    var (t, _, _) = Stage(f, "hang-block");
    void Block(InstallerUpdateBlockKind kind) => InstallerUpdateBlock.Write(t.TransactionId, kind, "hung", f.Install, "100");
    Block(InstallerUpdateBlockKind.RollbackHealthUnconfirmed);
    InstallerUpdateBlock.ResolveConfirmed(Guid.NewGuid().ToString("N"));
    Require(InstallerUpdateBlock.Read() is not null, "released by another transaction");
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts("101")), "cleared without confirmed health");
    using (InstallerTransactionStore.AcquireLock(t)) t = InstallerTransactionStore.Transition(t, InstallerUpdateState.RolledBack, "health confirmed");
    Require(!InstallerUpdateBlock.TryClear(() => false, f.Install, Facts()), "cleared although the installation does not verify");
    Require(InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts()), "confirmed recovery not recognised");
    Block(InstallerUpdateBlockKind.RollbackFailed);
    InstallerUpdateBlock.ResolveConfirmed(t.TransactionId);
    Require(!InstallerUpdateBlock.TryClear(() => Verifies(f), f.Install, Facts("101")) && InstallerUpdateBlock.Read() is not null, "RollbackFailed released without a repair");
    File.WriteAllText(InstallerUpdateBlock.PathFor(), File.ReadAllText(InstallerUpdateBlock.PathFor()).Replace("RollbackFailed", "SomethingNewer"));
    Require(InstallerUpdateBlock.ReadRecord() is { Kind: InstallerUpdateBlockKind.RollbackFailed }, "an unknown kind must be the strictest");
    Unblock();
    return "only this transaction's confirmed health or a Setup repair";
});
Check("FR202.missing-fixtures-are-reported", () =>
{
    foreach (var arguments in new[] { new[] { Path.Combine(work, "no-setup.exe"), fakeCadence }, [fakeSetup, Path.Combine(work, "no-cadence")], ["one-argument"] })
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var run = Process.Start(start)!;
        _ = run.StandardOutput.ReadToEndAsync();
        var error = run.StandardError.ReadToEnd();
        run.WaitForExit();
        Require(run.ExitCode == 2 && (arguments.Length == 1 ? error.Contains("Usage") : error.Contains("Required fixture not found")), run.ExitCode + " " + error);
    }
    return "exit 2 with the missing path";
});
Check("N01.journal-name-survives-a-kill", () =>
{
    var random = new Random(181);
    var replaced = 0;
    for (var i = 0; i < 40; i++)
    {
        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(work, "n01-kill-" + i)).FullName, "transaction.json");
        File.WriteAllText(file, "complete-first");
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, ArgumentList = { "--replace-forever", file } };
        using var child = Process.Start(start)!;
        for (var waited = 0; waited < 10_000 && ReadShared(file) is null or "complete-first"; waited += 5) Thread.Sleep(5);
        Thread.Sleep(random.Next(30));
        child.Kill();
        child.WaitForExit();
        Require(File.Exists(file), $"the journal is missing after kill {i}");
        var text = File.ReadAllText(file);
        Require(text.StartsWith("complete-", StringComparison.Ordinal), "the journal is incomplete: " + text);
        if (text != "complete-first") replaced++;
    }
    Require(replaced >= 35, $"only {replaced} of 40 processes were killed while replacing");
    return $"40 kills, {replaced} during replacement, journal always complete";

    static string? ReadShared(string path)
    {
        try { using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)); return reader.ReadToEnd(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }
});
Check("N01.journal-write-waits-for-a-reader-and-fails-closed", () =>
{
    var (t, _, _) = Stage(NewInstallation("n01-reader"), "n01-reader");
    using var lease = InstallerTransactionStore.AcquireLock(t);
    var reader = new FileStream(t.TransactionFile, FileMode.Open, FileAccess.Read, FileShare.Read);
    var release = Task.Delay(400).ContinueWith(_ => reader.Dispose(), TaskScheduler.Default);
    t = InstallerTransactionStore.Transition(t, InstallerUpdateState.Preflighted, "while read");
    release.Wait();
    Require(Reload(t).State == InstallerUpdateState.Preflighted, "the write did not wait for the reader");
    var log = File.ReadAllText(t.LogPath);
    using (new FileStream(t.TransactionFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        try { InstallerTransactionStore.Transition(t, InstallerUpdateState.BackupReady, "never written"); throw new InvalidOperationException("a held journal was replaced"); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    Require(Reload(t).State == InstallerUpdateState.Preflighted && File.ReadAllText(t.LogPath) == log, "a failed write must leave journal and log unchanged");
    Require(Directory.GetFiles(t.StagingRoot, "transaction-*.tmp").Length == 0, "temporary journal left behind");
    return "waited 400 ms; a permanent reader fails the write and keeps the old journal";
});
Check("N01.missing-journal-blocks-until-repair", () =>
{
    Unblock();
    var f = NewInstallation("n01-missing");
    InstallerUpdateTransaction Lost(InstallerUpdateState state, string? root = null)
    {
        var (t, _, _) = Stage(f, "n01-missing");
        using (InstallerTransactionStore.AcquireLock(t))
        {
            InstallationSnapshot.Capture(f.Install, t.BackupRoot, f.Registration.ReadUserRegistration()!, new ShortcutLocations(f.Group, f.Desktop));
            if (root is not null)
                File.WriteAllText(Path.Combine(t.BackupRoot, "snapshot.json"), JsonSerializer.Serialize(new { InstallRoot = root }));
            t = InstallerTransactionStore.Transition(t, state, "interrupted");
        }
        File.Delete(t.TransactionFile);
        return t;
    }
    foreach (var harmless in new[] { InstallerUpdateState.Preflighted, InstallerUpdateState.BackupReady, InstallerUpdateState.Committed, InstallerUpdateState.RolledBack, InstallerUpdateState.Failed })
    {
        Lost(harmless);
        Require(InstallerUpdateRecovery.Find(f.Install) is null && InstallerUpdateBlock.Read() is null, harmless + " must not block");
    }
    Lost(InstallerUpdateState.InstallerRunning, @"C:\Another\Cadence Studio");
    Require(InstallerUpdateRecovery.Find(f.Install) is null && InstallerUpdateBlock.Read() is null, "another installation's update must not block this one");
    foreach (var unsafeState in Enum.GetValues<InstallerUpdateState>().Where(InstallerUpdateStates.MayHaveMutated))
    {
        var t = Lost(unsafeState);
        var before = Directory.GetFiles(f.Install, "*", SearchOption.AllDirectories).ToDictionary(x => x, InstallerMaterials.Sha256File);
        using (InstallerTransactionStore.AcquireLock(t))
            Require(InstallerUpdateRecovery.Find(f.Install) is null && InstallerUpdateBlock.Read() is null, "an update in progress must be left alone");
        Require(InstallerUpdateRecovery.Find(f.Install) is null, "nothing may be executed without a journal");
        Require(InstallerUpdateBlock.ReadRecord() is { Kind: InstallerUpdateBlockKind.RollbackFailed } record && record.TransactionId == t.TransactionId, unsafeState + " must block");
        Require(Directory.Exists(t.BackupRoot), "backup evidence removed");
        Require(before.All(x => InstallerMaterials.Sha256File(x.Key) == x.Value), "installation changed");
        // Once the repair released the block, the same leftover must not block again.
        Unblock();
        Require(InstallerUpdateRecovery.Find(f.Install) is null && InstallerUpdateBlock.Read() is null, "blocked twice for one lost journal");
    }
    return "blocked for every state after Setup started, once; earlier, ended, foreign and active transactions ignored";
});
// A real coordinator process is killed immediately after each durable journal write, then recovered.
var interruptions = new (string At, int ExitCode, CoordinatorOutcome Expected, string Version)[]
{
    ("Preflighted#1", 0, CoordinatorOutcome.FailedUnchanged, Current),
    ("BackupReady#1", 0, CoordinatorOutcome.FailedUnchanged, Current),
    ("InstallerStarting#1", 0, CoordinatorOutcome.FailedUnchanged, Current),
    ("InstallerRunning#1", 0, CoordinatorOutcome.Committed, Target),
    ("InstallerExited#1", 0, CoordinatorOutcome.Committed, Target),
    ("InstalledVerified#1", 0, CoordinatorOutcome.Committed, Target),
    ("HealthPending#1", 0, CoordinatorOutcome.Committed, Target),
    ("HealthConfirmed#1", 0, CoordinatorOutcome.Committed, Target),
    ("Committed#1", 0, CoordinatorOutcome.NothingToDo, Target),
    ("InstallerRunning#1", 4, CoordinatorOutcome.RolledBack, Current),
    ("InstallerExited#1", 4, CoordinatorOutcome.RolledBack, Current),
    ("RollingBack#1", 4, CoordinatorOutcome.RolledBack, Current),
    ("RollbackHealthPending#1", 4, CoordinatorOutcome.RolledBack, Current),
    ("RollbackHealthPending#2", 4, CoordinatorOutcome.RolledBack, Current),
    ("RolledBack#1", 4, CoordinatorOutcome.NothingToDo, Current),
};
foreach (var (at, exitCode, expected, version) in interruptions)
    Check($"F02.killed-after-{at.Replace('#', '-')}-setup-exit-{exitCode}", () =>
    {
        var label = "kill-" + at.Replace("#", "-") + "-" + exitCode;
        var f = NewInstallation(label);
        var before = State(f);
        var (t, env, plan) = Stage(f, label, exitCode: exitCode, copyLimit: exitCode == 0 ? int.MaxValue : 6);
        KillCoordinatorAt("install", at, t, f, plan);
        var interrupted = Reload(t).State;
        Require(interrupted.ToString() == at.Split('#')[0], $"journal is {interrupted}");
        var outcome = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
        t = Reload(t);
        Require(outcome == expected && InstallerUpdateStates.IsTerminal(t.State), $"{outcome} {t.State} {t.Reason}");
        Verifies(f, version);
        if (version == Current) RequireRestored(before, f, t);
        Require(InstallerUpdateBlock.Read() is null, "unexpected block: " + InstallerUpdateBlock.Read());
        Require(new InstallerUpdateCoordinator(env).Recover(t.TransactionFile) == CoordinatorOutcome.NothingToDo, "recovery is not idempotent");
        return $"{outcome}; {Journal(t)}";
    });
foreach (var second in new[] { "RollingBack#1", "RollbackHealthPending#1", "RollbackHealthPending#2" })
    Check("F02.second-kill-during-recovery-at-" + second.Replace('#', '-') + "-blocks", () =>
    {
        var label = "kill2-" + second.Replace("#", "-");
        var f = NewInstallation(label);
        var (t, env, plan) = Stage(f, label, exitCode: 4, copyLimit: 6);
        KillCoordinatorAt("install", "InstallerExited#1", t, f, plan);
        KillCoordinatorAt("recover", second, t, f, plan);
        Require(!InstallerUpdateStates.IsTerminal(Reload(t).State), "interrupted recovery looks finished: " + Reload(t).State);
        var outcome = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
        t = Reload(t);
        Require(outcome == CoordinatorOutcome.RollbackFailed && t.State == InstallerUpdateState.RollbackFailed && InstallerUpdateBlock.Read() is not null, $"{outcome} {t.State}");
        Unblock();
        return Journal(t);
    });
Check("F02.manual-setup-after-interruption-is-not-undone", () =>
{
    var f = NewInstallation("superseded");
    var (t, env, _) = Stage(f, "superseded", exitCode: 6, copyLimit: 6);
    t = SimulateCrashDuringSetup(t, f, env);
    var newer = MakePayload(Newer, healthy: true);
    foreach (var file in Directory.GetFiles(newer, "*", SearchOption.AllDirectories))
        File.Copy(file, Path.Combine(f.Install, Path.GetRelativePath(newer, file)), overwrite: true);
    f.SetValue("DisplayVersion", Newer);
    var before = State(f);
    var outcome = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.FailedUnchanged && Diff(before, State(f)) == "", $"{outcome} {Diff(before, State(f))}");
    return Reload(t).Reason!;
});

// ---- F-03: Windows path identity
Check("F03.receipt-and-snapshot-lookups-ignore-case", () =>
{
    var f = NewInstallation("f03-case");
    var receipt = InstallReceipt.Read(f.Install);
    Require(receipt.Files.ContainsKey("SHARED.TXT") && receipt.Files.ContainsKey("Updater/cadencestudio.updater.EXE"), "receipt lookup");
    var backup = Path.Combine(work, "backup-f03-case");
    InstallationSnapshot.Capture(f.Install, backup, f.Registration.ReadUserRegistration()!, new ShortcutLocations(f.Group, f.Desktop));
    var loaded = InstallationSnapshot.Load(backup, f.Install);
    Require(loaded.Files.ContainsKey("FOREIGN/USER-NOTES.TXT"), "snapshot lookup after reload");
    // Setup renames a prior file's case and adds one of its own, logged in another case.
    var before = State(f);
    File.Move(Path.Combine(f.Install, "shared.txt"), Path.Combine(f.Install, "SHARED.txt"));
    Directory.CreateDirectory(Path.Combine(f.Install, "NewSub"));
    File.WriteAllText(Path.Combine(f.Install, "NewSub", "Added.dll"), "new");
    var owned = new InstallReceipt();
    owned.Files["newsub/added.dll"] = string.Empty;
    var kept = loaded.Restore(backup, f.Registration, owned);
    Require(kept.Count == 0 && Diff(before, State(f)) == "" && !Directory.Exists(Path.Combine(f.Install, "NewSub")), string.Join(",", kept) + Diff(before, State(f)));
    return "case-variant lookups agree with NTFS";
});
Check("F03.ambiguous-inventories-rejected", () =>
{
    var f = NewInstallation("f03-collision");
    var path = Path.Combine(f.Install, InstallerUpdateProtocol.ReceiptFileName);
    var original = File.ReadAllText(path);
    var messages = new List<string>();
    foreach (var extra in new[] { "\"SHARED.txt\"", "\"shared.txt/inner.dll\"" })
    {
        File.WriteAllText(path, original.Replace("\"shared.txt\":", extra + ":\"" + new string('0', 64) + "\",\"shared.txt\":"));
        messages.Add(Throws<InvalidDataException>(() => InstallReceipt.Read(f.Install), extra).Message);
    }
    File.WriteAllText(path, original);
    var backup = Path.Combine(work, "backup-f03-collision");
    InstallationSnapshot.Capture(f.Install, backup, f.Registration.ReadUserRegistration()!, new ShortcutLocations(f.Group, f.Desktop));
    var snapshot = Path.Combine(backup, "snapshot.json");
    File.WriteAllText(snapshot, File.ReadAllText(snapshot).Replace("\"shared.txt\":", "\"Shared.TXT\": \"" + new string('0', 64) + "\", \"shared.txt\":"));
    messages.Add(Throws<InvalidDataException>(() => InstallationSnapshot.Load(backup, f.Install), "snapshot").Message);
    Throws<InvalidDataException>(() => InstallReceipt.ValidateRelative("a./b"), "trailing dot alias");
    Throws<InvalidDataException>(() => InstallReceipt.ValidateRelative("a /b"), "trailing space alias");
    return string.Join(" | ", messages);
});

// ---- F-04: recovery never overlaps any part of Setup
foreach (var name in InstallerUpdateProtocol.SetupMutexNames)
    Check("F04.setup-mutex-defers-recovery." + (name.StartsWith("Global", StringComparison.Ordinal) ? "global" : "session"), () =>
    {
        var label = "f04-mutex-" + name.Length;
        var f = NewInstallation(label);
        var original = State(f);
        var (t, env, _) = Stage(f, label, exitCode: 6, copyLimit: 6, setupTimeout: TimeSpan.FromSeconds(3));
        t = SimulateCrashDuringSetup(t, f, env);
        var partial = State(f);
        using (var held = new Mutex(false, name))
        {
            Require(new InstallerUpdateCoordinator(env).Recover(t.TransactionFile) == CoordinatorOutcome.Deferred, "not deferred");
            t = Reload(t);
            Require(t.State == InstallerUpdateState.InstallerRunning && t.RecoveryAttempts == 0 && Diff(partial, State(f)) == "", $"{t.State} attempts {t.RecoveryAttempts}");
        }
        Require(new InstallerUpdateCoordinator(env).Recover(t.TransactionFile) == CoordinatorOutcome.RolledBack, "not recovered after Setup ended");
        RequireRestored(original, f, Reload(t));
        return "deferred without using up the recovery attempt, then recovered";
    }, exclusive: true);
foreach (var (kind, workerName) in new[] { ("worker", ""), ("helper", "regasm-helper.exe") })
    Check($"F04.orphaned-setup-{kind}-is-waited-for", () =>
    {
        var f = NewInstallation("f04-" + kind);
        var before = State(f);
        // The stub dies immediately with an error while its child installs everything three seconds later.
        var (t, env, _) = Stage(f, "f04-" + kind, exitCode: 4, orphanWorker: 3000, workerName: workerName);
        var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
        t = Reload(t);
        Require(File.Exists(Path.Combine(work, $"setup-ran-f04-{kind}.txt")), "the child never ran, so the test proves nothing");
        Require(outcome == CoordinatorOutcome.RolledBack, $"{outcome} {t.Reason}");
        RequireRestored(before, f, t);
        return Journal(t);
    });
Check("F04.orphaned-worker-past-the-bound-defers", () =>
{
    var f = NewInstallation("f04-late");
    var before = State(f);
    var (t, env, _) = Stage(f, "f04-late", exitCode: 4, orphanWorker: 6000, setupTimeout: TimeSpan.FromSeconds(2));
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.Deferred && Diff(before, State(f)) == "", outcome + " " + Diff(before, State(f)));
    Thread.Sleep(6000);
    Require(new InstallerUpdateCoordinator(env).Recover(t.TransactionFile) == CoordinatorOutcome.Committed, "the complete target should commit: " + Reload(t).Reason);
    return Journal(t);
});
Check("F04.unknown-setup-state-fails-closed", () =>
{
    var f = NewInstallation("f04-unknown");
    var (t, env, _) = Stage(f, "f04-unknown", exitCode: 6, copyLimit: 6, setupTimeout: TimeSpan.FromSeconds(1),
        observe: _ => new SetupObservation(SetupActivity.Unknown, "access denied"));
    t = SimulateCrashDuringSetup(t, f, env);
    var partial = State(f);
    Require(new InstallerUpdateCoordinator(env).Recover(t.TransactionFile) == CoordinatorOutcome.Deferred && Diff(partial, State(f)) == "", "acted on an unknown state");
    var f2 = NewInstallation("f04-unknown-install");
    var before = State(f2);
    var (t2, env2, _) = Stage(f2, "f04-unknown-install", observe: _ => new SetupObservation(SetupActivity.Unknown, "access denied"));
    Require(new InstallerUpdateCoordinator(env2).Install(t2.TransactionFile) == CoordinatorOutcome.FailedUnchanged && Diff(before, State(f2)) == "", "started Setup on an unknown state");
    return File.ReadLines(t.LogPath).Last();
});
Check("F04.process-evidence", () =>
{
    var f = NewInstallation("f04-probe");
    var (t, _, _) = Stage(f, "f04-probe");
    using var self = Process.GetCurrentProcess();
    var ticks = self.StartTime.ToUniversalTime().Ticks;
    SetupActivity At(InstallerUpdateTransaction x) => SetupActivityProbe.Observe(x).Activity;
    var boot = WindowsBootSession.Identity();
    Require(boot.Length > 0, "no boot identity");
    Require(At(t) == SetupActivity.Quiet, "no Setup recorded");
    Require(At(t with { SetupProcessId = self.Id, SetupProcessStartUtcTicks = ticks, SetupBootIdentity = boot }) == SetupActivity.Active, "recorded process alive");
    Require(At(t with { SetupProcessId = self.Id, SetupProcessStartUtcTicks = ticks - 1, SetupBootIdentity = boot }) == SetupActivity.Quiet, "reused PID mistaken for Setup");
    Require(At(t with { SetupProcessId = self.Id, SetupProcessStartUtcTicks = ticks, SetupBootIdentity = boot + "0" }) == SetupActivity.Quiet, "PID from another boot");
    // System is alive, and a standard user can read nothing about protected processes: that must not read as gone.
    var protectedPid = Process.GetProcesses().Where(p => p.ProcessName is "csrss" or "System").Select(p => p.Id).First(id => id != 0);
    var seen = At(t with { SetupProcessId = protectedPid, SetupProcessStartUtcTicks = ticks, SetupBootIdentity = boot });
    return $"boot {boot}; protected PID {protectedPid} -> {seen}";
});

Check("F04.only-one-coordinator-runs", () =>
{
    Require(CoordinatorEnvironment.Windows().CoordinatorMutexName == InstallerUpdateProtocol.CoordinatorMutexName, "production mutex");
    var f = NewInstallation("f04-coordinator");
    var before = State(f);
    var (t, env, _) = Stage(f, "f04-coordinator");
    using var held = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var other = Task.Factory.StartNew(() =>
    {
        using var mutex = new Mutex(true, coordinatorMutex);
        held.Set();
        release.Wait();
        mutex.ReleaseMutex();
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    held.Wait();
    try { Throws<IOException>(() => new InstallerUpdateCoordinator(env).Install(t.TransactionFile), "second coordinator"); }
    finally { release.Set(); other.Wait(); }
    Require(Reload(t).State == InstallerUpdateState.MaterialsVerified && Diff(before, State(f)) == "", Reload(t).State.ToString());
    return "refused without touching the transaction or installation";
});

// ---- F-05: no speculative ownership, no reparse traversal
Check("F05.concurrent-foreign-files-survive-rollback", () =>
{
    var f = NewInstallation("f05-foreign");
    var before = State(f);
    var planted = new Dictionary<string, string>
    {
        ["is-CONCR99999.tmp"] = "foreign root", ["foreign/is-ABCDE12345.tmp"] = "foreign nested",
        ["unins001.dat"] = "another product", ["zz-new.txt"] = "user file at a path the new receipt lists, with other bytes"
    };
    var release = MakePayload(Target, healthy: true, label: "zz", extra: new() { ["zz-new.txt"] = "release bytes" });
    var (t, env, _) = Stage(f, "f05-foreign", exitCode: 4, copyLimit: 6, payload: release, reboot: _ =>
    {
        foreach (var (name, text) in planted) File.WriteAllText(Path.Combine(f.Install, name), text);
        Directory.CreateDirectory(Path.Combine(f.Install, "user-empty"));
        return false;
    });
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.RolledBack, outcome + " " + Reload(t).Reason);
    foreach (var (name, text) in planted)
    {
        Require(File.Exists(Path.Combine(f.Install, name)) && File.ReadAllText(Path.Combine(f.Install, name)) == text, "foreign file lost: " + name);
        Require(File.ReadAllText(t.LogPath).Contains(name), "not reported: " + name);
        File.Delete(Path.Combine(f.Install, name));
    }
    Require(Directory.Exists(Path.Combine(f.Install, "user-empty")), "foreign empty directory removed");
    RequireRestored(before, f, t);
    return "4 foreign files and an empty directory preserved and reported";
});
Check("F05.junction-refused-before-setup", () =>
{
    var f = NewInstallation("f05-junction");
    var external = MakeExternal("f05-junction");
    var before = InstallationSnapshot.MeasureBytes(f.Install);
    var (t, env, _) = Stage(f, "f05-junction");
    Junction(Path.Combine(f.Install, "link"), external);
    Throws<InvalidDataException>(() => InstallationSnapshot.MeasureBytes(f.Install), "measured through a junction");
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.FailedUnchanged && !File.Exists(Path.Combine(work, "setup-ran-f05-junction.txt")), outcome.ToString());
    RequireExternal(external);
    Directory.Delete(Path.Combine(f.Install, "link"));
    return Reload(t).Reason! + $" ({before} bytes measured without the junction)";
});
Check("F05.junction-appearing-during-setup-is-kept-and-not-followed", () =>
{
    var f = NewInstallation("f05-midjunction");
    var before = State(f);
    var external = MakeExternal("f05-midjunction");
    var (t, env, _) = Stage(f, "f05-midjunction", exitCode: 4, copyLimit: 6, reboot: _ => { Junction(Path.Combine(f.Install, "link"), external); return false; });
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.RolledBack, outcome + " " + Reload(t).Reason);
    Require((File.GetAttributes(Path.Combine(f.Install, "link")) & FileAttributes.ReparsePoint) != 0, "junction removed");
    RequireExternal(external);
    Directory.Delete(Path.Combine(f.Install, "link"));
    RequireRestored(before, f, t);
    return "rolled back; junction and its target untouched";
});

// ---- F-06: shortcuts
Check("F06.shortcut-restore-never-writes-through-links", () =>
{
    var f = NewInstallation("f06");
    var backup = Path.Combine(work, "backup-f06");
    InstallationSnapshot.Capture(f.Install, backup, f.Registration.ReadUserRegistration()!, new ShortcutLocations(f.Group, f.Desktop));
    var victim = Path.Combine(work, "victim-f06.txt");
    var details = new List<string>();
    // Hard link: the directory entry is replaced, the other name keeps its bytes.
    File.WriteAllText(victim, "victim");
    File.Delete(f.Desktop);
    Require(CreateHardLinkW(f.Desktop, victim, IntPtr.Zero), "hard link");
    InstallationSnapshot.Load(backup, f.Install).Restore(backup, f.Registration, null);
    Require(File.ReadAllText(victim) == "victim" && File.ReadAllText(f.Desktop) == "desktop-1.8.1", "hard link followed");
    details.Add("hard link replaced");
    // Symbolic link to a file (needs Developer Mode or elevation).
    File.Delete(f.Desktop);
    try
    {
        File.CreateSymbolicLink(f.Desktop, victim);
        Throws<InvalidDataException>(() => InstallationSnapshot.Load(backup, f.Install).Restore(backup, f.Registration, null), "symbolic link");
        Require(File.ReadAllText(victim) == "victim", "symbolic link followed");
        File.Delete(f.Desktop);
        details.Add("symbolic link refused");
    }
    catch (Exception exception) when (exception is UnauthorizedAccessException or IOException && exception.HResult == unchecked((int)0x80070522)) { details.Add("symbolic link not testable (privilege)"); }
    // Redirected parent directory (junction, no privilege needed).
    var external = MakeExternal("f06");
    var group = f.Group;
    Directory.Delete(group, true);
    Junction(group, external);
    Throws<InvalidDataException>(() => InstallationSnapshot.Load(backup, f.Install).Restore(backup, f.Registration, null), "junction group");
    RequireExternal(external);
    Directory.Delete(group);
    details.Add("redirected Start menu group refused");
    return string.Join("; ", details);
});
Check("F06.only-setup-logged-shortcuts-are-removed", () =>
{
    var f = NewInstallation("f06-owned");
    var before = State(f);
    var mine = Path.Combine(f.Group, "My own.lnk");
    var (t, env, _) = Stage(f, "f06-owned", exitCode: 4, extraShortcut: "New in 1.8.2.lnk", reboot: _ => { File.WriteAllText(mine, "user shortcut"); return false; });
    Require(new InstallerUpdateCoordinator(env).Install(t.TransactionFile) == CoordinatorOutcome.RolledBack, Reload(t).Reason!);
    Require(File.Exists(mine), "user shortcut deleted");
    File.Delete(mine);
    RequireRestored(before, f, t);
    return "Setup's new shortcut removed, the user's kept";
});

// ---- F-07: malformed manifests and trust-state contention
Check("F07.every-null-is-rejected-cleanly", () =>
{
    var paths = new List<string[]>();
    void Collect(JsonObject o, string[] prefix)
    {
        foreach (var (key, value) in o)
        {
            string[] path = [.. prefix, key];
            if (key is not ("mandatoryReason" or "authenticodeSignerThumbprint")) paths.Add(path);
            if (value is JsonObject child) Collect(child, path);
        }
    }
    Collect(ManifestNode(Target, installerBytes, installerSig, 1), []);
    foreach (var path in paths)
        foreach (var replacement in new JsonNode?[] { null, new JsonArray((JsonNode?)null) })
        {
            var node = ManifestNode(Target, installerBytes, installerSig, 1);
            JsonNode parent = node;
            foreach (var key in path[..^1]) parent = parent[key]!;
            parent[path[^1]] = replacement?.DeepClone();
            var bytes = Bytes(node);
            var result = new InstallerUpdateDiscovery(new MemoryFeed(bytes, Sign(bytes)), new ManifestReplayStateStore(Path.Combine(work, "replay-null"))).CheckAsync(Current).GetAwaiter().GetResult();
            Require(result.State == InstallerCheckState.Rejected, string.Join('.', path) + ": " + result.State);
        }
    foreach (var text in new[] { "null", "[]", "3", "\"x\"", "{}" })
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var result = new InstallerUpdateDiscovery(new MemoryFeed(bytes, Sign(bytes)), new ManifestReplayStateStore(Path.Combine(work, "replay-null"))).CheckAsync(Current).GetAwaiter().GetResult();
        Require(result.State == InstallerCheckState.Rejected, text + ": " + result.State);
    }
    Require(!Directory.Exists(Path.Combine(work, "replay-null")), "trust state advanced by a rejected manifest");
    return $"{paths.Count} properties x (null, [null]) and 5 non-object documents rejected";
});
Check("F07.replay-lock-contention", () =>
{
    var directory = Path.Combine(work, "replay-lock");
    Directory.CreateDirectory(directory);
    var bytes = Bytes(ManifestNode(Target, installerBytes, installerSig, 60));
    InstallerCheckResult Run() => new InstallerUpdateDiscovery(new MemoryFeed(bytes, Sign(bytes)), new ManifestReplayStateStore(directory)).CheckAsync(Current).GetAwaiter().GetResult();
    InstallerCheckResult busy, brief;
    using (new FileStream(Path.Combine(directory, "manifest-state.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) busy = Run();
    Require(busy.State == InstallerCheckState.Failed && busy.Selection is null && new ManifestReplayStateStore(directory).Current() is null, busy.State + " " + busy.Message);
    var held = new FileStream(Path.Combine(directory, "manifest-state.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    _ = Task.Delay(400).ContinueWith(_ => held.Dispose());
    brief = Run();
    Require(brief.State == InstallerCheckState.UpdateAvailable, brief.State + " " + brief.Message);
    return "held: " + busy.Message + " | brief: waited and succeeded";
});

// ---- F-10: the runner is proven by release evidence, not by the transaction
Check("F10.runner-verified-against-release-evidence", () =>
{
    var f = NewInstallation("f10");
    var runnerName = InstallerUpdateProtocol.UpdaterExecutableName;
    InstallerUpdateTransaction Staged(string label, string runnerText, bool backup)
    {
        var (t, _, _) = Stage(f, label);
        Directory.CreateDirectory(t.RunnerRoot);
        File.WriteAllText(Path.Combine(t.RunnerRoot, runnerName), runnerText);
        if (backup) InstallationSnapshot.Capture(f.Install, t.BackupRoot, f.Registration.ReadUserRegistration()!, new ShortcutLocations(f.Group, f.Desktop));
        using (InstallerTransactionStore.AcquireLock(t))
            return InstallerTransactionStore.Transition(t, InstallerUpdateState.InstallerRunning, "staged",
                x => x with { RunnerFiles = new() { [runnerName] = InstallerMaterials.Sha256File(Path.Combine(t.RunnerRoot, runnerName)) } });
    }
    void Close(InstallerUpdateTransaction t) { using (InstallerTransactionStore.AcquireLock(t)) InstallerTransactionStore.Transition(t, InstallerUpdateState.Failed, "test done"); }

    var genuine = Staged("f10-genuine", "updater-" + Current, backup: true);
    Require(InstallerUpdateRecovery.Find(f.Install) is { } found && UpdateTransactionPaths.Same(found.TransactionFile, genuine.TransactionFile), "genuine runner refused");
    // A forged runner whose hash the transaction itself vouches for.
    File.WriteAllText(Path.Combine(genuine.RunnerRoot, runnerName), "forged");
    using (InstallerTransactionStore.AcquireLock(genuine))
        InstallerTransactionStore.Transition(genuine, InstallerUpdateState.InstallerRunning, "forged", x => x with { RunnerFiles = new() { [runnerName] = InstallerMaterials.Sha256File(Path.Combine(genuine.RunnerRoot, runnerName)) } });
    Require(InstallerUpdateRecovery.Find(f.Install) is null, "forged runner offered");
    Require(Reload(genuine).State == InstallerUpdateState.RollbackFailed && InstallerUpdateBlock.Read() is not null, "refusal must stop automatic updates");
    Unblock();
    // Forged receipt in the backup, consistent with the forged runner but not with the snapshot.
    var forgedReceipt = Staged("f10-receipt", "forged", backup: true);
    var receiptPath = Path.Combine(InstallationSnapshot.FilesRoot(forgedReceipt.BackupRoot), InstallerUpdateProtocol.ReceiptFileName);
    File.WriteAllText(receiptPath, File.ReadAllText(receiptPath).Replace(InstallerMaterials.Sha256File(Path.Combine(f.Install, "updater", runnerName)), forgedReceipt.RunnerFiles![runnerName]));
    Throws<InvalidDataException>(() => InstallerUpdateHandoff.VerifyRunner(forgedReceipt), "forged receipt");
    Close(forgedReceipt);
    // No backup: the untouched installation is the evidence; once it is another version there is none.
    var early = Staged("f10-early", "updater-" + Current, backup: false);
    InstallerUpdateHandoff.VerifyRunner(early);
    File.WriteAllText(Path.Combine(early.RunnerRoot, "extra.dll"), "planted");
    Throws<InvalidDataException>(() => InstallerUpdateHandoff.VerifyRunner(early), "extra runner file");
    File.Delete(Path.Combine(early.RunnerRoot, "extra.dll"));
    File.Copy(Path.Combine(payloadNew, InstallerUpdateProtocol.ReceiptFileName), Path.Combine(f.Install, InstallerUpdateProtocol.ReceiptFileName), true);
    var none = Throws<InvalidDataException>(() => InstallerUpdateHandoff.VerifyRunner(early), "no prior evidence").Message;
    Close(early);
    return none;
});

// ---- F-11: explicit, ownership-aware retirement
Check("F11.declared-owned-unmodified-files-are-retired", () =>
{
    var f = NewInstallation("f11");
    var release = MakePayload(Target, healthy: true, label: "retiring", retired: [$"only-in-{Current}.txt", "extras.txt", "never-existed.dll"]);
    File.WriteAllText(Path.Combine(f.Install, "undeclared-leftover.dll"), "kept");
    var (t, env, _) = Stage(f, "f11", payload: release);
    Require(new InstallerUpdateCoordinator(env).Install(t.TransactionFile) == CoordinatorOutcome.Committed, Reload(t).Reason!);
    Require(!File.Exists(Path.Combine(f.Install, $"only-in-{Current}.txt")), "declared, owned, unmodified file not retired");
    Require(File.ReadAllText(Path.Combine(f.Install, "extras.txt")) == "foreign root sentinel", "declared file the prior release never installed was deleted");
    Require(File.Exists(Path.Combine(f.Install, "undeclared-leftover.dll")) && File.Exists(Path.Combine(f.Install, "foreign", "user-notes.txt")), "undeclared file deleted");
    return File.ReadLines(t.LogPath).Single(l => l.Contains("Retired "))[60..];
});
Check("F11.modified-files-and-foreign-directories-are-kept", () =>
{
    var root = Path.Combine(work, "f11-unit");
    Directory.CreateDirectory(Path.Combine(root, "old", "deep"));
    Directory.CreateDirectory(Path.Combine(root, "mixed"));
    foreach (var name in new[] { "old/deep/a.dll", "mixed/b.dll", "changed.dll" }) File.WriteAllText(Path.Combine(root, name), "shipped");
    File.WriteAllText(Path.Combine(root, "mixed", "user.txt"), "user");
    var prior = new InstallReceipt();
    foreach (var name in new[] { "OLD/deep/A.dll", "mixed/b.dll", "changed.dll" }) prior.Files[name] = InstallerMaterials.Sha256(Encoding.UTF8.GetBytes("shipped"));
    File.WriteAllText(Path.Combine(root, "changed.dll"), "modified by the user");
    var target = new InstallReceipt { Retired = ["old/deep/a.dll", "mixed/b.dll", "changed.dll"] };
    var outcome = PayloadRetirement.Apply(root, target, prior);
    Require(outcome.Retired.Count == 2 && outcome.Kept.Single().StartsWith("changed.dll", StringComparison.Ordinal), string.Join(",", outcome.Kept));
    Require(!Directory.Exists(Path.Combine(root, "old")) && File.Exists(Path.Combine(root, "mixed", "user.txt")), "directories");
    File.WriteAllText(Path.Combine(root, "mixed", "b.dll"), "shipped");
    Require(PayloadRetirement.Apply(root, target, null).Retired.Count == 0 && File.Exists(Path.Combine(root, "mixed", "b.dll")), "retired without a prior receipt");
    return string.Join("; ", outcome.Retired) + " retired; " + outcome.Kept[0];
});
Check("F11.unhealthy-release-restores-retired-files", () =>
{
    var f = NewInstallation("f11-rollback");
    var before = State(f);
    var release = MakePayload(Target, healthy: false, label: "retiring-broken", retired: [$"only-in-{Current}.txt"]);
    var (t, env, _) = Stage(f, "f11-rollback", payload: release);
    Require(new InstallerUpdateCoordinator(env).Install(t.TransactionFile) == CoordinatorOutcome.RolledBack, Reload(t).Reason!);
    Require(File.ReadAllText(t.LogPath).Contains("Retired 1 obsolete"), "nothing was retired, so the test proves nothing");
    RequireRestored(before, f, t);
    return Journal(t);
});
Check("F11.invalid-declarations-rejected", () =>
{
    foreach (var bad in new[] { "shared.txt", "SHARED.TXT", "../x", "unins000.dat", InstallerUpdateProtocol.ReceiptFileName })
    {
        var dir = MakePayload(Target, healthy: true, label: "bad-" + Guid.NewGuid().ToString("N"), retired: [bad]);
        Throws<InvalidDataException>(() => InstallReceipt.Read(dir), bad);
    }
    return "shipped files, escapes and Setup's own state cannot be declared";
});

// ---- F-12: pending renames and free space
Check("F12.pending-rename-forms", () =>
{
    const string root = @"C:\Apps\Cadence Studio";
    foreach (var entry in new[] { @"\??\C:\Apps\Cadence Studio\a.dll", @"!\??\C:\Apps\Cadence Studio\a.dll", @"*1\??\C:\Apps\Cadence Studio\a.dll",
                 @"*2!\??\c:\apps\cadence studio\A.dll", @"\??\C:\Apps\Cadence Studio", @"!\??\C:\Apps\Cadence Studio\" })
        Require(PendingRenames.Mentions(["", @"\??\C:\Windows\Temp\x", entry], root), "missed " + entry);
    foreach (var entry in new[] { "", @"\??\C:\Apps\Cadence Studio 2\a.dll", @"!\??\C:\Apps\Cadence", @"\??\D:\Apps\Cadence Studio\a.dll" })
        Require(!PendingRenames.Mentions([entry], root), "matched " + entry);
    return "6 forms recognised, 4 unrelated ignored";
});
Check("F12.free-space-adds-up-on-one-volume", () =>
{
    var same = InstallerUpdateCoordinator.RequiredSpace(@"C:\p\updates\x", @"c:\apps\Cadence", 1000, 300, 50);
    Require(same.Count == 1 && same.Values.Single() == 2350, string.Join(",", same));
    var split = InstallerUpdateCoordinator.RequiredSpace(@"C:\p\updates\x", @"D:\apps\Cadence", 1000, 300, 50);
    Require(split.Count == 2 && split[@"C:\"] == 1050 && split[@"D:\"] == 1350, string.Join(",", split));
    var f = NewInstallation("f12-space");
    var before = State(f);
    var measured = InstallationSnapshot.MeasureBytes(f.Install);
    // Enough for either need alone, not for both together.
    var (t, env, _) = Stage(f, "f12-space", freeSpace: _ => measured + installerBytes.Length + 1024 * 1024 + 4096);
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.FailedUnchanged && !File.Exists(Path.Combine(work, "setup-ran-f12-space.txt")) && Diff(before, State(f)) == "", outcome.ToString());
    return Reload(t).Reason!;
});

void MakePriorUnhealthy(Fixture f)
{
    // The prior version is complete and verifies, but cannot start.
    File.WriteAllText(Path.Combine(f.Install, "fake-unhealthy"), "broken prior");
}
string MakeExternal(string label)
{
    var directory = Path.Combine(work, "external-" + label);
    Directory.CreateDirectory(directory);
    File.WriteAllText(Path.Combine(directory, "is-EXTRN12345.tmp"), "external");
    File.WriteAllText(Path.Combine(directory, "External.lnk"), "external link");
    return directory;
}
void RequireExternal(string directory) => Require(
    Directory.GetFileSystemEntries(directory).Length == 2 && File.ReadAllText(Path.Combine(directory, "is-EXTRN12345.tmp")) == "external" &&
    File.ReadAllText(Path.Combine(directory, "External.lnk")) == "external link", "external target changed");
void Junction(string link, string target)
{
    using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
    p.WaitForExit();
    Require(p.ExitCode == 0, "mklink failed");
}
void KillCoordinatorAt(string mode, string at, InstallerUpdateTransaction t, Fixture f, string plan)
{
    var config = Path.Combine(work, "crash-" + Guid.NewGuid().ToString("N") + ".json");
    File.WriteAllText(config, JsonSerializer.Serialize(new { mode, mutex = coordinatorMutex, transactionFile = t.TransactionFile, registrationFile = f.RegistrationFile, group = f.Group, desktop = f.Desktop }));
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardError = true };
    foreach (var a in new[] { "--coordinate", config, at }) start.ArgumentList.Add(a);
    start.Environment["CADENCE_FAKE_SETUP_PLAN"] = plan;
    using var p = Process.Start(start)!;
    var error = p.StandardError.ReadToEndAsync();
    Require(p.WaitForExit(90_000), "coordinator did not reach " + at);
    Require(p.ExitCode == CrashingCoordinator.KilledExitCode, $"coordinator exited {p.ExitCode} without reaching {at}: {(error.Wait(1000) ? error.Result : "")}");
}
[System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
static extern bool CreateHardLinkW(string link, string existing, IntPtr security);

// ======================================================================== summary
var failed = results.Count(r => !r.Pass);
Console.WriteLine($"{results.Count - failed}/{results.Count} passed");
if (evidencePath is not null)
    File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
    {
        suite = "CadenceStudio.InstallerUpdate.Tests",
        utc = DateTimeOffset.UtcNow,
        isolationRoot = location.ProfileRoot,
        passed = results.Count - failed,
        failed,
        shard,
        defined,
        results = results.Select(r => new { name = r.Name, pass = r.Pass, detail = r.Detail })
    }, new JsonSerializerOptions { WriteIndented = true }));
return failed == 0 ? 0 : 1;

sealed class Fixture(string install, string group, string desktop, JsonRegistrationStore registration, string registrationFile)
{
    public string Install { get; } = install;
    public string Group { get; } = group;
    public string Desktop { get; } = desktop;
    public JsonRegistrationStore Registration { get; } = registration;
    public string RegistrationFile { get; } = registrationFile;
    public void SetValue(string name, string data)
    {
        var values = Registration.ReadUserRegistration()!.Select(v => v.Name == name ? v with { Data = data } : v).ToList();
        Registration.RestoreUserRegistration(values);
    }
}

/// <summary>File-backed stand-in for HKCU\...\Uninstall\{AppId}_is1, shared with the fake Setup process.</summary>
sealed class JsonRegistrationStore(string path) : IInnoRegistrationStore
{
    public bool Machine { get; set; }
    public IReadOnlyList<RegistryValueSnapshot>? ReadUserRegistration() =>
        File.Exists(path)
            ? JsonSerializer.Deserialize<List<Dictionary<string, string>>>(File.ReadAllText(path))!
                .Select(v => new RegistryValueSnapshot(v["Name"], v["Kind"], v["Data"])).ToList()
            : null;
    public bool MachineRegistrationExists() => Machine;
    public void RestoreUserRegistration(IReadOnlyList<RegistryValueSnapshot> values) =>
        File.WriteAllText(path, JsonSerializer.Serialize(values.Select(v => new Dictionary<string, string>
            { ["Name"] = v.Name, ["Kind"] = v.Kind, ["Data"] = v.Data })));
}

sealed class MemoryFeed(byte[]? manifest, byte[]? signature) : IInstallerUpdateFeed
{
    public string Description => "memory";
    public Task<byte[]> GetManifestAsync(CancellationToken c) => manifest is null ? throw new FileNotFoundException() : Task.FromResult(manifest);
    public Task<byte[]> GetManifestSignatureAsync(CancellationToken c) => signature is null ? throw new FileNotFoundException() : Task.FromResult(signature);
    public Task DownloadAsync(string url, string destination, long size, CancellationToken c) => throw new NotSupportedException();
}
