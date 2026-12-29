using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using PhotoIdentity.Worker;

namespace PhotoIdentity.Api;

/// <summary>
/// Face suggestions for one video per Archive cycle (#971), run when the
/// playable-proxy lane has nothing to do, or right after a downloaded video got
/// its playable version. Local originals come first; online-only ones are used only
/// with "Include online-only videos" on (#1067). Faces are suggestions for review;
/// nothing is assigned.
/// </summary>
public sealed partial class VideoArchiveProcessingService
{
    private const long FaceScratchOverheadBytes = 64L * 1024 * 1024;
    internal const string FaceScratchName = "photoidentity-frame-evidence-archive-faces";

    public static VideoProcessingBudget FaceJobBudget => new(
        Enabled: true, Paused: false, MaximumConcurrentJobs: 1,
        MaximumSourceBytes: MaxSourceBytes,
        MaximumTemporaryBytes: MaxSourceBytes + FaceScratchOverheadBytes,
        MaximumExtractedFrames: VideoFaceEvidenceLeaseIdentity.MaximumFrames,
        MaximumJobSeconds: 30 * 60);

    private string? _facesBlocked;

    /// <returns>Found is false when no video needs faces. The code is a fixed result code;
    /// a <see cref="VideoFaceReadiness"/> blocked code means a video waits but the models or
    /// the analysis configuration are missing, and null that its original could not be
    /// made local.</returns>
    private async Task<(bool Found, string? Code)> TryProcessNextFacesAsync(
        ArchiveCoverageState coverage, string ffmpeg, string ffmpegHash,
        CancellationToken token)
    {
        VideoArchiveCandidate? video = await VideoArchiveCandidateSelector.SelectAsync(
            coverage, await ReadFaceCandidatesAsync(database, ffmpegHash, token),
            preferences.Current.IncludeOnlineOnly, ReadAvailabilityAsync, token);
        if (video is null) return (false, null);

        // Before any download: a video is not fetched for faces that cannot run.
        FaceModels models = await ResolveFaceModelsAsync(token);
        if (models.Blocked is not null) return (true, models.Blocked);
        string? code = null;
        await WithLocalOriginalAsync(video, async (_, _) =>
        {
            code = await RunFacesAsync(video, models, ffmpeg, ffmpegHash, token);
            return true;
        }, token);
        return (true, code);
    }

    /// <summary>Faces for one video whose original is local now.</summary>
    /// <returns>A result code, or null when it needs none or the models are missing.</returns>
    private async Task<string?> TryProcessFacesOfAsync(
        Guid revisionId, string ffmpeg, string ffmpegHash, CancellationToken token)
    {
        VideoArchiveCandidate? video =
            (await ReadFaceCandidatesAsync(database, ffmpegHash, token))
            .FirstOrDefault(candidate => candidate.RevisionId == revisionId);
        if (video is null) return null;
        FaceModels models = await ResolveFaceModelsAsync(token);
        return models.Blocked is null
            ? await RunFacesAsync(video, models, ffmpeg, ffmpegHash, token) : null;
    }

    private sealed record FaceModels(string? Blocked, string Manifests, string Directory);

    private async Task<FaceModels> ResolveFaceModelsAsync(CancellationToken token)
    {
        bool configured = operatorConfiguration.TryResolveAnalysisConfiguration(
            out ArchiveAnalysisConfiguration? models, out _) && models is not null;
        string manifests = configured
            ? Path.Combine(models!.RepositoryRoot, "models", "manifests") : "";
        bool installed = configured && await VideoFaceReadiness.ModelsInstalledAsync(
            manifests, models!.ModelDirectory, token);
        string? blocked = VideoFaceReadiness.BlockedCode(
            faceWorkWaiting: true, configured, installed);
        string? previous = Interlocked.Exchange(ref _facesBlocked, blocked);
        if (VideoFaceReadiness.ShouldWarn(previous, blocked))
            logger.LogWarning(
                "Video faces cannot run: {Code}. See Settings > Video processing.", blocked);
        return new(blocked, manifests, models?.ModelDirectory ?? "");
    }

    private async Task<string> RunFacesAsync(
        VideoArchiveCandidate video, FaceModels models, string ffmpeg, string ffmpegHash,
        CancellationToken token)
    {
        int frames = VideoFaceEvidenceLeaseIdentity.FrameTimestamps(
            video.DurationMilliseconds).Count;
        var identity = new VideoDerivativeJobIdentity(
            AssetRevisionId.From(video.RevisionId), VideoDerivativeKind.FaceEvidence,
            VideoFaceEvidenceLeaseIdentity.PolicyVersion,
            VideoFaceEvidenceLeaseIdentity.PresetVersion, ffmpegHash);
        var admission = new VideoProcessingCandidate(
            IsCurrentRevision: true, IsExcluded: false,
            IsLocallyAvailable: true, HasSupportedInspection: true,
            SourceBytes: video.Size,
            ExpectedTemporaryBytes: video.Size + FaceScratchOverheadBytes,
            RequestedFrames: frames);
        Guid job = await new PostgresVideoProcessingJobRepository(database)
            .EnqueueAsync(identity, FaceJobBudget, admission, token);

        var closeups = new VideoFaceCloseupStore(database, VideoProcessingPaths.CacheRoot(configuration));
        string scratch = PrepareFaceScratch();
        var producer = new VideoFaceNativeEvidenceProducer(database,
            new VideoFaceNativeProducerOptions(
                scratch, ffmpeg, ffmpegHash, models.Manifests, models.Directory));
        VideoWorkerCycleResult result;
        try
        {
            result = await new VideoWorkerAttemptCoordinator(database)
                .RunOneAsync(FaceJobBudget,
                    new VideoFaceEvidenceWorkerAdapter(database, producer, closeups),
                    selectedJobId: job, requireArchiveCoverage: true, token: token);
        }
        finally
        {
            await DeleteUnreferencedCloseupsAsync();
        }
        if (result.Failure is not null)
            Volatile.Write(ref _lastAttemptFailure,
                VideoAttemptFailureDiagnostics.Sanitize(result.Failure));
        return result.Published ? "video-faces-published" : "video-faces-" + result.ReasonCode;
    }

    internal static string PrepareFaceScratch() => PrepareOwnedScratch(FaceScratchName);

    /// <summary>
    /// A frame scratch is our own marked folder directly below OS temp.
    /// Leftovers from an interrupted run are removed before each attempt.
    /// </summary>
    internal static string PrepareOwnedScratch(string name)
    {
        string root = Path.Combine(Path.GetTempPath(), name);
        string marker = Path.Combine(root, VideoFrameEvidenceScratchGuard.MarkerName);
        if (!Directory.Exists(root))
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(marker, VideoFrameEvidenceScratchGuard.MarkerContents);
        }
        root = VideoFrameEvidenceScratchGuard.ValidateOwnedRoot(root);
        foreach (string entry in Directory.EnumerateFileSystemEntries(root))
        {
            if (entry == marker) continue;
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else File.Delete(entry);
        }
        return VideoFrameEvidenceScratchGuard.Validate(root);
    }

    /// <summary>
    /// Current supported SDR or HLG videos without a face batch and without a
    /// finished or exhausted job for the current face preset. Metadata only.
    /// </summary>
    internal static async Task<IReadOnlyList<VideoArchiveCandidate>> ReadFaceCandidatesAsync(
        PostgresCatalogueDatabase database, string toolSha256, CancellationToken token)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = $$"""
            SELECT revision.id, source.id, source.root_locator,
                   asset.source_key, revision.size_bytes, metadata.duration_seconds
            FROM asset_revisions revision
            JOIN assets asset ON asset.id=revision.asset_id
            JOIN sources source ON source.id=asset.source_id
            JOIN video_revision_metadata metadata ON metadata.asset_revision_id=revision.id
            WHERE revision.media_kind='video' AND asset.media_kind='video'
              AND asset.deleted_at_utc IS NULL AND source.kind='local-folder'
              AND metadata.inspection_status='supported'
              AND {{VideoColourSignal.AdmittedSql("metadata")}}
              AND metadata.coded_width BETWEEN 1 AND 3840
              AND metadata.coded_height BETWEEN 1 AND 3840
              AND metadata.duration_seconds BETWEEN 0.2 AND 3600
              AND revision.size_bytes BETWEEN 1 AND @max
              AND revision.id=(
                  SELECT latest.id FROM asset_revisions latest
                  WHERE latest.asset_id=asset.id AND latest.media_kind='video'
                  ORDER BY latest.observed_at_utc DESC, latest.id DESC LIMIT 1)
              AND NOT EXISTS (
                  SELECT 1 FROM source_copy_exclusions excluded
                  WHERE excluded.source_id=asset.source_id
                    AND excluded.source_key=asset.source_key)
              AND NOT EXISTS (
                  SELECT 1 FROM video_face_evidence_batches batch
                  WHERE batch.asset_revision_id=revision.id)
              AND NOT EXISTS (
                  SELECT 1 FROM video_processing_jobs job
                  WHERE job.asset_revision_id=revision.id
                    AND job.derivative_kind='FaceEvidence'
                    AND job.preset_version=@preset AND job.tool_sha256=@tool
                    AND NOT (job.status='queued' AND job.attempt_count<3
                             AND job.cancellation_requested_at_utc IS NULL
                             AND job.available_at_utc<=now()))
              {{NotReleasingPredicate}}
            ORDER BY metadata.duration_seconds, revision.id;
            """;
        query.Parameters.AddWithValue("max", MaxSourceBytes);
        query.Parameters.AddWithValue("preset", VideoFaceEvidenceLeaseIdentity.PresetVersion);
        query.Parameters.AddWithValue("tool", toolSha256);
        List<VideoArchiveCandidate> candidates = [];
        await using (NpgsqlDataReader reader = await query.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
                candidates.Add(new VideoArchiveCandidate(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                    reader.GetString(3), reader.GetInt64(4),
                    DurationMilliseconds: VideoFaceEvidenceLeaseIdentity
                        .DurationMilliseconds(reader.GetDecimal(5))));
        }
        return candidates;
    }

}
