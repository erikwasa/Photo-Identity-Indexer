using System.Security.Cryptography;
using Npgsql;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using Xunit;

namespace PhotoIdentity.Persistence.Tests;

/// <summary>
/// Isolated PostgreSQL coverage in a disposable container. Never touches the
/// real catalogue or any personal video.
/// </summary>
[Trait("Category", PostgresTestContainer.Category)]
public sealed class VideoFrameProxyPilotSourceTests
{
    [Theory]
    [InlineData("bt709", "yuv420p", true)]
    [InlineData("arib-std-b67", "yuv420p10le", true)] // #1037: the proxy is SDR BT.709
    [InlineData(null, "yuv420p", true)]
    [InlineData("smpte2084", "yuv420p10le", false)]
    public async Task Registered_snapshot_is_sha_checked_and_exclusion_or_corruption_refuses(
        string? transfer, string pixels, bool admitted)
    {
        await using PostgresTestDatabaseLease testDatabase = await PostgresTestContainer.CreateDatabaseAsync();
        string root = Path.Combine(Path.GetTempPath(),
            "photoidentity-frame-pilot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, VideoDerivativeFilePublisher.CacheMarker),
            VideoDerivativeFilePublisher.CacheMarkerContents);
        try
        {
            await using PostgresCatalogueDatabase database = new(testDatabase.ConnectionString);
            await database.InitializeAsync();
            await new PostgresSourceCopyExclusionRepository(database)
                .EnsureReadyAsync();

            Guid source = Guid.NewGuid();
            Guid asset = Guid.NewGuid();
            Guid revision = Guid.NewGuid();
            Guid job = Guid.NewGuid();
            Guid lease = Guid.NewGuid();

            byte[] bytes = Enumerable.Range(0, 512).Select(i => (byte)(i % 251)).ToArray();
            string relative = "video-derivatives/" + job.ToString("N") + "/" +
                lease.ToString("N") + ".mp4";
            string folder = Path.Combine(root, "video-derivatives", job.ToString("N"));
            Directory.CreateDirectory(folder);
            string registeredFile = Path.Combine(folder, lease.ToString("N") + ".mp4");
            await File.WriteAllBytesAsync(registeredFile, bytes);
            string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand seed = connection.CreateCommand())
            {
                seed.CommandText = """
                    INSERT INTO sources(id,kind,root_locator,created_at_utc)
                    VALUES (@source,'local-folder','synthetic-unused-source',now());
                    INSERT INTO assets(id,source_id,source_key,created_at_utc,media_kind)
                    VALUES (@asset,@source,'fixture.mp4',now(),'video');
                    INSERT INTO asset_revisions(
                        id,asset_id,content_sha256,size_bytes,observed_at_utc,
                        media_type,media_kind)
                    VALUES (@revision,@asset,repeat('a',64),1000,now(),'video/mp4','video');
                    INSERT INTO video_revision_metadata(
                        asset_revision_id,inspection_status,duration_seconds,
                        color_transfer,pixel_format,inspected_at_utc,tool_sha256,inspection_profile_id)
                    VALUES (@revision,'supported',6,@transfer,@pixels,now(),repeat('b',64),'synthetic');
                    INSERT INTO video_processing_jobs(
                        id,asset_revision_id,idempotency_key,derivative_kind,
                        policy_version,preset_version,tool_sha256,
                        source_bytes,reserved_temporary_bytes,requested_frames,
                        status,attempt_count,completed_at_utc)
                    VALUES (@job,@revision,repeat('c',64),'PlayableProxy',
                        'wi0188-v1','synthetic',repeat('d',64),1000,200000000,0,
                        'succeeded',1,now());
                    INSERT INTO video_published_derivatives(
                        job_id,asset_revision_id,artifact_relative_path,
                        content_sha256,encoded_bytes)
                    VALUES (@job,@revision,@relative,@sha,@size);
                    """;
                seed.Parameters.AddWithValue("source", source);
                seed.Parameters.AddWithValue("asset", asset);
                seed.Parameters.AddWithValue("revision", revision);
                seed.Parameters.AddWithValue("job", job);
                seed.Parameters.AddWithValue("relative", relative);
                seed.Parameters.AddWithValue("sha", hash);
                seed.Parameters.AddWithValue("size", bytes.Length);
                seed.Parameters.AddWithValue("transfer", (object?)transfer ?? DBNull.Value);
                seed.Parameters.AddWithValue("pixels", pixels);
                await seed.ExecuteNonQueryAsync();
            }

            var pilot = new PostgresVideoFrameProxyPilotSource(database);
            string stage = Path.Combine(root, "stage-one.mp4");
            if (!admitted)
            {
                Assert.Null(await pilot.CopyCurrentProxyAsync(job, root, stage));
                Assert.False(File.Exists(stage));
                return;
            }
            VideoFrameProxySnapshot valid = Assert.IsType<VideoFrameProxySnapshot>(
                await pilot.CopyCurrentProxyAsync(job, root, stage));
            Assert.Equal(revision, valid.RevisionId);
            Assert.Equal(6m, valid.DurationSeconds);
            Assert.Equal(bytes.Length, valid.ProxyBytes);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(stage));
            Assert.True(await pilot.StillCurrentAsync(job, revision));
            File.Delete(stage);

            // Same-size corruption is detected *after* staging; the owned
            // staged output is deleted while the original cache file remains.
            byte[] corrupt = (byte[])bytes.Clone();
            corrupt[7] ^= 0xff;
            await File.WriteAllBytesAsync(registeredFile, corrupt);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                pilot.CopyCurrentProxyAsync(job, root, stage));
            Assert.False(File.Exists(stage));
            Assert.True(File.Exists(registeredFile));
            await File.WriteAllBytesAsync(registeredFile, bytes);

            // Source-copy exclusion makes receipt invisible. No temp copy.
            await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
            await using (NpgsqlCommand exclude = connection.CreateCommand())
            {
                exclude.CommandText = """
                    INSERT INTO source_copy_exclusions(
                        source_id,source_key,excluded_at_utc,purge_state,purge_updated_at_utc)
                    VALUES (@source,'fixture.mp4',now(),'pending',now());
                    """;
                exclude.Parameters.AddWithValue("source", source);
                await exclude.ExecuteNonQueryAsync();
            }
            Assert.Null(await pilot.CopyCurrentProxyAsync(job, root, stage));
            Assert.False(File.Exists(stage));
            Assert.False(await pilot.StillCurrentAsync(job, revision));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
