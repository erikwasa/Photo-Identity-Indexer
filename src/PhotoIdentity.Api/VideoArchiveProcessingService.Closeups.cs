using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Source.OneDriveSync;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Api;

/// <summary>
/// Saves closeups for videos whose faces were found before closeups were stored (#1076). Uses
/// the stored frame times and boxes: nothing is detected again, so face ids, decisions, tags
/// and suggestions stay as they are.
/// </summary>
public sealed partial class VideoArchiveProcessingService
{
    internal const string CloseupScratchName = "photoidentity-frame-evidence-archive-closeups";
    private readonly FillInSkips _closeups = new();

    /// <returns>Found is false when no video lacks closeups. The code is null when the original
    /// could not be made local.</returns>
    private async Task<(bool Found, string? Code)> TryAddNextCloseupsAsync(
        ArchiveCoverageState coverage, string ffmpeg, string ffmpegHash, CancellationToken token) =>
        await TryFillInNextAsync(coverage, await ReadCloseupCandidatesAsync(token), _closeups,
            "video-closeups-failed",
            (video, _) => AddCloseupsAsync(video, ffmpeg, ffmpegHash, token), token);

    private async Task<string> AddCloseupsAsync(
        VideoArchiveCandidate video, string ffmpeg, string ffmpegHash, CancellationToken token)
    {
        AssetRevisionId revision = AssetRevisionId.From(video.RevisionId);
        var photos = new PostgresVideoPhotoPriorityProbe(database);
        var repository = new PostgresVideoFaceReviewRepository(database, TimeProvider.System,
            new VideoFaceCloseupStore(database, VideoProcessingPaths.CacheRoot(configuration)));
        try
        {
            VideoFacesWithoutCloseup missing =
                await repository.ReadFacesWithoutCloseupAsync(revision, token)
                ?? throw new InvalidOperationException("The video is no longer current or included.");
            string scratch = PrepareOwnedScratch(CloseupScratchName);
            var source = new OneDriveVideoAssetSource(SourceId.From(video.SourceId), video.Root);
            // A private copy, checked against the catalogued digest; never downloads.
            await using VideoStagedLocalCopy staged = await new OneDriveVideoLocalStager(source).StageAsync(
                new SourceAssetReference(source.SourceId, video.Key), video.Size,
                missing.SourceSha256, scratch,
                async ct => !(await photos.GetAsync(ct)).PhotoWorkActive, token);

            Dictionary<Guid, byte[]> closeups = [];
            foreach (IGrouping<long, VideoFaceToCut> moment in missing.Faces.GroupBy(face => face.TimestampMs))
            {
                if ((await photos.GetAsync(token)).PhotoWorkActive)
                    throw new InvalidOperationException("Photo work goes first.");
                ImageFrame frame = await VideoFaceNativeEvidenceProducer.ExtractFrameAsync(
                    ffmpeg, ffmpegHash, scratch, staged.FilePath, moment.Key,
                    video.DurationMilliseconds, missing.IsHlg, token)
                    ?? throw new InvalidDataException("The frame of a face could not be read.");
                foreach (VideoFaceToCut face in moment)
                {
                    if (frame.Size.Width != face.FrameWidth || frame.Size.Height != face.FrameHeight)
                        throw new InvalidDataException("The frame differs from the one the face was found in.");
                    closeups.Add(face.Id, VideoFaceCloseupRenderer.Render(
                        frame, face.FrameWidth, face.FrameHeight,
                        face.X, face.Y, face.Width, face.Height, token).Bytes);
                }
            }
            await repository.AddCloseupsAsync(revision, missing.SourceSha256, closeups, token);
            return "video-closeups-saved";
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            if ((await photos.GetAsync(token)).PhotoWorkActive) return "photos-first"; // Tried again later.
            // Neither the exception nor the path is logged: both can be private.
            _closeups.Failed.Add(video.RevisionId);
            logger.LogWarning("Saving video face closeups failed; nothing was saved for the video.");
            return "video-closeups-failed";
        }
        finally
        {
            await DeleteUnreferencedCloseupsAsync();
        }
    }

    /// <summary>Also runs after a pause, so it does not use the advance's own token.</summary>
    private async Task DeleteUnreferencedCloseupsAsync()
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
            await new VideoFaceCloseupStore(database, VideoProcessingPaths.CacheRoot(configuration))
                .DeleteUnreferencedAsync(timeout.Token);
        }
        catch (Exception)
        {
            logger.LogWarning("Unused video face closeups could not be removed; the next video step tries again.");
        }
    }

    private async Task<IReadOnlyList<VideoArchiveCandidate>> ReadCloseupCandidatesAsync(
        CancellationToken token)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = $$"""
            SELECT revision.id, source.id, source.root_locator, asset.source_key,
                   revision.size_bytes, metadata.duration_seconds
            FROM asset_revisions revision
            JOIN assets asset ON asset.id=revision.asset_id
            JOIN sources source ON source.id=asset.source_id
            JOIN video_revision_metadata metadata ON metadata.asset_revision_id=revision.id
            WHERE revision.media_kind='video' AND asset.media_kind='video'
              AND asset.deleted_at_utc IS NULL AND source.kind='local-folder'
              AND metadata.inspection_status='supported'
              AND {{VideoColourSignal.AdmittedSql("metadata")}}
              AND metadata.duration_seconds BETWEEN 0.2 AND 3600
              AND revision.size_bytes BETWEEN 1 AND @max
              AND EXISTS (
                  SELECT 1 FROM video_face_evidence_batches batch
                  JOIN video_face_observations face ON face.batch_id=batch.id
                  WHERE batch.asset_revision_id=revision.id
                    AND batch.source_sha256=revision.content_sha256
                    AND face.closeup_sha256 IS NULL)
              AND revision.id=(
                  SELECT latest.id FROM asset_revisions latest
                  WHERE latest.asset_id=asset.id AND latest.media_kind='video'
                  ORDER BY latest.observed_at_utc DESC, latest.id DESC LIMIT 1)
              AND NOT EXISTS (
                  SELECT 1 FROM source_copy_exclusions excluded
                  WHERE excluded.source_id=asset.source_id
                    AND excluded.source_key=asset.source_key)
              {{NotReleasingPredicate}}
            ORDER BY metadata.duration_seconds, revision.id;
            """;
        query.Parameters.AddWithValue("max", MaxSourceBytes);
        List<VideoArchiveCandidate> candidates = [];
        await using NpgsqlDataReader reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            candidates.Add(new VideoArchiveCandidate(reader.GetGuid(0), reader.GetGuid(1),
                reader.GetString(2), reader.GetString(3), reader.GetInt64(4),
                DurationMilliseconds: VideoFaceEvidenceLeaseIdentity
                    .DurationMilliseconds(reader.GetDecimal(5))));
        return candidates;
    }
}
