using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresVideoProcessingQueueInspectorTests
{
    [Fact]
    public async Task Recent_videos_have_one_row_per_video_running_first_then_latest_activity()
    {
        await using PostgresTestDatabaseLease testDatabase = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
        await database.InitializeAsync();
        Guid source = Guid.NewGuid();
        Guid[] assets = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid())];
        Guid[] revisions = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid())];
        Guid failedJob = Guid.NewGuid(), runningJob = Guid.NewGuid(), latestJob = Guid.NewGuid();
        DateTimeOffset now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        // Generated rows: video 0 has three jobs (a failed one, then a later success), 1 is running with the oldest
        // activity, 2 is excluded, 3 is deleted, 4 has the newest finished job.
        await using (NpgsqlConnection db = await database.OpenConnectionAsync())
        await using (NpgsqlCommand seed = db.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO sources(id, kind, root_locator, created_at_utc)
                VALUES (@source, 'local-folder', 'synthetic-root', @now);
                INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
                SELECT a, @source, 'synthetic/' || ord || '.mp4', 'video', @now
                FROM unnest(@assets) WITH ORDINALITY AS t(a, ord);
                UPDATE assets SET deleted_at_utc = @now WHERE id = @a3;
                INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                    observed_at_utc, media_type, media_kind)
                SELECT r, a, repeat(ord::text, 64), 100, @now, 'video/mp4', 'video'
                FROM unnest(@revisions, @assets) WITH ORDINALITY AS t(r, a, ord);
                INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                    color_transfer, inspected_at_utc, tool_sha256, inspection_profile_id)
                SELECT r, 'supported', 'bt709', @now, repeat('e',64), 'synthetic'
                FROM unnest(@revisions) AS t(r);
                INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                    derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                    reserved_temporary_bytes, requested_frames, status, attempt_count,
                    progress_percent, updated_at_utc, completed_at_utc, failure_code,
                    lease_token, leased_until_utc)
                VALUES
                    (gen_random_uuid(), @r0, repeat('1',64), 'PlayableProxy', 'synthetic', 'synthetic',
                     repeat('f',64), 100, 100, 0, 'succeeded', 1, 100, @now + interval '1 minute',
                     @now, NULL, NULL, NULL),
                    (@failed_job, @r0, repeat('2',64), 'FaceEvidence', 'synthetic', 'synthetic',
                     repeat('f',64), 100, 100, 4, 'failed', 3, 0, @now + interval '2 minutes',
                     @now, 'attempt-limit', NULL, NULL),
                    (gen_random_uuid(), @r0, repeat('3',64), 'FrameEvidence', 'synthetic', 'synthetic',
                     repeat('f',64), 100, 100, 4, 'succeeded', 1, 100, @now + interval '3 minutes',
                     @now, NULL, NULL, NULL),
                    (@running_job, @r1, repeat('4',64), 'PlayableProxy', 'synthetic', 'synthetic',
                     repeat('f',64), 100, 100, 0, 'running', 1, 40, @now,
                     NULL, NULL, gen_random_uuid(), @now + interval '1 hour'),
                    (gen_random_uuid(), @r2, repeat('5',64), 'PlayableProxy', 'synthetic', 'synthetic',
                     repeat('f',64), 100, 100, 0, 'succeeded', 1, 100, @now + interval '9 minutes',
                     @now, NULL, NULL, NULL),
                    (gen_random_uuid(), @r3, repeat('6',64), 'PlayableProxy', 'synthetic', 'synthetic',
                     repeat('f',64), 100, 100, 0, 'succeeded', 1, 100, @now + interval '9 minutes',
                     @now, NULL, NULL, NULL),
                    (@latest_job, @r4, repeat('7',64), 'PlayableProxy', 'synthetic', 'synthetic',
                     repeat('f',64), 100, 100, 0, 'succeeded', 1, 100, @now + interval '5 minutes',
                     @now, NULL, NULL, NULL);
                """;
            seed.Parameters.AddWithValue("source", source);
            seed.Parameters.AddWithValue("assets", assets);
            seed.Parameters.AddWithValue("revisions", revisions);
            seed.Parameters.AddWithValue("a3", assets[3]);
            for (int i = 0; i < revisions.Length; i++)
                seed.Parameters.AddWithValue("r" + i, revisions[i]);
            seed.Parameters.AddWithValue("failed_job", failedJob);
            seed.Parameters.AddWithValue("running_job", runningJob);
            seed.Parameters.AddWithValue("latest_job", latestJob);
            seed.Parameters.AddWithValue("now", now);
            await seed.ExecuteNonQueryAsync();
        }
        await new PostgresSourceCopyExclusionRepository(database)
            .ExcludeAsync(SourceId.From(source), "synthetic/3.mp4", now.AddMinutes(1));

        var inspector = new PostgresVideoProcessingQueueInspector(database);
        IReadOnlyList<VideoRecentActivityRow> rows = await inspector.ListRecentVideosAsync(11);

        Assert.Equal([revisions[1], revisions[4], revisions[0]], rows.Select(row => row.RevisionId));
        Assert.Equal(("synthetic/2.mp4", runningJob, "running", 40),
            (rows[0].RelativePath, rows[0].JobId, rows[0].Status, rows[0].ProgressPercent));
        Assert.Equal((latestJob, "succeeded"), (rows[1].JobId, rows[1].Status));
        Assert.Equal(("synthetic/1.mp4", failedJob, "failed", "attempt-limit", now.AddMinutes(3)),
            (rows[2].RelativePath, rows[2].JobId, rows[2].Status, rows[2].FailureCode, rows[2].LastActivityUtc));

        Assert.Equal([revisions[1]], (await inspector.ListRecentVideosAsync(1)).Select(row => row.RevisionId));
    }
}
