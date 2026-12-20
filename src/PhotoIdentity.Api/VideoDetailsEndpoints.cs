using System.Globalization;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Web.Contracts;

namespace PhotoIdentity.Api;

/// <summary>
/// Video-only opt-in details. No route reads original bytes or triggers
/// video processing. Explicit location lookup is the only network action.
/// </summary>
public static class VideoDetailsEndpoints
{
    private const string Actor = "local-maintainer";

    public static IEndpointRouteBuilder MapVideoDetailsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/videos/{revisionId}/details", GetAsync);
        endpoints.MapGet("/api/videos/{revisionId}/processing", GetProcessingAsync);
        endpoints.MapPut("/api/videos/{revisionId}/capture-time", SetCaptureAsync);
        endpoints.MapDelete("/api/videos/{revisionId}/capture-time", ClearCaptureAsync);
        endpoints.MapPost("/api/videos/{revisionId}/people", AddPersonAsync);
        endpoints.MapDelete("/api/videos/{revisionId}/people/{personId}", RemovePersonAsync);
        endpoints.MapPut("/api/videos/{revisionId}/place", SetPlaceAsync);
        endpoints.MapDelete("/api/videos/{revisionId}/place", ClearPlaceAsync);
        endpoints.MapPost("/api/videos/{revisionId}/resolve-place", ResolvePlaceAsync);
        endpoints.MapPost("/api/videos/{revisionId}/restore-gps-place", RestoreGpsPlaceAsync);
        return endpoints;
    }

    private static bool Enabled(IConfiguration config) =>
        string.Equals(config["PhotoIdentity:VideoLibraryEnabled"], "true",
            StringComparison.OrdinalIgnoreCase);

    private static bool TryRevision(string id, out AssetRevisionId revision)
    {
        if (Guid.TryParse(id, out Guid parsed) && parsed != Guid.Empty)
        {
            revision = AssetRevisionId.From(parsed);
            return true;
        }
        revision = default;
        return false;
    }

    private static void NoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "private, no-store, max-age=0";
        context.Response.Headers.Pragma = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }

    private static IResult Invalid() => Results.BadRequest(new { error = "Invalid identifier or value." });

    private static async Task<IResult> GetAsync(
        string revisionId, PostgresVideoDetailsRepository repository,
        IConfiguration settings, HttpContext context, CancellationToken cancellationToken)
    {
        NoStore(context);
        if (!Enabled(settings)) return Results.NotFound();
        if (!TryRevision(revisionId, out AssetRevisionId id)) return Invalid();
        VideoDetailsRecord? details = await repository.GetAsync(id, cancellationToken);
        return details is null ? Results.NotFound() : Results.Ok(details);
    }

    private static async Task<IResult> GetProcessingAsync(
        string revisionId, PostgresVideoProcessingStatusRepository repository,
        IConfiguration settings, HttpContext context, CancellationToken cancellationToken)
    {
        NoStore(context);
        if (!Enabled(settings)) return Results.NotFound();
        if (!TryRevision(revisionId, out AssetRevisionId id)) return Invalid();
        IReadOnlyList<VideoProcessingStep>? steps = await repository.GetStepsAsync(id, cancellationToken);
        return steps is null ? Results.NotFound() : Results.Ok(steps.Select(step =>
            new VideoProcessingStepResponse(step.Step, step.State, step.AtUtc, step.Reason, step.FaceCount)));
    }

    private static async Task<IResult> ApplyAsync(
        string revisionId, PostgresVideoDetailsRepository repository,
        IConfiguration settings, HttpContext context, Func<AssetRevisionId, Task> mutate,
        CancellationToken cancellationToken)
    {
        NoStore(context);
        if (!Enabled(settings)) return Results.NotFound();
        if (!TryRevision(revisionId, out AssetRevisionId id)) return Invalid();
        try
        {
            await mutate(id);
            VideoDetailsRecord? updated = await repository.GetAsync(id, cancellationToken);
            return updated is null ? Results.NotFound() : Results.Ok(updated);
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound(new { error = "The current included video or person was not found." });
        }
        catch (ArgumentException)
        {
            return Invalid();
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict(new { error = "The video or person changed, or the operation is not permitted." });
        }
    }

    public sealed record CaptureTimeRequest(string Value);
    public sealed record VideoPersonRequest(string PersonId);
    public sealed record VideoPlaceRequest(string Value);

    private static Task<IResult> SetCaptureAsync(
        string revisionId, CaptureTimeRequest request,
        PostgresVideoDetailsRepository repository, IConfiguration settings,
        HttpContext context, CancellationToken token)
    {
        // Require an explicit UTC designator or +/-HH:MM offset. A local
        // wall-clock string without zone must never silently become UTC.
        string value = request.Value?.Trim() ?? "";
        if (!value.EndsWith("Z", StringComparison.OrdinalIgnoreCase) &&
            !System.Text.RegularExpressions.Regex.IsMatch(value, @"[+-]\d{2}:\d{2}$"))
            return Task.FromResult(Invalid());
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTimeOffset parsed))
            return Task.FromResult(Invalid());
        return ApplyAsync(revisionId, repository, settings, context,
            id => repository.SetCaptureDateAsync(id, parsed, Actor, token),
            token);
    }

    private static Task<IResult> ClearCaptureAsync(
        string revisionId, PostgresVideoDetailsRepository repository,
        IConfiguration settings, HttpContext context, CancellationToken token) =>
        ApplyAsync(revisionId, repository, settings, context,
            id => repository.SetCaptureDateAsync(id, null, Actor, token),
            token);

    private static Task<IResult> AddPersonAsync(
        string revisionId, VideoPersonRequest request,
        PostgresVideoDetailsRepository repository, IConfiguration settings,
        HttpContext context, CancellationToken token)
    {
        if (!Guid.TryParse(request.PersonId, out Guid person) || person == Guid.Empty)
            return Task.FromResult(Invalid());
        return ApplyAsync(revisionId, repository, settings, context,
            id => repository.SetPersonAsync(id, person, true, Actor, token),
            token);
    }

    private static Task<IResult> RemovePersonAsync(
        string revisionId, string personId,
        PostgresVideoDetailsRepository repository, IConfiguration settings,
        HttpContext context, CancellationToken token)
    {
        if (!Guid.TryParse(personId, out Guid person) || person == Guid.Empty)
            return Task.FromResult(Invalid());
        return ApplyAsync(revisionId, repository, settings, context,
            id => repository.SetPersonAsync(id, person, false, Actor, token),
            token);
    }

    private static Task<IResult> SetPlaceAsync(
        string revisionId, VideoPlaceRequest request,
        PostgresVideoDetailsRepository repository, IConfiguration settings,
        HttpContext context, CancellationToken token) =>
        ApplyAsync(revisionId, repository, settings, context,
            id => repository.SetPlaceAsync(id, request.Value, "manual", Actor,
                cancellationToken: token),
            token);

    private static Task<IResult> ClearPlaceAsync(
        string revisionId, PostgresVideoDetailsRepository repository,
        IConfiguration settings, HttpContext context, CancellationToken token) =>
        ApplyAsync(revisionId, repository, settings, context,
            id => repository.SetPlaceAsync(id, null, "manual", Actor,
                cancellationToken: token),
            token);

    private static Task<IResult> RestoreGpsPlaceAsync(
        string revisionId, PostgresVideoDetailsRepository repository,
        IConfiguration settings, HttpContext context, CancellationToken token) =>
        ApplyAsync(revisionId, repository, settings, context,
            id => repository.RestoreGpsPlaceAsync(id, Actor, token),
            token);

    private static async Task<IResult> ResolvePlaceAsync(
        string revisionId, PostgresVideoDetailsRepository repository, VideoPlaceResolver resolver,
        IConfiguration settings, HttpContext context, CancellationToken token)
    {
        NoStore(context);
        if (!Enabled(settings)) return Results.NotFound();
        if (!TryRevision(revisionId, out AssetRevisionId id)) return Invalid();
        try
        {
            VideoPlaceOutcome outcome = await resolver.ResolveAsync(id, "geonames-video-lookup", token);
            return outcome switch
            {
                VideoPlaceOutcome.Applied => await repository.GetAsync(id, token) is { } updated
                    ? Results.Ok(updated) : Results.NotFound(),
                VideoPlaceOutcome.NotFound => Results.NotFound(),
                VideoPlaceOutcome.ManualPlace => Conflict("A manual location takes precedence. Use the manual Place editor."),
                VideoPlaceOutcome.NoGps => Conflict("No valid embedded GPS coordinates are available."),
                VideoPlaceOutcome.NotConfigured => Conflict("Configure the existing private GeoNames account before looking up Places."),
                VideoPlaceOutcome.Changed => Conflict("The video metadata or location changed; no automatic Place was applied."),
                _ => Conflict("A Place could not be resolved from the embedded GPS. Try again later or set one manually."),
            };
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (ArgumentException)
        {
            return Invalid();
        }
    }

    private static IResult Conflict(string error) => Results.Conflict(new { error });
}
