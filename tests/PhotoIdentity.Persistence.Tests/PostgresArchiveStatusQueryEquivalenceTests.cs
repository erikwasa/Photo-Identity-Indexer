using System.Diagnostics;
using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;
using Xunit.Abstractions;

namespace PhotoIdentity.Persistence.Tests;

/// <summary>
/// Compares the single grouped archive status query with the per-folder query it replaced (#1006)
/// on a generated catalogue, and reports how long the status call takes.
/// </summary>
[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresArchiveStatusQueryEquivalenceTests
{
    private const int PhotoAssetCount = 30_000;
    private static readonly TimeSpan StatusBudget = TimeSpan.FromMilliseconds(500);

    // 18 included folders: nested, sibling-prefix ("2001" vs "2001-extra"), names with spaces,
    // folders that equal an asset key ("2003", "2004/a") and a folder without any asset ("2010").
    private static readonly string[] IncludedFolders =
    [
        "2001", "2001/summer", "2001/summer/beach", "2001-extra", "2002", "2002/jan", "2003",
        "Family photos", "Family photos/Kids", "Family", "2004/a", "2004/a/b", "2005", "2006",
        "2007", "2008", "2009", "2010",
    ];

    // Directories assets are spread over, including ones outside every included folder.
    private static readonly string[] AssetDirectories =
    [
        "2001", "2001/summer", "2001/summer/beach", "2001/summer/beach/deep", "2001-extra", "2001x",
        "2002/jan", "2002/feb", "2003", "Family photos", "Family photos/Kids", "Family", "Familyx",
        "2004/a/b", "2004/c", "2005", "2006/x", "2007", "2008", "2009", "other", "other/deep", "20",
    ];

    private readonly ITestOutputHelper _output;

    public PostgresArchiveStatusQueryEquivalenceTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task GetStatusAsync_MatchesPerFolderQueryAndIsFast_OnGeneratedCatalogue()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        Assert.Null((await database.TryInitializeAsync()).Error);

        SourceId sourceId = SourceId.New();
        Sha256Digest profileHash = new(new string('a', 64));
        await SeedAsync(lease.ConnectionString, sourceId.Value, profileHash.ToString());

        PostgresArchiveStatusRepository repository = new(database);
        foreach (Sha256Digest? profile in new Sha256Digest?[] { profileHash, null })
        {
            Stopwatch legacyTimer = Stopwatch.StartNew();
            List<CatalogueArchiveFolderStatus> expected = [];
            foreach (string folder in (string[])["", .. IncludedFolders])
            {
                expected.Add(await LegacyStatusAsync(lease.ConnectionString, sourceId, folder, profile));
            }

            legacyTimer.Stop();
            CatalogueArchiveStatus actual = await repository.GetStatusAsync(sourceId, IncludedFolders, profile);

            Assert.Equal(expected[0], actual.Total);
            Assert.Equal(expected.Skip(1), actual.Folders);
            _output.WriteLine(
                $"profile={(profile is null ? "none" : "set")}: legacy 1+{IncludedFolders.Length} queries " +
                $"{legacyTimer.ElapsedMilliseconds} ms");
        }

        CatalogueArchiveStatus status = await repository.GetStatusAsync(sourceId, IncludedFolders, profileHash);
        // Equality is only meaningful if the fixture exercises every count.
        CatalogueArchiveFolderStatus total = status.Total;
        Assert.All(
            new[]
            {
                total.LocalImages, total.OnlineOnlyImages, total.DownloadingImages, total.UnavailableImages,
                total.AvailabilityErrorImages, total.AnalysedImages, total.PendingImages, total.FailedImages,
                total.NeedsSourceVerificationImages, total.UnverifiedSourceImages, total.MissingImages,
            },
            count => Assert.True(count > 0));
        Assert.Equal(0, status.Folders[Array.IndexOf(IncludedFolders, "2010")].CurrentImages);
        Assert.True(status.Folders[Array.IndexOf(IncludedFolders, "2001")].CurrentImages >
            status.Folders[Array.IndexOf(IncludedFolders, "2001/summer")].CurrentImages);

        List<long> timings = [];
        for (int run = 0; run < 5; run++)
        {
            Stopwatch timer = Stopwatch.StartNew();
            _ = await repository.GetStatusAsync(sourceId, IncludedFolders, profileHash);
            timings.Add(timer.ElapsedMilliseconds);
        }

        timings.Sort();
        long median = timings[timings.Count / 2];
        _output.WriteLine(
            $"Archive status on {total.CurrentImages + total.MissingImages} photo assets, " +
            $"{IncludedFolders.Length} folders: median {median} ms (runs: {string.Join(", ", timings)} ms)");
        Assert.True(
            median < StatusBudget.TotalMilliseconds,
            $"Archive status median {median} ms exceeds {StatusBudget.TotalMilliseconds} ms.");
    }

    private static async Task SeedAsync(string connectionString, Guid sourceId, string profileHash)
    {
        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText =
            """
            INSERT INTO sources (id, kind, root_locator, created_at_utc)
            VALUES (@source_id, 'local-folder', 'generated-archive-root', @t);

            -- Photo assets spread over the directories; about 1 in 20 is deleted.
            INSERT INTO assets (id, source_id, source_key, created_at_utc, deleted_at_utc)
            SELECT md5('asset-' || i)::uuid, @source_id,
                   (@directories::text[])[1 + i % cardinality(@directories::text[])] || '/img-' || i || '.jpg',
                   @t, CASE WHEN abs(hashtext('deleted' || i)) % 20 = 0 THEN @t + interval '1 day' END
            FROM generate_series(1, @photo_count) AS i;

            -- Keys equal to an included folder (top-level and nested), a top-level file, and videos (counted since #1031).
            INSERT INTO assets (id, source_id, source_key, created_at_utc)
            VALUES (md5('asset-key-2003')::uuid, @source_id, '2003', @t),
                   (md5('asset-key-2005')::uuid, @source_id, '2005', @t),
                   (md5('asset-key-2004/a')::uuid, @source_id, '2004/a', @t),
                   (md5('asset-key-loose')::uuid, @source_id, 'loose.jpg', @t);
            INSERT INTO assets (id, source_id, source_key, media_kind, created_at_utc)
            SELECT md5('video-' || i)::uuid, @source_id, '2001/summer/clip-' || i || '.mov', 'video', @t
            FROM generate_series(1, 300) AS i;

            -- 0-3 photo revisions per asset; every 5th asset has tied observation times (id breaks the tie).
            INSERT INTO asset_revisions (id, asset_id, content_sha256, size_bytes, observed_at_utc, media_type)
            SELECT md5('rev-' || asset.id || '-' || j)::uuid, asset.id,
                   md5('a' || asset.id || j) || md5('b' || asset.id || j), 100,
                   CASE WHEN n % 5 = 0 THEN @t ELSE @t + j * interval '1 hour' END, 'image/jpeg'
            FROM (SELECT id, (abs(hashtext(id::text)) % 4) AS n FROM assets WHERE media_kind = 'photo') AS asset
            CROSS JOIN LATERAL generate_series(1, asset.n) AS j;
            INSERT INTO asset_revisions (id, asset_id, content_sha256, size_bytes, observed_at_utc, media_type, media_kind)
            SELECT md5('rev-' || id)::uuid, id, md5('v' || id) || md5('w' || id), 100, @t, 'video/quicktime', 'video'
            FROM assets WHERE media_kind = 'video';

            INSERT INTO archive_asset_availability (asset_id, availability, checked_at_utc)
            SELECT id, (ARRAY['online-only', 'downloading', 'unavailable', 'error', 'local', 'local'])[k], @t
            FROM (SELECT id, abs(hashtext('availability' || id)) % 7 AS k FROM assets) AS asset
            WHERE k > 0;

            INSERT INTO archive_source_observations (
                asset_id, observed_size_bytes, observed_last_write_utc, observed_media_type,
                observed_at_utc, verification_state)
            SELECT id, 100, @t, 'image/jpeg', @t,
                   (ARRAY['needs-source-verification', 'unverified'] || array_fill('verified'::text, ARRAY[8]))[k]
            FROM (SELECT id, abs(hashtext('verification' || id)) % 11 AS k FROM assets) AS asset
            WHERE k > 0;

            INSERT INTO archive_analysis_profiles (
                profile_hash, detector_pipeline_hash, detector_model_id, detector_model_hash,
                embedder_model_id, embedder_model_hash, alignment_protocol, canonical_definition, recorded_at_utc)
            SELECT hash, repeat('6', 64), 'detector', repeat('7', 64), 'embedder', repeat('8', 64),
                   'identity', 'generated profile', @t
            FROM unnest(ARRAY[@profile_hash, repeat('b', 64)]) AS hash;

            -- Runs 2 and 3 start at the same time (job id breaks the tie); run 4 is another profile.
            INSERT INTO processing_runs (id, status, configuration_json, started_at_utc, completed_at_utc)
            SELECT md5('run-' || r)::uuid, 'completed', '{}', @t + (CASE WHEN r = 1 THEN 1 ELSE 2 END) * interval '1 hour',
                   @t + interval '3 hours'
            FROM generate_series(1, 4) AS r;
            INSERT INTO archive_analysis_runs (processing_run_id, profile_hash, registered_at_utc)
            SELECT md5('run-' || r)::uuid, CASE WHEN r = 4 THEN repeat('b', 64) ELSE @profile_hash END, @t
            FROM generate_series(1, 4) AS r;

            -- Run 1 covers about two thirds of all photo revisions; later runs override a subset.
            INSERT INTO processing_jobs (
                id, processing_run_id, asset_revision_id, status, attempt_count,
                available_at_utc, completed_at_utc, error, idempotency_key)
            SELECT md5('job-' || r || '-' || revision.id)::uuid, md5('run-' || r)::uuid, revision.id, status, 1, @t,
                   CASE WHEN status = 'queued' THEN NULL ELSE @t + interval '3 hours' END,
                   CASE WHEN status = 'failed' THEN 'generated failure' END,
                   'generated-' || r || '-' || revision.id
            FROM (
                SELECT revision.id, run.r,
                       (ARRAY['failed', 'succeeded', 'queued', 'cancelled', 'failed'])[1 + abs(hashtext('s' || run.r || revision.id)) % 5] AS status
                FROM asset_revisions AS revision
                CROSS JOIN generate_series(1, 4) AS run(r)
                WHERE revision.media_kind = 'photo'
                  AND abs(hashtext('j' || run.r || revision.id)) % (CASE WHEN run.r = 1 THEN 3 ELSE 9 END)
                      < (CASE WHEN run.r = 1 THEN 2 ELSE 1 END)
            ) AS revision;

            -- Completed analysis for some revisions, current and stale, for both profiles.
            INSERT INTO asset_revision_analysis (asset_revision_id, profile_hash, processing_run_id, completed_at_utc)
            SELECT id, CASE WHEN k = 0 THEN repeat('b', 64) ELSE @profile_hash END,
                   md5('run-' || CASE WHEN k = 0 THEN 4 ELSE 1 END)::uuid, @t + interval '3 hours'
            FROM (SELECT id, abs(hashtext('analysis' || id)) % 5 AS k FROM asset_revisions WHERE media_kind = 'photo') AS revision
            WHERE k < 2;
            """;
        command.Parameters.AddWithValue("source_id", sourceId);
        command.Parameters.AddWithValue("t", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        command.Parameters.AddWithValue("photo_count", PhotoAssetCount);
        command.Parameters.AddWithValue("directories", AssetDirectories);
        command.Parameters.AddWithValue("profile_hash", profileHash);
        await command.ExecuteNonQueryAsync();

        // Settle the bulk load like an operating catalogue, so autovacuum does not run during the timing.
        await using NpgsqlCommand vacuum = connection.CreateCommand();
        vacuum.CommandTimeout = 300;
        vacuum.CommandText = "VACUUM ANALYZE;";
        await vacuum.ExecuteNonQueryAsync();
    }

    // Since #1031 the status also counts videos: photos and videos in their own Current columns,
    // every other count across both. The generated videos have no video work, so the reference
    // query run with media_kind = 'video' gives their per-folder counts.
    private static async Task<CatalogueArchiveFolderStatus> LegacyStatusAsync(
        string connectionString,
        SourceId sourceId,
        string folder,
        Sha256Digest? profileHash)
    {
        CatalogueArchiveFolderStatus photos = await LegacyStatusAsync(connectionString, sourceId, folder, profileHash, "photo");
        CatalogueArchiveFolderStatus videos = await LegacyStatusAsync(connectionString, sourceId, folder, profileHash, "video");
        return new CatalogueArchiveFolderStatus(
            folder,
            photos.CurrentImages,
            photos.LocalImages + videos.LocalImages,
            photos.OnlineOnlyImages + videos.OnlineOnlyImages,
            photos.DownloadingImages + videos.DownloadingImages,
            photos.UnavailableImages + videos.UnavailableImages,
            photos.AvailabilityErrorImages + videos.AvailabilityErrorImages,
            photos.AnalysedImages + videos.AnalysedImages,
            photos.PendingImages + videos.PendingImages,
            photos.FailedImages + videos.FailedImages,
            photos.NeedsSourceVerificationImages + videos.NeedsSourceVerificationImages,
            photos.UnverifiedSourceImages + videos.UnverifiedSourceImages,
            photos.MissingImages + videos.MissingImages,
            videos.CurrentImages);
    }

    private static async Task<CatalogueArchiveFolderStatus> LegacyStatusAsync(
        string connectionString,
        SourceId sourceId,
        string folder,
        Sha256Digest? profileHash,
        string mediaKind)
    {
        await using NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandTimeout = 300;
        command.CommandText = LegacyStatusSql;
        command.Parameters.AddWithValue("source_id", sourceId.Value);
        command.Parameters.AddWithValue("folder", folder);
        command.Parameters.AddWithValue("prefix", folder.Length == 0 ? string.Empty : folder + "/");
        command.Parameters.AddWithValue("profile_hash", profileHash?.ToString() ?? string.Empty);
        command.Parameters.AddWithValue("media_kind", mediaKind);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return new CatalogueArchiveFolderStatus(
            folder,
            reader.GetInt32(0),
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
            reader.GetInt32(11));
    }

    // The per-folder status query used before #1006, kept as the reference; only the media kind is a parameter.
    private const string LegacyStatusSql =
            """
            WITH current_revision AS (
                SELECT
                    asset.id AS asset_id,
                    asset.source_key,
                    asset.deleted_at_utc,
                    COALESCE(availability.availability,
                        CASE WHEN asset.media_kind = 'video' THEN 'unknown' ELSE 'local' END) AS availability,
                    revision.id AS revision_id,
                    COALESCE(
                        source_observation.verification_state,
                        CASE WHEN revision.id IS NULL THEN 'unverified' ELSE 'verified' END) AS verification_state
                FROM assets AS asset
                LEFT JOIN archive_asset_availability AS availability
                    ON availability.asset_id = asset.id
                LEFT JOIN asset_revisions AS revision
                    ON revision.id = (
                        SELECT candidate.id
                        FROM asset_revisions AS candidate
                        WHERE candidate.asset_id = asset.id AND candidate.media_kind = @media_kind
                        ORDER BY candidate.observed_at_utc DESC, candidate.id DESC
                        LIMIT 1)
                LEFT JOIN archive_source_observations AS source_observation
                    ON source_observation.asset_id = asset.id
                WHERE asset.source_id = @source_id
                  AND asset.media_kind = @media_kind
                  AND (
                      @folder = '' OR
                      asset.source_key = @folder OR
                      substr(asset.source_key, 1, length(@prefix)) = @prefix)
            ),
            latest_analysis_job AS (
                SELECT asset_revision_id, status
                FROM (
                    SELECT
                        job.asset_revision_id,
                        job.status,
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
            )
            SELECT
                COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL)::integer,
                COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'local')::integer,
                COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'online-only')::integer,
                COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'downloading')::integer,
                COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'unavailable')::integer,
                COUNT(*) FILTER (WHERE current.deleted_at_utc IS NULL AND current.availability = 'error')::integer,
                COUNT(*) FILTER (
                    WHERE current.deleted_at_utc IS NULL
                      AND current.verification_state = 'verified'
                      AND analysis.asset_revision_id IS NOT NULL)::integer,
                COUNT(*) FILTER (
                    WHERE current.deleted_at_utc IS NULL
                      AND current.verification_state = 'verified'
                      AND current.revision_id IS NOT NULL
                      AND analysis.asset_revision_id IS NULL
                      AND COALESCE(latest_job.status, '') <> 'failed')::integer,
                COUNT(*) FILTER (
                    WHERE current.deleted_at_utc IS NULL
                      AND current.verification_state = 'verified'
                      AND current.revision_id IS NOT NULL
                      AND analysis.asset_revision_id IS NULL
                      AND latest_job.status = 'failed')::integer,
                COUNT(*) FILTER (
                    WHERE current.deleted_at_utc IS NULL
                      AND current.verification_state = 'needs-source-verification')::integer,
                COUNT(*) FILTER (
                    WHERE current.deleted_at_utc IS NULL
                      AND current.verification_state = 'unverified')::integer,
                COUNT(*) FILTER (WHERE current.deleted_at_utc IS NOT NULL)::integer
            FROM current_revision AS current
            LEFT JOIN asset_revision_analysis AS analysis
                ON analysis.asset_revision_id = current.revision_id
               AND analysis.profile_hash = @profile_hash
            LEFT JOIN latest_analysis_job AS latest_job
                ON latest_job.asset_revision_id = current.revision_id;
            """;
}
