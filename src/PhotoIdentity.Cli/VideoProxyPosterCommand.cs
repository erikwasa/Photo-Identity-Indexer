using System.Text.RegularExpressions;
using Npgsql;
using PhotoIdentity.Core.Identifiers;
using PhotoIdentity.Persistence.Postgres;
using PhotoIdentity.VideoProcessing;

namespace PhotoIdentity.Cli;

/// <summary>
/// Operator-only, bounded extraction from independently verified published MP4
/// proxies. Dry-run is the default. Neither mode opens any archive original.
/// </summary>
public sealed record VideoProxyPosterOptions(
    string CacheRoot, string DerivativeRoot, string FfmpegPath,
    string FfmpegSha256, string FfprobePath, string FfprobeSha256,
    string ConnectionEnvironmentVariable, string DatabaseName,
    int MaximumVideos, int TimeoutSeconds, bool Apply)
{
    public static VideoProxyPosterOptions Parse(string[] args)
    {
        Dictionary<string, string> flags = new(StringComparer.Ordinal);
        bool enabled = false, apply = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--enable-video" && !enabled) { enabled = true; continue; }
            if (args[i] == "--apply" && !apply) { apply = true; continue; }
            string key = args[i];
            if (key is not ("--cache-root" or "--derivatives" or "--ffmpeg" or
                            "--ffmpeg-sha256" or "--ffprobe" or "--ffprobe-sha256" or
                            "--postgres-connection-env" or "--database" or
                            "--max-videos" or "--timeout-seconds") ||
                i == args.Length - 1 || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !flags.TryAdd(key, args[++i]))
                throw new ArgumentException("Unknown, repeated or incomplete proxy poster option.");
        }
        if (!enabled)
            throw new ArgumentException("Proxy poster backfill requires --enable-video.");
        string Required(string key) => flags.TryGetValue(key, out string? value) &&
            !string.IsNullOrWhiteSpace(value) ? value :
                throw new ArgumentException($"Missing {key}.");
        int Bounded(string key, int fallback, int maximum) =>
            flags.TryGetValue(key, out string? raw)
                ? int.TryParse(raw, out int value) && value >= 1 && value <= maximum
                    ? value : throw new ArgumentException($"{key} must be 1..{maximum}.")
                : fallback;
        string env = Required("--postgres-connection-env");
        string database = Required("--database");
        if (!Regex.IsMatch(env, @"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(database, @"^[a-z][a-z0-9_]{0,62}$", RegexOptions.CultureInvariant))
            throw new ArgumentException("Use a valid environment-variable name and explicit database.");
        static string Digest(string value) =>
            Regex.IsMatch(value, "^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)
                ? value.ToLowerInvariant()
                : throw new ArgumentException("Provide approved SHA-256 for both tools.");
        return new(Required("--cache-root"), Required("--derivatives"),
            Required("--ffmpeg"), Digest(Required("--ffmpeg-sha256")),
            Required("--ffprobe"), Digest(Required("--ffprobe-sha256")),
            env, database, Bounded("--max-videos", 1, 3),
            Bounded("--timeout-seconds", 30, 90), apply);
    }
}

public static class VideoProxyPosterCommandRunner
{
    public static async Task<int> RunAsync(
        VideoProxyPosterOptions options, TextWriter output, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        string? raw = Environment.GetEnvironmentVariable(options.ConnectionEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(raw))
            throw new ArgumentException("PostgreSQL connection environment variable is absent.");
        NpgsqlConnectionStringBuilder settings = new(raw);
        if (settings.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new ArgumentException("Proxy poster backfill requires loopback PostgreSQL.");
        settings.Database = options.DatabaseName;
        await using PostgresCatalogueDatabase database = new(settings.ConnectionString);
        string cache = await VideoDerivativeCacheGuard.ValidateAsync(
            database, options.CacheRoot, token);
        string derivative = await VideoProxyPosterCreator.ValidatePosterRootAsync(database, options.DerivativeRoot, cache, token);
        PostgresVideoLibraryRepository library = new(database);
        IReadOnlyList<AssetRevisionId> candidates =
            await library.ListMissingProxyPostersAsync(options.MaximumVideos, token);

        if (!options.Apply)
        {
            await output.WriteLineAsync(
                $"WI-0211 dry run: candidates={candidates.Count}; applied=0; originalsRead=0; ffmpegRuns=0");
            return 0;
        }

        await RequireIdleVideoLaneAsync(database, token);
        string ffmpeg = await VideoProxyPosterCreator.RequirePinnedToolAsync(
            options.FfmpegPath, options.FfmpegSha256, token);
        string ffprobe = await VideoProxyPosterCreator.RequirePinnedToolAsync(
            options.FfprobePath, options.FfprobeSha256, token);
        VideoPilotMediaTools probe = new(ffprobe, TimeSpan.FromSeconds(options.TimeoutSeconds));
        var playback = new PostgresVideoPlaybackRepository(database);
        int created = 0, skipped = 0, failed = 0;
        foreach (AssetRevisionId revision in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await using VideoPlaybackLease? lease =
                    await playback.OpenCurrentAsync(revision, cache, token);
                if (lease is null) { skipped++; continue; }
                if (await lease.HasRegisteredPosterAsync(token))
                {
                    skipped++;
                    continue;
                }
                if (await VideoProxyPosterCreator.ProcessOneAsync(
                    lease, revision, derivative, ffmpeg,
                    options.FfmpegSha256, probe, options.TimeoutSeconds, token))
                    created++;
                else skipped++;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is VideoPosterException or IOException or InvalidDataException or
                TimeoutException or InvalidOperationException or UnauthorizedAccessException)
            {
                // Never print private paths, source identifiers, FFmpeg stderr, or frames.
                failed++;
            }
        }
        await output.WriteLineAsync(
            $"WI-0211 proxy poster backfill: created={created}; skipped={skipped}; failed={failed}; originalsRead=0; hydration=0");
        return failed == 0 ? 0 : 1;
    }

    private static async Task RequireIdleVideoLaneAsync(
        PostgresCatalogueDatabase database, CancellationToken token)
    {
        await using NpgsqlConnection connection = await database.OpenConnectionAsync(token);
        await using NpgsqlCommand check = connection.CreateCommand();
        check.CommandText = """
            SELECT (enabled AND NOT paused)
                OR EXISTS (SELECT 1 FROM video_processing_jobs WHERE status = 'running')
            FROM video_processing_control WHERE singleton_id = 1;
            """;
        if (await check.ExecuteScalarAsync(token) is not false)
            throw new InvalidOperationException(
                "Pause the Archive and allow running video work to stop before poster backfill.");
    }
}
