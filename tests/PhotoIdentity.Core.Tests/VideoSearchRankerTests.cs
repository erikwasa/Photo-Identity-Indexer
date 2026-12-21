using PhotoIdentity.Video;

namespace PhotoIdentity.Core.Tests;

public sealed class VideoSearchRankerTests
{
    private static readonly string[] SemanticAndCaptionSources = ["semantic", "caption"];
    private static readonly string[] SemanticSources = ["semantic"];
    private static readonly string[] CaptionSources = ["caption"];

    private static readonly string Hash = new('a', 64);
    private static readonly Guid First = Guid.Parse("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Second = Guid.Parse("00000000-0000-0000-0000-000000000002");

    private static VideoSearchCandidate Clip(Guid id, params VideoSearchFrame[] frames) =>
        new(id, "interval-v2-n2", "clip-model", Hash, "image-v1",
            "caption-model", "prompt-v1", frames);

    private static VideoSearchFrame Frame(long ms, string caption, params float[] vector) =>
        new(ms, caption, vector);

    [Fact]
    public void One_video_gets_only_one_fusion_vote_per_evidence_stream()
    {
        var videos = new[]
        {
            Clip(First,
                Frame(1000, "Dog on the beach", 1, 0),
                Frame(2000, "Dog jumping at the beach", 1, 0)),
            Clip(Second, Frame(1000, "A car", 0, 1))
        };
        var found = VideoSearchRanker.Rank(videos, "dog beach", "combined", 10,
            [1, 0], "clip-model", Hash, "image-v1");
        Assert.Equal(2, found.Count);
        Assert.Equal(First, found[0].RevisionId);
        Assert.Equal(SemanticAndCaptionSources, found[0].Sources);
        Assert.Equal(1000L, found[0].TimestampMilliseconds);
        Assert.Equal("interval-v2-n2", found[0].SamplingPolicyVersion);
        Assert.Equal("caption-model", found[0].CaptionModelId);
        Assert.Equal(First, Assert.Single(found, x => x.RevisionId == First).RevisionId);
    }

    [Fact]
    public void Caption_mode_works_without_any_model_and_does_not_return_other_videos()
    {
        var found = VideoSearchRanker.Rank([
            Clip(First, Frame(0, "Swedish summer day", 1, 0)),
            Clip(Second, Frame(0, "Winter snow", 0, 1))
        ], "summer", "caption", 10);
        VideoSearchHit result = Assert.Single(found);
        Assert.Equal(First, result.RevisionId);
        Assert.Equal(CaptionSources, result.Sources);
        Assert.Null(result.SemanticScore);
    }

    [Fact]
    public void Visual_search_requires_exact_matching_model_provenance()
    {
        var clips = new[] { Clip(First, Frame(0, "Unrelated", 1, 0)) };
        Assert.Empty(VideoSearchRanker.Rank(clips, "beach", "semantic", 10,
            [1, 0], "clip-model", new string('b', 64), "image-v1"));
        VideoSearchHit hit = Assert.Single(VideoSearchRanker.Rank(clips, "beach", "semantic",
            10, [1, 0], "clip-model", Hash, "image-v1"));
        Assert.Equal(SemanticSources, hit.Sources);
        Assert.Equal(0L, hit.TimestampMilliseconds);
    }

    [Fact]
    public void Combined_search_keeps_caption_fallback_when_clip_model_is_missing()
    {
        VideoSearchHit hit = Assert.Single(VideoSearchRanker.Rank([
            Clip(First, Frame(1000, "People walking along a road", 0, 1))
        ], "walking", "combined", 5));
        Assert.Null(hit.SemanticScore);
        Assert.NotNull(hit.CaptionScore);
        Assert.Equal(CaptionSources, hit.Sources);
    }

    [Fact]
    public void Duplicate_revisions_and_unordered_timestamps_fail_closed()
    {
        var valid = Clip(First, Frame(100, "A dog", 1, 0));
        Assert.Throws<ArgumentException>(() => VideoSearchRanker.Rank(
            [valid, valid], "dog", "caption", 10));
        Assert.Throws<ArgumentException>(() => VideoSearchRanker.Rank(
            [Clip(Second, Frame(200, "dog", 1, 0),
                Frame(200, "dog", 1, 0))], "dog", "caption", 10));
    }

    [Fact]
    public void The_video_description_is_searched_where_frame_captions_are()
    {
        VideoSearchCandidate described = Clip(First,
            Frame(1000, "A child stands on a beach", 1, 0),
            Frame(5000, "A dog runs into the water", 1, 0)) with
        {
            Description = "A child stands on a beach, then a dog runs into the water and the child follows it.",
        };
        VideoSearchCandidate plain = Clip(Second, Frame(0, "A child in a kitchen", 0, 1));

        // Only the description holds both words: it wins and is shown, at the best still.
        VideoSearchHit hit = VideoSearchRanker.Rank([described, plain], "child follows", "caption", 10)[0];
        Assert.Equal(First, hit.RevisionId);
        Assert.Equal(described.Description, hit.Caption);
        Assert.Equal(1000L, hit.TimestampMilliseconds);

        // Only the description matches: the hit opens at the first still.
        VideoSearchHit only = Assert.Single(VideoSearchRanker.Rank([described], "follows", "caption", 10));
        Assert.Equal(described.Description, only.Caption);
        Assert.Equal(1000L, only.TimestampMilliseconds);

        // A frame caption that matches as well as the description keeps its own text.
        VideoSearchHit frame = Assert.Single(VideoSearchRanker.Rank([described], "dog", "caption", 10));
        Assert.Equal("A dog runs into the water", frame.Caption);
        Assert.Equal(5000L, frame.TimestampMilliseconds);
    }
}
