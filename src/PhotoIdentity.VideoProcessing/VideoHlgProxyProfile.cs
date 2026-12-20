using System.Text.Json;
using PhotoIdentity.Video;

namespace PhotoIdentity.VideoProcessing;

/// <summary>
/// #1037 HLG (arib-std-b67) to SDR BT.709 recipe: one standard zscale/tonemap
/// chain, no tuning. Proxies are scaled down BEFORE tone mapping so a 4K
/// source is never converted to linear light at full size; face frames keep
/// their native size. PQ/HDR10 and Dolby-Vision-only inputs are not covered.
/// </summary>
public static class VideoHlgProxyProfile
{
    /// <summary>HLG BT.2020 to linear light, hable tone map, BT.709 limited range.</summary>
    public const string ToneMap =
        "zscale=tin=arib-std-b67:pin=bt2020:min=bt2020nc:rin=tv:t=linear:npl=100," +
        "format=gbrpf32le,zscale=p=bt709,tonemap=tonemap=hable:desat=0," +
        "zscale=t=bt709:m=bt709:r=tv,format=yuv420p";

    public static bool Eligible(VideoRevisionInspection? input) =>
        input is
        {
            InspectionStatus: "supported",
            ColorTransfer: VideoColourSignal.Hlg,
            VideoCodec: "h264" or "hevc",
            PixelFormat: "yuv420p" or "yuv420p10le",
            CodedWidth: >= 16 and <= 4096,
            CodedHeight: >= 16 and <= 4096,
            DurationSeconds: >= 0.2m and <= 600m,
            DisplayRotationDegrees: 0 or 90 or -90 or 180 or -180
        } &&
        input.AudioCodec is null or "aac" or "pcm_s16le" or "pcm_s24le";

    /// <summary>
    /// The baseline 720p arguments with only the filter replaced; the compact
    /// profile swaps the scale size and rates as it does for the other recipes.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(string stagedFile, string toolWorkspace)
    {
        string[] args = [.. VideoProxyCandidateProfile.BuildArguments(stagedFile, toolWorkspace)];
        int filter = Array.IndexOf(args, "-vf");
        if (filter < 0 || filter == args.Length - 1)
            throw new InvalidOperationException("The baseline encoder profile is incomplete.");
        args[filter + 1] =
            "scale=w=720:h=720:force_original_aspect_ratio=decrease:force_divisible_by=2," +
            ToneMap + ",fps=30";
        return args;
    }

    /// <summary>
    /// Prove on the staged, SHA-checked copy that the stream really is HLG
    /// BT.2020 as registered, so the fixed recipe fits it. Uses the same
    /// bounded FFprobe arguments as the full-range check.
    /// </summary>
    public static void ValidateInputProbeJson(
        ReadOnlySpan<byte> utf8, VideoRevisionInspection? current)
    {
        if (!Eligible(current))
            throw new VideoFullRangeInputRejectionException("source-registered-class-ineligible");
        if (utf8.Length is < 20 or > 65536)
            throw new VideoFullRangeInputRejectionException("source-probe-data-invalid");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(utf8.ToArray(), new JsonDocumentOptions { MaxDepth = 12 });
        }
        catch (JsonException)
        {
            throw new VideoFullRangeInputRejectionException("source-probe-data-invalid");
        }
        using (document)
        {
            if (!document.RootElement.TryGetProperty("streams", out JsonElement streams) ||
                streams.ValueKind != JsonValueKind.Array)
                throw new VideoFullRangeInputRejectionException("source-stream-layout-unsupported");
            JsonElement[] videos = [.. streams.EnumerateArray()
                .Where(s => Text(s, "codec_type") == "video")];
            if (videos.Length != 1)
                throw new VideoFullRangeInputRejectionException("source-stream-layout-unsupported");
            JsonElement video = videos[0];
            if (Text(video, "codec_name") != current!.VideoCodec)
                throw new VideoFullRangeInputRejectionException("source-video-codec-mismatch");
            if (Text(video, "pix_fmt") != current.PixelFormat)
                throw new VideoFullRangeInputRejectionException("source-pixel-format-unproven");
            if (Text(video, "color_transfer") != VideoColourSignal.Hlg ||
                Text(video, "color_primaries") != "bt2020" ||
                Text(video, "color_space") is not ("bt2020nc" or "bt2020c"))
                throw new VideoFullRangeInputRejectionException("source-hlg-signalling-unproven");
            if (!video.TryGetProperty("width", out JsonElement w) || !w.TryGetInt32(out int width) ||
                !video.TryGetProperty("height", out JsonElement h) || !h.TryGetInt32(out int height) ||
                width != current.CodedWidth || height != current.CodedHeight)
                throw new VideoFullRangeInputRejectionException("source-geometry-mismatch");
        }
    }

    private static string? Text(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(key, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
