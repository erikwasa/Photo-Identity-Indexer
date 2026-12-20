using PhotoIdentity.Video;
using Xunit;

namespace PhotoIdentity.Core.Tests;

public sealed class VideoFaceFrameTimestampTests
{
    [Theory]
    [InlineData(200, 8)]
    [InlineData(2_000, 8)]
    [InlineData(8_400, 8)]
    [InlineData(30_000, 30)]
    [InlineData(64_000, 64)]
    [InlineData(600_000, 64)]
    [InlineData(3_600_000, 64)]
    public void One_frame_per_second_at_least_8_and_at_most_64(long durationMs, int expected)
    {
        IReadOnlyList<long> frames = VideoFaceEvidenceLeaseIdentity.FrameTimestamps(durationMs);

        Assert.Equal(expected, frames.Count);
        Assert.All(frames, time => Assert.InRange(time, 0, durationMs - 1));
        Assert.Equal(frames.Order(), frames);
        Assert.Equal(frames.Count, frames.Distinct().Count());
    }

    [Fact]
    public void Frames_are_evenly_spaced_at_the_middle_of_each_slot()
    {
        Assert.Equal([500, 1500, 2500, 3500, 4500, 5500, 6500, 7500],
            VideoFaceEvidenceLeaseIdentity.FrameTimestamps(8_000));

        IReadOnlyList<long> tenMinutes = VideoFaceEvidenceLeaseIdentity.FrameTimestamps(640_000);
        Assert.Equal(5_000, tenMinutes[0]);
        Assert.All(tenMinutes.Zip(tenMinutes.Skip(1)), pair => Assert.Equal(10_000, pair.Second - pair.First));
    }

    [Fact]
    public void Only_a_frame_the_producer_sampled_is_accepted()
    {
        // 20 s → 20 frames at 500, 1500, … 19500 ms (#971).
        Assert.True(VideoFaceEvidenceLeaseIdentity.IsPlannedFrame(
            20m, 20, 7, 7_500, out long duration));
        Assert.Equal(20_000, duration);
        Assert.True(VideoFaceEvidenceLeaseIdentity.IsPlannedFrame(20m, 20, 19, 19_500, out _));

        Assert.False(VideoFaceEvidenceLeaseIdentity.IsPlannedFrame(20m, 20, 7, 7_000, out _));
        Assert.False(VideoFaceEvidenceLeaseIdentity.IsPlannedFrame(20m, 20, 20, 19_500, out _));
        Assert.False(VideoFaceEvidenceLeaseIdentity.IsPlannedFrame(20m, 20, -1, 500, out _));
        Assert.False(VideoFaceEvidenceLeaseIdentity.IsPlannedFrame(20m, 4, 0, 500, out _));
        Assert.False(VideoFaceEvidenceLeaseIdentity.IsPlannedFrame(0m, 8, 0, 0, out _));
    }

    [Fact]
    public void Leases_allow_up_to_64_frames()
    {
        Assert.True(VideoFaceEvidenceLeaseIdentity.Matches(
            VideoFaceEvidenceLeaseIdentity.Kind, VideoFaceEvidenceLeaseIdentity.PolicyVersion,
            VideoFaceEvidenceLeaseIdentity.PresetVersion, 64));
        Assert.False(VideoFaceEvidenceLeaseIdentity.Matches(
            VideoFaceEvidenceLeaseIdentity.Kind, VideoFaceEvidenceLeaseIdentity.PolicyVersion,
            VideoFaceEvidenceLeaseIdentity.PresetVersion, 65));
        Assert.False(VideoFaceEvidenceLeaseIdentity.Matches(
            VideoFaceEvidenceLeaseIdentity.Kind, VideoFaceEvidenceLeaseIdentity.PolicyVersion,
            "wi0155-native-sdr-face-jpeg-v1", 4));
    }
}
