using CadenceStudio.App.Services;

// AV2.1: the visualizer frame-rate limit (30/60/120 FPS) must govern how often bar motion is
// rendered, independently of how often spectrum frames arrive, and never exceed the display.

var failures = 0;
var checks = 0;

void Check(string name, Action test)
{
    checks++;
    try
    {
        test();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {exception.Message}");
    }
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

// Simulates display (composition) ticks at a refresh rate with +/-jitterMs, for `seconds`.
static int RenderedFrames(VisualizerFramePacer pacer, double refreshHz, double seconds, double jitterMs = 0.4, int seed = 7)
{
    var random = new Random(seed);
    var period = 1000.0 / refreshHz;
    var frames = 0;
    for (var tick = 1; tick * period <= seconds * 1000.0; tick++)
    {
        var ms = tick * period + (random.NextDouble() * 2 - 1) * jitterMs;
        if (pacer.ShouldRender(TimeSpan.FromMilliseconds(ms)))
            frames++;
    }
    return frames;
}

foreach (var refresh in new[] { 60.0, 119.0, 144.0, 240.0 })
foreach (var limit in new[] { 30, 60, 120 })
{
    var expected = Math.Min(limit, refresh);
    Check($"Pacer renders min(limit, display) FPS: limit {limit} on {refresh} Hz", () =>
    {
        var fps = RenderedFrames(new VisualizerFramePacer(limit), refresh, 10) / 10.0;
        Require(Math.Abs(fps - expected) <= expected * 0.03 + 0.5, $"rendered {fps:F1} FPS, expected {expected:F1}");
    });
}

Check("Pacer: 30 FPS on 60 Hz renders every second tick, evenly", () =>
{
    var pacer = new VisualizerFramePacer(30);
    var pattern = new List<bool>();
    for (var tick = 1; tick <= 12; tick++)
        pattern.Add(pacer.ShouldRender(TimeSpan.FromMilliseconds(tick * 1000.0 / 60)));
    for (var i = 2; i < pattern.Count; i++)
        Require(pattern[i] == pattern[i - 2] && pattern[i] != pattern[i - 1], string.Join(",", pattern));
});

Check("Pacer: invalid limits fall back to 60 FPS", () =>
{
    foreach (var bad in new[] { 0, -1, 45, 1000 })
        Require(new VisualizerFramePacer(bad).FrameRateLimit == 60, $"limit {bad}");
});

Check("Pacer: live limit change takes effect immediately", () =>
{
    var pacer = new VisualizerFramePacer(120);
    var first = RenderedFrames(pacer, 240, 5);
    pacer.SetLimit(30);
    var random = new Random(3);
    var frames = 0;
    for (var tick = 1; tick <= 240 * 5; tick++)
        if (pacer.ShouldRender(TimeSpan.FromMilliseconds(5000 + tick * 1000.0 / 240 + random.NextDouble() * 0.4)))
            frames++;
    Require(Math.Abs(first / 5.0 - 120) <= 4, $"before change {first / 5.0:F1}");
    Require(Math.Abs(frames / 5.0 - 30) <= 1.5, $"after change {frames / 5.0:F1}");
});

Check("Pacer: a stalled UI thread resumes without a catch-up burst", () =>
{
    var pacer = new VisualizerFramePacer(60);
    for (var tick = 1; tick <= 60; tick++)
        pacer.ShouldRender(TimeSpan.FromMilliseconds(tick * 1000.0 / 60));
    // 500 ms stall, then normal ticks: only one frame per tick, never several back-to-back owed frames.
    var burst = 0;
    for (var tick = 1; tick <= 10; tick++)
        if (pacer.ShouldRender(TimeSpan.FromMilliseconds(1500 + tick * 1000.0 / 60)))
            burst++;
    Require(burst <= 10, $"{burst}");
    Require(!pacer.ShouldRender(TimeSpan.FromMilliseconds(1500 + 10 * 1000.0 / 60 + 1)), "rendered twice within one interval");
});

Check("Pacer: repeated callbacks for the same composition time render once", () =>
{
    var pacer = new VisualizerFramePacer(60);
    var t = TimeSpan.FromMilliseconds(500);
    Require(pacer.ShouldRender(t), "first");
    Require(!pacer.ShouldRender(t), "duplicate");
});

// Bar motion is time-based so its speed does not depend on the frame-rate limit.
const double reference = VisualizerBarMotion.ReferenceFrameSeconds;

Check("Motion: one reference frame reproduces the v1.7 per-frame attack (0.72)", () =>
{
    var level = VisualizerBarMotion.Step(0.2, 1.0, reference, 0.82);
    Require(Math.Abs(level - (0.2 + 0.8 * 0.72)) < 1e-9, $"{level}");
});

// V1.8 (B-11B): falling is a constant rate (the display is logarithmic, so this is a constant dB/s release).
// Default Decay 0.82 falls full scale in 0.15 s, so a stopped sound reaches 20 % within the 150 ms T2 budget
// and silence reaches exactly zero within the 300 ms P2 budget. Higher Decay settings remain slower.
Check("Motion: falling is a constant rate; default Decay falls full scale in 0.15 s", () =>
{
    var level = VisualizerBarMotion.Step(0.8, 0.0, reference, 0.82);
    Require(Math.Abs(level - (0.8 - reference / 0.15)) < 1e-9, $"{level}");
    Require(Math.Abs(VisualizerBarMotion.FullScaleFallSeconds(0.82) - 0.15) < 1e-12, "default fall time");
});

Check("Motion: the Decay setting keeps its meaning (higher is slower)", () =>
{
    var previous = 0.0;
    foreach (var decay in new[] { 0.55, 0.7, 0.82, 0.9, 0.96 })
    {
        var seconds = VisualizerBarMotion.FullScaleFallSeconds(decay);
        Require(seconds > previous, $"decay {decay}: {seconds}");
        previous = seconds;
    }
});

Check("Motion: at default Decay a full bar reaches exactly zero within 300 ms of silence", () =>
{
    var level = 1.0;
    var elapsed = 0.0;
    while (level > 0 && elapsed < 1)
    {
        level = VisualizerBarMotion.Step(level, 0.0, 1.0 / 60, 0.82);
        elapsed += 1.0 / 60;
    }
    Require(level == 0.0 && elapsed <= 0.300 + 1e-9, $"{elapsed * 1000:F0} ms");
});

foreach (var steps in new[] { 2, 4, 5 })
{
    Check($"Motion: {steps} small steps equal one reference step (rise and fall)", () =>
    {
        double rise = 0.1, fall = 0.9;
        for (var i = 0; i < steps; i++)
        {
            rise = VisualizerBarMotion.Step(rise, 0.9, reference / steps, 0.82);
            fall = VisualizerBarMotion.Step(fall, 0.1, reference / steps, 0.82);
        }
        Require(Math.Abs(rise - VisualizerBarMotion.Step(0.1, 0.9, reference, 0.82)) < 1e-9, $"rise {rise}");
        Require(Math.Abs(fall - VisualizerBarMotion.Step(0.9, 0.1, reference, 0.82)) < 1e-9, $"fall {fall}");
    });
}

Check("Motion: falling bars never undershoot the target", () =>
{
    var level = 0.9;
    for (var i = 0; i < 200; i++)
    {
        level = VisualizerBarMotion.Step(level, 0.4, 1.0 / 120, 0.5);
        Require(level >= 0.4 - 1e-12, $"{level}");
    }
});

Check("Motion: silence settles to exactly zero", () =>
{
    var level = 1.0;
    for (var i = 0; i < 600; i++)
        level = VisualizerBarMotion.Step(level, 0.0, 1.0 / 60, 0.82);
    Require(level == 0.0, $"{level}");
});

Check("Motion: a long stall does not jump further than a bounded step", () =>
{
    var level = VisualizerBarMotion.Step(0.0, 1.0, 5.0, 0.82);
    var bounded = VisualizerBarMotion.Step(0.0, 1.0, VisualizerBarMotion.MaxStepSeconds, 0.82);
    Require(Math.Abs(level - bounded) < 1e-12, $"{level} vs {bounded}");
});

Check("Motion: settled only when every bar has reached its target", () =>
{
    Require(VisualizerBarMotion.IsSettled([0, 0.5], [0f, 0.5f]), "levels equal targets");
    Require(!VisualizerBarMotion.IsSettled([0, 0.01], [0f, 0f]), "level above target");
    Require(!VisualizerBarMotion.IsSettled([0, 0], [0f, 0.2f]), "target above level");
});

Check("Motion: a constant target is reached exactly (rendering can stop while paused)", () =>
{
    double rise = 0.1, fall = 0.9;
    for (var i = 0; i < 240; i++)
    {
        rise = VisualizerBarMotion.Step(rise, 0.6, 1.0 / 60, 0.82);
        fall = VisualizerBarMotion.Step(fall, 0.3, 1.0 / 60, 0.82);
    }
    Require(rise == (double)0.6f || rise == 0.6, $"rise {rise}");
    Require(fall == 0.3, $"fall {fall}");
});

// Rendering cost: an effect on every bar element forces one offscreen pass per bar per frame (measured: the main
// window reached the screen only ~12-13 times per second at any limit). Each spectrum layer must carry its effect
// once, on the layer container, with unchanged parameters.
var barTemplate = new System.Text.RegularExpressions.Regex(
    "<DataTemplate DataType=\"\\{x:Type vm:VisualizerBarViewModel\\}\">.*?</DataTemplate>",
    System.Text.RegularExpressions.RegexOptions.Singleline);

foreach (var xamlFile in new[] { "src/CadenceStudio.App/MainWindow.xaml", "src/CadenceStudio.App/WindowVisualizerWindow.xaml" })
{
    Check($"Render cost: no per-bar effects in {Path.GetFileName(xamlFile)} bar templates", () =>
    {
        var xaml = File.ReadAllText(RepoFile(xamlFile));
        var offenders = barTemplate.Matches(xaml).Count(m => m.Value.Contains(".Effect>", StringComparison.Ordinal));
        Require(offenders == 0, $"{offenders} bar template(s) still apply an effect per bar");
    });
}

Check("Render cost: the five spectrum layer effects are preserved on their layer containers", () =>
{
    var xaml = File.ReadAllText(RepoFile("src/CadenceStudio.App/MainWindow.xaml"));
    var compact = System.Text.RegularExpressions.Regex.Replace(xaml, "\\s+", " ");
    foreach (var effect in new[]
             {
                 "<ItemsControl.Effect><BlurEffect Radius=\"8\" /></ItemsControl.Effect>",
                 "<ItemsControl.Effect><DropShadowEffect Color=\"#AA00FFFF\" BlurRadius=\"12\" ShadowDepth=\"0\" Opacity=\"0.72\" /></ItemsControl.Effect>",
                 "<ItemsControl.Effect><BlurEffect Radius=\"4\" /></ItemsControl.Effect>",
                 "<ItemsControl.Effect><DropShadowEffect Color=\"#AA00FFFF\" BlurRadius=\"11\" ShadowDepth=\"0\" Opacity=\"0.70\" /></ItemsControl.Effect>",
                 "<ItemsControl.Effect><BlurEffect Radius=\"1.5\" /></ItemsControl.Effect>"
             })
    {
        Require(compact.Contains(effect, StringComparison.Ordinal), $"missing layer effect {effect}");
    }
});

Check("Render cost: main-bar centre ticks are kept, outside the glowing bar layer", () =>
{
    var xaml = File.ReadAllText(RepoFile("src/CadenceStudio.App/MainWindow.xaml"));
    Require(xaml.Contains("x:Name=\"ExpandedVisualizerBarTicks\"", StringComparison.Ordinal), "tick layer missing");
    var tick = "<Border Grid.RowSpan=\"2\" Height=\"2\" VerticalAlignment=\"Center\" Background=\"#CCFFFFFF\" CornerRadius=\"1\" Opacity=\"0.38\" />";
    Require(xaml.Contains(tick, StringComparison.Ordinal), "tick element changed");
});

// --- Expanded bar geometry (AV2.3): the display mapping must use the space each bar can actually draw in. ---

static double[] ExpandedCeilings(string xaml)
{
    // MaxHeight of every element bound to ExpandedHeight, in document order.
    return System.Text.RegularExpressions.Regex
        .Matches(xaml, "Height=\"\\{Binding ExpandedHeight\\}\" MaxHeight=\"(\\d+(?:\\.\\d+)?)\"")
        .Select(m => double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
        .ToArray();
}

Check("Expanded geometry: the mapping ceiling is the drawable ceiling of the main and mirrored bars", () =>
{
    var ceilings = ExpandedCeilings(File.ReadAllText(RepoFile("src/CadenceStudio.App/MainWindow.xaml")));
    Require(ceilings.Length == 5, $"expected 5 ExpandedHeight bindings, found {ceilings.Length}");
    Require(ceilings.Max() == VisualizerBarGeometry.ExpandedBarCeiling,
        $"XAML ceiling {ceilings.Max()} != mapping ceiling {VisualizerBarGeometry.ExpandedBarCeiling}");
});

Check("Expanded geometry: full level reaches, and never exceeds, the space available to a bar", () =>
{
    // availableHeight is the bars control height - 4 (MainWindow layout spans 80..240 across window sizes).
    for (var available = 80d; available <= 240d; available += 4)
    {
        var maximum = VisualizerBarGeometry.ExpandedMaximum(available);
        var halfRow = (available + 4) / 2;
        Require(maximum <= VisualizerBarGeometry.ExpandedBarCeiling, $"{available}: maximum {maximum} above ceiling");
        Require(maximum <= halfRow, $"{available}: maximum {maximum} exceeds the {halfRow} px half-row");
        Require(Math.Abs(VisualizerBarGeometry.ExpandedHeight(1, maximum) - maximum) < 1e-9, $"{available}: full level is not the maximum");
    }
});

Check("Expanded geometry: dense levels stay distinguishable instead of clipping to one wall", () =>
{
    foreach (var available in new[] { 80d, 106d, 154d, 188d, 240d })
    {
        var maximum = VisualizerBarGeometry.ExpandedMaximum(available);
        var previous = -1d;
        foreach (var level in new[] { 0.4, 0.55, 0.7, 0.85, 1.0 })
        {
            var height = VisualizerBarGeometry.ExpandedHeight(level, maximum);
            Require(height <= VisualizerBarGeometry.ExpandedBarCeiling + 1e-9, $"{available}/{level}: {height} would be clipped by MaxHeight");
            Require(height > previous + 2, $"{available}/{level}: {height} not distinguishable from {previous}");
            previous = height;
        }
    }
});

Check("Expanded geometry: silence and invalid levels keep the existing floor", () =>
{
    var maximum = VisualizerBarGeometry.ExpandedMaximum(188);
    Require(VisualizerBarGeometry.ExpandedHeight(0, maximum) == VisualizerBarGeometry.ExpandedBarFloor, "silence floor changed");
    Require(VisualizerBarGeometry.ExpandedHeight(-1, maximum) == VisualizerBarGeometry.ExpandedBarFloor, "negative level below floor");
    Require(VisualizerBarGeometry.ExpandedHeight(double.NaN, maximum) == VisualizerBarGeometry.ExpandedBarFloor, "NaN level not floored");
    Require(VisualizerBarGeometry.ExpandedHeight(3, maximum) == maximum, "over-range level not capped");
    Require(VisualizerBarGeometry.ExpandedBarFloor == 8, "floor must stay 8 px");
});

Check("Expanded geometry: every view-model writer of ExpandedHeight uses the shared geometry", () =>
{
    foreach (var file in new[] { "src/CadenceStudio.App/ViewModels/MainWindowViewModel.Visualizer.cs",
                                 "src/CadenceStudio.App/ViewModels/MainWindowViewModel.VisualizerPacing.cs" })
    {
        var source = File.ReadAllText(RepoFile(file));
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(source, @"ExpandedHeight = ([^;]+);"))
        {
            var rhs = m.Groups[1].Value.Trim();
            Require(rhs.StartsWith("VisualizerBarGeometry.", StringComparison.Ordinal) || rhs == "VisualizerBarGeometry.ExpandedBarFloor",
                $"{file}: ExpandedHeight = {rhs}");
        }
        Require(!source.Contains("_expandedVisualizerMaxBarHeight - 8", StringComparison.Ordinal), $"{file}: ad-hoc expanded range");
    }
});

// --- Detached window geometry (AV2.3): the window visualizer has its own 230 px stage. ---

Check("Detached geometry: full level fills the stage and silence keeps the floor", () =>
{
    const double stage = 230;
    Require(VisualizerBarGeometry.StageHeight(1, stage) == stage, "full level does not reach the stage height");
    Require(VisualizerBarGeometry.StageHeight(0, stage) == VisualizerBarGeometry.ExpandedBarFloor, "silence floor changed");
    Require(VisualizerBarGeometry.StageHeight(double.NaN, stage) == VisualizerBarGeometry.ExpandedBarFloor, "NaN level not floored");
    Require(VisualizerBarGeometry.StageHeight(-1, stage) == VisualizerBarGeometry.ExpandedBarFloor, "negative level below floor");
    Require(VisualizerBarGeometry.StageHeight(3, stage) == stage, "over-range level not capped");
    var previous = -1d;
    foreach (var level in new[] { 0.1, 0.25, 0.4, 0.55, 0.7, 0.85, 1.0 })
    {
        var height = VisualizerBarGeometry.StageHeight(level, stage);
        Require(height > previous + 10, $"{level}: {height} not distinguishable from {previous}");
        previous = height;
    }
});

Check("Detached geometry: the detached stage is independent of the main window's bar ceiling", () =>
{
    // A dense passage (level 0.6) must use well over a third of the detached stage.
    Require(VisualizerBarGeometry.StageHeight(0.6, 230) > 230 * 0.5, "dense passage compressed in the detached stage");
    Require(VisualizerBarGeometry.StageHeight(1, 230) > VisualizerBarGeometry.ExpandedBarCeiling, "detached stage limited by main ceiling");
});

Check("Detached window: each bar layer maps Level onto its own layer height", () =>
{
    // Glow and bars share the 230 px stage above the horizon; the reflection layer is 170 px tall (then flipped and
    // scaled by -0.68). A layer mapped to a taller stage than its own is clipped to a flat wall below full level.
    var xaml = File.ReadAllText(RepoFile("src/CadenceStudio.App/WindowVisualizerWindow.xaml"));
    Require(!xaml.Contains("{Binding ExpandedHeight}", StringComparison.Ordinal), "detached window still uses the main-window mapping");
    var layers = System.Text.RegularExpressions.Regex.Matches(xaml,
        "<ItemsControl Grid\\.Row=\"\\d\" ItemsSource=\"\\{Binding VisualizerBars\\}\" VerticalAlignment=\"(?:Top|Bottom)\" Height=\"(\\d+)\"" +
        "(?:(?!</ItemsControl>).)*?Height=\"\\{Binding Level, Converter=\\{StaticResource VisualizerStageHeightConverter\\}, ConverterParameter=(\\d+)\\}\"",
        System.Text.RegularExpressions.RegexOptions.Singleline);
    Require(layers.Count == 3, $"expected 3 detached bar layers bound through the stage converter, found {layers.Count}");
    var heights = new List<string>();
    foreach (System.Text.RegularExpressions.Match m in layers)
    {
        heights.Add(m.Groups[1].Value);
        Require(m.Groups[1].Value == m.Groups[2].Value, $"layer {m.Groups[1].Value} px is mapped onto a {m.Groups[2].Value} px stage");
    }
    Require(string.Join(",", heights) == "230,230,170", $"detached layer heights changed: {string.Join(",", heights)}");
});

Check("Detached window: no layer clips below full level", () =>
{
    var xaml = File.ReadAllText(RepoFile("src/CadenceStudio.App/WindowVisualizerWindow.xaml"));
    var layers = System.Text.RegularExpressions.Regex.Matches(xaml,
        "<ItemsControl Grid\\.Row=\"\\d\" ItemsSource=\"\\{Binding VisualizerBars\\}\" VerticalAlignment=\"(?:Top|Bottom)\" Height=\"(\\d+)\"" +
        "(?:(?!</ItemsControl>).)*?ConverterParameter=(\\d+)\\}", System.Text.RegularExpressions.RegexOptions.Singleline);
    Require(layers.Count == 3, $"expected 3 detached bar layers, found {layers.Count}");
    foreach (System.Text.RegularExpressions.Match m in layers)
    {
        var layer = double.Parse(m.Groups[1].Value);
        var stage = double.Parse(m.Groups[2].Value);
        foreach (var level in new[] { 0.5, 0.75, 0.9, 0.99 })
            Require(VisualizerBarGeometry.StageHeight(level, stage) < layer, $"level {level} clipped in the {layer} px layer (stage {stage})");
    }
});

Check("Detached window: the stage converter delegates to the shared geometry and is registered", () =>
{
    var converter = File.ReadAllText(RepoFile("src/CadenceStudio.App/Converters/VisualizerStageHeightConverter.cs"));
    Require(converter.Contains("VisualizerBarGeometry.StageHeight(", StringComparison.Ordinal), "converter does not use the shared geometry");
    var app = File.ReadAllText(RepoFile("src/CadenceStudio.App/App.xaml"));
    Require(app.Contains("<converters:VisualizerStageHeightConverter x:Key=\"VisualizerStageHeightConverter\" />", StringComparison.Ordinal),
        "converter not registered in App.xaml");
});

// --- Window visualizer focus contract (AV2.2): opening on other displays must not take focus. ---

Check("Window visualizer focus: display mirrors are shown without activation", () =>
{
    var source = File.ReadAllText(RepoFile("src/CadenceStudio.App/WindowVisualizerWindow.xaml.cs"));
    var creations = System.Text.RegularExpressions.Regex.Matches(source, @"new WindowVisualizerWindow\(([^;]*?)\)\s*(\{[^}]*\})?\s*;");
    Require(creations.Count == 1, $"expected one display-mirror creation, found {creations.Count}");
    var initializer = creations[0].Groups[2].Value;
    Require(System.Text.RegularExpressions.Regex.IsMatch(initializer, @"ShowActivated\s*=\s*false"),
        "display mirrors use WPF's default ShowActivated=true and can take the foreground");
    Require(!System.Text.RegularExpressions.Regex.IsMatch(source, @"mirror\.(Activate|Focus)\(\)"), "display mirrors are explicitly activated");
});

Check("Window visualizer focus: auto-open shows the primary window without activation", () =>
{
    var source = File.ReadAllText(RepoFile("src/CadenceStudio.App/MainWindow.xaml.cs"));
    Require(source.Contains("new WindowVisualizerWindow(_viewModel) { ShowActivated = activate }", StringComparison.Ordinal), "primary activation flag changed");
    Require(System.Text.RegularExpressions.Regex.IsMatch(source, @"OnWindowVisualizerAutoOpenRequested[\s\S]*?ShowWindowVisualizer\(activate: false\)"),
        "auto-open no longer requests a non-activating window");
});

Check("B-11B presentation lead: terms are the measured analysis, motion, pacing and display delays", () =>
{
    var frame = 1024.0 / 48000; var tick = 1.0 / 120;
    var rise = VisualizerPresentationLead.RiseSeconds(0.25);
    // Rise to 25 % from the motion model: 0.72 attack per 1/23.4 s reference frame.
    Require(Math.Abs(rise - (1.0 / 23.4) * Math.Log(0.75) / Math.Log(0.28)) < 1e-9, "rise time");
    foreach (var limit in new[] { 30, 60, 120 })
    {
        var lead = VisualizerPresentationLead.Seconds(frame, limit, tick);
        var expected = frame + rise + Math.Max(1.0 / limit, tick) + 3 * tick;
        Require(Math.Abs(lead - Math.Min(0.1, expected)) < 1e-9, $"lead at {limit} FPS {lead}");
    }
    Require(VisualizerPresentationLead.Seconds(frame, 30, tick) > VisualizerPresentationLead.Seconds(frame, 120, tick), "lower limits need more lead");
});

Check("B-11B presentation lead: bounded, and implausible measurements fall back to defaults", () =>
{
    Require(VisualizerPresentationLead.Seconds(0.05, 30, 0.05) <= VisualizerPresentationLead.MaximumLeadSeconds, "lead must not exceed 100 ms");
    var fallback = VisualizerPresentationLead.Seconds(VisualizerPresentationLead.DefaultFrameSeconds, 60, VisualizerPresentationLead.DefaultCompositionSeconds);
    Require(Math.Abs(VisualizerPresentationLead.Seconds(double.NaN, 60, -1) - fallback) < 1e-9, "NaN/negative measurements use defaults");
    Require(VisualizerPresentationLead.Track(0.02, 5.0, 0.005, 0.05) == 0.02, "outlier ignored");
    Require(Math.Abs(VisualizerPresentationLead.Track(0.02, 0.03, 0.005, 0.05) - 0.021) < 1e-12, "EMA step");
});

Console.WriteLine($"Checks: {checks}  Failures: {failures}");
return failures == 0 ? 0 : 1;

static string RepoFile(string relative, [System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
    Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", relative));
