using PhotoIdentity.Persistence.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

/// <summary>Generated facts only: each state for each processing step.</summary>
public sealed class VideoProcessingStepsTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 3, 13, 12, 0, TimeSpan.Zero);

    private static VideoProcessingFacts Facts(
        string? status = "supported", string? reason = null, string? color = "bt709",
        string? availability = "local", DateTimeOffset? playable = null, string? playableFailure = null,
        DateTimeOffset? poster = null, DateTimeOffset? faces = null, int? faceCount = null,
        string? facesFailure = null, DateTimeOffset? captions = null, string? captionsFailure = null,
        bool gps = true, DateTimeOffset? place = null, string? placeSource = null,
        string? pixels = "yuv420p10le") =>
        new(Guid.NewGuid(), T.AddDays(-1), status, reason, status is null ? null : T.AddHours(-1),
            color, availability, playable, playableFailure, poster, faces, faceCount, facesFailure,
            captions, captionsFailure, gps, place, placeSource, pixels);

    private static VideoProcessingStep Step(VideoProcessingFacts facts, string step) =>
        Assert.Single(VideoProcessingSteps.Build(facts), s => s.Step == step);

    [Fact]
    public void Steps_are_listed_in_order()
    {
        Assert.Equal(
            ["added", "inspected", "playable", "poster", "faces", "captions", "location"],
            VideoProcessingSteps.Build(Facts()).Select(s => s.Step));
    }

    [Fact]
    public void Added_is_always_done_with_the_catalogue_date()
    {
        VideoProcessingStep added = Step(Facts(status: null), "added");
        Assert.Equal(("done", T.AddDays(-1)), (added.State, added.AtUtc));
    }

    [Theory]
    [InlineData(null, null, "not-done", null)]
    [InlineData("supported", null, "done", null)]
    [InlineData("unsupported", "probe_failed", "skipped", "probe_failed")]
    [InlineData("unsupported", null, "skipped", "unsupported")]
    public void Inspected_states(string? status, string? reason, string state, string? expectedReason)
    {
        VideoProcessingStep step = Step(Facts(status, reason), "inspected");
        Assert.Equal(state, step.State);
        Assert.Equal(expectedReason, step.Reason);
        Assert.Equal(state == "done", step.AtUtc is not null);
    }

    private const long Limit = 256L * 1024 * 1024;

    [Theory]
    [InlineData("supported", Limit + 1, 30, true, "too-large")]
    [InlineData(null, Limit + 1, null, false, "too-large")]
    [InlineData("supported", Limit, 601, true, "too-long")]
    // Inspection keeps no duration for a supported format over ten minutes.
    [InlineData("unsupported", 100, null, true, "too-long")]
    // Still the availability when no limit is passed.
    [InlineData("supported", Limit, 600, true, "online-only")]
    public void A_limit_is_the_reason_before_online_only(
        string? status, long bytes, int? seconds, bool format, string expected)
    {
        VideoProcessingFacts facts = Facts(status, availability: "online-only") with
        {
            SizeBytes = bytes,
            DurationSeconds = seconds,
            SupportedFormat = format,
        };
        foreach (string step in new[] { "playable", "faces" })
            Assert.Equal(("skipped", expected), (Step(facts, step).State, Step(facts, step).Reason));
        if (status == "unsupported")
            Assert.Equal("too-long", Step(facts, "inspected").Reason);
    }

    [Fact]
    public void An_unsupported_format_is_not_called_too_long()
    {
        VideoProcessingFacts facts = Facts("unsupported", "unsupported_codec_or_profile");
        Assert.Equal("unsupported", Step(facts, "playable").Reason);
        Assert.Equal("unsupported_codec_or_profile", Step(facts, "inspected").Reason);
    }

    public static TheoryData<string> DerivativeSteps => new() { "playable", "poster", "faces", "captions" };

    private static VideoProcessingFacts DoneFacts(string step) => step switch
    {
        "playable" => Facts(playable: T),
        "poster" => Facts(poster: T),
        "faces" => Facts(faces: T, faceCount: 2),
        _ => Facts(captions: T),
    };

    [Theory]
    [MemberData(nameof(DerivativeSteps))]
    public void Derivative_step_done_has_its_date(string step)
    {
        VideoProcessingStep result = Step(DoneFacts(step), step);
        Assert.Equal(("done", (DateTimeOffset?)T), (result.State, result.AtUtc));
    }

    [Theory]
    [MemberData(nameof(DerivativeSteps))]
    public void Derivative_step_not_done_when_nothing_is_stored(string step) =>
        Assert.Equal("not-done", Step(Facts(), step).State);

    [Theory]
    [InlineData("playable", "online-only", null, "bt709", "online-only")]
    [InlineData("poster", "unavailable", "supported", "bt709", "unavailable")]
    [InlineData("faces", "local", "unsupported", null, "unsupported")]
    [InlineData("captions", "local", "supported", "smpte2084", "not-sdr")]
    [InlineData("playable", null, "supported", null, "not-sdr")]
    public void Derivative_step_skipped_with_reason(
        string step, string? availability, string? status, string? color, string reason)
    {
        VideoProcessingStep result = Step(
            Facts(status ?? "supported", color: color, availability: availability), step);
        Assert.Equal(("skipped", reason), (result.State, result.Reason));
    }

    [Theory]
    [InlineData("arib-std-b67", "yuv420p10le")]
    [InlineData(null, "yuv420p")]
    [InlineData("unknown", "yuvj420p")]
    public void Hlg_and_unmarked_8_bit_videos_are_not_skipped(string? color, string pixels)
    {
        foreach (string step in new[] { "playable", "poster", "faces", "captions" })
            Assert.Equal("not-done", Step(Facts(color: color, pixels: pixels), step).State);
    }

    [Fact]
    public void Full_range_hlg_has_no_recipe_and_is_skipped_as_not_sdr() =>
        Assert.Equal(("skipped", "not-sdr"),
            (Step(Facts(color: "arib-std-b67", pixels: "yuvj420p"), "playable").State,
             Step(Facts(color: "arib-std-b67", pixels: "yuvj420p"), "playable").Reason));

    [Theory]
    [InlineData("playable")]
    [InlineData("faces")]
    [InlineData("captions")]
    public void Job_step_failed_when_attempts_are_used_up(string step)
    {
        VideoProcessingFacts facts = step switch
        {
            "playable" => Facts(availability: "online-only", playableFailure: "attempt-limit"),
            "faces" => Facts(availability: "online-only", facesFailure: "attempt-limit"),
            _ => Facts(availability: "online-only", captionsFailure: "attempt-limit"),
        };
        VideoProcessingStep result = Step(facts, step);
        Assert.Equal(("failed", "attempt-limit"), (result.State, result.Reason));
    }

    [Fact]
    public void Done_wins_over_an_older_failure()
    {
        Assert.Equal("done", Step(Facts(playable: T, playableFailure: "worker-error"), "playable").State);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void Faces_report_the_number_found(int count)
    {
        Assert.Equal(count, Step(Facts(faces: T, faceCount: count), "faces").FaceCount);
        Assert.Null(Step(Facts(), "faces").FaceCount);
    }

    [Theory]
    [InlineData(true, "manual", "done", "manual")]
    [InlineData(true, "automatic", "done", null)]
    [InlineData(false, "manual", "done", "manual")]
    [InlineData(false, null, "skipped", "no-gps")]
    [InlineData(true, null, "not-done", null)]
    public void Location_states(bool gps, string? placeSource, string state, string? reason)
    {
        VideoProcessingStep result = Step(
            Facts(gps: gps, place: placeSource is null ? null : T, placeSource: placeSource), "location");
        Assert.Equal((state, reason), (result.State, result.Reason));
    }

    [Fact]
    public void Location_is_not_done_before_inspection()
    {
        Assert.Equal("not-done", Step(Facts(status: null, gps: false), "location").State);
    }
}
