using System.Diagnostics;
using System.IO;
using System.Windows.Threading;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure.Services;

namespace CadenceStudio.Library.M3.Tests;

internal static class Program
{
    private static int _failures;
    private static int _checks;

    [STAThread]
    private static int Main(string[] args)
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var work = args is ["--save-root-and-exit", var profile, var root]
            ? SaveRootWorkerAsync(profile, root)
            : RunAsync();
        _ = work.ContinueWith(_ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background), TaskScheduler.Default);
        Dispatcher.Run();
        work.GetAwaiter().GetResult();
        Console.WriteLine($"Library M3 checks: {_checks}; failures: {_failures}");
        return _failures == 0 ? 0 : 1;
    }

    private static async Task Check(string name, Func<Task> test)
    {
        var filter = Environment.GetEnvironmentVariable("CADENCE_M3_CASE");
        if (!string.IsNullOrEmpty(filter) && !name.Contains(filter, StringComparison.OrdinalIgnoreCase)) return;
        _checks++;
        try { await test(); Console.WriteLine($"PASS {name}"); }
        catch (Exception error) { _failures++; Console.WriteLine($"FAIL {name}: {error}"); }
    }

    internal static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    internal static async Task Until(Func<bool> predicate, string failure)
    {
        var timer = Stopwatch.StartNew();
        while (!predicate() && timer.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10);
        Require(predicate(), failure);
    }

    private static async Task SaveRootWorkerAsync(string profile, string root)
    {
        var allowed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        Require(Path.GetFullPath(profile).StartsWith(allowed, StringComparison.OrdinalIgnoreCase), "Worker requires a disposable profile.");
        using var fixture = new Fixture();
        var paths = new CadenceStudio.Infrastructure.AppPaths(profile);
        using var vm = fixture.ViewModel(session: new JsonSessionService(paths, fixture.Logger));
        fixture.Picker.Folder = root;
        vm.AddLibraryRootCommand.Execute(null);
        await Until(() => File.Exists(paths.SessionFile) && fixture.Library.ScanCalls > 0 && !vm.IsLibraryScanning,
            "Worker root did not become durable.");
        // Deliberately bypass Shutdown and all finally/Dispose handlers.
        Environment.Exit(0);
    }

    private static async Task RunAsync()
    {
        await Check("Root addition is durable before normal application shutdown", async () =>
        {
            using var fixture = new Fixture();
            fixture.Picker.Folder = fixture.Music();
            using var vm = fixture.ViewModel();
            vm.AddLibraryRootCommand.Execute(null);
            await Until(() => File.Exists(fixture.Paths.SessionFile), "Adding a root did not persist session.json.");
            await Until(() => !vm.IsLibraryScanning, "Automatic fixture scan did not finish.");
            // Dispose is deliberately not Shutdown: reopen settings without the normal exit save.
            var restored = await new JsonSessionService(fixture.Paths, fixture.Logger).LoadAsync();
            Require(restored.LibraryRoots.SequenceEqual([fixture.Picker.Folder]), "Root was not durable before shutdown.");
            using var restarted = fixture.ViewModel(restored);
            Require(restarted.LibraryRoots.SequenceEqual([fixture.Picker.Folder]), "Fresh view model lost saved root.");
        });

        await Check("Pending root saves are ordered and scanning waits for durable configuration", async () =>
        {
            using var fixture = new Fixture();
            var session = new ControlledSession(new JsonSessionService(fixture.Paths, fixture.Logger)) { Hold = true };
            using var vm = fixture.ViewModel(session: session);
            fixture.Picker.Folder = fixture.Music("A");
            vm.AddLibraryRootCommand.Execute(null);
            fixture.Picker.Folder = fixture.Music("B");
            vm.AddLibraryRootCommand.Execute(null);
            try
            {
                Require(session.MaximumActive == 1, "Root saves ran concurrently instead of in invocation order.");
                Require(!vm.StatusText.Contains("roots saved", StringComparison.OrdinalIgnoreCase), "Save was acknowledged before durable completion.");
                vm.ScanLibraryCommand.Execute(null);
                await Task.Delay(30);
                Require(fixture.Library.ScanCalls == 0, "Scan ran while root configuration was not durable.");
            }
            finally { session.Release.TrySetResult(); }
            await Until(() => fixture.Library.ScanCalls > 0 && !vm.IsLibraryScanning, "Latest durable roots did not start a scan.");
            var saved = await new JsonSessionService(fixture.Paths, fixture.Logger).LoadAsync();
            Require(saved.LibraryRoots.SequenceEqual([fixture.Music("A"), fixture.Music("B")]), "An older save overwrote newer roots.");
            Require(!session.MutatedInput, "A queued save received mutable settings owned by the view model.");
        });

        await Check("Failed root saves are not acknowledged and cannot authorize scanning", async () =>
        {
            using var fixture = new Fixture();
            var session = new ControlledSession(new JsonSessionService(fixture.Paths, fixture.Logger)) { Fail = true };
            using var vm = fixture.ViewModel(session: session);
            fixture.Picker.Folder = fixture.Music();
            vm.AddLibraryRootCommand.Execute(null);
            await Until(() => vm.LibraryScanStatus.Contains("not saved", StringComparison.OrdinalIgnoreCase), "Save failure was not reported.");
            vm.ScanLibraryCommand.Execute(null);
            await Task.Delay(30);
            Require(fixture.Library.ScanCalls == 0, "Failed root save still authorized a scan.");
            Require(!File.Exists(fixture.Paths.SessionFile), "Failure unexpectedly wrote settings.");
            session.Fail = false;
            vm.AddLibraryRootCommand.Execute(null); // Re-adding the unsaved root retries persistence.
            await Until(() => File.Exists(fixture.Paths.SessionFile) && fixture.Library.ScanCalls > 0 && !vm.IsLibraryScanning,
                "Unsaved root could not be retried.");
        });

        await Check("Explicit removal is persisted before authorizing only the removed root", async () =>
        {
            using var fixture = new Fixture();
            var a = fixture.Music("A");
            var b = fixture.Music("B");
            var settings = new AppSettings { LibraryRoots = [a, b] };
            using var vm = fixture.ViewModel(settings);
            vm.SelectedLibraryRoot = b;
            vm.RemoveLibraryRootCommand.Execute(null);
            await Until(() => File.Exists(fixture.Paths.SessionFile), "Root removal was not persisted.");
            await Until(() => fixture.Library.ScanCalls > 0 && !vm.IsLibraryScanning, "Removal scan did not complete.");
            var saved = await new JsonSessionService(fixture.Paths, fixture.Logger).LoadAsync();
            Require(saved.LibraryRoots.SequenceEqual([a]), "Removed root survived a restart.");
            Require(fixture.Library.RemovedRoots.Last().SequenceEqual([b]), "Scan did not receive narrowly scoped explicit removal intent.");
            vm.SelectedLibraryRoot = a;
            vm.RemoveLibraryRootCommand.Execute(null);
            await Until(() => fixture.Library.ScanCalls == 2 && !vm.IsLibraryScanning, "Explicit removal of the last root was blocked.");
            Require(fixture.Library.ScanRoots.Last().Length == 0 && fixture.Library.RemovedRoots.Last().SequenceEqual([a]),
                "Last-root removal was confused with missing configuration.");
        });
        await HierarchyChecks.RunAsync(Check);
        await ReliabilityEdgeChecks.RunAsync(Check);
        await VerificationChecks.RunAsync(Check);
        await ReviewRegressionChecks.RunAsync(Check);
    }
}
