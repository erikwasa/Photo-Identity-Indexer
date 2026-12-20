using System.Security.Cryptography;
using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

[Trait("Category", PostgresTestContainer.Category)]
public sealed class PostgresVideoLibraryRepositoryTests
{
    [Fact]
    public async Task Coverage_counts_each_skip_reason_once_from_stored_rows()
    {
        await using PostgresTestDatabaseLease testDatabase = await PostgresTestContainer.CreateDatabaseAsync();
        await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
        await database.InitializeAsync();
        Guid source = Guid.NewGuid();
        DateTimeOffset now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        // Synthetic rows only: no metadata, unsupported, HLG, PQ, no colour marking
        // (10-bit, and 8-bit), SDR whose proxy failed, HLG whose proxy failed,
        // SDR retried after a failure.
        string[] kinds = ["uninspected", "unsupported", "hlg", "pq", "unmarked", "unmarked-8bit",
            "sdr-failed", "hlg-failed", "sdr-retried"];
        Dictionary<string, Guid> revisions = kinds.ToDictionary(kind => kind, _ => Guid.NewGuid());

        await using (NpgsqlConnection db = await database.OpenConnectionAsync())
        {
            await using (NpgsqlCommand seed = db.CreateCommand())
            {
                seed.CommandText = "INSERT INTO sources(id, kind, root_locator, created_at_utc) VALUES (@source, 'local-folder', 'synthetic-root', @now);";
                seed.Parameters.AddWithValue("source", source);
                seed.Parameters.AddWithValue("now", now);
                await seed.ExecuteNonQueryAsync();
            }
            foreach (string kind in kinds)
            {
                (string? status, string? transfer, string pixels) = kind switch
                {
                    "uninspected" => (null, null, "yuv420p"),
                    "unsupported" => ("unsupported", null, "yuv420p"),
                    "hlg" or "hlg-failed" => ("supported", "arib-std-b67", "yuv420p10le"),
                    "pq" => ("supported", "smpte2084", "yuv420p10le"),
                    "unmarked" => ((string?)"supported", (string?)null, "yuv420p10le"),
                    "unmarked-8bit" => ((string?)"supported", (string?)null, "yuv420p"),
                    _ => ("supported", "bt709", "yuv420p"),
                };
                Guid asset = Guid.NewGuid();
                await using NpgsqlCommand insert = db.CreateCommand();
                insert.CommandText = """
                    INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
                    VALUES (@asset, @source, @key, 'video', @now);
                    INSERT INTO asset_revisions(id, asset_id, content_sha256,
                        size_bytes, observed_at_utc, media_type, media_kind)
                    VALUES (@revision, @asset, repeat('a',64), 100, @now, 'video/quicktime', 'video');
                    """ + (status is null ? "" : """
                    INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                        unsupported_reason_code, color_transfer, pixel_format, inspected_at_utc,
                        tool_sha256, inspection_profile_id)
                    VALUES (@revision, @status, @reason, @transfer, @pixels, @now, repeat('e',64), 'synthetic');
                    """);
                insert.Parameters.AddWithValue("asset", asset);
                insert.Parameters.AddWithValue("source", source);
                insert.Parameters.AddWithValue("key", $"synthetic/{kind}.mov");
                insert.Parameters.AddWithValue("revision", revisions[kind]);
                insert.Parameters.AddWithValue("now", now);
                insert.Parameters.AddWithValue("status", (object?)status ?? DBNull.Value);
                insert.Parameters.AddWithValue("reason", status == "unsupported" ? "codec" : DBNull.Value);
                insert.Parameters.AddWithValue("transfer", (object?)transfer ?? DBNull.Value);
                insert.Parameters.AddWithValue("pixels", pixels);
                await insert.ExecuteNonQueryAsync();
            }
            await AddProxyJobAsync(db, revisions["sdr-failed"], now, failed: true);
            await AddProxyJobAsync(db, revisions["hlg-failed"], now, failed: true);
            await AddProxyJobAsync(db, revisions["sdr-retried"], now.AddHours(-1), failed: true);
            await AddProxyJobAsync(db, revisions["sdr-retried"], now, failed: false);
        }

        VideoLibraryCoverage coverage = await new PostgresVideoLibraryRepository(database).GetCoverageAsync();

        Assert.Equal(9, coverage.TotalVideos);
        Assert.Equal(1, coverage.NotInspected);
        Assert.Equal(1, coverage.Unsupported);
        // pq and 10-bit unmarked; HLG and 8-bit unmarked are converted (#1037).
        Assert.Equal(2, coverage.NotSdr);
        Assert.Equal(2, coverage.Failed); // only the latest proxy job counts
    }

    private static async Task AddProxyJobAsync(
        NpgsqlConnection db, Guid revision, DateTimeOffset requested, bool failed)
    {
        await using NpgsqlCommand job = db.CreateCommand();
        job.CommandText = """
            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256,
                source_bytes, reserved_temporary_bytes, requested_frames,
                status, requested_at_utc, completed_at_utc, failure_code)
            VALUES (@id, @revision, @key, 'PlayableProxy', 'wi0188-v1',
                'wi0210-rec709-fullrange-720p-production-v1', repeat('c',64), 100, 100, 0,
                @status, @requested, @completed, @failure);
            """;
        job.Parameters.AddWithValue("id", Guid.NewGuid());
        job.Parameters.AddWithValue("revision", revision);
        job.Parameters.AddWithValue("key", Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"));
        job.Parameters.AddWithValue("status", failed ? "failed" : "queued");
        job.Parameters.AddWithValue("requested", requested);
        job.Parameters.AddWithValue("completed", failed ? requested : DBNull.Value);
        job.Parameters.AddWithValue("failure", failed ? "worker-error" : DBNull.Value);
        await job.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Current_video_only_page_and_poster_hide_excluded_photo_and_superseded_revisions()
    {
        await using PostgresTestDatabaseLease testDatabase = await PostgresTestContainer.CreateDatabaseAsync();
        string folder = Path.Combine(Path.GetTempPath(),
            "photoidentity-video-library-" + Guid.NewGuid().ToString("N"));
        string originals = Path.Combine(folder, "originals");
        string derivatives = Path.Combine(folder, "derivatives");
        Directory.CreateDirectory(originals);
        Directory.CreateDirectory(derivatives);
        try
        {
            await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
            await database.InitializeAsync();
            Guid source = Guid.NewGuid(), asset = Guid.NewGuid(),
                oldRevision = Guid.NewGuid(), currentRevision = Guid.NewGuid(),
                excludedAsset = Guid.NewGuid(), excludedRevision = Guid.NewGuid(),
                photoAsset = Guid.NewGuid(), photoRevision = Guid.NewGuid();
            DateTimeOffset now = new(2026, 10, 16, 10, 0, 0, TimeSpan.Zero);
            string tool = new('d', 64);
            string relative = $"video-posters/wi0151-sdr-still-v1/{currentRevision:D}/{tool}.jpg";
            string imagePath = Path.Combine(derivatives,
                relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);

            // Bounded JPEG-like fixture: parser exercises exact binary delivery
            // without depending on a media decoder or user's private originals.
            byte[] jpeg = new byte[128];
            jpeg[0] = 0xff; jpeg[1] = 0xd8;
            jpeg[2] = 0xff; jpeg[3] = 0xc0; jpeg[4] = 0; jpeg[5] = 17;
            jpeg[6] = 8; jpeg[7] = 0x01; jpeg[8] = 0x68;
            jpeg[9] = 0x02; jpeg[10] = 0x80;
            jpeg[^2] = 0xff; jpeg[^1] = 0xd9;
            await File.WriteAllBytesAsync(imagePath, jpeg);
            string checksum = Convert.ToHexString(SHA256.HashData(jpeg)).ToLowerInvariant();

            await using (NpgsqlConnection db = await database.OpenConnectionAsync())
            await using (NpgsqlCommand seed = db.CreateCommand())
            {
                seed.CommandText = """
                    INSERT INTO sources(id, kind, root_locator, created_at_utc)
                    VALUES (@source, 'local-folder', @root, @now);
                    INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
                    VALUES (@asset, @source, 'private/clip.mov', 'video', @now),
                           (@excluded_asset, @source, 'private/hidden.mov', 'video', @now),
                           (@photo_asset, @source, 'private/image.jpg', 'photo', @now);
                    INSERT INTO asset_revisions(id, asset_id, content_sha256,
                        size_bytes, observed_at_utc, media_type, media_kind)
                    VALUES (@old, @asset, repeat('a',64), 100, @old_time, 'video/quicktime', 'video'),
                           (@current, @asset, repeat('b',64), 100, @now, 'video/quicktime', 'video'),
                           (@excluded, @excluded_asset, repeat('c',64), 100, @now, 'video/quicktime', 'video'),
                           (@photo, @photo_asset, repeat('d',64), 100, @now, 'image/jpeg', 'photo');
                    INSERT INTO video_revision_metadata(asset_revision_id,
                        inspection_status, color_transfer, duration_seconds,
                        coded_width, coded_height, inspected_at_utc,
                        tool_sha256, inspection_profile_id)
                    VALUES (@old, 'supported', 'bt709', 11, 640, 360, @now,
                            repeat('e',64), 'wi0151-inspection-v2'),
                           (@current, 'supported', 'bt709', 18, 1280, 720, @now,
                            repeat('e',64), 'wi0151-inspection-v2'),
                           (@excluded, 'supported', 'bt709', 9, 640, 360, @now,
                            repeat('e',64), 'wi0151-inspection-v2');
                    INSERT INTO video_still_posters(asset_revision_id, poster_profile_id,
                        tool_sha256, poster_sha256, poster_relative_path,
                        encoded_bytes, width, height, generated_at_utc)
                    VALUES (@current, 'wi0151-sdr-still-v1', @tool, @checksum, @relative,
                            @bytes, 640, 360, @now);
                    """;
                seed.Parameters.AddWithValue("source", source);
                seed.Parameters.AddWithValue("root", originals);
                seed.Parameters.AddWithValue("asset", asset);
                seed.Parameters.AddWithValue("excluded_asset", excludedAsset);
                seed.Parameters.AddWithValue("photo_asset", photoAsset);
                seed.Parameters.AddWithValue("old", oldRevision);
                seed.Parameters.AddWithValue("current", currentRevision);
                seed.Parameters.AddWithValue("excluded", excludedRevision);
                seed.Parameters.AddWithValue("photo", photoRevision);
                seed.Parameters.AddWithValue("now", now);
                seed.Parameters.AddWithValue("old_time", now.AddDays(-1));
                seed.Parameters.AddWithValue("tool", tool);
                seed.Parameters.AddWithValue("checksum", checksum);
                seed.Parameters.AddWithValue("relative", relative);
                seed.Parameters.AddWithValue("bytes", (long)jpeg.Length);
                await seed.ExecuteNonQueryAsync();
            }

            var excluded = new PostgresSourceCopyExclusionRepository(database);
            await excluded.ExcludeAsync(SourceId.From(source), "private/hidden.mov", now.AddMinutes(1));
            var library = new PostgresVideoLibraryRepository(database);
            VideoLibraryPage page = await library.ListAsync(0, 24);
            VideoLibraryEntry video = Assert.Single(page.Items);
            Assert.Equal(AssetRevisionId.From(currentRevision), video.RevisionId);
            Assert.Equal(18m, video.DurationSeconds);
            Assert.True(video.HasPoster);
            VideoLibraryCoverage counts = await library.GetCoverageAsync();
            Assert.Equal(1, counts.TotalVideos);
            Assert.Equal(1, counts.VideosWithPosters);
            Assert.Equal(0, counts.PlayableVideos);
            Assert.Equal(0, counts.PlayableWithPosters);
            Assert.Equal(0, counts.PlayableMissingPosters);
            Assert.Equal(0, counts.NotInspected + counts.Unsupported + counts.NotSdr + counts.Failed);
            Assert.Empty((await library.ListAsync(0, 24, playableOnly: true)).Items);
            Assert.False(page.HasMore);
            Assert.Empty((await library.ListAsync(1, 24)).Items);

            Assert.Null(await library.GetPosterBytesAsync(AssetRevisionId.From(oldRevision), derivatives));
            Assert.Null(await library.GetPosterBytesAsync(AssetRevisionId.From(excludedRevision), derivatives));
            Assert.Null(await library.GetPosterBytesAsync(AssetRevisionId.From(photoRevision), derivatives));
            Assert.Equal(jpeg,
                await library.GetPosterBytesAsync(AssetRevisionId.From(currentRevision), derivatives));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                library.ListAsync(-1, 24).GetAwaiter().GetResult());

            await File.WriteAllBytesAsync(imagePath, new byte[128]);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                library.GetPosterBytesAsync(AssetRevisionId.From(currentRevision), derivatives));

            await excluded.ExcludeAsync(SourceId.From(source), "private/clip.mov", now.AddMinutes(2));
            Assert.Empty((await library.ListAsync(0, 24)).Items);
            Assert.Equal(0, (await library.GetCoverageAsync()).TotalVideos);
            Assert.Null(await library.GetPosterBytesAsync(
                AssetRevisionId.From(currentRevision), derivatives));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
