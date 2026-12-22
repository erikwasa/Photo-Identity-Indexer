using Npgsql;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

/// <summary>
/// #1031: the Archive Items drill-down and Folder status include videos. Video "analysis" is the
/// work that needs the original locally: inspection, playable copy and faces.
/// </summary>
[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresArchiveVideoItemsTests
{
    // Generated, synthetic keys in one mixed folder, plus one photo outside it.
    private static readonly (string Key, string Analysis)[] ExpectedVideos =
    [
        ("mix/v0-analysed.mp4", "analysed"),
        ("mix/v1-unsupported.mp4", "analysed"),
        ("mix/v2-not-sdr.mp4", "analysed"),
        ("mix/v3-failed.mp4", "failed"),
        ("mix/v4-pending.mp4", "pending"),
        ("mix/v5-online-only.mp4", "pending"),
        ("mix/v6-needs-verification.mp4", "not-ready"),
        ("mix/v7-missing.mp4", "missing"),
    ];

    // #1067: the same colour rules, playable presets and limits as the video step.
    private static readonly (string Key, string Analysis)[] ExpectedColourAndLimits =
    [
        ("colour/c0-hlg-no-playable.mp4", "pending"),
        ("colour/c1-hlg-no-faces.mp4", "pending"),
        ("colour/c2-hlg-done.mp4", "analysed"),
        ("colour/c3-unmarked-8bit.mp4", "pending"),
        ("colour/c4-unmarked-10bit.mp4", "analysed"),
        ("colour/c5-pq.mp4", "analysed"),
        ("colour/c6-too-large-uninspected.mp4", "analysed"),
        ("colour/c7-too-large.mp4", "analysed"),
    ];

    [Fact]
    public async Task Analysis_uses_the_video_steps_colour_rules_presets_and_limits()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        Assert.Null((await database.TryInitializeAsync()).Error);
        SourceId source = SourceId.New();
        DateTimeOffset now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
        await using (NpgsqlCommand seed = connection.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO sources(id, kind, root_locator, created_at_utc)
                VALUES (@source, 'local-folder', 'synthetic-root', @now);
                INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
                SELECT gen_random_uuid(), @source, k, 'video', @now FROM unnest(@keys) AS t(k);
                INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                    observed_at_utc, media_type, media_kind)
                SELECT gen_random_uuid(), id, md5(source_key) || md5(source_key),
                    CASE WHEN source_key LIKE '%too-large%' THEN 268435457 ELSE 100 END,
                    @now, 'video/mp4', 'video' FROM assets;
                CREATE TEMP TABLE clip ON COMMIT PRESERVE ROWS AS
                SELECT revision.id, substring(asset.source_key from 'c[0-9]') AS name
                FROM assets asset JOIN asset_revisions revision ON revision.asset_id = asset.id;
                INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                    color_transfer, pixel_format, inspected_at_utc, tool_sha256, inspection_profile_id)
                SELECT id, 'supported',
                    CASE WHEN name IN ('c0','c1','c2') THEN 'arib-std-b67'
                         WHEN name = 'c5' THEN 'smpte2084' WHEN name = 'c7' THEN 'bt709' END,
                    CASE WHEN name IN ('c3','c7') THEN 'yuv420p' ELSE 'yuv420p10le' END,
                    @now, repeat('e', 64), 'synthetic'
                FROM clip WHERE name <> 'c6';
                INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                    derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                    reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
                SELECT gen_random_uuid(), id, md5(name) || md5(name), 'PlayableProxy', 'wi0188-v1',
                    @hlg, repeat('f', 64), 100, 100, 0, 'succeeded', 1, @now
                FROM clip WHERE name IN ('c1', 'c2');
                INSERT INTO video_published_derivatives(job_id, asset_revision_id,
                    artifact_relative_path, content_sha256, encoded_bytes, created_at_utc)
                SELECT id, asset_revision_id, 'video-derivatives/' || replace(id::text, '-', '') ||
                    '/' || repeat('b', 32) || '.mp4', repeat('c', 64), 10, @now
                FROM video_processing_jobs;
                INSERT INTO video_face_evidence_batches(id, asset_revision_id, source_sha256,
                    payload_sha256, producer_version, detector_model_id, detector_model_hash,
                    sface_model_id, sface_model_hash, alignment_protocol, observation_count, created_at_utc)
                SELECT gen_random_uuid(), id, repeat('1', 64), repeat('2', 64), 'synthetic', 'synthetic',
                    repeat('3', 64), 'synthetic', repeat('4', 64), 'synthetic', 0, @now
                FROM clip WHERE name = 'c2';
                """;
            seed.Parameters.AddWithValue("source", source.Value);
            seed.Parameters.AddWithValue("now", now);
            seed.Parameters.AddWithValue("keys", ExpectedColourAndLimits.Select(video => video.Key).ToArray());
            seed.Parameters.AddWithValue("hlg", "wi1037-hlg-tonemap-sdr-720p-v1");
            await seed.ExecuteNonQueryAsync();
        }

        CatalogueArchiveItemPage page = await new PostgresArchiveStatusRepository(database).GetItemsAsync(
            source, "colour", new Sha256Digest(new string('a', 64)), "unknown", "all", "all", 0, 50, "video");
        Assert.Equal(ExpectedColourAndLimits, page.Items.Select(item => (item.RelativePath, item.AnalysisState)));
        // Nothing recorded their availability, so they are unknown, not local.
        Assert.All(page.Items, item => Assert.Equal("unknown", item.Availability));
    }

    [Fact]
    public async Task Items_and_status_include_videos_with_type_filter()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        Assert.Null((await database.TryInitializeAsync()).Error);
        SourceId sourceId = SourceId.New();
        Sha256Digest profile = new(new string('a', 64));
        DateTimeOffset now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        await SeedAsync(database, sourceId.Value, now);
        await new PostgresSourceCopyExclusionRepository(database)
            .ExcludeAsync(sourceId, "mix/v8-excluded.mp4", now.AddMinutes(1));
        PostgresArchiveStatusRepository repository = new(database);

        Task<CatalogueArchiveItemPage> Items(string type, string analysis = "all", int offset = 0, int limit = 50) =>
            repository.GetItemsAsync(sourceId, "mix", profile, "all", "all", analysis, offset, limit, type);

        // Every video state, excluded video hidden, photos left out.
        CatalogueArchiveItemPage videos = await Items("video");
        Assert.Equal(ExpectedVideos, videos.Items.Select(item => (item.RelativePath, item.AnalysisState)));
        Assert.All(videos.Items, item => Assert.Equal("video", item.MediaKind));
        Assert.Equal(ExpectedVideos.Length, videos.Total);
        Assert.Equal("playable: attempt-limit",
            Assert.Single(videos.Items, item => item.AnalysisState == "failed").LastError);

        // Type = Photos is the photo rows of the mixed list, unchanged, in the same order.
        CatalogueArchiveItemPage all = await Items("all");
        CatalogueArchiveItemPage photos = await Items("photo");
        Assert.Equal(all.Items.Where(item => item.MediaKind == "photo"), photos.Items);
        Assert.Equal(["mix/p0.jpg", "mix/p1.jpg"], photos.Items.Select(item => item.RelativePath));
        Assert.All(photos.Items, item => Assert.Equal("pending", item.AnalysisState));
        Assert.Equal(10, all.Total);
        Assert.DoesNotContain(all.Items, item => item.RelativePath.Contains("excluded", StringComparison.Ordinal));

        // Type filter with paging.
        List<string> paged = [];
        for (int offset = 0; offset < ExpectedVideos.Length; offset += 3)
        {
            CatalogueArchiveItemPage page = await Items("video", offset: offset, limit: 3);
            Assert.Equal(ExpectedVideos.Length, page.Total);
            Assert.Equal(Math.Min(3, ExpectedVideos.Length - offset), page.Items.Count);
            paged.AddRange(page.Items.Select(item => item.RelativePath));
        }
        Assert.Equal(ExpectedVideos.Select(video => video.Key), paged);

        // Type combines with analysis; the missing path lists the deleted video.
        Assert.Equal(["mix/p0.jpg", "mix/p1.jpg", "mix/v4-pending.mp4", "mix/v5-online-only.mp4"],
            (await Items("all", "pending")).Items.Select(item => item.RelativePath));
        Assert.Equal("mix/v7-missing.mp4", Assert.Single((await Items("all", "missing")).Items).RelativePath);
        Assert.Empty((await Items("photo", "missing")).Items);

        // Folder status: photos and videos counted apart, states counted across both kinds.
        CatalogueArchiveFolderStatus status = Assert.Single(
            (await repository.GetStatusAsync(sourceId, ["mix"], profile)).Folders);
        Assert.Equal((2, 7), (status.CurrentImages, status.CurrentVideos));
        Assert.Equal(3, status.AnalysedImages);
        Assert.Equal(4, status.PendingImages);
        Assert.Equal(1, status.FailedImages);
        Assert.Equal(1, status.NeedsSourceVerificationImages);
        Assert.Equal(1, status.OnlineOnlyImages);
        Assert.Equal(1, status.MissingImages);
    }

    private static async Task SeedAsync(PostgresCatalogueDatabase database, Guid source, DateTimeOffset now)
    {
        string[] videoKeys = [.. ExpectedVideos.Select(video => video.Key), "mix/v8-excluded.mp4"];
        Guid[] videoAssets = [.. videoKeys.Select(_ => Guid.NewGuid())];
        Guid[] videoRevisions = [.. videoKeys.Select(_ => Guid.NewGuid())];
        Guid proxyJob = Guid.NewGuid(), failedJob = Guid.NewGuid();

        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO sources(id, kind, root_locator, created_at_utc)
            VALUES (@source, 'local-folder', 'synthetic-root', @now);
            INSERT INTO assets(id, source_id, source_key, created_at_utc)
            VALUES (gen_random_uuid(), @source, 'mix/p0.jpg', @now),
                   (gen_random_uuid(), @source, 'mix/p1.jpg', @now),
                   (gen_random_uuid(), @source, 'other/p2.jpg', @now);
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes, observed_at_utc, media_type)
            SELECT gen_random_uuid(), asset.id, md5(asset.source_key) || md5(asset.source_key), 10, @now, 'image/jpeg'
            FROM assets AS asset WHERE asset.media_kind = 'photo';

            INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc, deleted_at_utc)
            SELECT a, @source, k, 'video', @now, CASE WHEN k = 'mix/v7-missing.mp4' THEN @now END
            FROM unnest(@assets, @keys) AS t(a, k);
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes, observed_at_utc, media_type, media_kind)
            SELECT r, a, md5(r::text) || md5(a::text), 100, @now, 'video/mp4', 'video'
            FROM unnest(@revisions, @assets) AS t(r, a);

            INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                unsupported_reason_code, color_transfer, inspected_at_utc, tool_sha256, inspection_profile_id)
            VALUES (@r0, 'supported', NULL, 'bt709', @now, repeat('e',64), 'synthetic'),
                   (@r1, 'unsupported', 'probe_failed', NULL, @now, repeat('e',64), 'synthetic'),
                   (@r2, 'supported', NULL, 'smpte2084', @now, repeat('e',64), 'synthetic'),
                   (@r3, 'supported', NULL, 'bt709', @now, repeat('e',64), 'synthetic'),
                   (@r4, 'supported', NULL, 'bt709', @now, repeat('e',64), 'synthetic'),
                   (@r8, 'supported', NULL, 'bt709', @now, repeat('e',64), 'synthetic');
            INSERT INTO archive_asset_availability(asset_id, availability, checked_at_utc)
            VALUES (@a5, 'online-only', @now);
            INSERT INTO archive_source_observations(asset_id, observed_size_bytes, observed_last_write_utc,
                observed_media_type, observed_at_utc, verification_state)
            VALUES (@a6, 100, @now, 'video/mp4', @now, 'needs-source-verification');

            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count,
                completed_at_utc, failure_code)
            VALUES (@proxy_job, @r0, repeat('1',64), 'PlayableProxy', 'wi0188-v1',
                    'wi0210-rec709-fullrange-720p-production-v1', repeat('f',64), 100, 100, 0,
                    'succeeded', 1, @now, NULL),
                   (@failed_job, @r3, repeat('2',64), 'PlayableProxy', 'wi0188-v1',
                    'wi0210-rec709-fullrange-720p-production-v1', repeat('f',64), 100, 100, 0,
                    'failed', 3, @now, 'attempt-limit');
            INSERT INTO video_published_derivatives(job_id, asset_revision_id,
                artifact_relative_path, content_sha256, encoded_bytes, created_at_utc)
            VALUES (@proxy_job, @r0, 'video-derivatives/' || repeat('a',32) || '/' || repeat('b',32) || '.mp4',
                    repeat('c',64), 10, @now);
            INSERT INTO video_face_evidence_batches(id, asset_revision_id, source_sha256,
                payload_sha256, producer_version, detector_model_id, detector_model_hash,
                sface_model_id, sface_model_hash, alignment_protocol, observation_count, created_at_utc)
            VALUES (gen_random_uuid(), @r0, repeat('1',64), repeat('2',64), 'synthetic', 'synthetic',
                    repeat('3',64), 'synthetic', repeat('4',64), 'synthetic', 0, @now);
            """;
        seed.Parameters.AddWithValue("source", source);
        seed.Parameters.AddWithValue("now", now);
        seed.Parameters.AddWithValue("assets", videoAssets);
        seed.Parameters.AddWithValue("keys", videoKeys);
        seed.Parameters.AddWithValue("revisions", videoRevisions);
        seed.Parameters.AddWithValue("a5", videoAssets[5]);
        seed.Parameters.AddWithValue("a6", videoAssets[6]);
        foreach (int index in new[] { 0, 1, 2, 3, 4, 8 })
        {
            seed.Parameters.AddWithValue("r" + index, videoRevisions[index]);
        }
        seed.Parameters.AddWithValue("proxy_job", proxyJob);
        seed.Parameters.AddWithValue("failed_job", failedJob);
        await seed.ExecuteNonQueryAsync();
    }
}
