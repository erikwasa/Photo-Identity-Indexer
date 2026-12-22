namespace PhotoIdentity.Video;

/// <summary>
/// The largest original the video lane processes (playable version and faces), and the
/// reason shown for a video over a limit (#1067).
/// </summary>
public static class VideoInputLimits
{
    public const long MaximumSourceBytes = 256L * 1024 * 1024;
    public const int MaximumDurationSeconds = 600;
    public const string TooLarge = "too-large", TooLong = "too-long";

    /// <summary>Codec, profile and dimensions the inspection accepts, whatever the duration.</summary>
    public static bool IsSupportedFormat(string? codec, string? profile, int? width, int? height) =>
        ((codec == "h264" && profile is "Main" or "High") ||
         (codec == "hevc" && profile is "Main" or "Main 10")) &&
        width is > 0 and <= 8192 && height is > 0 and <= 8192;

    /// <summary>
    /// Inspection stores no duration for a video over the limit, only "unsupported", so a
    /// supported format without a duration is over it.
    /// </summary>
    public static string? OverLimitReason(
        long sizeBytes, decimal? durationSeconds, bool unsupportedWithSupportedFormat) =>
        sizeBytes > MaximumSourceBytes ? TooLarge
        : durationSeconds > MaximumDurationSeconds ||
          (durationSeconds is null && unsupportedWithSupportedFormat) ? TooLong
        : null;
}
