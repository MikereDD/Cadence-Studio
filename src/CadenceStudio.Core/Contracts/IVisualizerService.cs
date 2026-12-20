using CadenceStudio.Core.Enums;

namespace CadenceStudio.Core.Contracts;

public interface IVisualizerService
{
    bool IsConnected { get; }
    VisualizerPalette Palette { get; set; }
    event EventHandler<VisualizerFrame>? FrameReady;
}

public sealed record VisualizerFrame(DateTimeOffset Timestamp, IReadOnlyList<float> Bands)
{
    /// <summary>
    /// <see cref="System.Diagnostics.Stopwatch"/> timestamp at which the audio this frame describes reaches the
    /// output device, or 0 when it already has (captured audio). Local playback analyses audio before it enters
    /// the output buffer, so its frames are presented at this time to match what is heard.
    /// </summary>
    public long PresentAtTimestamp { get; init; }
}
