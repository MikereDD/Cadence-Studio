using System.Text.Json;

// Emulates what Inno Setup does to a per-user installation, driven by a plan file named in
// CADENCE_FAKE_SETUP_PLAN: copy payload files (logging "Dest filename:" like Inno), rewrite the
// uninstall log, update the registration (JSON registration store), maintain shortcuts, exit code.
var planPath = Environment.GetEnvironmentVariable("CADENCE_FAKE_SETUP_PLAN") ?? throw new InvalidOperationException("No plan.");
var plan = JsonDocument.Parse(File.ReadAllText(planPath)).RootElement;
string S(string name) => plan.GetProperty(name).GetString()!;
var expected = new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/NOCANCEL", "/SP-", "/NOCLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS" };
if (args.Length != 8 || !args.Take(7).SequenceEqual(expected) || !args[7].StartsWith("/LOG=", StringComparison.Ordinal)) return 90;
// Inno's real shape: the stub starts a worker extracted to %TEMP%\is-*.tmp\<name>.tmp that does the work.
// "orphanWorker" lets the stub die at once while the worker lives on for the given milliseconds first;
// "workerName" gives the worker another name, as for a helper process.
if (plan.TryGetProperty("orphanWorker", out var orphan) && orphan.GetInt32() > 0)
{
    if (Environment.GetEnvironmentVariable("CADENCE_FAKE_SETUP_WORKER") is null)
    {
        var self = Environment.ProcessPath!;
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "is-" + Convert.ToHexString(Guid.NewGuid().ToByteArray())[..10] + ".tmp")).FullName;
        var name = plan.TryGetProperty("workerName", out var n) && n.GetString() is { Length: > 0 } custom ? custom : Path.ChangeExtension(Path.GetFileName(self), ".tmp");
        var worker = Path.Combine(directory, name);
        File.Copy(self, worker);
        var start = new System.Diagnostics.ProcessStartInfo(worker) { UseShellExecute = false };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        start.Environment["CADENCE_FAKE_SETUP_WORKER"] = "1";
        System.Diagnostics.Process.Start(start)!.Dispose();
        return 1;
    }
    Thread.Sleep(orphan.GetInt32());
}
var log = args[7][5..];
File.WriteAllText(S("ranMarker"), string.Join(' ', args));
using var writer = new StreamWriter(log) { AutoFlush = true };
writer.WriteLine("Log opened. (fake Inno Setup)");
var install = S("installRoot");
var payload = S("payloadRoot");
var limit = plan.TryGetProperty("copyLimit", out var l) ? l.GetInt32() : int.MaxValue;
var copied = 0;
foreach (var source in Directory.GetFiles(payload, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
{
    if (copied++ >= limit)
    {
        // Inno 6.7 extracts each file to is-XXXXXXXXXX.tmp beside its destination before renaming it;
        // an interruption leaves that partial file behind, and no log line names it.
        File.WriteAllText(Path.Combine(install, "is-" + Convert.ToHexString(Guid.NewGuid().ToByteArray())[..10] + ".tmp"), "partial copy");
        if (plan.TryGetProperty("hang", out var hang) && hang.GetBoolean()) Thread.Sleep(Timeout.Infinite);
        writer.WriteLine("Fatal exception during installation (fake).");
        return plan.GetProperty("exitCode").GetInt32();
    }
    var destination = Path.Combine(install, Path.GetRelativePath(payload, source));
    writer.WriteLine("-- File entry --");
    writer.WriteLine("Dest filename: " + destination);
    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
    // Inno retries a file in use four times, one second apart, then fails. A program that has just
    // exited can keep its files busy for a moment.
    for (var retries = 4; ; retries--)
    {
        try { File.Copy(source, destination, overwrite: true); break; }
        catch (Exception exception) when (retries > 0 && exception is IOException or UnauthorizedAccessException)
        {
            writer.WriteLine($"The existing file appears to be in use ({exception.HResult & 0xFFFF}). Retrying.");
            Thread.Sleep(1000);
        }
    }
}
File.AppendAllText(Path.Combine(install, "unins000.dat"), "appended-by-" + S("version") + Environment.NewLine);
var registration = S("registrationFile");
var values = JsonSerializer.Deserialize<List<Dictionary<string, string>>>(File.ReadAllText(registration))!;
foreach (var value in values)
    if (value["Name"] == "DisplayVersion") value["Data"] = S("version");
values.Add(new() { ["Name"] = "Inno Setup: Setup Version", ["Kind"] = "String", ["Data"] = "fake-6.7.3" });
values = values.GroupBy(v => v["Name"]).Select(g => g.Last()).ToList();
File.WriteAllText(registration, JsonSerializer.Serialize(values));
foreach (var shortcut in new[] { "Cadence Studio.lnk" }.Concat(plan.TryGetProperty("extraShortcut", out var extra) && extra.GetString() is { Length: > 0 } e ? [e] : []))
{
    writer.WriteLine("-- Icon entry --");
    writer.WriteLine("Dest filename: " + Path.Combine(S("groupDirectory"), shortcut));
    File.WriteAllText(Path.Combine(S("groupDirectory"), shortcut), "shortcut-" + S("version"));
}
writer.WriteLine("Installation process succeeded.");
return plan.GetProperty("exitCode").GetInt32();
