using System.Text.RegularExpressions;
using PhotoIdentity.Core.Catalogue;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Sources;

namespace PhotoIdentity.VideoProcessing;

/// <summary>Builds the persisted inspection record for a probed video and checks its source observation.</summary>
public static class VideoSourceInspection
{
    public const string InspectionProfile = "wi0212-ffprobe-metadata-v3";

    public static VideoRevisionInspection BuildInspection(
        AssetRevisionId revision, VideoPilotMetadata media, string toolHash, DateTimeOffset inspectedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(media);
        bool supported = IsSupported(media);
        decimal? duration = media.DurationSeconds is double s && double.IsFinite(s) && s >= 0 && s <= 600
            ? decimal.Round((decimal)s, 6, MidpointRounding.AwayFromZero) : null;
        string? rate = media.AverageFrameRate is string raw &&
                       Regex.IsMatch(raw, @"^[0-9]+/[1-9][0-9]*$") ? raw : null;
        // Only the parser's explicit-offset embedded timestamp and validated
        // ISO-6709 coordinates are persisted; unknown fields remain NULL.
        // Camera tags are local-sensitive metadata, never CLI diagnostic output.
        return new(revision, supported ? "supported" : "unsupported",
            supported ? null : "unsupported_codec_or_profile",
            media.Container, media.VideoCodec, media.Profile, media.AudioCodec,
            media.PixelFormat, media.ColorTransfer, media.Width, media.Height,
            media.RotationDegrees, duration, rate,
            media.CaptureAtUtc, media.CaptureTimeProvenance,
            media.CameraMake, media.CameraModel,
            media.GpsLatitude, media.GpsLongitude,
            inspectedAtUtc.ToUniversalTime(), toolHash, InspectionProfile)
        {
            VideoBitrateBps = media.VideoBitrateBps,
            AudioSampleRateHz = media.AudioSampleRateHz,
            AudioChannels = media.AudioChannels,
            AudioChannelLayout = media.AudioChannelLayout
        };
    }

    public static bool MatchesObservation(SourceAsset asset, FileInfo file)
    {
        file.Refresh();
        return file.Exists && file.Length == asset.SizeBytes &&
               file.LastWriteTimeUtc == asset.LastWriteTimeUtc.UtcDateTime;
    }

    public static bool IsSupported(VideoPilotMetadata m) =>
        (m.VideoCodec == "h264" && m.Profile is ("Main" or "High") ||
         m.VideoCodec == "hevc" && m.Profile is ("Main" or "Main 10")) &&
        m.Width is > 0 and <= 8192 && m.Height is > 0 and <= 8192 &&
        m.DurationSeconds is >= 0 and <= 600;
}
