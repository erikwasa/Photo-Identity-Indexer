using PhotoIdentity.Cli;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>Pins which commands the CLI dispatches and lists in its help.</summary>
public sealed class CliCommandSurfaceTests
{
    [Theory]
    [InlineData("archive alias-bulk")]
    [InlineData("archive alias-pilot")]
    [InlineData("archive proxy measure")]
    [InlineData("bundle process")]
    [InlineData("decode")]
    [InlineData("evaluate")]
    [InlineData("inspect")]
    [InlineData("metadata enrich")]
    [InlineData("narration evaluate")]
    [InlineData("rollout start")]
    [InlineData("rollout resume")]
    [InlineData("rollout status")]
    [InlineData("rollout apply")]
    [InlineData("video compatibility local-candidates")]
    [InlineData("video compatibility local-check")]
    [InlineData("video compatibility real-evaluate")]
    [InlineData("video compatibility survey")]
    [InlineData("video derivatives maintain")]
    [InlineData("video derivatives recover")]
    [InlineData("video derivatives requeue")]
    [InlineData("video derivatives retention-plan")]
    [InlineData("video faces selected-one-shot")]
    [InlineData("video frames audit")]
    [InlineData("video frames registered-proxy-pilot")]
    [InlineData("video frames scratch-recover")]
    [InlineData("video frames selected-one-shot")]
    [InlineData("video ingest")]
    [InlineData("video jobs status")]
    [InlineData("video metadata refresh")]
    [InlineData("video one-shot environment")]
    [InlineData("video one-shot run")]
    [InlineData("video one-shot source-proof")]
    [InlineData("video onedrive preflight")]
    [InlineData("video pilot")]
    [InlineData("video posters")]
    [InlineData("video posters-cleanup")]
    [InlineData("video posters-from-proxies")]
    [InlineData("video scratch-cleanup")]
    [InlineData("video synthetic-proxy-pilot")]
    public async Task Supported_command_is_listed_and_rejects_unknown_options_itself(string command)
    {
        using StringWriter help = new();
        Assert.Equal(0, await Program.RunAsync(["help"], help, TextWriter.Null));
        Assert.Contains(help.ToString().Split('\n'), line =>
            $"{line.TrimEnd()} ".StartsWith($"  {command} ", StringComparison.Ordinal));

        using StringWriter error = new();
        string[] args = [.. command.Split(' '), "--no-such-option", "value"];
        Assert.Equal(2, await Program.RunAsync(args, TextWriter.Null, error));
        // The command's own parser answered, not the unknown-command fallback.
        Assert.StartsWith("error: ", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("catalogue rehearse-v41")]
    [InlineData("image-embeddings evaluate")]
    [InlineData("semantic-tags evaluate")]
    [InlineData("video frames acceptance-harness")]
    [InlineData("video frames acceptance-report")]
    [InlineData("video frames coverage")]
    [InlineData("video frames evaluate-live")]
    [InlineData("video frames evaluate-retrieval")]
    [InlineData("video frames interruption-audit")]
    [InlineData("video one-shot assess-photo-load")]
    [InlineData("video one-shot candidates")]
    [InlineData("video one-shot enqueue")]
    [InlineData("video sandbox appcontainer-lab")]
    [InlineData("video synthetic-frame-pilot")]
    public async Task Removed_command_is_unknown(string command)
    {
        using StringWriter error = new();
        string[] args = command.Split(' ');
        Assert.Equal(2, await Program.RunAsync(args, TextWriter.Null, error));
        Assert.StartsWith($"Unknown command '{args[0]}'.", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain($"  {command} ", error.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bundle process", "--job-bundle")]
    [InlineData("bundle process", "--result-bundle")]
    [InlineData("bundle process", "--working-dir")]
    [InlineData("archive proxy measure", "--output-root")]
    [InlineData("inspect", "--output-dir")]
    [InlineData("rollout start", "--output-root")]
    [InlineData("rollout start", "--run-id")]
    public async Task Removed_alias_is_an_unknown_option(string command, string alias)
    {
        using StringWriter error = new();
        string[] args = [.. command.Split(' '), alias, "value"];
        Assert.Equal(2, await Program.RunAsync(args, TextWriter.Null, error));
        Assert.Matches($"^error: Unknown .*'{alias}'", error.ToString());
    }
}
