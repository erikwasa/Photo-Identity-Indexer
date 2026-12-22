using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

/// <summary>#1033 background enrichment queue on synthetic rows only.</summary>
[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresVideoEnrichmentRepositoryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    // 0 ready (online-only original), 1 ready without faces (#1067), 2 deleted, 3 excluded,
    // 4 no playable copy, 5 poster + manual place done, 6 superseded by a newer revision.
    private const int Ready = 0, NoFaces = 1, Done = 5, Stale = 6;

    [Fact]
    public async Task Candidates_are_current_videos_with_a_playable_copy_whatever_the_original_or_faces()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        await database.InitializeAsync();
        (_, Guid[] revisions) = await SeedAsync(database);
        var queue = new PostgresVideoEnrichmentRepository(database);

        VideoEnrichmentCandidate? next = await queue.FindNextAsync(Now, poster: true, location: true);
        Assert.Equal(revisions[Ready], next!.RevisionId.Value);
        Assert.Equal("synthetic/0.mp4", next.RelativePath);
        Assert.True(next.PosterDue && next.LocationDue);

        // Only the configured steps are offered.
        next = await queue.FindNextAsync(Now, poster: false, location: true);
        Assert.Equal((false, true), (next!.PosterDue, next.LocationDue));
        Assert.Null(await queue.FindNextAsync(Now, poster: false, location: false));
        Assert.Equal(new VideoEnrichmentCounts(2, 0), await queue.CountAsync(Now, true, true));

        // Nothing else is ever offered, so it can't be enriched by mistake.
        await queue.RecordFailureAsync(AssetRevisionId.From(revisions[Ready]), "poster", "timeout", Now);
        await queue.RecordFailureAsync(AssetRevisionId.From(revisions[Ready]), "location", "no-result", Now);
        next = await queue.FindNextAsync(Now, poster: true, location: true, captions: true,
            captionsSkipped: [revisions[Ready]]);
        Assert.Equal(revisions[NoFaces], next!.RevisionId.Value);
        Assert.True(next.PosterDue && next.LocationDue && next.CaptionsDue);
        Assert.Equal(new VideoEnrichmentCounts(1, 1), await queue.CountAsync(Now, true, true));
        await FinishNoFacesAsync(queue, revisions);
        Assert.Null(await queue.FindNextAsync(Now, true, true));
        Assert.Equal(new VideoEnrichmentCounts(0, 2), await queue.CountAsync(Now, true, true));
        await queue.ClearFailureAsync(AssetRevisionId.From(revisions[NoFaces]), "poster");
        await queue.ClearFailureAsync(AssetRevisionId.From(revisions[NoFaces]), "location");

        // Every failure on an eligible video is listed for Retry; a superseded one is not.
        await queue.RecordFailureAsync(AssetRevisionId.From(revisions[Stale]), "poster", "timeout", Now.AddMinutes(5));
        IReadOnlyList<VideoEnrichmentFailure> failures = await queue.ListFailuresAsync(10);
        Assert.Equal(["location", "poster"], failures.Select(failure => failure.Step));
        Assert.All(failures, failure => Assert.Equal(revisions[Ready], failure.RevisionId));
        Assert.Equal(("synthetic/0.mp4", "no-result", 1), (failures[0].RelativePath, failures[0].FailureCode, failures[0].AttemptCount));
        Assert.Single(await queue.ListFailuresAsync(1));
    }

    [Fact]
    public async Task Failures_back_off_for_an_hour_stop_after_three_and_clear_on_retry()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        await database.InitializeAsync();
        (_, Guid[] revisions) = await SeedAsync(database);
        var queue = new PostgresVideoEnrichmentRepository(database);
        AssetRevisionId ready = AssetRevisionId.From(revisions[Ready]);
        await FinishNoFacesAsync(queue, revisions);

        await queue.RecordFailureAsync(ready, "poster", "timeout", Now);
        VideoEnrichmentCandidate? next = await queue.FindNextAsync(Now.AddMinutes(1), true, true);
        // One failed step does not block the other.
        Assert.Equal((false, true), (next!.PosterDue, next.LocationDue));
        Assert.Null(await queue.FindNextAsync(Now.AddMinutes(1), poster: true, location: false));
        Assert.NotNull(await queue.FindNextAsync(Now.AddHours(2), poster: true, location: false));

        await queue.RecordFailureAsync(ready, "poster", "timeout", Now.AddHours(2));
        await queue.RecordFailureAsync(ready, "poster", "invalid-output", Now.AddHours(4));
        Assert.Null(await queue.FindNextAsync(Now.AddDays(30), poster: true, location: false));

        Assert.True(await queue.ClearFailureAsync(ready, "poster"));
        Assert.False(await queue.ClearFailureAsync(ready, "poster"));
        Assert.NotNull(await queue.FindNextAsync(Now.AddHours(4), poster: true, location: false));
        await Assert.ThrowsAsync<ArgumentException>(() => queue.ClearFailureAsync(ready, "faces"));
    }

    [Fact]
    public async Task Failures_show_in_the_step_markers_and_are_purged_on_exclusion()
    {
        await using PostgresTestDatabaseLease lease = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(lease.ConnectionString);
        await database.InitializeAsync();
        (Guid source, Guid[] revisions) = await SeedAsync(database);
        var queue = new PostgresVideoEnrichmentRepository(database);
        AssetRevisionId ready = AssetRevisionId.From(revisions[Ready]);
        await queue.RecordFailureAsync(ready, "poster", "invalid-output", Now);
        await queue.RecordFailureAsync(ready, "location", "lookup-failed", Now);

        IReadOnlyList<VideoProcessingStep>? steps =
            await new PostgresVideoProcessingStatusRepository(database).GetStepsAsync(ready);
        Assert.Equal(("failed", "invalid-output"), Find(steps!, "poster"));
        Assert.Equal(("failed", "lookup-failed"), Find(steps!, "location"));
        // The original is online-only, but captions come from the playable copy, so
        // they are not marked as skipped.
        Assert.Equal(("not-done", (string?)null), Find(steps!, "captions"));

        await new PostgresSourceCopyExclusionRepository(database)
            .ExcludeAsync(SourceId.From(source), "synthetic/0.mp4", Now.AddMinutes(1));
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand count = connection.CreateCommand();
        count.CommandText = "SELECT count(*) FROM video_enrichment_failures;";
        Assert.Equal(0L, await count.ExecuteScalarAsync());
    }

    /// <summary>Leaves only the Ready video due: three failures stop a step for good.</summary>
    private static async Task FinishNoFacesAsync(PostgresVideoEnrichmentRepository queue, Guid[] revisions)
    {
        foreach (string step in new[] { "poster", "location" })
            for (int attempt = 0; attempt < 3; attempt++)
                await queue.RecordFailureAsync(AssetRevisionId.From(revisions[NoFaces]), step, "timeout", Now);
    }

    private static (string State, string? Reason) Find(IReadOnlyList<VideoProcessingStep> steps, string step) =>
        steps.Where(s => s.Step == step).Select(s => (s.State, s.Reason)).Single();

    private static async Task<(Guid Source, Guid[] Revisions)> SeedAsync(PostgresCatalogueDatabase database)
    {
        Guid source = Guid.NewGuid();
        Guid[] assets = [.. Enumerable.Range(0, 7).Select(_ => Guid.NewGuid())];
        Guid[] revisions = [.. Enumerable.Range(0, 7).Select(_ => Guid.NewGuid())];
        Guid newer = Guid.NewGuid();
        await using NpgsqlConnection db = await database.OpenConnectionAsync();
        await using NpgsqlCommand seed = db.CreateCommand();
        seed.CommandText = """
            INSERT INTO sources(id, kind, root_locator, created_at_utc)
            VALUES (@source, 'local-folder', 'synthetic-root', @now);
            INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc, deleted_at_utc)
            SELECT a, @source, 'synthetic/' || (ord - 1) || '.mp4', 'video', @now + ord * interval '1 minute',
                   CASE WHEN ord - 1 = 2 THEN @now + interval '1 hour' END
            FROM unnest(@assets) WITH ORDINALITY AS t(a, ord);
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                observed_at_utc, media_type, media_kind)
            SELECT r, a, repeat(ord::text, 64), 100, @now, 'video/mp4', 'video'
            FROM unnest(@revisions, @assets) WITH ORDINALITY AS t(r, a, ord);
            -- The stale video has a newer revision without any derivative.
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                observed_at_utc, media_type, media_kind)
            VALUES (@newer, @a6, repeat('9', 64), 100, @now + interval '1 day', 'video/mp4', 'video');
            INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                color_transfer, pixel_format, duration_seconds, gps_latitude, gps_longitude,
                inspected_at_utc, tool_sha256, inspection_profile_id)
            SELECT r, 'supported', 'bt709', 'yuv420p', 10, 59.3, 18.1, @now, repeat('e', 64), 'synthetic'
            FROM unnest(@revisions || @newer) AS t(r);
            INSERT INTO archive_asset_availability(asset_id, availability, checked_at_utc)
            VALUES (@a0, 'online-only', @now);
            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
            SELECT gen_random_uuid(), r, md5(r::text) || md5(r::text), 'PlayableProxy', 'wi0188-v1',
                   'wi0210-rec709-fullrange-720p-production-v1', repeat('f', 64), 100, 100, 0,
                   'succeeded', 1, @now
            FROM unnest(@revisions) WITH ORDINALITY AS t(r, ord) WHERE ord - 1 <> 4;
            INSERT INTO video_published_derivatives(job_id, asset_revision_id,
                artifact_relative_path, content_sha256, encoded_bytes, created_at_utc)
            SELECT job.id, job.asset_revision_id,
                   'video-derivatives/' || replace(job.id::text, '-', '') || '/' || repeat('b', 32) || '.mp4',
                   repeat('c', 64), 1000, @now
            FROM video_processing_jobs job;
            INSERT INTO video_face_evidence_batches(id, asset_revision_id, source_sha256,
                payload_sha256, producer_version, detector_model_id, detector_model_hash,
                sface_model_id, sface_model_hash, alignment_protocol, observation_count, created_at_utc)
            SELECT gen_random_uuid(), r, repeat('1', 64), repeat('2', 64), 'synthetic', 'synthetic',
                   repeat('3', 64), 'synthetic', repeat('4', 64), 'synthetic', 0, @now
            FROM unnest(@revisions) WITH ORDINALITY AS t(r, ord) WHERE ord - 1 <> 1;
            INSERT INTO video_still_posters(asset_revision_id, poster_profile_id, tool_sha256,
                poster_sha256, poster_relative_path, encoded_bytes, width, height, generated_at_utc)
            VALUES (@r5, 'wi0211-proxy-still-v1', repeat('d', 64), repeat('d', 64),
                    'video-posters/synthetic.jpg', 10, 64, 36, @now);
            INSERT INTO photo_tags(id, normalized_name, display_name, created_by, created_at_utc)
            VALUES (900101, 'synthetic place', 'Synthetic place', 'test', @now);
            INSERT INTO video_place_actions(asset_revision_id, tag_id, action_kind,
                source_kind, actor, created_at_utc)
            VALUES (@r5, 900101, 'set', 'manual', 'test', @now);
            """;
        seed.Parameters.AddWithValue("source", source);
        seed.Parameters.AddWithValue("assets", assets);
        seed.Parameters.AddWithValue("revisions", revisions);
        seed.Parameters.AddWithValue("newer", newer);
        seed.Parameters.AddWithValue("a0", assets[Ready]);
        seed.Parameters.AddWithValue("a6", assets[Stale]);
        seed.Parameters.AddWithValue("r5", revisions[Done]);
        seed.Parameters.AddWithValue("now", Now);
        await seed.ExecuteNonQueryAsync();
        await new PostgresSourceCopyExclusionRepository(database)
            .ExcludeAsync(SourceId.From(source), "synthetic/3.mp4", Now);
        return (source, revisions);
    }
}
