using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using PhotoIdentity.Api;
using PhotoIdentity.Catalog;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Source.OneDriveSync;
using PhotoIdentity.Testing.Postgres;
using PhotoIdentity.Video;
using PhotoIdentity.VideoProcessing;
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// #1067, #1076, #1078: the real Advance archive video step on generated clips and a disposable PostgreSQL
/// catalogue. No real media and no OneDrive: the Windows Offline attribute stands in for an
/// online-only placeholder, and a fake platform sets and clears it. Needs
/// PHOTOIDENTITY_TEST_FFMPEG (with ffprobe.exe next to it) and
/// PHOTOIDENTITY_TEST_FACE_MODEL_DIRECTORY; CI sets both.
/// </summary>
public sealed class VideoOnlineOnlyFacesTests : IAsyncDisposable
{
    private static readonly string? Ffmpeg = Environment.GetEnvironmentVariable("PHOTOIDENTITY_TEST_FFMPEG");
    private static readonly string? Models =
        Environment.GetEnvironmentVariable("PHOTOIDENTITY_TEST_FACE_MODEL_DIRECTORY");
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private readonly string _work = Directory.CreateTempSubdirectory("photoidentity-1067-").FullName;
    private readonly FakePlatform _platform = new();
    private PostgresTestDatabaseLease? _lease;
    private PostgresCatalogueDatabase _database = null!;
    private SourceId _source;
    private ArchiveCoverageState _coverage = null!;

    private string Root => Path.Combine(_work, "archive");

    [Fact]
    public async Task Setting_off_downloads_nothing_and_says_how_many_are_left()
    {
        if (!await StartAsync()) return;
        await SeedAsync("faces.mp4", playable: true);
        await SeedAsync("playable.mp4", playable: false);
        AddOriginal("uninspected.mp4", onlineOnly: true);
        await SeedAsync("excluded.mp4", playable: false);
        await ExcludeAsync("excluded.mp4");
        VideoArchiveProcessingService service = Service(includeOnlineOnly: false);

        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal(("online-only-left", 3), (service.LastResult, service.OnlineOnlyLeft));
        Assert.Equal(0, _platform.Downloads);
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM video_processing_jobs WHERE status <> 'succeeded'"));
    }

    [Fact]
    public async Task Setting_on_downloads_for_faces_and_makes_the_video_online_only_again()
    {
        if (!await StartAsync()) return;
        string path = await SeedAsync("faces.mp4", playable: true);
        VideoArchiveProcessingService service = Service();

        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal("video-faces-published", service.LastResult);
        Assert.Equal((1, 1), (_platform.Downloads, _platform.Releases));
        Assert.True(IsOnlineOnly(path));
        // The next step confirms the release and finds nothing left.
        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal("no-eligible-video", service.LastResult);
        Assert.Equal(0L, await OpenReceiptsAsync());
        Assert.Equal(1, _platform.Downloads);
    }

    [Fact]
    public async Task One_download_serves_the_playable_version_and_faces()
    {
        if (!await StartAsync()) return;
        string path = await SeedAsync("both.mp4", playable: false);
        VideoArchiveProcessingService service = Service();

        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal("video-faces-published", service.LastResult);
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM video_published_derivatives"));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM video_face_evidence_batches"));
        Assert.Equal((1, 1), (_platform.Downloads, _platform.Releases));
        Assert.True(IsOnlineOnly(path));
    }

    [Fact]
    public async Task Timed_out_download_keeps_its_receipt_until_it_completes_late()
    {
        if (!await StartAsync()) return;
        string path = await SeedAsync("slow.mp4", playable: true);
        _platform.NeverCompletes = true;
        VideoArchiveProcessingService service = Service();
        service.DownloadTimeout = TimeSpan.FromSeconds(1);

        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal("source-timeout", service.LastResult);
        Assert.Equal(1, _platform.Downloads);
        Assert.Equal(0L, await FaceJobsAsync());

        // Both receipt checks run while OneDrive may still be downloading.
        VideoArchiveProcessingService next = Service(includeOnlineOnly: false);
        await next.AdvanceOnceAsync(_coverage, CancellationToken.None);
        await Capacity().GetStorageSnapshotAsync();
        Assert.Equal((1L, 0), (await OpenReceiptsAsync(), _platform.Releases));

        // The download completes afterwards: it is used, then made online-only again.
        File.SetAttributes(path, FileAttributes.Normal);
        Assert.True(await next.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal("video-faces-published", next.LastResult);
        Assert.True(IsOnlineOnly(path));
        await next.AdvanceOnceAsync(_coverage, CancellationToken.None);
        Assert.Equal((1, 1), (_platform.Downloads, _platform.Releases));
        Assert.Equal(0L, await OpenReceiptsAsync());
    }

    [Fact]
    public async Task Unfinished_downloads_do_not_block_the_release_of_a_finished_one()
    {
        if (!await StartAsync()) return;
        for (int i = 0; i < 5; i++) await SeedAsync($"stuck{i}.mp4", playable: true);
        string finished = await SeedAsync("zz-finished.mp4", playable: true, onlineOnly: false);
        await ExecuteAsync("""
            INSERT INTO asset_revision_managed_hydrations(asset_revision_id, requested_at_utc)
            SELECT revision.id, @now + CASE WHEN asset.source_key = 'videos/zz-finished.mp4'
                THEN interval '1 hour' ELSE interval '0' END
            FROM asset_revisions revision JOIN assets asset ON asset.id = revision.asset_id;
            """);

        Assert.Equal(1, await Coordinator().ReleaseIdleBatchAsync(4));

        Assert.True(IsOnlineOnly(finished));
        Assert.Equal(1, _platform.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Already_local_or_pinned_video_is_never_released(bool pinnedWhileDownloading)
    {
        if (!await StartAsync()) return;
        string path = await SeedAsync("kept.mp4", playable: true, onlineOnly: pinnedWhileDownloading);
        _platform.OnDownload = () => { _platform.IsPinned = true; return Task.CompletedTask; };
        VideoArchiveProcessingService service = Service();

        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal("video-faces-published", service.LastResult);
        await service.AdvanceOnceAsync(_coverage, CancellationToken.None);

        Assert.Equal(pinnedWhileDownloading ? 1 : 0, _platform.Downloads);
        Assert.Equal(0, _platform.Releases);
        Assert.False(IsOnlineOnly(path));
    }

    [Fact]
    public async Task Excluded_and_stale_videos_are_skipped()
    {
        if (!await StartAsync()) return;
        await SeedAsync("excluded.mp4", playable: true);
        await ExcludeAsync("excluded.mp4");
        await SeedAsync("stale.mp4", playable: true);
        await SeedFaceAsync("stale.mp4");
        // The newest revision is an unsupported file, so the older one is stale.
        await ExecuteAsync("""
            WITH newer AS (
                INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                    observed_at_utc, media_type, media_kind)
                SELECT gen_random_uuid(), id, repeat('9', 64), 100, @now + interval '1 day', 'video/mp4', 'video'
                FROM assets WHERE source_key = 'videos/stale.mp4' RETURNING id)
            INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                unsupported_reason_code, inspected_at_utc, tool_sha256, inspection_profile_id)
            SELECT id, 'unsupported', 'probe_failed', @now, repeat('e', 64), 'synthetic' FROM newer;
            """);
        VideoArchiveProcessingService service = Service();

        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal("no-eligible-video", service.LastResult);
        Assert.Equal((null, false), await GpsAsync("excluded.mp4"));
        Assert.Equal(0L, await CountAsync(
            "SELECT count(*) FROM video_revision_metadata WHERE gps_checked_at_utc IS NOT NULL"));
        Assert.Equal(0, _platform.Downloads);
        Assert.Equal(0L, await FaceJobsAsync());
    }

    [Fact]
    public async Task Photo_work_that_starts_during_the_download_goes_first()
    {
        if (!await StartAsync()) return;
        string path = await SeedAsync("faces.mp4", playable: true);
        _platform.NeverCompletes = true;
        _platform.OnDownload = () => ExecuteAsync("""
            INSERT INTO archive_advancement_control(
                source_id, desired_state, runtime_state, sync_required, updated_at_utc)
            VALUES (@source, 'running', 'queued', true, @now);
            """);
        VideoArchiveProcessingService service = Service();

        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal("photos-first", service.LastResult);
        Assert.True(IsOnlineOnly(path));
        Assert.Equal(0L, await FaceJobsAsync());
        // A further step does not download while photos are still working.
        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal(1, _platform.Downloads);
    }

    [Theory]
    [InlineData("+59.3250+18.0650/", 59.325)]
    [InlineData("-33.1234-070.6500/", -33.1234)]
    [InlineData(null, null)]
    public async Task Gps_of_an_inspected_video_is_read_once(string? location, double? latitude)
    {
        if (!await StartAsync()) return;
        string path = await SeedAsync("gps.mp4", playable: true, location: location, facesDone: true);
        VideoArchiveProcessingService service = Service();

        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal(latitude is null ? "video-gps-none" : "video-gps-found", service.LastResult);
        Assert.Equal((latitude, true), await GpsAsync("gps.mp4"));
        Assert.Equal((1, 1), (_platform.Downloads, _platform.Releases));
        Assert.True(IsOnlineOnly(path));
        // Not read or downloaded again, also after a restart.
        Assert.False(await Service().AdvanceOnceAsync(_coverage, CancellationToken.None));
        VideoArchiveProcessingService next = Service();
        Assert.False(await next.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal("no-eligible-video", next.LastResult);
        Assert.Equal(1, _platform.Downloads);
    }

    [Fact]
    public async Task Gps_check_downloads_nothing_with_the_setting_off()
    {
        if (!await StartAsync()) return;
        await SeedAsync("online.mp4", playable: true, location: "+59.3250+18.0650/", facesDone: true);
        await SeedAsync("local.mp4", playable: true, onlineOnly: false,
            location: "+59.3250+18.0650/", facesDone: true);
        VideoArchiveProcessingService service = Service(includeOnlineOnly: false);

        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal("video-gps-found", service.LastResult);
        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal(("online-only-left", 1), (service.LastResult, service.OnlineOnlyLeft));
        Assert.Equal((59.325, true), await GpsAsync("local.mp4"));
        Assert.Equal((null, false), await GpsAsync("online.mp4"));
        Assert.Equal((0, 0), (_platform.Downloads, _platform.Releases));
    }

    [Fact]
    public async Task One_download_serves_faces_and_gps()
    {
        if (!await StartAsync()) return;
        await SeedAsync("both.mp4", playable: true, location: "+59.3250+18.0650/");
        VideoArchiveProcessingService service = Service();

        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal("video-faces-published", service.LastResult);
        Assert.Equal((59.325, true), await GpsAsync("both.mp4"));
        Assert.Equal((1, 1), (_platform.Downloads, _platform.Releases));
    }

    [Fact]
    public async Task Gps_of_a_changed_file_is_not_saved_and_other_videos_go_on()
    {
        if (!await StartAsync()) return;
        string changed = await SeedAsync("changed.mp4", playable: true, onlineOnly: false,
            location: "+59.3250+18.0650/", facesDone: true);
        await SeedAsync("good.mp4", playable: true, onlineOnly: false,
            location: "+59.3250+18.0650/", facesDone: true);
        await using (FileStream file = new(changed, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length / 2; // same size, other content
            int value = file.ReadByte();
            file.Position--;
            file.WriteByte((byte)(value ^ 1));
        }
        VideoArchiveProcessingService service = Service();

        List<string> results = [];
        for (int i = 0; i < 2; i++)
        {
            Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
            results.Add(service.LastResult);
        }

        Assert.Equal(["video-gps-failed", "video-gps-found"], results.Order());
        Assert.Equal((null, false), await GpsAsync("changed.mp4"));
        Assert.Equal((59.325, true), await GpsAsync("good.mp4"));
        // The failed one is not tried again in this session.
        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
    }

    [Fact]
    public async Task Gps_check_of_a_refused_download_goes_after_the_others()
    {
        if (!await StartAsync()) return;
        await SeedAsync("one.mp4", playable: true, location: "+59.3250+18.0650/", facesDone: true);
        await SeedAsync("two.mp4", playable: true, location: "+59.3250+18.0650/", facesDone: true);
        VideoArchiveProcessingService service = Service();

        _platform.IsPinned = true; // refuses the first one
        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal(("video-gps-failed", 0), (service.LastResult, _platform.Downloads));
        _platform.IsPinned = false;
        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal("video-gps-found", service.LastResult);
        // The refused one ends this run, and a later one reads it.
        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal((59.325, true), await GpsAsync("one.mp4"));
        Assert.Equal((59.325, true), await GpsAsync("two.mp4"));
        Assert.Equal((2, 2), (_platform.Downloads, _platform.Releases));
    }

    [Fact]
    public async Task Gps_check_whose_download_times_out_saves_nothing_and_others_go_on()
    {
        if (!await StartAsync()) return;
        await SeedAsync("slow.mp4", playable: true, location: "+59.3250+18.0650/", facesDone: true);
        _platform.NeverCompletes = true;
        VideoArchiveProcessingService service = Service();
        service.DownloadTimeout = TimeSpan.FromSeconds(1);

        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal("source-timeout", service.LastResult);
        Assert.Equal((null, false), await GpsAsync("slow.mp4"));
        await SeedAsync("local.mp4", playable: true, onlineOnly: false,
            location: "+59.3250+18.0650/", facesDone: true);
        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal((59.325, true), await GpsAsync("local.mp4"));
        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal(1, _platform.Downloads);
    }

    [Fact]
    public async Task Closeups_of_faces_found_earlier_are_saved_once_and_nothing_else_changes()
    {
        if (!await StartAsync()) return;
        string path = await SeedAsync("faces.mp4", playable: true, facesDone: true);
        (Guid revision, Guid face) = await SeedFaceAsync("faces.mp4");
        VideoArchiveProcessingService off = Service(includeOnlineOnly: false);
        Assert.False(await off.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal(("online-only-left", 1, 0), (off.LastResult, off.OnlineOnlyLeft, _platform.Downloads));

        VideoArchiveProcessingService service = Service();
        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));

        Assert.Equal("video-closeups-saved", service.LastResult);
        Assert.Equal((1, 1), (_platform.Downloads, _platform.Releases));
        Assert.True(IsOnlineOnly(path));
        byte[]? closeup = await Closeups().ReadAsync(AssetRevisionId.From(revision), face);
        // An 80x120 face with a margin of 24, at the original's own size.
        Assert.Equal(new(128, 168), VideoFaceNativeFrameProfile.ReadBoundedJpegSize(closeup));
        Assert.Equal(1L, await CountAsync("SELECT count(*) FROM video_face_observations"));
        Assert.Equal(1L, await CountAsync(
            "SELECT count(*) FROM video_face_review_actions WHERE decision = 'cannot-tell'"));
        Assert.Equal(0L, await CountAsync("SELECT count(*) FROM video_person_actions"));
        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal(("no-eligible-video", 1), (service.LastResult, _platform.Downloads));

        // A closeup whose file is gone is made again, also when it was the only one.
        Directory.Delete(Path.Combine(_work, "cache", VideoFaceCloseupStore.FolderName), recursive: true);
        Assert.False(await off.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal(("online-only-left", 1, 1), (off.LastResult, off.OnlineOnlyLeft, _platform.Downloads));
        Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal("video-closeups-saved", service.LastResult);
        Assert.Equal(closeup, await Closeups().ReadAsync(AssetRevisionId.From(revision), face));
        Assert.False(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
        Assert.Equal(("no-eligible-video", 2), (service.LastResult, _platform.Downloads));
    }

    [Fact]
    public async Task Failed_closeups_save_nothing_and_other_videos_go_on()
    {
        if (!await StartAsync()) return;
        string changed = await SeedAsync("changed.mp4", playable: true, onlineOnly: false, facesDone: true);
        await SeedFaceAsync("changed.mp4");
        await using (FileStream file = new(changed, FileMode.Append)) file.WriteByte(1);
        await SeedAsync("other-frame.mp4", playable: true, onlineOnly: false, facesDone: true);
        await SeedFaceAsync("other-frame.mp4", frameWidth: 640);
        await SeedAsync("good.mp4", playable: true, onlineOnly: false, facesDone: true);
        (Guid good, _) = await SeedFaceAsync("good.mp4");
        // Left by an attempt that was cut short.
        string leftover = VideoFaceCloseupStore.FilePath(
            Path.Combine(_work, "cache"), Guid.NewGuid(), Guid.NewGuid());
        Directory.CreateDirectory(Path.GetDirectoryName(leftover)!);
        await File.WriteAllBytesAsync(leftover, new byte[200]);
        VideoArchiveProcessingService service = Service();

        List<string> results = [];
        for (int i = 0; i < 3; i++)
        {
            Assert.True(await service.AdvanceOnceAsync(_coverage, CancellationToken.None));
            results.Add(service.LastResult);
        }

        Assert.Equal(["video-closeups-failed", "video-closeups-failed", "video-closeups-saved"], results.Order());
        Assert.Equal(1L, await CountAsync(
            "SELECT count(*) FROM video_face_observations WHERE closeup_sha256 IS NOT NULL"));
        string folder = Assert.Single(Directory.GetDirectories(
            Path.Combine(_work, "cache", VideoFaceCloseupStore.FolderName)));
        Assert.Equal(good.ToString("D"), Path.GetFileName(folder));
        Assert.Single(Directory.GetFiles(folder));
        Assert.Equal([VideoFrameEvidenceScratchGuard.MarkerName], Directory.EnumerateFileSystemEntries(
            Path.Combine(Path.GetTempPath(), VideoArchiveProcessingService.CloseupScratchName)).Select(Path.GetFileName));
    }

    private VideoFaceCloseupStore Closeups() => new(_database, Path.Combine(_work, "cache"));

    /// <summary>One decided face, found before closeups were saved.</summary>
    private async Task<(Guid Revision, Guid Face)> SeedFaceAsync(string name, int frameWidth = 320)
    {
        Guid face = Guid.NewGuid();
        await ExecuteAsync("""
            WITH batch AS (
                INSERT INTO video_face_evidence_batches(id, asset_revision_id, source_sha256,
                    payload_sha256, producer_version, detector_model_id, detector_model_hash,
                    sface_model_id, sface_model_hash, alignment_protocol, observation_count, created_at_utc)
                SELECT gen_random_uuid(), revision.id, revision.content_sha256, repeat('2', 64), 'synthetic',
                       'synthetic', repeat('3', 64), 'synthetic', repeat('4', 64), 'synthetic', 1, @now
                FROM asset_revisions revision JOIN assets asset ON asset.id = revision.asset_id
                WHERE asset.source_key = @key RETURNING id)
            INSERT INTO video_face_observations(id, batch_id, frame_ordinal, timestamp_ms, face_ordinal,
                frame_width, frame_height, face_x, face_y, face_width, face_height)
            SELECT @face, id, 0, 1000, 0, @width, 240, .25, .25, .25, .5 FROM batch;
            INSERT INTO video_face_review_actions(observation_id, decision, actor, created_at_utc)
            VALUES (@face, 'cannot-tell', 'synthetic', @now);
            """, command =>
        {
            command.Parameters.AddWithValue("key", "videos/" + name);
            command.Parameters.AddWithValue("face", face);
            command.Parameters.AddWithValue("width", frameWidth);
        });
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync();
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = """
            SELECT batch.asset_revision_id FROM video_face_evidence_batches batch
            JOIN video_face_observations face ON face.batch_id = batch.id WHERE face.id = @face;
            """;
        query.Parameters.AddWithValue("face", face);
        return ((Guid)(await query.ExecuteScalarAsync())!, face);
    }

    private VideoArchiveProcessingService Service(bool includeOnlineOnly = true)
    {
        string ffprobe = Path.Combine(Path.GetDirectoryName(Ffmpeg!)!, "ffprobe.exe");
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["PhotoIdentity:VideoProcessing:CacheRoot"] = Path.Combine(_work, "cache"),
                ["PhotoIdentity:VideoProcessing:FfmpegPath"] = Ffmpeg,
                ["PhotoIdentity:VideoProcessing:FfmpegSha256"] = Sha256(Ffmpeg!),
                ["PhotoIdentity:VideoProcessing:FfprobePath"] = ffprobe,
                ["PhotoIdentity:VideoProcessing:FfprobeSha256"] = Sha256(ffprobe),
            }).Build();
        return new VideoArchiveProcessingService(
            _database,
            new VideoProcessingPreferencesStore(Path.Combine(_work, "missing-preferences.json"),
                new VideoProcessingPreferences(true, includeOnlineOnly)),
            configuration, _platform,
            Coordinator(),
            new VideoManagedHydrationRecovery(
                new PostgresArchiveHydrationRepository(_database), _platform, TimeProvider.System),
            new ArchiveOperatorConfiguration(Path.Combine(_work, "output"), RepositoryRoot(), Models),
            NullLogger<VideoArchiveProcessingService>.Instance);
    }

    private VideoManagedHydrationCoordinator Coordinator() => new(
        _database, new PostgresArchiveHydrationRepository(_database),
        new PostgresArchiveSourceHydrationRepository(_database), Capacity(), _platform, TimeProvider.System);

    private ArchiveHydrationCapacityService Capacity() => new(
        new PostgresArchiveHydrationRepository(_database),
        new PostgresArchiveSourceHydrationRepository(_database),
        new PostgresArchiveCoverageRepository(_database),
        new PostgresArchiveStorageRepository(_database),
        new PostgresArchiveAvailabilityRepository(_database),
        _platform, new FreeSpace(),
        new ArchiveHydrationPolicyConfiguration(0, 1L << 30, 1),
        new ReviewProxyServingConfiguration(null, null), TimeProvider.System);

    /// <summary>False when the tools are missing. Otherwise a catalogue with one included folder.</summary>
    private async Task<bool> StartAsync()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(Ffmpeg) || !Directory.Exists(Models)) return false;
        _lease = PostgresTestDatabaseLease.Create();
        _database = new PostgresCatalogueDatabase(_lease.ConnectionString);
        await _database.InitializeAsync();
        string cache = Path.Combine(_work, "cache");
        Directory.CreateDirectory(cache);
        await File.WriteAllTextAsync(Path.Combine(cache, VideoDerivativeFilePublisher.CacheMarker),
            VideoDerivativeFilePublisher.CacheMarkerContents);
        Directory.CreateDirectory(Path.Combine(Root, "videos"));
        await RunFfmpegAsync("-f", "lavfi",
            "-i", "testsrc2=size=320x240:rate=10:duration=2",
            "-vf", "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709",
            "-c:v", "libx264", "-profile:v", "high", "-pix_fmt", "yuv420p", "-y",
            Path.Combine(_work, "clip.mp4"));
        ArchiveCatalogueSource source = await new PostgresCatalogueSourceRepository(_database)
            .GetOrCreateLocalFolderSourceAsync(Root, Now);
        _source = source.SourceId;
        _coverage = await new PostgresArchiveCoverageRepository(_database)
            .ConfigureAndIncludeAsync(source, "videos", Now);
        return true;
    }

    private static async Task RunFfmpegAsync(params string[] arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo(Ffmpeg!,
            ["-nostdin", "-hide_banner", "-loglevel", "error", .. arguments])
        { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
    }

    private string AddOriginal(string name, bool onlineOnly, string clip = "clip.mp4")
    {
        string path = Path.Combine(Root, "videos", name);
        File.Copy(Path.Combine(_work, clip), path);
        if (onlineOnly) File.SetAttributes(path, FileAttributes.Offline);
        return path;
    }

    /// <summary>An inspected video without stored GPS, with or without its playable version and
    /// faces. Its file has the given location tag, if any.</summary>
    private async Task<string> SeedAsync(string name, bool playable, bool onlineOnly = true,
        string? location = null, bool facesDone = false)
    {
        if (location is not null)
            await RunFfmpegAsync("-i", Path.Combine(_work, "clip.mp4"), "-c", "copy",
                "-metadata", "location=" + location, "-y", Path.Combine(_work, "located.mp4"));
        string path = AddOriginal(name, onlineOnly, location is null ? "clip.mp4" : "located.mp4");
        await ExecuteAsync("""
            INSERT INTO assets(id, source_id, source_key, media_kind, created_at_utc)
            VALUES (@asset, @source, @key, 'video', @now);
            INSERT INTO asset_revisions(id, asset_id, content_sha256, size_bytes,
                observed_at_utc, media_type, media_kind)
            VALUES (@revision, @asset, @sha, @bytes, @now, 'video/mp4', 'video');
            INSERT INTO video_revision_metadata(asset_revision_id, inspection_status,
                video_codec, video_profile, pixel_format, coded_width, coded_height,
                display_rotation_degrees, duration_seconds,
                color_transfer,
                inspected_at_utc, tool_sha256, inspection_profile_id)
            VALUES (@revision, 'supported', 'h264', 'High', 'yuv420p', 320, 240, 0, 2,
                'bt709', @now, repeat('e', 64), 'synthetic');
            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
            SELECT @job, @revision, md5(@job::text) || md5(@job::text), 'PlayableProxy', 'wi0188-v1',
                'wi0188-sdr-h264-aac-720p-pilot-v1', @tool, @bytes, @bytes, 0, 'succeeded', 1, @now
            WHERE @playable;
            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
            SELECT @faces, @revision, md5(@faces::text) || md5(@faces::text), 'FaceEvidence', @faces_policy,
                @faces_preset, @tool, @bytes, @bytes, 8, 'succeeded', 1, @now
            WHERE @faces_done;
            """, command =>
        {
            command.Parameters.AddWithValue("faces", Guid.NewGuid());
            command.Parameters.AddWithValue("faces_policy", VideoFaceEvidenceLeaseIdentity.PolicyVersion);
            command.Parameters.AddWithValue("faces_preset", VideoFaceEvidenceLeaseIdentity.PresetVersion);
            command.Parameters.AddWithValue("faces_done", facesDone);
            command.Parameters.AddWithValue("asset", Guid.NewGuid());
            command.Parameters.AddWithValue("revision", Guid.NewGuid());
            command.Parameters.AddWithValue("job", Guid.NewGuid());
            command.Parameters.AddWithValue("key", "videos/" + name);
            command.Parameters.AddWithValue("sha", Sha256(path));
            command.Parameters.AddWithValue("bytes", new FileInfo(path).Length);
            command.Parameters.AddWithValue("tool", Sha256(Ffmpeg!));
            command.Parameters.AddWithValue("playable", playable);
        });
        return path;
    }

    private Task ExcludeAsync(string name) => new PostgresSourceCopyExclusionRepository(_database)
        .ExcludeAsync(_source, "videos/" + name, Now);

    private async Task ExecuteAsync(string sql, Action<NpgsqlCommand>? configure = null)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("source", _source.Value);
        command.Parameters.AddWithValue("now", Now);
        configure?.Invoke(command);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<long> CountAsync(string sql)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task<(double? Latitude, bool Checked)> GpsAsync(string name)
    {
        await using NpgsqlConnection connection = await _database.OpenConnectionAsync();
        await using NpgsqlCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.gps_latitude, m.gps_checked_at_utc IS NOT NULL
            FROM video_revision_metadata m
            JOIN asset_revisions revision ON revision.id = m.asset_revision_id
            JOIN assets asset ON asset.id = revision.asset_id
            WHERE asset.source_key = @key;
            """;
        command.Parameters.AddWithValue("key", "videos/" + name);
        await using NpgsqlDataReader row = await command.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        return (row.IsDBNull(0) ? null : row.GetDouble(0), row.GetBoolean(1));
    }

    private Task<long> FaceJobsAsync() =>
        CountAsync("SELECT count(*) FROM video_processing_jobs WHERE derivative_kind = 'FaceEvidence'");

    private Task<long> OpenReceiptsAsync() =>
        CountAsync("SELECT count(*) FROM asset_revision_managed_hydrations WHERE released_at_utc IS NULL");

    private static bool IsOnlineOnly(string path) => (File.GetAttributes(path) & FileAttributes.Offline) != 0;

    private static string Sha256(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file)).ToLowerInvariant();
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PhotoIdentity.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root missing.");
    }

    public async ValueTask DisposeAsync()
    {
        if (_lease is not null) await _lease.DisposeAsync();
        try { Directory.Delete(_work, recursive: true); } catch (IOException) { }
    }

    private sealed class FreeSpace : IArchiveStorageProbe
    {
        public long GetAvailableFreeSpaceBytes(string path) => 1L << 40;
    }

    private sealed class FakePlatform : IOneDriveFilesOnDemandPlatform
    {
        public bool IsPinned { get; set; }
        public bool NeverCompletes { get; set; }
        public Func<Task>? OnDownload { get; set; }
        public int Downloads { get; private set; }
        public int Releases { get; private set; }

        public OneDriveFilesOnDemandState GetState(string path) => new(
            !File.Exists(path) ? AssetAvailability.Unavailable
            : IsOnlineOnly(path) ? AssetAvailability.OnlineOnly : AssetAvailability.Local,
            IsPinned, false);

        public Task RequestHydrationAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RequestOnlineOnlyAsync(string path, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task RequestUnpinnedVideoHydrationAsync(
            string path, CancellationToken cancellationToken = default)
        {
            Downloads++;
            if (!NeverCompletes) File.SetAttributes(path, FileAttributes.Normal);
            if (OnDownload is not null) await OnDownload();
        }

        public Task RequestUnpinnedVideoReleaseAsync(
            string path, CancellationToken cancellationToken = default)
        {
            Assert.False(IsPinned);
            Releases++;
            File.SetAttributes(path, FileAttributes.Offline);
            return Task.CompletedTask;
        }
    }
}
