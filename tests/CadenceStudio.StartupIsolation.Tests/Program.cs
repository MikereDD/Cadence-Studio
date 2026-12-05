using CadenceStudio.App.Services;
using Microsoft.Win32;
using System.Reflection;

const string ProfileVariable = "CADENCE_V2_TEST_PROFILE";
const string ExistingRegistration = "\"C:\\generated-only\\installed-CadenceStudio.exe\"";
const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
var originalProfile = Environment.GetEnvironmentVariable(ProfileVariable);
var failures = 0;
var checks = 0;

// Fail closed before any service call if the source shadow was not compiled in.
if (typeof(RegistryKey).Assembly != Assembly.GetExecutingAssembly() ||
    typeof(WindowsStartupService).Assembly != Assembly.GetExecutingAssembly())
    throw new InvalidOperationException("Refusing to run: live registry or production App assembly resolved.");
Console.WriteLine("Registry backend: in-memory source shadow; no native registry access.");

void Check(string name, Action action)
{
    checks++;
    try { action(); Console.WriteLine("PASS " + name); }
    catch (Exception error) { failures++; Console.WriteLine("FAIL " + name + ": " + error.Message); }
}
static void Require(bool condition, string message)
{ if (!condition) throw new InvalidOperationException(message); }
void Reset(string? profile, object? value)
{
    Environment.SetEnvironmentVariable(ProfileVariable, profile);
    RegistryKey.Reset(value);
}

try
{
    Check("Production enabled path still registers this executable in current-user Run", () =>
    {
        Reset(null, ExistingRegistration);
        Require(WindowsStartupService.TrySetEnabled(true, out var error) && error is null, "Enable failed");
        Require(RegistryKey.Sets == 1 && RegistryKey.Deletes == 0 && RegistryKey.AccessCalls > 0,
            "Production writes were skipped or changed");
        Require(Equals(RegistryKey.StoredValue, $"\"{Environment.ProcessPath}\""), "Wrong production executable command");
        Require(RegistryKey.OpenedHive == RegistryHive.CurrentUser && RegistryKey.LastPath == RunPath &&
            RegistryKey.LastValueName == "Cadence Studio", "Production registration target changed");
        Require(RegistryKey.OpenedView == (Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32),
            "Production registry view changed");
    });
    Check("Production disabled path still removes its registration", () =>
    {
        Reset(null, ExistingRegistration);
        Require(WindowsStartupService.TrySetEnabled(false, out var error) && error is null, "Disable failed");
        Require(RegistryKey.Deletes == 1 && RegistryKey.Sets == 0 && RegistryKey.StoredValue is null,
            "Production removal behavior changed");
    });
    Check("Empty profile variable retains production behavior", () =>
    {
        Reset("", ExistingRegistration);
        Require(WindowsStartupService.TrySetEnabled(false, out _) && RegistryKey.Deletes == 1,
            "Empty variable must not activate isolation");
    });
    Check("Whitespace profile variable retains production behavior", () =>
    {
        Reset("   ", null);
        Require(WindowsStartupService.TrySetEnabled(true, out _) && RegistryKey.Sets == 1,
            "Whitespace variable must not activate isolation");
    });
    Check("Isolated disabled startup never opens or deletes real-user registration", () =>
    {
        Reset(Path.Combine(Path.GetTempPath(), "GeneratedStartupIsolation"), ExistingRegistration);
        Require(WindowsStartupService.TrySetEnabled(false, out var error) && error is null, "Isolated disable must succeed locally");
        Require(RegistryKey.AccessCalls == 0 && Equals(RegistryKey.StoredValue, ExistingRegistration),
            $"Isolated disable reached registry {RegistryKey.AccessCalls} times and altered retained registration");
    });
    Check("Isolated enabled startup never replaces production registration", () =>
    {
        Reset(Path.Combine(Path.GetTempPath(), "GeneratedStartupIsolation"), ExistingRegistration);
        Require(WindowsStartupService.TrySetEnabled(true, out var error) && error is null, "Isolated enable must succeed locally");
        Require(RegistryKey.AccessCalls == 0 && Equals(RegistryKey.StoredValue, ExistingRegistration),
            $"Isolated enable reached registry {RegistryKey.AccessCalls} times and replaced retained registration");
    });
    Check("Isolated enabled startup preserves absent production registration", () =>
    {
        Reset(Path.Combine(Path.GetTempPath(), "GeneratedStartupIsolation"), null);
        Require(WindowsStartupService.TrySetEnabled(true, out _) && RegistryKey.AccessCalls == 0 && RegistryKey.StoredValue is null,
            "Isolated enable must not create production registration");
    });
    Check("Nonempty invalid profile request also fails safe against registry writes", () =>
    {
        // App startup rejects relative profiles before constructing the view model.
        // The service must still not write globally if independently called this way.
        Reset("relative-generated-profile", ExistingRegistration);
        Require(WindowsStartupService.TrySetEnabled(false, out _) && RegistryKey.AccessCalls == 0 &&
            Equals(RegistryKey.StoredValue, ExistingRegistration), "Invalid test request escaped isolation");
    });
    Check("Production IsEnabled observation remains read-only", () =>
    {
        Reset(null, ExistingRegistration);
        Require(WindowsStartupService.IsEnabled && RegistryKey.AccessCalls > 0 && RegistryKey.Sets == 0 && RegistryKey.Deletes == 0,
            "IsEnabled read semantics changed");
    });
    Check("Every shutdown trigger has a distinct log description", () =>
    {
        var triggers = Enum.GetValues<ShutdownTrigger>();
        Require(triggers.Length >= 6, "Expected tray, window, update install, update health, second instance and session end triggers");
        var descriptions = triggers.Select(ShutdownTriggerText.Describe).ToList();
        Require(descriptions.All(d => !string.IsNullOrWhiteSpace(d)), "Every trigger needs a description");
        Require(descriptions.Distinct(StringComparer.OrdinalIgnoreCase).Count() == triggers.Length, "Descriptions must be distinguishable");
    });
    Check("Shutdown request and completion log lines name the trigger", () =>
    {
        Require(ShutdownTriggerText.RequestLogLine(ShutdownTrigger.TrayMenuExit) == "Shutdown requested: tray menu Exit.",
            "Request line must name the tray trigger");
        Require(ShutdownTriggerText.CompletionLogLine(ShutdownTrigger.UpdateInstall) == "Cadence Studio shutdown completed (update install).",
            "Completion line must name the trigger");
        Require(ShutdownTriggerText.CompletionLogLine(null) == "Cadence Studio shutdown completed (trigger not recorded).",
            "An unrecorded trigger must be explicit, never blank");
    });
    Check("Second-instance handoff is logged with its PID before it exits", () =>
    {
        var lines = ShutdownTriggerText.SecondInstanceHandoffLogLines(4242);
        Require(lines.Count == 2, $"expected 2 lines, got {lines.Count}");
        Require(lines[0] == "Second instance PID=4242 found a running instance for this profile; activating it.", $"Got '{lines[0]}'");
        Require(lines[1] == ShutdownTriggerText.RequestLogLine(ShutdownTrigger.SecondInstance), $"Got '{lines[1]}'");
    });
    Check("Production window title and tray tooltip carry no test marker", () =>
    {
        foreach (var value in new string?[] { null, "", "   " })
            Require(TestProfileMarker.Decorate("Cadence Studio", value) == "Cadence Studio", $"Unexpected marker for '{value}'");
    });
    Check("Isolated test profile is visibly marked in title and tray tooltip", () =>
    {
        var marked = TestProfileMarker.Decorate("Cadence Studio", Path.Combine(Path.GetTempPath(), "GeneratedProfile"));
        Require(marked == "Cadence Studio [TEST PROFILE]", $"Got '{marked}'");
        Require(marked.Length <= 63, "NotifyIcon tooltips are limited to 63 characters");
        Require(TestProfileMarker.ProfileVariable == ProfileVariable, "Marker must follow the same profile variable as startup");
    });
}
finally { Environment.SetEnvironmentVariable(ProfileVariable, originalProfile); }
Console.WriteLine($"Startup isolation checks: {checks}; failures: {failures}");
return failures == 0 ? 0 : 1;
