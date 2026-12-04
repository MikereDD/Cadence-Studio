using System.Text.Json;
using CadenceStudio.App.Services;

var passed = 0;
var failed = 0;

void Check(string name, Func<bool> test)
{
    try
    {
        if (!test())
            throw new InvalidOperationException("Assertion failed.");

        Console.WriteLine($"PASS: {name}");
        passed++;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"FAIL: {name}: {ex.Message}");
        failed++;
    }
}

string Sample(
    string title = "Test Song",
    string artist = "Test Artist",
    string album = "Test Album",
    string? artwork = "https://m.media-amazon.com/images/test.jpg",
    bool playing = true,
    bool muted = false,
    double position = 12,
    double duration = 180)
{
    return JsonSerializer.Serialize(new
    {
        title,
        artist,
        album,
        artwork,
        isPlaying = playing,
        isMuted = muted,
        positionSeconds = position,
        durationSeconds = duration
    });
}

var valid = AmazonNowPlayingProvider.Parse(Sample());

Check("Valid metadata accepted",
    () => valid is not null);

Check("Title preserved",
    () => valid?.Title == "Test Song");

Check("Artist preserved",
    () => valid?.Artist == "Test Artist");

Check("Album preserved",
    () => valid?.Album == "Test Album");

Check("Artwork accepted",
    () => valid?.ArtworkUri?.Host == "m.media-amazon.com");

Check("Playing state",
    () => valid?.IsPlaying == true);

Check("Paused state",
    () => AmazonNowPlayingProvider.Parse(
        Sample(playing: false))?.IsPlaying == false);

Check("Muted state",
    () => AmazonNowPlayingProvider.Parse(
        Sample(muted: true))?.IsMuted == true);

Check("Playback position",
    () => valid?.PositionSeconds == 12);

Check("Playback duration",
    () => valid?.DurationSeconds == 180);

Check("Position clamped to duration",
    () => AmazonNowPlayingProvider.Parse(
        Sample(position: 200))?.PositionSeconds == 180);

Check("Negative position rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample(position: -1)) is null);

Check("Zero duration rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample(duration: 0)) is null);

Check("Negative duration rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample(duration: -180)) is null);

Check("Empty title rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample(title: "")) is null);

Check("Whitespace title rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample(title: "   ")) is null);

Check("Oversized title rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample(title: new string('X', 513))) is null);

Check("Missing artist and album tolerated",
    () => AmazonNowPlayingProvider.Parse(
        Sample(artist: "", album: "")) is not null);

Check("Missing artwork tolerated",
    () => AmazonNowPlayingProvider.Parse(
        Sample(artwork: null))?.ArtworkUri is null);

Check("Null response rejected",
    () => AmazonNowPlayingProvider.Parse(null) is null);

Check("JSON null rejected",
    () => AmazonNowPlayingProvider.Parse("null") is null);

Check("Malformed JSON rejected",
    () => AmazonNowPlayingProvider.Parse("{broken") is null);

Check("Array response rejected",
    () => AmazonNowPlayingProvider.Parse("[]") is null);

Check("Empty object rejected",
    () => AmazonNowPlayingProvider.Parse("{}") is null);

Check("Oversized response rejected",
    () => AmazonNowPlayingProvider.Parse(
        new string('X', 16385)) is null);

Check("Non-boolean playback state rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample().Replace("\"isPlaying\":true",
            "\"isPlaying\":\"true\"")) is null);

Check("String position rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample().Replace("\"positionSeconds\":12",
            "\"positionSeconds\":\"12\"")) is null);

Check("Overflowing duration rejected",
    () => AmazonNowPlayingProvider.Parse(
        Sample().Replace("\"durationSeconds\":180",
            "\"durationSeconds\":1e999")) is null);

Check("Identity stable during playback progress",
    () => valid?.TrackIdentity ==
        AmazonNowPlayingProvider.Parse(
            Sample(position: 80))?.TrackIdentity);

Check("Identity stable during pause",
    () => valid?.TrackIdentity ==
        AmazonNowPlayingProvider.Parse(
            Sample(playing: false))?.TrackIdentity);

Check("Identity stable during mute",
    () => valid?.TrackIdentity ==
        AmazonNowPlayingProvider.Parse(
            Sample(muted: true))?.TrackIdentity);

Check("Different title changes identity",
    () => valid?.TrackIdentity !=
        AmazonNowPlayingProvider.Parse(
            Sample(title: "Another Song"))?.TrackIdentity);

Check("Same title different artist changes identity",
    () => valid?.TrackIdentity !=
        AmazonNowPlayingProvider.Parse(
            Sample(artist: "Another Artist"))?.TrackIdentity);

Check("Same title different album changes identity",
    () => valid?.TrackIdentity !=
        AmazonNowPlayingProvider.Parse(
            Sample(album: "Another Album"))?.TrackIdentity);

Check("Identity separators cannot collide",
    () => AmazonNowPlayingProvider.Parse(
        Sample(title: "A:B", artist: "C"))?.TrackIdentity !=
        AmazonNowPlayingProvider.Parse(
            Sample(title: "A", artist: "B:C"))?.TrackIdentity);

string[] allowed =
{
    "https://m.media-amazon.com/images/a.jpg",
    "https://m.media-amazon.com/images/a.jpeg",
    "https://m.media-amazon.com/images/a.png",
    "https://m.media-amazon.com/images/a.webp",
    "https://m.media-amazon.com/images/a.JPG",
    "https://m.media-amazon.com:443/images/a.jpg"
};

foreach (var url in allowed)
{
    Check($"Artwork allowed: {url}",
        () => AmazonNowPlayingProvider.IsAllowedArtworkUri(
            url, out _));
}

string[] denied =
{
    "http://m.media-amazon.com/a.jpg",
    "https://example.com/a.jpg",
    "https://m.media-amazon.com.example.com/a.jpg",
    "https://example.com/m.media-amazon.com/a.jpg",
    "https://m.media-amazon.com:444/a.jpg",
    "https://user@m.media-amazon.com/a.jpg",
    "https://user:password@m.media-amazon.com/a.jpg",
    "https://m.media-amazon.com/a.jpg?token=secret",
    "https://m.media-amazon.com/a.jpg#fragment",
    "https://m.media-amazon.com/a.svg",
    "https://m.media-amazon.com/a.exe",
    "file:///C:/test.jpg",
    "data:image/png;base64,AAAA",
    "javascript:alert(1)",
    "//m.media-amazon.com/a.jpg",
    "https://127.0.0.1/a.jpg"
};

foreach (var url in denied)
{
    Check($"Artwork denied: {url}",
        () => !AmazonNowPlayingProvider.IsAllowedArtworkUri(
            url, out _));

    Check($"Unsafe artwork preserves valid metadata: {url}",
        () => AmazonNowPlayingProvider.Parse(
            Sample(artwork: url)) is
            { Title: "Test Song", ArtworkUri: null });
}

Console.WriteLine();
var trackA = AmazonNowPlayingProvider.Parse(Sample())!;
var trackB = AmazonNowPlayingProvider.Parse(
    Sample(title: "Second Song"))!;

Check("Detector requires two stable observations", () =>
{
    var detector = new AmazonTrackChangeDetector();
    return !detector.Observe(trackA) &&
           detector.Observe(trackA);
});

Check("Detector suppresses repeated samples", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA);
    detector.Observe(trackA);
    return !detector.Observe(trackA);
});

Check("Detector announces a changed track once", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA);
    detector.Observe(trackA);
    return !detector.Observe(trackB) &&
           detector.Observe(trackB) &&
           !detector.Observe(trackB);
});

Check("Detector suppresses pause and resume", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA);
    detector.Observe(trackA);
    return !detector.Observe(trackA with { IsPlaying = false }) &&
           !detector.Observe(trackA) &&
           !detector.Observe(trackA);
});

Check("Detector suppresses seeking", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA);
    detector.Observe(trackA);
    return !detector.Observe(trackA with { PositionSeconds = 90 }) &&
           !detector.Observe(trackA with { PositionSeconds = 1 });
});

Check("Detector suppresses muted playback", () =>
{
    var detector = new AmazonTrackChangeDetector();
    var muted = trackA with { IsMuted = true };
    return !detector.Observe(muted) &&
           !detector.Observe(muted);
});

Check("Detector announces new track after unmute", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA with { IsMuted = true });
    return !detector.Observe(trackA) &&
           detector.Observe(trackA);
});

Check("Temporary missing metadata does not repeat popup", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA);
    detector.Observe(trackA);
    return !detector.Observe(null) &&
           !detector.Observe(trackA) &&
           !detector.Observe(trackA);
});

Check("Unstable metadata cannot announce a track", () =>
{
    var detector = new AmazonTrackChangeDetector();
    return !detector.Observe(trackA) &&
           !detector.Observe(trackB) &&
           !detector.Observe(trackA) &&
           !detector.Observe(trackB);
});

Check("Interrupted candidate needs fresh confirmation", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA);
    detector.Interrupt();
    return !detector.Observe(trackA) &&
           detector.Observe(trackA);
});

Check("Previously played track can announce again", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA);
    detector.Observe(trackA);
    detector.Observe(trackB);
    detector.Observe(trackB);
    return !detector.Observe(trackA) &&
           detector.Observe(trackA);
});

Check("Reset clears announcement history", () =>
{
    var detector = new AmazonTrackChangeDetector();
    detector.Observe(trackA);
    detector.Observe(trackA);
    detector.Reset();
    return !detector.Observe(trackA) &&
           detector.Observe(trackA);
});

// F-03: bounded popup artwork recovery.
var t0 = new DateTime(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

Check("Artwork: first attempt allowed immediately", () =>
    new AmazonArtworkRetryPolicy().CanStart(t0));

Check("Artwork: no retry before any attempt", () =>
    !new AmazonArtworkRetryPolicy().ScheduleRetry(t0));

Check("Artwork: first retry waits two seconds", () =>
{
    var policy = new AmazonArtworkRetryPolicy();
    policy.RecordAttempt();
    return policy.ScheduleRetry(t0) &&
           !policy.CanStart(t0.AddSeconds(1.999)) &&
           policy.CanStart(t0.AddSeconds(2));
});

Check("Artwork: second retry waits four seconds", () =>
{
    var policy = new AmazonArtworkRetryPolicy();
    policy.RecordAttempt();
    policy.ScheduleRetry(t0);
    policy.RecordAttempt();
    return policy.ScheduleRetry(t0.AddSeconds(2)) &&
           !policy.CanStart(t0.AddSeconds(5.999)) &&
           policy.CanStart(t0.AddSeconds(6));
});

Check("Artwork: budget is three attempts in total", () =>
{
    var policy = new AmazonArtworkRetryPolicy();
    var started = 0;
    var now = t0;

    // Simulate a permanently failing host polled every 500 ms for an hour.
    for (var tick = 0; tick < 7200; tick++, now = now.AddMilliseconds(500))
    {
        if (!policy.CanStart(now))
            continue;

        policy.RecordAttempt();
        started++;
        policy.ScheduleRetry(now);
    }

    return started == AmazonArtworkRetryPolicy.MaximumAttempts &&
           started == 3 &&
           !policy.ScheduleRetry(now) &&
           !policy.CanStart(now.AddDays(1));
});

Check("Artwork: reset for new artwork restores the budget", () =>
{
    var policy = new AmazonArtworkRetryPolicy();
    for (var i = 0; i < 3; i++) { policy.RecordAttempt(); policy.ScheduleRetry(t0); }
    policy.Reset();
    return policy.Attempts == 0 && policy.CanStart(t0);
});

Console.WriteLine($"RESULT: {passed} passed, {failed} failed");

return failed == 0 ? 0 : 1;
