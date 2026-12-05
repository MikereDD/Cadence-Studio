using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using CadenceStudio.Core.Contracts;

namespace CadenceStudio.App.ViewModels;

/// <summary>
/// Opt-in Amazon visualizer telemetry (CADENCE_AUDIO_DIAGNOSTICS=1): pipeline levels and counters,
/// frame-to-UI and UI-to-composition latency, render rate and process resources, logged every
/// five seconds. Numbers only; no audio is retained. Disabled by default.
/// </summary>
public sealed partial class MainWindowViewModel
{
    private const string AudioDiagnosticsVariable = "CADENCE_AUDIO_DIAGNOSTICS";
    private DispatcherTimer? _audioDiagnosticsTimer;
    private readonly List<double> _diagDispatchMs = [];
    private readonly List<double> _diagCompositionMs = [];
    private long _diagPendingApplyTicks;
    private long _diagRenderTicks;
    private long _diagFramesApplied;
    private long _diagLocalFramesApplied;
    private long _diagPacedFrames;
    private TimeSpan _diagLastCpu;
    private long _diagLastWallTicks;

    private void InitializeAmazonVisualizerDiagnostics()
    {
        if (Environment.GetEnvironmentVariable(AudioDiagnosticsVariable) != "1")
        {
            return;
        }

        CompositionTarget.Rendering += OnDiagnosticsRendering;
        using (var process = Process.GetCurrentProcess())
        {
            _diagLastCpu = process.TotalProcessorTime;
        }

        _diagLastWallTicks = Stopwatch.GetTimestamp();
        _audioDiagnosticsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _audioDiagnosticsTimer.Tick += (_, _) => LogAmazonVisualizerDiagnostics();
        _audioDiagnosticsTimer.Start();
        _logger.Info("Amazon visualizer diagnostics enabled (numeric telemetry only).");
    }

    private void RecordAmazonFrameApplied(VisualizerFrame frame)
    {
        if (_audioDiagnosticsTimer is null)
        {
            return;
        }

        _diagFramesApplied++;
        _diagDispatchMs.Add((DateTimeOffset.UtcNow - frame.Timestamp).TotalMilliseconds);
        _diagPendingApplyTicks = Stopwatch.GetTimestamp();
    }

    private void RecordVisualizerFramePaced()
    {
        if (_audioDiagnosticsTimer is not null)
        {
            _diagPacedFrames++;
        }
    }

    private void RecordLocalFrameApplied()
    {
        if (_audioDiagnosticsTimer is not null)
        {
            _diagLocalFramesApplied++;
        }
    }

    private void OnDiagnosticsRendering(object? sender, EventArgs e)
    {
        _diagRenderTicks++;
        if (_diagPendingApplyTicks != 0)
        {
            _diagCompositionMs.Add((Stopwatch.GetTimestamp() - _diagPendingApplyTicks) * 1000.0 / Stopwatch.Frequency);
            _diagPendingApplyTicks = 0;
        }
    }

    private void LogAmazonVisualizerDiagnostics()
    {
        var now = Stopwatch.GetTimestamp();
        var seconds = Math.Max(0.001, (now - _diagLastWallTicks) / (double)Stopwatch.Frequency);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var cpuPercent = (cpu - _diagLastCpu).TotalMilliseconds / (seconds * 1000.0) * 100.0 / Environment.ProcessorCount;
        _diagLastCpu = cpu;
        _diagLastWallTicks = now;

        var pipeline = _amazonAudioAnalyzer?.TakeDiagnostics();
        var pipelineText = pipeline is null
            ? "pipeline=none"
            : FormattableString.Invariant(
                $"state={_amazonAudioAnalyzer!.State} packets={pipeline.Packets} silentPackets={pipeline.SilentPackets} samples={pipeline.Samples} rawPeak={Db(pipeline.RawPeak):F1}dBFS rawRms={Db(pipeline.RawRms):F1}dBFS sessionVolume={(pipeline.SessionVolume is { } v ? v.ToString("F2", System.Globalization.CultureInfo.InvariantCulture) : "n/a")} gain={pipeline.Gain:F2} scaledPeak={Db(pipeline.ScaledPeak):F1}dBFS scaledRms={Db(pipeline.ScaledRms):F1}dBFS spectrumFrames={pipeline.FramesPublished} maxBand={pipeline.MaxBand:F3} meanFrameMax={pipeline.MeanBand:F3}");

        _logger.Info(FormattableString.Invariant(
            $"AmazonVisualizerDiag {pipelineText} uiFrames={_diagFramesApplied} uiFps={_diagFramesApplied / seconds:F1} localUiFrames={_diagLocalFramesApplied} pacedFps={_diagPacedFrames / seconds:F1} fpsLimit={Experience.FrameRateLimit} renderTicksPerSec={_diagRenderTicks / seconds:F1} frameToUiMs[{Stats(_diagDispatchMs)}] uiToCompositionMs[{Stats(_diagCompositionMs)}] cpu={cpuPercent:F2}%ofMachine privateMB={process.PrivateMemorySize64 / 1048576.0:F1} managedMB={GC.GetTotalMemory(false) / 1048576.0:F1} handles={process.HandleCount} threads={process.Threads.Count}"));

        _diagFramesApplied = 0;
        _diagLocalFramesApplied = 0;
        _diagPacedFrames = 0;
        _diagRenderTicks = 0;
        _diagDispatchMs.Clear();
        _diagCompositionMs.Clear();
    }

    private static double Db(double value) => 20 * Math.Log10(Math.Max(value, 1e-12));

    private static string Stats(List<double> values)
    {
        if (values.Count == 0)
        {
            return "n=0";
        }

        var sorted = values.OrderBy(v => v).ToArray();
        double At(double q) => sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Length) - 1, 0, sorted.Length - 1)];
        return FormattableString.Invariant($"n={sorted.Length} median={At(0.5):F1} p95={At(0.95):F1} max={sorted[^1]:F1}");
    }

    private void DisposeAmazonVisualizerDiagnostics()
    {
        if (_audioDiagnosticsTimer is null)
        {
            return;
        }

        _audioDiagnosticsTimer.Stop();
        _audioDiagnosticsTimer = null;
        CompositionTarget.Rendering -= OnDiagnosticsRendering;
    }
}
