namespace PhotoIdentity.Video;

/// <summary>
/// Which stored colour signalling the video lane can turn into a BT.709 SDR
/// copy (#1037). One rule in C# and the same rule as SQL; a test keeps them
/// in sync. BT.709 and 8-bit unmarked videos are treated as SDR; HLG is
/// tone-mapped. PQ/HDR10, Dolby-Vision-only (unmarked 10-bit) and anything
/// else are not admitted.
/// </summary>
public static class VideoColourSignal
{
    public const string Hlg = "arib-std-b67";

    public static bool IsHlg(string? transfer) => transfer == Hlg;

    public static bool IsUnmarked(string? transfer) =>
        transfer is null or "" or "unknown" or "unspecified";

    public static bool IsEightBit(string? pixelFormat) =>
        pixelFormat is "yuv420p" or "yuvj420p";

    public static bool IsSdr(string? transfer, string? pixelFormat) =>
        transfer == "bt709" || (IsUnmarked(transfer) && IsEightBit(pixelFormat));

    /// <summary>HLG is converted only from limited-range 8/10-bit 4:2:0 (the recipe's input).</summary>
    public static bool IsAdmitted(string? transfer, string? pixelFormat) =>
        IsSdr(transfer, pixelFormat) ||
        (IsHlg(transfer) && pixelFormat is "yuv420p" or "yuv420p10le");

    public static bool IsAdmitted(VideoRevisionInspection? inspection) =>
        inspection is not null &&
        IsAdmitted(inspection.ColorTransfer, inspection.PixelFormat);

    /// <summary>
    /// SQL for <see cref="IsSdr"/> over <c>alias.color_transfer</c>/<c>alias.pixel_format</c>.
    /// Never NULL, so <c>NOT</c> of a fragment is safe too.
    /// </summary>
    public static string SdrSql(string alias) =>
        $"COALESCE({alias}.color_transfer='bt709' OR " +
        $"(COALESCE({alias}.color_transfer,'') IN ('','unknown','unspecified') " +
        $"AND {alias}.pixel_format IN ('yuv420p','yuvj420p')),false)";

    public static string HlgSql(string alias) =>
        $"COALESCE({alias}.color_transfer='{Hlg}',false)";

    /// <summary>SQL for <see cref="IsAdmitted(string?, string?)"/>.</summary>
    public static string AdmittedSql(string alias) =>
        $"({SdrSql(alias)} OR ({HlgSql(alias)} AND " +
        $"COALESCE({alias}.pixel_format IN ('yuv420p','yuv420p10le'),false)))";

    /// <summary>Playable-proxy preset versions whose succeeded job counts as a playable copy.</summary>
    public const string PlayableProxyPresetsSql = """
        ('wi0188-sdr-h264-aac-720p-pilot-v1',
         'wi0189-sdr-h264-aac-540p-compact-v1',
         'wi0210-rec709-fullrange-720p-production-v1',
         'wi1037-hlg-tonemap-sdr-720p-v1',
         'wi1037-hlg-tonemap-sdr-540p-compact-v1')
        """;
}
