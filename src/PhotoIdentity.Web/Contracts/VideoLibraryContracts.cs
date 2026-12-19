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

/// <summary>Aggregate read-only counts only, never private source identifiers.</summary>
public sealed record VideoLibraryCoverageResponse(
    long TotalVideos, long PlayableVideos, long VideosWithPosters,
    long PlayableWithPosters, long PlayableMissingPosters,
    long VideosWithFacesToReview = 0, long NotInspected = 0, long Unsupported = 0,
    long NotSdr = 0, long Failed = 0);
