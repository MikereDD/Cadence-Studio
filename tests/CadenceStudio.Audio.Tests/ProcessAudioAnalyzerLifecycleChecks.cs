using CadenceStudio.Core.Models;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Infrastructure.Services;
using NAudio.Wave;

internal static class ProcessAudioAnalyzerLifecycleChecks
{
    public static void Run(Action<string, Action> check)
    {
        check("AV1 lifecycle: release permits callback worker to finish without lock join stall", () =>
        {
            var source = new ControlledSource();
            using var analyzer = Create(_ => source);
            analyzer.Start(1, new());
            // Dispose joins a worker which must enter the real analyzer callback. No sleeps:
            // the captured event invocation is released only after disposal has begun.
            var callback = source.CaptureSamples();
            using var release = new ManualResetEventSlim();
            var worker = Task.Run(() => { release.Wait(); callback(new float[32], 32); });
            source.OnDispose = () => { release.Set(); source.JoinSucceeded = worker.Wait(TimeSpan.FromSeconds(3)); };
            analyzer.Stop();
            if (!worker.Wait(TimeSpan.FromSeconds(5))) throw new Exception("callback did not drain");
            if (!source.JoinSucceeded) throw new Exception("Dispose joined callback while analyzer lock was held");
            if (analyzer.State != ProcessAudioAnalyzerState.Idle) throw new Exception("not idle");
        });
        check("AV1 lifecycle: already captured samples cannot enter replacement pipeline", () =>
        {
            var sources = new List<ControlledSource>();
            using var analyzer = Create(_ => { var s = new ControlledSource(); sources.Add(s); return s; });
            analyzer.Start(1, new());
            var old = sources[0].CaptureSamples();
            analyzer.Start(2, new());
            analyzer.TakeDiagnostics();
            old(new float[4096], 4096);
            if (analyzer.TakeDiagnostics().Samples != 0) throw new Exception("retired samples entered replacement");
            sources[1].CaptureSamples()(new float[4096], 4096);
            if (analyzer.TakeDiagnostics().Samples != 4096) throw new Exception("current samples were rejected");
        });
        check("AV1 lifecycle: queued retired fault cannot stop replacement; current fault still works", () =>
        {
            var sources = new List<ControlledSource>();
            using var analyzer = Create(_ => { var s = new ControlledSource(); sources.Add(s); return s; });
            analyzer.Start(1, new());
            var queued = sources[0].CaptureFault();
            analyzer.Stop();
            analyzer.Start(1, new()); // same PID, distinct ownership
            queued(new InvalidOperationException("retired"));
            if (analyzer.State != ProcessAudioAnalyzerState.Running || sources[1].Disposed)
                throw new Exception("retired fault stopped replacement");
            sources[1].CaptureFault()(new InvalidOperationException("current"));
            if (analyzer.State != ProcessAudioAnalyzerState.Failed || !sources[1].Disposed)
                throw new Exception("current fault was ignored");
        });
    }

    private static ProcessAudioAnalyzer Create(Func<int, IProcessAudioSource> factory) =>
        new(new TestLogger(), factory, () => true, _ => 1f, Timeout.InfiniteTimeSpan);

    private sealed class ControlledSource : IProcessAudioSource
    {
        public WaveFormat Format { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
        public event Action<float[], int>? SamplesAvailable;
        public event Action<Exception>? Faulted;
        public Action? OnDispose;
        public bool JoinSucceeded;
        public bool Disposed;
        public Action<float[], int> CaptureSamples() => SamplesAvailable ?? throw new Exception("no sample callback");
        public Action<Exception> CaptureFault() => Faulted ?? throw new Exception("no fault callback");
        public void Start() { }
        public void Dispose() { Disposed = true; OnDispose?.Invoke(); }
    }
}
