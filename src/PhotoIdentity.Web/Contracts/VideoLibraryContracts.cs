namespace PhotoIdentity.Web.Contracts;

/// <summary>No source locator, local path, camera identity or GPS leaves the server.</summary>
public sealed record VideoLibraryItemResponse(
    string RevisionId,
    string? InspectionStatus,
    decimal? DurationSeconds,
    int? Width,
    int? Height,
    int? RotationDegrees,
    DateTimeOffset? CaptureAtUtc,
    bool HasPoster,
    bool HasPlayableProxy,
    IReadOnlyList<VideoStepMarkerResponse>? Markers = null,
    int FacesToReview = 0);

/// <summary>Card marker: step name and state only (no dates, reasons or text).</summary>
public sealed record VideoStepMarkerResponse(string Step, string State);

public sealed record VideoLibraryResponse(
    IReadOnlyList<VideoLibraryItemResponse> Items,
    int Offset,
    int Limit,
    bool HasMore);

/// <summary>The next video (with faces to review, or in the Videos list), or null when there is none.</summary>
public sealed record NextVideoResponse(string? RevisionId);

/// <summary>Aggregate read-only counts only, never private source identifiers.</summary>
public sealed record VideoLibraryCoverageResponse(
    long TotalVideos, long PlayableVideos, long VideosWithPosters,
    long PlayableWithPosters, long PlayableMissingPosters,
    long VideosWithFacesToReview = 0, long NotInspected = 0, long Unsupported = 0,
    long NotSdr = 0, long Failed = 0);

/// <summary>Archive "Videos" section (#1032): counts, result codes, relative paths, states,
/// dates and failure codes only. No absolute paths, coordinates or caption text.</summary>
public sealed record VideoProgressResponse(
    bool Enabled, bool Processing,
    long Queued, long Running, long Succeeded, long Failed, long Cancelled, long ExpiredLeases,
    string LastResult, string LastActivityResult,
    VideoEnrichmentProgressResponse Enrichment,
    IReadOnlyList<VideoProgressRowResponse> Recent,
    int OnlineOnlyLeft = 0);

/// <summary>Background enrichment lane (#1033): off | idle | working | waiting, a reason code,
/// the relative path being enriched, how many videos still have steps due or a failure, and
/// the recorded failures (newest first) so each can be retried from the Archive page.</summary>
public sealed record VideoEnrichmentProgressResponse(
    string State, string? Reason, string? RelativePath, long Due, long Failed,
    IReadOnlyList<VideoEnrichmentFailureResponse> Failures);

public sealed record VideoEnrichmentFailureResponse(
    string RevisionId, string RelativePath, string Step, string FailureCode,
    int AttemptCount, DateTimeOffset FailedAtUtc);

public sealed record VideoProgressRowResponse(
    string RevisionId, string RelativePath, Guid JobId, string JobStatus, int ProgressPercent,
    string? FailureCode, DateTimeOffset LastActivityUtc,
    IReadOnlyList<VideoProgressStepResponse>? Steps);

/// <summary>Archive "Videos" step: name, state and the skip/failure code only.</summary>
public sealed record VideoProgressStepResponse(string Step, string State, string? Reason);
