using System.Security.Cryptography;
using PhotoIdentity.Cli;
using Xunit;

namespace PhotoIdentity.Integration.Tests;

public sealed class VideoToolDigestVerifierTests
{
    [Fact]
    public async Task Accepts_only_an_existing_tool_with_the_approved_digest()
    {
        string directory = Directory.CreateTempSubdirectory("photoidentity-tool-digest-").FullName;
        try
        {
            string tool = Path.Combine(directory, "tool.exe");
            byte[] content = "synthetic tool"u8.ToArray();
            await File.WriteAllBytesAsync(tool, content);
            string digest = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

            await VideoToolDigestVerifier.VerifyExecutableAsync(tool, digest, default);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                VideoToolDigestVerifier.VerifyExecutableAsync(
                    tool, new string('0', 64), default));
            await Assert.ThrowsAsync<IOException>(() =>
                VideoToolDigestVerifier.VerifyExecutableAsync(
                    Path.Combine(directory, "missing.exe"), digest, default));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
