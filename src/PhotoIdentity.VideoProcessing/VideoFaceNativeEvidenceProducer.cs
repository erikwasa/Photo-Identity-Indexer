using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Imaging.OpenCv;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Recognition.Onnx.Models;
using PhotoIdentity.Recognition.Onnx.SFace;
using PhotoIdentity.Recognition.Onnx.YuNet;
using PhotoIdentity.Source.OneDriveSync;
using PhotoIdentity.Video;

namespace PhotoIdentity.VideoProcessing;

/// <summary>Frame counts and the faces chosen for review; nothing is persisted here.</summary>
public sealed record VideoFaceFrameRun(
    int FramesRequested, int FramesFailed,
    IReadOnlyList<VideoFaceEmbeddingObservation> FacesToReview);

/// <summary>
/// Operator-configured inputs only. Used by the Archive run and the selected
/// one-shot CLI after a time-limited FaceEvidence lease is claimed.
/// Not available through a public API.
/// </summary>
public sealed record VideoFaceNativeProducerOptions(
    string ScratchRoot, string FfmpegPath, string FfmpegSha256,
    string ManifestDirectory, string ModelDirectory)
{
    public void Validate()
    {
        foreach (string path in new[] {
            ScratchRoot, FfmpegPath, ManifestDirectory, ModelDirectory
        })
        {
            if (string.IsNullOrWhiteSpace(path) ||
                !Path.IsPathFullyQualified(path) ||
                (OperatingSystem.IsWindows() &&
                 path.StartsWith(@"\\", StringComparison.Ordinal)))
                throw new ArgumentException(
                    "Native video face processing requires local absolute inputs.");
        }
        if (!VideoDerivativeArtifactPath.IsHash(FfmpegSha256))
            throw new ArgumentException("Approved FFmpeg digest is required.");
    }
}

/// <summary>
/// Single-lease native video face *producer*. Stages only
/// source-verified current local video bytes; invokes digest-pinned FFmpeg
/// with Windows Job Object limits, and runs approved YuNet/SFace in memory.
///
/// Deliberately returns ONLY an ephemeral embedding proposal. It cannot
/// publish evidence, complete jobs, create identity assignments, or
/// independently authorize a new derivative kind. The selected
/// VideoFaceEvidenceWorkerAdapter monitors the lease through the *scoring
/// and database commit* stage before invoking PostgresVideoFaceMatchPublisher.
/// </summary>
public sealed class VideoFaceNativeEvidenceProducer(
    PostgresCatalogueDatabase database, VideoFaceNativeProducerOptions options)
    : IVideoFaceEmbeddingProducer
{
    private static VideoToolExecutionBudget FrameBudget => new(
        MaximumWallTime: TimeSpan.FromSeconds(60),
        MaximumTemporaryBytes: 16L * 1024 * 1024,
        MaximumTemporaryEntries: 12,
        InspectionInterval: TimeSpan.FromMilliseconds(200),
        WindowsJobLimits: new WindowsVideoJobLimits(
            // 768 MiB is too little to decode one 4K frame (FFmpeg ENOMEM).
            MaximumJobMemoryMiB: 1536, MaximumProcesses: 1,
            MaximumCpuPercent: 20));

    public async Task<VideoFaceEmbeddingPublication?> ProduceAsync(
        VideoProcessingJobLease lease, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (!OperatingSystem.IsWindows() ||
            !VideoFaceEvidenceLeaseIdentity.Matches(
                lease.DerivativeKind, lease.PolicyVersion,
                lease.PresetVersion, lease.RequestedFrames) ||
            lease.ToolSha256 != options.FfmpegSha256 ||
            lease.RequestedFrames is < VideoFaceEvidenceLeaseIdentity.MinimumFrames
                or > VideoFaceEvidenceLeaseIdentity.MaximumFrames ||
            lease.SourceBytes is < 1 or > 1024L * 1024 * 1024 ||
            lease.TemporaryBytes < lease.SourceBytes + FrameBudget.MaximumTemporaryBytes)
            throw new InvalidOperationException(
                "No exact approved FaceEvidence lease and bounded source budget.");

        string root = VideoFrameEvidenceScratchGuard.Validate(options.ScratchRoot);
        VideoScratchCapacityGuard.EnsureCapacity(root, lease.TemporaryBytes);
        var queue = new PostgresVideoProcessingJobRepository(database);
        var safety = new PostgresVideoLeaseSafetyProbe(database);
        using CancellationTokenSource work = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task monitor = MonitorLeaseAsync(queue, safety, lease, work);
        try
        {
            await RequirePermit(work.Token);
            VideoRevisionInspection? inspection =
                await new PostgresVideoEvidenceRepository(database).GetInspectionAsync(
                    lease.RevisionId, work.Token);
            if (inspection is null || inspection.InspectionStatus != "supported" ||
                !VideoColourSignal.IsAdmitted(inspection) ||
                inspection.DurationSeconds is null ||
                inspection.DurationSeconds.Value is < 0.2m or > 3600m ||
                inspection.CodedWidth is null ||
                inspection.CodedWidth.Value is < 1 or > VideoFaceNativeFrameProfile.MaximumEdge ||
                inspection.CodedHeight is null ||
                inspection.CodedHeight.Value is < 1 or > VideoFaceNativeFrameProfile.MaximumEdge)
                throw new InvalidOperationException(
                    "Native face processing requires inspected bounded SDR or HLG source geometry.");

            long durationMs = VideoFaceEvidenceLeaseIdentity.DurationMilliseconds(inspection.DurationSeconds.Value);
            if (VideoFaceEvidenceLeaseIdentity.FrameTimestamps(durationMs).Count !=
                lease.RequestedFrames)
                throw new InvalidOperationException("Face frame count does not match the lease.");

            // Resolve SHA evidence from the registered catalogue, never
            // from an operator-supplied source filename or manifest.
            VideoLeasedLocalSource? source =
                await new PostgresVideoLocalSourceLocator(database).ResolveAsync(
                    lease, work.Token);
            if (source is null)
                throw new InvalidOperationException("The current video source is not authorized.");

            await using VideoStagedLocalCopy staged =
                await new VideoLeasedInputPreparer(database).PrepareAsync(
                    lease, root, work.Token);
            await RequirePermit(work.Token);

            ModelManifestLoader loader = new();
            ModelManifest yunet = await loader.LoadAsync(
                Path.Combine(options.ManifestDirectory, "yunet-2023mar-fp32.json"),
                work.Token);
            ModelManifest sface = await loader.LoadAsync(
                Path.Combine(options.ManifestDirectory, "sface-2021dec-fp32.json"),
                work.Token);
            VideoFaceNativeFrameAnalyzer.ValidateModels(
                yunet.ToDescriptor(), sface.ToDescriptor());
            string yunetFile = Path.Combine(options.ModelDirectory, yunet.FileName);
            string sfaceFile = Path.Combine(options.ModelDirectory, sface.FileName);
            ModelFileVerifier verifier = new();
            await verifier.VerifyOrThrowAsync(yunetFile, yunet, CancellationToken.None);
            await verifier.VerifyOrThrowAsync(sfaceFile, sface, CancellationToken.None);
            await RequirePermit(work.Token);

            using YuNetFaceDetector detector = new(yunet, yunetFile, DetectorOptions);
            using SFaceFaceEmbedder embedder = new(sface, sfaceFile);
            var analyzer = new VideoFaceNativeFrameAnalyzer(
                detector, new OpenCvFaceAligner(), embedder);
            VideoFaceFrameRun run = await AnalyzeFramesAsync(
                options.FfmpegPath, options.FfmpegSha256, root, staged.FilePath,
                durationMs, analyzer, RequirePermit, FrameTimeout, work.Token,
                toneMapHlg: VideoColourSignal.IsHlg(inspection.ColorTransfer));

            await RequirePermit(work.Token);
            // Even a complete, all-empty sampling pass must produce a
            // source-attested receipt under the live lease. Zero observations
            // never imply that the entire video contains no people.
            // The eventual guarded adapter must recheck this source/lease
            // through score+commit; this producer itself writes NOTHING.
            return new VideoFaceEmbeddingPublication(
                lease.RevisionId, source.Sha256,
                "wi0155-native-face-evidence-v1",
                yunet.ModelId, yunet.Sha256,
                sface.ModelId, sface.Sha256,
                "sface-five-point-v1", run.FacesToReview);
        }
        finally
        {
            work.Cancel();
            await monitor;
        }

        async Task RequirePermit(CancellationToken ct)
        {
            VideoExecutionPermit permit = await safety.CheckAsync(lease, ct);
            if (!permit.Allowed)
                throw new OperationCanceledException(
                    "Native video face source/lease authorization was revoked.", ct);
        }
    }

    /// <summary>YuNet tiled mode at 0.80 confidence, as measured in #884.</summary>
    public static YuNetDetectorOptions DetectorOptions => new()
    {
        ConfidenceThreshold = VideoFacesToReview.MinimumConfidence,
        PipelineMode = YuNetDetectorPipelineMode.MultiScale,
        TileSize = 1024,
        TileOverlap = 0.20,
        MergeNmsThreshold = 0.30,
    };

    /// <summary>Extraction plus inference for one frame.</summary>
    public static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Extracts and analyses the evenly spaced frames one at a time. A frame
    /// that fails or times out is skipped; the run fails only when every
    /// frame fails. Each frame's temporary JPEG lives in a supervisor
    /// workspace that is deleted when FFmpeg exits, also on failure.
    /// Cancellation of <paramref name="token"/> still aborts the run.
    /// HLG frames are tone-mapped to SDR before detection (#1037).
    /// </summary>
    public static async Task<VideoFaceFrameRun> AnalyzeFramesAsync(
        string ffmpegPath, string ffmpegSha256, string scratchRoot,
        string stagedFile, long durationMs,
        VideoFaceNativeFrameAnalyzer analyzer,
        Func<CancellationToken, Task> beforeEachFrame,
        TimeSpan frameTimeout, CancellationToken token, bool toneMapHlg = false)
    {
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(beforeEachFrame);
        IReadOnlyList<long> timestamps =
            VideoFaceEvidenceLeaseIdentity.FrameTimestamps(durationMs);
        List<VideoFaceEmbeddingObservation> faces = [];
        int failed = 0;
        for (int i = 0; i < timestamps.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            await beforeEachFrame(token);
            using CancellationTokenSource frameWork =
                CancellationTokenSource.CreateLinkedTokenSource(token);
            frameWork.CancelAfter(frameTimeout);
            try
            {
                var sample = new VideoFrameSample(timestamps[i], null);
                ImageFrame? frame = await ExtractFrameAsync(
                    ffmpegPath, ffmpegSha256, scratchRoot, stagedFile,
                    sample.TimestampMilliseconds, durationMs, toneMapHlg, frameWork.Token);
                if (frame is null)
                {
                    failed++;
                    continue;
                }
                // Closeups are cut now, while the native frame is in memory (#1076).
                faces.AddRange((await analyzer.AnalyzeAsync(
                    frame, i, sample.TimestampMilliseconds, frameWork.Token))
                    .Select(face => face with
                    {
                        Closeup = VideoFaceCloseupRenderer.Render(
                            frame, face.FrameWidth, face.FrameHeight,
                            face.X, face.Y, face.Width, face.Height, frameWork.Token).Bytes,
                    }).ToArray());
            }
            catch (Exception error) when (
                !token.IsCancellationRequested &&
                (error is not OperationCanceledException || frameWork.IsCancellationRequested))
            {
                failed++;
            }
        }

        if (failed == timestamps.Count)
            throw VideoFaceFailureEvidence.Mark(
                new InvalidDataException("No video frame could be analysed."),
                "native-frame-extraction");
        return new(timestamps.Count, failed, VideoFacesToReview.Select(faces));
    }

    /// <summary>
    /// One upright frame at the original's own size, or null when FFmpeg fails. Its temporary
    /// JPEG is deleted before this returns, also on failure.
    /// </summary>
    public static async Task<ImageFrame?> ExtractFrameAsync(
        string ffmpegPath, string ffmpegSha256, string scratchRoot, string stagedFile,
        long timestampMs, long durationMs, bool toneMapHlg, CancellationToken token)
    {
        ImageFrame? frame = null;
        VideoToolExecutionResult result = await new VideoToolProcessSupervisor().RunAsync(
            ffmpegPath, ffmpegSha256, scratchRoot,
            workspace => VideoFaceNativeFrameProfile.BuildArguments(
                stagedFile, workspace, new VideoFrameSample(timestampMs, null), durationMs, toneMapHlg),
            FrameBudget,
            afterSuccessfulExit: async (workspace, ct) =>
                frame = await VideoFaceNativeFrameProfile.ReadValidatedFrameAsync(
                    Path.Combine(workspace, VideoFaceNativeFrameProfile.OutputName), ct),
            cancellationToken: token);
        return result.ExitCode == 0 ? frame : null;
    }

    private static async Task MonitorLeaseAsync(
        PostgresVideoProcessingJobRepository queue,
        PostgresVideoLeaseSafetyProbe safety,
        VideoProcessingJobLease lease, CancellationTokenSource work)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(10));
        try
        {
            while (await timer.WaitForNextTickAsync(work.Token))
            {
                bool allowed;
                try
                {
                    allowed = await queue.TryHeartbeatAsync(
                        lease.Id, lease.LeaseToken, 0, work.Token) &&
                        (await safety.CheckAsync(lease, work.Token)).Allowed;
                }
                catch (OperationCanceledException) when (work.IsCancellationRequested)
                {
                    break;
                }
                catch
                {
                    allowed = false;
                }
                if (!allowed)
                {
                    work.Cancel();
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested)
        {
            // Normal owner-controlled cancellation on exit.
        }
    }
}
