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
using Xunit;

namespace PhotoIdentity_Integration_Tests;

/// <summary>
/// #1067: the real Advance archive video step on generated clips and a disposable PostgreSQL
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
        using Process process = Process.Start(new ProcessStartInfo(Ffmpeg!,
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi",
            "-i", "testsrc2=size=320x240:rate=10:duration=2",
            "-vf", "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709",
            "-c:v", "libx264", "-profile:v", "high", "-pix_fmt", "yuv420p", "-y",
            Path.Combine(_work, "clip.mp4"),
        ])
        { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        ArchiveCatalogueSource source = await new PostgresCatalogueSourceRepository(_database)
            .GetOrCreateLocalFolderSourceAsync(Root, Now);
        _source = source.SourceId;
        _coverage = await new PostgresArchiveCoverageRepository(_database)
            .ConfigureAndIncludeAsync(source, "videos", Now);
        return true;
    }

    private string AddOriginal(string name, bool onlineOnly)
    {
        string path = Path.Combine(Root, "videos", name);
        File.Copy(Path.Combine(_work, "clip.mp4"), path);
        if (onlineOnly) File.SetAttributes(path, FileAttributes.Offline);
        return path;
    }

    /// <summary>An inspected video without faces, with or without its playable version.</summary>
    private async Task<string> SeedAsync(string name, bool playable, bool onlineOnly = true)
    {
        string path = AddOriginal(name, onlineOnly);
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
            """, command =>
        {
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
