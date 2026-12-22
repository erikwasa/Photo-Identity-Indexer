using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

/// <summary>
/// Disposable PostgreSQL with synthetic rows only: no originals, media or
/// embeddings. Verifies the per-card count, the filter and the header total.
/// </summary>
[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresVideoLibraryFacesToReviewTests
{
    private const string Actor = "test-reviewer";

    [Fact]
    public async Task Faces_to_review_count_filter_and_total_follow_latest_decisions()
    {
        await using PostgresTestDatabaseLease testDatabase = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
        await database.InitializeAsync();

        Guid source = Guid.NewGuid(), alice = Guid.NewGuid();
        Guid noBatch = Guid.NewGuid(), twoFaces = Guid.NewGuid(), oneFace = Guid.NewGuid();
        DateTimeOffset now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        await using (NpgsqlConnection db = await database.OpenConnectionAsync())
        await using (NpgsqlCommand seed = db.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO sources(id, kind, root_locator, created_at_utc)
                VALUES (@source, 'local-folder', 'synthetic-faces-to-review', @now);
                INSERT INTO people(id, display_name, created_at_utc)
                VALUES (@alice, 'Alice Example', @now);
                INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
                VALUES (@a1, @source, 'synthetic/none.mp4', 'video', @now),
                       (@a2, @source, 'synthetic/two.mp4', 'video', @now),
                       (@a3, @source, 'synthetic/one.mp4', 'video', @now);
                INSERT INTO asset_revisions(id, asset_id, content_sha256,
                    size_bytes, observed_at_utc, media_type, media_kind)
                VALUES (@none, @a1, repeat('1',64), 100, @now, 'video/mp4', 'video'),
                       (@two, @a2, repeat('2',64), 100, @now - interval '1 hour', 'video/mp4', 'video'),
                       (@one, @a3, repeat('3',64), 100, @now - interval '2 hours', 'video/mp4', 'video');
                INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                    color_transfer, inspected_at_utc, tool_sha256, inspection_profile_id)
                VALUES (@none, 'supported', 'bt709', @now, repeat('f',64), 'synthetic'),
                       (@two, 'supported', 'bt709', @now, repeat('f',64), 'synthetic'),
                       (@one, 'supported', 'bt709', @now, repeat('f',64), 'synthetic');
                """;
            seed.Parameters.AddWithValue("source", source);
            seed.Parameters.AddWithValue("alice", alice);
            seed.Parameters.AddWithValue("a1", Guid.NewGuid());
            seed.Parameters.AddWithValue("a2", Guid.NewGuid());
            seed.Parameters.AddWithValue("a3", Guid.NewGuid());
            seed.Parameters.AddWithValue("none", noBatch);
            seed.Parameters.AddWithValue("two", twoFaces);
            seed.Parameters.AddWithValue("one", oneFace);
            seed.Parameters.AddWithValue("now", now);
            await seed.ExecuteNonQueryAsync();
        }

        var faces = new PostgresVideoFaceReviewRepository(database, TimeProvider.System);
        await faces.PublishAsync(Batch(AssetRevisionId.From(twoFaces), '2', alice, faceCount: 2));
        await faces.PublishAsync(Batch(AssetRevisionId.From(oneFace), '3', alice, faceCount: 1));
        var library = new PostgresVideoLibraryRepository(database);

        // No batch → 0; unreviewed batch → every face counts.
        Assert.Equal("0,2,1", await CountsAsync(library, noBatch, twoFaces, oneFace));
        Assert.Equal(new[] { twoFaces, oneFace }, await FilteredAsync(library)); // Library order: newest first.
        Assert.Equal(2, (await library.GetCoverageAsync()).VideosWithFacesToReview);

        // Fully reviewed batch leaves the filter and the total.
        Guid single = Guid.Parse((await faces.GetCurrentAsync(AssetRevisionId.From(oneFace)))!
            .Observations[0].Id);
        await faces.RecordDecisionAsync(AssetRevisionId.From(oneFace), single, "cannot-tell", null, Actor);
        Assert.Equal("0,2,0", await CountsAsync(library, noBatch, twoFaces, oneFace));
        Assert.Equal(new[] { twoFaces }, await FilteredAsync(library));
        Assert.Equal(1, (await library.GetCoverageAsync()).VideosWithFacesToReview);

        Guid[] pair = (await faces.GetCurrentAsync(AssetRevisionId.From(twoFaces)))!
            .Observations.Select(face => Guid.Parse(face.Id)).ToArray();
        await faces.RecordDecisionAsync(AssetRevisionId.From(twoFaces), pair[0], "unknown", null, Actor);
        Assert.Equal("1", await CountsAsync(library, twoFaces));
        await faces.RecordDecisionAsync(AssetRevisionId.From(twoFaces), pair[1], "not-face", null, Actor);
        await faces.RecordDecisionAsync(AssetRevisionId.From(twoFaces), pair[1], "cannot-tell", null, Actor);
        Assert.Equal("0,0,0", await CountsAsync(library, noBatch, twoFaces, oneFace));
        Assert.Empty(await FilteredAsync(library));
        Assert.Equal(0, (await library.GetCoverageAsync()).VideosWithFacesToReview);

        // A cleared decision returns the face to "to review".
        await faces.RecordDecisionAsync(AssetRevisionId.From(twoFaces), pair[1], "clear", null, Actor);
        Assert.Equal("0,1,0", await CountsAsync(library, noBatch, twoFaces, oneFace));
        Assert.Equal(new[] { twoFaces }, await FilteredAsync(library));
        Assert.Equal(1, (await library.GetCoverageAsync()).VideosWithFacesToReview);

        // The filter composes with the playable-only filter (no proxies here).
        Assert.Empty((await library.ListAsync(0, 24, playableOnly: true, facesToReviewOnly: true)).Items);
    }

    [Fact]
    public async Task Next_video_follows_library_order_wraps_round_and_ends_when_none_are_left()
    {
        await using PostgresTestDatabaseLease testDatabase = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
        await database.InitializeAsync();
        Guid source = Guid.NewGuid(), person = Guid.NewGuid();
        // Newest first: 0 has no faces, 1-4 have one face each.
        Guid[] videos = [.. Enumerable.Range(0, 5).Select(_ => Guid.NewGuid())];
        await using (NpgsqlConnection db = await database.OpenConnectionAsync())
        await using (NpgsqlCommand seed = db.CreateCommand())
        {
            seed.CommandText = """
                INSERT INTO sources(id, kind, root_locator, created_at_utc)
                VALUES (@source, 'local-folder', 'synthetic-next-video', now());
                INSERT INTO people(id, display_name, created_at_utc) VALUES (@person, 'Alice Example', now());
                INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
                SELECT video, @source, 'synthetic/' || n || '.mp4', 'video', now()
                FROM unnest(@videos) WITH ORDINALITY AS listed(video, n);
                INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes, observed_at_utc, media_type, media_kind)
                SELECT video, video, repeat((n - 1)::text, 64), 100, now() - n * interval '1 hour', 'video/mp4', 'video'
                FROM unnest(@videos) WITH ORDINALITY AS listed(video, n);
                INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                    color_transfer, inspected_at_utc, tool_sha256, inspection_profile_id)
                SELECT video, 'supported', 'bt709', now(), repeat('f', 64), 'synthetic' FROM unnest(@videos) AS video;
                """;
            seed.Parameters.AddWithValue("source", source);
            seed.Parameters.AddWithValue("person", person);
            seed.Parameters.AddWithValue("videos", videos);
            await seed.ExecuteNonQueryAsync();
        }
        var faces = new PostgresVideoFaceReviewRepository(database, TimeProvider.System);
        for (int i = 1; i < videos.Length; i++)
            await faces.PublishAsync(Batch(AssetRevisionId.From(videos[i]), (char)('0' + i), person, faceCount: 1));
        var library = new PostgresVideoLibraryRepository(database);
        async Task<int?> NextAsync(Guid after) =>
            await library.NextWithFacesToReviewAsync(AssetRevisionId.From(after)) is { } next
                ? Array.IndexOf(videos, next.Value) : null;
        async Task ReviewAsync(int video) => await faces.RecordDecisionAsync(AssetRevisionId.From(videos[video]),
            Guid.Parse((await faces.GetCurrentAsync(AssetRevisionId.From(videos[video])))!.Observations[0].Id),
            "unknown", null, Actor);

        async Task<int?> NextListedAsync(Guid after, bool playable = false, bool withFaces = false) =>
            await library.NextAsync(AssetRevisionId.From(after), playable, withFaces) is { } next
                ? Array.IndexOf(videos, next.Value) : null;

        // The details page's Next video (#1069): list order and filters, no wrapping.
        Assert.Equal(1, await NextListedAsync(videos[0]));
        Assert.Equal(4, await NextListedAsync(videos[3]));
        Assert.Null(await NextListedAsync(videos[4]));
        Assert.Null(await NextListedAsync(Guid.NewGuid()));
        Assert.Null(await NextListedAsync(videos[0], playable: true)); // no video here is playable
        await using (NpgsqlConnection db = await database.OpenConnectionAsync())
        await using (NpgsqlCommand proxies = db.CreateCommand())
        {
            proxies.CommandText = PlayableSql;
            proxies.Parameters.AddWithValue("videos", new[] { videos[0], videos[2] });
            await proxies.ExecuteNonQueryAsync();
        }
        Assert.Equal(2, await NextListedAsync(videos[0], playable: true));
        Assert.Equal(2, await NextListedAsync(videos[1], playable: true)); // itself not in the filter
        Assert.Null(await NextListedAsync(videos[2], playable: true));

        Assert.Equal(1, await NextAsync(videos[0]));
        Assert.Equal(2, await NextAsync(videos[1]));
        Assert.Equal(1, await NextAsync(videos[4]));     // wraps round
        Assert.Equal(1, await NextAsync(Guid.NewGuid())); // a video no longer listed: from the start

        await ReviewAsync(2);
        Assert.Equal(3, await NextAsync(videos[1]));
        Assert.Equal(3, await NextAsync(videos[2]));     // from the video just finished
        Assert.Equal(2, await NextListedAsync(videos[1]));
        Assert.Equal(3, await NextListedAsync(videos[1], withFaces: true));
        await new PostgresSourceCopyExclusionRepository(database).ExcludeAsync(
            SourceId.From(source), "synthetic/4.mp4", DateTimeOffset.UtcNow); // videos[3]
        Assert.Equal(4, await NextAsync(videos[1]));

        await ReviewAsync(4);
        Assert.Null(await NextAsync(videos[1]));         // only the current one is left
        Assert.Equal(1, await NextAsync(videos[4]));
        await ReviewAsync(1);
        Assert.Null(await NextAsync(videos[4]));
    }

    private const string PlayableSql = """
        INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
            derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
            reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
        SELECT video, video, md5(video::text) || md5(video::text), 'PlayableProxy', 'wi0188-v1',
               'wi0210-rec709-fullrange-720p-production-v1', repeat('f', 64), 100, 100, 0,
               'succeeded', 1, now() FROM unnest(@videos) AS video;
        INSERT INTO video_published_derivatives(job_id, asset_revision_id,
            artifact_relative_path, content_sha256, encoded_bytes, created_at_utc)
        SELECT video, video, 'video-derivatives/' || replace(video::text, '-', '') || '/' ||
               replace(video::text, '-', '') || '.mp4', repeat('a', 64), 100, now()
        FROM unnest(@videos) AS video;
        """;

    private static VideoFaceEvidencePublication Batch(
        AssetRevisionId revision, char sha, Guid person, int faceCount) =>
        new(revision, new string(sha, 64),
            "wi0155-production-face-evidence-v1", "yunet-2023mar-fp32",
            new string('b', 64), "sface-2021dec-fp32",
            new string('c', 64), "sface-five-point-v1",
            Enumerable.Range(0, faceCount).Select(frame =>
                new VideoFaceProposedObservation(frame, 1000L * (frame + 1), 0,
                    1920, 1080, .25, .1, .04, .08, [new(person, .8)])).ToArray());

    private static async Task<string> CountsAsync(
        PostgresVideoLibraryRepository library, params Guid[] revisions)
    {
        VideoLibraryPage page = await library.ListAsync(0, 24, playableOnly: false);
        return string.Join(",", revisions.Select(id => Assert.Single(page.Items,
            item => item.RevisionId.Value == id).FacesToReview));
    }

    private static async Task<Guid[]> FilteredAsync(PostgresVideoLibraryRepository library) =>
        (await library.ListAsync(0, 24, playableOnly: false, facesToReviewOnly: true))
            .Items.Select(item => item.RevisionId.Value).ToArray();
}
