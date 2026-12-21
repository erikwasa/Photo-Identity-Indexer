using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Api;

public enum VideoCaptionOutcome
{
    /// <summary>A complete caption batch was published.</summary>
    Published,
    /// <summary>The attempt failed; the FrameEvidence job keeps the code, attempts and Retry.</summary>
    Failed,
    /// <summary>Video processing is off or busy; nothing was recorded. Affects every video.</summary>
    NotReady,
    /// <summary>The caption service failed its health check before any job was claimed;
    /// nothing was recorded. Affects every video; the reason is <see cref="VideoCaptionStep.ServiceCode"/>.</summary>
    ServiceUnavailable,
    /// <summary>This video cannot be captioned now (its playable copy or job was refused);
    /// nothing was recorded. Other videos go on.</summary>
    Skipped,
}

/// <summary>
/// #1033/#1052 caption step of the background lane: the FrameEvidence job, lease and
/// producer, run in the app. Stills come only from the SHA-verified playable copy, picked by
/// scene changes plus even sampling; captions and the combined description come from the Azure
/// caption service that photo captions use (ADR-0015), with the CLIP model of semantic search.
/// The service is health-checked before a job is claimed. Publication is atomic in the
/// frame-evidence repository, so a timeout or partial output publishes nothing.
/// </summary>
public sealed class VideoCaptionStep(
    PostgresCatalogueDatabase database,
    IConfiguration configuration,
    PhotoSemanticSearchConfiguration clip,
    PhotoCaptionGenerationConfiguration ollama,
    CaptionServiceMonitor service,
    Func<VideoRegisteredProxyFrameProducerOptions, IVideoFrameEvidenceProducer>? producer = null)
{
    internal const string ScratchName = "photoidentity-frame-evidence-enrichment";
    private const long MaxScratchBytes = 320L * 1024 * 1024;

    // One job, up to the 24-still cap, 20 minutes: scene detection (at most 8 minutes), then
    // one caption request per still and one text-only combine request.
    private static readonly VideoProcessingBudget Budget = new(
        Enabled: true, Paused: false, MaximumConcurrentJobs: 1,
        MaximumSourceBytes: PostgresVideoEnrichmentRepository.MaximumCaptionSourceBytes,
        MaximumTemporaryBytes: MaxScratchBytes,
        MaximumExtractedFrames: VideoFrameStorySelector.MaximumFrames,
        MaximumJobSeconds: 20 * 60);

    /// <summary>The caption service's last health answer, shown while captions pause.</summary>
    public string ServiceCode => service.CurrentCode;

    /// <summary>The last claimed attempt's path-free result, for the lane's failure warning.</summary>
    public VideoWorkerCycleResult? LastAttempt { get; private set; }

    /// <summary>FFmpeg, the CLIP files, both pinned model digests and the caption service are configured.</summary>
    public bool IsConfigured =>
        ollama.Endpoint is not null &&
        VideoProcessingPaths.ToolsConfigured(configuration) &&
        VideoDerivativeArtifactPath.IsHash(clip.ExpectedModelSha256) &&
        VideoDerivativeArtifactPath.IsHash(ollama.ApprovedModelSha256) &&
        clip.AssetsExist;

    public async Task<VideoCaptionOutcome> RunAsync(
        VideoEnrichmentCandidate video, CancellationToken token)
    {
        VideoProcessingControlState control =
            await new PostgresVideoProcessingControlRepository(database).GetAsync(token);
        if (!control.Enabled || control.Paused)
            return VideoCaptionOutcome.NotReady;
        // Only a live lease makes captions wait (#1058). A job whose lease expired is
        // recovered by the claim below, inside the claim lock, as Advance archive's is.
        VideoProcessingQueueOverview queue =
            await new PostgresVideoProcessingQueueInspector(database).GetOverviewAsync(token);
        if (queue.Running - queue.ExpiredLeases > 0)
            return VideoCaptionOutcome.NotReady;
        Guid? proxyJob = await new PostgresVideoFrameProxyPilotSource(database)
            .FindCurrentProxyJobAsync(video.RevisionId.Value, token);
        if (proxyJob is null || video.DurationSeconds is < 0.2m or > 3600m)
            return VideoCaptionOutcome.Skipped;
        // How many stills scales with the clip length; where they go is decided on the
        // playable copy itself (scene changes), so the job holds the upper bound.
        int frames = VideoFrameStorySelector.FrameCount(
            (long)decimal.Round(video.DurationSeconds * 1000m, 0, MidpointRounding.AwayFromZero));
        string policy = VideoFrameStorySelector.Policy(frames);
        // Before a job is claimed: while the service is down, unauthorized, serving another
        // model or still starting, no attempt is used and nothing is recorded.
        if (!(await service.CheckAsync(token)).IsReady)
            return VideoCaptionOutcome.ServiceUnavailable;

        string ffmpegSha = VideoProcessingPaths.Tool(configuration, "FfmpegSha256")!;
        var options = new VideoRegisteredProxyFrameProducerOptions(
            VideoProcessingPaths.CacheRoot(configuration),
            VideoArchiveProcessingService.PrepareOwnedScratch(ScratchName),
            VideoProcessingPaths.Tool(configuration, "FfmpegPath")!, ffmpegSha,
            clip.ModelPath, clip.TokenizerVocabularyPath, clip.TokenizerMergesPath,
            ollama.Model, clip.ExpectedModelSha256!, ollama.ApprovedModelSha256!,
            SelectedProxyJobId: proxyJob.Value, CaptionService: ollama.Endpoint);
        options.Validate();

        // The job's source size is its identity only: the original is never read,
        // so an online-only original is admitted as the CLI admits it.
        Guid job;
        try
        {
            job = await new PostgresVideoProcessingJobRepository(database).EnqueueAsync(
                new VideoDerivativeJobIdentity(video.RevisionId, VideoDerivativeKind.FrameEvidence,
                    policy, VideoFrameExtractionProfile.Version, ffmpegSha),
                Budget,
                new VideoProcessingCandidate(IsCurrentRevision: true, IsExcluded: false,
                    IsLocallyAvailable: true, HasSupportedInspection: true,
                    video.SizeBytes, MaxScratchBytes, frames),
                token);
        }
        catch (InvalidOperationException)
        {
            // This video was refused: it changed, was excluded, is over the job limits
            // or has a OneDrive release pending.
            return VideoCaptionOutcome.Skipped;
        }
        IVideoFrameEvidenceProducer frameProducer = producer?.Invoke(options)
            ?? new VideoRegisteredProxyFrameEvidenceProducer(database, options);
        VideoWorkerCycleResult result = await new VideoWorkerAttemptCoordinator(database)
            .RunOneAsync(Budget, new VideoFrameEvidenceWorkerAdapter(database, frameProducer),
                selectedJobId: job, token: token);
        LastAttempt = result;
        return result.Published ? VideoCaptionOutcome.Published
            : result.Claimed ? VideoCaptionOutcome.Failed
            : VideoCaptionOutcome.Skipped;
    }
}
