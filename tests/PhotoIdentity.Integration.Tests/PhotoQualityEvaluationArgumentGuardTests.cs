using PhotoIdentity.PhotoQualityEvaluation;
using Xunit;

namespace PhotoIdentity.Integration.Tests;

// Pins the argument guards of the PhotoQualityEvaluation tool: a missing required
// option is rejected before any file is read or written.
public sealed class PhotoQualityEvaluationArgumentGuardTests
{
    [Theory]
    [InlineData("--blind", "--other")]
    [InlineData("--other", "--output")]
    public async Task Collection_shadow_proxy_map_rejects_missing_required_option(
        string first,
        string second)
    {
        int exitCode = await CollectionShadowProxyMapCommand.RunAsync(
            [first, "a.json", second, "b.json"]);

        Assert.Equal(1, exitCode);
    }

    [Theory]
    [InlineData("--scenarios", "--other")]
    [InlineData("--other", "--output")]
    public async Task Collection_shadow_scenario_proxy_map_rejects_missing_required_option(
        string first,
        string second)
    {
        int exitCode = await CollectionShadowScenarioProxyMapCommand.RunAsync(
            [first, "a.json", second, "b.json"]);

        Assert.Equal(1, exitCode);
    }

    [Theory]
    [InlineData("--input", "--other")]
    [InlineData("--other", "--output")]
    [InlineData("--validation-audit", "--output")]
    public async Task Redundancy_pilot_proxy_map_rejects_missing_required_option(
        string first,
        string second)
    {
        int exitCode = await RedundancyPilotProxyMapCommand.RunAsync(
            [first, "a.json", second, "b.json"]);

        Assert.Equal(1, exitCode);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Challenge_selector_rejects_non_positive_count(int count)
    {
        ArgumentOutOfRangeException error = Assert.Throws<ArgumentOutOfRangeException>(
            () => PhotoQualityBenchmarkChallengeSelector.Select([], count));

        Assert.Equal("count", error.ParamName);
        Assert.Equal(new ArgumentOutOfRangeException(nameof(count)).Message, error.Message);
    }
}
