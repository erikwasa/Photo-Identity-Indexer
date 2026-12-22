using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PhotoIdentity.Api;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using PhotoIdentity.Web.Contracts;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// #1069 over HTTP with a disposable catalogue and made-up bytes. The source root
/// never exists, so opening an original would fail.
/// </summary>
public sealed class VideoLibraryPlaybackEndpointTests : IAsyncDisposable
{
    // Far more than the test server buffers, so an unread response stays open.
    private const int PlayableBytes = 8 * 1024 * 1024;
    private readonly string _work = Directory.CreateTempSubdirectory("photoidentity-1069-").FullName;
    private readonly PostgresTestDatabaseLease _lease = PostgresTestDatabaseLease.Create();
    private readonly Guid _newest = Guid.NewGuid(), _middle = Guid.NewGuid(), _oldest = Guid.NewGuid();
    private PostgresCatalogueDatabase? _database;

    [Fact]
    public async Task Edits_are_saved_while_a_player_has_stopped_reading_the_video()
    {
        byte[] playable = await SeedAsync();
        await using WebApplication app = await AppAsync();
        using HttpClient client = app.GetTestClient();

        using HttpResponseMessage response = await client.GetAsync(
            $"/api/videos/{_oldest:D}/play", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using Stream body = await response.Content.ReadAsStreamAsync();
        byte[] received = new byte[PlayableBytes];
        await body.ReadExactlyAsync(received.AsMemory(0, 1000));

        // The response is still being sent: Windows refuses to delete a file in use.
        string file = Directory.GetFiles(Cache, "*.mp4", SearchOption.AllDirectories).Single();
        if (OperatingSystem.IsWindows()) Assert.Throws<IOException>(() => File.Delete(file));

        using CancellationTokenSource limit = new(TimeSpan.FromSeconds(10));
        var details = new PostgresVideoDetailsRepository(_database!, TimeProvider.System);
        DateTimeOffset recorded = new(2020, 1, 2, 3, 4, 0, TimeSpan.Zero);
        await details.SetCaptureDateAsync(AssetRevisionId.From(_oldest), recorded, "test", limit.Token);
        Assert.Equal(recorded, (await details.GetAsync(AssetRevisionId.From(_oldest)))?.EffectiveCaptureAtUtc);

        // The player goes on reading the same verified bytes.
        await body.ReadExactlyAsync(received.AsMemory(1000));
        Assert.Equal(playable, received);
        Assert.Equal(0, await body.ReadAsync(new byte[1]));
    }

    [Fact]
    public async Task Seeking_reads_only_the_requested_range()
    {
        byte[] playable = await SeedAsync();
        await using WebApplication app = await AppAsync();
        using HttpRequestMessage request = new(HttpMethod.Get, $"/api/videos/{_oldest:D}/play");
        request.Headers.Range = new RangeHeaderValue(5000, 5999);
        using HttpResponseMessage response = await app.GetTestClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(playable[5000..6000], await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Next_video_follows_order_and_filters_and_ends_at_the_last()
    {
        await SeedAsync();
        await using WebApplication app = await AppAsync();
        using HttpClient client = app.GetTestClient();

        Assert.Equal(_middle.ToString("D"), await NextAsync(client, _newest, ""));
        Assert.Equal(_oldest.ToString("D"), await NextAsync(client, _newest, "?playableOnly=true"));
        Assert.Null(await NextAsync(client, _newest, "?playableOnly=true&facesToReview=true"));
        Assert.Null(await NextAsync(client, _oldest, ""));
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.GetAsync("/api/videos/not-an-id/next")).StatusCode);

        await using WebApplication disabled = await AppAsync(enabled: false);
        Assert.Equal(HttpStatusCode.NotFound,
            (await disabled.GetTestClient().GetAsync($"/api/videos/{_newest:D}/next")).StatusCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await _database.DisposeAsync();
        _lease.Dispose();
        Directory.Delete(_work, recursive: true);
    }

    private string Cache => Path.Combine(_work, "cache");

    private static async Task<string?> NextAsync(HttpClient client, Guid after, string query)
    {
        NextVideoResponse? next = await client.GetFromJsonAsync<NextVideoResponse>(
            $"/api/videos/{after:D}/next{query}");
        Assert.NotNull(next);
        return next.RevisionId;
    }

    private async Task<WebApplication> AppAsync(bool enabled = true)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder([]);
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PhotoIdentity:VideoLibraryEnabled"] = enabled ? "true" : "false",
            ["PhotoIdentity:VideoProcessing:CacheRoot"] = Cache,
        });
        builder.Services.AddSingleton(_database!);
        builder.Services.AddSingleton<PostgresVideoLibraryRepository>();
        builder.Services.AddSingleton<PostgresVideoProcessingStatusRepository>();
        builder.Services.AddSingleton<PostgresVideoPlaybackRepository>();
        WebApplication app = builder.Build();
        app.MapVideoLibraryEndpoints();
        await app.StartAsync();
        return app;
    }

    /// <summary>Three videos of one source, a day apart; only the oldest has a playable version.</summary>
    private async Task<byte[]> SeedAsync()
    {
        _database = new PostgresCatalogueDatabase(_lease.ConnectionString);
        await _database.InitializeAsync();
        byte[] playable = new byte[PlayableBytes];
        new Random(1069).NextBytes(playable);
        "\0\0\0\u0018ftyp"u8.CopyTo(playable);
        Guid job = Guid.NewGuid(), token = Guid.NewGuid();
        string folder = Path.Combine(Cache, "video-derivatives", job.ToString("N"));
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(Cache, VideoDerivativeFilePublisher.CacheMarker),
            VideoDerivativeFilePublisher.CacheMarkerContents);
        await File.WriteAllBytesAsync(Path.Combine(folder, token.ToString("N") + ".mp4"), playable);

        await using NpgsqlConnection connection = await _database.OpenConnectionAsync();
        await using NpgsqlCommand seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO sources(id, kind, root_locator, created_at_utc)
            VALUES (@source, 'local-folder', @root, now());
            INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
            SELECT id, @source, id::text || '.mp4', 'video', now() FROM unnest(@revisions) id;
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                observed_at_utc, media_type, media_kind)
            SELECT id, id, md5(id::text) || md5(id::text), 100,
                   now() - age * interval '1 day', 'video/mp4', 'video'
            FROM unnest(@revisions) WITH ORDINALITY video(id, age);
            INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                color_transfer, pixel_format, duration_seconds,
                inspected_at_utc, tool_sha256, inspection_profile_id)
            SELECT id, 'supported', 'bt709', 'yuv420p', 6, now(), repeat('e', 64), 'synthetic'
            FROM unnest(@revisions) id;
            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
            VALUES (@job, @playable, repeat('b', 64), 'PlayableProxy', 'wi0188-v1',
                    'wi0210-rec709-fullrange-720p-production-v1', repeat('f', 64), 100, 100, 0,
                    'succeeded', 1, now());
            INSERT INTO video_published_derivatives(job_id, asset_revision_id,
                artifact_relative_path, content_sha256, encoded_bytes, created_at_utc)
            VALUES (@job, @playable, @relative, @digest, @bytes, now());
            """;
        seed.Parameters.AddWithValue("source", Guid.NewGuid());
        seed.Parameters.AddWithValue("root", Path.Combine(_work, "no-originals"));
        seed.Parameters.AddWithValue("revisions", new[] { _newest, _middle, _oldest });
        seed.Parameters.AddWithValue("playable", _oldest);
        seed.Parameters.AddWithValue("job", job);
        seed.Parameters.AddWithValue("relative", $"video-derivatives/{job:N}/{token:N}.mp4");
        seed.Parameters.AddWithValue("digest", Convert.ToHexStringLower(SHA256.HashData(playable)));
        seed.Parameters.AddWithValue("bytes", (long)playable.Length);
        await seed.ExecuteNonQueryAsync();
        return playable;
    }
}
