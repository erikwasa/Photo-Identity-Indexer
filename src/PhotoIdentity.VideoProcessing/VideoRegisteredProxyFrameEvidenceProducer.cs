using System.Security.Cryptography;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Recognition.Onnx.Semantic;
using PhotoIdentity.Video;

namespace PhotoIdentity.VideoProcessing;

/// <summary>
/// Immutable, operator-supplied local tool/model inputs for the separately
/// reviewed FrameEvidence worker. This is NOT a CLI, hosted service, or
/// automatic activation. Captions come only from the operator-controlled Azure caption
/// service over HTTPS (ADR-0015); there is no fallback endpoint.
/// </summary>
public sealed record VideoRegisteredProxyFrameProducerOptions(
    string CacheRoot, string ScratchRoot,
    string FfmpegPath, string FfmpegSha256,
    string ClipModelPath, string ClipVocabularyPath, string ClipMergesPath,
    string OllamaModel = OllamaVisionCaptionClient.DefaultModel,
    string ExpectedClipSha256 = "", string ExpectedOllamaSha256 = "",
    Guid SelectedProxyJobId = default,
    CaptionServiceEndpoint? CaptionService = null)
{
    public void Validate()
    {
        foreach (string path in new[] {
            CacheRoot, ScratchRoot, FfmpegPath, ClipModelPath,
            ClipVocabularyPath, ClipMergesPath
        })
        {
            if (string.IsNullOrWhiteSpace(path) ||
                !Path.IsPathFullyQualified(path) ||
                (OperatingSystem.IsWindows() &&
                 path.StartsWith(@"\\", StringComparison.Ordinal)))
                throw new ArgumentException(
                    "Frame evidence tools and storage must have local absolute paths.");
        }

        if (SelectedProxyJobId == Guid.Empty)
            throw new ArgumentException("A selected published proxy job UUID is required.");
        if (!VideoDerivativeArtifactPath.IsHash(FfmpegSha256) ||
            !VideoDerivativeArtifactPath.IsHash(ExpectedClipSha256) ||
            !VideoDerivativeArtifactPath.IsHash(ExpectedOllamaSha256) ||
            string.IsNullOrWhiteSpace(OllamaModel) ||
            OllamaModel.Length > 100 || OllamaModel.Any(char.IsControl))
            throw new ArgumentException("Frame evidence model/tool identity is invalid.");
        if (CaptionService is null)
            throw new ArgumentException("Frame captions require the configured caption service.");
        CaptionServiceEndpoint.Parse(CaptionService.Origin.AbsoluteUri, CaptionService.Token);
    }
}


/// <summary>
/// Test seam only: stand-ins for the local CLIP encoder and the HTTPS transport to the caption
/// service. Production passes none, so the pinned CLIP model and a real HTTPS client are used.
/// </summary>
public sealed record VideoFrameProducerTestSeams(
    Func<ImageFrame, CancellationToken, float[]> Embed,
    HttpMessageHandler CaptionTransport);

/// <summary>
/// Producer for an *already claimed* FrameEvidence lease. Uses a current, SHA-verified, locally
/// published playable proxy only; never resolves/opens the source original or hydrates
/// online-only media. The adapter owns lease heartbeats and atomic publication.
/// A #1052 story lease picks stills from the video itself (scene cuts + even fill, face times
/// as a hint), drops near-duplicates, captions each kept still and combines the captions in one
/// text-only request into the video's description. Older interval/scene leases caption their
/// fixed stills only.
/// </summary>
public sealed class VideoRegisteredProxyFrameEvidenceProducer(
    PostgresCatalogueDatabase database,
    VideoRegisteredProxyFrameProducerOptions options,
    VideoFrameProducerTestSeams? seams = null) : IVideoFrameEvidenceProducer
{
    private static VideoToolExecutionBudget FrameBudget => new(
        MaximumWallTime: TimeSpan.FromSeconds(60),
        MaximumTemporaryBytes: 8L * 1024 * 1024,
        MaximumTemporaryEntries: 16,
        InspectionInterval: TimeSpan.FromMilliseconds(200),
        WindowsJobLimits: new WindowsVideoJobLimits(
            MaximumJobMemoryMiB: 768, MaximumProcesses: 1,
            MaximumCpuPercent: 15));

    /// <summary>Scene detection decodes the whole playable copy: 30 s plus half the clip, at most 8 min.</summary>
    private static VideoToolExecutionBudget SceneBudget(long durationMs) => FrameBudget with
    {
        MaximumWallTime = TimeSpan.FromMilliseconds(Math.Min(30_000 + durationMs / 2, 8 * 60_000)),
        MaximumTemporaryBytes = 1L * 1024 * 1024,
    };

    /// <summary>The lease identities this producer runs: a story lease of up to 24 stills, or an
    /// older interval/scene lease of up to 4.</summary>
    public static bool PermitsPolicy(VideoProcessingJobLease lease) =>
        VideoFrameStorySelector.IsPolicy(lease.PolicyVersion, lease.RequestedFrames) ||
        (lease.RequestedFrames is >= 1 and <= 4 &&
         VideoFrameSceneSamplingIdentity.Permits(lease.PolicyVersion, lease.RequestedFrames));

    public async Task<VideoFrameEvidenceProduction> ProduceAsync(
        VideoProcessingJobLease lease, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        if (!OperatingSystem.IsWindows())
            throw new InvalidOperationException(
                "Frame processing requires Windows Job Object containment.");
        if (options.SelectedProxyJobId == Guid.Empty ||
            lease.DerivativeKind != "FrameEvidence" ||
            !PermitsPolicy(lease) ||
            lease.PresetVersion != VideoFrameExtractionProfile.Version ||
            !VideoDerivativeArtifactPath.IsHash(lease.ToolSha256) ||
            lease.ToolSha256 != options.FfmpegSha256)
            throw new InvalidOperationException(
                "Frame processing lease is not an exact approved producer identity.");
        bool story = VideoFrameStorySelector.IsPolicy(lease.PolicyVersion, lease.RequestedFrames);

        string root = VideoFrameEvidenceScratchGuard.Validate(options.ScratchRoot);
        string cache = await VideoDerivativeCacheGuard.ValidateAsync(
            database, options.CacheRoot, token);
        if (VideoDerivativeCacheGuard.Overlaps(root, cache))
            throw new InvalidOperationException(
                "Frame scratch cannot overlap the private derivative cache.");
        VideoScratchCapacityGuard.EnsureCapacity(root,
            PostgresVideoFrameProxyPilotSource.MaximumPilotProxyBytes +
            FrameBudget.MaximumTemporaryBytes);

        // Unique app-created folder. The direct scratch root must have been
        // empty and marker-owned; no user file can be removed by this method.
        string workspace = Path.Combine(root,
            "wi0190-evidence-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        FileStream? workspaceLock = null;
        try
        {
            workspaceLock = VideoFrameScratchRecovery.CreateActiveWorkspace(workspace);
            var safety = new PostgresVideoLeaseSafetyProbe(database);
            async Task RequirePermit(CancellationToken ct)
            {
                VideoExecutionPermit permit = await safety.CheckAsync(lease, ct);
                if (!permit.Allowed)
                    throw new OperationCanceledException(
                        "The current frame processing permit was revoked.", ct);
            }

            await RequirePermit(token);
            var proxy = new PostgresVideoFrameProxyPilotSource(database);
            // The operator selected this exact published proxy UUID. Do
            // not silently substitute another preset of the same revision.
            Guid proxyJobId = options.SelectedProxyJobId;
            async Task RequireCurrent(CancellationToken ct)
            {
                await RequirePermit(ct);
                if (!await proxy.StillCurrentAsync(proxyJobId, lease.RevisionId.Value, ct))
                    throw new InvalidOperationException(
                        "The registered proxy is no longer current.");
            }

            string staged = Path.Combine(workspace, "registered-proxy.mp4");
            VideoFrameProxySnapshot? snapshot = await proxy.CopyCurrentProxyAsync(
                proxyJobId, options.CacheRoot, staged, token);
            if (snapshot is null || snapshot.RevisionId != lease.RevisionId.Value ||
                snapshot.ProxyBytes > lease.TemporaryBytes - FrameBudget.MaximumTemporaryBytes)
                throw new InvalidOperationException(
                    "Proxy snapshot violates revision or leased scratch budget.");

            var supervisor = new VideoToolProcessSupervisor();
            VideoFrameSamplingPlan plan;
            if (story)
            {
                long durationMs = (long)decimal.Round(snapshot.DurationSeconds * 1000m, 0,
                    MidpointRounding.AwayFromZero);
                await RequireCurrent(token);
                IReadOnlyList<long> cuts = await DetectScenesAsync(
                    supervisor, workspace, staged, durationMs, token);
                IReadOnlyList<long> faces = await proxy.ReadFaceTimestampsAsync(
                    lease.RevisionId.Value, token);
                plan = VideoFrameStorySelector.Select(durationMs, cuts, faces, lease.RequestedFrames);
            }
            else
            {
                plan = VideoFrameSceneSamplingIdentity.BuildPlan(
                    snapshot.DurationSeconds, lease.RequestedFrames, lease.PolicyVersion);
                if (plan.Samples.Count != lease.RequestedFrames)
                    throw new InvalidDataException(
                        "The media duration cannot satisfy the leased frame count.");
            }

            await RequirePermit(token);
            string clipSha = options.ExpectedClipSha256;
            if (seams is null)
            {
                await using FileStream model = new(options.ClipModelPath,
                    FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                clipSha = Convert.ToHexString(
                    await SHA256.HashDataAsync(model, token)).ToLowerInvariant();
                if (clipSha != options.ExpectedClipSha256)
                    throw new InvalidOperationException(
                        "Local CLIP model digest does not match operator authorization.");
            }
            using ClipEmbeddingEncoder? encoder = seams is null
                ? new(options.ClipModelPath, options.ClipVocabularyPath, options.ClipMergesPath)
                : null;
            Func<ImageFrame, CancellationToken, float[]> embed = seams?.Embed
                ?? ((image, ct) => encoder!.EncodeImage(image, ct).Vector.ToArray());
            using HttpClient http = seams is null
                ? new() { Timeout = TimeSpan.FromSeconds(200) }
                : new(seams.CaptionTransport, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(200) };
            var captions = new OllamaVisionCaptionClient(http,
                options.CaptionService!,
                options.OllamaModel);
            LocalVisionModelDescriptor descriptor =
                await captions.GetInstalledModelAsync(token);

            if (descriptor.Digest != options.ExpectedOllamaSha256)
                throw new InvalidOperationException(
                    "Ollama model digest does not match operator authorization.");

            VideoFrameEvidenceProvenance provenance = new(
                lease.RevisionId, plan.PolicyVersion,
                VideoFrameExtractionProfile.Version,
                ClipEmbeddingEncoder.ModelId, clipSha,
                ClipZeroShotTagger.ImagePreprocessingVersion)
            {
                CaptionModelId = descriptor.Name,
                CaptionModelSha256 = descriptor.Digest,
                CaptionPromptVersion = OllamaVisionCaptionClient.VideoFramePromptVersion,
                CombinePromptVersion = story ? OllamaVisionCaptionClient.VideoCombinePromptVersion : null,
            };

            // Cut each still and embed it locally. Frames stay in memory only for this attempt.
            List<(VideoFrameSample Frame, byte[] Jpeg, float[] Embedding)> stills = [];
            foreach (VideoFrameSample frame in plan.Samples)
            {
                token.ThrowIfCancellationRequested();
                await RequireCurrent(token);
                ImageFrame? image = null;
                byte[]? jpeg = null;
                VideoToolExecutionResult decoded = await supervisor.RunAsync(
                    options.FfmpegPath, options.FfmpegSha256, workspace,
                    ffWorkspace => VideoFrameExtractionProfile.BuildArguments(
                        staged, ffWorkspace, frame, plan.DurationMilliseconds),
                    FrameBudget, cancellationToken: token,
                    afterSuccessfulExit: async (ffWorkspace, frameToken) =>
                    {
                        string output = Path.Combine(ffWorkspace,
                            VideoFrameExtractionProfile.OutputName);
                        image = await VideoFrameExtractionProfile
                            .ReadValidatedFrameAsync(output, frameToken);
                        jpeg = await File.ReadAllBytesAsync(output, frameToken);
                    });
                if (decoded.ExitCode != 0 || image is null || jpeg is null ||
                    jpeg.Length > VideoFrameExtractionProfile.MaximumJpegBytes)
                    throw new InvalidDataException(
                        "Bounded frame extraction failed validation.");
                float[] vector = await VideoFrameModelInferenceBudget.RunAsync(
                    ct => Task.FromResult(embed(image, ct)), token);
                stills.Add((frame, jpeg, vector));
            }

            // A story drops near-duplicate stills before anything is sent.
            int[] keep = story
                ? VideoFrameStorySelector.KeepDistinct(stills.Select(s => (IReadOnlyList<float>)s.Embedding).ToArray())
                : Enumerable.Range(0, stills.Count).ToArray();

            // Frames go only to the configured Azure caption service
            // (ADR-0015). No third-party or fallback endpoint exists.
            List<VideoFrameEvidenceItem> items = [];
            foreach (int index in keep)
            {
                (VideoFrameSample frame, byte[] jpeg, float[] vector) = stills[index];
                await RequireCurrent(token);
                LocalVisionCaptionResult caption = await VideoFrameModelInferenceBudget.RunAsync(
                    ct => captions.CaptionAsync(jpeg, ct, sampledVideoFrame: true), token);
                items.Add(new VideoFrameEvidenceItem(
                    frame.TimestampMilliseconds, frame.SceneIndex, caption.Content, vector));
            }

            string? description = null;
            if (story)
            {
                // Text only: the captions in time order with their times. No image is sent.
                await RequireCurrent(token);
                description = (await VideoFrameModelInferenceBudget.RunAsync(
                    ct => captions.CombineVideoCaptionsAsync(
                        items.Select(i => (i.TimestampMilliseconds, i.Caption!)).ToArray(), ct),
                    token)).Content;
                plan = plan with
                {
                    Samples = keep.Select(i => stills[i].Frame).ToArray(),
                    ReservedDecodeMilliseconds = keep.Length * 1_000L,
                };
            }

            await RequireCurrent(token);
            // A model replacement during a long run must not be mislabeled
            // with the initially observed Ollama digest.
            LocalVisionModelDescriptor finishedModel =
                await captions.GetInstalledModelAsync(token);
            if (finishedModel.Name != descriptor.Name ||
                finishedModel.Digest != descriptor.Digest)
                throw new InvalidOperationException(
                    "Caption model changed during frame evidence production.");
            // Do not publish to PostgreSQL here: the lease-monitored adapter
            // and v38 transactional repository are the ONLY commit boundary.
            return new(plan, new VideoFrameEvidenceBatch(provenance, items, description));
        }
        finally
        {
            // Release the exclusive workspace lease before normal cleanup.
            // An abnormal process termination releases the OS handle, while
            // leaving the ownership marker for an explicit age-gated recovery.
            workspaceLock?.Dispose();
            // Only this freshly created, random-named child may be removed.
            if (Directory.Exists(workspace))
            {
                VideoDerivativeCacheGuard.AssertNoLinks(workspace);
                Directory.Delete(workspace, recursive: true);
            }
        }
    }

    /// <summary>Scene cuts (ms) of the staged playable copy, from FFmpeg's scene score.</summary>
    private async Task<IReadOnlyList<long>> DetectScenesAsync(VideoToolProcessSupervisor supervisor,
        string workspace, string staged, long durationMs, CancellationToken token)
    {
        string? output = null;
        VideoToolExecutionResult result = await supervisor.RunAsync(
            options.FfmpegPath, options.FfmpegSha256, workspace,
            _ => VideoFrameExtractionProfile.BuildSceneArguments(staged),
            SceneBudget(durationMs), cancellationToken: token,
            afterSuccessfulExit: async (ffWorkspace, ct) =>
            {
                FileInfo file = new(Path.Combine(ffWorkspace, VideoFrameExtractionProfile.SceneOutputName));
                if (!file.Exists)
                {
                    output = "";
                    return;
                }
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > 1024 * 1024)
                    throw new InvalidDataException("Scene detection output is linked or oversized.");
                output = await File.ReadAllTextAsync(file.FullName, ct);
            });
        if (result.ExitCode != 0 || output is null)
            throw new InvalidDataException("Scene detection failed.");
        return VideoFrameStorySelector.ParseSceneCuts(output, durationMs);
    }
}
