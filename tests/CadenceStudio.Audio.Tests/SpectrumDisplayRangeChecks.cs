using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure.Services;
using NAudio.Wave;

// Controlled, peak-bounded fixtures only. No audio device, capture, media file or profile access.
internal static class SpectrumDisplayRangeChecks
{
    private const int FftSize = 2048;
    private const int FrameCount = 12;

    public static void Run(Action<string, Action> check)
    {
        check("AV2.3: equivalent dense passages retain the same display at different levels", () =>
        {
            foreach (var rate in new[] { 44100, 48000 })
            {
                var signal = MakeFixture("white", sampleRate: rate);
                var loud = Analyze(signal, sensitivity: 1, sampleRate: rate);
                var quiet = Analyze(signal.Select(x => x * 0.25118864f).ToArray(), sensitivity: 1, sampleRate: rate);
                var delta = loud.Zip(quiet, (a, b) => Math.Abs(a - b)).Max();
                if (delta > 0.005) throw new Exception($"{rate} Hz same passage, -12 dB: maximum band delta {delta:F5}");
            }
        });
        check("AV2.3: dense pink signal retains display headroom at maximum sensitivity", () =>
        {
            foreach (var rate in new[] { 44100, 48000 })
                RequireHeadroom(Analyze(MakeFixture("pink", sampleRate: rate), sensitivity: 2, sampleRate: rate), $"{rate} Hz pink");
        });
        check("AV2.3: dense comb retains headroom at every supported bar count", () =>
        {
            foreach (var rate in new[] { 44100, 48000 })
            foreach (var count in new[] { 24, 32, 48 })
                RequireHeadroom(Analyze(MakeFixture("comb", count, rate), sensitivity: 2, barCount: count, sampleRate: rate), $"{rate} Hz {count}-band comb");
        });
        check("AV2.3: sensitivity remains effective rather than being normalized away", () =>
        {
            var signal = MakeFixture("pink");
            var low = Analyze(signal, 0.5).Average();
            var normal = Analyze(signal, 1).Average();
            var high = Analyze(signal, 2).Average();
            if (!(normal > low + 0.02 && high > normal + 0.02))
                throw new Exception($"means: half={low:F4}, normal={normal:F4}, double={high:F4}");
        });
        check("AV2.3: bounded finite bands and exact silence at 44.1/48 kHz", () =>
        {
            foreach (var rate in new[] { 44100, 48000 })
            foreach (var count in new[] { 24, 32, 48 })
            {
                var bands = Analyze(MakeFixture("comb", count, rate), 1, count, rate);
                if (bands.Any(x => !float.IsFinite(x) || x < 0 || x > 1)) throw new Exception("invalid band");
                if (Analyze(new float[FftSize * FrameCount], 2, count, rate).Any(x => x != 0))
                    throw new Exception("silence is not zero");
            }
        });
    }

    private static void RequireHeadroom(float[] bands, string fixture)
    {
        // A dense passage must not average within the top 5% of the display at the
        // supported maximum sensitivity. Individual transient peaks may still reach 1.
        var mean = bands.Average();
        var pinned = bands.Count(x => x >= 0.995f) / (double)bands.Length;
        if (mean >= 0.95 || pinned > 0.1)
            throw new Exception($"{fixture}: mean={mean:F5}, pinned={pinned:P2}");
    }

    private static float[] Analyze(float[] signal, double sensitivity, int barCount = 32, int sampleRate = 48000)
    {
        var spectrum = new SpectrumSampleProvider(new FixtureSource(signal, sampleRate),
            new VisualizerSettings { Sensitivity = sensitivity, BarCount = barCount });
        var frames = new List<VisualizerFrame>();
        spectrum.FrameReady += (_, frame) => frames.Add(frame);
        var buffer = new float[FftSize];
        for (var i = 0; i < FrameCount; i++)
        {
            // V1.8 (B-11B): frames are sample-clocked, one per analysis hop, with no wall-clock throttle.
            if (spectrum.Read(buffer, 0, buffer.Length) != FftSize) throw new Exception("incomplete fixture window");
        }
        var expectedFrames = FftSize * FrameCount / SpectrumAnalyzer.HopFrames;
        if (frames.Count != expectedFrames) throw new Exception($"expected {expectedFrames} frames, got {frames.Count}");
        return frames.SelectMany(frame => frame.Bands).ToArray();
    }

    private static float[] MakeFixture(string kind, int barCount = 32, int sampleRate = 48000)
    {
        var random = new Random(18023);
        var bins = Enumerable.Range(0, barCount)
            .Select(i => Math.Max(1, (int)Math.Round(30 * Math.Pow(18000d / 30, (i + 0.5) / barCount) * FftSize / sampleRate)))
            .Distinct().ToArray();
        var phases = bins.Select(_ => random.NextDouble() * 2 * Math.PI).ToArray();
        var rows = new double[12];
        var samples = new float[FftSize * FrameCount];
        for (var i = 0; i < samples.Length; i++)
        {
            double value;
            if (kind == "white") value = random.NextDouble() * 2 - 1;
            else if (kind == "comb") value = bins.Select((bin, j) => Math.Sin(2 * Math.PI * bin * i / FftSize + phases[j])).Sum();
            else
            {
                for (var row = 0; row < rows.Length; row++)
                    if (i % (1 << row) == 0) rows[row] = random.NextDouble() * 2 - 1;
                value = rows.Sum();
            }
            samples[i] = (float)value;
        }
        var scale = 0.95f / samples.Max(x => Math.Abs(x));
        for (var i = 0; i < samples.Length; i++) samples[i] *= scale;
        return samples;
    }

    private sealed class FixtureSource(float[] samples, int sampleRate) : ISampleProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, 1);
        public int Read(float[] buffer, int offset, int count)
        {
            var read = Math.Min(count, samples.Length - _position);
            Array.Copy(samples, _position, buffer, offset, read);
            _position += read;
            return read;
        }
    }
}
