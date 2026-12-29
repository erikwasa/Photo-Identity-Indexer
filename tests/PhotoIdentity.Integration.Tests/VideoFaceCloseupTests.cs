using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PhotoIdentity.Api;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Geometry;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Core.Imaging;
using PhotoIdentity.Faces;
using PhotoIdentity.Imaging.OpenCv;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>Closeup geometry (#1068) on synthetic pixels: no database, FFmpeg or media.</summary>
public sealed class VideoFaceCloseupRendererTests
{
    [Fact]
    public void Box_scales_with_the_playable_frame_and_its_margin_stays_inside()
    {
        Assert.Equal(new VideoFaceCloseupBox(218, 90, 204, 332),
            VideoFaceCloseupRenderer.CalculateBox(1024, 1024, .25, .125, .125, .25));
        Assert.Equal(new VideoFaceCloseupBox(109, 45, 102, 166),
            VideoFaceCloseupRenderer.CalculateBox(512, 512, .25, .125, .125, .25));

        VideoFaceCloseupBox corner = VideoFaceCloseupRenderer.CalculateBox(320, 180, 0, 0, .1, .1);
        Assert.Equal((0, 0), (corner.X, corner.Y));
        VideoFaceCloseupBox far = VideoFaceCloseupRenderer.CalculateBox(320, 180, .9, .9, .1, .1);
        Assert.Equal((320, 180), (far.X + far.Width, far.Y + far.Height));
    }

    [Theory]
    [InlineData(.95, .1, .1, .1)]   // partly outside to the right
    [InlineData(.1, .95, .1, .1)]   // partly outside below
    [InlineData(-.01, .1, .1, .1)]
    [InlineData(double.NaN, .1, .1, .1)]
    [InlineData(.1, .1, 0, .1)]
    public void Box_partly_outside_the_frame_or_invalid_is_refused(double x, double y, double w, double h) =>
        Assert.Throws<InvalidDataException>(() =>
            VideoFaceCloseupRenderer.CalculateBox(100, 100, x, y, w, h));

    [Fact]
    public void Smaller_frame_is_cut_but_other_proportions_are_refused()
    {
        ImageFrame frame = new(new ImageSize(320, 180), PixelFormat.Bgr24, 320 * 3, new byte[320 * 180 * 3]);
        VideoFaceCloseupJpeg jpeg = VideoFaceCloseupRenderer.Render(frame, 3840, 2160, .2, .1, .15, .25);
        Assert.Equal(new ImageSize(jpeg.Width, jpeg.Height),
            VideoFaceNativeFrameProfile.ReadBoundedJpegSize(jpeg.Bytes));
        // The same video turned a quarter: the box would point at the wrong place.
        Assert.Throws<InvalidDataException>(() =>
            VideoFaceCloseupRenderer.Render(frame, 2160, 3840, .2, .1, .15, .25));
    }
}

/// <summary>
/// #1068 and #1076 closeups end to end over HTTP: clips generated at test time and a disposable
/// PostgreSQL catalogue. The source root never exists, so opening an original would fail.
/// Needs PHOTOIDENTITY_TEST_FFMPEG; CI sets it.
/// </summary>
public sealed class VideoFaceCloseupTests : IAsyncDisposable
{
    private const int DurationMs = 4000;
    private static readonly string? Ffmpeg = Environment.GetEnvironmentVariable("PHOTOIDENTITY_TEST_FFMPEG");
    private readonly string _work = Directory.CreateTempSubdirectory("photoidentity-1068-").FullName;
    private readonly PostgresTestDatabaseLease _lease = PostgresTestDatabaseLease.Create();
    private PostgresCatalogueDatabase? _database;

    private string Cache => Path.Combine(_work, "cache");
    private string SourceRoot => Path.Combine(_work, "source-never-created");

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    public async Task Closeup_shows_the_face_from_the_playable_version(int rotation)
    {
        if (!Available()) return;
        // The "face" is a red square, off centre, that is there only from 2 s.
        string original = await ClipAsync("original.mp4", "1280x720",
            "drawbox=x=880:y=120:w=160:h=160:color=red:t=fill:enable='gte(t,2)'");
        if (rotation != 0) original = await RotateAsync(original, rotation);
        // Found the way face detection finds it: on the upright frame at the original's size.
        (ImageFrame upright, RedBox red) = await FindRedAsync(original);
        Assert.Equal(rotation == 0, upright.Size.Width > upright.Size.Height);
        string playable = await PlayableAsync(original);

        PostgresCatalogueDatabase database = await DatabaseAsync();
        Seeded video = await SeedAsync(database, playable, upright.Size, red);
        await using WebApplication app = await AppAsync();
        using HttpResponseMessage response = await app.GetTestClient().GetAsync(Url(video.Revision, video.Face));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        AssertNoStore(response);
        ImageFrame closeup = await DecodeAsync(await response.Content.ReadAsStreamAsync());
        // The whole square with its margin: 90 px in a 720p frame plus 27 px on each side.
        Assert.InRange(closeup.Size.Width, 138, 150);
        Assert.InRange(closeup.Size.Height, 138, 150);
        RedBox inside = Red(closeup);
        Assert.InRange(inside.Left, 22, 32);
        Assert.InRange(inside.Top, 22, 32);
        Assert.InRange(inside.Right - inside.Left, 84, 96);
        Assert.InRange(inside.Bottom - inside.Top, 84, 96);
        AssertScratchEmpty();
        Assert.False(Directory.Exists(SourceRoot));
    }

    [Fact]
    public async Task Saved_closeup_is_served_without_ffmpeg_and_a_lost_one_falls_back()
    {
        if (!Available()) return;
        string clip = await ClipAsync("clip.mp4", "1280x720", "null");
        PostgresCatalogueDatabase database = await DatabaseAsync();
        ImageSize size = new(1280, 720);
        RedBox box = new(100, 100, 200, 200);
        Seeded good = await SeedAsync(database, null, size, box);
        Seeded damaged = await SeedAsync(database, clip, size, box);
        Seeded missing = await SeedAsync(database, clip, size, box);
        Seeded lost = await SeedAsync(database, null, size, box);
        Seeded excluded = await SeedAsync(database, null, size, box);
        Seeded stale = await SeedAsync(database, null, size, box);
        byte[] saved = [.. Enumerable.Range(0, 200).Select(value => (byte)value)];
        VideoFaceCloseupStore store = new(database, Cache);
        PostgresVideoFaceReviewRepository repository = new(database, TimeProvider.System, store);
        Task AddAsync(Seeded video, string? sha = null) => repository.AddCloseupsAsync(
            AssetRevisionId.From(video.Revision), sha ?? new string('a', 64),
            new Dictionary<Guid, byte[]> { [video.Face] = saved });
        string PathOf(Seeded video) => VideoFaceCloseupStore.FilePath(Cache, video.Revision, video.Face);

        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(good, new string('9', 64)));
        Assert.False(File.Exists(PathOf(good)));
        foreach (Seeded video in new[] { good, damaged, missing, lost, excluded, stale }) await AddAsync(video);
        File.WriteAllBytes(PathOf(damaged), new byte[200]);
        File.Delete(PathOf(missing));
        File.Delete(PathOf(lost));

        await using WebApplication app = await AppAsync();
        await using WebApplication toolless = await AppAsync(("PhotoIdentity:VideoProcessing:FfmpegPath", ""));
        async Task<byte[]?> GetAsync(Seeded video, WebApplication from)
        {
            using HttpResponseMessage response = await from.GetTestClient().GetAsync(Url(video.Revision, video.Face));
            AssertNoStore(response);
            return response.StatusCode == HttpStatusCode.OK
                ? await response.Content.ReadAsByteArrayAsync() : null;
        }
        foreach (Seeded video in new[] { good, excluded, stale })
            Assert.Equal(saved, await GetAsync(video, toolless));
        foreach (Seeded video in new[] { damaged, missing })
        {
            byte[]? fallback = await GetAsync(video, app);
            Assert.NotNull(fallback);
            Assert.NotEqual(saved, fallback);
        }
        Assert.Null(await GetAsync(lost, app));

        await ExcludeAsync(database, excluded);
        await ReplaceAsync(database, stale);
        Assert.Null(await GetAsync(excluded, app));
        Assert.Null(await GetAsync(stale, app));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(excluded));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AddAsync(stale));
        Assert.Equal(2, await store.ReconcileAsync());
        Assert.False(File.Exists(PathOf(excluded)));
        Assert.False(File.Exists(PathOf(stale)));
        Assert.Equal(saved, await GetAsync(good, app));

        // The earlier version becomes current again: its deleted closeup is made again.
        await ExecuteAsync(database,
            "UPDATE asset_revisions SET observed_at_utc = observed_at_utc + interval '2 hours' WHERE id = @id;",
            stale.Revision);
        Assert.Equal(0, await store.ReconcileAsync());
        VideoFacesWithoutCloseup? again =
            await repository.ReadFacesWithoutCloseupAsync(AssetRevisionId.From(stale.Revision));
        Assert.Equal(stale.Face, Assert.Single(again!.Faces).Id);
        Assert.Null(await repository.ReadFacesWithoutCloseupAsync(AssetRevisionId.From(good.Revision)));
        await AddAsync(stale);
        Assert.Equal(saved, await GetAsync(stale, app));
        Assert.False(Directory.Exists(SourceRoot));
    }

    [Fact]
    public async Task Purge_removes_the_closeups_of_a_video_with_an_app_made_poster()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        ImageSize size = new(1280, 720);
        Seeded purged = await SeedAsync(database, null, size, new(100, 100, 200, 200));
        Seeded other = await SeedAsync(database, null, size, new(100, 100, 200, 200));
        PostgresVideoFaceReviewRepository repository = new(
            database, TimeProvider.System, new VideoFaceCloseupStore(database, Cache));
        foreach (Seeded video in new[] { purged, other })
            await repository.AddCloseupsAsync(AssetRevisionId.From(video.Revision), new string('a', 64),
                new Dictionary<Guid, byte[]> { [video.Face] = new byte[200] });
        string posters = Path.Combine(_work, "posters");
        string poster = Path.Combine(posters, "video-posters", "wi0211-proxy-still-v1",
            purged.Revision.ToString("D"), new string('d', 64) + ".jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(poster)!);
        await File.WriteAllBytesAsync(poster, new byte[200]);
        await ExecuteAsync(database, """
            INSERT INTO video_still_posters(asset_revision_id, poster_profile_id, tool_sha256, poster_sha256,
                poster_relative_path, encoded_bytes, width, height, generated_at_utc)
            VALUES (@id, 'wi0211-proxy-still-v1', repeat('d', 64), repeat('d', 64),
                'video-posters/wi0211-proxy-still-v1/' || @id::text || '/' || repeat('d', 64) || '.jpg',
                200, 10, 10, now());
            """, purged.Revision);
        await ExcludeAsync(database, purged);

        SourceCopyPurgeCycleResult result = await new SourceCopyPurgeService(
            new PostgresSourceCopyExclusionRepository(database), new PostgresSourceCopyPurgeRepository(database),
            new SourceCopyPurgeRoots(Path.Combine(_work, "analysis"), null,
                Path.Combine(_work, "detector"), posters, Cache),
            new SourceCopyPurgeFileSystem(), TimeProvider.System).RunEligibleAsync();

        Assert.Equal(new SourceCopyPurgeCycleResult(1, 1, 0), result);
        Assert.False(File.Exists(poster));
        Assert.False(Directory.Exists(VideoFaceCloseupStore.RevisionFolder(Cache, purged.Revision)));
        Assert.True(File.Exists(VideoFaceCloseupStore.FilePath(Cache, other.Revision, other.Face)));
    }

    [Fact]
    public async Task Unavailable_closeups_are_plain_404s_and_leave_no_files()
    {
        if (!Available()) return;
        string clip = await ClipAsync("clip.mp4", "1280x720", "null");
        PostgresCatalogueDatabase database = await DatabaseAsync();
        ImageSize size = new(1280, 720);
        RedBox box = new(100, 100, 200, 200);
        Seeded good = await SeedAsync(database, clip, size, box);
        Seeded other = await SeedAsync(database, clip, size, box);
        Seeded unplayable = await SeedAsync(database, null, size, box);
        Seeded tampered = await SeedAsync(database, clip, size, box, wrongDigest: true);
        Seeded turned = await SeedAsync(database, clip, new(720, 1280), box);
        Seeded otherBytes = await SeedAsync(database, clip, size, box, faceSourceSha: new string('9', 64));
        Seeded excluded = await SeedAsync(database, clip, size, box);
        Seeded stale = await SeedAsync(database, clip, size, box);
        await using WebApplication app = await AppAsync();
        using HttpClient client = app.GetTestClient();

        async Task<HttpStatusCode> GetAsync(Guid revision, Guid face, HttpClient? from = null)
        {
            using HttpResponseMessage response = await (from ?? client).GetAsync(Url(revision, face));
            AssertNoStore(response);
            if (response.StatusCode != HttpStatusCode.OK)
                Assert.Empty(await response.Content.ReadAsByteArrayAsync());
            AssertScratchEmpty();
            return response.StatusCode;
        }

        // Both work until the video is excluded or has a newer revision.
        Assert.Equal(HttpStatusCode.OK, await GetAsync(good.Revision, good.Face));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(excluded.Revision, excluded.Face));
        Assert.Equal(HttpStatusCode.OK, await GetAsync(stale.Revision, stale.Face));
        await ExcludeAsync(database, excluded);
        await ReplaceAsync(database, stale);

        Assert.Equal(HttpStatusCode.NotFound, await GetAsync(good.Revision, other.Face));
        Assert.Equal(HttpStatusCode.NotFound, await GetAsync(good.Revision, Guid.NewGuid()));
        foreach (Seeded refused in new[] { unplayable, tampered, turned, otherBytes, excluded, stale })
            Assert.Equal(HttpStatusCode.NotFound, await GetAsync(refused.Revision, refused.Face));

        // A wrong tool digest, no tool, and the video library switched off.
        foreach ((string key, string value) in new[]
        {
            ("PhotoIdentity:VideoProcessing:FfmpegSha256", new string('0', 64)),
            ("PhotoIdentity:VideoProcessing:FfmpegPath", ""),
            ("PhotoIdentity:VideoLibraryEnabled", "false"),
        })
        {
            await using WebApplication changed = await AppAsync((key, value));
            Assert.Equal(HttpStatusCode.NotFound,
                await GetAsync(good.Revision, good.Face, changed.GetTestClient()));
        }
        Assert.False(Directory.Exists(SourceRoot));
    }

    [Fact]
    public async Task Timeouts_and_a_closed_page_stop_the_closeup_and_clean_up()
    {
        if (!Available()) return;
        // One keyframe: reaching the face decodes seconds of 1080p, far beyond 100 ms.
        string clip = await ClipAsync("slow.mp4", "1920x1080", "null", "testsrc2");
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Seeded video = await SeedAsync(database, clip, new(1920, 1080), new(100, 100, 300, 300), timestampMs: 3900);
        AssetRevisionId revision = AssetRevisionId.From(video.Revision);
        VideoFaceCloseupService Service(double tool, double request) =>
            new(database, new PostgresVideoPlaybackRepository(database), Configuration())
            {
                ToolTimeout = TimeSpan.FromMilliseconds(tool),
                RequestTimeout = TimeSpan.FromMilliseconds(request),
            };

        await Assert.ThrowsAsync<TimeoutException>(() =>
            Service(100, 30_000).RenderAsync(revision, video.Face, CancellationToken.None));
        AssertScratchEmpty();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            Service(15_000, 1).RenderAsync(revision, video.Face, CancellationToken.None));
        AssertScratchEmpty();

        // Running out of time while another closeup has the turn is the same timeout,
        // and does not give away the turn that closeup still holds.
        VideoFaceCloseupService queued = Service(15_000, 100);
        await queued.Turn.WaitAsync();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            queued.RenderAsync(revision, video.Face, CancellationToken.None));
        Assert.Equal(0, queued.Turn.CurrentCount);
        AssertScratchEmpty();

        // The next request still gets its turn after each failure.
        VideoFaceCloseupService service = Service(15_000, 30_000);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.RenderAsync(revision, video.Face, new CancellationToken(canceled: true)));
        Assert.NotNull(await service.RenderAsync(revision, video.Face, CancellationToken.None));
        AssertScratchEmpty();
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await _database.DisposeAsync();
        _lease.Dispose();
        Directory.Delete(_work, recursive: true);
    }

    private sealed record Seeded(Guid Revision, Guid Face);
    private sealed record RedBox(int Left, int Top, int Right, int Bottom);

    private static bool Available() =>
        OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(Ffmpeg) && File.Exists(Ffmpeg);

    private static string Url(Guid revision, Guid face) =>
        $"/api/videos/{revision:D}/face-review/{face:D}/closeup";

    private static void AssertNoStore(HttpResponseMessage response) =>
        Assert.True(response.Headers.CacheControl?.NoStore);

    private static void AssertScratchEmpty()
    {
        string root = Path.Combine(Path.GetTempPath(), VideoFaceCloseupService.ScratchName);
        if (Directory.Exists(root))
            Assert.Equal([VideoFrameEvidenceScratchGuard.MarkerName],
                Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName));
    }

    private IConfiguration Configuration(params (string Key, string Value)[] changes)
    {
        Dictionary<string, string?> settings = new()
        {
            ["PhotoIdentity:VideoLibraryEnabled"] = "true",
            ["PhotoIdentity:VideoProcessing:CacheRoot"] = Cache,
            ["PhotoIdentity:VideoProcessing:FfmpegPath"] = Ffmpeg,
            ["PhotoIdentity:VideoProcessing:FfmpegSha256"] = Sha256(Ffmpeg!),
        };
        foreach ((string key, string value) in changes) settings[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private async Task<WebApplication> AppAsync(params (string Key, string Value)[] changes)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder([]);
        builder.WebHost.UseTestServer();
        builder.Configuration.AddConfiguration(Configuration(changes));
        builder.Services.AddSingleton(_database!);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<PostgresVideoFaceReviewRepository>();
        builder.Services.AddSingleton<PostgresVideoPlaybackRepository>();
        builder.Services.AddSingleton<VideoFaceCloseupService>();
        WebApplication app = builder.Build();
        app.MapVideoFaceReviewEndpoints();
        await app.StartAsync();
        return app;
    }

    private async Task<PostgresCatalogueDatabase> DatabaseAsync()
    {
        _database = new PostgresCatalogueDatabase(_lease.ConnectionString);
        await _database.InitializeAsync();
        Directory.CreateDirectory(Cache);
        await File.WriteAllTextAsync(Path.Combine(Cache, VideoDerivativeFilePublisher.CacheMarker),
            VideoDerivativeFilePublisher.CacheMarkerContents);
        return _database;
    }

    /// <summary>One video with one face, and its playable version when a clip is given.</summary>
    private async Task<Seeded> SeedAsync(PostgresCatalogueDatabase database, string? playable,
        ImageSize found, RedBox box, bool wrongDigest = false, string? faceSourceSha = null,
        long timestampMs = 3000)
    {
        Guid revision = Guid.NewGuid(), face = Guid.NewGuid(), job = Guid.NewGuid(), token = Guid.NewGuid();
        string digest = new('c', 64);
        long bytes = 1000;
        if (playable is not null)
        {
            string target = Path.Combine(Cache, "video-derivatives", job.ToString("N"), token.ToString("N") + ".mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(playable, target);
            digest = wrongDigest ? new string('0', 64) : Sha256(target);
            bytes = new FileInfo(target).Length;
        }
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO sources(id, kind, root_locator, created_at_utc)
            VALUES (@source, 'local-folder', @root, now());
            INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
            VALUES (@asset, @source, 'clip.mp4', 'video', now());
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                observed_at_utc, media_type, media_kind)
            VALUES (@revision, @asset, repeat('a', 64), 100, now(), 'video/mp4', 'video');
            INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                color_transfer, pixel_format, duration_seconds,
                inspected_at_utc, tool_sha256, inspection_profile_id)
            VALUES (@revision, 'supported', 'bt709', 'yuv420p', @duration, now(), repeat('e', 64), 'synthetic');
            INSERT INTO archive_asset_availability(asset_id, availability, checked_at_utc)
            VALUES (@asset, 'online-only', now());
            INSERT INTO video_face_evidence_batches(id, asset_revision_id, source_sha256,
                payload_sha256, producer_version, detector_model_id, detector_model_hash,
                sface_model_id, sface_model_hash, alignment_protocol, observation_count, created_at_utc)
            VALUES (@batch, @revision, @face_source, repeat('2', 64), 'synthetic',
                    'synthetic', repeat('3', 64), 'synthetic', repeat('4', 64), 'synthetic', 1, now());
            INSERT INTO video_face_observations(id, batch_id, frame_ordinal, timestamp_ms, face_ordinal,
                frame_width, frame_height, face_x, face_y, face_width, face_height)
            VALUES (@face, @batch, 0, @timestamp, 0, @fw, @fh, @x, @y, @w, @h);
            """ + (playable is null ? "" : """

            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
            VALUES (@job, @revision, md5(@job::text) || md5(@job::text), 'PlayableProxy', 'wi0188-v1',
                    'wi0210-rec709-fullrange-720p-production-v1', repeat('f', 64), 100, 100, 0,
                    'succeeded', 1, now());
            INSERT INTO video_published_derivatives(job_id, asset_revision_id,
                artifact_relative_path, content_sha256, encoded_bytes, created_at_utc)
            VALUES (@job, @revision, @relative, @digest, @bytes, now());
            """);
        foreach ((string name, object value) in new (string, object)[]
        {
            ("source", Guid.NewGuid()), ("root", Path.Combine(SourceRoot, revision.ToString("N"))),
            ("asset", Guid.NewGuid()), ("revision", revision), ("duration", DurationMs / 1000m),
            ("batch", Guid.NewGuid()), ("face_source", faceSourceSha ?? new string('a', 64)),
            ("face", face), ("timestamp", timestampMs), ("fw", found.Width), ("fh", found.Height),
            ("x", (double)box.Left / found.Width), ("y", (double)box.Top / found.Height),
            ("w", (double)(box.Right - box.Left) / found.Width),
            ("h", (double)(box.Bottom - box.Top) / found.Height),
            ("job", job), ("relative", $"video-derivatives/{job:N}/{token:N}.mp4"),
            ("digest", digest), ("bytes", bytes),
        })
            seed.Parameters.AddWithValue(name, value);
        await seed.ExecuteNonQueryAsync();
        return new(revision, face);
    }

    private static Task ExcludeAsync(PostgresCatalogueDatabase database, Seeded video) =>
        ExecuteAsync(database, """
            INSERT INTO source_copy_exclusions(source_id, source_key, excluded_at_utc, purge_state, purge_updated_at_utc)
            SELECT asset.source_id, asset.source_key, now(), 'pending', now()
            FROM assets asset JOIN asset_revisions r ON r.asset_id = asset.id WHERE r.id = @id;
            """, video.Revision);

    /// <summary>The file was replaced: the video gets a newer revision.</summary>
    private static Task ReplaceAsync(PostgresCatalogueDatabase database, Seeded video) =>
        ExecuteAsync(database, """
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes, observed_at_utc, media_type, media_kind)
            SELECT gen_random_uuid(), asset_id, repeat('8', 64), 100, observed_at_utc + interval '1 hour', media_type, media_kind
            FROM asset_revisions WHERE id = @id;
            """, video.Revision);

    private static async Task ExecuteAsync(PostgresCatalogueDatabase database, string sql, Guid id)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("id", id);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private async Task<string> ClipAsync(string name, string size, string filter, string? source = null)
    {
        string path = Path.Combine(_work, name);
        await FfmpegAsync("-f", "lavfi", "-i",
            $"{source ?? "color=c=gray"}{(source is null ? ":" : "=")}size={size}:rate=30:duration={DurationMs / 1000}",
            "-vf", filter, "-c:v", "libx264", "-preset", "ultrafast", "-g", "1000", "-pix_fmt", "yuv420p", path);
        return path;
    }

    /// <summary>The same coded pixels with a display rotation, as phones record portrait video.</summary>
    private async Task<string> RotateAsync(string clip, int degrees)
    {
        string path = Path.Combine(_work, "rotated.mp4");
        await FfmpegAsync("-display_rotation", $"{degrees}", "-i", clip, "-c", "copy", path);
        return path;
    }

    /// <summary>The playable version exactly as the app makes it.</summary>
    private async Task<string> PlayableAsync(string original)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_work, "playable")).FullName;
        await FfmpegAsync([.. VideoProxyCandidateProfile.BuildArguments(original, folder)]);
        return Path.Combine(folder, "output.mp4");
    }

    private async Task<(ImageFrame Frame, RedBox Red)> FindRedAsync(string original)
    {
        await FfmpegAsync([.. VideoFaceNativeFrameProfile.BuildArguments(
            original, _work, new VideoFrameSample(3000, null), DurationMs)]);
        ImageFrame frame = await VideoFaceNativeFrameProfile.ReadValidatedFrameAsync(
            Path.Combine(_work, VideoFaceNativeFrameProfile.OutputName));
        return (frame, Red(frame));
    }

    private static async Task<ImageFrame> DecodeAsync(Stream jpeg)
    {
        using MemoryStream copy = new();
        await jpeg.CopyToAsync(copy);
        copy.Position = 0;
        return await new OpenCvImageDecoder().DecodeAsync(copy, new DecodeOptions(), CancellationToken.None);
    }

    private static RedBox Red(ImageFrame frame)
    {
        byte[] pixels = frame.ToArray();
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
        for (int y = 0; y < frame.Size.Height; y++)
            for (int x = 0; x < frame.Size.Width; x++)
            {
                int at = y * frame.Stride + x * 3;
                if (pixels[at + 2] < 180 || pixels[at] > 90 || pixels[at + 1] > 90) continue;
                (left, top) = (Math.Min(left, x), Math.Min(top, y));
                (right, bottom) = (Math.Max(right, x + 1), Math.Max(bottom, y + 1));
            }
        Assert.True(right > left && bottom > top, "The red square is not in the picture.");
        return new(left, top, right, bottom);
    }

    private static async Task FfmpegAsync(params string[] arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo(Ffmpeg!,
            ["-loglevel", "error", "-y", .. arguments])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
        string errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, errors);
    }

    private static string Sha256(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }
}
