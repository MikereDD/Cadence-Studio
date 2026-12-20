using CadenceStudio.App.Services;

var failures = 0;

static TaskCompletionSource<bool> Gate() =>
    new(TaskCreationOptions.RunContinuationsAsynchronously);

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

async Task Check(string name, Func<Task> test)
{
    try
    {
        await test().WaitAsync(TimeSpan.FromSeconds(10));
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"FAIL {name}: {ex}");
    }
}

await Check("Pause calls are serialized", async () =>
{
    var queue = new AmazonPauseQueue();
    var entered = Gate();
    var release = Gate();
    var active = 0;
    var maximumActive = 0;

    var first = queue.EnqueueAsync(() => true, async () =>
    {
        active++;
        maximumActive = Math.Max(maximumActive, active);
        entered.TrySetResult(true);
        await release.Task;
        active--;
        return true;
    });

    await entered.Task;

    var second = queue.EnqueueAsync(() => true, () =>
    {
        active++;
        maximumActive = Math.Max(maximumActive, active);
        active--;
        return Task.FromResult<bool?>(true);
    });

    try
    {
        Require(maximumActive == 1,
            "Second request entered before first completed");
    }
    finally
    {
        release.TrySetResult(true);
    }

    Require(await first == true, "First request failed");
    Require(await second == true, "Second request failed");
    Require(maximumActive == 1, "Requests overlapped");
});

await Check("Obsolete queued generation is skipped", async () =>
{
    var queue = new AmazonPauseQueue();
    var entered = Gate();
    var release = Gate();
    var generation = 1;
    var obsoleteCalls = 0;

    var first = queue.EnqueueAsync(() => true, async () =>
    {
        entered.TrySetResult(true);
        await release.Task;
        return true;
    });

    await entered.Task;

    var obsolete = queue.EnqueueAsync(
        () => generation == 1,
        () =>
        {
            obsoleteCalls++;
            return Task.FromResult<bool?>(true);
        });

    generation = 2;

    var current = queue.EnqueueAsync(
        () => generation == 2,
        () => Task.FromResult<bool?>(true));

    release.TrySetResult(true);

    Require(await first == true, "First request failed");
    Require(await obsolete is null, "Stale request was not skipped");
    Require(obsoleteCalls == 0, "Obsolete browser action executed");
    Require(await current == true, "Current request did not run");
});

await Check("Exception cannot block the next request", async () =>
{
    var queue = new AmazonPauseQueue();

    var failed = queue.EnqueueAsync(
        () => true,
        () => Task.FromException<bool?>(
            new InvalidOperationException("Synthetic browser failure")));

    var recovered = queue.EnqueueAsync(
        () => true,
        () => Task.FromResult<bool?>(true));

    var caught = false;

    try
    {
        await failed;
    }
    catch (InvalidOperationException)
    {
        caught = true;
    }

    Require(caught, "Expected failure was not propagated");
    Require(await recovered == true, "Queue remained blocked");
});

await Check("Closing skips pending browser actions", async () =>
{
    var queue = new AmazonPauseQueue();
    var entered = Gate();
    var release = Gate();
    var closed = false;
    var afterCloseCalls = 0;

    var first = queue.EnqueueAsync(() => true, async () =>
    {
        entered.TrySetResult(true);
        await release.Task;
        return true;
    });

    await entered.Task;

    var pending = queue.EnqueueAsync(
        () => !closed,
        () =>
        {
            afterCloseCalls++;
            return Task.FromResult<bool?>(true);
        });

    closed = true;
    release.TrySetResult(true);

    await first;

    Require(await pending is null,
        "Pending request executed after closure");
    Require(afterCloseCalls == 0,
        "Browser action ran after closure");
});

await Check("Failed pause differs from skipped request", async () =>
{
    var queue = new AmazonPauseQueue();

    var failed = await queue.EnqueueAsync(
        () => true,
        () => Task.FromResult<bool?>(false));

    var skipped = await queue.EnqueueAsync(
        () => false,
        () => Task.FromResult<bool?>(true));

    Require(failed == false, "Real pause failure was hidden");
    Require(skipped is null, "Skipped request was reported as a failure");
});

var originCases = new
    (string Name, string? Url, bool Navigation, bool Playback)[]
{
    ("Music root", "https://music.amazon.com/", true, true),
    ("Music path", "https://music.amazon.com/albums/example", true, true),
    ("Music uppercase", "HTTPS://MUSIC.AMAZON.COM/", true, true),
    ("Explicit HTTPS port", "https://music.amazon.com:443/", true, true),
    ("Amazon authentication", "https://www.amazon.com/ap/signin", true, false),
    ("Amazon homepage", "https://www.amazon.com/", true, false),
    ("HTTP Music", "http://music.amazon.com/", false, false),
    ("HTTP authentication", "http://www.amazon.com/", false, false),
    ("Nonstandard port", "https://music.amazon.com:8443/", false, false),
    ("HTTPS on port 80", "https://music.amazon.com:80/", false, false),
    ("Username in URL", "https://user@music.amazon.com/", false, false),
    ("Credentials in URL", "https://user:pass@music.amazon.com/", false, false),
    ("Deceptive user information", "https://music.amazon.com@example.com/", false, false),
    ("Hostname suffix", "https://music.amazon.com.example.com/", false, false),
    ("Hostname prefix", "https://evil-music.amazon.com/", false, false),
    ("Nested subdomain", "https://evil.music.amazon.com/", false, false),
    ("Bare Amazon", "https://amazon.com/", false, false),
    ("Trailing hostname dot", "https://music.amazon.com./", false, false),
    ("Regional domain", "https://music.amazon.co.uk/", false, false),
    ("Unrelated website", "https://example.com/", false, false),
    ("IPv4 loopback", "https://127.0.0.1/", false, false),
    ("IPv6 loopback", "https://[::1]/", false, false),
    ("Relative path", "/ap/signin", false, false),
    ("Scheme relative", "//music.amazon.com/", false, false),
    ("File URI", "file:///C:/example.html", false, false),
    ("Data URI", "data:text/html,example", false, false),
    ("JavaScript URI", "javascript:void(0)", false, false),
    ("External protocol", "mailto:test@example.com", false, false),
    ("About blank", "about:blank", false, false),
    ("Malformed URI", "https://", false, false),
    ("Empty URI", "", false, false),
    ("Whitespace URI", "   ", false, false),
    ("Null URI", null, false, false)
};

foreach (var item in originCases)
{
    await Check($"Navigation policy: {item.Name}", () =>
    {
        Require(
            AmazonBrowserPolicy.IsAllowedNavigation(item.Url) ==
                item.Navigation,
            $"Unexpected navigation decision: {item.Name}");

        return Task.CompletedTask;
    });

    await Check($"Playback policy: {item.Name}", () =>
    {
        Require(
            AmazonBrowserPolicy.IsAllowedPlaybackOrigin(item.Url) ==
                item.Playback,
            $"Unexpected playback decision: {item.Name}");

        return Task.CompletedTask;
    });
}

var visualizerCases = new (string Name, bool Source, bool Audible, bool Enabled, bool AmazonEnabled, int? Pid, int? Expected)[]
{
    ("Amazon audible source with visualizer on analyses its browser", true, true, true, true, 4242, 4242),
    ("Paused or muted Amazon (inaudible) stops analysis", true, false, true, true, 4242, null),
    ("Local playback as source never analyses Amazon", false, true, true, true, 4242, null),
    ("Visualizer disabled never analyses", true, true, false, true, 4242, null),
    ("Unavailable browser (no process) stops analysis", true, true, true, true, null, null),
    ("Invalid process id stops analysis", true, true, true, true, 0, null),
    ("Restarted browser targets its new process", true, true, true, true, 5151, 5151),
    ("Amazon visualization preference off never analyses", true, true, true, false, 4242, null),
    ("Master visualizer off overrides the Amazon preference", true, true, false, true, 4242, null),
    ("Both switches off never analyses", true, true, false, false, 4242, null),
};
foreach (var item in visualizerCases)
{
    await Check($"Amazon visualizer policy: {item.Name}", () =>
    {
        Require(AmazonVisualizerPolicy.TargetProcess(item.Source, item.Audible, item.Enabled, item.AmazonEnabled, item.Pid) == item.Expected,
            $"expected {item.Expected?.ToString() ?? "none"}");
        return Task.CompletedTask;
    });
}

var noticeCases = new (string Name, bool Source, bool AmazonEnabled, bool Expected)[]
{
    ("Amazon source with the preference off explains why the spectrum is idle", true, false, true),
    ("Amazon source with the preference on shows no notice", true, true, false),
    ("Local source never shows the Amazon notice", false, false, false),
};
foreach (var item in noticeCases)
{
    await Check($"Amazon visualizer notice: {item.Name}", () =>
    {
        var notice = AmazonVisualizerPolicy.DisabledNotice(item.Source, item.AmazonEnabled);
        Require((notice is not null) == item.Expected, $"notice '{notice}'");
        Require(notice is null || notice.Contains("Amazon Music"), "notice names Amazon Music");
        return Task.CompletedTask;
    });
}


// V1.8 B-11B: spectrum clearing respects playback ownership. A small model of the view model's display state driven
// only by the production policy functions: frames set the bars; clears zero them.
await Check("B-11B ownership: repeated paused-local position updates during Amazon playback never clear the Amazon spectrum", async () =>
{
    await Task.CompletedTask;
    var m = new SpectrumOwnershipModel { AmazonIsSource = true, AmazonRunning = true, LocalPlaying = false };
    for (var tick = 0; tick < 240; tick++) // 60 s of 250 ms local position updates, with Amazon frames in between
    {
        m.AmazonFrame();
        m.LocalSnapshot(playing: false);
        Require(m.Showing, $"Amazon spectrum cleared by paused-local update {tick}");
    }
    Require(m.Clears == 0, $"{m.Clears} clears during Amazon playback");
    m.LocalSnapshot(playing: false, stopped: true);
    Require(m.Showing && m.Clears == 0, "a stopped local track must not clear the Amazon spectrum");
});

await Check("B-11B ownership: local to Amazon hand-over keeps the Amazon spectrum", async () =>
{
    await Task.CompletedTask;
    var m = new SpectrumOwnershipModel { LocalPlaying = true };
    m.LocalFrame(); Require(m.Showing, "local frame");
    m.SetSource(amazon: true);                     // Amazon takes playback...
    m.LocalSnapshot(playing: false);               // ...and local is paused (its snapshot arrives)
    m.AmazonStart(); m.AmazonFrame();
    for (var i = 0; i < 8; i++) { m.LocalSnapshot(playing: false); m.AmazonFrame(); }
    Require(m.Showing, "Amazon spectrum must be shown after the hand-over");
    Require(m.ClearsAfterFirstAmazonFrame == 0, "no clear after Amazon frames start");
});

await Check("B-11B ownership: Amazon to local hand-over clears Amazon bars, then local owns the spectrum", async () =>
{
    await Task.CompletedTask;
    var m = new SpectrumOwnershipModel { AmazonIsSource = true, AmazonRunning = true };
    m.AmazonFrame();
    m.SetSource(amazon: false);   // user plays a local track: Amazon analysis stops before local is playing
    m.AmazonStop();
    Require(!m.Showing, "stale Amazon bars must be cleared when Amazon stops and local is not yet playing");
    m.LocalSnapshot(playing: true); m.LocalFrame();
    Require(m.Showing, "local frames shown");
    m.LocalSnapshot(playing: true);
    Require(m.Showing, "playing local updates never clear");
});

await Check("B-11B ownership: the active source stopping clears the spectrum", async () =>
{
    await Task.CompletedTask;
    var local = new SpectrumOwnershipModel { LocalPlaying = true };
    local.LocalFrame(); local.LocalSnapshot(playing: false);
    Require(!local.Showing, "local pause must clear the local spectrum");
    local.LocalFrame(); local.LocalSnapshot(playing: false, stopped: true);
    Require(!local.Showing, "local stop must clear the local spectrum");

    var amazon = new SpectrumOwnershipModel { AmazonIsSource = true, AmazonRunning = true };
    amazon.AmazonFrame(); amazon.AmazonStop();
    Require(!amazon.Showing, "Amazon pause/mute/stop must clear the Amazon spectrum");

    var both = new SpectrumOwnershipModel { AmazonIsSource = false, AmazonRunning = true, LocalPlaying = true };
    both.LocalFrame(); both.AmazonStop();
    Require(both.Showing, "Amazon analysis stopping must not clear a playing local spectrum");
});

await Check("B-11B ownership: the view model routes both clear paths through the policy", async () =>
{
    await Task.CompletedTask;
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    var vm = File.ReadAllText(Path.Combine(root, "src", "CadenceStudio.App", "ViewModels", "MainWindowViewModel.cs"));
    var amazon = File.ReadAllText(Path.Combine(root, "src", "CadenceStudio.App", "ViewModels", "MainWindowViewModel.AmazonVisualizer.cs"));
    Require(vm.Contains("AmazonVisualizerPolicy.LocalSnapshotClearsSpectrum(_amazonOwnsMediaKeys, snapshot.State == PlaybackState.Playing)", StringComparison.Ordinal),
        "local snapshot clear is not routed through LocalSnapshotClearsSpectrum");
    Require(!vm.Contains("if (snapshot.State != PlaybackState.Playing)\r\n        {\r\n            ResetVisualizerBars();", StringComparison.Ordinal) &&
            !vm.Contains("if (snapshot.State != PlaybackState.Playing)\n        {\n            ResetVisualizerBars();", StringComparison.Ordinal),
        "unconditional local clear is back");
    Require(amazon.Contains("AmazonVisualizerPolicy.AmazonStopClearsSpectrum(", StringComparison.Ordinal), "Amazon stop clear is not routed through the policy");
});

// V1.8 B-11B cand-06: capture grace for transient audible-signal drops. CaptureModel mirrors the view model's
// UpdateAmazonAudio / ReevaluateAmazonVisualizer / grace-tick decisions using the production policy and grace class.
await Check("B-11B grace: a signal flicker shorter than 1.5 s keeps capture running (no stop/restart)", async () =>
{
    await Task.CompletedTask;
    var m = CaptureModel.Playing();
    foreach (var gapMs in new[] { 70, 315, 582, 996, 1384 }) // observed start-up flicker durations
    {
        m.Signal(false); m.Advance(gapMs); m.Signal(true); m.Advance(2000);
    }
    Require(m.Starts == 1 && m.Stops == 0, $"starts {m.Starts}, stops {m.Stops}");
    Require(m.Showing, "bars still owned by Amazon");
});

await Check("B-11B grace: an Amazon-page pause stops capture at 1.5 s and the bars never hold a stale frame", async () =>
{
    await Task.CompletedTask;
    var m = CaptureModel.Playing();
    m.Signal(false);
    m.Advance(99); Require(!m.FedSilence, "silence fed before the 100 ms stale limit");
    m.Advance(26); Require(m.FedSilence, "no frames for >100 ms must feed silence (natural decay, no held frame)");
    Require(m.Running, "capture retained during grace");
    m.Advance(1400);
    Require(!m.Running && m.Stops == 1 && !m.Showing, "capture must stop and clear once grace expires");
    m.Advance(5000); Require(m.Stops == 1 && m.Starts == 1, "no retention or restart afterwards");
});

await Check("B-11B grace: mute and browser unavailability stop capture immediately", async () =>
{
    await Task.CompletedTask;
    var mute = CaptureModel.Playing(); mute.Signal(false, deliberate: true);
    Require(!mute.Running && !mute.Showing, "mute must stop and clear at once");
    var gone = CaptureModel.Playing(); gone.BrowserClosed();
    Require(!gone.Running && !gone.Showing, "browser closure must stop and clear at once");
});

await Check("B-11B grace: a pause from Cadence's own Amazon transport stops capture immediately", async () =>
{
    await Task.CompletedTask;
    var m = CaptureModel.Playing(); m.CadencePause(); m.Advance(300); m.Signal(false);
    Require(!m.Running && !m.Showing, "explicit Cadence pause must not get the grace period");
    m.Signal(true); m.Advance(2500); m.Signal(false);
    Require(m.Running, "a later unexplained drop (explicit window expired) gets the grace period again");
});

await Check("B-11B grace: visualization off, visualizer off and source change during grace stop immediately", async () =>
{
    await Task.CompletedTask;
    foreach (var act in new Action<CaptureModel>[] { x => x.SetAmazonVisualization(false), x => x.SetVisualizer(false), x => x.SetSource(false) })
    {
        var m = CaptureModel.Playing(); m.Signal(false); m.Advance(200);
        Require(m.Running, "in grace");
        act(m);
        Require(!m.Running, "capture retained after the target became invalid");
    }
});

await Check("B-11B grace: the view model wires grace, stale-frame silence and deliberate-silence routing", async () =>
{
    await Task.CompletedTask;
    var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
    var amazon = File.ReadAllText(Path.Combine(root, "src", "CadenceStudio.App", "ViewModels", "MainWindowViewModel.AmazonVisualizer.cs"));
    var window = File.ReadAllText(Path.Combine(root, "src", "CadenceStudio.App", "MainWindow.xaml.cs"));
    var transport = File.ReadAllText(Path.Combine(root, "src", "CadenceStudio.App", "Views", "AmazonMusicView.NowPlaying.cs"));
    Require(amazon.Contains("_amazonCaptureGrace.IsActive(_amazonGraceClock.Elapsed)", StringComparison.Ordinal) &&
            amazon.Contains("amazonAudible: true", StringComparison.Ordinal), "grace retention branch missing");
    Require(amazon.Contains("AmazonCaptureGrace.FrameIsStale(_lastAmazonFrameAt, now)", StringComparison.Ordinal), "stale-frame silence missing");
    Require(amazon.Contains("AmazonVisualizerPolicy.AmazonStopClearsSpectrum(", StringComparison.Ordinal), "ownership clear policy lost");
    Require(window.Contains("explicitStop: !audible && AmazonMusicWorkspace.LastSilenceWasDeliberate", StringComparison.Ordinal), "deliberate silence not routed");
    Require(transport.Contains("ExplicitPauseRequested?.Invoke", StringComparison.Ordinal), "Cadence transport pause not signalled");
});

Console.WriteLine($"Failures: {failures}");
return failures == 0 ? 0 : 1;

sealed class SpectrumOwnershipModel
{
    public bool AmazonIsSource { get; set; }
    public bool AmazonRunning { get; set; }
    public bool LocalPlaying { get; set; }
    public bool Showing { get; private set; }
    public int Clears { get; private set; }
    public int ClearsAfterFirstAmazonFrame { get; private set; }
    private bool _amazonFrameSeen;

    // ApplyVisualizerFrame gates: Amazon frames need Amazon as source and running; local frames need local playing.
    public void AmazonFrame() { if (AmazonIsSource && AmazonRunning) { Showing = true; _amazonFrameSeen = true; } }
    public void LocalFrame() { if (LocalPlaying) Showing = true; }
    public void SetSource(bool amazon) => AmazonIsSource = amazon;
    public void AmazonStart() => AmazonRunning = true;

    public void LocalSnapshot(bool playing, bool stopped = false)
    {
        LocalPlaying = playing;
        if (AmazonVisualizerPolicy.LocalSnapshotClearsSpectrum(AmazonIsSource, playing)) Clear();
    }

    public void AmazonStop()
    {
        AmazonRunning = false;
        if (AmazonVisualizerPolicy.AmazonStopClearsSpectrum(LocalPlaying)) Clear();
    }

    private void Clear()
    {
        Showing = false; Clears++;
        if (_amazonFrameSeen) ClearsAfterFirstAmazonFrame++;
    }
}

sealed class CaptureModel
{
    public bool Owns = true, Audible = true, Visualizer = true, AmazonViz = true; public int? Pid = 4242;
    public bool Running, Showing, FedSilence; public int Starts, Stops;
    private readonly AmazonCaptureGrace _grace = new();
    private TimeSpan _now, _lastFrame; private bool _framesFlow = true;

    public static CaptureModel Playing() { var m = new CaptureModel(); m.Reevaluate(); m.Frame(); return m; }

    private void Frame() { if (Running && Owns) { Showing = true; _lastFrame = _now; FedSilence = false; } }

    public void Signal(bool audible, bool deliberate = false) => Update(Pid, audible, deliberate);
    public void BrowserClosed() => Update(null, false, false);
    public void CadencePause() { if (Audible) _grace.NoteExplicitPause(_now); }
    public void SetAmazonVisualization(bool on) { AmazonViz = on; Reevaluate(); }
    public void SetVisualizer(bool on) { Visualizer = on; Reevaluate(); }
    public void SetSource(bool amazon) { Owns = amazon; Reevaluate(); }

    private void Update(int? pid, bool audible, bool deliberate)
    {
        var was = Audible; var changed = pid != Pid; Pid = pid; Audible = audible;
        _framesFlow = audible; // a real silence: the loopback delivers nothing (worst case for stale frames)
        var started = _grace.OnAudibleChanged(was, audible, deliberate || changed || pid is null, _now);
        if (started && !Running) _grace.Cancel();
        if (started) _lastFrame = _now;
        Reevaluate();
    }

    private void Reevaluate()
    {
        var target = AmazonVisualizerPolicy.TargetProcess(Owns, Audible, Visualizer, AmazonViz, Pid);
        if (target is not null) { if (!Running) { Running = true; Starts++; } }
        else if (Running && _grace.IsActive(_now) && AmazonVisualizerPolicy.TargetProcess(Owns, true, Visualizer, AmazonViz, Pid) is not null) { }
        else if (Running)
        {
            _grace.Cancel(); Running = false; Stops++;
            if (AmazonVisualizerPolicy.AmazonStopClearsSpectrum(localPlaying: false)) Showing = false;
        }
    }

    public void Advance(int ms)
    {
        for (var i = 0; i < ms; i++)
        {
            _now += TimeSpan.FromMilliseconds(1);
            if (_framesFlow && i % 21 == 0) Frame();
            if (i % 25 != 24) continue; // 25 ms grace tick
            if (_grace.IsPending && !_grace.IsActive(_now)) { _grace.Cancel(); Reevaluate(); }
            else if (_grace.IsActive(_now) && AmazonCaptureGrace.FrameIsStale(_lastFrame, _now)) FedSilence = true;
        }
    }
}
