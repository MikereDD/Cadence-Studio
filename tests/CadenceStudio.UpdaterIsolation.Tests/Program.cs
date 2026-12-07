// TD-01 updater storage isolation regression suite.
// Every write lands in this run's own disposable root R. Production-overlap rules are exercised against a
// synthetic production profile inside R; the real production profile is only ever resolved, never a target.
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CadenceStudio.Core;
using CadenceStudio.Core.Updates;

const string Isolation = UpdateStorageLocation.IsolationVariable;
const string Profile = UpdateStorageLocation.TestProfileVariable;
var install = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
var self = Path.Combine(install, "CadenceStudio.exe");
var updater = Path.Combine(install, "updater", "CadenceStudio.Updater.exe");

switch (args)
{
    case ["--child-report"]:
        // Read-only: report how this process resolves updater storage.
        try
        {
            var l = UpdateStorageLocation.Current;
            Console.WriteLine(string.Join("|", l.IsIsolated, l.ProfileRoot, UpdateTransactionPaths.UpdatesRoot,
                new ManifestReplayStateStore().StatePath, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)));
            return 0;
        }
        catch (UpdateIsolationException e) { Console.WriteLine("REJECTED|" + e.Message); return 3; }
    case ["--child-prepare", var count]:
        if (!UpdateIsolationHarness.TryRequireInherited()) return UpdateIsolationHarness.RefusedExitCode;
        for (var i = 0; i < int.Parse(count, System.Globalization.CultureInfo.InvariantCulture); i++)
            Console.WriteLine("STAGING|" + UpdateTransactionStore.Prepare(install, ProductInfo.InformationalVersion, true).StagingRoot);
        return 0;
    case ["--child-bind-and-prepare", var label, var count]:
        var bound = UpdateIsolationHarness.BindOrInherit(label);
        Console.WriteLine("ROOT|" + bound.ProfileRoot);
        for (var i = 0; i < int.Parse(count, System.Globalization.CultureInfo.InvariantCulture); i++)
            Console.WriteLine("STAGING|" + UpdateTransactionStore.Prepare(install, ProductInfo.InformationalVersion, true).StagingRoot);
        return 0;
    case ["--child-resolve-then-establish", var lateRoot]:
        // Read-only production resolution first, then an (invalid) late attempt to isolate.
        _ = UpdateStorageLocation.Current;
        try { UpdateStorageLocation.EstablishIsolation(lateRoot); Console.WriteLine("BOUND"); return 0; }
        catch (UpdateIsolationException e) { Console.WriteLine("REJECTED|" + e.Message); return 3; }
    case ["--child-establish", var root, var protectedRoot]:
        try { UpdateStorageLocation.EstablishIsolation(root, protectedRoot); Console.WriteLine("BOUND"); return 0; }
        catch (UpdateIsolationException e) { Console.WriteLine("REJECTED|" + e.Message); return 3; }
}

var location = UpdateIsolationHarness.BindOrInherit("updater-isolation");
var R = location.ProfileRoot;
var passed = 0;
var failed = 0;
var junctions = new List<string>();

void Check(string name, bool ok, string detail = "")
{
    if (ok) passed++; else failed++;
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}: {name}{(ok || detail.Length == 0 ? "" : " -- " + detail)}");
}
void RejectsWith(string name, string reason, Func<object?> action)
{
    try { action(); Check(name, false, "accepted"); }
    catch (UpdateIsolationException e) { Check(name, e.Message.Contains(reason, StringComparison.Ordinal), "rejected for another reason: " + e.Message); }
    catch (Exception e) { Check(name, false, e.GetType().Name + ": " + e.Message); }
}
void Rejects(string name, Func<object?> action)
{
    try { action(); Check(name, false, "accepted"); }
    catch (UpdateIsolationException) { Check(name, true); }
    catch (Exception e) { Check(name, false, e.GetType().Name + ": " + e.Message); }
}
(int Exit, string Out, string Err) Run(string exe, Action<IDictionary<string, string?>>? environment, params string[] arguments)
{
    var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in arguments) start.ArgumentList.Add(a);
    environment?.Invoke(start.Environment);
    using var p = Process.Start(start)!;
    var o = p.StandardOutput.ReadToEndAsync(); var e = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(120000)) { p.Kill(true); throw new TimeoutException(exe); }
    return (p.ExitCode, o.Result, e.Result);
}
void Unbound(IDictionary<string, string?> env) { env.Remove(Isolation); env.Remove(Profile); }
// Children that would prepare transactions if their guard were bypassed run without isolation but with a
// disposable test profile: the core then fails closed, so even a mutated guard cannot reach production.
var backstopProfile = Path.Combine(R, "backstop-profile");
void Backstop(IDictionary<string, string?> env) { env.Remove(Isolation); env[Profile] = backstopProfile; }
string Dir(params string[] parts) { var d = Path.Combine([R, .. parts]); Directory.CreateDirectory(d); return d; }
string Marked(params string[] parts) { var d = Dir(parts); File.WriteAllText(Path.Combine(d, UpdateStorageLocation.MarkerFileName), "fixture"); return d; }
void Junction(string link, string target)
{
    var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
    foreach (var a in new[] { "/d", "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
    using var p = Process.Start(psi)!; p.WaitForExit();
    if (p.ExitCode != 0 || (File.GetAttributes(link) & FileAttributes.ReparsePoint) == 0) throw new IOException("junction fixture failed");
    junctions.Add(link);
}
int StagingCount() => Directory.Exists(location.UpdatesRoot) ? Directory.GetDirectories(location.UpdatesRoot).Length : 0;
string TreeHash(string root)
{
    var sb = new StringBuilder();
    foreach (var e in Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
    {
        sb.Append(Path.GetRelativePath(root, e)).Append('|');
        if (File.Exists(e)) sb.Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(e)))).Append('|').Append(File.GetLastWriteTimeUtc(e).Ticks);
        sb.Append('\n');
    }
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
}
bool Inside(string path, string root) => Path.GetFullPath(path).StartsWith(Path.TrimEndingDirectorySeparator(root) + "\\", StringComparison.OrdinalIgnoreCase);

var knownLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
var production = Path.Combine(knownLocal, "CadenceStudio");

// Synthetic production profile with sentinels, including an abandoned-looking flat transaction that the
// production cleanup policy would delete if it were ever scanned.
var S = Dir("synthetic-local", "CadenceStudio");
var abandoned = Dir("synthetic-local", "CadenceStudio", "updates", Guid.NewGuid().ToString("N"));
File.WriteAllText(Path.Combine(abandoned, "transaction.json"), "{}");
File.WriteAllText(Path.Combine(abandoned, "updater.log"), "sentinel");
foreach (var f in Directory.GetFiles(abandoned)) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-30));
Directory.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddDays(-30));
File.WriteAllText(Path.Combine(Dir("synthetic-local", "CadenceStudio", "update-trust"), "manifest-stable.json"), "sentinel");
File.WriteAllText(Path.Combine(S, "playlists.json"), "sentinel");
// A planted marker must never authorize the (synthetic) production profile itself.
File.WriteAllText(Path.Combine(S, UpdateStorageLocation.MarkerFileName), "planted");
var syntheticHash = TreeHash(Path.Combine(R, "synthetic-local"));

// 1. Root cause and unchanged production resolution (read-only).
var redirected = Dir("redirected-local");
var report = Run(self, env => { Unbound(env); env["LOCALAPPDATA"] = redirected; }, "--child-report");
var fields = report.Out.Trim().Split('|');
Check("root cause: Known Folder LocalAppData ignores a redirected LOCALAPPDATA", report.Exit == 0 && fields.Length == 5 &&
    !string.Equals(fields[4], redirected, StringComparison.OrdinalIgnoreCase) && string.Equals(fields[4], knownLocal, StringComparison.OrdinalIgnoreCase), report.Out + report.Err);
Check("root cause: LOCALAPPDATA redirection alone does not isolate updater storage", fields.Length == 5 && fields[0] == "False" &&
    !Inside(fields[2], redirected), report.Out);
Check("unbound production updates root unchanged", fields.Length == 5 &&
    fields[2] == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadenceStudio", "updates"), report.Out);
Check("unbound production update-trust unchanged", fields.Length == 5 &&
    fields[3] == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CadenceStudio", "update-trust", $"manifest-{ProductInfo.UpdateChannel}.json"), report.Out);
var pure = UpdateStorageLocation.Resolve(null, null, S);
Check("pure production rule", !pure.IsIsolated && pure.UpdatesRoot == Path.Combine(S, "updates") && pure.UpdateTrustRoot == Path.Combine(S, "update-trust"));
Check("production profile root is the Known Folder profile", UpdateStorageLocation.ProductionProfileRoot == production);
Check("whitespace test profile keeps production rule", !UpdateStorageLocation.Resolve(null, "  ", S).IsIsolated);

// 2. Explicit disposable-root binding of this process.
Check("suite bound to a disposable root", location.IsIsolated && !Inside(R, production) && !Inside(production, R) &&
    File.Exists(Path.Combine(R, UpdateStorageLocation.MarkerFileName)) && Environment.GetEnvironmentVariable(Isolation) == R);
Check("store and replay roots inside the disposable root", Inside(UpdateTransactionPaths.UpdatesRoot, R) && Inside(new ManifestReplayStateStore().StatePath, R));
Check("rebinding the same root is idempotent", ReferenceEquals(UpdateStorageLocation.EstablishIsolation(R), location));
var other = R + "-other";
Rejects("rebinding a resolved process to another root", () => UpdateStorageLocation.EstablishIsolation(other));
Check("refused rebind created nothing", !Directory.Exists(other));

// 3. Resolution rules against the synthetic production profile.
var valid = Marked("roots", "valid");
var accepted = UpdateStorageLocation.Resolve(valid, null, S);
Check("valid marked root accepted", accepted.IsIsolated && accepted.UpdatesRoot == Path.Combine(valid, "updates") && accepted.UpdateTrustRoot == Path.Combine(valid, "update-trust"));
Rejects("empty isolation value", () => UpdateStorageLocation.Resolve("", null, S));
Rejects("whitespace isolation value", () => UpdateStorageLocation.Resolve("   ", null, S));
Rejects("relative isolation root", () => UpdateStorageLocation.Resolve(@"roots\valid", null, S));
Rejects("trailing separator", () => UpdateStorageLocation.Resolve(valid + "\\", null, S));
Rejects("directory traversal", () => UpdateStorageLocation.Resolve(Path.Combine(valid, "..", "valid"), null, S));
Rejects("forward slashes", () => UpdateStorageLocation.Resolve(valid.Replace('\\', '/'), null, S));
Rejects("UNC root", () => UpdateStorageLocation.Resolve(@"\\localhost\share\isolation", null, S));
Rejects("device namespace root", () => UpdateStorageLocation.Resolve(@"\\?\" + valid, null, S));
Rejects("missing root", () => UpdateStorageLocation.Resolve(valid + "-missing", null, S));
Rejects("root without marker", () => UpdateStorageLocation.Resolve(Dir("roots", "unmarked"), null, S));
var markerDir = Dir("roots", "marker-is-directory");
Directory.CreateDirectory(Path.Combine(markerDir, UpdateStorageLocation.MarkerFileName));
Rejects("marker that is a directory", () => UpdateStorageLocation.Resolve(markerDir, null, S));
Rejects("marked root equal to production", () => UpdateStorageLocation.Resolve(S, null, S));
Rejects("root containing the user profile",
    () => UpdateStorageLocation.Resolve(Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!, null, S));
Rejects("root equal to LocalAppData", () => UpdateStorageLocation.Resolve(knownLocal, null, S));
// The protected-folder rule must reject on its own, before existence and marker checks (reason asserted).
const string ProtectedReason = "protected user or system folder";
RejectsWith("real production profile protected under an injected production root", ProtectedReason, () => UpdateStorageLocation.Resolve(production, null, S));
RejectsWith("root inside the installed application", ProtectedReason,
    () => UpdateStorageLocation.Resolve(Path.Combine(knownLocal, "Programs", "Cadence Studio", "isolation"), null, S));
RejectsWith("Windows folder protected", ProtectedReason, () => UpdateStorageLocation.Resolve(Environment.GetFolderPath(Environment.SpecialFolder.Windows), null, S));
RejectsWith("Program Files protected", ProtectedReason, () => UpdateStorageLocation.Resolve(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), null, S));
RejectsWith("ProgramData protected", ProtectedReason, () => UpdateStorageLocation.Resolve(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), null, S));
Rejects("volume root", () => UpdateStorageLocation.Resolve(Path.GetPathRoot(R)!, null, S));
Rejects("root inside production", () => UpdateStorageLocation.Resolve(Path.Combine(S, "updates"), null, S));
Rejects("root containing production", () => UpdateStorageLocation.Resolve(Path.Combine(R, "synthetic-local"), null, S));
Rejects("root case-variant of production", () => UpdateStorageLocation.Resolve(S.ToUpperInvariant(), null, S));
var junctionRoot = Path.Combine(Dir("roots"), "junction-root");
Junction(junctionRoot, valid);
Rejects("junction root", () => UpdateStorageLocation.Resolve(junctionRoot, null, S));
var realParent = Dir("roots", "real-parent");
Marked("roots", "real-parent", "child");
var viaJunction = Path.Combine(R, "roots", "via-junction");
Junction(viaJunction, realParent);
Rejects("root beneath a junction", () => UpdateStorageLocation.Resolve(Path.Combine(viaJunction, "child"), null, S));
var junctionIntoProduction = Path.Combine(R, "roots", "into-production");
Junction(junctionIntoProduction, S);
Rejects("junction aliasing production", () => UpdateStorageLocation.Resolve(junctionIntoProduction, null, S));
var updatesJunction = Marked("roots", "updates-junction");
Junction(Path.Combine(updatesJunction, "updates"), Path.Combine(S, "updates"));
Rejects("updates subdirectory junction", () => UpdateStorageLocation.Resolve(updatesJunction, null, S));
var trustJunction = Marked("roots", "trust-junction");
Junction(Path.Combine(trustJunction, "update-trust"), Path.Combine(S, "update-trust"));
Rejects("update-trust subdirectory junction", () => UpdateStorageLocation.Resolve(trustJunction, null, S));
// 8.3 aliasing is the case only final-path resolution catches. If the run volume has no short names, use a
// marked synthetic profile under the real Temp folder (never the production profile).
string ShortName(string path)
{
    var buffer = new char[1024];
    var length = GetShortPathNameW(path, buffer, buffer.Length);
    return length > 0 ? new string(buffer, 0, (int)length) : path;
}
var aliasProfile = S;
string? aliasFixture = null;
if (string.Equals(ShortName(S), S, StringComparison.OrdinalIgnoreCase))
{
    aliasFixture = Path.Combine(knownLocal, "Temp", $"CadenceStudio-td01-alias-{Guid.NewGuid():N}");
    aliasProfile = Path.Combine(aliasFixture, "CadenceStudioProfile");
    Directory.CreateDirectory(aliasProfile);
    File.WriteAllText(Path.Combine(aliasProfile, UpdateStorageLocation.MarkerFileName), "planted");
    Console.WriteLine("NOTE: 8.3 alias case uses " + aliasProfile);
}
var aliasShort = ShortName(aliasProfile);
if (!string.Equals(aliasShort, aliasProfile, StringComparison.OrdinalIgnoreCase))
    // Path.GetFullPath expands 8.3 names, so Canonical rejects the alias first; final-path comparison is the backstop.
    RejectsWith("8.3 alias of a marked production profile", "canonical absolute local path",
        () => UpdateStorageLocation.Resolve(aliasShort, null, aliasProfile));
else
    Check("8.3 alias available for the final-path check", false, "no short names on the run or Temp volume");
Rejects("test profile without update isolation", () => UpdateStorageLocation.Resolve(null, valid, S));
Rejects("ambiguous test profile and isolation root", () => UpdateStorageLocation.Resolve(valid, Marked("roots", "other-profile"), S));
Check("test profile equal to isolation root", UpdateStorageLocation.Resolve(valid, valid.ToUpperInvariant() + "\\", S).IsIsolated);

// 4. Binding validates before it creates anything (fresh, unbound child processes).
var intoProduction = Path.Combine(S, "bind-here");
var r1 = Run(self, Unbound, "--child-establish", intoProduction, S);
Check("binding inside production rejected before creation", r1.Exit == 3 && !Directory.Exists(intoProduction), r1.Out + r1.Err);
var throughJunction = Path.Combine(viaJunction, "bind-here");
var r2 = Run(self, Unbound, "--child-establish", throughJunction, S);
Check("binding through a junction rejected before creation", r2.Exit == 3 && !Directory.Exists(Path.Combine(realParent, "bind-here")), r2.Out + r2.Err);
var fresh = Path.Combine(R, "roots", "fresh-bind");
var r3 = Run(self, Unbound, "--child-establish", fresh, S);
Check("binding a new disposable root creates root and marker", r3.Exit == 0 && File.Exists(Path.Combine(fresh, UpdateStorageLocation.MarkerFileName)), r3.Out + r3.Err);
var late = Path.Combine(R, "roots", "late-bind");
var r6 = Run(self, Unbound, "--child-resolve-then-establish", late);
Check("a process that resolved production cannot later bind isolation", r6.Exit == 3 && !Directory.Exists(late), r6.Out + r6.Err);
var fresh2 = Path.Combine(R, "roots", "fresh-bind-2");
var r4 = Run(self, null, "--child-establish", fresh2, S);
Check("binding against a different inherited root rejected", r4.Exit == 3 && !Directory.Exists(fresh2), r4.Out + r4.Err);
var r5 = Run(self, env => { env.Remove(Isolation); env[Profile] = valid; }, "--child-establish", fresh2, S);
Check("binding against a different test profile rejected", r5.Exit == 3 && !Directory.Exists(fresh2), r5.Out + r5.Err);

// 5. Child processes.
var childReport = Run(self, null, "--child-report");
Check("child inherits the isolation root", childReport.Out.StartsWith("True|" + R + "|", StringComparison.Ordinal), childReport.Out);
var dry = UpdateTransactionStore.Prepare(install, ProductInfo.InformationalVersion, true);
var dryFile = Path.Combine(dry.StagingRoot, "transaction.json");
var dryRun = Run(updater, null, "--dry-run", "--transaction", dryFile);
Check("real updater child completes a dry run in the isolated root", dryRun.Exit == 0 && Inside(dry.StagingRoot, R) &&
    UpdateTransactionStore.Read(dryFile, install, requirePrepared: false).State == UpdateTransactionState.DryRunCompleted, dryRun.Out + dryRun.Err);
var stranded = UpdateTransactionStore.Prepare(install, ProductInfo.InformationalVersion, true);
var strandedFile = Path.Combine(stranded.StagingRoot, "transaction.json");
var strandedBytes = File.ReadAllBytes(strandedFile);
var noIso = Run(updater, Unbound, "--dry-run", "--transaction", strandedFile);
Check("updater without inherited isolation rejects before any write", noIso.Exit == 1 && noIso.Err.Contains("outside the owned root") &&
    File.ReadAllBytes(strandedFile).SequenceEqual(strandedBytes) && !File.Exists(Path.Combine(stranded.StagingRoot, "active.lock")), noIso.Err);
var unmarked = Path.Combine(R, "roots", "unmarked");
var badIso = Run(updater, env => env[Isolation] = unmarked, "--dry-run", "--transaction", strandedFile);
Check("updater with invalid isolation fails closed", badIso.Exit == 1 && badIso.Err.Contains(nameof(UpdateIsolationException)) &&
    File.ReadAllBytes(strandedFile).SequenceEqual(strandedBytes), badIso.Err);
var before = StagingCount();
var c1 = Run(self, Backstop, "--child-prepare", "1");
Check("fixture child without inherited isolation refuses", c1.Exit == UpdateIsolationHarness.RefusedExitCode && StagingCount() == before, c1.Out + c1.Err);
var c2 = Run(self, env => env[Isolation] = unmarked, "--child-prepare", "1");
Check("fixture child with invalid isolation refuses", c2.Exit == UpdateIsolationHarness.RefusedExitCode && StagingCount() == before, c2.Out + c2.Err);
var c3 = Run(self, env => env[Profile] = valid, "--child-prepare", "1");
Check("fixture child with ambiguous isolation refuses", c3.Exit == UpdateIsolationHarness.RefusedExitCode && StagingCount() == before, c3.Out + c3.Err);
var c4 = Run(self, null, "--child-prepare", "1");
Check("fixture child with inherited isolation prepares inside the root", c4.Exit == 0 && StagingCount() == before + 1 &&
    c4.Out.Split('\n').Where(l => l.StartsWith("STAGING|", StringComparison.Ordinal)).All(l => Inside(l.Trim()[8..], R)), c4.Out + c4.Err);

// 6. Transaction creation, recovery, health handshake and cleanup.
var t = UpdateTransactionStore.Prepare(install, ProductInfo.InformationalVersion, true);
var tFile = Path.Combine(t.StagingRoot, "transaction.json");
Check("transaction staged inside the isolated updates root", Inside(t.StagingRoot, location.UpdatesRoot) && Inside(t.HealthMarkerPath, location.UpdatesRoot));
Check("transaction recovered by Read", UpdateTransactionStore.Read(tFile, install) == t);
t = UpdateTransactionStore.Transition(t, UpdateTransactionState.Validated, "Isolation fixture.");
t = UpdateTransactionStore.Transition(t, UpdateTransactionState.Failed, "Isolation fixture.");
Check("transitions persisted in the isolated root", UpdateTransactionStore.Read(tFile, install, requirePrepared: false).State == UpdateTransactionState.Failed &&
    File.ReadAllText(Path.Combine(t.StagingRoot, "updater.log")).Contains("Failed"));
var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
Environment.SetEnvironmentVariable(UpdateHealthHandshake.TokenEnvironmentVariable, token);
var healthOk = UpdateHealthHandshake.TryParseStartupArguments(["--update-health", "--transaction-id", t.TransactionId,
    "--target-version", ProductInfo.InformationalVersion, "--health-marker", t.HealthMarkerPath], out var request, out _);
Check("health marker accepted only inside the isolated root", healthOk && request is not null && request.MarkerPath == t.HealthMarkerPath);
Environment.SetEnvironmentVariable(UpdateHealthHandshake.TokenEnvironmentVariable, token);
var healthElsewhere = UpdateHealthHandshake.TryParseStartupArguments(["--update-health", "--transaction-id", t.TransactionId,
    "--target-version", ProductInfo.InformationalVersion, "--health-marker", Path.Combine(S, "updates", t.TransactionId, "health.json")], out var rejected, out _);
Check("health marker in a production-like root rejected", !healthElsewhere && rejected is null);
Environment.SetEnvironmentVariable(UpdateHealthHandshake.TokenEnvironmentVariable, null);
var kept = UpdateTransactionStore.Prepare(install, ProductInfo.InformationalVersion, true);
File.WriteAllText(Path.Combine(kept.StagingRoot, "keep.txt"), "unknown content");
foreach (var dir in new[] { t.StagingRoot, kept.StagingRoot })
{
    foreach (var f in Directory.GetFiles(dir)) File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-8));
    Directory.SetLastWriteTimeUtc(dir, DateTime.UtcNow.AddDays(-8));
}
var removed = UpdateTransactionStore.CleanupAbandoned();
Check("cleanup removes an abandoned isolated transaction", removed >= 1 && !Directory.Exists(t.StagingRoot));
Check("cleanup retains unknown content", Directory.Exists(kept.StagingRoot));
Check("cleanup never reaches the production-like sentinel", Directory.Exists(abandoned) && File.Exists(Path.Combine(abandoned, "updater.log")));

// 7. Update-trust, absent then existing.
Check("isolated update-trust initially absent", !Directory.Exists(location.UpdateTrustRoot));
var hash = Convert.ToHexString(SHA256.HashData("fixture-manifest"u8.ToArray())).ToLowerInvariant();
var store = new ManifestReplayStateStore();
Check("absent update-trust created inside the isolated root", store.Observe(1, hash, DateTimeOffset.UtcNow.ToString("O")) &&
    Directory.Exists(location.UpdateTrustRoot) && File.Exists(store.StatePath) && Inside(store.StatePath, R));
var again = new ManifestReplayStateStore();
Check("existing update-trust advances", again.Observe(2, hash, DateTimeOffset.UtcNow.ToString("O")) && !again.Observe(2, hash, DateTimeOffset.UtcNow.ToString("O")));
try { again.Observe(1, hash, DateTimeOffset.UtcNow.ToString("O")); Check("existing update-trust rollback rejected", false); }
catch (InvalidDataException) { Check("existing update-trust rollback rejected", true); }

// 8. Concurrent fixtures.
var shared = Enumerable.Range(0, 3).Select(_ => Task.Run(() => Run(self, null, "--child-prepare", "5"))).ToArray();
Task.WaitAll(shared);
var sharedStaging = shared.SelectMany(s => s.Result.Out.Split('\n')).Where(l => l.StartsWith("STAGING|", StringComparison.Ordinal)).Select(l => l.Trim()[8..]).ToList();
Check("concurrent children share the inherited root without collision", shared.All(s => s.Result.Exit == 0) && sharedStaging.Count == 15 &&
    sharedStaging.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 15 && sharedStaging.All(p => Inside(p, location.UpdatesRoot)) &&
    sharedStaging.All(p => UpdateTransactionStore.Read(Path.Combine(p, "transaction.json"), install).StagingRoot == p));
var independent = Enumerable.Range(0, 3).Select(_ => Task.Run(() => Run(self, Backstop, "--child-bind-and-prepare", "isolation-concurrent", "3"))).ToArray();
Task.WaitAll(independent);
var roots = independent.Select(s => s.Result.Out.Split('\n').FirstOrDefault(l => l.StartsWith("ROOT|", StringComparison.Ordinal))?.Trim()[5..] ?? "").ToList();
var independentOk = independent.All(s => s.Result.Exit == 0) && roots.All(r => r.Length > 0) &&
    roots.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 3 && roots.All(r => !Inside(r, R) && !Inside(r, production));
for (var i = 0; i < independent.Length && independentOk; i++)
{
    var staged = independent[i].Result.Out.Split('\n').Where(l => l.StartsWith("STAGING|", StringComparison.Ordinal)).Select(l => l.Trim()[8..]).ToList();
    independentOk = staged.Count == 3 && staged.All(p => Inside(p, roots[i]));
}
Check("concurrent independent fixtures bind disjoint disposable roots", independentOk, string.Join(" ; ", roots));

// 9. Harness guard.
try { UpdateIsolationHarness.Verify(UpdateStorageLocation.Resolve(null, null, UpdateStorageLocation.ProductionProfileRoot), R); Check("guard rejects a production location", false); }
catch (InvalidOperationException) { Check("guard rejects a production location", true); }
try { UpdateIsolationHarness.Verify(accepted, R); Check("guard rejects a different isolated root", false); }
catch (InvalidOperationException) { Check("guard rejects a different isolated root", true); }
Check("guard accepts this process", UpdateIsolationHarness.TryRequireInherited());

// 10. Synthetic production preserved; remove only fixture junctions themselves.
Check("synthetic production sentinels unchanged", TreeHash(Path.Combine(R, "synthetic-local")) == syntheticHash);
foreach (var link in junctions.OrderByDescending(l => l.Length))
    if (Directory.Exists(link) && (File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0) Directory.Delete(link, recursive: false);
Check("fixture junctions removed", junctions.All(l => !Directory.Exists(l)));
if (aliasFixture is not null)
{
    // Remove exactly what this run created outside its own root, non-recursively.
    File.Delete(Path.Combine(aliasProfile, UpdateStorageLocation.MarkerFileName));
    Directory.Delete(aliasProfile, recursive: false);
    Directory.Delete(aliasFixture, recursive: false);
    Check("8.3 alias fixture outside the run root removed", !Directory.Exists(aliasFixture));
}

Console.WriteLine($"{passed} update isolation checks passed, {failed} failed. Root retained: {R}");
return failed == 0 ? 0 : 1;

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern uint GetShortPathNameW(string longPath, [Out] char[] shortPath, int length);
