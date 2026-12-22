using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Video;

namespace PhotoIdentity.Persistence.Postgres;

/// <summary>
/// PostgreSQL archive status and item-paging read model.
/// </summary>
public sealed class PostgresArchiveStatusRepository : IArchiveStatusRepository
{
    // Video "analysis" is all work that needs the original file locally (#1031): today
    // inspection, the playable copy and faces. Posters and caption stills come from the
    // playable copy and location from stored metadata, so they are not part of it.
    // Rows have the same columns as the photo rows, so the photo counts and states apply.
    // Step precedence follows VideoProcessingSteps: done > failed > skipped. Only reasons that
    // never change (unsupported, not SDR, over the size or duration limit) skip; an online-only
    // video that is not done is pending. Availability that Sync has not recorded is unknown.
    private static readonly string VideoAssetStateSql =
        $"""
        SELECT
            asset.source_key,
            asset.deleted_at_utc,
            COALESCE(availability.availability, 'unknown') AS availability,
            latest.id AS revision_id,
            COALESCE(
                source_observation.verification_state,
                CASE WHEN latest.id IS NULL THEN 'unverified' ELSE 'verified' END) AS verification_state,
            CASE
                WHEN step.inspected
                 AND (step.playable_done OR (step.playable_failure IS NULL AND step.skipped))
                 AND (step.faces_done OR (step.faces_failure IS NULL AND step.skipped))
                THEN latest.id
            END AS analysed_revision_id,
            CASE WHEN failure.error IS NOT NULL THEN 'failed' END AS latest_job_status,
            failure.error AS latest_job_error,
            'video' AS media_kind
        FROM assets AS asset
        LEFT JOIN archive_asset_availability AS availability
            ON availability.asset_id = asset.id
        LEFT JOIN LATERAL (
            SELECT revision.id, revision.size_bytes
            FROM asset_revisions AS revision
            WHERE revision.asset_id = asset.id AND revision.media_kind = 'video'
            ORDER BY revision.observed_at_utc DESC, revision.id DESC
            LIMIT 1
        ) AS latest ON TRUE
        LEFT JOIN archive_source_observations AS source_observation
            ON source_observation.asset_id = asset.id
        LEFT JOIN video_revision_metadata AS metadata
            ON metadata.asset_revision_id = latest.id
        LEFT JOIN LATERAL (
            SELECT
                metadata.inspection_status IS NOT NULL OR
                    latest.size_bytes > {VideoInputLimits.MaximumSourceBytes} AS inspected,
                COALESCE(
                    latest.size_bytes > {VideoInputLimits.MaximumSourceBytes} OR
                    metadata.duration_seconds > {VideoInputLimits.MaximumDurationSeconds} OR
                    metadata.inspection_status = 'unsupported' OR
                    (metadata.inspection_status = 'supported' AND
                     NOT {VideoColourSignal.AdmittedSql("metadata")}),
                    FALSE) AS skipped,
                EXISTS (
                    SELECT 1
                    FROM video_published_derivatives AS proxy
                    JOIN video_processing_jobs AS job ON job.id = proxy.job_id
                    WHERE proxy.asset_revision_id = latest.id
                      AND job.asset_revision_id = latest.id
                      AND job.status = 'succeeded'
                      AND job.derivative_kind = 'PlayableProxy'
                      AND job.policy_version = 'wi0188-v1'
                      AND job.preset_version IN {VideoColourSignal.PlayableProxyPresetsSql}
                      AND metadata.inspection_status = 'supported'
                      AND {VideoColourSignal.AdmittedSql("metadata")}) AS playable_done,
                EXISTS (
                    SELECT 1 FROM video_face_evidence_batches AS batch
                    WHERE batch.asset_revision_id = latest.id) AS faces_done,
                (SELECT job.failure_code FROM video_processing_jobs AS job
                 WHERE job.asset_revision_id = latest.id AND job.derivative_kind = 'PlayableProxy'
                 ORDER BY job.requested_at_utc DESC, job.id DESC LIMIT 1) AS playable_failure,
                (SELECT job.failure_code FROM video_processing_jobs AS job
                 WHERE job.asset_revision_id = latest.id AND job.derivative_kind = 'FaceEvidence'
                 ORDER BY job.requested_at_utc DESC, job.id DESC LIMIT 1) AS faces_failure
        ) AS step ON TRUE
        LEFT JOIN LATERAL (
            SELECT CASE
                WHEN NOT step.playable_done AND step.playable_failure IS NOT NULL
                    THEN 'playable: ' || step.playable_failure
                WHEN NOT step.faces_done AND step.faces_failure IS NOT NULL
                    THEN 'faces: ' || step.faces_failure
            END AS error
        ) AS failure ON TRUE
        WHERE asset.source_id = @source_id
          AND asset.media_kind = 'video'
          AND NOT EXISTS (
              SELECT 1 FROM source_copy_exclusions AS exclusion
              WHERE exclusion.source_id = asset.source_id
                AND exclusion.source_key = asset.source_key)
        """;

    private readonly PostgresCatalogueDatabase _database;

    public PostgresArchiveStatusRepository(PostgresCatalogueDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
    }

    public async Task<CatalogueArchiveStatus> GetStatusAsync(
        SourceId sourceId,
        IReadOnlyList<string> relativeFolders,
        Sha256Digest? profileHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relativeFolders);
        // Index 0 is the whole source; an empty folder matches every asset.
        string[] folders = [string.Empty, .. relativeFolders.Select(ArchiveCoverage.NormalizeRelativeFolder)];

        await using NpgsqlConnection connection =
            await _database.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText =
            $"""
            WITH latest_revision AS (
                SELECT DISTINCT ON (revision.asset_id)
                    revision.asset_id,
                    revision.id
                FROM asset_revisions AS revision
                INNER JOIN assets AS asset
                    ON asset.id = revision.asset_id
                WHERE asset.source_id = @source_id
                  AND asset.media_kind = 'photo'
                  AND revision.media_kind = 'photo'
                ORDER BY revision.asset_id, revision.observed_at_utc DESC, revision.id DESC
            ),
            latest_analysis_job AS (
                SELECT DISTINCT ON (job.asset_revision_id)
                    job.asset_revision_id,
                    job.status
                FROM processing_jobs AS job
                INNER JOIN processing_runs AS run
                    ON run.id = job.processing_run_id
                INNER JOIN archive_analysis_runs AS archive_run
                    ON archive_run.processing_run_id = run.id
                WHERE archive_run.profile_hash = @profile_hash
                ORDER BY job.asset_revision_id, run.started_at_utc DESC, job.id DESC
            ),
            photo_revision AS (
                SELECT
                    asset.source_key,
                    asset.deleted_at_utc,
                    COALESCE(availability.availability, 'local') AS availability,
                    revision.id AS revision_id,
                    COALESCE(
                        source_observation.verification_state,
                        CASE WHEN revision.id IS NULL THEN 'unverified' ELSE 'verified' END) AS verification_state,
                    analysis.asset_revision_id AS analysed_revision_id,
                    latest_job.status AS latest_job_status,
                    'photo' AS media_kind
                FROM assets AS asset
                LEFT JOIN archive_asset_availability AS availability
                    ON availability.asset_id = asset.id
                LEFT JOIN latest_revision AS revision
                    ON revision.asset_id = asset.id
                LEFT JOIN archive_source_observations AS source_observation
                    ON source_observation.asset_id = asset.id
                LEFT JOIN asset_revision_analysis AS analysis
                    ON analysis.asset_revision_id = revision.id
                   AND analysis.profile_hash = @profile_hash
                LEFT JOIN latest_analysis_job AS latest_job
                    ON latest_job.asset_revision_id = revision.id
                WHERE asset.source_id = @source_id
                  AND asset.media_kind = 'photo'
            ),
            current_revision AS (
                SELECT * FROM photo_revision
                UNION ALL
                SELECT
                    video.source_key, video.deleted_at_utc, video.availability, video.revision_id,
                    video.verification_state, video.analysed_revision_id, video.latest_job_status,
                    video.media_kind
                FROM ({VideoAssetStateSql}) AS video
            ),
            -- Count once per directory so folders are matched against directories, not every asset.
            -- A key 'dir/name' lies under folder F when dir = F or dir starts with 'F/'; a key that
            -- equals a requested folder keeps its own group so the exact-match rule still holds.
            per_directory AS (
                SELECT
                    CASE
                        WHEN strpos(current.source_key, '/') = 0 THEN ''
                        ELSE regexp_replace(current.source_key, '/[^/]*$', '')
                    END AS directory,
                    CASE WHEN current.source_key = ANY(@folders::text[]) THEN current.source_key END AS folder_key,
                    COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.media_kind = 'photo') AS current_images,
                    COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.media_kind = 'video') AS current_videos,
                    COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'local') AS local_images,
                    COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'online-only') AS online_only_images,
                    COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'downloading') AS downloading_images,
                    COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'unavailable') AS unavailable_images,
                    COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'error') AS error_images,
                    COUNT(*) FILTER (
                        WHERE current.deleted_at_utc IS NULL
                          AND current.verification_state = 'verified'
                          AND current.analysed_revision_id IS NOT NULL) AS analysed_images,
                    COUNT(*) FILTER (
                        WHERE current.deleted_at_utc IS NULL
                          AND current.verification_state = 'verified'
                          AND current.revision_id IS NOT NULL
                          AND current.analysed_revision_id IS NULL
                          AND COALESCE(current.latest_job_status, '') <> 'failed') AS pending_images,
                    COUNT(*) FILTER (
                        WHERE current.deleted_at_utc IS NULL
                          AND current.verification_state = 'verified'
                          AND current.revision_id IS NOT NULL
                          AND current.analysed_revision_id IS NULL
                          AND current.latest_job_status = 'failed') AS failed_images,
                    COUNT(*) FILTER (
                        WHERE current.deleted_at_utc IS NULL
                          AND current.verification_state = 'needs-source-verification') AS needs_verification_images,
                    COUNT(*) FILTER (
                        WHERE current.deleted_at_utc IS NULL
                          AND current.verification_state = 'unverified') AS unverified_images,
                    COUNT(*) FILTER (WHERE current.deleted_at_utc IS NOT NULL) AS missing_images
                FROM current_revision AS current
                GROUP BY 1, 2
            ),
            folder AS (
                SELECT name, name || '/' AS prefix, ordinality
                FROM unnest(@folders::text[]) WITH ORDINALITY AS requested(name, ordinality)
            )
            SELECT
                folder.ordinality,
                SUM(d.current_images)::integer,
                SUM(d.local_images)::integer,
                SUM(d.online_only_images)::integer,
                SUM(d.downloading_images)::integer,
                SUM(d.unavailable_images)::integer,
                SUM(d.error_images)::integer,
                SUM(d.analysed_images)::integer,
                SUM(d.pending_images)::integer,
                SUM(d.failed_images)::integer,
                SUM(d.needs_verification_images)::integer,
                SUM(d.unverified_images)::integer,
                SUM(d.missing_images)::integer,
                SUM(d.current_videos)::integer
            FROM folder
            INNER JOIN per_directory AS d
                ON folder.name = ''
                OR d.folder_key = folder.name
                OR d.directory = folder.name
                OR starts_with(d.directory, folder.prefix)
            GROUP BY folder.ordinality;
            """;
        command.Parameters.AddWithValue("source_id", Guid.Parse(sourceId.ToString()));
        command.Parameters.AddWithValue("folders", folders);
        command.Parameters.AddWithValue("profile_hash", profileHash?.ToString() ?? string.Empty);

        // Folders without any matching asset produce no row and stay all-zero.
        CatalogueArchiveFolderStatus[] statuses = folders
            .Select(folder => new CatalogueArchiveFolderStatus(folder, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0))
            .ToArray();
        await using NpgsqlDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            int index = checked((int)reader.GetInt64(0) - 1);
            statuses[index] = new CatalogueArchiveFolderStatus(
                folders[index],
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetInt32(8),
                reader.GetInt32(9),
                reader.GetInt32(10),
                reader.GetInt32(11),
                reader.GetInt32(12),
                reader.GetInt32(13));
        }

        return new CatalogueArchiveStatus(statuses[0], statuses[1..]);
    }

    public async Task<CatalogueArchiveItemPage> GetItemsAsync(
        SourceId sourceId,
        string relativeFolder,
        Sha256Digest? profileHash,
        string state,
        int offset,
        int limit,
        CancellationToken cancellationToken = default)
    {
        string folder = ArchiveCoverage.NormalizeRelativeFolder(relativeFolder);
        string prefix = folder.Length == 0 ? string.Empty : folder + "/";
        string normalizedState = NormalizeState(state);
        ValidatePaging(offset, limit);

        await using NpgsqlConnection connection =
            await _database.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText =
            """
            WITH asset_state AS (
                SELECT
                    asset.source_key,
                    asset.deleted_at_utc,
                    COALESCE(availability.availability, 'local') AS availability,
                    revision.id AS revision_id,
                    COALESCE(
                        source_observation.verification_state,
                        CASE WHEN revision.id IS NULL THEN 'unverified' ELSE 'verified' END) AS verification_state,
                    analysis.asset_revision_id AS analysed_revision_id,
                    latest_job.status AS latest_job_status,
                    latest_job.error AS latest_job_error
                FROM assets AS asset
                LEFT JOIN archive_asset_availability AS availability
                    ON availability.asset_id = asset.id
                LEFT JOIN asset_revisions AS revision
                    ON revision.id = (
                        SELECT candidate.id
                        FROM asset_revisions AS candidate
                        WHERE candidate.asset_id = asset.id AND candidate.media_kind = 'photo'
                        ORDER BY candidate.observed_at_utc DESC, candidate.id DESC
                        LIMIT 1)
                LEFT JOIN archive_source_observations AS source_observation
                    ON source_observation.asset_id = asset.id
                LEFT JOIN asset_revision_analysis AS analysis
                    ON analysis.asset_revision_id = revision.id
                   AND analysis.profile_hash = @profile_hash
                LEFT JOIN (
                    SELECT asset_revision_id, status, error
                    FROM (
                        SELECT
                            job.asset_revision_id,
                            job.status,
                            job.error,
                            ROW_NUMBER() OVER (
                                PARTITION BY job.asset_revision_id
                                ORDER BY run.started_at_utc DESC, job.id DESC) AS row_number
                        FROM processing_jobs AS job
                        INNER JOIN processing_runs AS run
                            ON run.id = job.processing_run_id
                        INNER JOIN archive_analysis_runs AS archive_run
                            ON archive_run.processing_run_id = run.id
                        WHERE archive_run.profile_hash = @profile_hash
                    ) AS ranked
                    WHERE row_number = 1
                ) AS latest_job
                    ON latest_job.asset_revision_id = revision.id
                WHERE asset.source_id = @source_id
                  AND asset.media_kind = 'photo'
                  AND (
                      @folder = '' OR
                      asset.source_key = @folder OR
                      substr(asset.source_key, 1, length(@prefix)) = @prefix)
            ),
            classified AS (
                SELECT
                    source_key,
                    revision_id,
                    availability,
                    verification_state,
                    CASE
                        WHEN deleted_at_utc IS NOT NULL THEN 'missing'
                        WHEN analysed_revision_id IS NOT NULL THEN 'analysed'
                        WHEN verification_state = 'needs-source-verification' THEN 'needs-source-verification'
                        WHEN verification_state = 'unverified' THEN 'unverified'
                        WHEN latest_job_status = 'failed' THEN 'failed'
                        WHEN availability <> 'local' THEN 'unavailable'
                        ELSE 'pending'
                    END AS analysis_state,
                    latest_job_error
                FROM asset_state
            )
            SELECT
                source_key,
                revision_id,
                availability,
                verification_state,
                analysis_state,
                latest_job_error,
                COUNT(*) OVER()::integer AS total_count
            FROM classified
            WHERE @state = 'all' OR analysis_state = @state
            ORDER BY source_key
            LIMIT @limit OFFSET @offset;
            """;
        AddCommonParameters(command, sourceId, folder, prefix, profileHash);
        command.Parameters.AddWithValue("state", normalizedState);
        command.Parameters.AddWithValue("offset", offset);
        command.Parameters.AddWithValue("limit", limit);

        return await ReadItemPageAsync(
            command,
            offset,
            limit,
            cancellationToken);
    }

    public async Task<CatalogueArchiveItemPage> GetItemsAsync(
        SourceId sourceId,
        string relativeFolder,
        Sha256Digest? profileHash,
        string availability,
        string verification,
        string analysis,
        int offset,
        int limit,
        string type = "all",
        CancellationToken cancellationToken = default)
    {
        string folder = ArchiveCoverage.NormalizeRelativeFolder(relativeFolder);
        string prefix = folder.Length == 0 ? string.Empty : folder + "/";
        string normalizedAvailability = NormalizeAvailability(availability);
        string normalizedVerification = NormalizeVerification(verification);
        string normalizedAnalysis = NormalizeAnalysis(analysis);
        string normalizedType = NormalizeType(type);
        ValidatePaging(offset, limit);

        await using NpgsqlConnection connection =
            await _database.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText =
            $"""
            WITH asset_state AS (
                SELECT
                    asset.source_key,
                    asset.deleted_at_utc,
                    COALESCE(availability.availability, 'local') AS availability,
                    revision.id AS revision_id,
                    COALESCE(
                        source_observation.verification_state,
                        CASE WHEN revision.id IS NULL THEN 'unverified' ELSE 'verified' END) AS verification_state,
                    analysis.asset_revision_id AS analysed_revision_id,
                    latest_job.status AS latest_job_status,
                    latest_job.error AS latest_job_error,
                    'photo' AS media_kind
                FROM assets AS asset
                LEFT JOIN archive_asset_availability AS availability
                    ON availability.asset_id = asset.id
                LEFT JOIN asset_revisions AS revision
                    ON revision.id = (
                        SELECT candidate.id
                        FROM asset_revisions AS candidate
                        WHERE candidate.asset_id = asset.id AND candidate.media_kind = 'photo'
                        ORDER BY candidate.observed_at_utc DESC, candidate.id DESC
                        LIMIT 1)
                LEFT JOIN archive_source_observations AS source_observation
                    ON source_observation.asset_id = asset.id
                LEFT JOIN asset_revision_analysis AS analysis
                    ON analysis.asset_revision_id = revision.id
                   AND analysis.profile_hash = @profile_hash
                LEFT JOIN (
                    SELECT asset_revision_id, status, error
                    FROM (
                        SELECT
                            job.asset_revision_id,
                            job.status,
                            job.error,
                            ROW_NUMBER() OVER (
                                PARTITION BY job.asset_revision_id
                                ORDER BY run.started_at_utc DESC, job.id DESC) AS row_number
                        FROM processing_jobs AS job
                        INNER JOIN processing_runs AS run
                            ON run.id = job.processing_run_id
                        INNER JOIN archive_analysis_runs AS archive_run
                            ON archive_run.processing_run_id = run.id
                        WHERE archive_run.profile_hash = @profile_hash
                    ) AS ranked
                    WHERE row_number = 1
                ) AS latest_job
                    ON latest_job.asset_revision_id = revision.id
                WHERE asset.source_id = @source_id
                  AND asset.media_kind = 'photo'
                  AND (
                      @folder = '' OR
                      asset.source_key = @folder OR
                      substr(asset.source_key, 1, length(@prefix)) = @prefix)
                  AND @type <> 'video'
                UNION ALL
                SELECT * FROM ({VideoAssetStateSql}) AS video
                WHERE @type <> 'photo'
                  AND (
                      @folder = '' OR
                      video.source_key = @folder OR
                      substr(video.source_key, 1, length(@prefix)) = @prefix)
            ),
            classified AS (
                SELECT
                    source_key,
                    revision_id,
                    availability,
                    verification_state,
                    CASE
                        WHEN deleted_at_utc IS NOT NULL THEN 'missing'
                        WHEN analysed_revision_id IS NOT NULL THEN 'analysed'
                        WHEN latest_job_status = 'failed' THEN 'failed'
                        WHEN revision_id IS NULL OR verification_state <> 'verified' THEN 'not-ready'
                        ELSE 'pending'
                    END AS analysis_state,
                    latest_job_error,
                    media_kind
                FROM asset_state
            )
            SELECT
                source_key,
                revision_id,
                availability,
                verification_state,
                analysis_state,
                latest_job_error,
                COUNT(*) OVER()::integer AS total_count,
                media_kind
            FROM classified
            WHERE (@availability = 'all' OR availability = @availability)
              AND (@verification = 'all' OR verification_state = @verification)
              AND (@analysis = 'all' OR analysis_state = @analysis)
            ORDER BY source_key
            LIMIT @limit OFFSET @offset;
            """;
        AddCommonParameters(command, sourceId, folder, prefix, profileHash);
        command.Parameters.AddWithValue("availability", normalizedAvailability);
        command.Parameters.AddWithValue("verification", normalizedVerification);
        command.Parameters.AddWithValue("analysis", normalizedAnalysis);
        command.Parameters.AddWithValue("type", normalizedType);
        command.Parameters.AddWithValue("offset", offset);
        command.Parameters.AddWithValue("limit", limit);

        return await ReadItemPageAsync(
            command,
            offset,
            limit,
            cancellationToken);
    }

    public async Task<CatalogueArchiveRunStatus?> GetLatestRunAsync(
        Sha256Digest profileHash,
        CancellationToken cancellationToken = default)
    {
        await using NpgsqlConnection connection =
            await _database.OpenConnectionAsync(cancellationToken);
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT
                run.id,
                run.status,
                run.started_at_utc,
                run.completed_at_utc,
                COUNT(job.id)::integer AS total_jobs,
                COUNT(job.id) FILTER (WHERE job.status = 'queued')::integer AS queued_jobs,
                COUNT(job.id) FILTER (WHERE job.status = 'running')::integer AS running_jobs,
                COUNT(job.id) FILTER (WHERE job.status = 'succeeded')::integer AS succeeded_jobs,
                COUNT(job.id) FILTER (WHERE job.status = 'failed')::integer AS failed_jobs,
                COUNT(job.id) FILTER (WHERE job.status = 'cancelled')::integer AS cancelled_jobs
            FROM archive_analysis_runs AS archive_run
            INNER JOIN processing_runs AS run
                ON run.id = archive_run.processing_run_id
            LEFT JOIN processing_jobs AS job
                ON job.processing_run_id = run.id
            WHERE archive_run.profile_hash = @profile_hash
            GROUP BY run.id, run.status, run.started_at_utc, run.completed_at_utc
            ORDER BY run.started_at_utc DESC, run.id DESC
            LIMIT 1;
            """;
        command.Parameters.AddWithValue(
            "profile_hash",
            profileHash.ToString());

        await using NpgsqlDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new CatalogueArchiveRunStatus(
            ProcessingRunId.From(reader.GetGuid(0)),
            reader.GetString(1),
            reader.GetFieldValue<DateTimeOffset>(2),
            reader.IsDBNull(3)
                ? null
                : reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt32(8),
            reader.GetInt32(9));
    }

    private static void AddCommonParameters(
        NpgsqlCommand command,
        SourceId sourceId,
        string folder,
        string prefix,
        Sha256Digest? profileHash)
    {
        command.Parameters.AddWithValue(
            "source_id",
            Guid.Parse(sourceId.ToString()));
        command.Parameters.AddWithValue("folder", folder);
        command.Parameters.AddWithValue("prefix", prefix);
        command.Parameters.AddWithValue(
            "profile_hash",
            profileHash?.ToString() ?? string.Empty);
    }

    private static async Task<CatalogueArchiveItemPage> ReadItemPageAsync(
        NpgsqlCommand command,
        int offset,
        int limit,
        CancellationToken cancellationToken)
    {
        List<CatalogueArchiveItemStatus> items = [];
        int total = 0;
        await using NpgsqlDataReader reader =
            await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (items.Count == 0)
            {
                total = reader.GetInt32(6);
            }

            items.Add(new CatalogueArchiveItemStatus(
                reader.GetString(0),
                reader.IsDBNull(1)
                    ? null
                    : AssetRevisionId.From(reader.GetGuid(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.FieldCount > 7 ? reader.GetString(7) : "photo"));
        }

        return new CatalogueArchiveItemPage(offset, limit, total, items);
    }

    private static void ValidatePaging(int offset, int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 200);
    }

    private static string NormalizeState(string state) => state.Trim().ToLowerInvariant() switch
    {
        "all" => "all",
        "analysed" or "analyzed" => "analysed",
        "pending" => "pending",
        "failed" => "failed",
        "unavailable" => "unavailable",
        "needs-source-verification" or "needs-verification" => "needs-source-verification",
        "unverified" => "unverified",
        "missing" => "missing",
        _ => throw new ArgumentException($"Unknown archive item state '{state}'.", nameof(state)),
    };

    private static string NormalizeAvailability(string value) => value.Trim().ToLowerInvariant() switch
    {
        "" or "all" => "all",
        "local" => "local",
        "online-only" => "online-only",
        "downloading" => "downloading",
        "unavailable" => "unavailable",
        "error" => "error",
        "unknown" => "unknown",
        _ => throw new ArgumentException($"Unknown archive availability filter '{value}'.", nameof(value)),
    };

    private static string NormalizeVerification(string value) => value.Trim().ToLowerInvariant() switch
    {
        "" or "all" => "all",
        "verified" => "verified",
        "needs-source-verification" or "needs-verification" => "needs-source-verification",
        "unverified" => "unverified",
        _ => throw new ArgumentException($"Unknown archive verification filter '{value}'.", nameof(value)),
    };

    private static string NormalizeType(string value) => value.Trim().ToLowerInvariant() switch
    {
        "" or "all" => "all",
        "photo" or "photos" => "photo",
        "video" or "videos" => "video",
        _ => throw new ArgumentException($"Unknown archive item type filter '{value}'.", nameof(value)),
    };

    private static string NormalizeAnalysis(string value) => value.Trim().ToLowerInvariant() switch
    {
        "" or "all" => "all",
        "analysed" or "analyzed" => "analysed",
        "pending" => "pending",
        "failed" => "failed",
        "not-ready" => "not-ready",
        "missing" => "missing",
        _ => throw new ArgumentException($"Unknown archive analysis filter '{value}'.", nameof(value)),
    };
}
