using CadenceStudio.Core.Models;
using CadenceStudio.Infrastructure.Services;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.CoreAudioApi;
using CadenceStudio.Core.Contracts;

var failures = 0;
void Check(string name, Action test)
{
    try { test(); Console.WriteLine($"PASS {name}"); }
    catch (Exception ex) { failures++; Console.WriteLine($"FAIL {name}: {ex}"); }
}
void Near(double actual, double expected, double tolerance = 1e-6)
{
    if (!double.IsFinite(actual) || Math.Abs(actual - expected) > tolerance)
        throw new Exception($"expected {expected}, got {actual}");
}
var input = Enumerable.Range(0, 48000).Select(i =>
    (float)(0.1 * Math.Sin(2 * Math.PI * (i % 2 == 0 ? 1000 : 250) * (i / 2) / 48000))).ToArray();
float[] Render(ISampleProvider source, int offset = 0, int chunk = 4096)
{
    var result = new List<float>();
    var buffer = new float[chunk + offset];
    int read;
    while ((read = source.Read(buffer, offset, chunk)) > 0)
        result.AddRange(buffer.Skip(offset).Take(read));
    return result.ToArray();
}
void Same(float[] actual, float[] expected)
{
    if (actual.Length != expected.Length) throw new Exception("Sample count changed");
    for (var i = 0; i < actual.Length; i++) Near(actual[i], expected[i]);
}
Check("Bypass is transparent even with non-flat EQ and preamp", () => {
    var settings = new EqualizerSettings { Enabled = false, PreampDb = -12 };
    settings.BandGainsDb[5] = 12;
    Same(Render(new EqualizerSampleProvider(new Samples(input), settings)), input);
});
Check("Flat enabled EQ is unity", () =>
    Same(Render(new EqualizerSampleProvider(new Samples(input), new() { Enabled = true })), input));
Check("Master volume unity, half amplitude, and mute", () => {
    foreach (var level in new[] { 1f, 0.5f, 0f }) {
        var eq = new EqualizerSampleProvider(new Samples(input), new() { Enabled = true });
        var spectrum = new SpectrumSampleProvider(eq, new VisualizerSettings());
        Same(Render(new VolumeSampleProvider(spectrum) { Volume = level }), input.Select(x => x * level).ToArray());
    }
});
Check("Auto headroom does not double-count an existing negative preamp", () => {
    var settings = new EqualizerSettings { Enabled = true, PreampDb = -6 };
    settings.BandGainsDb[5] = 6;
    Near(settings.EffectivePreampDb, -6);
    settings.PreampDb = -9; Near(settings.EffectivePreampDb, -9);
    settings.PreampDb = 0; Near(settings.EffectivePreampDb, -6);
    settings.AutoHeadroomEnabled = false; Near(settings.EffectivePreampDb, 0);
});
Check("Stereo EQ is independent of buffer offset and odd read sizes", () => {
    var settings = new EqualizerSettings { Enabled = true };
    settings.BandGainsDb[5] = 6;
    Same(Render(new EqualizerSampleProvider(new Samples(input), settings), 1, 103),
         Render(new EqualizerSampleProvider(new Samples(input), settings)));
});
Check("Preamp updates preserve filter history", () => {
    var settings = new EqualizerSettings { Enabled = true, AutoHeadroomEnabled = false };
    settings.BandGainsDb[5] = 6;
    var reference = new EqualizerSampleProvider(new Samples(input), settings);
    var changed = new EqualizerSampleProvider(new Samples(input), settings);
    var a = new float[1200]; var b = new float[1200];
    reference.Read(a, 0, a.Length); changed.Read(b, 0, b.Length);
    settings.PreampDb = -6; changed.UpdateSettings(settings);
    reference.Read(a, 0, a.Length); changed.Read(b, 0, b.Length);
    Same(b, a.Select(x => x * (float)Math.Pow(10, -6d / 20)).ToArray());
});
Check("A 1 kHz boost produces the requested gain", () => {
    var sine = Enumerable.Range(0, 48000).Select(i => (float)(0.01 * Math.Sin(2 * Math.PI * 1000 * i / 48000))).ToArray();
    var settings = new EqualizerSettings { Enabled = true, AutoHeadroomEnabled = false };
    settings.BandGainsDb[5] = 6;
    var output = Render(new EqualizerSampleProvider(new Samples(sine, 1), settings));
    var ratio = Math.Sqrt(output.Skip(4000).Average(x => (double)x*x) / sine.Skip(4000).Average(x => (double)x*x));
    Near(20 * Math.Log10(ratio), 6, 0.02);
});
// E2: auto headroom must cover the combined response of overlapping peaking filters,
// not only the largest single band gain. The reference below is independent of the
// production code: RBJ peaking magnitude, cascaded, evaluated on a dense log grid.
double RefPeakingDb(double f, double fs, double f0, double gainDb)
{
    if (gainDb == 0) return 0;
    var a = Math.Pow(10, gainDb / 40); var w0 = 2 * Math.PI * f0 / fs;
    var alpha = Math.Sin(w0) / (2 * 1.4); var c = Math.Cos(w0);
    var z1 = System.Numerics.Complex.FromPolarCoordinates(1, -2 * Math.PI * f / fs);
    var h = (1 + alpha * a - 2 * c * z1 + (1 - alpha * a) * z1 * z1) /
            (1 + alpha / a - 2 * c * z1 + (1 - alpha / a) * z1 * z1);
    return 20 * Math.Log10(h.Magnitude);
}
double RefCascadeDb(double f, double fs, IReadOnlyList<double> gains) =>
    Enumerable.Range(0, EqualizerSettings.BandCount)
        .Sum(b => RefPeakingDb(f, fs, Math.Min(EqualizerSettings.FrequenciesHz[b], fs * 0.45), gains[b]));
(double Db, double Hz) RefCascadePeak(double fs, IReadOnlyList<double> gains)
{
    var best = (Db: double.NegativeInfinity, Hz: 0d);
    for (var f = 10d; f < fs / 2; f *= Math.Pow(2, 1d / 384))
    {
        var db = RefCascadeDb(f, fs, gains);
        if (db > best.Db) best = (db, f);
    }
    return best;
}
EqualizerSettings Curve(double[] gains, double preamp = 0) =>
    new() { Enabled = true, PreampDb = preamp, AutoHeadroomEnabled = true, BandGainsDb = [.. gains] };
var headroomCurves = new (string Name, EqualizerSettings Settings)[]
{
    ("all bands +12", Curve(Enumerable.Repeat(12d, 10).ToArray())),
    ("adjacent 500 Hz/1 kHz +12", Curve([0, 0, 0, 0, 12, 12, 0, 0, 0, 0])),
    ("Bass Boost", Curve([6, 5, 4, 2, 0, -1, -1, 0, 1, 2])),
    ("Vocal", Curve([-2, -1, 0, 1, 3, 4, 3, 1, 0, -1])),
    ("Rock", Curve([4, 3, 2, 0, -1, -1, 1, 3, 4, 4])),
    ("Night with -2 dB preamp", Curve([-4, -3, -2, 0, 2, 3, 2, 0, -2, -3], -2)),
    ("alternating +/-9", Curve([9, -9, 9, -9, 9, -9, 9, -9, 9, -9])),
    ("all cuts", Curve(Enumerable.Repeat(-6d, 10).ToArray())),
};
Check("E2: effective preamp offsets the combined peak of overlapping bands", () => {
    foreach (var (name, settings) in headroomCurves)
    {
        var peak = RefCascadePeak(48000, settings.BandGainsDb).Db;
        var expected = Math.Min(settings.PreampDb, -Math.Max(0, peak));
        try { Near(settings.EffectivePreampDb, expected, 0.01); }
        catch (Exception ex) { throw new Exception($"{name}: {ex.Message}"); }
    }
});
Check("E2: a single band boost still yields exactly its own gain as headroom", () => {
    foreach (var band in Enumerable.Range(0, EqualizerSettings.BandCount))
    {
        var gains = new double[10]; gains[band] = 7.5;
        Near(Curve(gains).EffectivePreampDb, -7.5, 1e-6);
    }
});
Check("E2: regression - all +12 dB with a 0.9 full-scale tone at the combined peak does not clip", () => {
    foreach (var fs in new[] { 44100, 48000 })
    {
        var settings = Curve(Enumerable.Repeat(12d, 10).ToArray());
        var peakHz = RefCascadePeak(fs, settings.BandGainsDb).Hz;
        foreach (var hz in new[] { peakHz, 1000d, 500d })
        {
            var tone = Enumerable.Range(0, fs * 2).Select(i => (float)(0.9 * Math.Sin(2 * Math.PI * hz * i / fs))).ToArray();
            var output = Render(new EqualizerSampleProvider(new Samples(tone, 1, fs), settings)).Skip(fs).ToArray();
            var outPeak = output.Max(x => Math.Abs(x));
            if (outPeak >= 0.9001f) throw new Exception($"fs={fs} {hz:F1} Hz: peak {outPeak:F4} exceeds input 0.9 (clamp reached: {outPeak >= 1f})");
        }
    }
});
Check("E2: measured response equals cascade plus effective preamp at 44.1 and 48 kHz", () => {
    foreach (var fs in new[] { 44100, 48000 })
    foreach (var (name, settings) in headroomCurves)
    foreach (var hz in new[] { 31d, 125d, 1000d, 4000d, 12000d })
    {
        var tone = Enumerable.Range(0, fs * 3).Select(i => (float)(0.01 * Math.Sin(2 * Math.PI * hz * i / fs))).ToArray();
        var output = Render(new EqualizerSampleProvider(new Samples(tone, 1, fs), settings)).Skip(fs * 2).ToArray();
        var gainDb = 20 * Math.Log10(Math.Sqrt(output.Average(x => (double)x * x) / tone.Skip(fs * 2).Average(x => (double)x * x)));
        var expected = RefCascadeDb(hz, fs, settings.BandGainsDb) + settings.EffectivePreampDbAt(fs);
        try { Near(gainDb, expected, 0.05); }
        catch (Exception ex) { throw new Exception($"{name} fs={fs} {hz} Hz: {ex.Message}"); }
    }
});
// AV1: genuine process audio analysis for the Amazon Music visualizer. A fake capture
// source stands in for WASAPI process loopback; the real SpectrumSampleProvider is used.
float[] Sine(double hz, double amplitude, int frames, int phaseFrame = 0) =>
    Enumerable.Range(0, frames * 2).Select(i => (float)(amplitude * Math.Sin(2 * Math.PI * hz * (phaseFrame + i / 2) / 48000))).ToArray();
List<VisualizerFrame> Pump(FakeProcessAudioSource source, Func<int, float[]> chunk, int chunks = 8)
{
    var frames = new List<VisualizerFrame>();
    void OnFrame(object? sender, VisualizerFrame frame) { lock (frames) frames.Add(frame); }
    source.Analyzer!.FrameReady += OnFrame;
    for (var i = 0; i < chunks; i++) { source.Push(chunk(i)); Thread.Sleep(45); }
    source.Analyzer.FrameReady -= OnFrame;
    return frames;
}
(ProcessAudioAnalyzer Analyzer, List<FakeProcessAudioSource> Sources) NewAnalyzer(Func<int, float?>? volume = null, bool supported = true, bool failActivation = false)
{
    var sources = new List<FakeProcessAudioSource>();
    ProcessAudioAnalyzer? analyzer = null;
    analyzer = new ProcessAudioAnalyzer(new TestLogger(),
        pid => { if (failActivation) throw new InvalidOperationException("activation failed"); var s = new FakeProcessAudioSource(pid) { Analyzer = analyzer }; sources.Add(s); return s; },
        () => supported, volume ?? (_ => 1f), TimeSpan.FromMilliseconds(10));
    return (analyzer, sources);
}
Check("AV1: captured process audio becomes spectrum frames", () => {
    var (analyzer, sources) = NewAnalyzer();
    using (analyzer)
    {
        if (!analyzer.Start(4242, new VisualizerSettings())) throw new Exception("start failed");
        var frames = Pump(sources.Single(), i => Sine(1000, 0.3, 4800, i * 4800));
        if (frames.Count < 3) throw new Exception($"only {frames.Count} frames");
        if (frames.Last().Bands.Count != 32 || frames.Last().Bands.Max() <= 0.05f) throw new Exception("no spectrum energy");
        if (analyzer.State != ProcessAudioAnalyzerState.Running || analyzer.TargetProcessId != 4242) throw new Exception("state");
    }
});
Check("AV1: silent capture (pause or mute) yields zero-level frames", () => {
    var (analyzer, sources) = NewAnalyzer();
    using (analyzer)
    {
        analyzer.Start(1, new VisualizerSettings());
        var frames = Pump(sources.Single(), _ => new float[9600]);
        if (frames.Count == 0 || frames.Any(f => f.Bands.Max() != 0f)) throw new Exception("silence must give zero bands");
    }
});
Check("AV1: session volume compensation is exact and capped at +20 dB", () => {
    Near(ProcessAudioAnalyzer.CompensationGain(1f), 1);
    Near(ProcessAudioAnalyzer.CompensationGain(0.5f), 2);
    Near(ProcessAudioAnalyzer.CompensationGain(0.1f), 10);
    Near(ProcessAudioAnalyzer.CompensationGain(0.01f), 10);
    Near(ProcessAudioAnalyzer.CompensationGain(0f), 10);
    Near(ProcessAudioAnalyzer.CompensationGain(null), 1);
    Near(ProcessAudioAnalyzer.CompensationGain(float.NaN), 1);
});
Check("AV1: halved session volume gives the same spectrum as full volume", () => {
    float Level(float volume) {
        var (analyzer, sources) = NewAnalyzer(_ => volume);
        using (analyzer)
        {
            analyzer.Start(7, new VisualizerSettings());
            Thread.Sleep(40); // first volume poll
            var frames = Pump(sources.Single(), i => Sine(1000, 0.3 * volume, 4800, i * 4800));
            return frames.Skip(1).Max(f => f.Bands.Max());
        }
    }
    var full = Level(1f); var half = Level(0.5f);
    if (Math.Abs(full - half) > 0.02f * Math.Max(full, 0.01f) + 0.002f) throw new Exception($"full {full} vs half-volume {half}");
});
Check("AV1: unsupported Windows reports Unsupported without opening a capture", () => {
    var (analyzer, sources) = NewAnalyzer(supported: false);
    using (analyzer)
    {
        if (analyzer.Start(9, new VisualizerSettings())) throw new Exception("must not start");
        if (analyzer.State != ProcessAudioAnalyzerState.Unsupported || sources.Count != 0) throw new Exception("state or capture");
    }
});
Check("AV1: capture activation failure is reported, never thrown", () => {
    var (analyzer, _) = NewAnalyzer(failActivation: true);
    using (analyzer)
    {
        if (analyzer.Start(9, new VisualizerSettings())) throw new Exception("must not start");
        if (analyzer.State != ProcessAudioAnalyzerState.Failed) throw new Exception($"state {analyzer.State}");
    }
});
Check("AV1: stop ends analysis and releases the capture", () => {
    var (analyzer, sources) = NewAnalyzer();
    using (analyzer)
    {
        analyzer.Start(3, new VisualizerSettings());
        analyzer.Stop();
        var source = sources.Single();
        if (!source.Disposed || analyzer.State != ProcessAudioAnalyzerState.Idle || analyzer.TargetProcessId is not null) throw new Exception("not released");
        if (Pump(source, i => Sine(1000, 0.3, 4800, i * 4800), 3).Count != 0) throw new Exception("frames after stop");
    }
});
Check("AV1: a new browser process restarts the capture; the same process is kept", () => {
    var (analyzer, sources) = NewAnalyzer();
    using (analyzer)
    {
        analyzer.Start(100, new VisualizerSettings());
        analyzer.Start(100, new VisualizerSettings());
        if (sources.Count != 1) throw new Exception("same process must not restart");
        analyzer.Start(200, new VisualizerSettings());
        if (sources.Count != 2 || !sources[0].Disposed || sources[1].ProcessId != 200 || analyzer.TargetProcessId != 200) throw new Exception("restart");
    }
});
Check("AV1: a capture fault stops analysis and reports Failed", () => {
    var (analyzer, sources) = NewAnalyzer();
    using (analyzer)
    {
        var changes = 0; analyzer.StateChanged += (_, _) => changes++;
        analyzer.Start(5, new VisualizerSettings());
        sources.Single().Fault(new InvalidOperationException("device invalidated"));
        if (analyzer.State != ProcessAudioAnalyzerState.Failed || !sources.Single().Disposed || changes < 2) throw new Exception("fault handling");
        if (!analyzer.Start(5, new VisualizerSettings()) || sources.Count != 2) throw new Exception("must be able to restart after a fault");
    }
});
Check("AV1: visualizer settings changes reach the Amazon spectrum", () => {
    var (analyzer, sources) = NewAnalyzer();
    using (analyzer)
    {
        analyzer.Start(8, new VisualizerSettings { BarCount = 24 });
        if (Pump(sources.Single(), i => Sine(1000, 0.3, 4800, i * 4800), 3).Last().Bands.Count != 24) throw new Exception("24 bars");
        analyzer.UpdateSettings(new VisualizerSettings { BarCount = 48 });
        if (Pump(sources.Single(), i => Sine(1000, 0.3, 4800, i * 4800), 3).Last().Bands.Count != 48) throw new Exception("48 bars");
    }
});
// Spectrum calibration: NAudio's forward FFT is already 1/N-scaled. Quiet but clearly audible
// material must stay visible, and the adaptive range must follow the programme level.
float[] CalibrationSine(double hz, double dbfs, int frames, int phaseFrame)
{
    var a = Math.Pow(10, dbfs / 20); var b = new float[frames * 2];
    for (var i = 0; i < frames; i++) b[2 * i] = b[2 * i + 1] = (float)(a * Math.Sin(2 * Math.PI * hz * (phaseFrame + i) / 48000));
    return b;
}
float[] PinkNoise(double dbfsRms, int frames, int seed)
{
    var rng = new Random(seed); var rows = new double[12]; var b = new float[frames * 2]; double sum = 0;
    for (var i = 0; i < frames; i++)
    {
        for (var r = 0; r < 12; r++) if (((i >> r) & 1) == 1 || i == 0) rows[r] = rng.NextDouble() * 2 - 1;
        var v = rows.Sum() / 12; b[2 * i] = b[2 * i + 1] = (float)v; sum += v * v;
    }
    var k = Math.Pow(10, dbfsRms / 20) / Math.Sqrt(sum / frames);
    for (var i = 0; i < b.Length; i++) b[i] = (float)(b[i] * k);
    return b;
}
float[] SpectrumOf(Func<int, float[]> chunk)
{
    // Ten 100 ms chunks read with real-time spacing so the provider's 30 ms publish throttle releases frames.
    var data = new List<float>();
    for (var i = 0; i < 10; i++) data.AddRange(chunk(i));
    var spectrum = new SpectrumSampleProvider(new Samples(data.ToArray()), new VisualizerSettings());
    VisualizerFrame? last = null;
    spectrum.FrameReady += (_, frame) => last = frame;
    var buffer = new float[9600];
    while (spectrum.Read(buffer, 0, buffer.Length) > 0) Thread.Sleep(35);
    return last?.Bands.ToArray() ?? [];
}
Check("Spectrum calibration: a -36.5 dBFS tone is clearly visible", () => {
    var bands = SpectrumOf(i => CalibrationSine(1000, -36.5, 4800, i * 4800));
    if (bands.Max() < 0.5f) throw new Exception($"max band {bands.Max():F3}");
});
Check("Spectrum calibration: -40 dB RMS broadband music-like signal lights most bands", () => {
    var bands = SpectrumOf(i => PinkNoise(-40, 4800, i));
    var lit = bands.Count(b => b > 0.05f);
    if (lit < bands.Length / 2) throw new Exception($"{lit}/{bands.Length} bands lit");
});
Check("Spectrum calibration: display follows programme level (-20 vs -40 dB RMS)", () => {
    var loud = SpectrumOf(i => PinkNoise(-20, 4800, i)).Average();
    var quiet = SpectrumOf(i => PinkNoise(-40, 4800, i)).Average();
    if (quiet < 0.1f || Math.Abs(loud - quiet) > 0.15f) throw new Exception($"loud mean {loud:F3}, quiet mean {quiet:F3}");
});
Check("Spectrum calibration: digital silence stays at zero", () => {
    var bands = SpectrumOf(_ => new float[9600]);
    if (bands.Max() != 0f) throw new Exception($"max band {bands.Max()}");
});
SpectrumDisplayRangeChecks.Run(Check);
SpectrumFidelityChecks.Run(Check);
ProcessAudioAnalyzerLifecycleChecks.Run(Check);
if (args.Length > 0)
{
    Check("Supplied MP3: bypass and flat EQ at 100% preserve decoded samples", () => {
        using var reader = new AudioFileReader(args[0]);
        var original = Render(reader);
        foreach (var enabled in new[] { false, true }) {
            using var comparison = new AudioFileReader(args[0]);
            var eq = new EqualizerSampleProvider(comparison, new() { Enabled = enabled });
            var actual = Render(new VolumeSampleProvider(eq) { Volume = 1 });
            // Flat EQ's existing safety clamp can affect decoded overs above full scale.
            Same(actual, enabled ? original.Select(x => Math.Clamp(x, -1f, 1f)).ToArray() : original);
        }
        Console.WriteLine($"Decoded {original.Length} samples; peak {original.Max(x => Math.Abs(x)):F6}");
    });
}
if (args.Length > 1 && args[1] == "--device")
{
    Check("WASAPI opens MP3 and player volume leaves Windows mixer untouched (no playback)", () => {
        using var service = new NAudioPlaybackService(new TestLogger());
        service.SetVolume(0.5);
        service.OpenAsync(new Track { FilePath = args[0], Title = "Audio regression test" }).GetAwaiter().GetResult();
        if (service.Snapshot.ErrorMessage is not null) throw new Exception(service.Snapshot.ErrorMessage);
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var endpointVolume = device.AudioEndpointVolume.MasterVolumeLevelScalar;
        var sessionVolume = device.AudioSessionManager.SimpleAudioVolume;
        var level = sessionVolume.Volume;
        foreach (var volume in new[] { 0d, 0.25, 1 }) {
            service.SetVolume(volume);
            Near(service.Snapshot.Volume, volume);
            Near(sessionVolume.Volume, level);
            Near(device.AudioEndpointVolume.MasterVolumeLevelScalar, endpointVolume);
        }
        service.PreparePaused(TimeSpan.FromSeconds(10));
        if (service.Snapshot.ErrorMessage is not null) throw new Exception(service.Snapshot.ErrorMessage);
    });
}
Console.WriteLine($"Failures: {failures}");
return failures == 0 ? 0 : 1;

sealed class Samples(float[] data, int channels = 2, int sampleRate = 48000) : ISampleProvider
{
    private int position;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
    public int Read(float[] buffer, int offset, int count)
    {
        var read = Math.Min(count, data.Length - position);
        Array.Copy(data, position, buffer, offset, read);
        position += read;
        return read;
    }
}

sealed class TestLogger : IAppLogger
{
    public void Info(string message) { }
    public void Warning(string message) => Console.WriteLine(message);
    public void Error(string message, Exception? exception = null) => Console.WriteLine($"{message}: {exception?.Message}");
}

sealed class FakeProcessAudioSource(int processId) : IProcessAudioSource
{
    public int ProcessId { get; } = processId;
    public ProcessAudioAnalyzer? Analyzer { get; init; }
    public bool Disposed { get; private set; }
    public WaveFormat Format { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    public event Action<float[], int>? SamplesAvailable;
    public event Action<Exception>? Faulted;
    public void Start() { }
    public void Push(float[] samples) { if (!Disposed) SamplesAvailable?.Invoke(samples, samples.Length); }
    public void Fault(Exception error) => Faulted?.Invoke(error);
    public void Dispose() => Disposed = true;
}
