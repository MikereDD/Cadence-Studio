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

Console.WriteLine($"Failures: {failures}");
return failures == 0 ? 0 : 1;