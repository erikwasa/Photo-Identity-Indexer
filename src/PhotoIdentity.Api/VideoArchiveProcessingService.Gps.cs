using System.Security.Cryptography;
using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Source.OneDriveSync;
using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Api;

/// <summary>
/// Reads GPS once more from videos inspected before it was read correctly (#1078). Fills in
/// only missing GPS. Coordinates are never logged.
/// </summary>
public sealed partial class VideoArchiveProcessingService
{
    /// <summary>Videos that a fill-in step passes over. Used only by the one active advance.</summary>
    private sealed class FillInSkips
    {
        /// <summary>Not tried again until the app restarts, so one bad file cannot hold up the others.</summary>
        public HashSet<Guid> Failed { get; } = [];
        /// <summary>Could not be made local (pinned, still releasing, download refused): the
        /// others go first, and these are tried again on a later advance.</summary>
        public HashSet<Guid> Deferred { get; } = [];
    }

    private readonly FillInSkips _gps = new();

    /// <returns>Found is false when no video needs a GPS check. The code is null when the
    /// original could not be made local.</returns>
    private async Task<(bool Found, string? Code)> TryReadNextGpsAsync(
        ArchiveCoverageState coverage, CancellationToken token) =>
        await TryFillInNextAsync(coverage, await ReadGpsCandidatesAsync(token), _gps,
            "video-gps-failed", (video, local) => ReadGpsAsync(video, local, token), token);

    /// <summary>One fill-in step for one earlier processed video, local originals first.</summary>
    private async Task<(bool Found, string? Code)> TryFillInNextAsync(
        ArchiveCoverageState coverage, IReadOnlyList<VideoArchiveCandidate> candidates,
        FillInSkips skips, string failedCode,
        Func<VideoArchiveCandidate, string, Task<string>> run, CancellationToken token)
    {
        VideoArchiveCandidate? video = await VideoArchiveCandidateSelector.SelectAsync(
            coverage, candidates.Where(candidate => !skips.Failed.Contains(candidate.RevisionId) &&
                !skips.Deferred.Contains(candidate.RevisionId)),
            preferences.Current.IncludeOnlineOnly, ReadAvailabilityAsync, token);
        if (video is null)
        {
            skips.Deferred.Clear();
            return (false, null);
        }

        string? code = null;
        try
        {
            await WithLocalOriginalAsync(video, async (local, _) =>
            {
                code = await run(video, local);
                return true;
            }, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            skips.Failed.Add(video.RevisionId); // The download timed out.
            throw;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            skips.Deferred.Add(video.RevisionId);
            logger.LogWarning("{Code}: could not get the original; other videos go first.", failedCode);
            return (true, failedCode);
        }
        return (true, code);
    }

    /// <summary>GPS for a video that another step downloaded, if it still needs the check.</summary>
    private async Task TryReadGpsOfAsync(Guid revisionId, string local, CancellationToken token)
    {
        if (!_gps.Failed.Contains(revisionId) &&
            (await ReadGpsCandidatesAsync(token)).FirstOrDefault(
                candidate => candidate.RevisionId == revisionId) is { } video)
            await ReadGpsAsync(video, local, token);
    }

    private async Task<string> ReadGpsAsync(
        VideoArchiveCandidate video, string local, CancellationToken token)
    {
        try
        {
            FileInfo file = new(local);
            DateTime written = file.LastWriteTimeUtc;
            if (file.Length != video.Size)
                throw new InvalidDataException("Video size differs from its revision.");
            // After another step's long work: never let FFprobe make OneDrive download the file.
            if (await ReadAvailabilityAsync(video, token) != AssetAvailability.Local)
                throw new InvalidDataException("Video is no longer local.");
            VideoPilotMetadata media = await new VideoPilotMediaTools(
                Required("FfprobePath"), TimeSpan.FromSeconds(20)).ProbeAsync(local, token);
            string hash;
            await using (Stream original = OneDriveVideoNoRecallReader.OpenRead(local))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(original, token)).ToLowerInvariant();
            file.Refresh();
            if (!file.Exists || file.Length != video.Size || file.LastWriteTimeUtc != written)
                throw new InvalidDataException("Video changed while it was read.");
            // Refuses a stale or excluded revision, or other content than was catalogued.
            await new PostgresVideoTechnicalMetadataRefreshRepository(database).FillMissingAsync(
                AssetRevisionId.From(video.RevisionId), video.Root, hash,
                new VideoTechnicalMetadataRefreshFacts(null, null, null, null, null, null,
                    Required("FfprobeSha256"), VideoSourceInspection.InspectionProfile,
                    DateTimeOffset.UtcNow)
                {
                    GpsLatitude = media.GpsLatitude,
                    GpsLongitude = media.GpsLongitude,
                    GpsChecked = true,
                }, token);
            return media.GpsLatitude is null ? "video-gps-none" : "video-gps-found";
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            // Neither the exception nor the path is logged: both can be private.
            _gps.Failed.Add(video.RevisionId);
            logger.LogWarning("Video GPS check failed; nothing was saved for the video.");
            return "video-gps-failed";
        }
    }

    private async Task<IReadOnlyList<VideoArchiveCandidate>> ReadGpsCandidatesAsync(
        CancellationToken token)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = $$"""
            SELECT revision.id, source.id, source.root_locator, asset.source_key, revision.size_bytes
            FROM asset_revisions revision
            JOIN assets asset ON asset.id=revision.asset_id
            JOIN sources source ON source.id=asset.source_id
            JOIN video_revision_metadata metadata ON metadata.asset_revision_id=revision.id
            WHERE revision.media_kind='video' AND asset.media_kind='video'
              AND asset.deleted_at_utc IS NULL AND source.kind='local-folder'
              AND metadata.gps_latitude IS NULL AND metadata.gps_checked_at_utc IS NULL
              AND metadata.unsupported_reason_code IS DISTINCT FROM 'probe_failed'
              AND revision.size_bytes BETWEEN 1 AND @max
              AND revision.id=(
                  SELECT latest.id FROM asset_revisions latest
                  WHERE latest.asset_id=asset.id AND latest.media_kind='video'
                  ORDER BY latest.observed_at_utc DESC, latest.id DESC LIMIT 1)
              AND NOT EXISTS (
                  SELECT 1 FROM source_copy_exclusions excluded
                  WHERE excluded.source_id=asset.source_id
                    AND excluded.source_key=asset.source_key)
              {{NotReleasingPredicate}}
            ORDER BY revision.size_bytes, revision.id;
            """;
        query.Parameters.AddWithValue("max", MaxSourceBytes);
        List<VideoArchiveCandidate> candidates = [];
        await using NpgsqlDataReader reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            candidates.Add(new VideoArchiveCandidate(reader.GetGuid(0), reader.GetGuid(1),
                reader.GetString(2), reader.GetString(3), reader.GetInt64(4)));
        return candidates;
    }
}
