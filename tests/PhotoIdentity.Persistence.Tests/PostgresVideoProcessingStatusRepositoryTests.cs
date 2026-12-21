using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresVideoProcessingStatusRepositoryTests
{
    [Fact]
    public async Task Reads_stored_processing_facts_for_current_videos_only()
    {
        await using PostgresTestDatabaseLease testDatabase = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
        await database.InitializeAsync();
        Guid source = Guid.NewGuid();
        Guid[] assets = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid())];
        Guid[] revisions = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid())];
        Guid proxyJob = Guid.NewGuid(), frameJob = Guid.NewGuid(), faceJob = Guid.NewGuid();
        DateTimeOffset now = new(2026, 11, 3, 10, 0, 0, TimeSpan.Zero);

        // Generated rows: 0 processed everywhere, 1 online-only with a failed face job,
        // 2 unsupported, 3 never inspected, 4 excluded.
        await using (NpgsqlConnection db = await database.OpenConnectionAsync())
        await using (NpgsqlCommand seed = db.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO sources(id, kind, root_locator, created_at_utc)
                VALUES (@source, 'local-folder', 'synthetic-root', @now);
                INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
                SELECT a, @source, 'synthetic/' || ord || '.mp4', 'video', @now
                FROM unnest(@assets) WITH ORDINALITY AS t(a, ord);
                INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                    observed_at_utc, media_type, media_kind)
                SELECT r, a, repeat(ord::text, 64), 100, @now, 'video/mp4', 'video'
                FROM unnest(@revisions, @assets) WITH ORDINALITY AS t(r, a, ord);
                INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                    unsupported_reason_code, color_transfer, gps_latitude, gps_longitude,
                    inspected_at_utc, tool_sha256, inspection_profile_id)
                VALUES (@r0, 'supported', NULL, 'bt709', 1.5, 2.5, @now, repeat('e',64), 'synthetic'),
                       (@r1, 'supported', NULL, 'bt709', NULL, NULL, @now, repeat('e',64), 'synthetic'),
                       (@r2, 'unsupported', 'probe_failed', NULL, NULL, NULL, @now, repeat('e',64), 'synthetic'),
                       (@r4, 'supported', NULL, 'bt709', NULL, NULL, @now, repeat('e',64), 'synthetic');
                INSERT INTO archive_asset_availability(asset_id, availability, checked_at_utc)
                VALUES (@a1, 'online-only', @now);
                INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                    derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                    reserved_temporary_bytes, requested_frames, status, attempt_count,
                    completed_at_utc, failure_code)
                VALUES (@proxy_job, @r0, repeat('1',64), 'PlayableProxy', 'wi0188-v1',
                        'wi0210-rec709-fullrange-720p-production-v1', repeat('f',64), 100, 100, 0,
                        'succeeded', 1, @now, NULL),
                       (@frame_job, @r0, repeat('2',64), 'FrameEvidence', 'synthetic',
                        'synthetic', repeat('f',64), 100, 100, 4, 'succeeded', 1, @now, NULL),
                       (@face_job, @r1, repeat('3',64), 'FaceEvidence', 'synthetic',
                        'synthetic', repeat('f',64), 100, 100, 4, 'failed', 3, @now, 'attempt-limit');
                INSERT INTO video_published_derivatives(job_id, asset_revision_id,
                    artifact_relative_path, content_sha256, encoded_bytes, created_at_utc)
                VALUES (@proxy_job, @r0, 'video-derivatives/' || repeat('a',32) || '/' || repeat('b',32) || '.mp4',
                        repeat('c',64), 10, @now + interval '1 hour');
                INSERT INTO video_still_posters(asset_revision_id, poster_profile_id, tool_sha256,
                    poster_sha256, poster_relative_path, encoded_bytes, width, height, generated_at_utc)
                VALUES (@r0, 'wi0211-proxy-still-v1', repeat('d',64), repeat('d',64),
                        'video-posters/synthetic.jpg', 10, 64, 36, @now + interval '2 hours');
                INSERT INTO video_face_evidence_batches(id, asset_revision_id, source_sha256,
                    payload_sha256, producer_version, detector_model_id, detector_model_hash,
                    sface_model_id, sface_model_hash, alignment_protocol, observation_count, created_at_utc)
                VALUES (gen_random_uuid(), @r0, repeat('1',64), repeat('2',64), 'synthetic', 'synthetic',
                        repeat('3',64), 'synthetic', repeat('4',64), 'synthetic', 0, @now + interval '3 hours');
                INSERT INTO video_frame_evidence_batches(job_id, asset_revision_id,
                    sampling_policy_version, extraction_profile_version, clip_model_id,
                    clip_model_sha256, clip_preprocessing_version, caption_model_id,
                    caption_model_sha256, caption_prompt_version, frame_count,
                    embedding_dimensions, published_at_utc, description, combine_prompt_version)
                VALUES (@frame_job, @r0, 'synthetic', 'synthetic', 'synthetic', repeat('5',64),
                        'synthetic', 'synthetic', repeat('6',64), 'synthetic', 1, 4,
                        @now + interval '4 hours', 'A synthetic description.', 'synthetic');
                INSERT INTO photo_tags(id, normalized_name, display_name, created_by, created_at_utc)
                VALUES (900001, 'synthetic place', 'Synthetic place', 'test', @now);
                INSERT INTO video_place_actions(asset_revision_id, tag_id, action_kind,
                    source_kind, actor, created_at_utc)
                VALUES (@r0, 900001, 'set', 'manual', 'test', @now + interval '5 hours');
                """;
            seed.Parameters.AddWithValue("source", source);
            seed.Parameters.AddWithValue("assets", assets);
            seed.Parameters.AddWithValue("revisions", revisions);
            seed.Parameters.AddWithValue("a1", assets[1]);
            for (int i = 0; i < revisions.Length; i++)
                seed.Parameters.AddWithValue("r" + i, revisions[i]);
            seed.Parameters.AddWithValue("proxy_job", proxyJob);
            seed.Parameters.AddWithValue("frame_job", frameJob);
            seed.Parameters.AddWithValue("face_job", faceJob);
            seed.Parameters.AddWithValue("now", now);
            await seed.ExecuteNonQueryAsync();
        }
        await new PostgresSourceCopyExclusionRepository(database)
            .ExcludeAsync(SourceId.From(source), "synthetic/5.mp4", now.AddMinutes(1));

        var repository = new PostgresVideoProcessingStatusRepository(database);
        IReadOnlyDictionary<Guid, VideoProcessingFacts> facts = await repository.ReadAsync(
            [.. revisions.Select(AssetRevisionId.From), AssetRevisionId.From(Guid.NewGuid())]);

        Assert.Equal(4, facts.Count);
        Assert.False(facts.ContainsKey(revisions[4]));

        VideoProcessingFacts done = facts[revisions[0]];
        Assert.Equal(now, done.AddedAtUtc);
        Assert.Equal(now.AddHours(1), done.PlayableAtUtc);
        Assert.Equal(now.AddHours(2), done.PosterAtUtc);
        Assert.Equal((now.AddHours(3), 0), (done.FacesAtUtc!.Value, done.FaceCount!.Value));
        Assert.Equal(now.AddHours(4), done.CaptionsAtUtc);
        Assert.Equal((now.AddHours(5), "manual"), (done.PlaceAtUtc!.Value, done.PlaceSource));
        Assert.True(done.HasGps);
        Assert.All(VideoProcessingSteps.Build(done), step => Assert.Equal("done", step.State));

        IReadOnlyList<VideoProcessingStep> online = VideoProcessingSteps.Build(facts[revisions[1]]);
        Assert.Equal(("failed", "attempt-limit"),
            online.Where(s => s.Step == "faces").Select(s => (s.State, s.Reason)).Single());
        Assert.Equal(("skipped", "online-only"),
            online.Where(s => s.Step == "playable").Select(s => (s.State, s.Reason)).Single());
        Assert.Equal(("skipped", "no-gps"),
            online.Where(s => s.Step == "location").Select(s => (s.State, s.Reason)).Single());

        Assert.Equal(("unsupported", "probe_failed"),
            (facts[revisions[2]].InspectionStatus, facts[revisions[2]].UnsupportedReasonCode));
        Assert.Null(facts[revisions[3]].InspectionStatus);

        IReadOnlyList<VideoProcessingStep>? single = await repository.GetStepsAsync(
            AssetRevisionId.From(revisions[3]));
        Assert.Equal("not-done", Assert.Single(single!, s => s.Step == "inspected").State);
        Assert.Null(await repository.GetStepsAsync(AssetRevisionId.From(revisions[4])));
    }
}
