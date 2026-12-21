using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Video;
using Xunit;

namespace PhotoIdentity.Core.Tests;

public sealed class VideoFrameStorySelectorTests
{
    [Theory]
    [InlineData(600, 1)]        // very short: one still, no error
    [InlineData(1_500, 1)]
    [InlineData(10_000, 3)]
    [InlineData(60_000, 15)]
    [InlineData(96_000, 24)]    // the cap
    [InlineData(1_800_000, 24)] // long clip: stops at the cap
    public void Frame_count_scales_with_clip_length_up_to_the_cap(long durationMs, int expected) =>
        Assert.Equal(expected, VideoFrameStorySelector.FrameCount(durationMs));

    [Fact]
    public void Single_shot_clip_uses_even_sampling_only()
    {
        VideoFrameSamplingPlan plan = VideoFrameStorySelector.Select(30_000, [], [], 24);

        Assert.Equal([1875L, 5625, 9375, 13125, 16875, 20625, 24375, 28125],
            plan.Samples.Select(s => s.TimestampMilliseconds));
        Assert.All(plan.Samples, s => Assert.Equal(0, s.SceneIndex));
        Assert.Equal(VideoFrameSamplingMode.Interval, plan.Mode);
        Assert.Equal("video-frame-sampling-story-v1-n24", plan.PolicyVersion);
    }

    [Fact]
    public void Multi_scene_clip_gets_a_still_from_each_scene()
    {
        VideoFrameSamplingPlan plan = VideoFrameStorySelector.Select(12_000, [3_000, 9_000], [], 3);

        Assert.Equal([1500L, 6000, 10500], plan.Samples.Select(s => s.TimestampMilliseconds));
        Assert.Equal([0, 1, 2], plan.Samples.Select(s => s.SceneIndex!.Value));
        Assert.Equal(VideoFrameSamplingMode.SceneBoundaries, plan.Mode);

        // A short last scene is still covered, and even sampling fills the rest.
        VideoFrameSamplingPlan tail = VideoFrameStorySelector.Select(30_000, [29_500], [], 24);
        Assert.Contains(tail.Samples, s => s.SceneIndex == 1);
        Assert.Equal(8, tail.Samples.Count);
    }

    [Fact]
    public void Very_short_clip_gets_one_still_and_long_clip_stops_at_the_cap()
    {
        Assert.Equal([300L], VideoFrameStorySelector.Select(600, [], [], 1)
            .Samples.Select(s => s.TimestampMilliseconds));
        Assert.Equal(24, VideoFrameStorySelector.Select(1_800_000, [], [], 24).Samples.Count);
        // The job's frame count is an upper bound.
        Assert.Equal(4, VideoFrameStorySelector.Select(1_800_000, [], [], 4).Samples.Count);
    }

    [Fact]
    public void Stills_keep_the_minimum_spacing_when_scenes_change_rapidly()
    {
        long[] cuts = Enumerable.Range(1, 39).Select(i => i * 500L).ToArray();
        VideoFrameSamplingPlan plan = VideoFrameStorySelector.Select(20_000, cuts, [], 24);

        Assert.InRange(plan.Samples.Count, 1, 5);
        Assert.All(plan.Samples.Zip(plan.Samples.Skip(1)), pair => Assert.True(
            pair.Second.TimestampMilliseconds - pair.First.TimestampMilliseconds >=
            VideoFrameStorySelector.MinimumSpacingMilliseconds));
    }

    [Fact]
    public void Face_times_are_only_a_hint_inside_the_same_scene()
    {
        // Near an even position: the face frame is preferred.
        VideoFrameSamplingPlan nudged = VideoFrameStorySelector.Select(30_000, [], [2_500], 24);
        Assert.Equal(2500, nudged.Samples[0].TimestampMilliseconds);
        Assert.Equal(8, nudged.Samples.Count);

        // Across a scene cut it is ignored.
        VideoFrameSamplingPlan scenes = VideoFrameStorySelector.Select(30_000, [2_000], [2_100], 24);
        Assert.Contains(scenes.Samples, s => s.TimestampMilliseconds == 1_000);
        Assert.DoesNotContain(scenes.Samples, s => s.TimestampMilliseconds == 2_100);
    }

    [Fact]
    public void Without_face_data_the_selection_is_the_same()
    {
        long[] cuts = [7_000, 19_000];
        Assert.Equal(
            VideoFrameStorySelector.Select(30_000, cuts, [], 24).Samples,
            VideoFrameStorySelector.Select(30_000, cuts, [29_999_000], 24).Samples);
    }

    [Fact]
    public void Near_duplicate_stills_are_dropped()
    {
        float[] a = [1, 0, 0], almostA = [0.99f, 0.05f, 0], b = [0, 1, 0];

        Assert.Equal([0, 2], VideoFrameStorySelector.KeepDistinct([a, almostA, b]));
        Assert.Equal([0], VideoFrameStorySelector.KeepDistinct([a, a, a]));
        Assert.Equal([0, 1, 2], VideoFrameStorySelector.KeepDistinct([a, b, a]));
    }

    [Fact]
    public void Scene_cuts_are_read_from_ffmpeg_metadata_output()
    {
        string output = "frame:0    pts:4100    pts_time:4.1\r\nlavfi.scene_score=0.512\r\n" +
                        "frame:1    pts:9250    pts_time:9.25\nlavfi.scene_score=0.700\n" +
                        "frame:2    pts:0       pts_time:0\n" +          // at the start: not a cut
                        "frame:3    pts:99000   pts_time:99\n";          // past the end: dropped
        Assert.Equal([4100L, 9250], VideoFrameStorySelector.ParseSceneCuts(output, 12_000));
        Assert.Empty(VideoFrameStorySelector.ParseSceneCuts("", 12_000));
        Assert.Throws<InvalidDataException>(() =>
            VideoFrameStorySelector.ParseSceneCuts("frame:0 pts:1 pts_time:abc\n", 12_000));

        string many = string.Concat(Enumerable.Range(1, 300)
            .Select(i => $"frame:{i} pts:{i} pts_time:{i / 10m}\n"));
        IReadOnlyList<long> thinned = VideoFrameStorySelector.ParseSceneCuts(many, 60_000);
        Assert.Equal(VideoFrameStorySelector.MaximumSceneCuts, thinned.Count);
        Assert.Equal(thinned.Order(), thinned);
    }

    [Fact]
    public void A_story_batch_must_carry_its_description_and_no_other_batch_may()
    {
        VideoFrameSamplingPlan plan = VideoFrameStorySelector.Select(12_000, [], [], 3);
        VideoFrameEvidenceProvenance provenance = new(
            AssetRevisionId.From(Guid.NewGuid()), plan.PolicyVersion, "wi0190-sdr-frame-jpeg-v1",
            "openai/clip-vit-base-patch32", new string('a', 64), "clip-image-preprocessing-v1")
        {
            CaptionModelId = "qwen2.5vl:3b",
            CaptionModelSha256 = new string('b', 64),
            CaptionPromptVersion = "video-frame-visible-v2",
            CombinePromptVersion = "video-story-combine-v1",
        };
        VideoFrameEvidenceItem[] items = plan.Samples.Select(s => new VideoFrameEvidenceItem(
            s.TimestampMilliseconds, s.SceneIndex, "A child runs on a beach.", [0.1f, 0.2f])).ToArray();
        VideoFrameEvidenceValidation Check(VideoFrameEvidenceBatch batch) =>
            VideoFrameEvidenceContract.Validate(plan, batch, batch.Provenance, true, false, true);

        Assert.True(Check(new(provenance, items, "A child runs along a beach, then sits down.")).Accepted);
        Assert.Equal("description-invalid", Check(new(provenance, items)).ReasonCode);
        Assert.Equal("description-invalid", Check(new(provenance, items, "Two\nlines.")).ReasonCode);
        Assert.Equal("description-invalid",
            Check(new(provenance, items, new string('x', 1201))).ReasonCode);
        Assert.Equal("description-invalid", Check(new(provenance with { CombinePromptVersion = null },
            items, "A child runs.")).ReasonCode);
    }
}
