using PhotoIdentity.Cli;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

public sealed class NarrationEvaluationCommandTests
{
    [Fact]
    public void Options_parse_safe_local_defaults()
    {
        Guid collection = Guid.Parse("11111111-1111-1111-1111-111111111111");

        NarrationEvaluationCommandOptions options =
            NarrationEvaluationCommandOptions.Parse(
            [
                "--postgres-connection-env", "PHOTOIDENTITY_TEST",
                "--collection", collection.ToString("D"),
                "--proxy-root", ".",
                "--proxy-profile", "jpeg-1600-q78",
                "--caption-service-url", "https://caption.test/",
            ]);

        Assert.Equal("PHOTOIDENTITY_TEST", options.PostgresConnectionEnvironment);
        Assert.Equal(collection, options.CollectionId.Value);
        Assert.Equal(new Uri("https://caption.test/"), options.CaptionService.Origin);
        Assert.Equal(OllamaVisionCaptionClient.DefaultModel, options.Model);
        Assert.Equal("proxy", options.CaptionImageMode);
        Assert.Equal(4096, options.OllamaContextTokens);
        Assert.Equal(50, options.TargetCount);
        Assert.Equal(30, options.MomentGapMinutes);
        Assert.Equal(12, options.SampleCount);
        Assert.Equal(180, options.TimeoutSeconds);
        Assert.Null(options.ReportPath);
        Assert.Null(options.ReviewOutputDirectory);
    }

    [Fact]
    public void Options_reject_external_endpoint_and_bound_sample()
    {
        string[] required =
        [
            "--postgres-connection-env", "PHOTOIDENTITY_TEST",
            "--collection", "11111111-1111-1111-1111-111111111111",
            "--proxy-root", ".",
            "--proxy-profile", "jpeg-1600-q78",
            "--caption-service-url", "https://caption.test/",
        ];

        Assert.Throws<ArgumentException>(() =>
            NarrationEvaluationCommandOptions.Parse(
            [
                .. required,
                "--caption-service-url", "http://127.0.0.1:11434/",
            ]));
        Assert.Throws<ArgumentException>(() =>
            NarrationEvaluationCommandOptions.Parse(
            [
                .. required[..^2],
            ]));
        Assert.Throws<ArgumentException>(() =>
            NarrationEvaluationCommandOptions.Parse(
            [
                .. required,
                "--sample-count", "31",
            ]));
        Assert.Throws<ArgumentException>(() =>
            NarrationEvaluationCommandOptions.Parse(
            [
                .. required,
                "--model", "one",
                "--model", "two",
            ]));
        Assert.Throws<ArgumentException>(() =>
            NarrationEvaluationCommandOptions.Parse(
            [
                .. required,
                "--caption-image-mode", "original",
            ]));
        Assert.Throws<ArgumentException>(() =>
            NarrationEvaluationCommandOptions.Parse(
            [
                .. required,
                "--ollama-context", "128",
            ]));

        NarrationEvaluationCommandOptions options =
            NarrationEvaluationCommandOptions.Parse(
            [
                .. required,
                "--model", "qwen2.5vl:3b",
                "--caption-image-mode", "thumbnail",
                "--ollama-context", "1024",
                "--sample-count", "20",
                "--report", "report.json",
                "--review-output", "review",
            ]);

        Assert.Equal("https", options.CaptionService.Origin.Scheme);
        Assert.Equal("thumbnail", options.CaptionImageMode);
        Assert.Equal(1024, options.OllamaContextTokens);
        Assert.Equal(20, options.SampleCount);
        Assert.Equal(Path.GetFullPath("report.json"), options.ReportPath);
        Assert.Equal(Path.GetFullPath("review"), options.ReviewOutputDirectory);
    }
}
