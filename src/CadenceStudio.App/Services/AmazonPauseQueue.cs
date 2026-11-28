using System;
using System.Threading.Tasks;

namespace CadenceStudio.App.Services;

// Callers enqueue on one synchronization context (the WPF UI dispatcher).
// A queued request is revalidated only when it reaches the front.
// Already-running browser scripts cannot be canceled by this class.
internal sealed class AmazonPauseQueue
{
    private Task _tail = Task.CompletedTask;

    public async Task<bool?> EnqueueAsync(
        Func<bool> canPause,
        Func<Task<bool?>> pause)
    {
        ArgumentNullException.ThrowIfNull(canPause);
        ArgumentNullException.ThrowIfNull(pause);

        var predecessor = _tail;
        var completed = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        // Reserve queue position before the first await.
        _tail = completed.Task;

        try
        {
            await predecessor;

            if (!canPause())
                return null;

            return await pause();
        }
        finally
        {
            // A failed or skipped request must not block the queue.
            completed.TrySetResult(true);
        }
    }
}