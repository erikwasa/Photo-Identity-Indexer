namespace PhotoIdentity.Api;

/// <summary>Where video derivatives live: the operator's configured roots, or the fixed
/// application-local defaults. Shared by Advance archive, the library and enrichment.</summary>
public static class VideoProcessingPaths
{
    private static readonly string[] ToolKeys =
        ["FfmpegPath", "FfmpegSha256", "FfprobePath", "FfprobeSha256"];

    /// <summary>The approved FFmpeg/FFprobe paths and digests are set (not yet verified).</summary>
    public static bool ToolsConfigured(IConfiguration configuration) =>
        ToolKeys.All(key => !string.IsNullOrWhiteSpace(Tool(configuration, key)));

    public static string? Tool(IConfiguration configuration, string key) =>
        configuration["PhotoIdentity:VideoProcessing:" + key];

    private static string ApplicationRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhotoIdentity");

    public static string? ConfiguredCacheRoot(IConfiguration configuration) =>
        configuration["PhotoIdentity:VideoProcessing:CacheRoot"];

    public static string CacheRoot(IConfiguration configuration) =>
        ConfiguredCacheRoot(configuration) ?? Path.Combine(ApplicationRoot, "video-worker-cache");

    public static string? ConfiguredPosterRoot(IConfiguration configuration) =>
        configuration["PhotoIdentity:VideoPosterRoot"];

    public static string PosterRoot(IConfiguration configuration) =>
        ConfiguredPosterRoot(configuration) ?? Path.Combine(ApplicationRoot, "video-derivatives");
}
