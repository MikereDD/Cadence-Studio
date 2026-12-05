using CadenceStudio.App.Services;

// AV2.2: "Auto-open on playback - Open the visualizer automatically when playback begins."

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

// Baseline: all gates on, nothing playing, window closed, local source.
static AutoOpenSignals Idle() => new(
    AutoOpenEnabled: true,
    VisualizerEnabled: true,
    WindowVisualizerEnabled: true,
    LocalState: LocalPlayback.Stopped,
    AmazonIsSource: false,
    AmazonAudible: false,
    AmazonVisualizationEnabled: false,
    WindowOpen: false);

static AutoOpenSignals LocalPlaying() => Idle() with { LocalState = LocalPlayback.Playing };
static AutoOpenSignals LocalPaused() => Idle() with { LocalState = LocalPlayback.Paused };
static AutoOpenSignals AmazonPlaying(bool optedIn = true) =>
    Idle() with { AmazonIsSource = true, AmazonAudible = true, AmazonVisualizationEnabled = optedIn };

Check("Local playback beginning opens the window visualizer", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    Require(!auto.Update(Idle()), "opened while idle");
    Require(auto.Update(LocalPlaying()), "did not open on playback start");
});

Check("Opens on the first update when the app starts already playing", () =>
{
    Require(new WindowVisualizerAutoOpen().Update(LocalPlaying()), "did not open");
});

foreach (var (name, signals) in new (string, AutoOpenSignals)[]
         {
             ("auto-open setting off", LocalPlaying() with { AutoOpenEnabled = false }),
             ("master visualizer switch off", LocalPlaying() with { VisualizerEnabled = false }),
             ("window visualizer experience off", LocalPlaying() with { WindowVisualizerEnabled = false })
         })
{
    Check($"Does not open when the {name}", () =>
    {
        var auto = new WindowVisualizerAutoOpen();
        auto.Update(Idle());
        Require(!auto.Update(signals), "opened");
    });
}

Check("Never opens a duplicate while the window is already open", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(Idle() with { WindowOpen = true });
    Require(!auto.Update(LocalPlaying() with { WindowOpen = true }), "requested a second window");
});

Check("Continuous playback (track changes, repeated updates) opens only once", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(Idle());
    Require(auto.Update(LocalPlaying()), "first");
    // The window was opened; the user then closes it while the music keeps playing.
    auto.WindowClosedByUser(LocalPlaying());
    for (var i = 0; i < 5; i++)
        Require(!auto.Update(LocalPlaying()), $"reopened on update {i}");
});

Check("Resuming after pause does not reopen a window the user closed", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(Idle());
    auto.Update(LocalPlaying());
    auto.WindowClosedByUser(LocalPlaying());
    auto.Update(LocalPaused());
    Require(!auto.Update(LocalPlaying()), "reopened after pause/resume");
});

Check("A manual close lasts until playback stops; the next playback start opens again", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(Idle());
    auto.Update(LocalPlaying());
    auto.WindowClosedByUser(LocalPlaying());
    auto.Update(Idle());
    Require(auto.Update(LocalPlaying()), "did not open on the next playback start");
});

Check("Closing the window while nothing is playing does not suppress the next start", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(Idle() with { WindowOpen = true });
    auto.WindowClosedByUser(Idle());
    Require(auto.Update(LocalPlaying()), "suppressed by an idle close");
});

Check("Re-enabling the auto-open setting clears a manual-close suppression", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(Idle());
    auto.Update(LocalPlaying());
    auto.WindowClosedByUser(LocalPlaying());
    auto.AutoOpenSettingChanged();
    auto.Update(LocalPaused());
    Require(auto.Update(LocalPlaying()), "still suppressed after the setting was re-enabled");
});

Check("Resume opens when the window is closed and was never dismissed (e.g. setting enabled while paused)", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(LocalPaused() with { AutoOpenEnabled = false });
    Require(auto.Update(LocalPlaying()), "did not open on resume");
});

Check("Turning gates on mid-playback does not open (only playback starting does)", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(LocalPlaying() with { VisualizerEnabled = false });
    Require(!auto.Update(LocalPlaying()), "opened without a playback start");
});

Check("Opted-in Amazon Music playback opens the window visualizer", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(Idle() with { AmazonIsSource = true, AmazonVisualizationEnabled = true });
    Require(auto.Update(AmazonPlaying()), "did not open");
});

Check("Amazon Music playback without the visualization opt-in does not open", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(Idle() with { AmazonIsSource = true });
    Require(!auto.Update(AmazonPlaying(optedIn: false)), "opened an empty visualizer");
});

Check("Amazon: manual close lasts while Amazon remains the source (pause/resume included)", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    auto.Update(AmazonPlaying());
    auto.WindowClosedByUser(AmazonPlaying());
    auto.Update(AmazonPlaying() with { AmazonAudible = false });
    Require(!auto.Update(AmazonPlaying()), "reopened while Amazon stayed the source");
    auto.Update(Idle());
    Require(auto.Update(AmazonPlaying()), "did not open after Amazon stopped being the source");
});

Check("Switching from local to Amazon playback while the window is open does not duplicate it", () =>
{
    var auto = new WindowVisualizerAutoOpen();
    Require(auto.Update(LocalPlaying()), "first");
    Require(!auto.Update(AmazonPlaying() with { WindowOpen = true, LocalState = LocalPlayback.Paused }), "duplicate");
});

Console.WriteLine($"Checks: {checks}  Failures: {failures}");
return failures == 0 ? 0 : 1;
