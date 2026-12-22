namespace CadenceStudio.Core.Updates;

internal static class DurableFile
{
    private const int RetryMilliseconds = 3000;

    /// <summary>
    /// Replaces <paramref name="destination"/> with a flushed file in the same directory by one rename, so the
    /// name always refers to the complete old or the complete new file, even if this process is killed.
    /// File.Replace is not used: it removes the old name before it creates the new one.
    /// A concurrent reader makes the rename fail, so contention is waited out for a bounded time; after that
    /// the failure is reported and the old file is still in place.
    /// </summary>
    public static void Replace(string temporary, string destination)
    {
        var deadline = Environment.TickCount64 + RetryMilliseconds;
        while (true)
        {
            try
            {
                File.Move(temporary, destination, overwrite: true);
                return;
            }
            catch (Exception exception) when ((exception.HResult & 0xFFFF) is 5 or 32 or 33 && Environment.TickCount64 < deadline)
            {
                Thread.Sleep(20);
            }
        }
    }
}
