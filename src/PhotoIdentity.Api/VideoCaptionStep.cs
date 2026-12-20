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
    /// <summary>This video cannot be captioned now (its playable copy or job was refused);
    /// nothing was recorded. Other videos go on.</summary>
    Skipped,
}

/// <summary>
/// #1033 caption step of the background lane: the same FrameEvidence job, lease and
/// producer as the selected-frame CLI, run in the app. Frames come only from the
/// SHA-verified playable copy; captions from the loopback Ollama that photo captions use
/// (ADR-0011/0013), with the CLIP model of semantic search. Publication is atomic in the
/// frame-evidence repository, so a timeout or partial output publishes nothing.
/// </summary>
public sealed class VideoCaptionStep(
    PostgresCatalogueDatabase database,
    IConfiguration configuration,
    PhotoSemanticSearchConfiguration clip,
    PhotoCaptionGenerationConfiguration ollama,
    Func<VideoRegisteredProxyFrameProducerOptions, IVideoFrameEvidenceProducer>? producer = null)
{
    internal const string ScratchName = "photoidentity-frame-evidence-enrichment";
    private const long MaxScratchBytes = 320L * 1024 * 1024;

    // The selected-frame CLI's limits: one job, at most four frames, 13 minutes.
    private static readonly VideoProcessingBudget Budget = new(
        Enabled: true, Paused: false, MaximumConcurrentJobs: 1,
        MaximumSourceBytes: PostgresVideoEnrichmentRepository.MaximumCaptionSourceBytes,
        MaximumTemporaryBytes: MaxScratchBytes,
        MaximumExtractedFrames: VideoFrameSceneSamplingIdentity.MaximumFrames,
        MaximumJobSeconds: 13 * 60);

    /// <summary>FFmpeg, the CLIP files and both pinned model digests are configured.</summary>
    public bool IsConfigured =>
        VideoProcessingPaths.ToolsConfigured(configuration) &&
        VideoDerivativeArtifactPath.IsHash(clip.ExpectedModelSha256) &&
        VideoDerivativeArtifactPath.IsHash(ollama.ApprovedModelSha256) &&
        clip.AssetsExist;

    public async Task<VideoCaptionOutcome> RunAsync(
        VideoEnrichmentCandidate video, CancellationToken token)
    {
        VideoProcessingControlState control =
            await new PostgresVideoProcessingControlRepository(database).GetAsync(token);
        if (!control.Enabled || control.Paused ||
            (await new PostgresVideoProcessingQueueInspector(database).GetOverviewAsync(token)).Running > 0)
            return VideoCaptionOutcome.NotReady;
        Guid? proxyJob = await new PostgresVideoFrameProxyPilotSource(database)
            .FindCurrentProxyJobAsync(video.RevisionId.Value, token);
        if (proxyJob is null || Plan(video.DurationSeconds) is not { } plan)
            return VideoCaptionOutcome.Skipped;
        (int frames, string policy) = plan;

        string ffmpegSha = VideoProcessingPaths.Tool(configuration, "FfmpegSha256")!;
        var options = new VideoRegisteredProxyFrameProducerOptions(
            VideoProcessingPaths.CacheRoot(configuration),
            VideoArchiveProcessingService.PrepareOwnedScratch(ScratchName),
            VideoProcessingPaths.Tool(configuration, "FfmpegPath")!, ffmpegSha,
            clip.ModelPath, clip.TokenizerVocabularyPath, clip.TokenizerMergesPath,
            ollama.Model, clip.ExpectedModelSha256!, ollama.ApprovedModelSha256!,
            SelectedProxyJobId: proxyJob.Value, OllamaBaseUri: ollama.OllamaBaseUri);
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
        return result.Published ? VideoCaptionOutcome.Published
            : result.Claimed ? VideoCaptionOutcome.Failed
            : VideoCaptionOutcome.Skipped;
    }

    /// <summary>Up to four evenly spaced stills; fewer when the clip is too short.</summary>
    private static (int Frames, string Policy)? Plan(decimal durationSeconds)
    {
        for (int frames = VideoFrameSceneSamplingIdentity.MaximumFrames; frames >= 1; frames--)
        {
            string policy = VideoFrameSceneSamplingIdentity.CreateInterval(frames);
            try
            {
                if (VideoFrameSceneSamplingIdentity.BuildPlan(durationSeconds, frames, policy)
                        .Samples.Count == frames)
                    return (frames, policy);
            }
            catch (ArgumentException)
            {
                // Too short for this many frames.
            }
        }
        return null;
    }
}
