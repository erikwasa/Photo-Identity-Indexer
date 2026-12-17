using PhotoIdentity.Persistence.Postgres;

namespace PhotoIdentity.VideoProcessing;

/// <summary>
/// A dedicated, operator-created, marker-owned EMPTY workspace beneath the
/// current OS temporary directory. Distinct from the synthetic pilot marker
/// and from the private video-proxy cache or any media source.
/// </summary>
public static class VideoFrameEvidenceScratchGuard
{
    public const string MarkerName = ".photoidentity-frame-evidence-root";
    public const string MarkerContents = "wi0190-registered-proxy-frames-v1";

    public static string Validate(string scratchRoot)
    {
        if (string.IsNullOrWhiteSpace(scratchRoot) ||
            !Path.IsPathFullyQualified(scratchRoot) ||
            !Directory.Exists(scratchRoot) ||
            (OperatingSystem.IsWindows() &&
             scratchRoot.StartsWith(@"\\", StringComparison.Ordinal)))
            throw new InvalidOperationException("An owned local frame scratch is required.");

        string root = ValidateOwnedRoot(scratchRoot);
        string marker = Path.Combine(root, MarkerName);
        if (Directory.EnumerateFileSystemEntries(root).Any(path => path != marker))
            throw new InvalidOperationException(
                "Frame scratch ownership or empty-workspace invariant failed.");
        return root;
    }

    public static string ValidateOwnedRoot(string scratchRoot)
    {
        if (string.IsNullOrWhiteSpace(scratchRoot) ||
            !Path.IsPathFullyQualified(scratchRoot) ||
            !Directory.Exists(scratchRoot) ||
            (OperatingSystem.IsWindows() &&
             scratchRoot.StartsWith(@"\\", StringComparison.Ordinal)))
            throw new InvalidOperationException("An owned local frame scratch is required.");

        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scratchRoot));
        string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        string relative = Path.GetRelativePath(temp, root);
        if (relative.StartsWith("..", StringComparison.Ordinal) ||
            Path.IsPathRooted(relative) ||
            !relative.StartsWith("photoidentity-frame-evidence-", StringComparison.Ordinal) ||
            relative.Contains(Path.DirectorySeparatorChar) ||
            relative.Contains(Path.AltDirectorySeparatorChar))
            throw new InvalidOperationException(
                "Frame scratch must be a dedicated directory directly below OS temp.");

        VideoDerivativeCacheGuard.AssertNoLinks(root);
        string marker = Path.Combine(root, MarkerName);
        if (!File.Exists(marker) ||
            (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 ||
            new FileInfo(marker).Length != MarkerContents.Length ||
            File.ReadAllText(marker) != MarkerContents)
            throw new InvalidOperationException(
                "Frame scratch ownership or empty-workspace invariant failed.");
        return root;
    }
}
