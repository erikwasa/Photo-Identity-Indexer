using PhotoIdentity.Worker;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class ArchiveThroughputMetricsGuardTests
{
    [Fact]
    public void Record_stage_rejects_negative_elapsed_time()
    {
        ArchiveThroughputMetrics metrics = new();

        ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => metrics.RecordStage("stage", TimeSpan.FromTicks(-1)));

        Assert.Equal("elapsed", exception.ParamName);
    }

    [Fact]
    public void Record_stage_accepts_zero_elapsed_time()
    {
        ArchiveThroughputMetrics metrics = new();

        metrics.RecordStage("stage", TimeSpan.Zero);
    }
}
