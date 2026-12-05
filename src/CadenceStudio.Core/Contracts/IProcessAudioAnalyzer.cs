using CadenceStudio.Core.Models;

namespace CadenceStudio.Core.Contracts;

public enum ProcessAudioAnalyzerState
{
    Idle,
    Running,
    Unsupported,
    Failed
}

/// <summary>
/// Numeric health of the process-audio pipeline since the previous snapshot. Contains levels and
/// counters only; no audio is retained.
/// </summary>
public sealed record ProcessAudioDiagnostics(
    long Packets,
    long SilentPackets,
    long Samples,
    double RawPeak,
    double RawRms,
    float? SessionVolume,
    float Gain,
    double ScaledPeak,
    double ScaledRms,
    long FramesPublished,
    double MaxBand,
    double MeanBand);

public interface IProcessAudioAnalyzer : IDisposable
{
    ProcessAudioAnalyzerState State { get; }
    int? TargetProcessId { get; }
    event EventHandler<VisualizerFrame>? FrameReady;
    event EventHandler? StateChanged;
    bool Start(int processId, VisualizerSettings settings);
    void UpdateSettings(VisualizerSettings settings);
    void Stop();
    ProcessAudioDiagnostics TakeDiagnostics();
}
