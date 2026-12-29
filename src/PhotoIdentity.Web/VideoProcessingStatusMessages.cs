namespace PhotoIdentity.Web;

/// <summary>Plain words for Archive video step codes (#1039, #1032).</summary>
public static class VideoProcessingStatusMessages
{
    public const string FaceModelsInstallCommand =
        "./models/install-models.ps1 -Id yunet-2023mar-fp32,sface-2021dec-fp32";

    /// <returns>A message, or null when the code needs no action.</returns>
    public static string? ForResult(string? code) => code switch
    {
        "video-faces-models-missing" =>
            "Videos are waiting for faces, but the YuNet and SFace face models are not installed. " +
            "Install them, then run Advance archive again:",
        "video-faces-not-configured" =>
            "Videos are waiting for faces, but the face analysis configuration (repository root and " +
            "model directory) is not set. Set it up and install the face models, then run Advance archive again:",
        _ => null
    };

    /// <summary>The latest Archive video step, in plain words.</summary>
    public static string DescribeResult(string? code, int onlineOnlyLeft = 0) => code switch
    {
        null or "" or "not-run" => "Not run since the app started",
        "disabled" => "Video processing is off",
        "photos-first" => "Waiting for photo work to finish",
        "paused" => "Paused",
        "no-eligible-video" => "No eligible video left",
        "online-only-left" => (onlineOnlyLeft == 1
                ? "1 video is left because it is online-only"
                : $"{onlineOnlyLeft} videos are left because they are online-only") +
            ". Turn on \"Include online-only videos\" in Settings to process " +
            (onlineOnlyLeft == 1 ? "it" : "them"),
        "video-job-running" => "Waiting for another video job to finish",
        "published" => "Made a playable version",
        "video-inspected" => "Inspected a video",
        "video-inspected-unsupported" => "Inspected a video that can't be processed",
        "video-inspection-hydrating" => "Waiting for OneDrive to download a video to inspect",
        "video-managed-release-requested" => "Made downloaded videos online-only again",
        "online-only-skipped" => "Skipped an online-only video",
        "source-timeout" => "Timed out waiting for a video to download",
        "video-faces-published" => "Looked for faces in a video",
        "video-faces-models-missing" => "Waiting for faces: the face models are not installed",
        "video-faces-not-configured" => "Waiting for faces: face analysis is not set up",
        "video-closeups-saved" => "Saved sharper face closeups for a video",
        "video-closeups-failed" => "Could not save sharper face closeups for a video",
        "video-gps-found" => "Found GPS in a video inspected earlier",
        "video-gps-none" => "Checked a video for GPS: it has none",
        "video-gps-failed" => "Could not check a video for GPS",
        _ when code.StartsWith("video-faces-", StringComparison.Ordinal) =>
            $"Faces step stopped ({Words(code["video-faces-".Length..])})",
        _ => Sentence(Words(code)),
    };

    /// <summary>The latest automatic poster result, in plain words.</summary>
    /// <summary>The background enrichment lane (#1033) in one line.</summary>
    public static string DescribeEnrichment(string state, string? reason, string? relativePath) => state switch
    {
        "off" => "Off — turn on \"Enrich videos in the background\" in Settings",
        "idle" => "Idle",
        "working" => $"Working on {relativePath}",
        "waiting" => reason switch
        {
            "photos-first" => "Waiting: photo analysis comes first",
            "video-tools-not-ready" => "Waiting: video tools or folders need attention",
            "place-lookup-unavailable" => "Waiting: place lookup is unavailable, will retry",
            "captions-not-ready" => "Waiting: captions need video processing on and free, or their setup needs attention; will retry",
            _ when reason?.StartsWith("caption-", StringComparison.Ordinal) == true =>
                $"Captions paused: {DescribeCaptionService(reason)}; nothing is recorded against any video",
            _ => "Waiting: an unexpected error, will retry",
        },
        _ => Sentence(Words(state)),
    };

    /// <summary>The Azure caption service state (ADR-0015) in plain words.</summary>
    public static string DescribeCaptionService(string? code) => code switch
    {
        "caption-service-ready" => "caption service ready",
        "caption-service-not-configured" => "caption service not configured",
        "caption-service-not-checked" => "caption service not checked yet",
        "caption-service-unauthorized" => "caption service refused this PC (IP rule or token)",
        "caption-model-mismatch" => "caption service runs a different model than the approved one",
        "caption-service-starting" => "caption service is starting (scaled to zero?)",
        _ => "caption service unreachable",
    };

    /// <summary>One step marker: "Faces: skipped (online-only)".</summary>
    public static string DescribeStep(string step, string state, string? reason)
    {
        string name = VideoDetailsPresentation.FormatProcessingStepName(step);
        return state switch
        {
            "done" => $"{name}: done",
            "skipped" when reason == "no-gps" => $"{name}: skipped (no GPS)",
            "failed" => $"{name}: failed ({VideoDetailsPresentation.FormatFailureReason(step, reason)})",
            "skipped" => $"{name}: skipped ({VideoDetailsPresentation.FormatSkipReason(reason)})",
            _ => $"{name}: not done",
        };
    }

    /// <summary>The video's current job: "Processing · 40%", "Failed (attempt-limit)".</summary>
    public static string DescribeJob(string status, int progressPercent, string? failureCode) => status switch
    {
        "queued" => "Waiting",
        "running" => $"Processing · {progressPercent}%",
        "succeeded" => "Done",
        "failed" => $"Failed ({failureCode ?? "unknown"})",
        "cancelled" => "Cancelled",
        _ => status,
    };

    private static string Words(string code) => code.Replace('-', ' ').Replace('_', ' ');

    private static string Sentence(string text) =>
        text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
