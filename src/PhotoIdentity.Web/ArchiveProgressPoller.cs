namespace PhotoIdentity.Web;

/// <summary>
/// Polls archive progress until the work ends. A failed or timed-out poll is retried on the next tick;
/// polling gives up only after <see cref="MaxConsecutiveFailures"/> failures in a row.
/// </summary>
public static class ArchiveProgressPoller
{
    public const int MaxConsecutiveFailures = 5;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    /// <param name="fetch">Reads the current status; receives a token that is cancelled after the request timeout.</param>
    /// <param name="onStatus">Handles a successful poll; returns false when polling should stop.</param>
    /// <param name="onFailure">Called with the count of consecutive failures while polling will still retry.</param>
    /// <returns>null when polling ended normally, or the last failure when it gave up.</returns>
    public static async Task<Exception?> RunAsync<T>(
        Func<CancellationToken, Task<T>> fetch,
        Func<T, Task<bool>> onStatus,
        Func<int, Task> onFailure,
        TimeSpan interval,
        TimeSpan requestTimeout,
        CancellationToken cancellationToken)
    {
        int consecutiveFailures = 0;
        while (true)
        {
            await Task.Delay(interval, cancellationToken);

            T status;
            using (CancellationTokenSource request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                request.CancelAfter(requestTimeout);
                try
                {
                    status = await fetch(request.Token);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= MaxConsecutiveFailures)
                    {
                        return request.IsCancellationRequested
                            ? new TimeoutException($"The status request did not answer within {requestTimeout.TotalSeconds:0} s.", exception)
                            : exception;
                    }

                    await onFailure(consecutiveFailures);
                    continue;
                }
            }

            consecutiveFailures = 0;
            if (!await onStatus(status))
            {
                return null;
            }
        }
    }
}
