using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;

namespace PhotoIdentity.Api;

/// <summary>
/// Human review of already-published, revision-bound video-face observations.
/// Confirming a person tags them on the video in the same transaction (#1055).
/// Available whenever the video library is enabled (#971).
/// </summary>
public static class VideoFaceReviewEndpoints
{
    private const string Actor = "local-maintainer";

    public static IEndpointRouteBuilder MapVideoFaceReviewEndpoints(
        this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/videos/{revisionId}/face-review", GetAsync);
        routes.MapPost("/api/videos/{revisionId}/face-review/{observationId}/decision",
            DecideAsync);
        routes.MapGet("/api/videos/{revisionId}/face-review/{observationId}/closeup",
            CloseupAsync);
        return routes;
    }

    public sealed record DecisionRequest(string Decision, string? PersonId);

    private static bool Enabled(IConfiguration settings) =>
        string.Equals(settings["PhotoIdentity:VideoLibraryEnabled"], "true",
            StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> CloseupAsync(
        string revisionId, string observationId,
        VideoFaceCloseupService closeups, IConfiguration settings,
        HttpContext context, CancellationToken token)
    {
        NoStore(context);
        if (!Enabled(settings) ||
            !TryGuid(revisionId, out Guid revision) ||
            !TryGuid(observationId, out Guid observation))
            return Results.NotFound();

        try
        {
            byte[]? jpeg = await closeups.RenderAsync(
                AssetRevisionId.From(revision), observation, token);
            return jpeg is null ? Results.NotFound() :
                Results.File(jpeg, "image/jpeg", enableRangeProcessing: false);
        }
        catch (Exception error) when (error is IOException or
                                      InvalidDataException or
                                      UnauthorizedAccessException or
                                      InvalidOperationException or
                                      ArgumentException or TimeoutException)
        {
            // Private paths, tool output and decoder errors must never
            // escape through an API diagnostic.
            return Results.NotFound();
        }
    }

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store, max-age=0";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static bool TryGuid(string? text, out Guid id) =>
        Guid.TryParse(text, out id) && id != Guid.Empty;

    private static async Task<IResult> GetAsync(
        string revisionId, PostgresVideoFaceReviewRepository repository,
        IConfiguration settings, HttpContext context, CancellationToken token)
    {
        NoStore(context);
        if (!Enabled(settings)) return Results.NotFound();
        if (!TryGuid(revisionId, out Guid id))
            return Results.BadRequest(new { error = "Invalid video revision." });
        VideoFaceReviewBatch? current = await repository.GetCurrentAsync(
            AssetRevisionId.From(id), token);
        return current is null ? Results.NotFound() :
            Results.Ok(current);
    }

    private static async Task<IResult> DecideAsync(
        string revisionId, string observationId, DecisionRequest request,
        PostgresVideoFaceReviewRepository repository,
        IConfiguration settings, HttpContext context, CancellationToken token)
    {
        NoStore(context);
        if (!Enabled(settings)) return Results.NotFound();
        if (!TryGuid(revisionId, out Guid revision) ||
            !TryGuid(observationId, out Guid face) ||
            request is null || request.Decision is null ||
            (request.PersonId is not null &&
                !TryGuid(request.PersonId, out _)))
            return Results.BadRequest(new { error = "Invalid face-review request." });

        try
        {
            Guid? person = request.PersonId is null ? null : Guid.Parse(request.PersonId);
            VideoFaceDecisionOutcome outcome = await repository.RecordDecisionAsync(
                AssetRevisionId.From(revision), face,
                request.Decision, person, Actor, token);
            return Results.Ok(outcome);
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new { error = "Invalid human review decision." });
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound(new { error = "Current video face evidence unavailable." });
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict(new { error = "The selected person or video has changed." });
        }
    }
}
