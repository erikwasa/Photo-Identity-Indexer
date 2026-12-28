using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.Video;

namespace PhotoIdentity.VideoProcessing;

/// <summary>A poster that could not be made. The code is safe to store, log and show.</summary>
public sealed class VideoPosterException(string code) : Exception("Video poster failed: " + code)
{
    public const string PlayableDamaged = "playable-damaged", InputCheckFailed = "input-check-failed",
        NoFrame = "no-frame", OutputCheckFailed = "output-check-failed",
        DestinationExists = "destination-exists";

    public string Code { get; } = code;
}

/// <summary>Creates and publishes a still poster from a verified, published video proxy.</summary>
public static class VideoProxyPosterCreator
{
    public const string Profile = "wi0211-proxy-still-v1";
    private const long MaximumJpegBytes = 8L * 1024 * 1024;
    private const double MinimumBrightness = 24;
    // Where to look after the first moment, as fractions of the video.
    private static readonly decimal[] LaterMoments = [0.5m, 0.8m, 0.35m, 0.65m];

    public static string RelativePosterPath(AssetRevisionId revision, string ffmpegHash)
    {
        if (revision.IsEmpty || ffmpegHash.Length != 64 ||
            ffmpegHash.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new ArgumentException("Invalid poster revision or tool digest.");
        return $"video-posters/{Profile}/{revision.Value:D}/{ffmpegHash}.jpg";
    }

    /// <summary>The fixed moments to try, in order. The first seeks past blank opening
    /// slates where possible; the others are only used when it is too dark.</summary>
    public static IReadOnlyList<decimal> Moments(decimal seconds)
    {
        if (seconds is <= 0 or > 7200)
            throw new ArgumentOutOfRangeException(nameof(seconds));
        return [
            Math.Max(0m, Math.Min(seconds * 0.2m, seconds - 1m)),
            .. LaterMoments.Select(fraction => seconds * fraction),
        ];
    }

    /// <summary>Selects a representative frame from a short window starting at <paramref name="seek"/>.
    /// Without <paramref name="sampled"/> every frame counts, which a window under a second needs:
    /// two frames per second can leave it with none.</summary>
    public static IReadOnlyList<string> BuildRenderArguments(
        string trustedProxyCopy, string outputJpeg, decimal seek, bool sampled) =>
        [
            "-nostdin", "-hide_banner", "-loglevel", "error",
            "-protocol_whitelist", "file",
            "-ss", seek.ToString("0.000", CultureInfo.InvariantCulture),
            "-i", trustedProxyCopy,
            "-map", "0:v:0", "-frames:v", "1",
            "-an", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
            "-vf", (sampled ? "fps=2," : "") + "thumbnail=n=8,scale=960:960:force_original_aspect_ratio=decrease:force_divisible_by=2,format=yuvj420p",
            "-q:v", "4", "-f", "image2", "-y", outputJpeg
        ];

    public static IReadOnlyList<string> BuildBrightnessArguments(string jpeg) =>
    [
        "-nostdin", "-hide_banner", "-loglevel", "info",
        "-protocol_whitelist", "file", "-i", jpeg,
        "-map", "0:v:0", "-frames:v", "1", "-an", "-sn", "-dn",
        "-vf", "signalstats,metadata=print:key=lavfi.signalstats.YAVG",
        "-f", "null", "-"
    ];

    public static double ParseBrightness(string diagnostics)
    {
        Match value = Regex.Match(diagnostics,
            @"lavfi\.signalstats\.YAVG=([0-9]+(?:\.[0-9]+)?)",
            RegexOptions.CultureInvariant);
        if (!value.Success || !double.TryParse(value.Groups[1].Value,
                NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture,
                out double brightness) || !double.IsFinite(brightness) ||
            brightness is < 0 or > 255)
            throw new InvalidDataException("Poster brightness could not be independently checked.");
        return brightness;
    }

    /// <summary>
    /// WI-0211 optional continuation of an ALREADY operator-authorized,
    /// durably published video-proxy attempt. The caller must only invoke
    /// after the video worker has observed a succeeded PlayableProxy receipt.
    /// No archive original is opened and no unregistered input path is
    /// accepted; the source-locked playback lease rechecks every receipt.
    ///
    /// This is deliberately distinct from the idle-lane-only bulk CLI:
    /// it runs in the same foreground Archive advance after that individual
    /// video job has completed. Poster failure never revokes the proxy.
    /// </summary>
    public static async Task<bool> TryCreateForPublishedProxyAsync(
        PostgresCatalogueDatabase database, AssetRevisionId revisionId,
        string proxyCacheRoot, string posterRoot,
        string ffmpegPath, string ffmpegSha256,
        string ffprobePath, string ffprobeSha256,
        CancellationToken token = default)
    {
        if (revisionId.IsEmpty)
            throw new ArgumentException("A published current revision is required.");
        // Total deadline bounds all root checks, lease verification, input
        // staging, tool probes, rendering, JPEG proof and publication.
        using CancellationTokenSource bounded =
            CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(TimeSpan.FromSeconds(90));
        CancellationToken attempt = bounded.Token;
        string cache = await VideoDerivativeCacheGuard.ValidateAsync(
            database, proxyCacheRoot, attempt);
        string derivative = await ValidatePosterRootAsync(
            database, posterRoot, cache, attempt);
        string ffmpeg = await RequirePinnedToolAsync(
            ffmpegPath, ffmpegSha256, attempt);
        string ffprobe = await RequirePinnedToolAsync(
            ffprobePath, ffprobeSha256, attempt);

        var playback = new PostgresVideoPlaybackRepository(database);
        VideoPlaybackLease? opened;
        try
        {
            opened = await playback.OpenCurrentAsync(revisionId, cache, attempt);
        }
        catch (InvalidDataException)
        {
            // Its size, digest or header no longer matches what was published.
            throw new VideoPosterException(VideoPosterException.PlayableDamaged);
        }
        await using VideoPlaybackLease? lease = opened;
        if (lease is null) return false;
        if (await lease.HasRegisteredPosterAsync(attempt)) return false;
        // A retained MP4 may be 256 MiB. Reserve space for a full staged
        // proxy copy + two bounded JPEGs plus the shared 512 MiB spare headroom.
        // Saving the switch alone performs no capacity/media checks.
        // Low or unusable scratch space is the machine's problem, not this video's:
        // report it like other environment problems (InvalidOperationException).
        try
        {
            VideoScratchCapacityGuard.EnsureCapacity(
                derivative,
                PostgresVideoPlaybackRepository.MaximumPlaybackBytes + 2 * MaximumJpegBytes);
        }
        catch (IOException)
        {
            throw new InvalidOperationException("Poster scratch space is unavailable or too low.");
        }
        var probe = new VideoPilotMediaTools(
            ffprobe, TimeSpan.FromSeconds(60));
        return await ProcessOneAsync(
            lease, revisionId, derivative, ffmpeg, ffmpegSha256,
            probe, timeoutSeconds: 60, attempt);
    }

    internal static async Task<bool> ProcessOneAsync(
        VideoPlaybackLease lease, AssetRevisionId revision,
        string derivativeRoot, string ffmpeg, string ffmpegHash,
        VideoPilotMediaTools probe, int timeoutSeconds, CancellationToken token)
    {
        string relative = RelativePosterPath(revision, ffmpegHash);
        string target = Path.Combine(derivativeRoot,
            relative.Replace('/', Path.DirectorySeparatorChar));
        string directory = Path.GetDirectoryName(target)!;
        EnsureSafePosterDirectory(derivativeRoot, directory);

        string temporaryProxy = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp.mp4");
        string temporaryPoster = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp.jpg");
        string temporaryFrame = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp.jpg");
        string failedCheck = VideoPosterException.InputCheckFailed;
        bool published = false, moved = false, publicationAttempted = false;
        try
        {
            // This is the verified, revision-bound MP4 HANDLE from the playback
            // lease, not a new lookup of an arbitrary filename or an original.
            lease.Stream.Position = 0;
            await using (FileStream copy = new(temporaryProxy, FileMode.CreateNew,
                FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                await lease.Stream.CopyToAsync(copy, token);
                await copy.FlushAsync(token);
                if (copy.Length is < 100 or > PostgresVideoPlaybackRepository.MaximumPlaybackBytes)
                    throw new InvalidDataException("Verified proxy copy exceeded its bound.");
            }
            VideoPilotMetadata input = await probe.ProbeAsync(temporaryProxy, token);
            if (input.VideoCodec != "h264" || input.PixelFormat != "yuv420p" ||
                input.ColorTransfer != "bt709" ||
                input.RotationDegrees is not null and not 0 ||
                input.Width is not > 0 or > 4096 || input.Height is not > 0 or > 4096 ||
                input.DurationSeconds is not > 0 or > 7200)
                throw new InvalidDataException("Published proxy failed independent input proof.");

            failedCheck = VideoPosterException.OutputCheckFailed;
            if (!await SelectFrameAsync(ffmpeg, temporaryProxy, temporaryFrame, temporaryPoster,
                    (decimal)input.DurationSeconds.Value, timeoutSeconds, token))
                throw new VideoPosterException(VideoPosterException.NoFrame);
            (int width, int height) = VideoPosterJpeg.ReadJpegDimensions(temporaryPoster);
            if (width > 960 || height > 960)
                throw new InvalidDataException("Proxy poster dimensions exceeded bounds.");
            VideoPilotMetadata still = await probe.ProbeAsync(temporaryPoster, token);
            if (still.VideoCodec != "mjpeg" || still.Width != width || still.Height != height ||
                still.RotationDegrees is not null and not 0 || still.HasLocation ||
                still.HasCreationTime || still.GpsLatitude.HasValue ||
                still.GpsLongitude.HasValue || still.CameraMake is not null ||
                still.CameraModel is not null)
                throw new InvalidDataException("Generated JPEG failed independent output proof.");
            // A source-derived orientation must be preserved (no crop or stretch).
            double inputAspect = (double)input.Width.Value / input.Height.Value;
            double outputAspect = (double)width / height;
            if (Math.Abs(inputAspect - outputAspect) / inputAspect > 0.03)
                throw new InvalidDataException("Proxy poster geometry does not match the proxy.");

            long length = new FileInfo(temporaryPoster).Length;
            if (length is < 100 or > MaximumJpegBytes)
                throw new InvalidDataException("Generated poster is not bounded.");
            string posterHash;
            await using (FileStream image = new(temporaryPoster, FileMode.Open,
                FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous))
                posterHash = Convert.ToHexString(await SHA256.HashDataAsync(image, token))
                    .ToLowerInvariant();
            VideoDerivativeCacheGuard.AssertNoLinks(directory);
            if (File.Exists(target))
                throw new VideoPosterException(VideoPosterException.DestinationExists);
            File.Move(temporaryPoster, target, overwrite: false);
            moved = true;

            publicationAttempted = true;
            published = await lease.PublishProxyPosterAsync(new VideoStillPoster(
                revision, Profile, ffmpegHash, posterHash, relative,
                length, width, height, DateTimeOffset.UtcNow), token);
            if (!published && File.Exists(target)) File.Delete(target);
            return published;
        }
        catch (InvalidDataException)
        {
            throw new VideoPosterException(failedCheck);
        }
        finally
        {
            if (File.Exists(temporaryProxy)) File.Delete(temporaryProxy);
            if (File.Exists(temporaryPoster)) File.Delete(temporaryPoster);
            if (File.Exists(temporaryFrame)) File.Delete(temporaryFrame);
            // An uncertain SQL commit (e.g. a lost connection after COMMIT)
            // must not erase a JPEG which might already have a durable row.
            // A confirmed no-op is cleaned above, while the source lock is held.
            if (moved && !published && !publicationAttempted && File.Exists(target))
                File.Delete(target);
        }
    }

    /// <summary>Leaves the first bright enough frame, or else the brightest one, in
    /// <paramref name="best"/>. One time limit covers every attempt. False: no frame at all.</summary>
    private static async Task<bool> SelectFrameAsync(
        string ffmpeg, string proxy, string frame, string best,
        decimal seconds, int timeoutSeconds, CancellationToken token)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        double brightest = -1;

        async Task TryAsync(decimal seek, bool sampled)
        {
            string? rendered = await RunFfmpegAsync(
                ffmpeg, BuildRenderArguments(proxy, frame, seek, sampled), deadline.Token);
            // An unreadable or empty moment is skipped; another one may still work.
            if (rendered is null || !File.Exists(frame) || new FileInfo(frame).Length == 0) return;
            string evidence = await RunFfmpegAsync(ffmpeg, BuildBrightnessArguments(frame), deadline.Token)
                ?? throw new InvalidDataException("Poster brightness could not be checked.");
            double brightness = ParseBrightness(evidence);
            if (brightness <= brightest) return;
            File.Move(frame, best, overwrite: true);
            brightest = brightness;
        }

        try
        {
            foreach (decimal seek in Moments(seconds))
            {
                await TryAsync(seek, sampled: seconds - seek >= 1m);
                if (brightest >= MinimumBrightness) return true;
            }
            // The picture can be much shorter than the stated duration (longer audio).
            if (brightest < 0) await TryAsync(0m, sampled: false);
            return brightest >= 0;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Poster renderer exceeded its execution deadline.");
        }
    }

    private static void EnsureSafePosterDirectory(string root, string leaf)
    {
        VideoDerivativeCacheGuard.AssertNoLinks(root);
        string baseDir = Path.Combine(root, "video-posters");
        string profileDir = Path.Combine(baseDir, Profile);
        foreach (string dir in new[] { baseDir, profileDir, leaf })
        {
            if (Directory.Exists(dir))
                VideoDerivativeCacheGuard.AssertNoLinks(dir);
            else Directory.CreateDirectory(dir);
            VideoDerivativeCacheGuard.AssertNoLinks(dir);
        }
    }

    internal static async Task<string> RequirePinnedToolAsync(
        string path, string sha256, CancellationToken token)
    {
        string approved = VideoPilotMediaTools.ValidateExecutable(path);
        VideoDerivativeCacheGuard.AssertNoLinks(Path.GetDirectoryName(approved)!);
        if ((File.GetAttributes(approved) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Video tool must not be linked.");
        await using FileStream file = new(approved, FileMode.Open, FileAccess.Read, FileShare.Read);
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(file, token))
            .ToLowerInvariant();
        if (actual != sha256)
            throw new InvalidOperationException("Approved media tool digest differs.");
        return approved;
    }

    internal static async Task<string> ValidatePosterRootAsync(
        PostgresCatalogueDatabase database, string raw, string cache, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathFullyQualified(raw) ||
            !Directory.Exists(raw) ||
            (OperatingSystem.IsWindows() && raw.StartsWith(@"\\", StringComparison.Ordinal)))
            throw new ArgumentException("Poster root must be an existing local directory.");
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
        VideoDerivativeCacheGuard.AssertNoLinks(root);
        if (VideoDerivativeCacheGuard.Overlaps(root, cache))
            throw new InvalidOperationException("Poster and proxy-cache roots must be disjoint.");
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand query = connection.CreateCommand();
        query.CommandText = "SELECT root_locator FROM sources WHERE kind = 'local-folder';";
        await using NpgsqlDataReader reader = await query.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            string source = reader.GetString(0);
            if (Path.IsPathFullyQualified(source) &&
                VideoDerivativeCacheGuard.Overlaps(root, source))
                throw new InvalidOperationException("Poster root overlaps originals.");
        }
        return root;
    }

    /// <returns>The tool's diagnostics, or null when it reported a failure.</returns>
    private static async Task<string?> RunFfmpegAsync(
        string ffmpeg, IReadOnlyList<string> arguments, CancellationToken token)
    {
        ProcessStartInfo start = new()
        {
            FileName = ffmpeg,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        using Process process = new() { StartInfo = start };
        bool started = false;
        try
        {
            started = process.Start();
            if (!started) throw new IOException("Poster renderer did not start.");
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            await process.WaitForExitAsync(token);
            string standardOutput = await stdout.WaitAsync(token);
            string standardError = await stderr.WaitAsync(token);
            if (standardOutput.Length > 65536 || standardError.Length > 65536)
                throw new InvalidDataException("Media tool diagnostic limit exceeded.");
            return process.ExitCode == 0 ? standardOutput + "\n" + standardError : null;
        }
        finally
        {
            if (started && !process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    // Its open files can't be deleted until it is gone.
                    process.WaitForExit(5000);
                }
                catch (InvalidOperationException) { }
            }
        }
    }
}
