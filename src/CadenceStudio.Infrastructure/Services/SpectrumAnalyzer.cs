using CadenceStudio.Core.Models;

namespace CadenceStudio.Infrastructure.Services;

/// <summary>
/// Sample-clocked, multi-resolution spectrum analysis shared by local playback and Amazon Music
/// process loopback (V1.8, B-11B). Every frame represents measured audio only:
/// <list type="bullet">
/// <item>Each bar is measured at a resolution that can separate it from its neighbours: the input is
/// decimated by 2 per tier with an anti-alias filter and every tier uses the same 1024-point Kaiser
/// window, so low bars get long windows (fine frequency resolution) while mid and treble bars keep
/// short ones (fast response).</item>
/// <item>A bar's level is the energy of the bins inside its frequency range, so a tone lights the bar
/// that contains it and pink noise is flat; there is no cross-band blending.</item>
/// <item>Levels are shown against a slowly adapting reference (instant rise, held, then released), not
/// a per-frame percentile, so one band's level does not move another band's bar.</item>
/// <item>Frames are produced every <see cref="HopFrames"/> input frames, independent of the wall
/// clock and of how the audio is chunked: identical audio always yields identical frames.</item>
/// </list>
/// Silence (no energy) yields exactly zero. Not thread-safe; callers serialize access.
/// </summary>
internal sealed class SpectrumAnalyzer
{
    public const int HopFrames = 1024;
    internal const int WindowLength = 1024;
    internal static int MaxTier = 4; // decimation up to 16x
    private const double MinimumFrequencyHz = 30;
    private const double MaximumFrequencyHz = 18_000;
    // Kaiser window alpha 2.5 (beta = pi * alpha): sidelobes below -57 dB, main lobe half-width sqrt(1 + alpha^2) bins.
    internal static double KaiserAlpha = 2.5;
    // A bar is analysed at the shortest window whose main-lobe half-width is at most this fraction of its lower edge.
    internal static double ResolutionFraction = 0.15;
    // Usable passband of a decimated tier, as a fraction of its sample rate (anti-alias filter passes 0.36).
    private const double TierPassband = 0.36;
    private const int DecimatorTaps = 31;
    private const double SilenceDb = -120;
    // Low bars measured at a longer tier than this one take their onsets and releases from it: each bar's long-window
    // energy is scaled by what this tier measures versus what it would measure if the long spectrum were current
    // (V1.8 sweep: 16x shape with 2x timing passed every offline criterion; kick peak 53 ms instead of 220 ms).
    internal static int FusionShortTier = 1;
    private const double MaximumFusionGain = 1e4;
    internal static double ReferenceHoldSeconds = 2.0;
    internal static double ReferenceReleaseDbPerSecond = 6.0;
    private const double HeadroomDb = 12;
    private const double DisplayRangeDb = 58;
    private const double MaximumFloorDb = -96;
    private const double MinimumCeilingDb = -38;
    // Nearly linear in dB for weak detail; smooth shoulder for strong attacks.
    private static double DisplayLevel(double normalized)
    {
        var x = Math.Clamp(normalized, 0d, 1d);
        return x + 0.6 * x * x * (1 - x);
    }

    private double[] _previous = [];

    private static readonly double[] DecimatorKernel = BuildDecimatorKernel();

    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly Tier[] _tiers;
    private readonly double[] _window;
    private readonly double _powerScale;
    private readonly Fft _fft = new(WindowLength);
    private readonly double[] _re = new double[WindowLength];
    private readonly double[] _im = new double[WindowLength];
    private readonly double[][] _tierPower;
    private readonly bool[] _tierUsed;

    private VisualizerSettings _settings;
    private Bar[] _bars = [];
    private (int Bar, double Weight)[]?[] _fusionKernel = [];
    private int _hopPosition;
    private long _frameIndex;
    private bool _referenceSet;
    private double _referenceDb;
    private double _referenceHeldUntil;

    public SpectrumAnalyzer(int sampleRate, int channels, VisualizerSettings settings)
    {
        _sampleRate = Math.Max(1, sampleRate);
        _channels = Math.Max(1, channels);
        _tiers = Enumerable.Range(0, MaxTier + 1).Select(_ => new Tier(_channels)).ToArray();
        _tierPower = Enumerable.Range(0, MaxTier + 1).Select(_ => new double[WindowLength / 2]).ToArray();
        _tierUsed = new bool[MaxTier + 1];
        _window = BuildKaiser(WindowLength, Math.PI * KaiserAlpha);
        var sumSquares = _window.Sum(w => w * w);
        // Sum over bins of |X|^2 for a sine of amplitude A is A^2 * N * sum(w^2) / 4 per side, so this scale
        // turns a band's bin energy into the sine's mean power (A^2 / 2).
        _powerScale = 2d / (WindowLength * sumSquares);
        _settings = settings;
        ApplySettings(settings);
    }

    public double FrameSeconds => HopFrames / (double)_sampleRate;

    public void ApplySettings(VisualizerSettings settings)
    {
        _settings = settings;
        _bars = BuildBars(settings.BarCount);
        _previous = new double[_bars.Length];
        Array.Clear(_tierUsed);
        foreach (var bar in _bars)
        {
            _tierUsed[bar.Tier] = true;
            if (bar.ShortLast >= bar.ShortFirst) _tierUsed[FusionShortTier] = true;
        }

        _fusionKernel = BuildFusionKernel(settings.BarCount);
    }

    /// <summary>Pushes interleaved samples; returns a frame for each completed hop, in order.</summary>
    public void Push(ReadOnlySpan<float> interleaved, List<float[]> frames, bool analyze)
    {
        var channel = 0;
        foreach (var sample in interleaved)
        {
            PushTier(0, channel, sample);
            if (++channel < _channels) continue;
            channel = 0;
            if (++_hopPosition < HopFrames) continue;
            _hopPosition = 0;
            _frameIndex++;
            if (analyze) frames.Add(BuildFrame());
        }
    }

    private void PushTier(int tier, int channel, double sample)
    {
        var state = _tiers[tier];
        state.Write(channel, sample);
        if (tier == MaxTier) return;
        var line = state.Decimator[channel];
        line.Push(sample);
        if (line.Phase) PushTier(tier + 1, channel, line.Output(DecimatorKernel));
    }

    private float[] BuildFrame()
    {
        for (var tier = 0; tier <= MaxTier; tier++)
            if (_tierUsed[tier]) Analyze(tier);

        var count = _bars.Length;
        var energies = new double[count];
        var shortEnergies = new double[count];
        for (var index = 0; index < count; index++)
        {
            var bar = _bars[index];
            energies[index] = BinEnergy(_tierPower[bar.Tier], bar.FirstBin, bar.LastBin) * bar.Scale;
            if (bar.ShortLast >= bar.ShortFirst)
                shortEnergies[index] = BinEnergy(_tierPower[FusionShortTier], bar.ShortFirst, bar.ShortLast) * bar.ShortScale;
        }

        var levels = new double[count];
        var loudest = double.NegativeInfinity;
        for (var index = 0; index < count; index++)
        {
            var energy = energies[index];
            if (_fusionKernel[index] is { } kernel)
            {
                // What the short window would measure here if the long window's spectrum were current. The ratio of
                // what it does measure to that is the change since the long window's average: steady sound gives 1,
                // so steady spectra keep the long window's resolution; onsets and releases scale the bar at once.
                var expected = 0d;
                var strongest = 0d;
                var own = 0d;
                foreach (var (j, weight) in kernel)
                {
                    var contribution = weight * energies[j];
                    expected += contribution;
                    strongest = Math.Max(strongest, contribution);
                    if (j == index) own = contribution;
                }
                if (expected > 0)
                {
                    var gain = Math.Min(MaximumFusionGain, shortEnergies[index] / expected);
                    // A short FFT bin may cover several bass bands. Trust its excess power
                    // only in proportion to this band's resolved contribution. Never gate
                    // the measured long-window power or slow a measured release.
                    if (gain > 1) gain = Math.Pow(gain, own / strongest);
                    energy *= gain;
                }
            }

            // The shortest windows do not overlap. Integrate a small share of the
            // preceding hop's power to retain short attacks across frame boundaries.
            if (_bars[index].Tier == 0)
            {
                var current = energy;
                energy = 0.95 * current + 0.05 * _previous[index];
                _previous[index] = current;
            }
            levels[index] = energy > 0 ? 10 * Math.Log10(energy) : double.NegativeInfinity;
            loudest = Math.Max(loudest, levels[index]);
        }

        var bands = new float[count];
        if (!(loudest > SilenceDb)) return bands;

        var now = _frameIndex * FrameSeconds;
        if (!_referenceSet || loudest >= _referenceDb)
        {
            _referenceSet = true;
            _referenceDb = loudest;
            _referenceHeldUntil = now + ReferenceHoldSeconds;
        }
        else if (now > _referenceHeldUntil)
        {
            // Recover promptly after a large level cut, but do not swell an already
            // visible bed by 6 dB each second when a louder instrument drops out.
            var gap = _referenceDb - loudest;
            var release = Math.Min(ReferenceReleaseDbPerSecond, 0.65 + Math.Max(0, gap - 24));
            _referenceDb = Math.Max(loudest, _referenceDb - (release * FrameSeconds));
        }

        var ceilingDb = Math.Max(_referenceDb + HeadroomDb, MinimumCeilingDb);
        var floorDb = Math.Max(MaximumFloorDb, ceilingDb - DisplayRangeDb);
        var sensitivityDb = 20d * Math.Log10(Math.Max(0.01d, _settings.Sensitivity));
        for (var index = 0; index < count; index++)
        {
            var normalized = (levels[index] + sensitivityDb - floorDb) / (ceilingDb - floorDb);
            bands[index] = double.IsFinite(normalized) ? (float)DisplayLevel(normalized) : 0f;
        }

        return bands;
    }

    private static double BinEnergy(double[] power, int first, int last)
    {
        var energy = 0d;
        for (var bin = first; bin <= last; bin++) energy += power[bin];
        return energy;
    }

    private void Analyze(int tier)
    {
        var state = _tiers[tier];
        var power = _tierPower[tier];
        Array.Clear(power);
        for (var channel = 0; channel < _channels; channel += 2)
        {
            var paired = channel + 1 < _channels;
            state.CopyWindow(channel, _re, _window);
            if (paired) state.CopyWindow(channel + 1, _im, _window);
            else Array.Clear(_im);
            _fft.Transform(_re, _im);
            for (var bin = 1; bin < WindowLength / 2; bin++)
            {
                var mirror = WindowLength - bin;
                if (paired)
                {
                    // Two real channels share one complex FFT: X = (Z[k] + conj Z[N-k]) / 2, Y = (Z[k] - conj Z[N-k]) / 2i.
                    var xr = (_re[bin] + _re[mirror]) / 2; var xi = (_im[bin] - _im[mirror]) / 2;
                    var yr = (_im[bin] + _im[mirror]) / 2; var yi = (_re[mirror] - _re[bin]) / 2;
                    power[bin] += (xr * xr) + (xi * xi) + (yr * yr) + (yi * yi);
                }
                else
                {
                    power[bin] += (_re[bin] * _re[bin]) + (_im[bin] * _im[bin]);
                }
            }
        }

        var scale = _powerScale / _channels;
        for (var bin = 0; bin < power.Length; bin++) power[bin] *= scale;
    }

    private Bar[] BuildBars(int barCount)
    {
        var bars = new Bar[barCount];
        var maximumFrequency = Math.Min(MaximumFrequencyHz, _sampleRate / 2d * 0.94d);
        var range = Math.Max(1.01d, maximumFrequency / MinimumFrequencyHz);
        var halfWidthBins = Math.Sqrt(1 + (KaiserAlpha * KaiserAlpha));
        for (var index = 0; index < barCount; index++)
        {
            var low = MinimumFrequencyHz * Math.Pow(range, index / (double)barCount);
            var high = MinimumFrequencyHz * Math.Pow(range, (index + 1) / (double)barCount);
            var tier = 0;
            while (tier < MaxTier &&
                   halfWidthBins * _sampleRate / ((1 << tier) * (double)WindowLength) > ResolutionFraction * low &&
                   high <= TierPassband * _sampleRate / (1 << (tier + 1)))
            {
                tier++;
            }

            var (first, last, scale) = BinsFor(tier, low, high);
            if (FusionShortTier >= 0 && tier > FusionShortTier)
            {
                var (sf, sl, ss) = BinsFor(FusionShortTier, low, high);
                bars[index] = new Bar(tier, first, last, scale, sf, sl, ss);
            }
            else
            {
                bars[index] = new Bar(tier, first, last, scale);
            }
        }

        return bars;
    }

    // For each fused bar b: the share of bar j's energy that b's short-window bins capture (window power response),
    // so the short window's view of the long window's spectrum can be predicted.
    private (int Bar, double Weight)[]?[] BuildFusionKernel(int barCount)
    {
        var kernel = new (int, double)[]?[_bars.Length];
        if (FusionShortTier < 0) return kernel;
        var maximumFrequency = Math.Min(MaximumFrequencyHz, _sampleRate / 2d * 0.94d);
        var range = Math.Max(1.01d, maximumFrequency / MinimumFrequencyHz);
        var shortBinHz = _sampleRate / (double)(1 << FusionShortTier) / WindowLength;
        var norm = WindowLength * _window.Sum(w => w * w);
        for (var b = 0; b < _bars.Length; b++)
        {
            var bar = _bars[b];
            if (bar.ShortLast < bar.ShortFirst) continue;
            var weights = new List<(int, double)>();
            for (var j = 0; j < _bars.Length; j++)
            {
                var centre = MinimumFrequencyHz * Math.Pow(range, (j + 0.5) / barCount) / shortBinHz;
                var share = 0d;
                for (var k = bar.ShortFirst; k <= bar.ShortLast; k++) share += WindowPower(k - centre);
                share = share / norm * bar.ShortScale;
                if (share > 1e-9) weights.Add((j, share));
            }

            kernel[b] = [.. weights];
        }

        return kernel;
    }

    private double WindowPower(double offsetBins)
    {
        double re = 0, im = 0;
        for (var n = 0; n < WindowLength; n++)
        {
            var angle = -2 * Math.PI * offsetBins * n / WindowLength;
            re += _window[n] * Math.Cos(angle);
            im += _window[n] * Math.Sin(angle);
        }

        return (re * re) + (im * im);
    }

    private (int First, int Last, double Scale) BinsFor(int tier, double low, double high)
    {
        var binHz = _sampleRate / (double)(1 << tier) / WindowLength;
        var first = Math.Clamp((int)Math.Ceiling(low / binHz), 1, WindowLength / 2 - 1);
        var last = Math.Clamp((int)Math.Ceiling(high / binHz) - 1, 1, WindowLength / 2 - 1);
        if (last >= first) return (first, last, 1d);
        // Narrower than a bin: use the bin nearest the bar's centre, scaled to the bar's share of it.
        var nearest = Math.Clamp((int)Math.Round(Math.Sqrt(low * high) / binHz), 1, WindowLength / 2 - 1);
        return (nearest, nearest, (high - low) / binHz);
    }

    private static double[] BuildKaiser(int length, double beta)
    {
        var window = new double[length];
        var denominator = BesselI0(beta);
        for (var n = 0; n < length; n++)
        {
            var ratio = (2d * n / (length - 1)) - 1d;
            window[n] = BesselI0(beta * Math.Sqrt(1 - (ratio * ratio))) / denominator;
        }

        return window;
    }

    private static double[] BuildDecimatorKernel()
    {
        // Windowed-sinc low-pass at a quarter of the input rate: passes 0.18 fs_in and rejects >= 0.32 fs_in
        // (everything that would alias into the passband) by about 70 dB.
        var kernel = new double[DecimatorTaps];
        var kaiser = BuildKaiser(DecimatorTaps, 6.76);
        var middle = (DecimatorTaps - 1) / 2d;
        for (var n = 0; n < DecimatorTaps; n++)
        {
            var x = n - middle;
            var sinc = x == 0 ? 0.5 : Math.Sin(Math.PI * 0.5 * x) / (Math.PI * x);
            kernel[n] = sinc * kaiser[n];
        }

        var sum = kernel.Sum();
        for (var n = 0; n < DecimatorTaps; n++) kernel[n] /= sum;
        return kernel;
    }

    private static double BesselI0(double x)
    {
        double sum = 1, term = 1, half = x / 2;
        for (var k = 1; k < 64; k++)
        {
            term *= (half / k) * (half / k);
            sum += term;
            if (term < sum * 1e-17) break;
        }

        return sum;
    }

    private readonly record struct Bar(int Tier, int FirstBin, int LastBin, double Scale, int ShortFirst = 0, int ShortLast = -1, double ShortScale = 0);

    private sealed class Tier
    {
        private readonly double[][] _rings;
        private int _position;
        private int _written;

        public Tier(int channels)
        {
            _rings = Enumerable.Range(0, channels).Select(_ => new double[WindowLength]).ToArray();
            Decimator = Enumerable.Range(0, channels).Select(_ => new DelayLine()).ToArray();
        }

        public DelayLine[] Decimator { get; }

        public void Write(int channel, double sample)
        {
            _rings[channel][_position] = sample;
            if (channel == _rings.Length - 1)
            {
                _position = (_position + 1) % WindowLength;
                _written++;
            }
        }

        // Oldest sample first, so the newest audio sits at the end of the window.
        public void CopyWindow(int channel, double[] destination, double[] window)
        {
            var ring = _rings[channel];
            for (var n = 0; n < WindowLength; n++)
            {
                destination[n] = ring[(_position + n) % WindowLength] * window[n];
            }
        }
    }

    private sealed class DelayLine
    {
        private readonly double[] _line = new double[DecimatorTaps * 2];
        private int _index;
        private bool _phase;

        public bool Phase => _phase;

        public void Push(double sample)
        {
            _line[_index] = sample;
            _line[_index + DecimatorTaps] = sample;
            _index = (_index + 1) % DecimatorTaps;
            _phase = !_phase;
        }

        public double Output(double[] kernel)
        {
            var sum = 0d;
            for (var n = 0; n < DecimatorTaps; n++) sum += kernel[n] * _line[_index + n];
            return sum;
        }
    }

    private sealed class Fft
    {
        private readonly int _length;
        private readonly int[] _reverse;
        private readonly double[] _cos;
        private readonly double[] _sin;

        public Fft(int length)
        {
            _length = length;
            var bits = (int)Math.Log2(length);
            _reverse = new int[length];
            for (var i = 0; i < length; i++)
            {
                var r = 0;
                for (var b = 0; b < bits; b++) r |= ((i >> b) & 1) << (bits - 1 - b);
                _reverse[i] = r;
            }

            _cos = new double[length / 2];
            _sin = new double[length / 2];
            for (var i = 0; i < length / 2; i++)
            {
                _cos[i] = Math.Cos(-2 * Math.PI * i / length);
                _sin[i] = Math.Sin(-2 * Math.PI * i / length);
            }
        }

        public void Transform(double[] re, double[] im)
        {
            for (var i = 0; i < _length; i++)
            {
                var j = _reverse[i];
                if (j <= i) continue;
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }

            for (var size = 2; size <= _length; size <<= 1)
            {
                var half = size >> 1;
                var step = _length / size;
                for (var start = 0; start < _length; start += size)
                {
                    for (var k = 0; k < half; k++)
                    {
                        var wr = _cos[k * step];
                        var wi = _sin[k * step];
                        var a = start + k;
                        var b = a + half;
                        var tr = (re[b] * wr) - (im[b] * wi);
                        var ti = (re[b] * wi) + (im[b] * wr);
                        re[b] = re[a] - tr;
                        im[b] = im[a] - ti;
                        re[a] += tr;
                        im[a] += ti;
                    }
                }
            }
        }
    }
}
