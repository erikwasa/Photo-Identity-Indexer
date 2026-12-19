using PhotoIdentity.Web;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class ArchiveProgressPollerTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(50);

    [Fact]
    public async Task Transient_failure_then_success_keeps_polling_and_ends_without_error()
    {
        Queue<Func<CancellationToken, Task<string>>> responses = new([
            _ => Task.FromResult("running"),
            _ => throw new HttpRequestException("net_http_request_timedout, 100"),
            Stalled,
            _ => Task.FromResult("running"),
            _ => Task.FromResult("complete"),
        ]);
        List<string> statuses = [];
        List<int> failures = [];

        Exception? result = await ArchiveProgressPoller.RunAsync(
            token => responses.Dequeue()(token),
            status =>
            {
                statuses.Add(status);
                return Task.FromResult(status != "complete");
            },
            count =>
            {
                failures.Add(count);
                return Task.CompletedTask;
            },
            TimeSpan.Zero,
            ShortTimeout,
            CancellationToken.None);

        Assert.Null(result);
        Assert.Equal(["running", "running", "complete"], statuses);
        Assert.Equal([1, 2], failures);
        Assert.Empty(responses);
    }

    [Fact]
    public async Task Failure_count_resets_after_a_successful_poll()
    {
        int calls = 0;
        List<int> failures = [];

        Exception? result = await ArchiveProgressPoller.RunAsync(
            _ =>
            {
                calls++;
                // Four failures, one success, four failures, then complete: never five in a row.
                return calls is 5 or 10
                    ? Task.FromResult(calls == 10)
                    : Task.FromException<bool>(new HttpRequestException("offline"));
            },
            done => Task.FromResult(!done),
            count =>
            {
                failures.Add(count);
                return Task.CompletedTask;
            },
            TimeSpan.Zero,
            ShortTimeout,
            CancellationToken.None);

        Assert.Null(result);
        Assert.Equal([1, 2, 3, 4, 1, 2, 3, 4], failures);
    }

    [Fact]
    public async Task Repeated_failures_end_with_the_error()
    {
        int calls = 0;
        List<int> failures = [];
        HttpRequestException last = new("still offline");

        Exception? result = await ArchiveProgressPoller.RunAsync<string>(
            _ =>
            {
                calls++;
                return Task.FromException<string>(last);
            },
            _ => throw new InvalidOperationException("No poll should succeed."),
            count =>
            {
                failures.Add(count);
                return Task.CompletedTask;
            },
            TimeSpan.Zero,
            ShortTimeout,
            CancellationToken.None);

        Assert.Same(last, result);
        Assert.Equal(ArchiveProgressPoller.MaxConsecutiveFailures, calls);
        Assert.Equal([1, 2, 3, 4], failures);
    }

    [Fact]
    public async Task Repeated_stalled_requests_time_out_and_end_with_a_timeout_error()
    {
        Exception? result = await ArchiveProgressPoller.RunAsync(
            Stalled,
            _ => Task.FromResult(true),
            _ => Task.CompletedTask,
            TimeSpan.Zero,
            ShortTimeout,
            CancellationToken.None);

        Assert.IsType<TimeoutException>(result);
    }

    [Fact]
    public async Task Cancellation_stops_polling_without_counting_a_failure()
    {
        using CancellationTokenSource cancellation = new();
        int failures = 0;

        Task<Exception?> polling = ArchiveProgressPoller.RunAsync(
            Stalled,
            _ => Task.FromResult(true),
            _ =>
            {
                failures++;
                return Task.CompletedTask;
            },
            TimeSpan.Zero,
            TimeSpan.FromMinutes(1),
            cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => polling);
        Assert.Equal(0, failures);
    }

    [Fact]
    public void Request_timeout_is_well_below_the_http_client_default()
    {
        using HttpClient client = new();
        Assert.True(ArchiveProgressPoller.RequestTimeout < client.Timeout / 2);
    }

    private static async Task<string> Stalled(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        return "unreachable";
    }
}
