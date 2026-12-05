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

Console.WriteLine($"Failures: {failures}");
return failures == 0 ? 0 : 1;
