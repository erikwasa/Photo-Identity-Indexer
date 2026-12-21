using PhotoIdentity.Web;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class ArchiveProgressPollerTests
{
    private const int Working = 2;
    private const int Idle = 20;

    [Fact]
    public async Task Polls_slowly_when_idle_quickly_while_working_and_slowly_again()
    {
        // The third poll is the first to see background work; the sixth sees it end.
        bool[] working = [false, false, true, true, true, false, false];

        Run run = await RunAsync(working.Select(value => (Func<CancellationToken, Task<bool>>)(_ => Task.FromResult(value))));

        Assert.Equal([Idle, Idle, Idle, Working, Working, Working, Idle], run.Gaps);
        Assert.Equal(0, run.Failures);
    }

    [Fact]
    public async Task Work_started_from_the_page_speeds_up_polling_without_waiting_for_the_idle_interval()
    {
        using CancellationTokenSource cancellation = new();
        int seconds = 0;
        int polledAt = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveProgressPoller.RunAsync(
            () => seconds > 4,
            _ =>
            {
                polledAt = seconds;
                cancellation.Cancel();
                return Task.CompletedTask;
            },
            () => Task.CompletedTask,
            ArchiveProgressPoller.RequestTimeout,
            cancellation.Token,
            (tick, _) =>
            {
                seconds += (int)tick.TotalSeconds;
                return Task.CompletedTask;
            }));

        Assert.Equal(6, polledAt);
    }

    [Fact]
    public async Task Failed_and_stalled_requests_are_retried_quickly_and_polling_recovers()
    {
        Run run = await RunAsync(
        [
            _ => Task.FromResult(false),
            _ => throw new HttpRequestException("offline"),
            Stalled,
            _ => Task.FromResult(false),
            _ => Task.FromResult(false),
        ]);

        Assert.Equal([Idle, Idle, Working, Working, Idle], run.Gaps);
        Assert.Equal(2, run.Failures);
    }

    [Fact]
    public async Task A_long_outage_slows_retries_down_but_never_ends_polling()
    {
        int failures = ArchiveProgressPoller.MaxQuickRetries + 2;
        Run run = await RunAsync(
            Enumerable.Repeat<Func<CancellationToken, Task<bool>>>(
                _ => throw new HttpRequestException("offline"), failures)
            .Append(_ => Task.FromResult(true))
            .Append(_ => Task.FromResult(true)));

        Assert.Equal([Idle, Working, Working, Working, Working, Working, Idle, Idle, Working], run.Gaps);
        Assert.Equal(failures, run.Failures);
    }

    [Fact]
    public async Task Only_one_poll_runs_at_a_time()
    {
        int active = 0;
        int most = 0;
        async Task<bool> Slow(CancellationToken token)
        {
            most = Math.Max(most, ++active);
            await Task.Delay(20, token);
            active--;
            return true;
        }

        await RunAsync([Slow, Slow, Slow]);

        Assert.Equal(1, most);
    }

    [Fact]
    public async Task Disposal_cancels_a_request_in_flight_without_counting_a_failure()
    {
        using CancellationTokenSource cancellation = new();
        int polls = 0;
        int failures = 0;

        Task polling = ArchiveProgressPoller.RunAsync(
            () => true,
            token =>
            {
                polls++;
                return Stalled(token);
            },
            () =>
            {
                failures++;
                return Task.CompletedTask;
            },
            TimeSpan.FromMinutes(1),
            cancellation.Token,
            (_, _) => Task.CompletedTask);
        Assert.Equal(1, polls);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => polling);
        Assert.Equal(1, polls);
        Assert.Equal(0, failures);
    }

    [Fact]
    public async Task Polling_never_starts_when_the_page_was_left_while_loading()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveProgressPoller.RunAsync(
            () => true,
            _ => throw new InvalidOperationException("No poll should start."),
            () => throw new InvalidOperationException("No failure should be reported."),
            ArchiveProgressPoller.RequestTimeout,
            new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Request_timeout_is_well_below_the_http_client_default()
    {
        using HttpClient client = new();
        Assert.True(ArchiveProgressPoller.RequestTimeout < client.Timeout / 2);
    }

    /// <summary>Runs the scripted polls on a fake clock; each returns whether work is running. Gaps are
    /// the seconds waited before each poll.</summary>
    private static async Task<Run> RunAsync(IEnumerable<Func<CancellationToken, Task<bool>>> polls)
    {
        using CancellationTokenSource cancellation = new();
        Queue<Func<CancellationToken, Task<bool>>> remaining = new(polls);
        List<int> gaps = [];
        int waited = 0;
        int failures = 0;
        bool working = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveProgressPoller.RunAsync(
            () => working,
            async token =>
            {
                gaps.Add(waited);
                waited = 0;
                working = await remaining.Dequeue()(token);
            },
            () =>
            {
                failures++;
                return Task.CompletedTask;
            },
            TimeSpan.FromMilliseconds(200),
            cancellation.Token,
            (tick, _) =>
            {
                if (remaining.Count == 0)
                {
                    cancellation.Cancel();
                }
                waited += (int)tick.TotalSeconds;
                return Task.CompletedTask;
            }));
        return new Run(gaps, failures);
    }

    private sealed record Run(List<int> Gaps, int Failures);

    private static async Task<bool> Stalled(CancellationToken token)
    {
        await Task.Delay(Timeout.Infinite, token);
        return true;
    }
}
