using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Video;

namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// Read-only view of what processing each current video has had, from rows the
/// catalogue already keeps. Never reads media, paths, coordinates or caption text.
/// </summary>
public sealed class PostgresVideoProcessingStatusRepository(PostgresCatalogueDatabase database)
{
    public async Task<IReadOnlyDictionary<Guid, VideoProcessingFacts>> ReadAsync(
        IReadOnlyCollection<AssetRevisionId> revisionIds, CancellationToken token = default)
    {
        if (revisionIds.Count == 0) return new Dictionary<Guid, VideoProcessingFacts>();
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $$"""
            SELECT revision.id, asset.created_at_utc,
                   m.inspection_status, m.unsupported_reason_code, m.inspected_at_utc,
                   m.color_transfer, availability.availability,
                   (SELECT max(proxy.created_at_utc)
                    FROM video_published_derivatives proxy
                    JOIN video_processing_jobs job ON job.id = proxy.job_id
                    WHERE proxy.asset_revision_id = revision.id
                      AND job.asset_revision_id = revision.id
                      AND job.status = 'succeeded'
                      AND job.derivative_kind = 'PlayableProxy'
                      AND job.policy_version = 'wi0188-v1'
                      AND job.preset_version IN {{VideoColourSignal.PlayableProxyPresetsSql}}
                      AND m.inspection_status = 'supported'
                      AND {{VideoColourSignal.AdmittedSql("m")}}),
                   (SELECT max(poster.generated_at_utc)
                    FROM video_still_posters poster
                    WHERE poster.asset_revision_id = revision.id
                      AND poster.poster_profile_id IN ('wi0151-sdr-still-v1', 'wi0211-proxy-still-v1')
                      AND m.inspection_status = 'supported'
                      AND {{VideoColourSignal.AdmittedSql("m")}}),
                   faces.created_at_utc, faces.observation_count,
                   (SELECT max(frames.published_at_utc)
                    FROM video_frame_evidence_batches frames
                    WHERE frames.asset_revision_id = revision.id
                      AND frames.description IS NOT NULL),
                   (m.gps_latitude IS NOT NULL),
                   CASE WHEN place.action_kind = 'set' THEN place.created_at_utc END,
                   CASE WHEN place.action_kind = 'set' THEN place.source_kind END,
                   (SELECT job.failure_code FROM video_processing_jobs job
                    WHERE job.asset_revision_id = revision.id AND job.derivative_kind = 'PlayableProxy'
                    ORDER BY job.requested_at_utc DESC, job.id DESC LIMIT 1),
                   (SELECT job.failure_code FROM video_processing_jobs job
                    WHERE job.asset_revision_id = revision.id AND job.derivative_kind = 'FaceEvidence'
                    ORDER BY job.requested_at_utc DESC, job.id DESC LIMIT 1),
                   (SELECT job.failure_code FROM video_processing_jobs job
                    WHERE job.asset_revision_id = revision.id AND job.derivative_kind = 'FrameEvidence'
                    ORDER BY job.requested_at_utc DESC, job.id DESC LIMIT 1),
                   m.pixel_format,
                   (SELECT failure.failure_code FROM video_enrichment_failures failure
                    WHERE failure.asset_revision_id = revision.id AND failure.step = 'poster'),
                   (SELECT failure.failure_code FROM video_enrichment_failures failure
                    WHERE failure.asset_revision_id = revision.id AND failure.step = 'location'),
                   revision.size_bytes, m.duration_seconds,
                   m.video_codec, m.video_profile, m.coded_width, m.coded_height
            FROM asset_revisions revision
            JOIN assets asset ON asset.id = revision.asset_id
            LEFT JOIN video_revision_metadata m ON m.asset_revision_id = revision.id
            LEFT JOIN archive_asset_availability availability ON availability.asset_id = asset.id
            LEFT JOIN video_face_evidence_batches faces ON faces.asset_revision_id = revision.id
            LEFT JOIN LATERAL (
                SELECT action_kind, source_kind, created_at_utc
                FROM video_place_actions
                WHERE asset_revision_id = revision.id
                ORDER BY id DESC LIMIT 1
            ) place ON TRUE
            WHERE revision.id = ANY(@ids)
              AND revision.media_kind = 'video'
              AND asset.media_kind = 'video'
              AND asset.deleted_at_utc IS NULL
              AND revision.id = (
                  SELECT latest.id FROM asset_revisions latest
                  WHERE latest.asset_id = asset.id AND latest.media_kind = 'video'
                  ORDER BY latest.observed_at_utc DESC, latest.id DESC
                  LIMIT 1)
              AND NOT EXISTS (
                  SELECT 1 FROM source_copy_exclusions exclusion
                  WHERE exclusion.source_id = asset.source_id
                    AND exclusion.source_key = asset.source_key);
            """;
        command.Parameters.AddWithValue("ids", revisionIds.Select(id => id.Value).ToArray());
        Dictionary<Guid, VideoProcessingFacts> facts = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            Guid id = reader.GetGuid(0);
            facts[id] = new VideoProcessingFacts(
                id,
                reader.GetFieldValue<DateTimeOffset>(1),
                Text(reader, 2), Text(reader, 3), Date(reader, 4),
                Text(reader, 5), Text(reader, 6),
                Date(reader, 7), Text(reader, 15),
                Date(reader, 8),
                Date(reader, 9), reader.IsDBNull(10) ? null : reader.GetInt32(10), Text(reader, 16),
                Date(reader, 11), Text(reader, 17),
                reader.GetBoolean(12),
                Date(reader, 13), Text(reader, 14), Text(reader, 18))
            {
                PosterFailureCode = Text(reader, 19),
                LocationFailureCode = Text(reader, 20),
                SizeBytes = reader.GetInt64(21),
                DurationSeconds = reader.IsDBNull(22) ? null : reader.GetDecimal(22),
                SupportedFormat = VideoInputLimits.IsSupportedFormat(
                    Text(reader, 23), Text(reader, 24),
                    reader.IsDBNull(25) ? null : reader.GetInt32(25),
                    reader.IsDBNull(26) ? null : reader.GetInt32(26)),
            };
        }
        return facts;
    }

    public async Task<IReadOnlyList<VideoProcessingStep>?> GetStepsAsync(
        AssetRevisionId revisionId, CancellationToken token = default)
    {
        IReadOnlyDictionary<Guid, VideoProcessingFacts> facts = await ReadAsync([revisionId], token);
        return facts.TryGetValue(revisionId.Value, out VideoProcessingFacts? found)
            ? VideoProcessingSteps.Build(found) : null;
    }

    private static string? Text(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static DateTimeOffset? Date(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetFieldValue<DateTimeOffset>(ordinal);
}
