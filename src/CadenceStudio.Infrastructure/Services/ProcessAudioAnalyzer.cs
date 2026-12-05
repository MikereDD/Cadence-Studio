using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using NAudio.Wave;

namespace CadenceStudio.Infrastructure.Services;

/// <summary>Live audio rendered by one process tree. Samples are interleaved IEEE float.</summary>
public interface IProcessAudioSource : IDisposable
{
    WaveFormat Format { get; }
    event Action<float[], int>? SamplesAvailable;
    event Action<Exception>? Faulted;
    void Start();
}

/// <summary>Optional packet-level counters a capture source can report.</summary>
public interface IProcessAudioPacketCounters
{
    (long Packets, long SilentPackets) TakePacketCounts();
}

/// <summary>
/// Analyses the audio another process renders (Amazon Music's WebView2 browser) and publishes
/// the same <see cref="VisualizerFrame"/>s as local playback, using the existing spectrum
/// analyser. Audio is processed in memory as it arrives and is never stored or recorded.
/// </summary>
public sealed class ProcessAudioAnalyzer : IProcessAudioAnalyzer
{
    /// <summary>Lowest session volume that is compensated; caps the boost at +20 dB.</summary>
    public const float MinimumCompensatedVolume = 0.1f;

    private readonly object _sync = new();
    private readonly IAppLogger _logger;
    private readonly Func<int, IProcessAudioSource> _sourceFactory;
    private readonly Func<bool> _isSupported;
    private readonly Func<int, float?> _sessionVolume;
    private readonly TimeSpan _volumePollInterval;
    private VisualizerSettings _settings = new();
    private IProcessAudioSource? _source;
    private long _generation;
    private Action<float[], int>? _samplesHandler;
    private Action<Exception>? _faultHandler;
    private SpectrumSampleProvider? _spectrum;
    private BlockSampleProvider? _block;
    private Timer? _volumeTimer;
    private float[] _scaled = [];
    private readonly float[] _drain = new float[4096];
    private volatile float _gain = 1f;
    private int? _processId;
    private ProcessAudioAnalyzerState _state;
    private bool _unsupportedLogged;
    private bool _disposed;
    private float? _lastSessionVolume;
    private long _diagSamples;
    private double _diagRawPeak;
    private double _diagRawSumSquares;
    private double _diagScaledPeak;
    private double _diagScaledSumSquares;
    private long _diagFrames;
    private double _diagMaxBand;
    private double _diagBandSum;

    public ProcessAudioAnalyzer(
        IAppLogger logger,
        Func<int, IProcessAudioSource>? sourceFactory = null,
        Func<bool>? isSupported = null,
        Func<int, float?>? sessionVolume = null,
        TimeSpan? volumePollInterval = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sourceFactory = sourceFactory ?? (processId => new WasapiProcessLoopbackSource(processId));
        _isSupported = isSupported ?? WasapiProcessLoopbackSource.IsSupported;
        _sessionVolume = sessionVolume ?? ProcessAudioSessionVolume.Read;
        _volumePollInterval = volumePollInterval ?? TimeSpan.FromSeconds(1);
    }

    public ProcessAudioAnalyzerState State { get { lock (_sync) return _state; } }

    public int? TargetProcessId { get { lock (_sync) return _processId; } }

    public event EventHandler<VisualizerFrame>? FrameReady;

    public event EventHandler? StateChanged;

    /// <summary>
    /// Gain that undoes the Windows session volume applied before process loopback, so the
    /// spectrum reflects the music rather than the volume setting. Capped at +20 dB so a
    /// nearly silent session is not amplified into noise.
    /// </summary>
    public static float CompensationGain(float? sessionVolume)
    {
        if (sessionVolume is not { } volume || !float.IsFinite(volume))
        {
            return 1f;
        }

        return 1f / Math.Clamp(volume, MinimumCompensatedVolume, 1f);
    }

    public bool Start(int processId, VisualizerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        bool started;
        var retired = new List<IProcessAudioSource>();
        try
        {
            lock (_sync)
            {
                if (_disposed || processId <= 0)
                {
                    return false;
                }

                _settings = settings.Clone();
                _settings.Normalize();
                if (_state == ProcessAudioAnalyzerState.Running && _processId == processId)
                {
                    _spectrum?.UpdateSettings(_settings);
                    return true;
                }

                StopCore(retired);
                if (!_isSupported())
                {
                    if (!_unsupportedLogged)
                    {
                        _unsupportedLogged = true;
                        _logger.Info("Amazon Music visualizer unavailable: process audio capture needs Windows 10 build 20348 or later.");
                    }

                    _state = ProcessAudioAnalyzerState.Unsupported;
                    started = false;
                }
                else
                {
                    started = TryStartCore(processId, retired);
                }
            }
        }
        finally
        {
            ReleaseSources(retired);
        }
        RaiseStateChanged();
        return started;
    }

    public void UpdateSettings(VisualizerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_sync)
        {
            _settings = settings.Clone();
            _settings.Normalize();
            _spectrum?.UpdateSettings(_settings);
        }
    }

    public void Stop()
    {
        bool changed;
        var retired = new List<IProcessAudioSource>();
        lock (_sync)
        {
            var wasRunning = _state == ProcessAudioAnalyzerState.Running;
            changed = _state != ProcessAudioAnalyzerState.Idle;
            StopCore(retired);
            _state = ProcessAudioAnalyzerState.Idle;
            if (wasRunning)
            {
                _logger.Info("Amazon Music audio analysis stopped.");
            }
        }

        ReleaseSources(retired);
        if (changed)
        {
            RaiseStateChanged();
        }
    }

    public void Dispose()
    {
        Stop();
        lock (_sync)
        {
            _disposed = true;
        }
    }

    private bool TryStartCore(int processId, List<IProcessAudioSource> retired)
    {
        IProcessAudioSource? source = null;
        try
        {
            source = _sourceFactory(processId);
            var block = new BlockSampleProvider(source.Format);
            var spectrum = new SpectrumSampleProvider(block, _settings);
            spectrum.FrameReady += OnSpectrumFrame;
            var generation = _generation;
            _samplesHandler = (samples, count) => OnSamplesAvailable(generation, samples, count);
            _faultHandler = exception => OnSourceFaulted(generation, exception);
            source.SamplesAvailable += _samplesHandler;
            source.Faulted += _faultHandler;
            _source = source;
            _block = block;
            _spectrum = spectrum;
            _processId = processId;
            _lastSessionVolume = ReadVolume(processId);
            _gain = CompensationGain(_lastSessionVolume);
            source.Start();
            _volumeTimer = new Timer(_ => PollVolume(processId, generation), null, _volumePollInterval, _volumePollInterval);
            _state = ProcessAudioAnalyzerState.Running;
            _logger.Info($"Amazon Music audio analysis started (process loopback, browser process {processId}).");
            return true;
        }
        catch (Exception exception)
        {
            StopCore(retired);
            if (source is not null && !retired.Contains(source)) retired.Add(source);
            _state = ProcessAudioAnalyzerState.Failed;
            _logger.Warning($"Amazon Music visualizer capture unavailable: {exception.GetType().Name}: {exception.Message}");
            return false;
        }
    }

    private void StopCore(List<IProcessAudioSource> retired)
    {
        // Invalidate callbacks before detaching; already captured delegates can still run.
        _generation++;
        _volumeTimer?.Dispose();
        _volumeTimer = null;
        if (_source is { } source)
        {
            source.SamplesAvailable -= _samplesHandler;
            source.Faulted -= _faultHandler;
            retired.Add(source);
        }

        if (_spectrum is { } spectrum)
        {
            spectrum.FrameReady -= OnSpectrumFrame;
        }

        _samplesHandler = null;
        _faultHandler = null;
        _source = null;
        _spectrum = null;
        _block = null;
        _processId = null;
        _gain = 1f;
    }

    // Source disposal may join its callback worker, so it must run outside _sync.
    private void ReleaseSources(List<IProcessAudioSource> retired)
    {
        foreach (var source in retired)
        {
            try { source.Dispose(); }
            catch (Exception exception)
            {
                _logger.Warning($"Amazon Music capture release failed: {exception.GetType().Name}");
            }
        }
    }

    private void OnSamplesAvailable(long generation, float[] samples, int count)
    {
        lock (_sync)
        {
            if (generation != _generation || _spectrum is not { } spectrum || _block is not { } block || count <= 0)
            {
                return;
            }

            if (_scaled.Length < count)
            {
                _scaled = new float[count];
            }

            var gain = _gain;
            for (var index = 0; index < count; index++)
            {
                var raw = samples[index];
                var scaled = raw * gain;
                _scaled[index] = scaled;
                var rawAbs = Math.Abs(raw);
                if (rawAbs > _diagRawPeak) _diagRawPeak = rawAbs;
                _diagRawSumSquares += (double)raw * raw;
                var scaledAbs = Math.Abs(scaled);
                if (scaledAbs > _diagScaledPeak) _diagScaledPeak = scaledAbs;
                _diagScaledSumSquares += (double)scaled * scaled;
            }

            _diagSamples += count;

            block.Set(_scaled, count);
            while (spectrum.Read(_drain, 0, _drain.Length) > 0)
            {
            }
        }
    }

    private void OnSpectrumFrame(object? sender, VisualizerFrame frame)
    {
        // Raised inside OnSamplesAvailable, which already holds _sync.
        _diagFrames++;
        if (frame.Bands.Count > 0)
        {
            var max = frame.Bands.Max();
            if (max > _diagMaxBand) _diagMaxBand = max;
            _diagBandSum += max;
        }

        FrameReady?.Invoke(this, frame);
    }

    /// <summary>Returns pipeline counters and levels since the previous call, then resets them.</summary>
    public ProcessAudioDiagnostics TakeDiagnostics()
    {
        lock (_sync)
        {
            var (packets, silent) = _source is IProcessAudioPacketCounters counters ? counters.TakePacketCounts() : (-1L, -1L);
            var samples = _diagSamples;
            var result = new ProcessAudioDiagnostics(
                packets,
                silent,
                samples,
                _diagRawPeak,
                samples > 0 ? Math.Sqrt(_diagRawSumSquares / samples) : 0,
                _lastSessionVolume,
                _gain,
                _diagScaledPeak,
                samples > 0 ? Math.Sqrt(_diagScaledSumSquares / samples) : 0,
                _diagFrames,
                _diagMaxBand,
                _diagFrames > 0 ? _diagBandSum / _diagFrames : 0);
            _diagSamples = 0;
            _diagRawPeak = _diagRawSumSquares = _diagScaledPeak = _diagScaledSumSquares = 0;
            _diagFrames = 0;
            _diagMaxBand = _diagBandSum = 0;
            return result;
        }
    }

    private void OnSourceFaulted(long generation, Exception exception)
    {
        var retired = new List<IProcessAudioSource>();
        lock (_sync)
        {
            if (generation != _generation || _state != ProcessAudioAnalyzerState.Running)
            {
                return;
            }

            StopCore(retired);
            _state = ProcessAudioAnalyzerState.Failed;
            _logger.Warning($"Amazon Music audio analysis stopped after a capture fault: {exception.GetType().Name}");
        }

        ReleaseSources(retired);
        RaiseStateChanged();
    }

    private void PollVolume(int processId, long generation)
    {
        var volume = ReadVolume(processId);
        lock (_sync)
        {
            if (generation == _generation && _processId == processId)
            {
                _lastSessionVolume = volume;
                _gain = CompensationGain(volume);
            }
        }
    }

    private float? ReadVolume(int processId)
    {
        try
        {
            return _sessionVolume(processId);
        }
        catch
        {
            return null;
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>Exposes one captured block to the spectrum analyser, then reports end of data.</summary>
    private sealed class BlockSampleProvider(WaveFormat format) : ISampleProvider
    {
        private float[] _data = [];
        private int _offset;
        private int _count;

        public WaveFormat WaveFormat { get; } = format;

        public void Set(float[] data, int count)
        {
            _data = data;
            _offset = 0;
            _count = count;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var available = Math.Min(count, _count - _offset);
            if (available <= 0)
            {
                return 0;
            }

            Array.Copy(_data, _offset, buffer, offset, available);
            _offset += available;
            return available;
        }
    }
}
