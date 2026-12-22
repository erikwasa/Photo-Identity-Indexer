using PhotoIdentity.Video;

namespace PhotoIdentity.Persistence.Postgres;

/// <summary>Stored catalogue facts about one video's processing. States, dates and counts only:
/// no paths, source keys, coordinates or caption text.</summary>
public sealed record VideoProcessingFacts(
    Guid RevisionId,
    DateTimeOffset AddedAtUtc,
    string? InspectionStatus,
    string? UnsupportedReasonCode,
    DateTimeOffset? InspectedAtUtc,
    string? ColorTransfer,
    string? Availability,
    DateTimeOffset? PlayableAtUtc,
    string? PlayableFailureCode,
    DateTimeOffset? PosterAtUtc,
    DateTimeOffset? FacesAtUtc,
    int? FaceCount,
    string? FacesFailureCode,
    DateTimeOffset? CaptionsAtUtc,
    string? CaptionsFailureCode,
    bool HasGps,
    DateTimeOffset? PlaceAtUtc,
    string? PlaceSource,
    string? PixelFormat = null)
{
    public string? PosterFailureCode { get; init; }
    public string? LocationFailureCode { get; init; }
    public long SizeBytes { get; init; }
    public decimal? DurationSeconds { get; init; }
    /// <summary>Codec, profile and dimensions are ones the inspection accepts.</summary>
    public bool SupportedFormat { get; init; }

    public string? OverLimitReason => VideoInputLimits.OverLimitReason(
        SizeBytes, DurationSeconds, InspectionStatus == "unsupported" && SupportedFormat);
}

public sealed record VideoProcessingStep(
    string Step, string State, DateTimeOffset? AtUtc = null, string? Reason = null,
    int? FaceCount = null);

/// <summary>
/// Derives each step's state from stored rows. Skip reasons are not persisted, so they
/// are worked out here: done wins over failed, failed over skipped, skipped over not done.
/// </summary>
public static class VideoProcessingSteps
{
    public const string Done = "done", NotDone = "not-done", Skipped = "skipped", Failed = "failed";
    public const string Added = "added", Inspected = "inspected", Playable = "playable",
        Poster = "poster", Faces = "faces", Captions = "captions", Location = "location";

    public static IReadOnlyList<VideoProcessingStep> Build(VideoProcessingFacts facts)
    {
        string? skip = DerivativeSkipReason(facts);
        // Poster and captions come from the playable copy (#1033), so once it exists an
        // online-only or unavailable original no longer stops them.
        string? enrichmentSkip = facts.PlayableAtUtc is not null ? null : skip;
        return
        [
            new(Added, Done, facts.AddedAtUtc),
            facts.InspectionStatus switch
            {
                "supported" => new(Inspected, Done, facts.InspectedAtUtc),
                null when facts.OverLimitReason is null => new(Inspected, NotDone),
                _ => new(Inspected, Skipped,
                    Reason: facts.OverLimitReason ?? facts.UnsupportedReasonCode ?? "unsupported"),
            },
            Derivative(Playable, facts.PlayableAtUtc, facts.PlayableFailureCode, skip),
            Derivative(Poster, facts.PosterAtUtc, facts.PosterFailureCode, enrichmentSkip),
            Derivative(Faces, facts.FacesAtUtc, facts.FacesFailureCode, skip) with
            {
                FaceCount = facts.FacesAtUtc is null ? null : facts.FaceCount ?? 0,
            },
            Derivative(Captions, facts.CaptionsAtUtc, facts.CaptionsFailureCode, enrichmentSkip),
            LocationStep(facts),
        ];
    }

    private static string? DerivativeSkipReason(VideoProcessingFacts facts) =>
        // A limit is the real reason even when the original is also online-only (#1067).
        facts.OverLimitReason is { } limit ? limit
        : facts.InspectionStatus is "unsupported" ? "unsupported"
        : facts.Availability is "online-only" or "unavailable" ? facts.Availability
        // HLG and 8-bit unmarked videos are converted (#1037); PQ, Dolby-Vision-only
        // and other colour signalling still have no SDR recipe.
        : facts.InspectionStatus is "supported" &&
          !VideoColourSignal.IsAdmitted(facts.ColorTransfer, facts.PixelFormat) ? "not-sdr"
        : null;

    private static VideoProcessingStep Derivative(
        string step, DateTimeOffset? doneAt, string? failureCode, string? skip) =>
        doneAt is not null ? new(step, Done, doneAt)
        : failureCode is not null ? new(step, Failed, Reason: failureCode)
        : skip is not null ? new(step, Skipped, Reason: skip)
        : new(step, NotDone);

    private static VideoProcessingStep LocationStep(VideoProcessingFacts facts) =>
        facts.PlaceAtUtc is not null
            ? new(Location, Done, facts.PlaceAtUtc, facts.PlaceSource == "manual" ? "manual" : null)
        : facts.LocationFailureCode is not null
            ? new(Location, Failed, Reason: facts.LocationFailureCode)
        : facts.InspectionStatus is not null && !facts.HasGps
            ? new(Location, Skipped, Reason: "no-gps")
        : new(Location, NotDone);
}
