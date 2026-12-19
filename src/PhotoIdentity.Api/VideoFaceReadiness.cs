using PhotoIdentity.Recognition.Onnx.Models;
using PhotoIdentity.Video;

namespace PhotoIdentity.Api;

/// <summary>
/// Why the Archive video step cannot suggest faces for a waiting video (#1039).
/// Fixed, path-free codes so a missing model never looks like "no work".
/// </summary>
public static class VideoFaceReadiness
{
    public const string ModelsMissing = "video-faces-models-missing";
    public const string NotConfigured = "video-faces-not-configured";

    /// <returns>A fixed code, or null when faces can run or nothing waits for them.</returns>
    public static string? BlockedCode(
        bool faceWorkWaiting, bool configured, bool modelsInstalled) =>
        !faceWorkWaiting ? null
        : !configured ? NotConfigured
        : !modelsInstalled ? ModelsMissing
        : null;

    public static bool IsBlocked(string? code) =>
        code is ModelsMissing or NotConfigured;

    /// <summary>Warn once when a blocked state is first seen, not every cycle.</summary>
    public static bool ShouldWarn(string? previous, string? current) =>
        current is not null && !string.Equals(previous, current, StringComparison.Ordinal);

    /// <summary>True when the YuNet and SFace files named by their manifests exist.</summary>
    public static async Task<bool> ModelsInstalledAsync(
        string manifests, string modelDirectory, CancellationToken token)
    {
        try
        {
            ModelManifestLoader loader = new();
            foreach (string id in new[] {
                VideoFaceEvidenceLeaseIdentity.DetectorModelId,
                VideoFaceEvidenceLeaseIdentity.EmbedderModelId })
            {
                ModelManifest manifest = await loader.LoadAsync(
                    Path.Combine(manifests, id + ".json"), token);
                if (!File.Exists(Path.Combine(modelDirectory, manifest.FileName)))
                    return false;
            }
            return true;
        }
        catch (Exception error) when (
            error is IOException or UnauthorizedAccessException or ModelManifestException
                or System.Text.Json.JsonException)
        {
            return false;
        }
    }
}
