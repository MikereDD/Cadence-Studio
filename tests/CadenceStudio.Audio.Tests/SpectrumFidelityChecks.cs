using CadenceStudio.Core.Contracts;
using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure.Services;
using NAudio.Wave;

// V1.8 B-11B spectrum fidelity regressions (criteria: G:\logs\Cadence-v1.8.0-Phase2\V1.8-Visualizer-20261217\CRITERIA.md).
// Generated in-memory tones through the real SpectrumSampleProvider. Frames are sample-clocked, so no real-time pacing
// is needed. The full real-time scoring (timing, rhythm, delivery, both paths) is tools/fidelity in that evidence root.
internal static class SpectrumFidelityChecks
{
    private const int Bars = 32;
    private const double SteadyAfterSeconds = 0.5; // longest analysis window (341 ms) has filled

    public static void Run(Action<string, Action> check)
    {
        check("B-11B F1/F2: a tone lights the bar containing it and no unrelated bar", () =>
        {
            foreach (var rate in new[] { 48000, 44100 })
            for (var hz = 40.0; hz <= 16000; hz *= Math.Pow(2, 1 / 3.0))
            {
                var bands = Steady(Tone(rate, 0.9, (hz, -20)), rate);
                var expected = ExpectedBar(hz, rate, out var low, out var high);
                var peak = Array.IndexOf(bands, bands.Max());
                var edge = hz / low < Math.Pow(2, 1 / 24.0) ? expected - 1 : high / hz < Math.Pow(2, 1 / 24.0) ? expected + 1 : -99;
                if (!(peak == expected || (hz < 150 && Math.Abs(peak - expected) <= 1) || peak == edge))
                    throw new Exception($"{rate} Hz rate, {hz:F1} Hz tone peaks at bar {peak}, expected {expected}");
                for (var bar = 0; bar < Bars; bar++)
                {
                    var distance = Math.Abs(bar - expected);
                    if ((distance >= 3 && bands[bar] > 0.10f) || (distance == 2 && bands[bar] > 0.25f))
                        throw new Exception($"{rate} Hz rate, {hz:F1} Hz tone lights unrelated bar {bar} at {bands[bar]:F3}");
                }
            }
        });

        check("B-11B: unequal partials retain detail without overstating weak bands", () =>
        {
            int[] frequencies = [60, 245, 992, 4019];
            foreach (var rate in new[] { 44100, 48000 })
            foreach (var attenuation in new[] { 0, 12 })
            for (var shift = 0; shift < frequencies.Length; shift++)
            {
                var tones = frequencies.Select((hz, i) => ((double)hz, (double)(-12 - attenuation - 12 * ((i + shift) % 4)))).ToArray();
                var bands = Steady(Tone(rate, 1, tones), rate);
                var level = tones.OrderByDescending(pair => pair.Item2)
                    .Select(pair => bands[ExpectedBar(pair.Item1, rate, out _, out _)]).ToArray();
                if (!(level[0] > level[1] && level[1] > .5 && level[2] < .5 && level[2] > level[3] && level[3] > .10))
                    throw new Exception($"{rate} Hz rotation {shift}, attenuation {attenuation}: {string.Join(", ", level)}");
            }
        });

        check("B-11B: a stationary audible pad does not surge after a dominant transient", () =>
        {
            const int rate = 48000;
            var pad = ExpectedBar(4000, rate, out _, out _);
            var levels = Frames(Tone(rate, 6, (1000, -12, 0, 1), (4000, -36, 0, 6)), rate)
                .Where(f => f.Time >= 1.5).Select(f => f.Bands[pad]).ToArray();
            if (levels.Min() <= 0 || levels.Max() - levels.Min() > 0.05)
                throw new Exception($"Stationary pad range: {levels.Min()} to {levels.Max()}");
        });

        check("B-11B F3: a quieter band is shown lower and does not move another band", () =>
        {
            const int rate = 48000;
            var low = ExpectedBar(200, rate, out _, out _);
            var high = ExpectedBar(3000, rate, out _, out _);
            var tests = new List<float>(); var references = new List<float>();
            foreach (var db in new[] { -12, -18, -24, -30, -36, -42 })
            {
                var bands = Steady(Tone(rate, 0.9, (3000, -12), (200, db)), rate);
                tests.Add(bands[low]); references.Add(bands[high]);
            }
            for (var i = 1; i < tests.Count; i++)
                if (tests[i - 1] - tests[i] < 0.04f) throw new Exception($"6 dB step {i}: {tests[i - 1]:F3} -> {tests[i]:F3}");
            if (references.Max() - references.Min() > 0.05f) throw new Exception($"reference drift {references.Max() - references.Min():F3}");
        });

        check("B-11B T2/P2: published bars release within 50 ms and silence is exactly zero within 300 ms", () =>
        {
            const int rate = 48000;
            var off = 1.0213;
            var frames = Frames(Tone(rate, 2.0, (1000, -20, 0, off)), rate);
            var bar = ExpectedBar(1000, rate, out _, out _);
            var steady = frames.Where(f => f.Time > 0.6 && f.Time < off - 0.05).Average(f => f.Bands[bar]);
            var release = frames.First(f => f.Time >= off && f.Bands[bar] <= 0.2 * steady).Time - off;
            if (release > 0.050) throw new Exception($"release {release * 1000:F0} ms");
            if (frames.Where(f => f.Time >= off + 0.300).Any(f => f.Bands.Any(v => v != 0f))) throw new Exception("not zero 300 ms after the sound stopped");
        });

        check("B-11B T4/P1: frames every hop however audio is chunked, identical for identical audio", () =>
        {
            const int rate = 48000;
            var signal = Tone(rate, 2.0, (110, -18), (440, -20), (1760, -24), (7040, -28));
            var fine = Frames(signal, rate, 480);
            var coarse = Frames(signal, rate, 4800);
            var expected = signal.Length / 2 / SpectrumAnalyzer.HopFrames;
            if (fine.Count != expected || coarse.Count != expected) throw new Exception($"{fine.Count}/{coarse.Count} frames, expected {expected}");
            if (expected / 2.0 < 40) throw new Exception("fewer than 40 frames per second");
            if (!fine.Zip(coarse).All(p => p.First.Bands.SequenceEqual(p.Second.Bands))) throw new Exception("chunking changed the frames");
        });
        check("B-11B L1: local frames are presented when their audio reaches the output device", () =>
        {
            const int rate = 48000;
            var provider = new SpectrumSampleProvider(new Samples(Tone(rate, 1.0, (1000, -20)), rate), new VisualizerSettings());
            var played = 0.0; // device clock, seconds
            provider.SetPresentationClock(() => played);
            var frames = new List<VisualizerFrame>();
            provider.FrameReady += (_, frame) => frames.Add(frame);
            var buffer = new float[5760 * 2]; // 120 ms read ahead of the device, as WasapiOut fills its buffer
            var before = System.Diagnostics.Stopwatch.GetTimestamp();
            provider.Read(buffer, 0, buffer.Length);
            var after = System.Diagnostics.Stopwatch.GetTimestamp();
            if (frames.Count != 5) throw new Exception($"{frames.Count} frames from 5760 samples, expected 5");
            for (var index = 0; index < frames.Count; index++)
            {
                // Frame k ends at sample (k + 1) * 1024 and the device has played nothing yet.
                var due = (index + 1) * 1024 / (double)rate;
                var low = before + (long)((due - 0.001) * System.Diagnostics.Stopwatch.Frequency);
                var high = after + (long)((due + 0.001) * System.Diagnostics.Stopwatch.Frequency);
                if (frames[index].PresentAtTimestamp < low || frames[index].PresentAtTimestamp > high)
                    throw new Exception($"frame {index} presented {(frames[index].PresentAtTimestamp - before) * 1000.0 / System.Diagnostics.Stopwatch.Frequency:F1} ms after read, expected {due * 1000:F1} ms");
            }

            // Once the device has played past a frame's audio, the frame is immediate.
            frames.Clear();
            played = 0.5;
            provider.Read(buffer, 0, 2048 * 2);
            if (frames.Count == 0 || frames.Any(frame => frame.PresentAtTimestamp != 0))
                throw new Exception("frames for already-played audio must be immediate");

            // After the device restarts from stopped (clock back at zero), the anchor keeps frames aligned.
            frames.Clear();
            provider.AnchorPresentationClock();
            played = 0;
            before = System.Diagnostics.Stopwatch.GetTimestamp();
            provider.Read(buffer, 0, 2048 * 2);
            if (frames.Count == 0 || frames.Any(frame => frame.PresentAtTimestamp == 0 ||
                    frame.PresentAtTimestamp - before > (long)(0.05 * System.Diagnostics.Stopwatch.Frequency)))
                throw new Exception("frames after re-anchoring must be due within the read audio (<= 43 ms)");
        });

        check("B-11B L1: captured audio (no device clock) and an untrusted clock present immediately", () =>
        {
            const int rate = 48000;
            var captured = new SpectrumSampleProvider(new Samples(Tone(rate, 0.5, (1000, -20)), rate), new VisualizerSettings());
            var frames = new List<VisualizerFrame>();
            captured.FrameReady += (_, frame) => frames.Add(frame);
            var buffer = new float[rate];
            captured.Read(buffer, 0, buffer.Length);
            if (frames.Count == 0 || frames.Any(frame => frame.PresentAtTimestamp != 0)) throw new Exception("captured frames must be immediate");

            var broken = new SpectrumSampleProvider(new Samples(Tone(rate, 0.5, (1000, -20)), rate), new VisualizerSettings());
            broken.SetPresentationClock(() => throw new InvalidOperationException("device gone"));
            frames.Clear();
            broken.FrameReady += (_, frame) => frames.Add(frame);
            broken.Read(buffer, 0, buffer.Length);
            if (frames.Count == 0 || frames.Any(frame => frame.PresentAtTimestamp != 0)) throw new Exception("a failing clock must fall back to immediate");

            var far = new SpectrumSampleProvider(new Samples(Tone(rate, 2.0, (1000, -20)), rate), new VisualizerSettings());
            far.SetPresentationClock(() => 0);
            frames.Clear();
            far.FrameReady += (_, frame) => frames.Add(frame);
            var big = new float[rate * 2]; // 1 s ahead of a device that has not moved: beyond the trusted bound
            far.Read(big, 0, big.Length);
            if (frames.Where((_, index) => (index + 1) * 1024 / (double)rate > 0.35).Any(frame => frame.PresentAtTimestamp != 0))
                throw new Exception("delays beyond 350 ms must not be trusted");
        });
    }

    private static float[] Steady(float[] signal, int rate)
    {
        var frames = Frames(signal, rate).Where(f => f.Time >= SteadyAfterSeconds).ToList();
        return Enumerable.Range(0, Bars).Select(bar =>
        {
            var values = frames.Select(f => f.Bands[bar]).OrderBy(v => v).ToArray();
            return values[values.Length / 2];
        }).ToArray();
    }

    private static List<(double Time, float[] Bands)> Frames(float[] signal, int rate, int chunkFrames = 480)
    {
        var spectrum = new SpectrumSampleProvider(new Samples(signal, rate), new VisualizerSettings { BarCount = Bars });
        var raw = new List<float[]>();
        spectrum.FrameReady += (_, frame) => raw.Add(frame.Bands.ToArray());
        var buffer = new float[chunkFrames * 2];
        while (spectrum.Read(buffer, 0, buffer.Length) > 0) { }
        return raw.Select((bands, i) => ((i + 1) * SpectrumAnalyzer.HopFrames / (double)rate, bands)).ToList();
    }

    private static float[] Tone(int rate, double seconds, params (double Hz, double Dbfs)[] parts) =>
        Tone(rate, seconds, parts.Select(p => (p.Hz, p.Dbfs, 0d, double.MaxValue)).ToArray());

    private static float[] Tone(int rate, double seconds, params (double Hz, double Dbfs, double On, double Off)[] parts)
    {
        var frames = (int)(rate * seconds);
        var samples = new float[frames * 2];
        for (var i = 0; i < frames; i++)
        {
            var t = i / (double)rate;
            var value = parts.Where(p => t >= p.On && t < p.Off).Sum(p => Math.Pow(10, p.Dbfs / 20) * Math.Sin(2 * Math.PI * p.Hz * t));
            samples[2 * i] = samples[2 * i + 1] = (float)value;
        }
        return samples;
    }

    private static int ExpectedBar(double hz, int rate, out double low, out double high)
    {
        var range = Math.Min(18000, rate / 2d * 0.94) / 30d;
        for (var bar = 0; bar < Bars; bar++)
        {
            low = 30 * Math.Pow(range, bar / (double)Bars);
            high = 30 * Math.Pow(range, (bar + 1) / (double)Bars);
            if (hz >= low && hz < high) return bar;
        }
        low = high = 0;
        return -1;
    }

    private sealed class Samples(float[] samples, int rate) : ISampleProvider
    {
        private int _position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            var read = Math.Min(count, samples.Length - _position);
            Array.Copy(samples, _position, buffer, offset, read);
            _position += read;
            return read;
        }
    }
}
