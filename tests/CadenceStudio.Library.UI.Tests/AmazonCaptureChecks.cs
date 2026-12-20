using System.Reflection;
using System.Windows.Threading;
using CadenceStudio.App.ViewModels;
using CadenceStudio.App.Views;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;

internal static partial class LibraryKeyboardRoutingChecks
{
    // Real dispatcher, production view model and view. No browser initialization or live capture.
    private static void CheckCapture(Action<string, Action> check)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
        static float Peak(MainWindowViewModel vm) => ((float[])typeof(MainWindowViewModel)
            .GetField("_barTargets", instance)!.GetValue(vm)!).DefaultIfEmpty().Max();
        void Scenario(string name, Action<MainWindowViewModel, CaptureProbe> exercise) => check("Amazon VM: " + name, () =>
        {
            var capture = new CaptureProbe();
            using var fixture = new RoutingFixture(capture);
            var vm = fixture.ViewModel;
            if (!vm.IsVisualizerEnabled) vm.ToggleVisualizerCommand.Execute(null);
            if (!vm.IsAmazonMusicVisualizationEnabled) vm.ToggleAmazonMusicVisualizationCommand.Execute(null);
            vm.SetPlaybackSource(true);
            vm.UpdateAmazonAudio(11, true);
            capture.Emit(.7f);
            Drain();
            Require(Peak(vm) == .7f, "Current frame did not reach production targets");
            vm.UpdateAmazonAudio(11, false);
            Require(capture.State == ProcessAudioAnalyzerState.Running, "No grace");
            exercise(vm, capture);
        });
        Scenario("deliberate silence during grace", (vm, capture) =>
        {
            var view = new AmazonMusicView();
            view.AudibleStateChanged += (_, audible) => vm.UpdateAmazonAudio(11, audible, view.LastSilenceWasDeliberate);
            var publish = typeof(AmazonMusicView).GetMethod("PublishAudioState", instance)!;
            publish.Invoke(view, [true, true, false]);
            publish.Invoke(view, [true, false, false]);
            Require(capture.State == ProcessAudioAnalyzerState.Running, "Incidental silence stopped capture");
            publish.Invoke(view, [true, false, true]);
            Require(view.LastSilenceWasDeliberate && capture.State == ProcessAudioAnalyzerState.Idle && Peak(vm) == 0,
                "false to deliberate false left capture running");
        });
        Scenario("failure clears nonzero targets", (vm, capture) =>
        {
            capture.Fail();
            Drain();
            Require(Peak(vm) == 0, "Failed analyzer left stale bars");
        });
        Scenario("retired frames cannot cross same-PID restart", (vm, capture) =>
        {
            var retired = capture.FrameDelivery();
            retired(.9f);
            vm.UpdateAmazonAudio(11, false, true);
            vm.UpdateAmazonAudio(11, true);
            Drain();
            Require(Peak(vm) == 0, "Queued frame applied after restart");
            capture.Emit(.3f);
            retired(.8f);
            Drain();
            Require(Peak(vm) == .3f, "Late callback overwrote current frame");
        });
        Scenario("replacement isolates active producer", (vm, capture) =>
        {
            var retired = capture.FrameDelivery();
            vm.UpdateAmazonAudio(12, true);
            retired(.85f);
            Drain();
            Require(capture.TargetProcessId == 12 && Peak(vm) == 0, "Old producer leaked into replacement");
            capture.Emit(.4f);
            Drain();
            Require(Peak(vm) == .4f, "New producer suppressed");
        });
        Scenario("grace clears stale targets without stopping", (vm, capture) =>
        {
            Thread.Sleep(115);
            typeof(MainWindowViewModel).GetMethod("OnAmazonGraceTick", instance)!.Invoke(vm, [null, EventArgs.Empty]);
            Require(Peak(vm) == 0 && capture.State == ProcessAudioAnalyzerState.Running, "Stale grace targets");
        });
        Scenario("failure followed immediately by replacement", (vm, capture) =>
        {
            capture.Fail();
            vm.UpdateAmazonAudio(12, true);
            capture.Emit(.2f);
            Drain();
            Require(Peak(vm) == .2f, "Old failure cleared fresh targets");
        });
        foreach (var stop in new[] { "master", "opt-out", "local", "browser" })
            Scenario(stop + " during grace", (vm, capture) =>
            {
                switch (stop)
                {
                    case "master": vm.ToggleVisualizerCommand.Execute(null); break;
                    case "opt-out": vm.ToggleAmazonMusicVisualizationCommand.Execute(null); break;
                    case "local": vm.SetPlaybackSource(false); break;
                    case "browser": vm.UpdateAmazonAudio(null, false); break;
                }
                Drain();
                Require(capture.State == ProcessAudioAnalyzerState.Idle && Peak(vm) == 0, "Grace outlived owner");
            });
    }

    private sealed class CaptureProbe : IProcessAudioAnalyzer
    {
        public ProcessAudioAnalyzerState State { get; private set; }
        public int? TargetProcessId { get; private set; }
        public event EventHandler<VisualizerFrame>? FrameReady;
        public event EventHandler? StateChanged;
        private int count;
        public bool Start(int processId, VisualizerSettings settings)
        {
            if (State == ProcessAudioAnalyzerState.Running && TargetProcessId != processId) Emit(.95f);
            count = settings.BarCount;
            TargetProcessId = processId;
            State = ProcessAudioAnalyzerState.Running;
            StateChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        public Action<float> FrameDelivery()
        {
            var handler = FrameReady;
            return value => handler?.Invoke(this, new VisualizerFrame(DateTimeOffset.UtcNow, Enumerable.Repeat(value, count).ToArray()));
        }
        public void Emit(float value) => FrameDelivery()(value);
        public void Fail() { State = ProcessAudioAnalyzerState.Failed; StateChanged?.Invoke(this, EventArgs.Empty); }
        public void Stop() { TargetProcessId = null; State = ProcessAudioAnalyzerState.Idle; StateChanged?.Invoke(this, EventArgs.Empty); }
        public void Dispose() => Stop();
        public void UpdateSettings(VisualizerSettings settings) => count = settings.BarCount;
        public ProcessAudioDiagnostics TakeDiagnostics() => throw new NotSupportedException();
    }
}
