using CadenceStudio.Core.Models;
using NAudio.Dsp;
using NAudio.Wave;

namespace CadenceStudio.Infrastructure.Services;

internal sealed class EqualizerSampleProvider : ISampleProvider
{
    private const float FilterQ = 1.4f;

    private readonly object _sync = new();
    private readonly ISampleProvider _source;
    private BiQuadFilter[][] _filters = [];
    private EqualizerSettings _settings = new();
    private float _preampMultiplier = 1f;
    private int _channelPosition;

    public EqualizerSampleProvider(ISampleProvider source, EqualizerSettings settings)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        WaveFormat = source.WaveFormat;
        UpdateSettings(settings);
    }

    public WaveFormat WaveFormat { get; }

    public void UpdateSettings(EqualizerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        lock (_sync)
        {
            var next = settings.Clone();
            var rebuild = _filters.Length == 0 ||
                next.Enabled != _settings.Enabled ||
                !next.BandGainsDb.SequenceEqual(_settings.BandGainsDb);
            _settings = next;
            _preampMultiplier = DbToMultiplier(_settings.EffectivePreampDbAt(WaveFormat.SampleRate));
            // Preamp/headroom changes must not reset the filters' audio history.
            if (rebuild)
            {
                RebuildFilters();
            }
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        var samplesRead = _source.Read(buffer, offset, count);
        if (samplesRead == 0)
        {
            return 0;
        }

        lock (_sync)
        {
            if (!_settings.Enabled)
            {
                _channelPosition = (_channelPosition + samplesRead) % Math.Max(1, WaveFormat.Channels);
                return samplesRead;
            }

            var channels = Math.Max(1, WaveFormat.Channels);
            for (var sampleIndex = 0; sampleIndex < samplesRead; sampleIndex++)
            {
                var bufferIndex = offset + sampleIndex;
                var channel = _channelPosition;
                _channelPosition = (_channelPosition + 1) % channels;
                var sample = buffer[bufferIndex];

                foreach (var filter in _filters[channel])
                {
                    sample = filter.Transform(sample);
                }

                sample *= _preampMultiplier;

                // Final safety guard. Auto headroom sizes the preamp from the combined
                // curve, so this clamp only acts on over-full-scale sources or when the
                // user disables auto headroom.
                buffer[bufferIndex] = Math.Clamp(sample, -1f, 1f);
            }
        }

        return samplesRead;
    }

    private void RebuildFilters()
    {
        var channels = Math.Max(1, WaveFormat.Channels);
        _filters = new BiQuadFilter[channels][];

        for (var channel = 0; channel < channels; channel++)
        {
            _filters[channel] = new BiQuadFilter[EqualizerSettings.BandCount];
            for (var band = 0; band < EqualizerSettings.BandCount; band++)
            {
                var safeFrequency = Math.Min(
                    (float)EqualizerSettings.FrequenciesHz[band],
                    WaveFormat.SampleRate * 0.45f);

                _filters[channel][band] = BiQuadFilter.PeakingEQ(
                    WaveFormat.SampleRate,
                    safeFrequency,
                    FilterQ,
                    (float)_settings.BandGainsDb[band]);
            }
        }
    }

    private static float DbToMultiplier(double db) => (float)Math.Pow(10, db / 20d);
}
