using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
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
    private readonly CapturingLogger _log = new();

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
    public async Task Gps_filled_in_later_gives_a_place_and_keeps_a_manual_one()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid filled = await SeedVideoAsync(database, "a.mp4", proxy: null);
        Guid manual = await SeedVideoAsync(database, "b.mp4", proxy: null);
        await using (NpgsqlConnection connection = await database.OpenConnectionAsync())
        await using (NpgsqlCommand clear = connection.CreateCommand())
        {
            clear.CommandText = "UPDATE video_revision_metadata SET gps_latitude = NULL, gps_longitude = NULL;";
            await clear.ExecuteNonQueryAsync();
        }
        await new PostgresVideoDetailsRepository(database, TimeProvider.System)
            .SetPlaceAsync(AssetRevisionId.From(manual), "Manual place", "manual", "test");
        var geocoder = new FakeGeocoder(ReverseGeocodeStatus.Success);
        (VideoEnrichmentHostedService lane, _) = Lane(database, geocoder);
        await lane.RunOnceAsync(CancellationToken.None);
        Assert.Equal(0, geocoder.Calls);

        foreach ((Guid revision, string folder) in new[] { (filled, "a"), (manual, "b") })
            Assert.Equal(2, await new PostgresVideoTechnicalMetadataRefreshRepository(database).FillMissingAsync(
                AssetRevisionId.From(revision), Path.Combine(MissingSourceRoot, folder), new string('a', 64),
                new(null, null, null, null, null, null, new string('e', 64), "synthetic", Now)
                {
                    GpsLatitude = 59.3,
                    GpsLongitude = 18.1,
                    GpsChecked = true,
                }));
        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, geocoder.Calls);
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", filled));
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

        Assert.Equal("playable-damaged", await FailureAsync(database, revision, "poster"));
        Assert.Equal(0L, await CountAsync(database, "video_still_posters", revision));
        Assert.Equal(1L, await CountAsync(database, "video_place_actions", revision));
        Assert.Empty(Directory.EnumerateFiles(Posters, "*", SearchOption.AllDirectories));
    }

    /// <summary>#1077: levels are grey values; the wanted one is in the last 3 of 10 seconds.</summary>
    [Theory]
    [InlineData(0, 160)]  // dark start, bright later
    [InlineData(5, 20)]   // dark throughout: the brightest moment is used
    public async Task Dark_video_gets_the_first_bright_or_else_the_brightest_moment(int start, int end)
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        string clip = await GenerateClipAsync(
            $"color=c=0x{start:x2}{start:x2}{start:x2}:s=320x240:r=25:d=7[a];" +
            $"color=c=0x{end:x2}{end:x2}{end:x2}:s=320x240:r=25:d=3[b];[a][b]concat=n=2:v=1:a=0");
        Guid revision = await SeedVideoAsync(database, "a.mp4", clip, duration: 10);
        (VideoEnrichmentHostedService lane, _) =
            Lane(database, new FakeGeocoder(ReverseGeocodeStatus.Success), tools: true);
        // Refused three times by the old check: only Retry brings it back.
        var queue = new PostgresVideoEnrichmentRepository(database);
        for (int attempt = 0; attempt < 3; attempt++)
            await queue.RecordFailureAsync(AssetRevisionId.From(revision), "poster", "invalid-output", Now.AddDays(-1));
        await lane.RunOnceAsync(CancellationToken.None);
        Assert.Equal(0L, await CountAsync(database, "video_still_posters", revision));

        await queue.ClearFailureAsync(AssetRevisionId.From(revision), "poster");
        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Null(await FailureAsync(database, revision, "poster"));
        Assert.InRange(await BrightnessAsync(AssertOnlyPoster()), end - 4, end + 4);
        Assert.False(Directory.Exists(MissingSourceRoot));
    }

    [Theory]
    [InlineData("0.2")]
    [InlineData("0.04")] // one frame
    public async Task Very_short_clip_gets_a_poster(string seconds)
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        string clip = await GenerateClipAsync($"testsrc2=size=320x240:rate=25:duration={seconds}");
        Guid revision = await SeedVideoAsync(database, "a.mp4", clip, duration: 0.2m);
        (VideoEnrichmentHostedService lane, _) =
            Lane(database, new FakeGeocoder(ReverseGeocodeStatus.Success), tools: true);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Null(await FailureAsync(database, revision, "poster"));
        AssertOnlyPoster();
        Assert.False(Directory.Exists(MissingSourceRoot));
    }

    [Theory]
    [InlineData("header", "input-check-failed")] // not readable as a video
    [InlineData("pictures", "input-check-failed")] // header is fine, every picture is damaged
    [InlineData("destination", "destination-exists")]
    public async Task Poster_failure_has_a_specific_reason_and_leaves_no_scratch(string fault, string code)
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        string clip = await GenerateProxyAsync();
        byte[] bytes = await File.ReadAllBytesAsync(clip);
        // +faststart: ftyp, moov, then the pictures in mdat.
        int from = fault == "header" ? 32 : bytes.AsSpan().IndexOf("mdat"u8) + 4;
        if (fault != "destination") bytes.AsSpan(from).Clear();
        await File.WriteAllBytesAsync(clip, bytes);
        Guid revision = await SeedVideoAsync(database, "a.mp4", clip);
        string target = Path.Combine(Posters, VideoProxyPosterCreator.RelativePosterPath(
            AssetRevisionId.From(revision), Sha256(Ffmpeg!)));
        if (fault == "destination")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, "kept");
        }
        (VideoEnrichmentHostedService lane, _) =
            Lane(database, new FakeGeocoder(ReverseGeocodeStatus.Success), tools: true);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(code, await FailureAsync(database, revision, "poster"));
        Assert.Contains($"Video poster failed ({code}).", _log.Warnings);
        Assert.Equal(0L, await CountAsync(database, "video_still_posters", revision));
        if (fault == "destination") Assert.Equal("kept", await File.ReadAllTextAsync(target));
        Assert.Equal(fault == "destination" ? 1 : 0,
            Directory.EnumerateFiles(Posters, "*", SearchOption.AllDirectories).Count());
        Assert.False(Directory.Exists(MissingSourceRoot));
    }

    [Theory]
    [InlineData(true)]  // the limit covers all attempts together, so none may be left when it is used up
    [InlineData(false)] // a renderer that makes nothing at any moment
    public async Task Poster_timeout_or_no_frame_leaves_no_scratch(bool timeout)
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", await GenerateProxyAsync());
        await using VideoPlaybackLease lease = (await new PostgresVideoPlaybackRepository(database)
            .OpenCurrentAsync(AssetRevisionId.From(revision), Cache))!;
        string ffprobe = Path.Combine(Path.GetDirectoryName(Ffmpeg!)!, "ffprobe.exe");
        var probe = new VideoPilotMediaTools(ffprobe, TimeSpan.FromSeconds(60));

        // FFprobe refuses the render arguments, so it stands in for a renderer without output.
        Task Create() => VideoProxyPosterCreator.ProcessOneAsync(
            lease, AssetRevisionId.From(revision), Posters, timeout ? Ffmpeg! : ffprobe,
            Sha256(Ffmpeg!), probe, timeoutSeconds: timeout ? 0 : 60, CancellationToken.None);
        if (timeout) await Assert.ThrowsAsync<TimeoutException>(Create);
        else Assert.Equal("no-frame", (await Assert.ThrowsAsync<VideoPosterException>(Create)).Code);

        Assert.Empty(Directory.EnumerateFiles(Posters, "*", SearchOption.AllDirectories));
        Assert.Equal(0L, await CountAsync(database, "video_still_posters", revision));
        Assert.False(Directory.Exists(MissingSourceRoot));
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
        // #1066: the warning names the reason, stage and class, never the exception's text.
        Assert.Equal(mode == SyntheticFrames.Mode.Timeout
            ? "Video captions failed (retry-pending; stage tool-execution; timeout); see the video's caption job."
            : "Video captions failed (failed; stage output-validation; invalid-media-evidence); see the video's caption job.",
            Assert.Single(CaptionWarnings()));
        // A retryable attempt waits for its retry time; a failed one waits for Retry.
        await lane.RunOnceAsync(CancellationToken.None);
        Assert.Equal(1, producer.Calls);
    }

    [Fact]
    public async Task Saving_settings_with_processing_on_lets_the_running_caption_job_publish()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        // 12 s asks for three stills; the producer keeps one, as when near-duplicates are dropped.
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null, duration: 12);
        await SetVideoProcessingAsync(database, enabled: true);
        var control = new PostgresVideoProcessingControlRepository(database);
        long before = (await control.GetAsync()).Generation;
        var producer = new SyntheticFrames(SyntheticFrames.Mode.Complete)
        {
            During = () => control.EnableAsync(), // what Save video settings calls
        };
        (VideoEnrichmentHostedService lane, _) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), wrongToolDigest: true, captions: producer);

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(before, (await control.GetAsync()).Generation);
        Assert.Equal(1, producer.Calls);
        Assert.Equal("succeeded", await FrameJobStatusAsync(database, revision));
        Assert.Single(await FramesAsync(database, revision));
        Assert.Empty(CaptionWarnings());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Turning_processing_off_or_pausing_it_still_revokes_the_running_caption_job(bool pause)
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null);
        await SetVideoProcessingAsync(database, enabled: true);
        var control = new PostgresVideoProcessingControlRepository(database);
        long before = (await control.GetAsync()).Generation;
        var producer = new SyntheticFrames(SyntheticFrames.Mode.Complete)
        {
            // Turned back on before the job ends: the old lease must stay revoked.
            During = async () =>
            {
                _ = pause ? await control.PauseAsync() : await control.DisableKeepQueuedAsync();
                await control.EnableAsync();
            },
        };
        (VideoEnrichmentHostedService lane, _) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), wrongToolDigest: true, captions: producer);

        await lane.RunOnceAsync(CancellationToken.None);

        VideoProcessingControlState state = await control.GetAsync();
        Assert.Equal((true, false, before + 2), (state.Enabled, state.Paused, state.Generation));
        Assert.Equal(0L, await CountAsync(database, "video_frame_evidence_batches", revision));
        Assert.Equal("running", await FrameJobStatusAsync(database, revision));
        Assert.Contains("(lease-revoked; stage lease-safety;", Assert.Single(CaptionWarnings()));
    }

    [Fact]
    public async Task Older_four_still_captions_are_captioned_again_and_the_description_is_shown_and_searched()
    {
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", proxy: null);
        await SeedOldFrameCaptionsAsync(database, revision);
        await SetVideoProcessingAsync(database, enabled: true);
        var producer = new SyntheticFrames(SyntheticFrames.Mode.Complete);
        (VideoEnrichmentHostedService lane, _) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), wrongToolDigest: true, captions: producer);

        await lane.RunOnceAsync(CancellationToken.None);
        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Equal(1, producer.Calls); // captioned again once, then done
        Assert.Equal(2L, await CountAsync(database, "video_frame_evidence_batches", revision)); // old rows kept
        VideoDetailsRecord details = (await new PostgresVideoDetailsRepository(database, TimeProvider.System)
            .GetAsync(AssetRevisionId.From(revision)))!;
        Assert.Equal(SyntheticFrames.Description, details.Description);
        Assert.Equal(1, details.DescriptionFrameCount);
        VideoSearchCandidate candidate = Assert.Single(
            await new PostgresVideoSearchRepository(database).ReadCurrentAsync(),
            video => video.RevisionId == revision);
        Assert.Equal(SyntheticFrames.Description, candidate.Description);
        VideoSearchHit hit = Assert.Single(VideoSearchRanker.Rank([candidate], "still scene", "caption", 10));
        Assert.Equal(SyntheticFrames.Description, hit.Caption);
    }

    [Fact]
    public async Task Multi_scene_clip_gets_a_still_from_each_scene_and_one_description()
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", await GenerateScenesAsync(), duration: 12);
        await SetVideoProcessingAsync(database, enabled: true);
        var service = new StoryCaptionService();
        (VideoEnrichmentHostedService lane, _) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), tools: true, producer: Real(database, service));

        await lane.RunOnceAsync(CancellationToken.None);

        // Scenes: red 0–2 s, blue 2–9 s, a moving pattern 9–12 s.
        (long Time, int? Scene, string Caption)[] frames = await FramesAsync(database, revision);
        Assert.Equal(3, frames.Length);
        Assert.InRange(frames[0].Time, 0, 1_999);
        Assert.InRange(frames[1].Time, 2_100, 8_900);
        Assert.InRange(frames[2].Time, 9_100, 11_999);
        Assert.Equal([0, 1, 2], frames.Select(f => f.Scene!.Value));
        Assert.Equal(StoryCaptionService.Combined, await DescriptionAsync(database, revision));
        // Three stills with images, then one text-only request listing their captions in order.
        Assert.Equal(3, service.Chats.Count(body => body.Contains("\"images\"", StringComparison.Ordinal)));
        string combine = Assert.Single(service.Chats, body => !body.Contains("\"images\"", StringComparison.Ordinal));
        Assert.True(combine.IndexOf("Still 1", StringComparison.Ordinal) <
                    combine.IndexOf("Still 3", StringComparison.Ordinal));
        AssertScratchEmptyAndSourceUntouched();
    }

    [Fact]
    public async Task Single_shot_clip_uses_even_sampling_only()
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", await GenerateProxyAsync(seconds: 12), duration: 12);
        await SetVideoProcessingAsync(database, enabled: true);
        var service = new StoryCaptionService();
        (VideoEnrichmentHostedService lane, _) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), tools: true, producer: Real(database, service));

        await lane.RunOnceAsync(CancellationToken.None);

        // No scene change: only the even positions, and near-duplicate stills are not captioned.
        (long Time, int? Scene, string Caption)[] frames = await FramesAsync(database, revision);
        Assert.NotEmpty(frames);
        Assert.All(frames, f => Assert.Contains(f.Time, new long[] { 2_000, 6_000, 10_000 }));
        Assert.All(frames, f => Assert.Equal(0, f.Scene));
        Assert.Equal(frames.Length, service.Chats.Count(body => body.Contains("\"images\"", StringComparison.Ordinal)));
        Assert.Equal(StoryCaptionService.Combined, await DescriptionAsync(database, revision));
        AssertScratchEmptyAndSourceUntouched();
    }

    [Fact]
    public async Task A_playable_copy_that_no_longer_matches_its_digest_sends_and_publishes_nothing()
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", await GenerateScenesAsync(),
            corruptDigest: true, duration: 12);
        await SetVideoProcessingAsync(database, enabled: true);
        var service = new StoryCaptionService();
        (VideoEnrichmentHostedService lane, _) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), tools: true, producer: Real(database, service));

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.Empty(service.Chats); // no still was cut or sent
        Assert.Equal(0L, await CountAsync(database, "video_frame_evidence_batches", revision));
        AssertScratchEmptyAndSourceUntouched();
    }

    [Theory]
    [InlineData(2, null)]          // the second still's caption fails
    [InlineData(-1, "error")]      // the combine request fails
    [InlineData(-1, "timeout")]    // the combine request times out
    public async Task A_failed_caption_or_combine_step_publishes_nothing_and_cleans_scratch(
        int failImage, string? failCombine)
    {
        if (!FfmpegAvailable()) return;
        PostgresCatalogueDatabase database = await DatabaseAsync();
        Guid revision = await SeedVideoAsync(database, "a.mp4", await GenerateScenesAsync(), duration: 12);
        await SetVideoProcessingAsync(database, enabled: true);
        var service = new StoryCaptionService { FailImage = failImage, FailCombine = failCombine };
        (VideoEnrichmentHostedService lane, _) = Lane(database,
            new FakeGeocoder(ReverseGeocodeStatus.Success), tools: true, producer: Real(database, service));

        await lane.RunOnceAsync(CancellationToken.None);

        Assert.NotEmpty(service.Chats);
        Assert.Equal(0L, await CountAsync(database, "video_frame_evidence_batches", revision));
        Assert.NotEqual("succeeded", await FrameJobStatusAsync(database, revision));
        AssertScratchEmptyAndSourceUntouched();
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

    private string[] CaptionWarnings() => _log.Warnings
        .Where(message => message.StartsWith("Video captions", StringComparison.Ordinal)).ToArray();

    private (VideoEnrichmentHostedService, VideoEnrichmentState) Lane(
        PostgresCatalogueDatabase database, IReverseGeocoder geocoder,
        bool enabled = true, bool tools = false, bool wrongToolDigest = false,
        SyntheticFrames? captions = null, FakeCaptionService? service = null,
        Func<VideoRegisteredProxyFrameProducerOptions, IVideoFrameEvidenceProducer>? producer = null)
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
                captions is null && producer is null ? null : new string('a', 64)),
            captionService,
            new CaptionServiceMonitor(
                new LocalPhotoCaptionGenerator(service, new PhotoIdentity.Imaging.OpenCv.OpenCvThumbnailRenderer(),
                    captionService),
                captionService, TimeProvider.System),
            producer ?? (captions is null ? null : captions.Create));
        var state = new VideoEnrichmentState();
        var time = new FixedTime(Now);
        return (new VideoEnrichmentHostedService(database, preferences, places, captionStep,
            configuration, state, time, _log), state);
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

    /// <summary>One video with stored GPS, no face batch (#1067) and an original that is online-only and absent.
    /// With a clip, it is registered as the published playable copy.</summary>
    private async Task<Guid> SeedVideoAsync(
        PostgresCatalogueDatabase database, string key, string? proxy, bool corruptDigest = false,
        decimal duration = 2)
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
            VALUES (@revision, 'supported', 'bt709', 'yuv420p', 59.3, 18.1, @duration, @now, repeat('e', 64), 'synthetic');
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
        seed.Parameters.AddWithValue("duration", duration);
        await seed.ExecuteNonQueryAsync();
        return revision;
    }

    private async Task<string> GenerateProxyAsync(int seconds = 2)
    {
        string clip = Path.Combine(_work, "proxy.mp4");
        using Process process = Process.Start(new ProcessStartInfo(Ffmpeg!,
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-f", "lavfi",
            "-i", $"testsrc2=size=320x240:rate=25:duration={seconds}",
            "-vf", "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-y", clip,
        ])
        { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return clip;
    }

    private async Task<string> GenerateClipAsync(string graph)
    {
        string clip = Path.Combine(_work, "clip.mp4");
        using Process process = Process.Start(new ProcessStartInfo(Ffmpeg!,
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-filter_complex",
            graph + ",setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709[v]",
            "-map", "[v]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-y", clip,
        ])
        { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return clip;
    }

    private string AssertOnlyPoster() =>
        Assert.Single(Directory.EnumerateFiles(Posters, "*", SearchOption.AllDirectories));

    private static async Task<double> BrightnessAsync(string jpeg)
    {
        using Process process = Process.Start(new ProcessStartInfo(
            Ffmpeg!, VideoProxyPosterCreator.BuildBrightnessArguments(jpeg))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
        string diagnostics = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return VideoProxyPosterCreator.ParseBrightness(diagnostics);
    }

    /// <summary>Three scenes: red 2 s, blue 7 s, a moving test pattern 3 s.</summary>
    private async Task<string> GenerateScenesAsync()
    {
        string clip = Path.Combine(_work, "scenes.mp4");
        using Process process = Process.Start(new ProcessStartInfo(Ffmpeg!,
        [
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=red:s=320x240:r=25:d=2",
            "-f", "lavfi", "-i", "color=c=blue:s=320x240:r=25:d=7",
            "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=3",
            "-filter_complex", "[0:v][1:v][2:v]concat=n=3:v=1:a=0," +
                "setparams=range=tv:color_primaries=bt709:color_trc=bt709:colorspace=bt709[v]",
            "-map", "[v]", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-y", clip,
        ])
        { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return clip;
    }

    /// <summary>The real producer (FFmpeg on the playable copy, scene detection, selection),
    /// with a mean-colour stand-in for CLIP and a fake HTTPS caption service.</summary>
    private static Func<VideoRegisteredProxyFrameProducerOptions, IVideoFrameEvidenceProducer> Real(
        PostgresCatalogueDatabase database, StoryCaptionService service) =>
        options => new VideoRegisteredProxyFrameEvidenceProducer(database, options,
            new VideoFrameProducerTestSeams(MeanColour, service));

    private static float[] MeanColour(PhotoIdentity.Core.Imaging.ImageFrame image, CancellationToken token)
    {
        double b = 0, g = 0, r = 0;
        ReadOnlySpan<byte> data = image.Data;
        for (int y = 0; y < image.Size.Height; y++)
        {
            ReadOnlySpan<byte> row = data.Slice(y * image.Stride, image.Size.Width * 3);
            for (int x = 0; x < row.Length; x += 3)
            {
                b += row[x];
                g += row[x + 1];
                r += row[x + 2];
            }
        }
        double pixels = (double)image.Size.Width * image.Size.Height;
        return [(float)(b / pixels) + 1, (float)(g / pixels) + 1, (float)(r / pixels) + 1];
    }

    private void AssertScratchEmptyAndSourceUntouched()
    {
        string scratch = Path.Combine(Path.GetTempPath(), VideoCaptionStep.ScratchName);
        Assert.All(Directory.EnumerateFileSystemEntries(scratch),
            entry => Assert.Equal(VideoFrameEvidenceScratchGuard.MarkerName, Path.GetFileName(entry)));
        Assert.False(Directory.Exists(MissingSourceRoot)); // never resolved, created or hydrated
    }

    private static async Task<(long Time, int? Scene, string Caption)[]> FramesAsync(
        PostgresCatalogueDatabase database, Guid revision)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = """
            SELECT frame.timestamp_ms, frame.scene_index, frame.caption
            FROM video_frame_evidence_frames frame
            JOIN video_frame_evidence_batches batch ON batch.job_id = frame.job_id
            WHERE batch.asset_revision_id = @revision ORDER BY frame.ordinal;
            """;
        query.Parameters.AddWithValue("revision", revision);
        List<(long, int?, string)> frames = [];
        await using NpgsqlDataReader reader = await query.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            frames.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.GetString(2)));
        return frames.ToArray();
    }

    private static async Task<string?> DescriptionAsync(PostgresCatalogueDatabase database, Guid revision)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = """
            SELECT description FROM video_frame_evidence_batches
            WHERE asset_revision_id = @revision AND combine_prompt_version = 'video-story-combine-v1';
            """;
        query.Parameters.AddWithValue("revision", revision);
        return await query.ExecuteScalarAsync() as string;
    }

    /// <summary>A #1050 batch: four-still style frame captions without a description.</summary>
    private static async Task SeedOldFrameCaptionsAsync(PostgresCatalogueDatabase database, Guid revision)
    {
        Guid job = Guid.NewGuid();
        await using NpgsqlConnection connection = await database.OpenConnectionAsync();
        await using NpgsqlCommand seed = connection.CreateCommand();
        seed.CommandText = """
            INSERT INTO video_processing_jobs(id, asset_revision_id, idempotency_key,
                derivative_kind, policy_version, preset_version, tool_sha256, source_bytes,
                reserved_temporary_bytes, requested_frames, status, attempt_count, completed_at_utc)
            VALUES (@job, @revision, md5(@job::text) || md5(@job::text), 'FrameEvidence',
                    'video-frame-sampling-interval-v2-n1', 'wi0190-sdr-frame-jpeg-v1', repeat('f', 64),
                    100, 100, 1, 'succeeded', 1, @old);
            INSERT INTO video_frame_evidence_batches(job_id, asset_revision_id, sampling_policy_version,
                extraction_profile_version, clip_model_id, clip_model_sha256, clip_preprocessing_version,
                caption_model_id, caption_model_sha256, caption_prompt_version, frame_count,
                embedding_dimensions, published_at_utc)
            VALUES (@job, @revision, 'video-frame-sampling-interval-v2-n1', 'wi0190-sdr-frame-jpeg-v1',
                    'openai/clip-vit-base-patch32', repeat('a', 64), 'clip-image-preprocessing-v1',
                    'qwen2.5vl:3b', repeat('b', 64), 'wi0190-visible-video-frame-v1', 1, 3, @old);
            INSERT INTO video_frame_evidence_frames(job_id, ordinal, timestamp_ms, scene_index,
                caption, embedding_le_f32)
            VALUES (@job, 0, 1000, NULL, 'An older still caption.', decode('000000000000000000000000', 'hex'));
            """;
        seed.Parameters.AddWithValue("job", job);
        seed.Parameters.AddWithValue("revision", revision);
        seed.Parameters.AddWithValue("old", Now.AddDays(-1));
        await seed.ExecuteNonQueryAsync();
    }

    /// <summary>Fake HTTPS caption service: one caption per still, one combined description.
    /// Can fail the n-th still or the combine request.</summary>
    public sealed class StoryCaptionService : HttpMessageHandler
    {
        public const string Combined = "A red scene, then a blue scene, then a moving pattern.";
        public int FailImage { get; init; } = -1;
        public string? FailCombine { get; init; }
        public List<string> Chats { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("https://caption.test", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            if (request.RequestUri.AbsolutePath == "/api/tags")
                return Json($$"""{"models":[{"name":"qwen2.5vl:3b","model":"qwen2.5vl:3b","size":1,"digest":"{{new string('b', 64)}}"}]}""");
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (Chats) Chats.Add(body);
            if (body.Contains("\"images\"", StringComparison.Ordinal))
            {
                int still = Chats.Count(chat => chat.Contains("\"images\"", StringComparison.Ordinal));
                return still == FailImage
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError)
                    : Chat($"Still {still} shows a coloured scene.");
            }
            return FailCombine switch
            {
                "timeout" => throw new TaskCanceledException("synthetic timeout", new TimeoutException()),
                "error" => new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway),
                _ => Chat(Combined),
            };
        }

        private static HttpResponseMessage Chat(string content) => Json(
            System.Text.Json.JsonSerializer.Serialize(new
            {
                message = new { role = "assistant", content },
                done = true,
                total_duration = 1,
                prompt_eval_count = 1,
                eval_count = 1,
            }));

        private static HttpResponseMessage Json(string json) => new(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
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
        public const string Description = "A synthetic clip shows one still scene.";

        public int Calls { get; private set; }
        /// <summary>Runs while the job is leased, before its stills are returned.</summary>
        public Func<Task>? During { get; init; }
        public VideoRegisteredProxyFrameProducerOptions? Options { get; private set; }

        public IVideoFrameEvidenceProducer Create(VideoRegisteredProxyFrameProducerOptions options)
        {
            Options = options;
            return this;
        }

        public async Task<VideoFrameEvidenceProduction> ProduceAsync(
            VideoProcessingJobLease lease, CancellationToken token)
        {
            Calls++;
            if (During is not null) await During();
            if (mode == Mode.Timeout) throw new TimeoutException("synthetic");
            VideoFrameSamplingPlan plan = VideoFrameStorySelector.Select(
                2_000, [], [], lease.RequestedFrames);
            var provenance = new VideoFrameEvidenceProvenance(
                lease.RevisionId, plan.PolicyVersion, VideoFrameExtractionProfile.Version,
                "openai/clip-vit-base-patch32", new string('a', 64), "clip-image-preprocessing-v1")
            {
                CaptionModelId = "qwen2.5vl:3b",
                CaptionModelSha256 = new string('b', 64),
                CaptionPromptVersion = OllamaVisionCaptionClient.VideoFramePromptVersion,
                CombinePromptVersion = OllamaVisionCaptionClient.VideoCombinePromptVersion,
            };
            VideoFrameEvidenceItem[] items = plan.Samples
                .Take(mode == Mode.Partial ? plan.Samples.Count - 1 : plan.Samples.Count)
                .Select((frame, i) => new VideoFrameEvidenceItem(frame.TimestampMilliseconds,
                    frame.SceneIndex, "Synthetic frame " + i + ".", [0.1f, 0.4f, -0.6f]))
                .ToArray();
            return new VideoFrameEvidenceProduction(plan, new(provenance, items, Description));
        }
    }

    private sealed class CapturingLogger : ILogger<VideoEnrichmentHostedService>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
