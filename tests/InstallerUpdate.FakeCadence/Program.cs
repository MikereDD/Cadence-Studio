using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

// Behaves like Cadence Studio's startup-health confirmation for the version in fake-version.txt.
// fake-hang names a control file; while that exists, a health launch hangs without confirming.
// fake-unhealthy beside the executable makes it exit without confirming (a broken release).
var root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
var version = File.ReadAllText(Path.Combine(root, "fake-version.txt")).Trim();
File.AppendAllText(Path.Combine(root, "launches.log"), $"{DateTime.UtcNow:O} {version} {string.Join(' ', args)}{Environment.NewLine}");
if (File.Exists(Path.Combine(root, "fake-unhealthy"))) return 3;
if (args.Length == 0) { Thread.Sleep(300); return 0; }
var hang = Path.Combine(root, "fake-hang");
if (File.Exists(hang) && File.Exists(File.ReadAllText(hang))) { Thread.Sleep(60000); return 4; }
if (args.Length != 7 || args[0] != "--update-health" || args[1] != "--transaction-id" || args[3] != "--target-version" || args[5] != "--health-marker")
    return 13;
var token = Environment.GetEnvironmentVariable("CADENCE_UPDATE_HEALTH_TOKEN");
Environment.SetEnvironmentVariable("CADENCE_UPDATE_HEALTH_TOKEN", null);
var isolation = Environment.GetEnvironmentVariable("CADENCE_UPDATE_ISOLATION_ROOT");
if (token is null || isolation is null || args[4] != version) return 14;
var expectedMarker = Path.Combine(isolation, "updates", args[2], "health.json");
if (!string.Equals(Path.GetFullPath(args[6]), expectedMarker, StringComparison.OrdinalIgnoreCase)) return 15;
using var self = Process.GetCurrentProcess();
var ticks = self.StartTime.ToUniversalTime().Ticks;
var proof = Convert.ToHexString(HMACSHA256.HashData(Convert.FromHexString(token),
    Encoding.UTF8.GetBytes($"{args[2]}\n{version}\n{self.Id}\n{ticks}"))).ToLowerInvariant();
var receipt = JsonSerializer.Serialize(new
{
    formatVersion = 1, transactionId = args[2], targetVersion = version, processId = self.Id,
    processStartUtcTicks = ticks, confirmedUtc = DateTimeOffset.UtcNow, proof
});
var temporary = expectedMarker + "." + Guid.NewGuid().ToString("N") + ".tmp";
File.WriteAllText(temporary, receipt);
File.Move(temporary, expectedMarker);
Thread.Sleep(1200);
return 0;
