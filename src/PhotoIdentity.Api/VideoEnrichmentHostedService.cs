using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Api;

/// <summary>off | idle | working (on RelativePath) | waiting (Reason). In memory only.</summary>
public sealed record VideoEnrichmentSnapshot(string State, string? Reason = null, string? RelativePath = null);

public sealed class VideoEnrichmentState
{
    private VideoEnrichmentSnapshot _snapshot = new("off");
    public VideoEnrichmentSnapshot Current => Volatile.Read(ref _snapshot);
    public void Set(VideoEnrichmentSnapshot snapshot) => Volatile.Write(ref _snapshot, snapshot);
}

/// <summary>
/// #1033 background video enrichment: one video with a playable copy at a time gets its poster and its
/// caption stills/captions (from the SHA-verified playable copy) and its Place (from GPS
/// already in the catalogue). It runs
/// with the app, independent of Advance archive, and yields while photo analysis runs.
/// It never resolves, opens or hydrates an original; online-only originals are enriched too.
/// </summary>
public sealed class VideoEnrichmentHostedService(
    PostgresCatalogueDatabase database,
    VideoProcessingPreferencesStore preferences,
    VideoPlaceResolver places,
    VideoCaptionStep captions,
    IConfiguration configuration,
    VideoEnrichmentState state,
    TimeProvider time,
    ILogger<VideoEnrichmentHostedService> logger) : BackgroundService
{
    public const string Actor = "video-enrichment";
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan NotReadyDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProviderDelay = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ServiceDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan NextVideoDelay = TimeSpan.FromSeconds(1);

    private readonly PostgresVideoEnrichmentRepository _queue = new(database);
    // A blocked step pauses only itself, so the other steps keep going for every video.
    private DateTimeOffset _postersBlockedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _placesBlockedUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _captionsBlockedUntil = DateTimeOffset.MinValue;
    private string _captionsBlockedReason = "captions-not-ready";
    // A video whose captions were refused is skipped for a while, so it cannot hold up the
    // others: the queue is oldest first. In memory only; nothing is recorded against it.
    private readonly Dictionary<AssetRevisionId, DateTimeOffset> _captionsSkippedUntil = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan delay;
            try
            {
                delay = await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError("Background video enrichment failed unexpectedly ({Type}).",
                    exception.GetType().Name);
                state.Set(new("waiting", "error"));
                delay = NotReadyDelay;
            }
            await Task.Delay(delay, time, stoppingToken);
        }
    }

    /// <summary>Enriches at most one video and returns how long to wait before the next.</summary>
    public async Task<TimeSpan> RunOnceAsync(CancellationToken token)
    {
        if (!preferences.Current.EnrichInBackground)
        {
            state.Set(new("off"));
            return IdleDelay;
        }
        if ((await new PostgresVideoPhotoPriorityProbe(database).GetAsync(token)).PhotoWorkActive)
        {
            state.Set(new("waiting", "photos-first"));
            return IdleDelay;
        }
        DateTimeOffset now = time.GetUtcNow();
        bool posters = VideoProcessingPaths.ToolsConfigured(configuration) && now >= _postersBlockedUntil;
        bool locations = places.IsConfigured && now >= _placesBlockedUntil;
        bool captioning = captions.IsConfigured && now >= _captionsBlockedUntil;
        foreach (AssetRevisionId expired in _captionsSkippedUntil
                     .Where(skip => skip.Value <= now).Select(skip => skip.Key).ToArray())
            _captionsSkippedUntil.Remove(expired);
        VideoEnrichmentCandidate? video = await _queue.FindNextAsync(now, posters, locations,
            captioning, _captionsSkippedUntil.Keys.Select(revision => revision.Value).ToArray(), token);
        if (video is null)
        {
            state.Set(Blocked(now) is { } blocked ? new("waiting", blocked) : new("idle"));
            return IdleDelay;
        }

        state.Set(new("working", RelativePath: video.RelativePath));
        TimeSpan delay = NextVideoDelay;
        // Steps are independent: a failure in one is recorded and the next still runs.
        // A step blocked by the machine or the provider pauses only that step.
        if (video.PosterDue && !await RunPosterAsync(video.RevisionId, token))
            _postersBlockedUntil = now + NotReadyDelay;
        if (video.LocationDue)
        {
            TimeSpan? pause = await RunLocationAsync(video.RevisionId, token);
            if (pause is null) _placesBlockedUntil = now + ProviderDelay;
            else delay = Max(delay, pause.Value);
        }
        if (video.CaptionsDue)
        {
            switch (await RunCaptionsAsync(video, token))
            {
                case VideoCaptionOutcome.NotReady:
                    _captionsBlockedUntil = now + NotReadyDelay;
                    _captionsBlockedReason = "captions-not-ready";
                    break;
                case VideoCaptionOutcome.ServiceUnavailable:
                    _captionsBlockedUntil = now + ServiceDelay;
                    _captionsBlockedReason = captions.ServiceCode;
                    break;
                case VideoCaptionOutcome.Skipped:
                    _captionsSkippedUntil[video.RevisionId] = now + PostgresVideoEnrichmentRepository.RetryAfter;
                    break;
            }
        }
        state.Set(Blocked(now) is { } waiting ? new("waiting", waiting) : new("idle"));
        return delay;
    }

    private string? Blocked(DateTimeOffset now) =>
        now < _postersBlockedUntil ? "video-tools-not-ready"
        : now < _placesBlockedUntil ? "place-lookup-unavailable"
        : now < _captionsBlockedUntil ? _captionsBlockedReason
        : null;

    /// <returns>False when the tools or folders are not ready; nothing is recorded then.</returns>
    private async Task<bool> RunPosterAsync(AssetRevisionId revision, CancellationToken token)
    {
        string? code;
        try
        {
            string Tool(string key) => VideoProcessingPaths.Tool(configuration, key)!;
            bool created = await VideoProxyPosterCreator.TryCreateForPublishedProxyAsync(
                database, revision, VideoProcessingPaths.CacheRoot(configuration),
                EnsurePosterRoot(), Tool("FfmpegPath"), Tool("FfmpegSha256"),
                Tool("FfprobePath"), Tool("FfprobeSha256"), token);
            // False: the playable copy is no longer current, or a poster already exists.
            code = created ? null : "not-current";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            // Missing/unapproved tools, unsafe roots or low scratch space: an environment
            // problem, not this video's.
            logger.LogWarning("Video posters are not ready: tools or folders need attention.");
            return false;
        }
        catch (Exception exception)
        {
            code = exception switch
            {
                TimeoutException or OperationCanceledException => "timeout",
                VideoPosterException poster => poster.Code,
                IOException => "proxy-unavailable",
                _ => "worker-error",
            };
            // Never log paths or tool output.
            logger.LogWarning("Video poster failed ({Code}).", code);
        }
        await RecordAsync(revision, PostgresVideoEnrichmentRepository.PosterStep, code, token);
        return true;
    }

    /// <summary>A failed attempt is recorded on the FrameEvidence job, which has its own Retry.
    /// NotReady (video processing off or busy, setup problem) and ServiceUnavailable (caption
    /// service health check failed) pause captions for every video; Skipped pauses only this video.</summary>
    private async Task<VideoCaptionOutcome> RunCaptionsAsync(
        VideoEnrichmentCandidate video, CancellationToken token)
    {
        try
        {
            VideoCaptionOutcome outcome = await captions.RunAsync(video, token);
            if (outcome == VideoCaptionOutcome.Failed)
            {
                VideoWorkerCycleResult? attempt = captions.LastAttempt;
                // Fixed labels only: never paths, names or tool output.
                VideoAttemptFailureDiagnostic? failure = attempt?.Failure is { } reported
                    ? VideoAttemptFailureDiagnostics.Sanitize(reported) : null;
                logger.LogWarning(
                    "Video captions failed ({Reason}; stage {Stage}; {FailureClass}); see the video's caption job.",
                    attempt?.ReasonCode, failure?.Stage, failure?.FailureClass);
            }
            else if (outcome == VideoCaptionOutcome.Skipped)
                logger.LogInformation("Video captions skipped for one video; retried in an hour.");
            return outcome;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            // Before a job is claimed: folders or configuration need attention.
            logger.LogWarning("Video captions are not ready ({Type}).", exception.GetType().Name);
            return VideoCaptionOutcome.NotReady;
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    /// <returns>The provider pacing delay, or null when the provider asked us to back off.</returns>
    private async Task<TimeSpan?> RunLocationAsync(AssetRevisionId revision, CancellationToken token)
    {
        string? code;
        try
        {
            VideoPlaceOutcome outcome = await places.ResolveAsync(revision, Actor, token);
            if (outcome is VideoPlaceOutcome.ProviderUnavailable or VideoPlaceOutcome.NotConfigured)
                return null;
            code = outcome switch
            {
                VideoPlaceOutcome.Applied => null,
                VideoPlaceOutcome.NoResult => "no-result",
                VideoPlaceOutcome.LookupFailed => "lookup-failed",
                VideoPlaceOutcome.ManualPlace => "manual-place",
                VideoPlaceOutcome.NoGps => "no-gps",
                VideoPlaceOutcome.Changed => "changed",
                _ => "not-found",
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            code = "worker-error";
            logger.LogWarning("Video place lookup failed ({Type}).", exception.GetType().Name);
        }
        await RecordAsync(revision, PostgresVideoEnrichmentRepository.LocationStep, code, token);
        return places.MinimumRequestInterval;
    }

    private async Task RecordAsync(
        AssetRevisionId revision, string step, string? code, CancellationToken token)
    {
        if (code is null) await _queue.ClearFailureAsync(revision, step, token);
        else await _queue.RecordFailureAsync(revision, step, code, time.GetUtcNow(), token);
    }

    /// <summary>Only the fixed application-local default is created; a configured root must exist.</summary>
    private string EnsurePosterRoot()
    {
        string root = VideoProcessingPaths.PosterRoot(configuration);
        if (VideoProcessingPaths.ConfiguredPosterRoot(configuration) is null)
            Directory.CreateDirectory(root);
        return root;
    }
}
