using System.Diagnostics;
using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using NAudio.Wave;

namespace CadenceStudio.Infrastructure.Services;

/// <summary>
/// Pass-through sample provider that feeds <see cref="SpectrumAnalyzer"/> and raises a frame for every
/// analysis hop in the audio it passes (about 47 per second at 48 kHz), however the audio is chunked.
/// Used for local playback and, through <see cref="ProcessAudioAnalyzer"/>, for Amazon Music loopback.
/// <para>
/// With a presentation clock (local playback), each frame carries the time its last sample reaches the output
/// device: audio is read here before it enters the output buffer (about 130 ms ahead), so frames shown on
/// arrival would lead the sound. Without a clock (captured audio, already played) frames are immediate.
/// </para>
/// </summary>
internal sealed class SpectrumSampleProvider : ISampleProvider
{
    /// <summary>Upper bound on the presentation delay; beyond it the clock is not trusted.</summary>
    private const double MaximumPresentationDelaySeconds = 0.35;

    private readonly object _sync = new();
    private readonly ISampleProvider _source;
    private readonly SpectrumAnalyzer _analyzer;
    private readonly List<float[]> _pending = [];
    private readonly int _channels;

    private VisualizerSettings _settings;
    private Func<double>? _playedSeconds;
    private long _framesRead;
    private long _anchorFrames;

    public SpectrumSampleProvider(ISampleProvider source, VisualizerSettings settings)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = source.WaveFormat;
        _channels = Math.Max(1, WaveFormat.Channels);
        _settings = settings?.Clone() ?? throw new ArgumentNullException(nameof(settings));
        _settings.Normalize();
        _analyzer = new SpectrumAnalyzer(WaveFormat.SampleRate, _channels, _settings);
    }

    public WaveFormat WaveFormat { get; }

    public event EventHandler<VisualizerFrame>? FrameReady;

    public void UpdateSettings(VisualizerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_sync)
        {
            _settings = settings.Clone();
            _settings.Normalize();
            _analyzer.ApplySettings(_settings);
        }
    }

    /// <summary>
    /// Sets the output device clock: seconds of audio the device has played since it last started from
    /// stopped. Call <see cref="AnchorPresentationClock"/> whenever the device starts from stopped.
    /// </summary>
    public void SetPresentationClock(Func<double>? playedSeconds)
    {
        lock (_sync)
        {
            _playedSeconds = playedSeconds;
            _anchorFrames = _framesRead;
        }
    }

    /// <summary>The device clock restarts at zero: audio read from now on starts at device position zero.</summary>
    public void AnchorPresentationClock()
    {
        lock (_sync)
        {
            _anchorFrames = _framesRead;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead <= 0)
        {
            return samplesRead;
        }

        float[][] frames;
        long firstEnd;
        long anchor;
        Func<double>? clock;
        lock (_sync)
        {
            var before = _framesRead;
            _framesRead += samplesRead / _channels;
            _analyzer.Push(buffer.AsSpan(offset, samplesRead), _pending, _settings.Enabled);
            frames = [.. _pending];
            _pending.Clear();
            // Frames complete at every HopFrames boundary of the stream (the analyser counts from zero).
            firstEnd = (before / SpectrumAnalyzer.HopFrames + 1) * SpectrumAnalyzer.HopFrames;
            anchor = _anchorFrames;
            clock = _playedSeconds;
        }

        if (frames.Length == 0)
        {
            return samplesRead;
        }

        var now = Stopwatch.GetTimestamp();
        var played = 0d;
        var clockValid = false;
        if (clock is not null)
        {
            try
            {
                played = clock();
                clockValid = double.IsFinite(played) && played >= 0;
            }
            catch (Exception)
            {
                clockValid = false;
            }
        }

        for (var index = 0; index < frames.Length; index++)
        {
            long presentAt = 0;
            if (clockValid)
            {
                var endSeconds = (firstEnd + ((long)index * SpectrumAnalyzer.HopFrames) - anchor) / (double)WaveFormat.SampleRate;
                var delay = endSeconds - played;
                if (delay > 0 && delay <= MaximumPresentationDelaySeconds)
                {
                    presentAt = now + (long)(delay * Stopwatch.Frequency);
                }
            }

            FrameReady?.Invoke(this, new VisualizerFrame(DateTimeOffset.UtcNow, frames[index]) { PresentAtTimestamp = presentAt });
        }

        return samplesRead;
    }
}
