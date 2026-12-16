using System.Security.Cryptography;
using PhotoIdentity.Persistence.Postgres;

namespace PhotoIdentity.Cli;

/// <summary>Checks that a video tool is an unlinked file with the approved SHA-256.</summary>
internal static class VideoToolDigestVerifier
{
    internal static async Task VerifyExecutableAsync(
        string path, string expectedSha256, CancellationToken token)
    {
        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Approved video tool is missing or linked.");
        VideoDerivativeCacheGuard.AssertNoLinks(path);
        await using FileStream input = new(path, FileMode.Open, FileAccess.Read,
            FileShare.Read, 65536, FileOptions.SequentialScan);
        string actual = Convert.ToHexString(await SHA256.HashDataAsync(input, token))
            .ToLowerInvariant();
        if (actual != expectedSha256)
            throw new InvalidOperationException("Video trial tool digest was not approved.");
    }
}
