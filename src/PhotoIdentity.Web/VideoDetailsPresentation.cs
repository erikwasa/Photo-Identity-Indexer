using System.Globalization;
using PhotoIdentity.Web.Contracts;

namespace PhotoIdentity.Web;

/// <summary>
/// Browser-local recording-time edits are textual on purpose: native
/// datetime-local inputs may display a different locale format and Blazor may
/// deliver their change values as DateTime rather than invariant text.
/// The wire API continues receiving an explicit-offset ISO 8601 instant.
/// </summary>
public static class VideoDetailsPresentation
{
    public const string LocalRecordingTimePattern = "yyyy-MM-dd HH:mm";

    public static string FormatLocalRecordingTimeInput(DateTimeOffset? instant) =>
        instant?.ToLocalTime().ToString(LocalRecordingTimePattern, CultureInfo.InvariantCulture) ?? "";

    public static bool TryParseLocalRecordingTime(
        string? input, TimeZoneInfo timeZone, out DateTimeOffset instant, out string? error)
    {
        ArgumentNullException.ThrowIfNull(timeZone);
        instant = default;
        if (!DateTime.TryParseExact(input?.Trim(), LocalRecordingTimePattern,
                CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime wallClock))
        {
            error = "Enter a valid local recording date and time (YYYY-MM-DD HH:MM).";
            return false;
        }

        // Never guess which instant an ambiguous fall-back clock reading meant,
        // or normalize a clock reading that never existed during spring-forward.
        if (timeZone.IsAmbiguousTime(wallClock) || timeZone.IsInvalidTime(wallClock))
        {
            error = "This local time is ambiguous or does not exist because of daylight-saving time. Choose another time.";
            return false;
        }

        instant = new DateTimeOffset(wallClock, timeZone.GetUtcOffset(wallClock));
        error = null;
        return true;
    }

    /// <summary>Use the encoded video stream bitrate only; it is not a quality score.</summary>
    public static string FormatVideoBitrate(long? bitsPerSecond) =>
        bitsPerSecond is > 0
            ? (bitsPerSecond.Value / 1_000_000d).ToString("0.##", CultureInfo.InvariantCulture) + " Mb/s"
            : "Unknown";

    public static string FormatAudioDetails(
        string? codec, int? channels, string? layout, int? sampleRateHz)
    {
        string? friendlyCodec = codec?.ToLowerInvariant() switch
        {
            "aac" => "AAC",
            "mp3" => "MP3",
            "opus" => "Opus",
            "pcm_s16le" => "PCM (16-bit)",
            null or "" => null,
            _ => codec
        };
        string? friendlyLayout = layout?.Trim().ToLowerInvariant() switch
        {
            "mono" => "Mono",
            "stereo" => "Stereo",
            null or "" => channels switch { 1 => "Mono", 2 => "Stereo", > 2 => channels + " channels", _ => null },
            _ => layout?.Trim()
        };
        string? sampling = sampleRateHz is > 0
            ? (sampleRateHz.Value / 1000d).ToString("0.###", CultureInfo.InvariantCulture) + " kHz"
            : null;
        string[] known = new[] { friendlyCodec, friendlyLayout, sampling }
            .Where(static x => !string.IsNullOrWhiteSpace(x))
            .Select(static x => x!)
            .ToArray();
        return known.Length > 0 ? string.Join(" · ", known) : "Unknown";
    }

    public static string FormatProcessingStepName(string step) => step switch
    {
        "added" => "Added to catalogue",
        "inspected" => "Inspected",
        "playable" => "Playable version",
        "poster" => "Poster",
        "faces" => "Faces",
        "captions" => "Captions",
        "location" => "Location",
        _ => step,
    };

    /// <summary>Done (local date) · not done yet · skipped (reason) · failed (code), plus the
    /// face outcome and location wording the details page shows.</summary>
    public static string FormatProcessingStep(
        string step, string state, DateTimeOffset? atUtc, string? reason, int? faceCount)
    {
        if (state == "skipped")
            return reason == "no-gps" ? "No GPS in the video" : $"Skipped ({FormatSkipReason(reason)})";
        if (state == "failed")
            return step == "poster" ? $"Failed: {FormatFailureReason(step, reason)}"
                : $"Failed, attempts used up ({reason ?? "unknown"})";
        if (state != "done") return "Not done yet";
        string text = atUtc is DateTimeOffset date
            ? "Done " + date.ToLocalTime().ToString(LocalRecordingTimePattern, CultureInfo.InvariantCulture)
            : "Done";
        if (step == "faces" && faceCount is int count)
            text += count == 0 ? " · no faces in the checked frames" : count == 1 ? " · 1 face found" : $" · {count} faces found";
        if (step == "location" && reason == "manual") text += " · set manually";
        return text;
    }

    /// <summary>The size and duration limits in plain words (#1067); other reason codes as they are.</summary>
    public static string FormatSkipReason(string? reason) => reason switch
    {
        "too-large" => "over the 256 MB size limit",
        "too-long" => "over the 10-minute limit",
        _ => reason ?? "unknown",
    };

    /// <summary>Why a poster could not be made, in plain words (#1077); other steps' codes as they are.</summary>
    public static string FormatFailureReason(string step, string? code) => (step, code) switch
    {
        ("poster", "playable-damaged") => "the playable version is damaged",
        ("poster", "input-check-failed") => "the playable version could not be read as a video",
        ("poster", "no-frame") => "no picture could be taken from the video",
        ("poster", "output-check-failed") => "the finished picture did not pass its check",
        ("poster", "destination-exists") => "an unregistered poster file is in the way",
        ("poster", "timeout") => "it took too long",
        ("poster", "proxy-unavailable") => "a needed file could not be read or written",
        ("poster", "not-current") => "the video changed or already has a poster",
        ("poster", "worker-error") => "an unexpected error",
        // Recorded before #1077, when a dark or very short video was refused.
        ("poster", "invalid-output") => "an older check refused the picture; Retry on the Archive page",
        _ => FormatSkipReason(code),
    };

    public static string ProcessingMarkerGlyph(string state) => state switch
    {
        "done" => "✓",
        "failed" => "!",
        "skipped" => "–",
        _ => "·",
    };

    public static string FormatFrameRate(string? rational)
    {
        string[] parts = (rational ?? "").Split('/');
        if (parts.Length != 2 ||
            !double.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out double numerator) ||
            !double.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out double denominator) ||
            numerator <= 0 || denominator <= 0 ||
            !double.IsFinite(numerator / denominator))
            return "Unknown";

        double nearest = Math.Round(numerator / denominator, 0, MidpointRounding.AwayFromZero);
        return nearest.ToString("0", CultureInfo.InvariantCulture) + " fps";
    }

    /// <summary>The facts the details page lists, and the names of those the catalogue doesn't know.</summary>
    public static (IReadOnlyList<(string Label, string Value)> Known, IReadOnlyList<string> Unknown) Facts(
        VideoDetailsResponse details)
    {
        bool corrected = details.CaptureSource == "manual";
        List<(string Label, string Value)> all =
        [
            ("Recorded (local time)", FormatLocalTime(details.EffectiveCaptureAtUtc) +
                (corrected ? " (manually corrected)" : "")),
            ("Place", details.Place is { } place ? $"{place.Value} ({place.Source})"
                : details.ManualPlaceOverride ? "Manually cleared" : "Unknown"),
            ("Embedded GPS", details is { Latitude: double lat, Longitude: double lon }
                ? string.Create(CultureInfo.InvariantCulture, $"{lat:F6}, {lon:F6}") : "Unknown"),
            ("Device make", details.CameraMake ?? "Unknown"),
            ("Camera / model", details.CameraModel ?? "Unknown"),
            ("Resolution", FormatResolution(details)),
            ("Orientation", FormatOrientation(details)),
            ("Frame rate", FormatFrameRate(details.AverageFrameRate)),
            ("Video codec", FormatVideoCodec(details.VideoCodec)),
            ("Video bitrate", FormatVideoBitrate(details.VideoBitrateBps)),
            ("Bit depth", FormatBitDepth(details.PixelFormat)),
            ("HDR / transfer", FormatTransfer(details.ColorTransfer)),
            ("Audio", FormatAudioDetails(details.AudioCodec, details.AudioChannels,
                details.AudioChannelLayout, details.AudioSampleRateHz)),
        ];
        if (corrected)
            all.Insert(1, ("Original recording time", FormatLocalTime(details.ExtractedCaptureAtUtc)));
        return (all.Where(fact => fact.Value != "Unknown").ToArray(),
            all.Where(fact => fact.Value == "Unknown").Select(fact => fact.Label).ToArray());
    }

    /// <summary>What is missing in the picture area; null when both poster and video are there.</summary>
    public static string? MissingMedia(bool hasPoster, bool hasPlayable, bool playbackFailed) =>
        playbackFailed ? "The playable version can't be played."
        : (hasPoster, hasPlayable) switch
        {
            (true, true) => null,
            (true, false) => "No playable version yet.",
            (false, true) => "No poster yet. Press play to see the video.",
            _ => "No poster or playable version yet.",
        };

    public const int MaximumPersonMatches = 6;

    /// <summary>People to offer for the typed text: none before typing, never one already on the
    /// video, names starting with the text first. One more than shown when there are more.</summary>
    public static IReadOnlyList<VideoDetailsPersonPickerEntry> MatchPeople(
        IEnumerable<VideoDetailsPersonPickerEntry> people, IEnumerable<VideoDetailsPersonResponse> tagged,
        string? search)
    {
        string text = search?.Trim() ?? "";
        if (text.Length == 0) return [];
        HashSet<string> skip = [.. tagged.Select(person => person.Id)];
        return people
            .Where(person => !skip.Contains(person.Id) &&
                person.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(person => person.DisplayName.StartsWith(text, StringComparison.OrdinalIgnoreCase))
            .ThenBy(person => person.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Take(MaximumPersonMatches + 1)
            .ToArray();
    }

    private static string FormatLocalTime(DateTimeOffset? instant) =>
        instant?.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "Unknown";

    private static string FormatOrientation(VideoDetailsResponse details)
    {
        if (details.Width is not int w || details.Height is not int h) return "Unknown";
        if (details.RotationDegrees is int rotation && Math.Abs(rotation % 180) == 90)
            (w, h) = (h, w);
        return h > w ? "Portrait" : w > h ? "Landscape" : "Square";
    }

    private static string FormatVideoCodec(string? codec) => codec?.ToLowerInvariant() switch
    {
        "h264" => "H.264",
        "hevc" => "H.265 / HEVC",
        "av1" => "AV1",
        "vp9" => "VP9",
        "mpeg4" => "MPEG-4",
        null or "" => "Unknown",
        _ => codec ?? "Unknown"
    };

    private static string FormatBitDepth(string? pixelFormat)
    {
        if (string.IsNullOrWhiteSpace(pixelFormat)) return "Unknown";
        string fmt = pixelFormat.ToLowerInvariant();
        foreach (int depth in new[] { 16, 14, 12, 10 })
            if (fmt.Contains("p" + depth, StringComparison.Ordinal) ||
                fmt.StartsWith("p0" + depth, StringComparison.Ordinal))
                return depth + "-bit";
        return fmt is "yuv420p" or "yuvj420p" or "yuv422p" or "yuv444p" or "nv12"
            ? "8-bit" : "Unknown";
    }

    private static string FormatTransfer(string? transfer) => transfer?.ToLowerInvariant() switch
    {
        "arib-std-b67" => "HDR (HLG)",
        "smpte2084" => "HDR (PQ)",
        "bt709" => "SDR (BT.709)",
        null or "" => "Unknown",
        _ => transfer
    };

    private static string FormatResolution(VideoDetailsResponse details)
    {
        if (details.Width is not int w || details.Height is not int h)
            return "Unknown";
        if (details.RotationDegrees is int rotation && Math.Abs(rotation % 180) == 90)
            (w, h) = (h, w);
        return $"{w} × {h}";
    }

    public static string FormatDuration(decimal? seconds)
    {
        if (seconds is null || seconds < 0 || seconds > 86400) return "Unknown";
        TimeSpan span = TimeSpan.FromSeconds((double)seconds.Value);
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : span.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }
}
