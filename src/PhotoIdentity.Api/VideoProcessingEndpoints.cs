using System.Net;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.VideoProcessing;
using PhotoIdentity.Web;
using PhotoIdentity.Web.Contracts;

namespace PhotoIdentity.Api;

/// <summary>
/// A confirmation token is a short-lived snapshot fingerprint, not a
/// credential or a filesystem path. The server rechecks the complete plan.
/// </summary>
public sealed record VideoProxyRetentionApplyRequest(string ConfirmationFingerprint);

/// <summary>
/// A nullable override flag preserves compatibility with callers that update
/// only the original Enabled/IncludeOnlineOnly settings. Clearing quotas must
/// be explicit; missing fields never silently erase a stored override.
/// </summary>
public sealed record VideoProcessingSettingsUpdate(
    bool Enabled, bool IncludeOnlineOnly,
    int? MaximumCacheMiB = null, int? MaximumProxyMiB = null,
    bool? OverrideProxyLimits = null, string? EncodingProfile = null,
    int? RetentionAgeHours = null,
    bool? StopAfterOneVideoStepPerAdvance = null,
    bool? EnrichInBackground = null,
    bool? ExtractSamsungMetadata = null)
{
    public VideoProcessingPreferences MergeWith(VideoProcessingPreferences existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        string selectedProfile = EncodingProfile ?? existing.EncodingProfile;
        int retentionAge = RetentionAgeHours ?? existing.RetentionAgeHours;
        bool singleVideoStep = StopAfterOneVideoStepPerAdvance ??
                               existing.StopAfterOneVideoStepPerAdvance;
        bool enrich = EnrichInBackground ??
                           existing.EnrichInBackground;
        bool samsungMetadata = ExtractSamsungMetadata ??
                               existing.ExtractSamsungMetadata;
        if (OverrideProxyLimits is null)
        {
            if (MaximumCacheMiB.HasValue || MaximumProxyMiB.HasValue)
                throw new ArgumentException(
                    "An explicit quota override choice is required.");
            return existing with
            {
                Enabled = Enabled,
                IncludeOnlineOnly = IncludeOnlineOnly,
                EncodingProfile = selectedProfile,
                RetentionAgeHours = retentionAge,
                StopAfterOneVideoStepPerAdvance = singleVideoStep,
                EnrichInBackground = enrich,
                ExtractSamsungMetadata = samsungMetadata
            };
        }
        if (OverrideProxyLimits is false)
        {
            if (MaximumCacheMiB.HasValue || MaximumProxyMiB.HasValue)
                throw new ArgumentException(
                    "Clearing quota overrides cannot supply quota limits.");
            return new(Enabled, IncludeOnlineOnly,
                EncodingProfile: selectedProfile,
                RetentionAgeHours: retentionAge,
                StopAfterOneVideoStepPerAdvance: singleVideoStep,
                EnrichInBackground: enrich,
                ExtractSamsungMetadata: samsungMetadata);
        }

        if (!MaximumCacheMiB.HasValue || !MaximumProxyMiB.HasValue)
            throw new ArgumentException(
                "Both quota limits are required when overriding launcher settings.");
        return new(Enabled, IncludeOnlineOnly,
            MaximumCacheMiB, MaximumProxyMiB, selectedProfile, retentionAge,
            singleVideoStep, enrich, samsungMetadata);
    }
}

public sealed record VideoProcessingSettingsResponse(
    bool Enabled, bool IncludeOnlineOnly,
    int? MaximumCacheMiB, int? MaximumProxyMiB,
    string EncodingProfile, int RetentionAgeHours,
    bool StopAfterOneVideoStepPerAdvance,
    bool EnrichInBackground,
    bool ExtractSamsungMetadata, bool SamsungMetadataToolConfigured,
    bool Processing, bool ToolsConfigured,
    long Queued, long Running, long Succeeded, long Failed,
    long Cancelled, long ExpiredLeases, string LastResult,
    VideoAttemptFailureDiagnostic? LastAttemptFailure,
    string LastActivityResult = "not-run");

/// <summary>
/// Operator settings only. No arbitrary source paths, executable paths,
/// archive writes or per-video process endpoint are accepted over HTTP.
/// The existing Archive start/pause commands remain the sole run switch.
/// </summary>
public static class VideoProcessingEndpoints
{
    public static IEndpointRouteBuilder MapVideoProcessingEndpoints(
        this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/video-processing/settings", GetAsync);
        endpoints.MapGet("/api/video-processing/status", GetProgressAsync);
        endpoints.MapPut("/api/video-processing/settings", UpdateAsync);
        endpoints.MapPost("/api/video-processing/jobs/{jobId:guid}/retry",
            RetryFailedAsync);
        endpoints.MapPost("/api/video-processing/enrichment/{revisionId:guid}/{step}/retry",
            RetryEnrichmentAsync);
        endpoints.MapPost("/api/video-processing/retention/preview",
            PreviewRetentionAsync);
        endpoints.MapPost("/api/video-processing/retention/apply",
            ApplyRetentionAsync);
        return endpoints;
    }

    private static async Task<IResult> GetAsync(
        VideoProcessingPreferencesStore preferences,
        VideoArchiveProcessingService processor,
        PostgresCatalogueDatabase database,
        IConfiguration configuration,
        CancellationToken token)
    {
        var inspector = new PostgresVideoProcessingQueueInspector(database);
        var overview = await inspector.GetOverviewAsync(token);
        return Results.Ok(ToResponse(preferences.Current, overview,
            processor.IsProcessing, ToolsConfigured(configuration),
            SamsungToolConfigured(configuration),
            processor.LastResult, processor.LastActivityResult,
            processor.LastAttemptFailure));
    }

    private const int EnrichmentFailuresShown = 50;

    private static readonly string[] ProgressSteps =
    [
        VideoProcessingSteps.Inspected, VideoProcessingSteps.Playable, VideoProcessingSteps.Faces,
        VideoProcessingSteps.Poster, VideoProcessingSteps.Captions, VideoProcessingSteps.Location,
    ];

    /// <summary>Read-only Archive "Videos" section (#1032): no settings, no absolute paths,
    /// coordinates or caption text. The current video plus the last 10 with job activity.</summary>
    private static async Task<IResult> GetProgressAsync(
        VideoProcessingPreferencesStore preferences,
        VideoArchiveProcessingService processor,
        PostgresCatalogueDatabase database,
        PostgresVideoProcessingStatusRepository processing,
        VideoEnrichmentState lane, VideoPlaceResolver places, VideoCaptionStep captions,
        IConfiguration configuration, TimeProvider time,
        CancellationToken token)
    {
        var inspector = new PostgresVideoProcessingQueueInspector(database);
        var enrichment = new PostgresVideoEnrichmentRepository(database);
        VideoEnrichmentCounts counts = await enrichment.CountAsync(
            time.GetUtcNow(), VideoProcessingPaths.ToolsConfigured(configuration), places.IsConfigured,
            captions.IsConfigured, token);
        IReadOnlyList<VideoEnrichmentFailure> failures =
            await enrichment.ListFailuresAsync(EnrichmentFailuresShown, token);
        VideoEnrichmentSnapshot snapshot = lane.Current;
        VideoProcessingQueueOverview overview = await inspector.GetOverviewAsync(token);
        IReadOnlyList<VideoRecentActivityRow> recent = await inspector.ListRecentVideosAsync(11, token);
        IReadOnlyDictionary<Guid, VideoProcessingFacts> facts = await processing.ReadAsync(
            recent.Select(row => AssetRevisionId.From(row.RevisionId)).ToArray(), token);
        return Results.Ok(new VideoProgressResponse(
            preferences.Current.Enabled, processor.IsProcessing,
            overview.Queued, overview.Running, overview.Succeeded, overview.Failed,
            overview.Cancelled, overview.ExpiredLeases,
            processor.LastResult, processor.LastActivityResult,
            new VideoEnrichmentProgressResponse(snapshot.State, snapshot.Reason,
                snapshot.RelativePath, counts.Due, counts.Failed,
                failures.Select(failure => new VideoEnrichmentFailureResponse(
                    failure.RevisionId.ToString(), failure.RelativePath, failure.Step,
                    failure.FailureCode, failure.AttemptCount, failure.FailedAtUtc)).ToArray()),
            recent.Select(row => new VideoProgressRowResponse(
                row.RevisionId.ToString(), row.RelativePath, row.JobId, row.Status,
                row.ProgressPercent, row.FailureCode, row.LastActivityUtc,
                facts.TryGetValue(row.RevisionId, out VideoProcessingFacts? found)
                    ? VideoProcessingSteps.Build(found)
                        .Where(step => ProgressSteps.Contains(step.Step))
                        .Select(step => new VideoProgressStepResponse(step.Step, step.State, step.Reason))
                        .ToArray()
                    : null))
                .ToArray(),
            processor.OnlineOnlyLeft));
    }

    private static async Task<IResult> UpdateAsync(
        VideoProcessingSettingsUpdate value,
        VideoProcessingPreferencesStore preferences,
        VideoArchiveProcessingService processor,
        PostgresCatalogueDatabase database,
        IConfiguration configuration,
        CancellationToken token)
    {
        VideoProcessingPreferences existing = preferences.Current;
        VideoProcessingPreferences requested;
        try
        {
            requested = value.MergeWith(existing);
            // Always allow operators to disable video processing, even
            // if inherited launcher settings are malformed. Only enabling
            // may consume the runtime quota configuration.
            requested.Validate();
            if (requested.Enabled)
                _ = requested.ResolvePublicationQuota(configuration);
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new ArchiveErrorResponse(
                "Choose Standard 720p or Compact 540p and an approved retention age; quota overrides require paired valid limits."));
        }
        bool quotaOrProfileChanged =
            existing.MaximumCacheMiB != requested.MaximumCacheMiB ||
            existing.MaximumProxyMiB != requested.MaximumProxyMiB ||
            !string.Equals(existing.EncodingProfile,
                requested.EncodingProfile, StringComparison.Ordinal) ||
            existing.RetentionAgeHours != requested.RetentionAgeHours ||
            existing.StopAfterOneVideoStepPerAdvance !=
                requested.StopAfterOneVideoStepPerAdvance ||
            existing.ExtractSamsungMetadata != requested.ExtractSamsungMetadata;
        if (quotaOrProfileChanged && processor.IsProcessing)
            return Results.Conflict(new ArchiveErrorResponse(
                "Pause archive processing before changing video proxy limits, encoding profile, Samsung metadata or run limit."));

        // Do not enable video work without explicit approved local tool
        // configuration. This also prevents the UI from advertising success
        // when no executable path/hash was ever configured.
        if (value.Enabled && !ToolsConfigured(configuration))
            return Results.BadRequest(new ArchiveErrorResponse(
                "Configure approved local FFmpeg/FFprobe paths and SHA-256 hashes before enabling video processing."));

        // Tool identity is private launcher configuration. The browser can
        // toggle a boolean but cannot name executable paths or hashes.
        // A disabled video lane must remain disable-able even if a pinned
        // vendor binary was subsequently deleted or replaced.
        if (requested.ExtractSamsungMetadata &&
            (requested.Enabled || !existing.ExtractSamsungMetadata))
        {
            try
            {
                VideoSamsungAutomaticMetadata approvedVendor = new(
                    configuration["PhotoIdentity:VideoProcessing:ExifToolPath"]!,
                    configuration["PhotoIdentity:VideoProcessing:ExifToolSha256"]!);
                await approvedVendor.VerifyToolAsync(token);
            }
            catch (Exception e) when (e is ArgumentException or
                InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return Results.BadRequest(new ArchiveErrorResponse(
                    "Configure a trusted ExifTool executable and approved SHA-256 in the private launcher before enabling Samsung metadata."));
            }
        }

        var controls = new PostgresVideoProcessingControlRepository(database);
        if (!value.Enabled)
        {
            processor.RequestPause();
            await controls.DisableKeepQueuedAsync(token);
        }
        else
        {
            await controls.EnableAsync(token);
        }
        VideoProcessingPreferences saved = await preferences.SaveAsync(
            requested, token);
        var inspector = new PostgresVideoProcessingQueueInspector(database);
        var overview = await inspector.GetOverviewAsync(token);
        return Results.Ok(ToResponse(saved, overview,
            processor.IsProcessing, ToolsConfigured(configuration),
            SamsungToolConfigured(configuration),
            processor.LastResult, processor.LastActivityResult,
            processor.LastAttemptFailure));
    }

    private static async Task<IResult> PreviewRetentionAsync(
        HttpContext context, PostgresCatalogueDatabase database,
        VideoProcessingPreferencesStore preferences,
        VideoArchiveProcessingService processor,
        IConfiguration configuration,
        CancellationToken token)
    {
        if (!IsDirectLoopback(context.Connection.RemoteIpAddress,
                context.Connection.LocalIpAddress))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        try
        {
            VideoRegisteredMaintenanceReport report =
                await new VideoProxyRetentionOperator(
                    database, preferences, processor, configuration)
                    .PreviewAsync(token);
            return Results.Ok(report);
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict(new ArchiveErrorResponse(
                "Retention preview requires configured limits, the video lane disabled and paused, and no running leases."));
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new ArchiveErrorResponse(
                "Invalid video retention settings or private cache configuration."));
        }
        catch (InvalidDataException)
        {
            return Results.Conflict(new ArchiveErrorResponse(
                "The registered proxy evidence is inconsistent; no unverified cache cleanup is permitted."));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Conflict(new ArchiveErrorResponse(
                "The owned private proxy cache could not be accessed."));
        }
        catch (IOException)
        {
            return Results.Conflict(new ArchiveErrorResponse(
                "The owned private proxy cache could not be verified."));
        }
    }

    private static async Task<IResult> ApplyRetentionAsync(
        HttpContext context, VideoProxyRetentionApplyRequest value,
        PostgresCatalogueDatabase database,
        VideoProcessingPreferencesStore preferences,
        VideoArchiveProcessingService processor,
        IConfiguration configuration,
        CancellationToken token)
    {
        if (!IsDirectLoopback(context.Connection.RemoteIpAddress,
                context.Connection.LocalIpAddress))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (value is null || string.IsNullOrWhiteSpace(value.ConfirmationFingerprint))
            return Results.BadRequest(new ArchiveErrorResponse(
                "Review a fresh proxy retention preview before confirming."));
        try
        {
            VideoRegisteredMaintenanceReport report =
                await new VideoProxyRetentionOperator(
                    database, preferences, processor, configuration)
                    .ApplyAsync(value.ConfirmationFingerprint, token);
            return report.DeleteFailures == 0
                ? Results.Ok(report)
                : Results.Conflict(new ArchiveErrorResponse(
                    "Some already revoked private files could not be deleted. Run a new preview and review recovery."));
        }
        catch (ArgumentException)
        {
            return Results.BadRequest(new ArchiveErrorResponse(
                "Invalid proxy retention confirmation."));
        }
        catch (InvalidOperationException)
        {
            return Results.Conflict(new ArchiveErrorResponse(
                "Retention changed or expired, or processing has not fully stopped. Run a new preview."));
        }
        catch (InvalidDataException)
        {
            return Results.Conflict(new ArchiveErrorResponse(
                "The registered proxy evidence is inconsistent; no unverified cache cleanup is permitted."));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Conflict(new ArchiveErrorResponse(
                "The owned private proxy cache could not be accessed."));
        }
        catch (IOException)
        {
            return Results.Conflict(new ArchiveErrorResponse(
                "The owned private proxy cache could not be verified."));
        }
    }

    /// <summary>
    /// Restrict operator-triggered proxy deletion to direct loopback,
    /// independent of an optional trusted-LAN listener or any HTTP headers.
    /// Remote and local socket addresses must BOTH be loopback.
    /// </summary>
    public static bool IsDirectLoopback(IPAddress? remote, IPAddress? local)
    {
        static bool Local(IPAddress? address)
        {
            if (address is null) return false;
            IPAddress checkedAddress = address.IsIPv4MappedToIPv6
                ? address.MapToIPv4() : address;
            return IPAddress.IsLoopback(checkedAddress);
        }
        return Local(remote) && Local(local);
    }

    private static async Task<IResult> RetryFailedAsync(
        Guid jobId, PostgresCatalogueDatabase database,
        CancellationToken token)
    {
        if (jobId == Guid.Empty)
            return Results.BadRequest(new ArchiveErrorResponse(
                "A valid video job ID is required."));
        bool restarted = await new PostgresVideoProcessingJobRepository(database)
            .RestartFailedAsync(jobId, token);
        return restarted
            ? Results.Ok(new { restarted = true })
            : Results.Conflict(new ArchiveErrorResponse(
                "This video job is not a retryable failed/cancelled current revision."));
    }

    /// <summary>Clears a poster or location failure so the background lane tries it again.</summary>
    private static async Task<IResult> RetryEnrichmentAsync(
        Guid revisionId, string step, PostgresCatalogueDatabase database, CancellationToken token)
    {
        if (revisionId == Guid.Empty || !PostgresVideoEnrichmentRepository.IsStep(step))
            return Results.BadRequest(new ArchiveErrorResponse(
                "A valid video and enrichment step (poster or location) are required."));
        bool cleared = await new PostgresVideoEnrichmentRepository(database)
            .ClearFailureAsync(AssetRevisionId.From(revisionId), step, token);
        return cleared
            ? Results.Ok(new { restarted = true })
            : Results.Conflict(new ArchiveErrorResponse("This video step has no recorded failure."));
    }

    private static bool ToolsConfigured(IConfiguration configuration) =>
        VideoProcessingPaths.ToolsConfigured(configuration);

    private static bool SamsungToolConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["PhotoIdentity:VideoProcessing:ExifToolPath"]) &&
        !string.IsNullOrWhiteSpace(configuration["PhotoIdentity:VideoProcessing:ExifToolSha256"]);

    private static VideoProcessingSettingsResponse ToResponse(
        VideoProcessingPreferences settings,
        VideoProcessingQueueOverview status,
        bool processing, bool configured, bool samsungToolConfigured, string lastResult,
        string lastActivityResult,
        VideoAttemptFailureDiagnostic? lastAttemptFailure) =>
        new(settings.Enabled, settings.IncludeOnlineOnly,
            settings.MaximumCacheMiB, settings.MaximumProxyMiB,
            settings.EncodingProfile, settings.RetentionAgeHours,
            settings.StopAfterOneVideoStepPerAdvance,
            settings.EnrichInBackground,
            settings.ExtractSamsungMetadata, samsungToolConfigured,
            processing, configured, status.Queued, status.Running,
            status.Succeeded, status.Failed, status.Cancelled,
            status.ExpiredLeases, lastResult,
            lastAttemptFailure, lastActivityResult);
}
