using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Video;

namespace PhotoIdentity.Persistence.Postgres;

public sealed record VideoEnrichmentCandidate(
    AssetRevisionId RevisionId, string RelativePath, bool PosterDue, bool LocationDue);

public sealed record VideoEnrichmentCounts(long Due, long Failed);

public sealed record VideoEnrichmentFailure(
    Guid RevisionId, string RelativePath, string Step, string FailureCode,
    int AttemptCount, DateTimeOffset FailedAtUtc);

/// <summary>
/// #1033 background enrichment queue, derived from rows the catalogue already keeps.
/// A candidate is a current, non-deleted, non-excluded video whose Analysis is done
/// (#1031) and that has a published playable copy. Source availability is deliberately
/// not a filter: enrichment reads only the playable copy and stored GPS.
/// </summary>
public sealed class PostgresVideoEnrichmentRepository(PostgresCatalogueDatabase database)
{
    public const string PosterStep = "poster", LocationStep = "location";
    public const int MaximumAttempts = 3;
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    // A step is due when it is not done and has no failure that is permanent or recent.
    private static string StepDueSql(string step, string doneSql) => $"""
        (NOT ({doneSql}) AND NOT EXISTS (
            SELECT 1 FROM video_enrichment_failures failure
            WHERE failure.asset_revision_id = revision.id AND failure.step = '{step}'
              AND (failure.attempt_count >= {MaximumAttempts}
                   OR failure.failed_at_utc > @now - @retry_after)))
        """;

    private static readonly string PosterDoneSql = """
        EXISTS (SELECT 1 FROM video_still_posters poster
                WHERE poster.asset_revision_id = revision.id
                  AND poster.poster_profile_id IN ('wi0151-sdr-still-v1', 'wi0211-proxy-still-v1'))
        """;

    // No valid GPS counts as "nothing to do"; any place action (manual or automatic) is done.
    private static readonly string LocationDoneSql = """
        m.gps_latitude IS NULL OR m.gps_longitude IS NULL
        OR (m.gps_latitude = 0 AND m.gps_longitude = 0)
        OR EXISTS (SELECT 1 FROM video_place_actions place
                   WHERE place.asset_revision_id = revision.id)
        """;

    private static readonly string EligibleSql = $$"""
        FROM asset_revisions revision
        JOIN assets asset ON asset.id = revision.asset_id
        JOIN video_revision_metadata m ON m.asset_revision_id = revision.id
        WHERE revision.media_kind = 'video' AND asset.media_kind = 'video'
          AND asset.deleted_at_utc IS NULL
          AND m.inspection_status = 'supported'
          AND {{VideoColourSignal.AdmittedSql("m")}}
          AND revision.id = (
              SELECT latest.id FROM asset_revisions latest
              WHERE latest.asset_id = asset.id AND latest.media_kind = 'video'
              ORDER BY latest.observed_at_utc DESC, latest.id DESC LIMIT 1)
          AND NOT EXISTS (
              SELECT 1 FROM source_copy_exclusions exclusion
              WHERE exclusion.source_id = asset.source_id
                AND exclusion.source_key = asset.source_key)
          AND EXISTS (
              SELECT 1 FROM video_published_derivatives proxy
              JOIN video_processing_jobs job ON job.id = proxy.job_id
              WHERE proxy.asset_revision_id = revision.id
                AND job.asset_revision_id = revision.id
                AND job.status = 'succeeded'
                AND job.derivative_kind = 'PlayableProxy'
                AND job.policy_version = 'wi0188-v1'
                AND job.preset_version IN {{VideoColourSignal.PlayableProxyPresetsSql}})
          -- Analysis is done (#1031): with a playable copy, that leaves faces.
          AND EXISTS (
              SELECT 1 FROM video_face_evidence_batches faces
              WHERE faces.asset_revision_id = revision.id)
        """;

    private static readonly string PosterDueSql = StepDueSql(PosterStep, PosterDoneSql);
    private static readonly string LocationDueSql = StepDueSql(LocationStep, LocationDoneSql);

    /// <param name="poster">False while the poster tools are not configured.</param>
    /// <param name="location">False while place lookup (GeoNames) is not configured.</param>
    public async Task<VideoEnrichmentCandidate?> FindNextAsync(
        DateTimeOffset now, bool poster, bool location, CancellationToken token = default)
    {
        if (!poster && !location) return null;
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT revision.id, asset.source_key,
                   {PosterDueSql} AS poster_due, {LocationDueSql} AS location_due
            {EligibleSql}
              AND ((@poster AND {PosterDueSql}) OR (@location AND {LocationDueSql}))
            ORDER BY asset.created_at_utc, revision.id
            LIMIT 1;
            """;
        AddTime(command, now);
        command.Parameters.AddWithValue("poster", poster);
        command.Parameters.AddWithValue("location", location);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new VideoEnrichmentCandidate(
            AssetRevisionId.From(reader.GetGuid(0)), reader.GetString(1),
            poster && reader.GetBoolean(2), location && reader.GetBoolean(3));
    }

    public async Task<VideoEnrichmentCounts> CountAsync(
        DateTimeOffset now, bool poster, bool location, CancellationToken token = default)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT count(*) FILTER (WHERE (@poster AND {PosterDueSql}) OR (@location AND {LocationDueSql})),
                   count(*) FILTER (WHERE EXISTS (
                       SELECT 1 FROM video_enrichment_failures failure
                       WHERE failure.asset_revision_id = revision.id))
            {EligibleSql};
            """;
        AddTime(command, now);
        command.Parameters.AddWithValue("poster", poster);
        command.Parameters.AddWithValue("location", location);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return new VideoEnrichmentCounts(reader.GetInt64(0), reader.GetInt64(1));
    }

    /// <summary>Recorded failures on eligible videos, newest first, so each can be retried.</summary>
    public async Task<IReadOnlyList<VideoEnrichmentFailure>> ListFailuresAsync(
        int limit, CancellationToken token = default)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT failure.asset_revision_id, eligible.source_key, failure.step,
                   failure.failure_code, failure.attempt_count, failure.failed_at_utc
            FROM video_enrichment_failures failure
            JOIN (SELECT revision.id, asset.source_key {EligibleSql}) eligible
              ON eligible.id = failure.asset_revision_id
            ORDER BY failure.failed_at_utc DESC, failure.asset_revision_id, failure.step
            LIMIT @limit;
            """;
        command.Parameters.AddWithValue("limit", limit);
        List<VideoEnrichmentFailure> failures = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            failures.Add(new(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt32(4),
                reader.GetFieldValue<DateTimeOffset>(5)));
        return failures;
    }

    public async Task RecordFailureAsync(
        AssetRevisionId revisionId, string step, string failureCode,
        DateTimeOffset now, CancellationToken token = default)
    {
        RequireStep(step);
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO video_enrichment_failures
                (asset_revision_id, step, failure_code, attempt_count, failed_at_utc)
            SELECT @revision, @step, @code, 1, @now
            WHERE EXISTS (SELECT 1 FROM video_revision_metadata
                          WHERE asset_revision_id = @revision)
            ON CONFLICT (asset_revision_id, step) DO UPDATE
               SET failure_code = EXCLUDED.failure_code,
                   attempt_count = LEAST(video_enrichment_failures.attempt_count + 1, 3),
                   failed_at_utc = EXCLUDED.failed_at_utc;
            """;
        command.Parameters.AddWithValue("revision", revisionId.Value);
        command.Parameters.AddWithValue("step", step);
        command.Parameters.AddWithValue("code", failureCode);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        await command.ExecuteNonQueryAsync(token);
    }

    /// <summary>Removes a step's failure after success or on Retry. True when a row was removed.</summary>
    public async Task<bool> ClearFailureAsync(
        AssetRevisionId revisionId, string step, CancellationToken token = default)
    {
        RequireStep(step);
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM video_enrichment_failures
            WHERE asset_revision_id = @revision AND step = @step;
            """;
        command.Parameters.AddWithValue("revision", revisionId.Value);
        command.Parameters.AddWithValue("step", step);
        return await command.ExecuteNonQueryAsync(token) > 0;
    }

    public static bool IsStep(string? step) => step is PosterStep or LocationStep;

    private static void RequireStep(string step)
    {
        if (!IsStep(step)) throw new ArgumentException("Unknown video enrichment step.", nameof(step));
    }

    private static void AddTime(NpgsqlCommand command, DateTimeOffset now)
    {
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("retry_after", RetryAfter);
    }
}
