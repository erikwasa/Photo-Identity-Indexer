namespace PhotoIdentity.Web;

/// <summary>
/// Polls progress one request at a time until cancelled: every <see cref="Interval"/> while work is running,
/// every <see cref="IdleInterval"/> otherwise. A failed or timed-out poll is retried on the next tick; after
/// <see cref="MaxQuickRetries"/> failures in a row the retries slow down to the idle interval but never stop.
/// </summary>
public static class ArchiveProgressPoller
{
    public const int MaxQuickRetries = 5;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan IdleInterval = TimeSpan.FromSeconds(20);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    /// <param name="isWorking">Checked every tick, so work started from the page speeds polling up at once.</param>
    /// <param name="poll">Reads and applies the status; receives a token that is cancelled after the request timeout.</param>
    /// <param name="onFailure">Called after each failed poll.</param>
    /// <param name="delay">Waits one tick; tests replace <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.</param>
    public static async Task RunAsync(
        Func<bool> isWorking,
        Func<CancellationToken, Task> poll,
        Func<Task> onFailure,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        delay ??= Task.Delay;
        int consecutiveFailures = 0;
        TimeSpan waited = TimeSpan.Zero;
        while (true)
        {
            await delay(Interval, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            waited += Interval;
            bool quick = consecutiveFailures == 0 ? isWorking() : consecutiveFailures <= MaxQuickRetries;
            if (!quick && waited < IdleInterval)
            {
                continue;
            }

            waited = TimeSpan.Zero;
            using CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            request.CancelAfter(requestTimeout);
            try
            {
                await poll(request.Token);
                consecutiveFailures = 0;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                consecutiveFailures++;
                await onFailure();
            }
        }
    }
}
