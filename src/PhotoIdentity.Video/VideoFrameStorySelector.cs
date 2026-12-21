using System.Globalization;

namespace PhotoIdentity.Video;

/// <summary>
/// #1052: which stills describe what happens in a video. Positions come from the video itself:
/// scene cuts found on the playable copy plus even sampling, so a long single-shot clip is still
/// covered. Face timestamps from Analysis are only a hint between nearby positions. Pure: no
/// media, models or catalogue access.
/// </summary>
public static class VideoFrameStorySelector
{
    public const string PolicyPrefix = "video-frame-sampling-story-v1-n";
    /// <summary>The cap: the frame-evidence, search and ranker bound.</summary>
    public const int MaximumFrames = VideoFrameSamplingPlanner.HardMaximumFrames;
    public const long MillisecondsPerFrame = 4_000;
    public const long MinimumSpacingMilliseconds = 1_000;
    /// <summary>FFmpeg <c>scene</c> score above which a frame starts a new scene.</summary>
    public const string SceneThreshold = "0.30";
    /// <summary>A frame this similar (CLIP cosine) to the previous kept frame is a near-duplicate.</summary>
    public const double DuplicateCosine = 0.97;
    public const int MaximumSceneCuts = VideoFrameSamplingPlanner.HardMaximumSceneBoundaries;
    private const int MaximumFaceHints = 512;

    public static string Policy(int frames) =>
        frames is >= 1 and <= MaximumFrames
            ? PolicyPrefix + frames.ToString(CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(frames));

    public static bool IsPolicy(string? policyVersion, int requestedFrames) =>
        requestedFrames is >= 1 and <= MaximumFrames && policyVersion == Policy(requestedFrames);

    /// <summary>One still per 4 s of clip, at least 1 s apart, at most <see cref="MaximumFrames"/>.</summary>
    public static int FrameCount(long durationMs)
    {
        if (durationMs is < 200 or > 3_600_000)
            throw new ArgumentOutOfRangeException(nameof(durationMs));
        long byLength = (durationMs + MillisecondsPerFrame - 1) / MillisecondsPerFrame;
        long bySpacing = Math.Max(1, durationMs / MinimumSpacingMilliseconds);
        return (int)Math.Min(Math.Min(byLength, bySpacing), MaximumFrames);
    }

    public static VideoFrameSamplingPlan Select(long durationMs, IReadOnlyList<long> sceneCutsMs,
        IReadOnlyList<long> faceHintsMs, int maximumFrames)
    {
        ArgumentNullException.ThrowIfNull(sceneCutsMs);
        ArgumentNullException.ThrowIfNull(faceHintsMs);
        string policy = Policy(maximumFrames);
        int target = Math.Min(FrameCount(durationMs), maximumFrames);
        if (sceneCutsMs.Count > MaximumSceneCuts)
            throw new ArgumentException("Too many scene cuts.", nameof(sceneCutsMs));
        List<long> bounds = [0];
        foreach (long cut in sceneCutsMs)
        {
            if (cut <= bounds[^1] || cut >= durationMs)
                throw new ArgumentException("Scene cuts must be strictly increasing inside the clip.",
                    nameof(sceneCutsMs));
            bounds.Add(cut);
        }
        bounds.Add(durationMs);
        int scenes = bounds.Count - 1;
        long[] faces = faceHintsMs.Where(t => t >= 0 && t < durationMs)
            .Distinct().Order().Take(MaximumFaceHints).ToArray();

        int SceneOf(long time)
        {
            int scene = 0;
            while (scene + 1 < scenes && bounds[scene + 1] <= time) scene++;
            return scene;
        }

        // One still from the middle of each scene (spread over the clip when there are more
        // scenes than stills), then evenly spaced stills fill the rest.
        List<long> candidates = [];
        if (scenes > 1)
        {
            int picks = Math.Min(scenes, target);
            for (int i = 0; i < picks; i++)
            {
                int scene = scenes <= target ? i : (int)((long)(2 * i + 1) * scenes / (2 * target));
                candidates.Add((bounds[scene] + bounds[scene + 1]) / 2);
            }
        }
        for (int i = 0; i < target; i++)
            candidates.Add(Math.Min(durationMs * (2 * i + 1) / (2 * target), durationMs - 1));

        // A face frame is preferred to a nearby candidate in the same scene.
        long window = Math.Max(MinimumSpacingMilliseconds / 2, durationMs / (2 * target));
        long Nudge(long time)
        {
            int scene = SceneOf(time);
            long? best = null;
            foreach (long face in faces)
                if (Math.Abs(face - time) <= window && SceneOf(face) == scene &&
                    (best is null || Math.Abs(face - time) < Math.Abs(best.Value - time)))
                    best = face;
            return best ?? time;
        }

        List<VideoFrameSample> chosen = [];
        foreach (long candidate in candidates)
        {
            if (chosen.Count >= target) break;
            long time = Nudge(candidate);
            if (chosen.Any(x => Math.Abs(x.TimestampMilliseconds - time) < MinimumSpacingMilliseconds))
                continue;
            chosen.Add(new VideoFrameSample(time, SceneOf(time)));
        }
        chosen.Sort((a, b) => a.TimestampMilliseconds.CompareTo(b.TimestampMilliseconds));
        return new VideoFrameSamplingPlan(policy,
            scenes > 1 ? VideoFrameSamplingMode.SceneBoundaries : VideoFrameSamplingMode.Interval,
            durationMs, chosen.Count * 1_000L, chosen.AsReadOnly());
    }

    /// <summary>Indices of frames to keep: the first, then each one that is not a near-duplicate
    /// of the previous kept frame.</summary>
    public static int[] KeepDistinct(IReadOnlyList<IReadOnlyList<float>> embeddings,
        double threshold = DuplicateCosine)
    {
        ArgumentNullException.ThrowIfNull(embeddings);
        List<int> kept = [];
        for (int i = 0; i < embeddings.Count; i++)
            if (kept.Count == 0 || Cosine(embeddings[kept[^1]], embeddings[i]) < threshold)
                kept.Add(i);
        return kept.ToArray();
    }

    private static double Cosine(IReadOnlyList<float> a, IReadOnlyList<float> b)
    {
        if (a.Count != b.Count || a.Count == 0)
            throw new ArgumentException("Frame embeddings must share one dimension.");
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < a.Count; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }
        return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
    }

    /// <summary>
    /// Reads FFmpeg <c>metadata=print</c> output (one <c>frame:… pts_time:…</c> line per scene
    /// change). Cuts outside the clip or out of order are dropped; more than
    /// <see cref="MaximumSceneCuts"/> are thinned evenly. Unreadable output is an error.
    /// </summary>
    public static IReadOnlyList<long> ParseSceneCuts(string output, long durationMs)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Scene detection output is too large.");
        List<long> cuts = [];
        foreach (string line in output.Split('\n'))
        {
            if (!line.StartsWith("frame:", StringComparison.Ordinal)) continue;
            int at = line.IndexOf("pts_time:", StringComparison.Ordinal);
            if (at < 0 || !decimal.TryParse(line[(at + "pts_time:".Length)..].Trim(),
                    NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds))
                throw new InvalidDataException("Scene detection output is not readable.");
            long time = (long)decimal.Round(seconds * 1000m, 0, MidpointRounding.AwayFromZero);
            if (time > 0 && time < durationMs && (cuts.Count == 0 || time > cuts[^1]))
                cuts.Add(time);
        }
        if (cuts.Count <= MaximumSceneCuts) return cuts;
        return Enumerable.Range(0, MaximumSceneCuts)
            .Select(i => cuts[(int)((long)i * cuts.Count / MaximumSceneCuts)]).ToArray();
    }
}
