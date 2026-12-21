using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CadenceStudio.Core;
using CadenceStudio.Core.Updates;
using CadenceStudio.Core.Updates.Installer;

// Protocol-4 installer-managed updater qualification (host, offline, disposable roots only).
// Usage: CadenceStudio.InstallerUpdate.Tests <fake-setup.exe> <fake-cadence-build-dir> [evidence.json]
if (args.Length < 2) { Console.Error.WriteLine("Usage: <fake-setup.exe> <fake-cadence-dir> [evidence.json]"); return 2; }
var fakeSetup = Path.GetFullPath(args[0]);
var fakeCadence = Path.GetFullPath(args[1]);
var evidencePath = args.Length > 2 ? Path.GetFullPath(args[2]) : null;

var location = UpdateIsolationHarness.BindOrInherit("installer-update-tests");
var work = Path.Combine(Path.GetTempPath(), "CadenceStudio-installer-work-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(work);
var key = ECDsa.Create();
key.ImportFromPem(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "test-only-private.pem")));
var testKeyFingerprint = Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())).ToLowerInvariant();
var results = new List<(string Name, bool Pass, string Detail)>();
long sequence = 100;
const string Current = "1.8.1";
const string Target = "1.8.2";
var arch = UpdateMaterials.Architecture;

void Check(string name, Func<string> body)
{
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
        ["platform"] = "windows", ["architecture"] = arch, ["channel"] = "stable", ["version"] = version,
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
    return "1.8.1 -> 1.8.2 eligible";
});
Check("G1.same-version-not-reinstalled", () => { Require(ValidateNode(ManifestNode(Current, installerBytes, installerSig, 1)).Eligibility == InstallerEligibility.Current, "same"); return "Current"; });
Check("G1.downgrade-never-offered", () => { Require(ValidateNode(ManifestNode(Target, installerBytes, installerSig, 1), "1.8.3").Eligibility == InstallerEligibility.NewerThanPublished, "down"); return "NewerThanPublished"; });
Check("G1.below-minimum-manual", () => { Require(ValidateNode(ManifestNode(Target, installerBytes, installerSig, 1, minimum: "1.8.1"), "1.8.0").Eligibility == InstallerEligibility.BelowMinimumVersion, "min"); return "BelowMinimumVersion"; });

var negative = new (string Name, Action<JsonObject> Mutate)[]
{
    ("schema-3", n => n["schemaVersion"] = 3),
    ("wrong-app", n => n["appId"] = "couchlink"),
    ("wrong-channel", n => n["channel"] = "development"),
    ("wrong-arch", n => n["architecture"] = arch == "win-x64" ? "win-arm64" : "win-x64"),
    ("protocol-3", n => n["updaterProtocolVersion"] = 3),
    ("min-protocol-3", n => n["minimumUpdaterProtocolVersion"] = 3),
    ("zip-package", n => n["installer"]!["packageKind"] = "zip"),
    ("machine-scope", n => n["installer"]!["installScope"] = "per-machine"),
    ("foreign-inno-appid", n => n["installer"]!["innoAppId"] = "00000000-0000-0000-0000-000000000000"),
    ("renamed-installer", n => n["installer"]!["fileName"] = "Setup.exe"),
    ("foreign-origin", n => n["installer"]!["downloadUrl"] = "https://example.com/CadenceStudio-1.8.2-" + arch + "-Setup.exe"),
    ("zip-alias", n => n["installer"]!["fileName"] = $"Cadence-Studio-v1.8.2-{arch}.zip"),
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
    text = text.Replace("\"version\": \"1.8.2\",", "\"version\": \"1.8.2\", \"version\": \"9.9.9\",");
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

string MakePayload(string version, bool healthy, string? label = null)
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
    var receipt = new JsonObject
    {
        ["formatVersion"] = 1, ["appId"] = "cadence-studio", ["innoAppId"] = InstallerUpdateProtocol.InnoAppId,
        ["version"] = version, ["architecture"] = arch, ["files"] = new JsonObject()
    };
    foreach (var file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        receipt["files"]![Path.GetRelativePath(dir, file).Replace('\\', '/')] = InstallerMaterials.Sha256File(file);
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
    int copyLimit = int.MaxValue, string? payload = null, bool hang = false, Func<string, bool>? reboot = null, TimeSpan? setupTimeout = null)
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
            groupDirectory = f.Group, version = Target, exitCode, copyLimit, hang,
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
            HealthTimeout = TimeSpan.FromSeconds(20),
            FreeSpaceMarginBytes = 1024 * 1024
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
    ("version-mismatch", f => f.SetValue("DisplayVersion", "1.8.0")),
    ("uninstaller-missing", f => File.Delete(Path.Combine(f.Install, "unins000.exe"))),
    ("uninstall-log-missing", f => File.Delete(Path.Combine(f.Install, "unins000.dat"))),
    ("uninstaller-outside-root", f => f.SetValue("UninstallString", "\"C:\\Windows\\unins000.exe\"")),
    ("uninstall-command-arguments", f => f.SetValue("UninstallString", $"\"{f.Install}\\unins000.exe\" /SILENT")),
    ("receipt-missing-legacy-install", f => File.Delete(Path.Combine(f.Install, InstallerUpdateProtocol.ReceiptFileName))),
    ("payload-modified", f => File.AppendAllText(Path.Combine(f.Install, "shared.txt"), "tampered")),
    ("payload-file-missing", f => File.Delete(Path.Combine(f.Install, "only-in-1.8.1.txt"))),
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
    Require(File.ReadAllText(Path.Combine(f.Install, "unins000.dat")).Contains("appended-by-1.8.2"), "uninstall log maintained by Setup");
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
    var diff = Diff(before, State(f));
    Require(diff == "", "not restored: " + diff);
    Require(File.ReadAllText(t.LogPath).Contains("Restored 1.8.1 confirmed startup health"), "prior health");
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
    Require(Diff(before, State(f)) == "", "not restored: " + Diff(before, State(f)));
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
    var (t, env, _) = Stage(f, "reboot", reboot: _ => pending);
    var outcome = new InstallerUpdateCoordinator(env).Install(t.TransactionFile);
    Require(outcome == CoordinatorOutcome.RebootPending && InstallerUpdateBlock.Read() is not null, outcome.ToString());
    pending = false;
    var recovered = new InstallerUpdateCoordinator(env).Recover(t.TransactionFile);
    Require(recovered == CoordinatorOutcome.Committed, recovered.ToString());
    Require(InstallerUpdateBlock.TryClear(() => { InnoInstallationClassifier.Classify(f.Registration, f.Install, Target); return true; }), "block not cleared");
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
