using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Web.Contracts;

namespace PhotoIdentity.Api;

/// <summary>Explicit opt-in read-only video pages; never used by photo routes.</summary>
public static class VideoLibraryEndpoints
{
    public static IEndpointRouteBuilder MapVideoLibraryEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/videos", ListAsync);
        endpoints.MapGet("/api/videos/coverage", GetCoverageAsync);
        endpoints.MapGet("/api/videos/{revisionId}/poster", GetPosterAsync);
        endpoints.MapGet("/api/videos/{revisionId}/next-with-faces", GetNextWithFacesAsync);
        endpoints.MapGet("/api/videos/{revisionId}/next", GetNextAsync);
        endpoints.MapMethods("/api/videos/{revisionId}/play",
            ["GET", "HEAD"], GetPlaybackAsync);
        return endpoints;
    }

    private static bool Enabled(IConfiguration settings) =>
        string.Equals(settings["PhotoIdentity:VideoLibraryEnabled"], "true",
            StringComparison.OrdinalIgnoreCase);

    private static string DerivativeRoot(IConfiguration settings) =>
        VideoProcessingPaths.PosterRoot(settings);

    private static async Task<IResult> ListAsync(
        int? offset, int? limit, bool? playableOnly, bool? facesToReview,
        PostgresVideoLibraryRepository videos, PostgresVideoProcessingStatusRepository processing,
        IConfiguration settings, HttpContext context, CancellationToken token)
    {
        DisableCaching(context);
        if (!Enabled(settings)) return Results.NotFound();
        int start = offset ?? 0;
        int count = limit ?? 24;
        if (start < 0 || count is < 1 or > 60)
            return Results.BadRequest(new { error = "Invalid bounded video page." });

        VideoLibraryPage page = await videos.ListAsync(
            start, count, playableOnly ?? false, facesToReview ?? false, token);
        IReadOnlyDictionary<Guid, VideoProcessingFacts> facts = await processing.ReadAsync(
            page.Items.Select(item => item.RevisionId).ToArray(), token);
        return Results.Ok(new VideoLibraryResponse(
            page.Items.Select(item => new VideoLibraryItemResponse(
                item.RevisionId.ToString(), item.InspectionStatus,
                item.DurationSeconds, item.Width, item.Height,
                item.RotationDegrees, item.CaptureAtUtc, item.HasPoster,
                item.HasPlayableProxy, Markers(facts, item.RevisionId),
                item.FacesToReview)).ToArray(),
            page.Offset, page.Limit, page.HasMore));
    }

    private static readonly string[] MarkerSteps =
    [
        VideoProcessingSteps.Playable, VideoProcessingSteps.Faces,
        VideoProcessingSteps.Captions, VideoProcessingSteps.Location,
    ];

    internal static IReadOnlyList<VideoStepMarkerResponse>? Markers(
        IReadOnlyDictionary<Guid, VideoProcessingFacts> facts, AssetRevisionId revision,
        IReadOnlyCollection<string>? steps = null) =>
        facts.TryGetValue(revision.Value, out VideoProcessingFacts? found)
            ? VideoProcessingSteps.Build(found)
                .Where(step => (steps ?? MarkerSteps).Contains(step.Step))
                .Select(step => new VideoStepMarkerResponse(step.Step, step.State))
                .ToArray()
            : null;

    private static async Task<IResult> GetCoverageAsync(
        PostgresVideoLibraryRepository videos, IConfiguration settings,
        HttpContext context, CancellationToken token)
    {
        DisableCaching(context);
        if (!Enabled(settings)) return Results.NotFound();
        VideoLibraryCoverage coverage = await videos.GetCoverageAsync(token);
        return Results.Ok(new VideoLibraryCoverageResponse(
            coverage.TotalVideos, coverage.PlayableVideos,
            coverage.VideosWithPosters, coverage.PlayableWithPosters,
            coverage.PlayableMissingPosters,
            coverage.VideosWithFacesToReview, coverage.NotInspected,
            coverage.Unsupported, coverage.NotSdr, coverage.Failed));
    }

    private static Task<IResult> GetNextWithFacesAsync(
        string revisionId, PostgresVideoLibraryRepository videos,
        IConfiguration settings, HttpContext context, CancellationToken token) =>
        NextAsync(revisionId, settings, context, id => videos.NextWithFacesToReviewAsync(id, token));

    private static Task<IResult> GetNextAsync(
        string revisionId, bool? playableOnly, bool? facesToReview,
        PostgresVideoLibraryRepository videos,
        IConfiguration settings, HttpContext context, CancellationToken token) =>
        NextAsync(revisionId, settings, context, id => videos.NextAsync(
            id, playableOnly ?? false, facesToReview ?? false, token));

    private static async Task<IResult> NextAsync(
        string revisionId, IConfiguration settings, HttpContext context,
        Func<AssetRevisionId, Task<AssetRevisionId?>> find)
    {
        DisableCaching(context);
        if (!Enabled(settings) || !Guid.TryParseExact(revisionId, "D", out Guid guid) ||
            guid == Guid.Empty)
            return Results.NotFound();
        return Results.Ok(new NextVideoResponse((await find(AssetRevisionId.From(guid)))?.ToString()));
    }

    private static string ProxyRoot(IConfiguration settings) =>
        settings["PhotoIdentity:VideoProcessing:CacheRoot"] ??
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhotoIdentity", "video-worker-cache");

    private static void DisableCaching(HttpContext context)
    {
        // Video metadata and private revision-bound posters must not persist in
        // client or intermediary HTTP caches, even when a route returns 404.
        context.Response.Headers["Cache-Control"] = "private, no-store, max-age=0";
        context.Response.Headers["Pragma"] = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    }


    private static async Task<IResult> GetPlaybackAsync(
        string revisionId,
        PostgresVideoPlaybackRepository proxies, IConfiguration settings,
        HttpContext context, CancellationToken token)
    {
        DisableCaching(context);
        if (!Enabled(settings) ||
            !Guid.TryParseExact(revisionId, "D", out Guid guid))
            return Results.NotFound();
        try
        {
            VideoPlaybackLease? lease = await proxies.OpenCurrentAsync(
                AssetRevisionId.From(guid), ProxyRoot(settings), token);
            return lease is null ? Results.NotFound() : new PlaybackResult(lease);
        }
        catch (Exception error) when (
            error is IOException or InvalidDataException or
                UnauthorizedAccessException or InvalidOperationException or
                ArgumentException)
        {
            // Missing/evicted/corrupt/linked cache entries are never served or
            // resolved through originals. Return no private path diagnostics.
            return Results.NotFound();
        }
    }

    private sealed class PlaybackResult(VideoPlaybackLease lease) : IResult
    {
        public async Task ExecuteAsync(HttpContext context)
        {
            // Results.File implements standard GET/HEAD + single-byte-range
            // 206/416 semantics on a seekable stream. The bytes are verified, so
            // only the read handle is kept while streaming: a paused player must
            // not block edits. An exclusion applies from the next request.
            await using (lease)
            {
                await lease.ReleaseSourceLockAsync();
                await Results.File(lease.Stream, "video/mp4",
                    enableRangeProcessing: true).ExecuteAsync(context);
            }
        }
    }

    private static async Task<IResult> GetPosterAsync(
        string revisionId,
        PostgresVideoLibraryRepository videos, IConfiguration settings,
        HttpContext context, CancellationToken token)
    {
        DisableCaching(context);
        if (!Enabled(settings)) return Results.NotFound();
        if (!Guid.TryParseExact(revisionId, "D", out Guid guid))
            return Results.NotFound();
        try
        {
            byte[]? bytes = await videos.GetPosterBytesAsync(
                AssetRevisionId.From(guid), DerivativeRoot(settings), token);
            return bytes is null
                ? Results.NotFound()
                : Results.File(bytes, "image/jpeg", enableRangeProcessing: false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or
                                    UnauthorizedAccessException or InvalidOperationException)
        {
            // Never expose local paths, GPS or raw filesystem diagnostics.
            return Results.NotFound();
        }
    }
}
