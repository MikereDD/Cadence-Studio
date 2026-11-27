using System.IO;
using System.Reflection;
using CadenceStudio.App.ViewModels;
using CadenceStudio.Core.Models;
using CadenceStudio.Library.M3.Tests;

internal static class LibraryStatusPresentationChecks
{
    internal static void Run(Action<string, Action> check)
    {
        check("Cache loading, ready and failed loading expose truthful activity state", () => LoadingAsync().GetAwaiter().GetResult());
        check("Missing root and cancelled scan copy distinguish retained cache from rollback", () => MessagesAsync().GetAwaiter().GetResult());
        check("Newer library initialization is not overwritten by an older completion", () => OverlappingLoadAsync().GetAwaiter().GetResult());
    }

    private static async Task LoadingAsync()
    {
        using var fixture = new Fixture();
        var root = fixture.Music();
        var snapshot = new LibrarySnapshot([Track.FromPath(Path.Combine(root, "one.mp3"))], null);
        var release = new TaskCompletionSource<LibrarySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Library.Load = () => release.Task;
        using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
        var load = vm.InitializeLibraryAsync();
        try
        {
            Require(Get<bool>(vm, "IsLibraryLoading") && Get<bool>(vm, "IsLibraryProgressVisible") &&
                    vm.LibraryScanProgressIsIndeterminate && !vm.IsLibraryScanning,
                "Cache hydration does not report distinct indeterminate loading activity");
            release.SetResult(snapshot);
            await load;
            Require(!Get<bool>(vm, "IsLibraryLoading") && !Get<bool>(vm, "IsLibraryProgressVisible") &&
                    !vm.LibraryScanProgressIsIndeterminate && fixture.Library.ScanCalls == 0,
                "Ready cache still looks busy or started an unnecessary scan");
            fixture.Library.Load = () => Task.FromException<LibrarySnapshot>(new IOException("Generated load failure"));
            await vm.InitializeLibraryAsync();
            Require(!Get<bool>(vm, "IsLibraryLoading") && !Get<bool>(vm, "IsLibraryProgressVisible") &&
                    !vm.StatusText.Contains("rebuild", StringComparison.OrdinalIgnoreCase) &&
                    vm.StatusText.Contains("diagnostics", StringComparison.OrdinalIgnoreCase),
                "Load failure leaves progress active or recommends rebuilding without diagnosis");
        }
        finally { release.TrySetResult(snapshot); }
    }

    private static async Task OverlappingLoadAsync()
    {
        using var fixture = new Fixture();
        var firstResult = new TaskCompletionSource<LibrarySnapshot>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var calls = 0;
        fixture.Library.Load = () =>
            System.Threading.Interlocked.Increment(ref calls) == 1
                ? firstResult.Task
                : Task.FromException<LibrarySnapshot>(
                    new IOException("Generated newer load failure"));

        using var vm = fixture.ViewModel();

        var older = vm.InitializeLibraryAsync();
        var newer = vm.InitializeLibraryAsync();

        await newer;

        Require(vm.LibraryScanStatus.Contains(
            "could not be loaded", StringComparison.Ordinal),
            "Newer failure status was not presented");

        firstResult.SetResult(LibrarySnapshot.Empty);
        await older;

        Require(vm.LibraryScanStatus.Contains(
            "could not be loaded", StringComparison.Ordinal),
            "Older successful load overwrote the newer failure status");

        Require(!vm.IsLibraryLoading && !vm.IsLibraryProgressVisible,
            "Overlapping loads left the library showing activity");
    }

    private static async Task MessagesAsync()
    {
        using var fixture = new Fixture();
        var root = fixture.Music();
        fixture.Library.Snapshot = new LibrarySnapshot([Track.FromPath(Path.Combine(root, "one.mp3"))], null);
        using var missing = fixture.ViewModel();
        await missing.InitializeLibraryAsync();
        missing.ScanLibraryCommand.Execute(null);
        Require(missing.StatusText.Contains("cached tracks", StringComparison.OrdinalIgnoreCase) &&
                missing.IndexedTrackCountText == "1 indexed track" && fixture.Library.ScanCalls == 0,
            "Missing-root status hides the fact that indexed tracks are retained");
        using var vm = fixture.ViewModel(new AppSettings { LibraryRoots = [root] });
        await vm.InitializeLibraryAsync();
        fixture.Library.Scan = _ => Task.FromCanceled<LibraryScanResult>(new CancellationToken(true));
        vm.ScanLibraryCommand.Execute(null);
        await UntilAsync(() => !vm.IsLibraryScanning && vm.LibraryScanStatus == "Scan cancelled");
        Require(vm.StatusText.Contains("committed", StringComparison.OrdinalIgnoreCase) &&
                !Get<bool>(vm, "IsLibraryProgressVisible"),
            "Cancellation falsely suggests batch rollback or leaves progress active");
    }

    private static async Task UntilAsync(Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Require(predicate(), "Status fixture timed out");
    }

    private static T Get<T>(MainWindowViewModel vm, string name) =>
        (T)(typeof(MainWindowViewModel).GetProperty(name, BindingFlags.Public | BindingFlags.Instance) ??
            throw new InvalidOperationException("Missing presentation contract: " + name)).GetValue(vm)!;

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
