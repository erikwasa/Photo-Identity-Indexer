using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PhotoIdentity.Api;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Testing.Postgres;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// #1033 background enrichment lane on a disposable PostgreSQL catalogue and clips generated
/// at test time. No real media, no GeoNames, no OneDrive. Every video's original is
/// "online-only" and its source root does not exist, so any attempt to open it would fail.
/// Poster tests need PHOTOIDENTITY_TEST_FFMPEG (with ffprobe.exe next to it); CI sets it.
/// </summary>
public sealed class VideoEnrichmentLaneTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly string? Ffmpeg = Environment.GetEnvironmentVariable("PHOTOIDENTITY_TEST_FFMPEG");

    private readonly string _work = Directory.CreateTempSubdirectory("photoidentity-1033-").FullName;
    private readonly PostgresTestDatabaseLease _lease = PostgresTestDatabaseLease.Create();
    private PostgresCatalogueDatabase? _database;
    private VideoCaptionStep? _captionStep;

    private string MissingSourceRoot => Path.Combine(_work, "source-never-created");
    private string Cache => Path.Combine(_work, "cache");
    private string Posters => Path.Combine(_work, "posters");

    [Fact]
    public async Task Switch_off_does_nothing()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null);
        var geocoder = new FakeGeocoder(ReverseGeocodeStatus.Success);
        (VideoEnrichmentHostedService lane, VideoEnrichmentState state) = Lane(database, geocoder, enabled: false);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal("off", state.Current.State);
        Assert.Equal(0, geocoder.Calls);
        Assert.Equal(0L, await CountAsync(database, "video_place_actions", revision));
    }

    [Fact]
    public async Task Location_comes_from_stored_gps_and_a_geocoder_failure_is_recorded()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid failing = await SeedVideoAsync(database, "a.mp4", proxy: null);
        var geocoder = new FakeGeocoder(ReverseGeocodeStatus.Failure);
        (VideoEnrichmentHostedService lane, VideoEnrichmentState state) = Lane(database, geocoder);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, geocoder.Calls);
        Assert.Equal("lookup-failed", await FailureAsync(database, failing, "location"));
        Assert.Equal("idle", state.Current.State);
        // Not retried within the hour.
        await lane.RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, geocoder.Calls);

        geocoder.Status = ReverseGeocodeStatus.Success;
        await new PostgresVideoEnrichmentRepository(database)
            .ClearFailureAsync(AssetRevisionId.From(failing), "location");
        await lane.RunOnceAsync(CancellationToken.None);
        Assert.Equal((59.3, 18.1), geocoder.LastQuery);
        Assert.Null(await FailureAsync(database, failing, "location"));
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", failing));
    }

    [Fact]
    public async Task Manual_place_is_never_touched()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid manual = await SeedVideoAsync(database, "a.mp4", proxy: null);
        await new PostgresVideoDetailsRepository(database, TimeProvider.System)
            .SetPlaceAsync(AssetRevisionId.From(manual), "Manual place", "manual", "test");
        var geocoder = new FakeGeocoder(ReverseGeocodeStatus.Success);
        (VideoEnrichmentHostedService lane, VideoEnrichmentState state) = Lane(database, geocoder);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(0, geocoder.Calls);
        Assert.Equal("idle", state.Current.State);
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", manual));
    }

    [Fact]
    public async Task Poster_setup_problem_records_nothing_and_location_continues_for_other_videos()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid first = await SeedVideoAsync(database, "a.mp4", proxy: null);
        Guid second = await SeedVideoAsync(database, "b.mp4", proxy: null);
        var geocoder = new FakeGeocoder(ReverseGeocodeStatus.Success);
        // The configured tool's digest does not match: a machine problem, not a video's.
        (VideoEnrichmentHostedService lane, VideoEnrichmentState state) =
            Lane(database, geocoder, wrongToolDigest: true);

        await lane.RunOnceAsync(CancellationToken.None);
        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, geocoder.Calls);
        Assert.Equal(("waiting", "video-tools-not-ready"), (state.Current.State, state.Current.Reason));
        foreach (Guid revision in new[] { first, second })
        {
            Assert.Null(await FailureAsync(database, revision, "poster"));
            Assert.Equal(1L, await CountAsync(database, "video_place_actions", revision));
        }
    }

    [Fact]
    public async Task Online_only_video_gets_a_poster_from_its_playable_copy_without_its_original()
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        string clip = await GenerateProxyAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", clip);
        var geocoder = new FakeGeocoder(ReverseGeocodeStatus.Success);
        (VideoEnrichmentHostedService lane, _) = Lane(database, geocoder, tools: true);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Null(await FailureAsync(database, revision, "poster"));
        Assert.Equal(1L, await CountAsync(database, "video_still_posters", revision));
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", revision));
        Assert.False(Directory.Exists(MissingSourceRoot)); // never resolved, created or hydrated
        Assert.Empty(Directory.EnumerateFiles(Posters, "*.tmp.*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Poster_failure_is_recorded_does_not_block_location_and_leaves_no_scratch()
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        string clip = await GenerateProxyAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", clip, corruptDigest: true);
        var geocoder = new FakeGeocoder(ReverseGeocodeStatus.Success);
        (VideoEnrichmentHostedService lane, _) = Lane(database, geocoder, tools: true);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal("invalid-output", await FailureAsync(database, revision, "poster"));
        Assert.Equal(0L, await CountAsync(database, "video_still_posters", revision));
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", revision));
        Assert.Empty(Directory.EnumerateFiles(Posters, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Captions_are_published_from_the_playable_copy_without_the_original()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null);
        await SetVideoProcessingAsync(database, enabled: true);
        var producer = new SyntheticFrames(SyntheticFrames.Mode.Complete);
        (VideoEnrichmentHostedService lane, _) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), wrongToolDigest: true, captions: producer);

        await lane.RunOnceAsync(CancellationToken.None);
        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, producer.Calls); // done: not run again
        Assert.Equal(await ProxyJobAsync(database, revision), producer.Options!.SelectedProxyJobId);
        Assert.Equal("https://caption.test/", producer.Options.CaptionService!.Origin.AbsoluteUri);
        Assert.Equal(1L, await CountAsync(database, "video_frame_evidence_batches", revision));
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", revision));
        Assert.False(Directory.Exists(MissingSourceRoot)); // never resolved, created or hydrated
    }

    [Theory]
    [InlineData(SyntheticFrames.Mode.Timeout, "queued")]
    [InlineData(SyntheticFrames.Mode.Partial, "failed")]
    public async Task Caption_timeout_or_partial_output_publishes_nothing_and_location_continues(
        SyntheticFrames.Mode mode, string jobStatus)
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null);
        await SetVideoProcessingAsync(database, enabled: true);
        var producer = new SyntheticFrames(mode);
        (VideoEnrichmentHostedService lane, VideoEnrichmentState state) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), wrongToolDigest: true, captions: producer);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, producer.Calls);
        Assert.Equal(0L, await CountAsync(database, "video_frame_evidence_batches", revision));
        Assert.Equal(jobStatus, await FrameJobStatusAsync(database, revision));
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", revision));
        Assert.NotEqual("captions-not-ready", state.Current.Reason);
        // A retryable attempt waits for its retry time; a failed one waits for Retry.
        await lane.RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, producer.Calls);
    }

    [Fact]
    public async Task A_video_whose_caption_job_is_refused_does_not_hold_up_the_next_one()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid refused = await SeedVideoAsync(database, "a.mp4", proxy: null);
        Guid next = await SeedVideoAsync(database, "b.mp4", proxy: null);
        await SetVideoProcessingAsync(database, enabled: true);
        // The refused video is first in the queue (oldest), and a pending OneDrive release
        // makes the job queue refuse it.
        await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
        await using (NpgsqlCommand pending = connection.CreateCommand())
        {
            pending.CommandText = """
                UPDATE assets SET created_at_utc = @now - interval '1 day'
                WHERE id = (SELECT asset_id FROM asset_revisions WHERE id = @revision);
                INSERT INTO asset_revision_managed_hydrations(asset_revision_id, requested_at_utc, release_requested_at_utc)
                VALUES (@revision, @now, @now);
                """;
            pending.Parameters.AddWithValue("revision", refused);
            pending.Parameters.AddWithValue("now", Now);
            await pending.ExecuteNonQueryAsync();
        }
        var producer = new SyntheticFrames(SyntheticFrames.Mode.Complete);
        (VideoEnrichmentHostedService lane, VideoEnrichmentState state) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), wrongToolDigest: true, captions: producer);

        for (int cycle = 0; cycle < 3; cycle++)
            await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, producer.Calls);
        Assert.Equal(0L, await CountAsync(database, "video_frame_evidence_batches", refused));
        Assert.Null(await FrameJobStatusAsync(database, refused));
        Assert.Equal(1L, await CountAsync(database, "video_frame_evidence_batches", next));
        Assert.NotEqual("captions-not-ready", state.Current.Reason);
    }

    [Fact]
    public async Task Captions_wait_while_video_processing_is_off_and_other_steps_go_on()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null);
        await SetVideoProcessingAsync(database, enabled: false);
        var producer = new SyntheticFrames(SyntheticFrames.Mode.Complete);
        (VideoEnrichmentHostedService lane, VideoEnrichmentState state) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), wrongToolDigest: true, captions: producer);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(0, producer.Calls);
        Assert.Null(await FrameJobStatusAsync(database, revision));
        Assert.Equal("waiting", state.Current.State);
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", revision));
    }

    [Fact]
    public async Task Caption_service_down_claims_no_job_uses_no_attempt_and_other_steps_go_on()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null);
        await SetVideoProcessingAsync(database, enabled: true);
        var producer = new SyntheticFrames(SyntheticFrames.Mode.Complete);
        FakeCaptionService service = FakeCaptionService.Down();
        (VideoEnrichmentHostedService lane, VideoEnrichmentState state) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), wrongToolDigest: true, captions: producer,
            service: service);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(0, producer.Calls);
        Assert.Null(await FrameJobStatusAsync(database, revision)); // no job, so no attempt
        Assert.Equal(0L, await CountAsync(database, "video_frame_evidence_batches", revision));
        // The poster step (fake tools here) is also waiting and is reported first.
        Assert.Equal("waiting", state.Current.State);
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", revision));
        Assert.Equal(["/api/tags"], service.Requests.Select(request => request.Path));

        // Captions stay paused for every video: no new probe, job or attempt on the next cycle.
        await lane.RunOnceAsync(CancellationToken.None);
        Assert.Single(service.Requests);
        Assert.Null(await FrameJobStatusAsync(database, revision));
    }

    /// <summary>#1058: with Advance archive paused, nothing else recovers a job left
    /// `running` by a crash; only a live lease may make captions wait.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Captions_wait_only_for_a_running_job_whose_lease_is_live(bool? leaseLive)
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null);
        Guid other = await SeedVideoAsync(database, "b.mp4", proxy: null);
        await SetVideoProcessingAsync(database, enabled: true);
        Guid stuckLease = Guid.NewGuid();
        Guid? stuck = leaseLive is null ? null
            : await SeedRunningJobAsync(database, other, stuckLease, leaseLive.Value);
        var producer = new SyntheticFrames(SyntheticFrames.Mode.Complete);
        Lane(database, new FakeGeocoder(ReverseGeocodeStatus.Success),
            wrongToolDigest: true, captions: producer);

        VideoCaptionOutcome outcome = await _captionStep!.RunAsync(
            new VideoEnrichmentCandidate(AssetRevisionId.From(revision), "a.mp4",
                PosterDue: false, LocationDue: false, CaptionsDue: true,
                SizeBytes: 100, DurationSeconds: 2m),
            CancellationToken.None);

        if (leaseLive == true)
        {
            Assert.Equal(VideoCaptionOutcome.NotReady, outcome);
            Assert.Equal(0, producer.Calls);
            Assert.Null(await FrameJobStatusAsync(database, revision));
            Assert.Equal("running", await JobStatusAsync(database, stuck!.Value));
            return;
        }
        Assert.Equal(VideoCaptionOutcome.Published, outcome);
        Assert.Equal(1, producer.Calls);
        Assert.Equal(1L, await CountAsync(database, "video_frame_evidence_batches", revision));
        // Completed jobs and their published copies are untouched.
        Assert.Equal(1L, await CountAsync(database, "video_published_derivatives", revision));
        Assert.Equal(1L, await CountAsync(database, "video_published_derivatives", other));
        if (stuck is null) return;
        // The expired job was recovered for a retry, and its late worker cannot publish.
        Assert.Equal("queued", await JobStatusAsync(database, stuck.Value));
        Assert.False(await new PostgresVideoProcessingJobRepository(database).TryFinishAttemptAsync(
            stuck.Value, stuckLease, succeeded: true, retryable: false));
        Assert.Equal("queued", await JobStatusAsync(database, stuck.Value));
        Assert.Equal(0L, (await new PostgresVideoProcessingQueueInspector(database)
            .GetOverviewAsync()).ExpiredLeases);
    }

    private (VideoEnrichmentHostedService, VideoEnrichmentState) Lane(
        PostgresCatalogueDatabase database, IReverseGeocoder geocoder,
        bool enabled = true, bool tools = false, bool wrongToolDigest = false,
        SyntheticFrames? captions = null, FakeCaptionService? service = null)
    {
        Dictionary<string, string?> settings = new()
        {
            ["PhotoIdentity:VideoProcessing:CacheRoot"] = Cache,
            ["PhotoIdentity:VideoPosterRoot"] = Posters,
        };
        if (tools)
        {
            string ffprobe = Path.Combine(Path.GetDirectoryName(Ffmpeg!)!, "ffprobe.exe");
            settings["PhotoIdentity:VideoProcessing:FfmpegPath"] = Ffmpeg;
            settings["PhotoIdentity:VideoProcessing:FfmpegSha256"] = Sha256(Ffmpeg!);
            settings["PhotoIdentity:VideoProcessing:FfprobePath"] = ffprobe;
            settings["PhotoIdentity:VideoProcessing:FfprobeSha256"] = Sha256(ffprobe);
        }
        if (wrongToolDigest)
        {
            string fake = Path.Combine(_work, "tools", "ffmpeg.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(fake)!);
            File.WriteAllText(fake, "not a real tool");
            foreach (string tool in new[] { "Ffmpeg", "Ffprobe" })
            {
                settings[$"PhotoIdentity:VideoProcessing:{tool}Path"] = fake;
                settings[$"PhotoIdentity:VideoProcessing:{tool}Sha256"] = new string('0', 64);
            }
        }
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var preferences = new VideoProcessingPreferencesStore(
            Path.Combine(_work, "missing-preferences.json"),
            new VideoProcessingPreferences(false, false, EnrichInBackground: enabled));
        var places = new VideoPlaceResolver(
            new PostgresVideoDetailsRepository(database, TimeProvider.System), geocoder,
            new PostgresPhotoPlaceEnrichmentStateRepository(database, TimeProvider.System),
            new GeoNamesReverseGeocodingConfiguration("synthetic-user", null, null, 0));
        // Without a synthetic producer the caption models are not configured.
        string clipDirectory = Path.Combine(_work, "clip");
        Directory.CreateDirectory(clipDirectory);
        foreach (string file in new[] { "model.onnx", "vocab.json", "merges.txt" })
            File.WriteAllText(Path.Combine(clipDirectory, file), "synthetic");
        service ??= FakeCaptionService.Ready(new string('b', 64));
        PhotoCaptionGenerationConfiguration captionService =
            CaptionServiceTests.Configuration(FakeCaptionService.Endpoint(null), new string('b', 64));
        var captionStep = _captionStep = new VideoCaptionStep(database, configuration,
            new PhotoSemanticSearchConfiguration(clipDirectory,
                captions is null ? null : new string('a', 64)),
            captionService,
            new CaptionServiceMonitor(
                new LocalPhotoCaptionGenerator(service, new PhotoIdentity.Imaging.OpenCv.OpenCvThumbnailRenderer(),
                    captionService),
                captionService, TimeProvider.System),
            captions is null ? null : captions.Create);
        var state = new VideoEnrichmentState();
        var time = new FixedTime(Now);
        return (new VideoEnrichmentHostedService(database, preferences, places, captionStep,
            configuration, state, time, NullLogger<VideoEnrichmentHostedService>.Instance), state);
    }

    private async Task<PostgresCatalogueDatabase> DatabaseAsync()
    {
        _database = new PostgresCatalogueDatabase(_lease.ConnectionString);
        await _database.InitializeAsync();
        Directory.CreateDirectory(Cache);
        Directory.CreateDirectory(Posters);
        await File.WriteAllTextAsync(Path.Combine(Cache, VideoDerivativeFilePublisher.CacheMarker),
            VideoDerivativeFilePublisher.CacheMarkerContents);
        return _database;
    }

    /// <summary>One analysed video with stored GPS whose original is online-only and absent.
    /// With a clip, it is registered as the published playable copy.</summary>
    private async Task<Guid> SeedVideoAsync(
        PostgresCatalogueDatabase database, string key, string? proxy, bool corruptDigest = false)
    {
        Guid source = Guid.NewGuid(), asset = Guid.NewGuid(), revision = Guid.NewGuid(),
            job = Guid.NewGuid(), token = Guid.NewGuid();
        string relative = $"video-derivatives/{job:N}/{token:N}.mp4";
        string digest = new('c', 64);
        long bytes = 1000;
        if (proxy is not null)
        {
            string target = Path.Combine(Cache, "video-derivatives", job.ToString("N"), token.ToString("N") + ".mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(proxy, target);
            digest = corruptDigest ? new string('0', 64) : Sha256(target);
            bytes = new FileInfo(target).Length;
        }
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO sources(id, kind, root_locator, created_at_utc)
            VALUES (@source, 'local-folder', @root, @now);
            INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
            VALUES (@asset, @source, @key, 'video', @now);
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                observed_at_utc, media_type, media_kind)
            VALUES (@revision, @asset, repeat('a', 64), 100, @now, 'video/mp4', 'video');
            INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                color_transfer, pixel_format, gps_latitude, gps_longitude, duration_seconds,
                inspected_at_utc, tool_sha256, inspection_profile_id)
            VALUES (@revision, 'supported', 'bt709', 'yuv420p', 59.3, 18.1, 2, @now, repeat('e', 64), 'synthetic');
            INSERT INTO archive_asset_availability(asset_id, availability, checked_at_utc)
            VALUES (@asset, 'online-only', @now);
            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
            VALUES (@job, @revision, md5(@job::text) || md5(@job::text), 'PlayableProxy', 'wi0188-v1',
                    'wi0210-rec709-fullrange-720p-production-v1', repeat('f', 64), 100, 100, 0,
                    'succeeded', 1, @now);
            INSERT INTO video_published_derivatives(job_id, asset_revision_id,
                artifact_relative_path, content_sha256, encoded_bytes, created_at_utc)
            VALUES (@job, @revision, @relative, @digest, @bytes, @now);
            INSERT INTO video_face_evidence_batches(id, asset_revision_id, source_sha256,
                payload_sha256, producer_version, detector_model_id, detector_model_hash,
                sface_model_id, sface_model_hash, alignment_protocol, observation_count, created_at_utc)
            VALUES (gen_random_uuid(), @revision, repeat('1', 64), repeat('2', 64), 'synthetic',
                    'synthetic', repeat('3', 64), 'synthetic', repeat('4', 64), 'synthetic', 0, @now);
            """;
        seed.Parameters.AddWithValue("source", source);
        seed.Parameters.AddWithValue("root", Path.Combine(MissingSourceRoot, Path.GetFileNameWithoutExtension(key)));
        seed.Parameters.AddWithValue("asset", asset);
        seed.Parameters.AddWithValue("key", key);
        seed.Parameters.AddWithValue("revision", revision);
        seed.Parameters.AddWithValue("job", job);
        seed.Parameters.AddWithValue("relative", relative);
        seed.Parameters.AddWithValue("digest", digest);
        seed.Parameters.AddWithValue("bytes", bytes);
        seed.Parameters.AddWithValue("now", Now);
        await seed.ExecuteNonQueryAsync();
        return revision;
    }

    private async Task<string> GenerateProxyAsync()
    {
        string clip = Path.Combine(_work, "proxy.mp4");
        using Process process = Process.Start(new ProcessStartInfo(Ffmpeg!,
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi",
            "-i", "testsrc2=size=320x240:rate=25:duration=2",
            "-vf", "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-y", clip,
        ])
        { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return clip;
    }

    private static bool FfmpegAvailable() =>
        OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(Ffmpeg) && File.Exists(Ffmpeg);

    private static string Sha256(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }

    private static async Task<long> CountAsync(PostgresCatalogueDatabase database, string table, Guid revision)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand count = connection.CreateCommand();
        count.CommandText = $"SELECT count(*) FROM {table} WHERE asset_revision_id = @revision;";
        count.Parameters.AddWithValue("revision", revision);
        return (long)(await count.ExecuteScalarAsync())!;
    }

    private static async Task SetVideoProcessingAsync(PostgresCatalogueDatabase database, bool enabled)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand update = connection.CreateCommand();
        update.CommandText = "UPDATE video_processing_control SET enabled = @enabled, paused = false WHERE singleton_id = 1;";
        update.Parameters.AddWithValue("enabled", enabled);
        await update.ExecuteNonQueryAsync();
    }

    private static async Task<Guid> ProxyJobAsync(PostgresCatalogueDatabase database, Guid revision)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = "SELECT job_id FROM video_published_derivatives WHERE asset_revision_id = @revision;";
        query.Parameters.AddWithValue("revision", revision);
        return (Guid)(await query.ExecuteScalarAsync())!;
    }

    private static async Task<string?> FrameJobStatusAsync(PostgresCatalogueDatabase database, Guid revision)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = """
            SELECT status FROM video_processing_jobs
            WHERE asset_revision_id = @revision AND derivative_kind = 'FrameEvidence';
            """;
        query.Parameters.AddWithValue("revision", revision);
        return await query.ExecuteScalarAsync() as string;
    }

    /// <summary>A playable-copy job left `running` by another worker, its lease live or expired.</summary>
    private static async Task<Guid> SeedRunningJobAsync(
        PostgresCatalogueDatabase database, Guid revision, Guid lease, bool live)
    {
        Guid job = Guid.NewGuid();
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count,
                lease_token, leased_until_utc)
            VALUES (@job, @revision, md5(@job::text) || md5(@job::text), 'PlayableProxy', 'wi1058-stuck',
                    'wi0210-rec709-fullrange-720p-production-v1', repeat('f', 64), 100, 100, 0,
                    'running', 1, @lease,
                    CASE WHEN @live THEN now() + interval '1 hour' ELSE now() - interval '1 minute' END);
            """;
        seed.Parameters.AddWithValue("job", job);
        seed.Parameters.AddWithValue("revision", revision);
        seed.Parameters.AddWithValue("lease", lease);
        seed.Parameters.AddWithValue("live", live);
        await seed.ExecuteNonQueryAsync();
        return job;
    }

    private static async Task<string> JobStatusAsync(PostgresCatalogueDatabase database, Guid job)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = "SELECT status FROM video_processing_jobs WHERE id = @job;";
        query.Parameters.AddWithValue("job", job);
        return (string)(await query.ExecuteScalarAsync())!;
    }

    private static async Task<string?> FailureAsync(PostgresCatalogueDatabase database, Guid revision, string step)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = """
            SELECT failure_code FROM video_enrichment_failures
            WHERE asset_revision_id = @revision AND step = @step;
            """;
        query.Parameters.AddWithValue("revision", revision);
        query.Parameters.AddWithValue("step", step);
        return await query.ExecuteScalarAsync() as string;
    }

    public async ValueTask DisposeAsync()
    {
        if (_database is not null) await _database.DisposeAsync();
        await _lease.DisposeAsync();
        Directory.Delete(_work, recursive: true);
    }

    private sealed class FakeGeocoder(ReverseGeocodeStatus status) : IReverseGeocoder
    {
        public ReverseGeocodeStatus Status { get; set; } = status;
        public int Calls { get; private set; }
        public (double, double)? LastQuery { get; private set; }
        public string ProviderName => "synthetic";
        public string ContractKey => "synthetic-v1";

        public Task<ReverseGeocodeResponse> ReverseGeocodeAsync(
            ReverseGeocodeQuery query, CancellationToken cancellationToken = default)
        {
            Calls++;
            LastQuery = (query.Latitude, query.Longitude);
            return Task.FromResult(Status == ReverseGeocodeStatus.Success
                ? new ReverseGeocodeResponse(Status,
                    new ReverseGeocodePlace(PhotoPlacePath.Parse("Sweden/Stockholm"), "1", "SE"))
                : new ReverseGeocodeResponse(Status, ErrorCode: "synthetic"));
        }
    }

    /// <summary>Stands in for FFmpeg, CLIP and Ollama: in-memory captions for the leased plan.</summary>
    public sealed class SyntheticFrames(SyntheticFrames.Mode mode) : IVideoFrameEvidenceProducer
    {
        public enum Mode { Complete, Partial, Timeout }

        public int Calls { get; private set; }
        public VideoRegisteredProxyFrameProducerOptions? Options { get; private set; }

        public IVideoFrameEvidenceProducer Create(VideoRegisteredProxyFrameProducerOptions options)
        {
            Options = options;
            return this;
        }

        public Task<VideoFrameEvidenceProduction> ProduceAsync(
            VideoProcessingJobLease lease, CancellationToken token)
        {
            Calls++;
            if (mode == Mode.Timeout) throw new TimeoutException("synthetic");
            VideoFrameSamplingPlan plan = VideoFrameSceneSamplingIdentity.BuildPlan(
                2m, lease.RequestedFrames, lease.PolicyVersion);
            var provenance = new VideoFrameEvidenceProvenance(
                lease.RevisionId, plan.PolicyVersion, VideoFrameExtractionProfile.Version,
                "openai/clip-vit-base-patch32", new string('a', 64), "clip-image-preprocessing-v1")
            {
                CaptionModelId = "qwen2.5vl:3b",
                CaptionModelSha256 = new string('b', 64),
                CaptionPromptVersion = "ollama-caption-v1",
            };
            VideoFrameEvidenceItem[] items = plan.Samples
                .Take(mode == Mode.Partial ? plan.Samples.Count - 1 : plan.Samples.Count)
                .Select((frame, i) => new VideoFrameEvidenceItem(frame.TimestampMilliseconds,
                    frame.SceneIndex, "Synthetic frame " + i + ".", [0.1f, 0.4f, -0.6f]))
                .ToArray();
            return Task.FromResult(new VideoFrameEvidenceProduction(plan, new(provenance, items)));
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
