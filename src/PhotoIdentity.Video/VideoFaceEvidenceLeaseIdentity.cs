namespace PhotoIdentity.Video;

/// <summary>
/// Dedicated manual FaceEvidence lease identity. The older CLIP FrameEvidence
/// work type must never authorize native YuNet/SFace execution or publication.
/// </summary>
public static class VideoFaceEvidenceLeaseIdentity
{
    public const string Kind = "FaceEvidence";
    public const string PolicyVersion = VideoFrameSamplingPlanner.PolicyVersion;
    // v2: input seeking, 8–64 frames, tiled YuNet and faces to review (#971).
    public const string PresetVersion = "wi0155-native-sdr-face-jpeg-v2";
    public const int MinimumFrames = 8;
    public const int MaximumFrames = 64;
    public const string DetectorModelId = "yunet-2023mar-fp32";
    public const string DetectorSha256 =
        "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4";
    public const string EmbedderModelId = "sface-2021dec-fp32";
    public const string EmbedderSha256 =
        "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79";
    public const string AlignmentProtocol = "sface-five-point-v1";

    public static bool Matches(
        string? kind, string? policy, string? preset, int frames) =>
        kind == Kind && policy == PolicyVersion &&
        preset == PresetVersion && frames is >= 1 and <= MaximumFrames;

    /// <summary>One frame per second, at least 8 and at most 64, evenly spaced.</summary>
    public static IReadOnlyList<long> FrameTimestamps(long durationMilliseconds)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(durationMilliseconds, 1);
        int count = (int)Math.Clamp(
            Math.Round(durationMilliseconds / 1000d, MidpointRounding.AwayFromZero),
            MinimumFrames, MaximumFrames);
        return Enumerable.Range(0, count)
            .Select(i => Math.Min(durationMilliseconds - 1,
                (2L * i + 1) * durationMilliseconds / (2L * count)))
            .ToArray();
    }

    /// <summary>An inspected duration in whole milliseconds, as the producer plans it.</summary>
    public static long DurationMilliseconds(decimal seconds) =>
        (long)decimal.Round(seconds * 1_000m, 0, MidpointRounding.AwayFromZero);

    /// <summary>
    /// True only when the ordinal and timestamp are exactly a frame the producer
    /// sampled for a job of <paramref name="requestedFrames"/> frames, so a forged
    /// or stale observation cannot select an arbitrary source frame.
    /// </summary>
    public static bool IsPlannedFrame(
        decimal durationSeconds, int requestedFrames, int frameOrdinal,
        long timestampMilliseconds, out long durationMilliseconds)
    {
        durationMilliseconds = DurationMilliseconds(durationSeconds);
        if (durationMilliseconds < 1) return false;
        IReadOnlyList<long> plan = FrameTimestamps(durationMilliseconds);
        return plan.Count == requestedFrames &&
            frameOrdinal >= 0 && frameOrdinal < plan.Count &&
            plan[frameOrdinal] == timestampMilliseconds;
    }
}
